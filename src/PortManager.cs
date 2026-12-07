using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace WebSerialNative
{
    public sealed class FramingOptions
    {
        // "raw" (default, 0 latency), "delimiter", "idleGap"
        public string Mode = "raw";
        public byte[] Delimiter = new byte[] { 0x0A }; // '\n'
        public int IdleGapUs = 2000;   // for "idleGap" mode
        public int CoalesceUs = 0;     // 0 = immediate RT dispatch; >0 = high-throughput batching
        public int MaxFrameBytes = 16384;
    }

    public sealed class TxPolicyOptions
    {
        // Minimum spacing between consecutive serial writes in microseconds (0 = immediate, no delay)
        public int MinGapUs = 0;
        // Optional maximum bytes per write call (0 = write whole buffer as-is)
        public int MaxChunkBytes = 0;
    }

    public sealed class ManagedPort : IDisposable
    {
        public readonly byte PortId;
        public readonly string Path;
        public readonly bool IsVirtual;
        public readonly SerialOpenOptions Options;
        public FramingOptions Framing;
        public TxPolicyOptions TxPolicy;

        private readonly NativeSerialPort _native;
        private readonly object _rxLock = new object();
        private byte[] _rxAccum = new byte[65536];
        private int _rxAccumLen = 0;
        private ulong _rxFirstByteUs = 0;
        private ulong _rxLastByteUs = 0;

        private Thread _flushThread;
        private readonly ManualResetEventSlim _flushWake = new ManualResetEventSlim(false);
        private volatile bool _closed = false;
        private ulong _lastTxEndUs = 0;

        // Per-port dedicated TX queue (prevents browser write bursts from blocking WS reader)
        private sealed class TxItem
        {
            public byte[] Data;
            public int Offset;
            public int Count;
            public byte Flags;
            public byte Seq;
            public int SettleUs;
            public int TimeoutMs;
            public string ClientId;
        }

        private readonly ConcurrentQueue<TxItem> _txQueue = new ConcurrentQueue<TxItem>();
        private readonly ManualResetEventSlim _txWake = new ManualResetEventSlim(false);
        private Thread _txThread;

        // Subscribers (WebSocket client IDs)
        private readonly HashSet<string> _subscribers = new HashSet<string>();
        private readonly object _subLock = new object();

        // Stats (atomic)
        public long RxBytes;
        public long TxBytes;
        public long RxFrames;
        public long TxFrames;
        public long TxErrors;
        public ulong OpenedAtUs;

        public event Action<ManagedPort, byte[], int, ulong> OnFrameReady;
        public event Action<ManagedPort, byte, byte, ulong> OnPinsChanged;
        public event Action<ManagedPort, string, byte, byte, uint, uint> OnTxAck;
        public event Action<ManagedPort, string> OnClosed;

        // txFlags bit masks
        public const byte TX_FLAG_FLUSH = 0x01;
        public const byte TX_FLAG_WAIT_CTS = 0x02;
        public const byte TX_FLAG_WAIT_DSR = 0x04;
        public const byte TX_FLAG_INVERT_PIN = 0x08;
        public const byte TX_FLAG_ACK = 0x10;

        public ManagedPort(byte portId, string path, SerialOpenOptions options, FramingOptions framing, TxPolicyOptions txPolicy)
        {
            PortId = portId;
            Path = path;
            Options = options ?? new SerialOpenOptions();
            Framing = framing ?? new FramingOptions();
            TxPolicy = txPolicy ?? new TxPolicyOptions();
            IsVirtual = string.Equals(path, "VIRTUAL_LOOPBACK", StringComparison.OrdinalIgnoreCase);
            OpenedAtUs = HighResClock.NowUs();

            if (!IsVirtual)
            {
                _native = new NativeSerialPort(path);
                _native.OnBytesReceived += HandleRawBytes;
                _native.OnPinsChanged += HandlePinsChanged;
                _native.OnDisconnected += HandleNativeDisconnect;
                _native.Open(Options);
            }

            _txThread = new Thread(TxLoop);
            _txThread.IsBackground = true;
            _txThread.Name = "PortTX-" + path;
            _txThread.Priority = ThreadPriority.Highest;
            _txThread.Start();

            _flushThread = new Thread(FlushLoop);
            _flushThread.IsBackground = true;
            _flushThread.Name = "PortFlush-" + path;
            _flushThread.Priority = ThreadPriority.AboveNormal;
            _flushThread.Start();
        }

        public void AddSubscriber(string clientId)
        {
            lock (_subLock) { _subscribers.Add(clientId); }
        }

        public bool RemoveSubscriber(string clientId)
        {
            lock (_subLock)
            {
                _subscribers.Remove(clientId);
                return _subscribers.Count == 0;
            }
        }

        public List<string> GetSubscribersSnapshot()
        {
            lock (_subLock) { return new List<string>(_subscribers); }
        }

        public void UpdateFraming(FramingOptions framing)
        {
            if (framing == null) return;
            lock (_rxLock)
            {
                Framing = framing;
            }
            _flushWake.Set();
        }

        public void UpdateTxPolicy(TxPolicyOptions txPolicy)
        {
            if (txPolicy == null) return;
            TxPolicy = txPolicy;
        }

        public byte ReadPins()
        {
            if (IsVirtual) return 0; // CTS/DSR idle (HIGH => asserted=0)
            return _native != null ? _native.ReadPins() : (byte)0;
        }

        public void SetControlPins(bool? dtr, bool? rts, bool? brk)
        {
            if (IsVirtual) return;
            if (_native != null) _native.SetControlPins(dtr, rts, brk);
        }

        public void Purge(bool rx, bool tx)
        {
            if (rx)
            {
                lock (_rxLock) { _rxAccumLen = 0; }
            }
            if (!IsVirtual && _native != null)
            {
                _native.Purge(rx, tx);
            }
        }

        public void EnqueueTx(string clientId, byte[] data, int offset, int count, byte flags, byte seq, int settleUs, int timeoutMs)
        {
            if (_closed || count <= 0) return;

            // Fast path: if queue is empty and no pin wait is needed, write directly?
            // Keeping a dedicated TX thread preserves strict FIFO ordering while waking in ~10us via ManualResetEventSlim.
            byte[] copy = new byte[count];
            Buffer.BlockCopy(data, offset, copy, 0, count);

            TxItem item = new TxItem();
            item.Data = copy;
            item.Offset = 0;
            item.Count = count;
            item.Flags = flags;
            item.Seq = seq;
            item.SettleUs = settleUs;
            item.TimeoutMs = timeoutMs > 0 ? timeoutMs : 300;
            item.ClientId = clientId;

            _txQueue.Enqueue(item);
            _txWake.Set();
        }

        private void TxLoop()
        {
            try
            {
                while (!_closed)
                {
                    TxItem item;
                    while (_txQueue.TryDequeue(out item))
                    {
                        if (_closed) return;
                        ProcessTxItem(item);
                    }
                    _txWake.Reset();
                    if (!_txQueue.IsEmpty) continue;
                    _txWake.Wait(50);
                }
            }
            catch (ObjectDisposedException) { }
        }

        private void ProcessTxItem(TxItem item)
        {
            ulong t0 = HighResClock.NowUs();
            uint waitUs = 0;
            uint writeUs = 0;
            byte status = 0; // 0 = OK, 1 = PIN_TIMEOUT, 2 = WRITE_ERROR

            try
            {
                bool waitCts = (item.Flags & TX_FLAG_WAIT_CTS) != 0;
                bool waitDsr = (item.Flags & TX_FLAG_WAIT_DSR) != 0;

                if (!IsVirtual && (waitCts || waitDsr))
                {
                    byte pinBit = waitDsr ? NativeSerialPort.PIN_DSR : NativeSerialPort.PIN_CTS;
                    // Default: activeHigh = true (like E220 AUX: ready when pin HIGH).
                    // TX_FLAG_INVERT_PIN flips it to activeHigh = false.
                    bool activeHigh = (item.Flags & TX_FLAG_INVERT_PIN) == 0;
                    bool ok = _native.WaitForPinReady(pinBit, activeHigh, item.TimeoutMs, item.SettleUs);
                    ulong tAfterWait = HighResClock.NowUs();
                    waitUs = (uint)Math.Min(uint.MaxValue, tAfterWait - t0);
                    if (!ok)
                    {
                        status = 1; // timeout
                        Interlocked.Increment(ref TxErrors);
                        EmitTxAck(item, status, waitUs, 0);
                        return;
                    }
                }
                else if (item.SettleUs > 0)
                {
                    HighResClock.SpinWaitUs(item.SettleUs);
                    waitUs = (uint)Math.Min(uint.MaxValue, HighResClock.NowUs() - t0);
                }

                ulong tWriteStart = HighResClock.NowUs();
                TxPolicyOptions policy = TxPolicy;
                int minGapUs = policy != null ? Math.Max(0, policy.MinGapUs) : 0;
                int maxChunkBytes = policy != null ? Math.Max(0, policy.MaxChunkBytes) : 0;
                bool flush = (item.Flags & TX_FLAG_FLUSH) != 0;

                WriteWithPolicy(item.Data, item.Offset, item.Count, flush, minGapUs, maxChunkBytes);
                writeUs = (uint)Math.Min(uint.MaxValue, HighResClock.NowUs() - tWriteStart);
            }
            catch
            {
                status = 2; // write error
                Interlocked.Increment(ref TxErrors);
            }

            if ((item.Flags & TX_FLAG_ACK) != 0 || status != 0)
            {
                EmitTxAck(item, status, waitUs, writeUs);
            }
        }

        private void WriteWithPolicy(byte[] data, int offset, int count, bool flush, int minGapUs, int maxChunkBytes)
        {
            // Ultra-fast path: no chunking and no inter-write pacing
            if (minGapUs <= 0 && maxChunkBytes <= 0)
            {
                WriteChunkOnce(data, offset, count, flush);
                return;
            }

            int pos = 0;
            while (pos < count && !_closed)
            {
                int chunkLen = count - pos;
                if (maxChunkBytes > 0 && chunkLen > maxChunkBytes)
                {
                    chunkLen = maxChunkBytes;
                }

                if (minGapUs > 0 && _lastTxEndUs > 0)
                {
                    ulong now = HighResClock.NowUs();
                    ulong target = _lastTxEndUs + (ulong)minGapUs;
                    if (now < target)
                    {
                        HighResClock.SpinWaitUs((int)Math.Min(int.MaxValue, (long)(target - now)));
                    }
                }

                WriteChunkOnce(data, offset + pos, chunkLen, flush);
                _lastTxEndUs = HighResClock.NowUs();
                pos += chunkLen;
            }
        }

        private void WriteChunkOnce(byte[] data, int offset, int count, bool flush)
        {
            if (IsVirtual)
            {
                byte[] echo;
                if (offset == 0 && count == data.Length)
                {
                    echo = data;
                }
                else
                {
                    echo = new byte[count];
                    Buffer.BlockCopy(data, offset, echo, 0, count);
                }
                Interlocked.Add(ref TxBytes, count);
                Interlocked.Increment(ref TxFrames);
                HandleRawBytes(echo, count, HighResClock.NowUs());
            }
            else
            {
                _native.Write(data, offset, count, flush);
                Interlocked.Add(ref TxBytes, count);
                Interlocked.Increment(ref TxFrames);
            }
        }

        private void EmitTxAck(TxItem item, byte status, uint waitUs, uint writeUs)
        {
            Action<ManagedPort, string, byte, byte, uint, uint> cb = OnTxAck;
            if (cb != null) cb(this, item.ClientId, status, item.Seq, waitUs, writeUs);
        }

        private void HandlePinsChanged(byte pinMask, byte changedMask, ulong tsUs)
        {
            Action<ManagedPort, byte, byte, ulong> cb = OnPinsChanged;
            if (cb != null) cb(this, pinMask, changedMask, tsUs);
        }

        private void HandleNativeDisconnect(string reason)
        {
            if (_closed) return;
            DisposeInternal(reason);
        }

        private void HandleRawBytes(byte[] buf, int count, ulong tsUs)
        {
            if (_closed || count <= 0) return;
            Interlocked.Add(ref RxBytes, count);

            FramingOptions f = Framing;

            // FASTEST POSSIBLE PATH: raw mode with 0us coalescing -> zero extra locking/buffering!
            if (string.Equals(f.Mode, "raw", StringComparison.OrdinalIgnoreCase) && f.CoalesceUs <= 0)
            {
                Interlocked.Increment(ref RxFrames);
                Action<ManagedPort, byte[], int, ulong> cb = OnFrameReady;
                if (cb != null) cb(this, buf, count, tsUs);
                return;
            }

            // Framed or coalesced path
            List<byte[]> readyFrames = null;
            lock (_rxLock)
            {
                EnsureAccumCapacity(_rxAccumLen + count);
                if (_rxAccumLen == 0) _rxFirstByteUs = tsUs;
                Buffer.BlockCopy(buf, 0, _rxAccum, _rxAccumLen, count);
                _rxAccumLen += count;
                _rxLastByteUs = tsUs;

                int maxChunk = Math.Max(64, f.MaxFrameBytes);

                if (string.Equals(f.Mode, "delimiter", StringComparison.OrdinalIgnoreCase) && f.Delimiter != null && f.Delimiter.Length > 0)
                {
                    int searchFrom = 0;
                    int delimLen = f.Delimiter.Length;
                    while (_rxAccumLen >= delimLen)
                    {
                        int idx = IndexOfBytes(_rxAccum, searchFrom, _rxAccumLen, f.Delimiter);
                        if (idx < 0)
                        {
                            if (_rxAccumLen >= maxChunk)
                            {
                                byte[] forced = ExtractPrefix(_rxAccumLen);
                                if (readyFrames == null) readyFrames = new List<byte[]>();
                                readyFrames.Add(forced);
                            }
                            break;
                        }
                        int frameLen = idx + delimLen;
                        byte[] frame = ExtractPrefix(frameLen);
                        if (readyFrames == null) readyFrames = new List<byte[]>();
                        readyFrames.Add(frame);
                        searchFrom = 0;
                    }
                }
                else
                {
                    // raw+coalesce OR idleGap
                    if (_rxAccumLen >= maxChunk)
                    {
                        byte[] frame = ExtractPrefix(_rxAccumLen);
                        if (readyFrames == null) readyFrames = new List<byte[]>();
                        readyFrames.Add(frame);
                    }
                    else
                    {
                        _flushWake.Set();
                    }
                }
            }

            if (readyFrames != null)
            {
                Action<ManagedPort, byte[], int, ulong> cb = OnFrameReady;
                for (int i = 0; i < readyFrames.Count; i++)
                {
                    Interlocked.Increment(ref RxFrames);
                    if (cb != null) cb(this, readyFrames[i], readyFrames[i].Length, tsUs);
                }
            }
        }

        private void FlushLoop()
        {
            try
            {
                while (!_closed)
                {
                    _flushWake.Wait(20);
                    _flushWake.Reset();
                    if (_closed) break;

                for (;;)
                {
                    if (_closed) break;
                    byte[] toEmit = null;
                    ulong emitTs = 0;
                    int sleepUs = -1;

                    lock (_rxLock)
                    {
                        if (_rxAccumLen <= 0) break;

                        FramingOptions f = Framing;
                        ulong now = HighResClock.NowUs();

                        if (string.Equals(f.Mode, "idleGap", StringComparison.OrdinalIgnoreCase))
                        {
                            int gapUs = Math.Max(200, f.IdleGapUs);
                            long elapsed = (long)(now - _rxLastByteUs);
                            if (elapsed >= gapUs)
                            {
                                toEmit = ExtractPrefix(_rxAccumLen);
                                emitTs = _rxLastByteUs;
                            }
                            else
                            {
                                sleepUs = (int)(gapUs - elapsed);
                            }
                        }
                        else if (string.Equals(f.Mode, "raw", StringComparison.OrdinalIgnoreCase) && f.CoalesceUs > 0)
                        {
                            long elapsed = (long)(now - _rxFirstByteUs);
                            if (elapsed >= f.CoalesceUs)
                            {
                                toEmit = ExtractPrefix(_rxAccumLen);
                                emitTs = _rxLastByteUs;
                            }
                            else
                            {
                                sleepUs = (int)(f.CoalesceUs - elapsed);
                            }
                        }
                        else
                        {
                            break;
                        }
                    }

                    if (toEmit != null)
                    {
                        Interlocked.Increment(ref RxFrames);
                        Action<ManagedPort, byte[], int, ulong> cb = OnFrameReady;
                        if (cb != null) cb(this, toEmit, toEmit.Length, emitTs);
                        break;
                    }
                    else if (sleepUs > 0)
                    {
                        HighResClock.SpinWaitUs(Math.Min(sleepUs, 5000));
                    }
                    else
                    {
                        break;
                    }
                }
            }
            }
            catch (ObjectDisposedException) { }
        }

        private void EnsureAccumCapacity(int needed)
        {
            if (_rxAccum.Length >= needed) return;
            int newCap = Math.Max(needed, _rxAccum.Length * 2);
            byte[] next = new byte[newCap];
            if (_rxAccumLen > 0) Buffer.BlockCopy(_rxAccum, 0, next, 0, _rxAccumLen);
            _rxAccum = next;
        }

        private byte[] ExtractPrefix(int len)
        {
            byte[] outBuf = new byte[len];
            Buffer.BlockCopy(_rxAccum, 0, outBuf, 0, len);
            int rem = _rxAccumLen - len;
            if (rem > 0) Buffer.BlockCopy(_rxAccum, len, _rxAccum, 0, rem);
            _rxAccumLen = rem;
            return outBuf;
        }

        private static int IndexOfBytes(byte[] haystack, int start, int length, byte[] needle)
        {
            int limit = length - needle.Length;
            byte first = needle[0];
            for (int i = start; i <= limit; i++)
            {
                if (haystack[i] != first) continue;
                bool match = true;
                for (int j = 1; j < needle.Length; j++)
                {
                    if (haystack[i + j] != needle[j]) { match = false; break; }
                }
                if (match) return i;
            }
            return -1;
        }

        private void DisposeInternal(string reason)
        {
            if (_closed) return;
            _closed = true;
            try { _txWake.Set(); } catch { }
            try { _flushWake.Set(); } catch { }

            if (_native != null)
            {
                try { _native.Dispose(); } catch { }
            }

            if (_txThread != null && Thread.CurrentThread != _txThread)
            {
                try { _txThread.Join(300); } catch { }
            }
            if (_flushThread != null && Thread.CurrentThread != _flushThread)
            {
                try { _flushThread.Join(300); } catch { }
            }

            Action<ManagedPort, string> cb = OnClosed;
            if (cb != null) cb(this, reason);

            try { _txWake.Dispose(); } catch { }
            try { _flushWake.Dispose(); } catch { }
        }

        public void Dispose()
        {
            DisposeInternal("closed");
        }
    }

    public sealed class PortManager : IDisposable
    {
        private readonly object _lock = new object();
        private readonly Dictionary<byte, ManagedPort> _byId = new Dictionary<byte, ManagedPort>();
        private readonly Dictionary<string, ManagedPort> _byPath = new Dictionary<string, ManagedPort>(StringComparer.OrdinalIgnoreCase);
        private byte _nextPortId = 1;

        public event Action<ManagedPort, byte[], int, ulong> OnPortData;
        public event Action<ManagedPort, byte, byte, ulong> OnPortPins;
        public event Action<ManagedPort, string, byte, byte, uint, uint> OnPortTxAck;
        public event Action<ManagedPort, string> OnPortClosed;

        public ManagedPort OpenOrAttach(string clientId, string path, SerialOpenOptions opt, FramingOptions framing, TxPolicyOptions txPolicy)
        {
            lock (_lock)
            {
                ManagedPort existing;
                if (_byPath.TryGetValue(path, out existing))
                {
                    existing.AddSubscriber(clientId);
                    if (framing != null) existing.UpdateFraming(framing);
                    if (txPolicy != null) existing.UpdateTxPolicy(txPolicy);
                    return existing;
                }

                byte portId = AllocatePortId();
                ManagedPort mp = new ManagedPort(portId, path, opt, framing, txPolicy);
                mp.AddSubscriber(clientId);
                mp.OnFrameReady += HandlePortData;
                mp.OnPinsChanged += HandlePortPins;
                mp.OnTxAck += HandlePortTxAck;
                mp.OnClosed += HandlePortClosed;

                _byId[portId] = mp;
                _byPath[path] = mp;
                return mp;
            }
        }

        public ManagedPort GetById(byte portId)
        {
            lock (_lock)
            {
                ManagedPort mp;
                return _byId.TryGetValue(portId, out mp) ? mp : null;
            }
        }

        public ManagedPort GetByPath(string path)
        {
            lock (_lock)
            {
                ManagedPort mp;
                return _byPath.TryGetValue(path, out mp) ? mp : null;
            }
        }

        public List<ManagedPort> GetOpenPortsSnapshot()
        {
            lock (_lock) { return new List<ManagedPort>(_byId.Values); }
        }

        public bool DetachOrClose(string clientId, byte portId, bool forceClose)
        {
            ManagedPort toClose = null;
            lock (_lock)
            {
                ManagedPort mp;
                if (!_byId.TryGetValue(portId, out mp)) return false;
                bool empty = mp.RemoveSubscriber(clientId);
                if (empty || forceClose)
                {
                    _byId.Remove(portId);
                    _byPath.Remove(mp.Path);
                    toClose = mp;
                }
            }
            if (toClose != null) toClose.Dispose();
            return true;
        }

        public void OnClientDisconnected(string clientId)
        {
            List<ManagedPort> toClose = new List<ManagedPort>();
            lock (_lock)
            {
                foreach (ManagedPort mp in new List<ManagedPort>(_byId.Values))
                {
                    if (mp.RemoveSubscriber(clientId))
                    {
                        _byId.Remove(mp.PortId);
                        _byPath.Remove(mp.Path);
                        toClose.Add(mp);
                    }
                }
            }
            for (int i = 0; i < toClose.Count; i++) toClose[i].Dispose();
        }

        private byte AllocatePortId()
        {
            for (int tries = 0; tries < 254; tries++)
            {
                byte id = _nextPortId++;
                if (_nextPortId == 0) _nextPortId = 1;
                if (id != 0 && !_byId.ContainsKey(id)) return id;
            }
            throw new InvalidOperationException("No free port IDs (max 254 open ports)");
        }

        private void HandlePortData(ManagedPort port, byte[] buf, int count, ulong tsUs)
        {
            Action<ManagedPort, byte[], int, ulong> cb = OnPortData;
            if (cb != null) cb(port, buf, count, tsUs);
        }

        private void HandlePortPins(ManagedPort port, byte pins, byte changed, ulong tsUs)
        {
            Action<ManagedPort, byte, byte, ulong> cb = OnPortPins;
            if (cb != null) cb(port, pins, changed, tsUs);
        }

        private void HandlePortTxAck(ManagedPort port, string clientId, byte status, byte seq, uint waitUs, uint writeUs)
        {
            Action<ManagedPort, string, byte, byte, uint, uint> cb = OnPortTxAck;
            if (cb != null) cb(port, clientId, status, seq, waitUs, writeUs);
        }

        private void HandlePortClosed(ManagedPort port, string reason)
        {
            lock (_lock)
            {
                _byId.Remove(port.PortId);
                _byPath.Remove(port.Path);
            }
            Action<ManagedPort, string> cb = OnPortClosed;
            if (cb != null) cb(port, reason);
        }

        public void Dispose()
        {
            List<ManagedPort> all;
            lock (_lock)
            {
                all = new List<ManagedPort>(_byId.Values);
                _byId.Clear();
                _byPath.Clear();
            }
            for (int i = 0; i < all.Count; i++) all[i].Dispose();
        }
    }
}
