using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace UsbSerialBridge
{
    public sealed class SerialPortInfo
    {
        public string Path;
        public string FriendlyName;
        public string Manufacturer;
        public string HardwareId;
        public string VendorId;
        public string ProductId;
        public string Chipset;
        public int FtdiLatencyMs; // -1 if N/A
        public bool IsVirtual;
    }

    public sealed class SerialOpenOptions
    {
        public int BaudRate = 115200;
        public byte DataBits = 8;
        public byte StopBits = 1; // 1, 2 (or 15 for 1.5)
        public string Parity = "none"; // none, odd, even, mark, space
        public string FlowControl = "none"; // none, hardware
        public bool Dtr = true;
        public bool Rts = true;
        public int RxBufferSize = 65536;
        public int TxBufferSize = 65536;
        public int OpenRetries = 5;
        public int OpenRetryDelayMs = 200;
    }

    public static class HighResClock
    {
        private static readonly double TicksToUs = 1000000.0 / Stopwatch.Frequency;
        private static readonly long StartTimestamp = Stopwatch.GetTimestamp();

        public static ulong NowUs()
        {
            long elapsed = Stopwatch.GetTimestamp() - StartTimestamp;
            if (elapsed < 0) elapsed = 0;
            return (ulong)(elapsed * TicksToUs);
        }

        public static void SpinWaitUs(int microseconds)
        {
            if (microseconds <= 0) return;
            long target = Stopwatch.GetTimestamp() + (long)(microseconds * (Stopwatch.Frequency / 1000000.0));
            if (microseconds >= 3000)
            {
                int sleepMs = (microseconds - 2000) / 1000;
                if (sleepMs > 0) Thread.Sleep(sleepMs);
            }
            // Use pure CPU PAUSE spin (Thread.SpinWait) instead of SpinWait.SpinOnce(),
            // because SpinOnce() yields via Thread.Sleep(1) which can overshoot by 15.6ms on Windows.
            while (Stopwatch.GetTimestamp() < target)
            {
                Thread.SpinWait(20);
            }
        }
    }

    public static class Win32TimerResolution
    {
        [DllImport("winmm.dll", SetLastError = false)]
        private static extern uint timeBeginPeriod(uint uPeriod);

        [DllImport("winmm.dll", SetLastError = false)]
        private static extern uint timeEndPeriod(uint uPeriod);

        private static int _refCount = 0;
        private static readonly object _lock = new object();

        public static void Acquire1Ms()
        {
            lock (_lock)
            {
                if (_refCount == 0)
                {
                    try { timeBeginPeriod(1); } catch { }
                }
                _refCount++;
            }
        }

        public static void Release1Ms()
        {
            lock (_lock)
            {
                if (_refCount > 0)
                {
                    _refCount--;
                    if (_refCount == 0)
                    {
                        try { timeEndPeriod(1); } catch { }
                    }
                }
            }
        }
    }

    /// <summary>
    /// Direct Win32 kernel32.dll overlapped serial transport.
    /// Eliminates .NET SerialPort wrapper overhead and Windows read-timeout lag:
    /// - ReadIntervalTimeout=MAXDWORD, ReadTotalTimeoutMultiplier=MAXDWORD, ReadTotalTimeoutConstant=50
    ///   => returns INSTANTLY as soon as >=1 byte arrives in kernel FIFO (0ms delay),
    ///      and drains full bursts up to 64KB per syscall for multi-MB/s throughput.
    /// - Concurrent overlapped WriteFile (never blocked by ReadFile).
    /// - Hardware interrupt-driven WaitCommEvent for CTS/DSR/DCD/RI changes.
    /// </summary>
    public sealed class NativeSerialPort : IDisposable
    {
        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_FLAG_OVERLAPPED = 0x40000000;

        private const uint ERROR_IO_PENDING = 997;
        private const uint ERROR_OPERATION_ABORTED = 995;

        private const uint PURGE_TXABORT = 0x0001;
        private const uint PURGE_RXABORT = 0x0002;
        private const uint PURGE_TXCLEAR = 0x0004;
        private const uint PURGE_RXCLEAR = 0x0008;

        private const uint EV_CTS = 0x0008;
        private const uint EV_DSR = 0x0010;
        private const uint EV_RLSD = 0x0020;
        private const uint EV_RING = 0x0100;

        public const byte PIN_CTS = 0x01;
        public const byte PIN_DSR = 0x02;
        public const byte PIN_RING = 0x04;
        public const byte PIN_DCD = 0x08;

        private const uint MS_CTS_ON = 0x0010;
        private const uint MS_DSR_ON = 0x0020;
        private const uint MS_RING_ON = 0x0040;
        private const uint MS_RLSD_ON = 0x0080;

        private const uint SETRTS = 3;
        private const uint CLRRTS = 4;
        private const uint SETDTR = 5;
        private const uint CLRDTR = 6;
        private const uint SETBREAK = 8;
        private const uint CLRBREAK = 9;

        private const byte NOPARITY = 0;
        private const byte ODDPARITY = 1;
        private const byte EVENPARITY = 2;
        private const byte MARKPARITY = 3;
        private const byte SPACEPARITY = 4;

        private const byte ONESTOPBIT = 0;
        private const byte ONE5STOPBITS = 1;
        private const byte TWOSTOPBITS = 2;

        [StructLayout(LayoutKind.Sequential)]
        private struct DCB
        {
            public uint DCBlength;
            public uint BaudRate;
            public uint Flags;
            public ushort wReserved;
            public ushort XonLim;
            public ushort XoffLim;
            public byte ByteSize;
            public byte Parity;
            public byte StopBits;
            public sbyte XonChar;
            public sbyte XoffChar;
            public sbyte ErrorChar;
            public sbyte EofChar;
            public sbyte EvtChar;
            public ushort wReserved1;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct COMMTIMEOUTS
        {
            public uint ReadIntervalTimeout;
            public uint ReadTotalTimeoutMultiplier;
            public uint ReadTotalTimeoutConstant;
            public uint WriteTotalTimeoutMultiplier;
            public uint WriteTotalTimeoutConstant;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetupComm(SafeFileHandle hFile, uint dwInQueue, uint dwOutQueue);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetCommState(SafeFileHandle hFile, ref DCB lpDCB);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetCommState(SafeFileHandle hFile, ref DCB lpDCB);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetCommTimeouts(SafeFileHandle hFile, ref COMMTIMEOUTS lpCommTimeouts);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool PurgeComm(SafeFileHandle hFile, uint dwFlags);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetCommMask(SafeFileHandle hFile, uint dwEvtMask);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WaitCommEvent(SafeFileHandle hFile, IntPtr lpEvtMask, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetCommModemStatus(SafeFileHandle hFile, out uint lpModemStat);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool EscapeCommFunction(SafeFileHandle hFile, uint dwFunc);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadFile(
            SafeFileHandle hFile,
            IntPtr lpBuffer,
            uint nNumberOfBytesToRead,
            out uint lpNumberOfBytesRead,
            IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteFile(
            SafeFileHandle hFile,
            IntPtr lpBuffer,
            uint nNumberOfBytesToWrite,
            out uint lpNumberOfBytesWritten,
            IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetOverlappedResult(
            SafeFileHandle hFile,
            IntPtr lpOverlapped,
            out uint lpNumberOfBytesTransferred,
            bool bWait);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CancelIoEx(SafeFileHandle hFile, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FlushFileBuffers(SafeFileHandle hFile);

        private SafeFileHandle _handle;
        private readonly string _portName;
        private volatile bool _closed = false;
        private bool _disposed = false;
        private readonly object _disposeLock = new object();
        private readonly object _writeLock = new object();
        private readonly ManualResetEvent _writeEvent = new ManualResetEvent(false);
        private readonly ManualResetEvent _readEvent = new ManualResetEvent(false);
        private readonly ManualResetEvent _pinEvent = new ManualResetEvent(false);
        private readonly ManualResetEvent _stopEvent = new ManualResetEvent(false);
        private IntPtr _writeOvPtr = IntPtr.Zero;

        private static void ResetOverlapped(IntPtr ovPtr, IntPtr eventHandle)
        {
            NativeOverlapped ov = new NativeOverlapped();
            ov.EventHandle = eventHandle;
            Marshal.StructureToPtr(ov, ovPtr, false);
        }

        private Thread _rxThread;
        private Thread _pinThread;
        private volatile int _lastPinMask;
        private readonly ManualResetEventSlim _pinChangedSignal = new ManualResetEventSlim(false);

        public event Action<byte[], int, ulong> OnBytesReceived;
        public event Action<byte, byte, ulong> OnPinsChanged;
        public event Action<string> OnDisconnected;

        public string PortName { get { return _portName; } }
        public bool IsOpen { get { return !_closed && _handle != null && !_handle.IsInvalid && !_handle.IsClosed; } }

        public NativeSerialPort(string portName)
        {
            _portName = portName;
        }

        public void Open(SerialOpenOptions opt)
        {
            if (opt == null) opt = new SerialOpenOptions();
            string devicePath = _portName.StartsWith(@"\\.\") ? _portName : @"\\.\" + _portName;

            int maxAttempts = Math.Max(1, opt.OpenRetries);
            int retryDelay = Math.Max(50, opt.OpenRetryDelayMs);
            int lastErr = 0;

            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                _handle = CreateFileW(
                    devicePath,
                    GENERIC_READ | GENERIC_WRITE,
                    0,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    FILE_FLAG_OVERLAPPED,
                    IntPtr.Zero);

                if (!_handle.IsInvalid)
                {
                    lastErr = 0;
                    break;
                }

                lastErr = Marshal.GetLastWin32Error();
                // Retry transient driver-release / busy errors (ERROR_ACCESS_DENIED=5, ERROR_GEN_FAILURE=31, ERROR_SHARING_VIOLATION=32, ERROR_SEM_TIMEOUT=121)
                bool transient = (lastErr == 5 || lastErr == 31 || lastErr == 32 || lastErr == 121);
                if (!transient || attempt + 1 >= maxAttempts) break;
                Thread.Sleep(retryDelay);
            }

            if (_handle == null || _handle.IsInvalid)
            {
                throw new Win32Exception(lastErr, string.Format("Cannot open {0} (Win32 error {1})", _portName, lastErr));
            }

            try
            {
                SetupComm(_handle, (uint)Math.Max(4096, opt.RxBufferSize), (uint)Math.Max(4096, opt.TxBufferSize));

                DCB dcb = new DCB();
                dcb.DCBlength = (uint)Marshal.SizeOf(typeof(DCB));
                if (!GetCommState(_handle, ref dcb))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "GetCommState failed");
                }

                dcb.BaudRate = (uint)opt.BaudRate;
                dcb.ByteSize = opt.DataBits;
                dcb.Parity = ParseParity(opt.Parity);
                dcb.StopBits = ParseStopBits(opt.StopBits);

                // Reset flow/error flags cleanly:
                // bit 0: fBinary = 1
                // bit 1: fParity = (parity != none)
                // bit 2: fOutxCtsFlow
                // bit 3: fOutxDsrFlow = 0
                // bits 4-5: fDtrControl (0=disable, 1=enable)
                // bit 6: fDsrSensitivity = 0
                // bit 7: fTXContinueOnXoff = 1
                // bit 8: fOutX = 0, bit 9: fInX = 0
                // bits 12-13: fRtsControl (0=disable, 1=enable, 2=handshake)
                // bit 14: fAbortOnError = 0
                uint flags = 0x0001; // fBinary
                if (dcb.Parity != NOPARITY) flags |= 0x0002; // fParity
                flags |= 0x0080; // fTXContinueOnXoff
                if (opt.Dtr) flags |= (1u << 4);
                if (string.Equals(opt.FlowControl, "hardware", StringComparison.OrdinalIgnoreCase))
                {
                    flags |= 0x0004; // fOutxCtsFlow
                    flags |= (2u << 12); // RTS_CONTROL_HANDSHAKE
                }
                else if (opt.Rts)
                {
                    flags |= (1u << 12); // RTS_CONTROL_ENABLE
                }
                dcb.Flags = flags;

                if (!SetCommState(_handle, ref dcb))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "SetCommState failed");
                }

                // Ultra-low-latency Win32 COMMTIMEOUTS idiom:
                // Returns immediately when >= 1 byte is in RX buffer; sleeps in kernel with 0% CPU when empty
                // and wakes instantaneously on the first incoming byte.
                COMMTIMEOUTS timeouts = new COMMTIMEOUTS();
                timeouts.ReadIntervalTimeout = uint.MaxValue;
                timeouts.ReadTotalTimeoutMultiplier = uint.MaxValue;
                timeouts.ReadTotalTimeoutConstant = 50;
                timeouts.WriteTotalTimeoutMultiplier = 0;
                timeouts.WriteTotalTimeoutConstant = 2000;

                if (!SetCommTimeouts(_handle, ref timeouts))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "SetCommTimeouts failed");
                }

                PurgeComm(_handle, PURGE_RXABORT | PURGE_TXABORT | PURGE_RXCLEAR | PURGE_TXCLEAR);

                _lastPinMask = ReadPins();
                SetCommMask(_handle, EV_CTS | EV_DSR | EV_RLSD | EV_RING);

                Win32TimerResolution.Acquire1Ms();
                _writeOvPtr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(NativeOverlapped)));

                _rxThread = new Thread(RxLoop);
                _rxThread.IsBackground = true;
                _rxThread.Name = "SerialRX-" + _portName;
                _rxThread.Priority = ThreadPriority.Highest;
                _rxThread.Start();

                _pinThread = new Thread(PinMonitorLoop);
                _pinThread.IsBackground = true;
                _pinThread.Name = "SerialPin-" + _portName;
                _pinThread.Priority = ThreadPriority.AboveNormal;
                _pinThread.Start();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private static byte ParseParity(string parity)
        {
            if (string.IsNullOrEmpty(parity)) return NOPARITY;
            switch (parity.ToLowerInvariant())
            {
                case "odd": return ODDPARITY;
                case "even": return EVENPARITY;
                case "mark": return MARKPARITY;
                case "space": return SPACEPARITY;
                default: return NOPARITY;
            }
        }

        private static byte ParseStopBits(byte stopBits)
        {
            if (stopBits == 2) return TWOSTOPBITS;
            if (stopBits == 15) return ONE5STOPBITS;
            return ONESTOPBIT;
        }

        public byte ReadPins()
        {
            if (!IsOpen) return 0;
            uint status;
            if (!GetCommModemStatus(_handle, out status)) return 0;
            byte mask = 0;
            if ((status & MS_CTS_ON) != 0) mask |= PIN_CTS;
            if ((status & MS_DSR_ON) != 0) mask |= PIN_DSR;
            if ((status & MS_RING_ON) != 0) mask |= PIN_RING;
            if ((status & MS_RLSD_ON) != 0) mask |= PIN_DCD;
            return mask;
        }

        public void SetControlPins(bool? dtr, bool? rts, bool? brk)
        {
            if (!IsOpen) throw new InvalidOperationException("Port is closed");
            if (dtr.HasValue) EscapeCommFunction(_handle, dtr.Value ? SETDTR : CLRDTR);
            if (rts.HasValue) EscapeCommFunction(_handle, rts.Value ? SETRTS : CLRRTS);
            if (brk.HasValue) EscapeCommFunction(_handle, brk.Value ? SETBREAK : CLRBREAK);
        }

        public void Purge(bool rx, bool tx)
        {
            if (!IsOpen) return;
            uint f = 0;
            if (rx) f |= PURGE_RXCLEAR;
            if (tx) f |= PURGE_TXCLEAR;
            if (f != 0) PurgeComm(_handle, f);
        }

        /// <summary>
        /// Hardware-interrupt-assisted wait for CTS/DSR pin readiness (e.g. LoRa E220 AUX).
        /// Returns true if ready, false on timeout.
        /// </summary>
        public bool WaitForPinReady(byte pinBit, bool activeHigh, int timeoutMs, int settleUs)
        {
            ulong deadlineUs = HighResClock.NowUs() + (ulong)(Math.Max(1, timeoutMs) * 1000L);
            for (;;)
            {
                if (_closed) return false;
                byte current = ReadPins();
                bool asserted = (current & pinBit) != 0;
                // NOTE: On USB-UART bridges, CTS#/DSR# are active-low inputs:
                // Logic HIGH on pin => MS_CTS_ON = 0 (asserted == false).
                // Logic LOW on pin  => MS_CTS_ON = 1 (asserted == true).
                // So activeHigh=true means ready when pin is HIGH => !asserted.
                bool ready = activeHigh ? !asserted : asserted;
                if (ready)
                {
                    if (settleUs > 0) HighResClock.SpinWaitUs(settleUs);
                    return true;
                }

                ulong now = HighResClock.NowUs();
                if (now >= deadlineUs) return false;

                int remainMs = (int)Math.Min(5, Math.Max(1, (long)(deadlineUs - now) / 1000));
                _pinChangedSignal.Reset();
                // Double check after reset to prevent missed edge race
                current = ReadPins();
                asserted = (current & pinBit) != 0;
                if (activeHigh ? !asserted : asserted)
                {
                    if (settleUs > 0) HighResClock.SpinWaitUs(settleUs);
                    return true;
                }
                _pinChangedSignal.Wait(remainMs);
            }
        }

        public int Write(byte[] buffer, int offset, int count, bool flush)
        {
            if (!IsOpen) throw new InvalidOperationException("Port is closed");
            if (count <= 0) return 0;

            byte[] sendBuf;
            if (offset == 0 && count == buffer.Length)
            {
                sendBuf = buffer;
            }
            else
            {
                sendBuf = new byte[count];
                Buffer.BlockCopy(buffer, offset, sendBuf, 0, count);
            }

            lock (_writeLock)
            {
                if (!IsOpen || _writeOvPtr == IntPtr.Zero) throw new InvalidOperationException("Port is closed");
                _writeEvent.Reset();
                ResetOverlapped(_writeOvPtr, _writeEvent.SafeWaitHandle.DangerousGetHandle());

                GCHandle pin = GCHandle.Alloc(sendBuf, GCHandleType.Pinned);
                try
                {
                    uint written;
                    bool ok = WriteFile(_handle, pin.AddrOfPinnedObject(), (uint)count, out written, _writeOvPtr);
                    if (!ok)
                    {
                        int err = Marshal.GetLastWin32Error();
                        if (err == ERROR_IO_PENDING)
                        {
                            if (!GetOverlappedResult(_handle, _writeOvPtr, out written, true))
                            {
                                int ovErr = Marshal.GetLastWin32Error();
                                throw new Win32Exception(ovErr, string.Format("WriteFile overlapped failed (err {0})", ovErr));
                            }
                        }
                        else
                        {
                            throw new Win32Exception(err, string.Format("WriteFile failed (err {0})", err));
                        }
                    }
                    if (flush)
                    {
                        FlushFileBuffers(_handle);
                    }
                    return (int)written;
                }
                finally
                {
                    pin.Free();
                }
            }
        }

        private void RxLoop()
        {
            byte[] rxBuf = new byte[65536];
            GCHandle rxPin = GCHandle.Alloc(rxBuf, GCHandleType.Pinned);
            IntPtr rxBufPtr = rxPin.AddrOfPinnedObject();
            IntPtr ovPtr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(NativeOverlapped)));
            WaitHandle[] waits = new WaitHandle[] { _readEvent, _stopEvent };

            try
            {
                while (!_closed)
                {
                    _readEvent.Reset();
                    ResetOverlapped(ovPtr, _readEvent.SafeWaitHandle.DangerousGetHandle());

                    uint bytesRead;
                    bool ok = ReadFile(_handle, rxBufPtr, (uint)rxBuf.Length, out bytesRead, ovPtr);
                    if (!ok)
                    {
                        int err = Marshal.GetLastWin32Error();
                        if (err == ERROR_IO_PENDING)
                        {
                            int idx = WaitHandle.WaitAny(waits);
                            if (idx == 1 || _closed)
                            {
                                // MUST cancel and wait for kernel IRP completion BEFORE unpinning rxBuf or freeing ovPtr!
                                try { CancelIoEx(_handle, ovPtr); } catch { }
                                uint dummy;
                                try { GetOverlappedResult(_handle, ovPtr, out dummy, true); } catch { }
                                break;
                            }
                            if (!GetOverlappedResult(_handle, ovPtr, out bytesRead, true))
                            {
                                int ovErr = Marshal.GetLastWin32Error();
                                if (ovErr == ERROR_OPERATION_ABORTED || _closed) break;
                                TriggerDisconnect(string.Format("Serial read error (Win32 {0})", ovErr));
                                break;
                            }
                        }
                        else if (err == ERROR_OPERATION_ABORTED || _closed)
                        {
                            break;
                        }
                        else
                        {
                            TriggerDisconnect(string.Format("Serial read failed (Win32 {0})", err));
                            break;
                        }
                    }

                    if (bytesRead > 0 && !_closed)
                    {
                        ulong ts = HighResClock.NowUs();
                        Action<byte[], int, ulong> handler = OnBytesReceived;
                        if (handler != null)
                        {
                            handler(rxBuf, (int)bytesRead, ts);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (!_closed) TriggerDisconnect("RX exception: " + ex.Message);
            }
            finally
            {
                Marshal.FreeHGlobal(ovPtr);
                rxPin.Free();
            }
        }

        private void PinMonitorLoop()
        {
            IntPtr ovPtr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(NativeOverlapped)));
            IntPtr evtMaskPtr = Marshal.AllocHGlobal(4);
            WaitHandle[] waits = new WaitHandle[] { _pinEvent, _stopEvent };
            try
            {
                while (!_closed)
                {
                    _pinEvent.Reset();
                    Marshal.WriteInt32(evtMaskPtr, 0);
                    ResetOverlapped(ovPtr, _pinEvent.SafeWaitHandle.DangerousGetHandle());

                    bool ok = WaitCommEvent(_handle, evtMaskPtr, ovPtr);
                    if (!ok)
                    {
                        int err = Marshal.GetLastWin32Error();
                        if (err == ERROR_IO_PENDING)
                        {
                            int idx = WaitHandle.WaitAny(waits);
                            if (idx == 1 || _closed)
                            {
                                // MUST cancel and wait for kernel IRP completion BEFORE freeing ovPtr/evtMaskPtr!
                                try { CancelIoEx(_handle, ovPtr); } catch { }
                                uint dummy;
                                try { GetOverlappedResult(_handle, ovPtr, out dummy, true); } catch { }
                                break;
                            }
                            uint dummy2;
                            if (!GetOverlappedResult(_handle, ovPtr, out dummy2, true))
                            {
                                if (_closed) break;
                                Thread.Sleep(20);
                                continue;
                            }
                        }
                        else
                        {
                            if (_closed) break;
                            // Some USB-TTL drivers don't support WaitCommEvent cleanly; fall back gently
                            Thread.Sleep(50);
                            continue;
                        }
                    }

                    if (_closed) break;
                    byte nowPins = ReadPins();
                    byte prevPins = (byte)_lastPinMask;
                    byte changed = (byte)(nowPins ^ prevPins);
                    if (changed != 0)
                    {
                        _lastPinMask = nowPins;
                        _pinChangedSignal.Set();
                        ulong ts = HighResClock.NowUs();
                        Action<byte, byte, ulong> handler = OnPinsChanged;
                        if (handler != null) handler(nowPins, changed, ts);
                    }
                }
            }
            catch
            {
                // Pin monitoring is best-effort; ignore exit exceptions
            }
            finally
            {
                Marshal.FreeHGlobal(evtMaskPtr);
                Marshal.FreeHGlobal(ovPtr);
            }
        }

        private void TriggerDisconnect(string reason)
        {
            if (_closed) return;
            _closed = true;
            try { _stopEvent.Set(); } catch { }
            Action<string> handler = OnDisconnected;
            if (handler != null) handler(reason);
        }

        public void Dispose()
        {
            lock (_disposeLock)
            {
                if (_disposed) return;
                _disposed = true;
                bool hadHandle = (_handle != null && !_handle.IsInvalid && !_handle.IsClosed);
                _closed = true;

                // Cancel pending overlapped I/O first so RX/Pin threads wake cleanly and complete IRPs
                if (hadHandle)
                {
                    try { CancelIoEx(_handle, IntPtr.Zero); } catch { }
                }
                try { _stopEvent.Set(); } catch { }
                try { _pinChangedSignal.Set(); } catch { }

                if (_rxThread != null && Thread.CurrentThread != _rxThread)
                {
                    try { _rxThread.Join(1000); } catch { }
                }
                if (_pinThread != null && Thread.CurrentThread != _pinThread)
                {
                    try { _pinThread.Join(1000); } catch { }
                }

                lock (_writeLock)
                {
                    if (_handle != null && !_handle.IsClosed)
                    {
                        try { _handle.Dispose(); } catch { }
                        _handle = null;
                        if (hadHandle) Win32TimerResolution.Release1Ms();
                    }
                    if (_writeOvPtr != IntPtr.Zero)
                    {
                        Marshal.FreeHGlobal(_writeOvPtr);
                        _writeOvPtr = IntPtr.Zero;
                    }
                }

                try { _writeEvent.Dispose(); } catch { }
                try { _readEvent.Dispose(); } catch { }
                try { _pinEvent.Dispose(); } catch { }
                try { _stopEvent.Dispose(); } catch { }
                try { _pinChangedSignal.Dispose(); } catch { }
            }
        }
    }

    /// <summary>
    /// Fast Win32 SetupAPI + Registry COM port discovery with VID/PID, chipset detection,
    /// and FTDI LatencyTimer diagnostics (never blocks on slow WMI queries).
    /// </summary>
    public static class SerialPortDiscovery
    {
        private static readonly Guid GUID_DEVINTERFACE_COMPORT = new Guid("86E0D1E0-8089-11D0-9CE4-08003E301F73");
        private const uint DIGCF_PRESENT = 0x02;
        private const uint DIGCF_DEVICEINTERFACE = 0x10;
        private const uint SPDRP_FRIENDLYNAME = 0x0C;
        private const uint SPDRP_MFG = 0x0B;
        private const uint SPDRP_HARDWAREID = 0x01;
        private const uint SPDRP_DEVICEDESC = 0x00;
        private const uint DICS_FLAG_GLOBAL = 0x01;
        private const uint DIREG_DEV = 0x01;
        private const uint KEY_READ = 0x20019;

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVINFO_DATA
        {
            public uint cbSize;
            public Guid ClassGuid;
            public uint DevInst;
            public IntPtr Reserved;
        }

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevs(
            ref Guid ClassGuid,
            string Enumerator,
            IntPtr hwndParent,
            uint Flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInfo(
            IntPtr DeviceInfoSet,
            uint MemberIndex,
            ref SP_DEVINFO_DATA DeviceInfoData);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiGetDeviceRegistryProperty(
            IntPtr DeviceInfoSet,
            ref SP_DEVINFO_DATA DeviceInfoData,
            uint Property,
            out uint PropertyRegDataType,
            byte[] PropertyBuffer,
            uint PropertyBufferSize,
            out uint RequiredSize);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern IntPtr SetupDiOpenDevRegKey(
            IntPtr DeviceInfoSet,
            ref SP_DEVINFO_DATA DeviceInfoData,
            uint Scope,
            uint HwProfile,
            uint KeyType,
            uint samDesired);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int RegQueryValueExW(
            IntPtr hKey,
            string lpValueName,
            IntPtr lpReserved,
            out uint lpType,
            byte[] lpData,
            ref uint lpcbData);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern int RegCloseKey(IntPtr hKey);

        public static List<SerialPortInfo> ListPorts(bool includeVirtual)
        {
            Dictionary<string, SerialPortInfo> map = new Dictionary<string, SerialPortInfo>(StringComparer.OrdinalIgnoreCase);

            // 1) SetupAPI enumeration (rich metadata + FTDI LatencyTimer)
            Guid g = GUID_DEVINTERFACE_COMPORT;
            IntPtr devInfo = SetupDiGetClassDevs(ref g, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if (devInfo != IntPtr.Zero && devInfo != new IntPtr(-1))
            {
                try
                {
                    uint idx = 0;
                    SP_DEVINFO_DATA data = new SP_DEVINFO_DATA();
                    data.cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVINFO_DATA));
                    while (SetupDiEnumDeviceInfo(devInfo, idx++, ref data))
                    {
                        string portName = null;
                        int latencyTimer = -1;

                        IntPtr hKey = SetupDiOpenDevRegKey(devInfo, ref data, DICS_FLAG_GLOBAL, 0, DIREG_DEV, KEY_READ);
                        if (hKey != IntPtr.Zero && hKey != new IntPtr(-1))
                        {
                            try
                            {
                                portName = ReadRegString(hKey, "PortName");
                                latencyTimer = ReadRegDword(hKey, "LatencyTimer");
                            }
                            finally
                            {
                                RegCloseKey(hKey);
                            }
                        }

                        if (string.IsNullOrEmpty(portName) || !portName.StartsWith("COM", StringComparison.OrdinalIgnoreCase))
                            continue;

                        string friendly = GetDevPropString(devInfo, ref data, SPDRP_FRIENDLYNAME);
                        if (string.IsNullOrEmpty(friendly)) friendly = GetDevPropString(devInfo, ref data, SPDRP_DEVICEDESC);
                        string mfg = GetDevPropString(devInfo, ref data, SPDRP_MFG);
                        string hwId = GetDevPropString(devInfo, ref data, SPDRP_HARDWAREID);

                        SerialPortInfo info = new SerialPortInfo();
                        info.Path = portName;
                        info.FriendlyName = friendly ?? portName;
                        info.Manufacturer = mfg ?? "";
                        info.HardwareId = hwId ?? "";
                        ExtractVidPid(info.HardwareId, out info.VendorId, out info.ProductId);
                        info.Chipset = DetectChipset(info.VendorId, info.FriendlyName, info.Manufacturer);
                        info.FtdiLatencyMs = latencyTimer;
                        info.IsVirtual = false;

                        map[portName] = info;
                    }
                }
                finally
                {
                    SetupDiDestroyDeviceInfoList(devInfo);
                }
            }

            // 2) Fallback: HKLM\HARDWARE\DEVICEMAP\SERIALCOMM catches virtual/legacy ports
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM"))
                {
                    if (key != null)
                    {
                        foreach (string valName in key.GetValueNames())
                        {
                            string com = key.GetValue(valName) as string;
                            if (!string.IsNullOrEmpty(com) && !map.ContainsKey(com))
                            {
                                SerialPortInfo info = new SerialPortInfo();
                                info.Path = com;
                                info.FriendlyName = com + " (" + valName + ")";
                                info.Manufacturer = "";
                                info.HardwareId = valName;
                                info.VendorId = "";
                                info.ProductId = "";
                                info.Chipset = "Unknown";
                                info.FtdiLatencyMs = -1;
                                info.IsVirtual = false;
                                map[com] = info;
                            }
                        }
                    }
                }
            }
            catch { }

            List<SerialPortInfo> list = new List<SerialPortInfo>(map.Values);
            list.Sort(delegate(SerialPortInfo a, SerialPortInfo b)
            {
                return CompareComNames(a.Path, b.Path);
            });

            if (includeVirtual)
            {
                SerialPortInfo virt = new SerialPortInfo();
                virt.Path = "VIRTUAL_LOOPBACK";
                virt.FriendlyName = "Built-in Virtual Loopback (Benchmark / Test)";
                virt.Manufacturer = "UsbSerialBridge";
                virt.HardwareId = "VIRTUAL\\LOOPBACK";
                virt.VendorId = "0000";
                virt.ProductId = "0001";
                virt.Chipset = "Virtual";
                virt.FtdiLatencyMs = 0;
                virt.IsVirtual = true;
                list.Add(virt);
            }

            return list;
        }

        private static int CompareComNames(string a, string b)
        {
            int na = 0, nb = 0;
            bool pa = a.Length > 3 && int.TryParse(a.Substring(3), out na);
            bool pb = b.Length > 3 && int.TryParse(b.Substring(3), out nb);
            if (pa && pb) return na.CompareTo(nb);
            return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
        }

        private static string GetDevPropString(IntPtr devInfo, ref SP_DEVINFO_DATA data, uint prop)
        {
            uint regType, reqSize;
            byte[] buf = new byte[1024];
            if (!SetupDiGetDeviceRegistryProperty(devInfo, ref data, prop, out regType, buf, (uint)buf.Length, out reqSize))
                return null;
            if (reqSize <= 2) return null;
            string s = Encoding.Unicode.GetString(buf, 0, (int)Math.Min(reqSize, (uint)buf.Length));
            int nul = s.IndexOf('\0');
            return nul >= 0 ? s.Substring(0, nul) : s;
        }

        private static string ReadRegString(IntPtr hKey, string valueName)
        {
            uint type;
            uint len = 256;
            byte[] buf = new byte[len];
            int rc = RegQueryValueExW(hKey, valueName, IntPtr.Zero, out type, buf, ref len);
            if (rc != 0 || len < 2) return null;
            string s = Encoding.Unicode.GetString(buf, 0, (int)len);
            int nul = s.IndexOf('\0');
            return nul >= 0 ? s.Substring(0, nul) : s;
        }

        private static int ReadRegDword(IntPtr hKey, string valueName)
        {
            uint type;
            uint len = 4;
            byte[] buf = new byte[4];
            int rc = RegQueryValueExW(hKey, valueName, IntPtr.Zero, out type, buf, ref len);
            if (rc != 0 || len < 4) return -1;
            return BitConverter.ToInt32(buf, 0);
        }

        private static void ExtractVidPid(string hwId, out string vid, out string pid)
        {
            vid = "";
            pid = "";
            if (string.IsNullOrEmpty(hwId)) return;
            string up = hwId.ToUpperInvariant();
            int vi = up.IndexOf("VID_");
            if (vi >= 0 && vi + 8 <= up.Length) vid = up.Substring(vi + 4, 4);
            int pi = up.IndexOf("PID_");
            if (pi >= 0 && pi + 8 <= up.Length) pid = up.Substring(pi + 4, 4);
        }

        private static string DetectChipset(string vid, string friendly, string mfg)
        {
            string v = (vid ?? "").ToUpperInvariant();
            if (v == "0403") return "FTDI";
            if (v == "10C4") return "Silicon Labs CP210x";
            if (v == "1A86") return "WCH CH340/CH341";
            if (v == "067B") return "Prolific PL2303";
            if (v == "0483") return "STMicroelectronics USB-CDC";
            if (v == "2341" || v == "2A03") return "Arduino USB-CDC";
            if (v == "303A") return "Espressif ESP32 USB-JTAG/CDC";
            if (v == "2E8A") return "Raspberry Pi Pico USB-CDC";
            string all = ((friendly ?? "") + " " + (mfg ?? "")).ToUpperInvariant();
            if (all.Contains("FTDI")) return "FTDI";
            if (all.Contains("CP210")) return "Silicon Labs CP210x";
            if (all.Contains("CH340") || all.Contains("CH341")) return "WCH CH340/CH341";
            return "USB-Serial";
        }
    }
}
