using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace UsbSerialBridge
{
    public sealed class HttpRequestInfo
    {
        public string Method;
        public string Path;
        public string Query;
        public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Ultra-low-latency RFC 6455 WebSocket client backed directly by a raw TCP Socket
    /// with TCP_NODELAY enabled and an isolated async send queue so slow browser tabs
    /// never backpressure the native USB serial RX thread.
    /// </summary>
    public sealed class WsClient : IDisposable
    {
        private const int MAX_QUEUED_BYTES = 8 * 1024 * 1024; // 8 MB safety cap per slow client

        public readonly string Id;
        public readonly string Origin;
        public readonly string Path;
        public readonly string Query;
        private readonly Socket _socket;
        private readonly ConcurrentQueue<byte[]> _sendQueue = new ConcurrentQueue<byte[]>();
        private readonly ManualResetEventSlim _sendWake = new ManualResetEventSlim(false);
        private long _queuedBytes = 0;
        private Thread _sendThread;
        private volatile bool _closed = false;

        public long DroppedFrames;

        public WsClient(string id, string origin, string path, string query, Socket socket)
        {
            Id = id;
            Origin = origin ?? "";
            Path = path ?? "/ws";
            Query = query ?? "";
            _socket = socket;

            _sendThread = new Thread(SendLoop);
            _sendThread.IsBackground = true;
            _sendThread.Name = "WsSend-" + id;
            _sendThread.Priority = ThreadPriority.AboveNormal;
            _sendThread.Start();
        }

        public bool IsOpen { get { return !_closed; } }

        public void SendText(string text)
        {
            if (_closed) return;
            byte[] payload = Encoding.UTF8.GetBytes(text);
            EnqueueFrame(BuildWsFrame(0x81, payload, 0, payload.Length));
        }

        public void SendBinary(byte[] payload, int offset, int count)
        {
            if (_closed) return;
            EnqueueFrame(BuildWsFrame(0x82, payload, offset, count));
        }

        /// <summary>
        /// Enqueue an already-encoded WebSocket wire frame (zero re-encoding when broadcasting to multiple tabs).
        /// </summary>
        public void SendRawFrame(byte[] wireFrame)
        {
            if (_closed || wireFrame == null) return;
            EnqueueFrame(wireFrame);
        }

        public void SendPong(byte[] payload)
        {
            if (_closed) return;
            byte[] p = payload ?? new byte[0];
            EnqueueFrame(BuildWsFrame(0x8A, p, 0, p.Length));
        }

        private void EnqueueFrame(byte[] wireFrame)
        {
            long queued = Interlocked.Add(ref _queuedBytes, wireFrame.Length);
            if (queued > MAX_QUEUED_BYTES)
            {
                Interlocked.Add(ref _queuedBytes, -wireFrame.Length);
                Interlocked.Increment(ref DroppedFrames);
                return;
            }
            _sendQueue.Enqueue(wireFrame);
            _sendWake.Set();
        }

        private void SendLoop()
        {
            try
            {
                while (!_closed)
                {
                    byte[] frame;
                    while (_sendQueue.TryDequeue(out frame))
                    {
                        Interlocked.Add(ref _queuedBytes, -frame.Length);
                        if (_closed) return;
                        SendAll(frame);
                    }
                    _sendWake.Reset();
                    if (!_sendQueue.IsEmpty) continue;
                    _sendWake.Wait(50);
                }
            }
            catch
            {
                Dispose();
            }
        }

        private void SendAll(byte[] data)
        {
            int sent = 0;
            int total = data.Length;
            while (sent < total && !_closed)
            {
                int n = _socket.Send(data, sent, total - sent, SocketFlags.None);
                if (n <= 0) throw new IOException("Socket closed during send");
                sent += n;
            }
        }

        public static byte[] BuildWsFrame(byte firstByte, byte[] payload, int offset, int count)
        {
            int headerLen;
            if (count <= 125) headerLen = 2;
            else if (count <= 65535) headerLen = 4;
            else headerLen = 10;

            byte[] frame = new byte[headerLen + count];
            frame[0] = firstByte;
            if (count <= 125)
            {
                frame[1] = (byte)count;
            }
            else if (count <= 65535)
            {
                frame[1] = 126;
                frame[2] = (byte)((count >> 8) & 0xFF);
                frame[3] = (byte)(count & 0xFF);
            }
            else
            {
                frame[1] = 127;
                ulong len64 = (ulong)count;
                frame[2] = (byte)((len64 >> 56) & 0xFF);
                frame[3] = (byte)((len64 >> 48) & 0xFF);
                frame[4] = (byte)((len64 >> 40) & 0xFF);
                frame[5] = (byte)((len64 >> 32) & 0xFF);
                frame[6] = (byte)((len64 >> 24) & 0xFF);
                frame[7] = (byte)((len64 >> 16) & 0xFF);
                frame[8] = (byte)((len64 >> 8) & 0xFF);
                frame[9] = (byte)(len64 & 0xFF);
            }

            if (count > 0)
            {
                Buffer.BlockCopy(payload, offset, frame, headerLen, count);
            }
            return frame;
        }

        public void Dispose()
        {
            if (_closed) return;
            _closed = true;
            try { _sendWake.Set(); } catch { }
            try { _socket.Shutdown(SocketShutdown.Both); } catch { }
            try { _socket.Close(); } catch { }
            if (_sendThread != null && Thread.CurrentThread != _sendThread)
            {
                try { _sendThread.Join(200); } catch { }
            }
            try { _sendWake.Dispose(); } catch { }
        }
    }

    public sealed class LowLatencyWsServer : IDisposable
    {
        private const string WS_GUID = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

        private readonly IPAddress _bindAddr;
        private readonly int _port;
        private readonly string _authToken;
        private readonly string[] _allowedOrigins;
        private TcpListener _listener;
        private Thread _acceptThread;
        private volatile bool _running = false;
        private int _clientSeq = 0;

        private readonly ConcurrentDictionary<string, WsClient> _clients = new ConcurrentDictionary<string, WsClient>();

        public event Action<WsClient> OnClientConnected;
        public event Action<WsClient> OnClientDisconnected;
        public event Action<WsClient, string> OnTextMessage;
        public event Action<WsClient, byte[], int> OnBinaryMessage;
        public Func<HttpRequestInfo, byte[]> OnHttpRequest;

        public int ClientCount { get { return _clients.Count; } }

        public LowLatencyWsServer(string host, int port, string authToken, string allowOrigin)
        {
            _bindAddr = IPAddress.Parse(host);
            _port = port;
            _authToken = authToken ?? "";
            if (!string.IsNullOrWhiteSpace(allowOrigin))
            {
                string[] parts = allowOrigin.Split(',');
                List<string> cleaned = new List<string>();
                for (int i = 0; i < parts.Length; i++)
                {
                    string s = parts[i].Trim();
                    if (s.Length > 0) cleaned.Add(s);
                }
                _allowedOrigins = cleaned.ToArray();
            }
            else
            {
                _allowedOrigins = new string[0];
            }
        }

        private bool IsOriginAllowed(string origin)
        {
            if (_allowedOrigins.Length == 0) return true;
            if (origin == null) return false;
            for (int i = 0; i < _allowedOrigins.Length; i++)
            {
                if (_allowedOrigins[i] == "*" || string.Equals(_allowedOrigins[i], origin, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        public void Start()
        {
            _listener = new TcpListener(_bindAddr, _port);
            // ExclusiveAddressUse prevents two bridge instances from silently binding the same port on Windows.
            _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ExclusiveAddressUse, true);
            _listener.Start(64);
            _running = true;

            _acceptThread = new Thread(AcceptLoop);
            _acceptThread.IsBackground = true;
            _acceptThread.Name = "WsAccept";
            _acceptThread.Start();
        }

        public WsClient GetClient(string clientId)
        {
            WsClient c;
            return _clients.TryGetValue(clientId, out c) ? c : null;
        }

        public void BroadcastText(string text, Func<WsClient, bool> filter)
        {
            byte[] payload = Encoding.UTF8.GetBytes(text);
            byte[] wire = WsClient.BuildWsFrame(0x81, payload, 0, payload.Length);
            foreach (KeyValuePair<string, WsClient> kv in _clients)
            {
                if (filter == null || filter(kv.Value))
                {
                    kv.Value.SendRawFrame(wire);
                }
            }
        }

        private void AcceptLoop()
        {
            while (_running)
            {
                try
                {
                    Socket sock = _listener.AcceptSocket();
                    sock.NoDelay = true; // CRITICAL: disable Nagle's algorithm!
                    sock.ReceiveBufferSize = 262144;
                    sock.SendBufferSize = 262144;

                    Thread t = new Thread(delegate() { HandleConnection(sock); });
                    t.IsBackground = true;
                    t.Priority = ThreadPriority.AboveNormal;
                    t.Start();
                }
                catch
                {
                    if (!_running) break;
                }
            }
        }

        private void HandleConnection(Socket sock)
        {
            WsClient client = null;
            try
            {
                HttpRequestInfo req = ReadHttpRequest(sock);
                if (req == null)
                {
                    sock.Close();
                    return;
                }

                string upgrade;
                bool isWs = req.Headers.TryGetValue("Upgrade", out upgrade) &&
                            string.Equals(upgrade, "websocket", StringComparison.OrdinalIgnoreCase);

                if (!isWs)
                {
                    HandlePlainHttp(sock, req);
                    return;
                }

                // Optional origin / token check for WebSocket upgrades
                string origin;
                req.Headers.TryGetValue("Origin", out origin);
                if (!IsOriginAllowed(origin))
                {
                    SendHttpSimple(sock, "403 Forbidden", "text/plain", Encoding.UTF8.GetBytes("Origin not allowed"));
                    return;
                }

                if (!string.IsNullOrEmpty(_authToken))
                {
                    string qTok = ExtractQueryParam(req.Query, "token");
                    string hTok;
                    req.Headers.TryGetValue("X-Bridge-Token", out hTok);
                    if (!string.Equals(qTok, _authToken, StringComparison.Ordinal) &&
                        !string.Equals(hTok, _authToken, StringComparison.Ordinal))
                    {
                        SendHttpSimple(sock, "401 Unauthorized", "text/plain", Encoding.UTF8.GetBytes("Invalid token"));
                        return;
                    }
                }

                string wsKey;
                if (!req.Headers.TryGetValue("Sec-WebSocket-Key", out wsKey) || string.IsNullOrEmpty(wsKey))
                {
                    SendHttpSimple(sock, "400 Bad Request", "text/plain", Encoding.UTF8.GetBytes("Missing Sec-WebSocket-Key"));
                    return;
                }

                string accept;
                using (SHA1 sha1 = SHA1.Create())
                {
                    byte[] hash = sha1.ComputeHash(Encoding.ASCII.GetBytes(wsKey.Trim() + WS_GUID));
                    accept = Convert.ToBase64String(hash);
                }

                string resp =
                    "HTTP/1.1 101 Switching Protocols\r\n" +
                    "Upgrade: websocket\r\n" +
                    "Connection: Upgrade\r\n" +
                    "Sec-WebSocket-Accept: " + accept + "\r\n\r\n";
                byte[] respBytes = Encoding.ASCII.GetBytes(resp);
                sock.Send(respBytes);

                string cid = "c" + Interlocked.Increment(ref _clientSeq).ToString();
                client = new WsClient(cid, origin, req.Path, req.Query, sock);
                _clients[cid] = client;

                Action<WsClient> onConn = OnClientConnected;
                if (onConn != null) onConn(client);

                RunWsReadLoop(sock, client);
            }
            catch
            {
                // Normal disconnect or malformed client
            }
            finally
            {
                if (client != null)
                {
                    WsClient removed;
                    _clients.TryRemove(client.Id, out removed);
                    client.Dispose();
                    Action<WsClient> onDisc = OnClientDisconnected;
                    if (onDisc != null) onDisc(client);
                }
                else
                {
                    try { sock.Close(); } catch { }
                }
            }
        }

        private void HandlePlainHttp(Socket sock, HttpRequestInfo req)
        {
            try
            {
                if (string.Equals(req.Method, "OPTIONS", StringComparison.OrdinalIgnoreCase))
                {
                    string optResp =
                        "HTTP/1.1 204 No Content\r\n" +
                        "Access-Control-Allow-Origin: *\r\n" +
                        "Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n" +
                        "Access-Control-Allow-Headers: *\r\n" +
                        "Access-Control-Allow-Private-Network: true\r\n" +
                        "Content-Length: 0\r\n" +
                        "Connection: close\r\n\r\n";
                    sock.Send(Encoding.ASCII.GetBytes(optResp));
                    return;
                }

                Func<HttpRequestInfo, byte[]> handler = OnHttpRequest;
                if (handler != null)
                {
                    byte[] rawResponse = handler(req);
                    if (rawResponse != null)
                    {
                        sock.Send(rawResponse);
                        return;
                    }
                }
                SendHttpSimple(sock, "404 Not Found", "text/plain", Encoding.UTF8.GetBytes("Not found"));
            }
            finally
            {
                try { sock.Shutdown(SocketShutdown.Both); } catch { }
                try { sock.Close(); } catch { }
            }
        }

        public static byte[] BuildHttpResponse(string status, string contentType, byte[] body)
        {
            string headers =
                "HTTP/1.1 " + status + "\r\n" +
                "Content-Type: " + contentType + "\r\n" +
                "Content-Length: " + body.Length.ToString() + "\r\n" +
                "Access-Control-Allow-Origin: *\r\n" +
                "Access-Control-Allow-Private-Network: true\r\n" +
                "Cache-Control: no-cache\r\n" +
                "Connection: close\r\n\r\n";
            byte[] hBytes = Encoding.ASCII.GetBytes(headers);
            byte[] full = new byte[hBytes.Length + body.Length];
            Buffer.BlockCopy(hBytes, 0, full, 0, hBytes.Length);
            Buffer.BlockCopy(body, 0, full, hBytes.Length, body.Length);
            return full;
        }

        private static void SendHttpSimple(Socket sock, string status, string contentType, byte[] body)
        {
            try { sock.Send(BuildHttpResponse(status, contentType, body)); } catch { }
        }

        private static HttpRequestInfo ReadHttpRequest(Socket sock)
        {
            sock.ReceiveTimeout = 5000;
            byte[] buf = new byte[8192];
            int total = 0;
            int headerEnd = -1;

            while (total < buf.Length)
            {
                int n = sock.Receive(buf, total, buf.Length - total, SocketFlags.None);
                if (n <= 0) return null;
                total += n;
                headerEnd = FindHeaderEnd(buf, total);
                if (headerEnd >= 0) break;
            }
            if (headerEnd < 0) return null;

            sock.ReceiveTimeout = 0;
            string text = Encoding.ASCII.GetString(buf, 0, headerEnd);
            string[] lines = text.Split(new string[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0) return null;

            string[] parts = lines[0].Split(' ');
            if (parts.Length < 2) return null;

            HttpRequestInfo req = new HttpRequestInfo();
            req.Method = parts[0];
            string rawTarget = parts[1];
            int q = rawTarget.IndexOf('?');
            if (q >= 0)
            {
                req.Path = rawTarget.Substring(0, q);
                req.Query = rawTarget.Substring(q + 1);
            }
            else
            {
                req.Path = rawTarget;
                req.Query = "";
            }

            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon > 0)
                {
                    string k = lines[i].Substring(0, colon).Trim();
                    string v = lines[i].Substring(colon + 1).Trim();
                    req.Headers[k] = v;
                }
            }
            return req;
        }

        private static int FindHeaderEnd(byte[] buf, int len)
        {
            for (int i = 0; i <= len - 4; i++)
            {
                if (buf[i] == 13 && buf[i + 1] == 10 && buf[i + 2] == 13 && buf[i + 3] == 10)
                    return i;
            }
            return -1;
        }

        private static string ExtractQueryParam(string query, string key)
        {
            if (string.IsNullOrEmpty(query)) return null;
            string[] pairs = query.Split('&');
            for (int i = 0; i < pairs.Length; i++)
            {
                int eq = pairs[i].IndexOf('=');
                if (eq > 0 && string.Equals(pairs[i].Substring(0, eq), key, StringComparison.Ordinal))
                {
                    return Uri.UnescapeDataString(pairs[i].Substring(eq + 1));
                }
            }
            return null;
        }

        private void RunWsReadLoop(Socket sock, WsClient client)
        {
            byte[] headerBuf = new byte[14];
            byte[] maskKey = new byte[4];
            byte[] reusablePayload = new byte[65536];
            MemoryStream fragStream = null;
            byte fragOpcode = 0;

            while (_running && client.IsOpen)
            {
                if (!ReadExact(sock, headerBuf, 0, 2)) break;

                bool fin = (headerBuf[0] & 0x80) != 0;
                byte opcode = (byte)(headerBuf[0] & 0x0F);
                bool masked = (headerBuf[1] & 0x80) != 0;
                long payloadLen = headerBuf[1] & 0x7F;

                if (payloadLen == 126)
                {
                    if (!ReadExact(sock, headerBuf, 2, 2)) break;
                    payloadLen = ((headerBuf[2] & 0xFF) << 8) | (headerBuf[3] & 0xFF);
                }
                else if (payloadLen == 127)
                {
                    if (!ReadExact(sock, headerBuf, 2, 8)) break;
                    payloadLen = 0;
                    for (int i = 0; i < 8; i++) payloadLen = (payloadLen << 8) | headerBuf[2 + i];
                }

                if (payloadLen < 0 || payloadLen > 16 * 1024 * 1024) break; // 16 MB guard

                if (masked)
                {
                    if (!ReadExact(sock, maskKey, 0, 4)) break;
                }

                int len = (int)payloadLen;
                byte[] payload;
                if (len <= reusablePayload.Length)
                {
                    payload = reusablePayload;
                }
                else
                {
                    payload = new byte[len];
                }

                if (len > 0)
                {
                    if (!ReadExact(sock, payload, 0, len)) break;
                    if (masked)
                    {
                        for (int i = 0; i < len; i++)
                        {
                            payload[i] = (byte)(payload[i] ^ maskKey[i & 3]);
                        }
                    }
                }

                if (opcode == 0x8) // Close
                {
                    break;
                }
                if (opcode == 0x9) // Ping
                {
                    byte[] pongData = new byte[len];
                    if (len > 0) Buffer.BlockCopy(payload, 0, pongData, 0, len);
                    client.SendPong(pongData);
                    continue;
                }
                if (opcode == 0xA) // Pong
                {
                    continue;
                }

                if (!fin)
                {
                    if (opcode != 0)
                    {
                        fragOpcode = opcode;
                        fragStream = new MemoryStream();
                    }
                    if (fragStream != null && len > 0) fragStream.Write(payload, 0, len);
                    continue;
                }

                if (opcode == 0 && fragStream != null)
                {
                    if (len > 0) fragStream.Write(payload, 0, len);
                    byte[] full = fragStream.ToArray();
                    byte finalOp = fragOpcode;
                    fragStream.Dispose();
                    fragStream = null;
                    DispatchMessage(client, finalOp, full, full.Length);
                }
                else
                {
                    DispatchMessage(client, opcode, payload, len);
                }
            }
        }

        private void DispatchMessage(WsClient client, byte opcode, byte[] data, int len)
        {
            if (opcode == 0x1) // Text
            {
                string txt = Encoding.UTF8.GetString(data, 0, len);
                Action<WsClient, string> cb = OnTextMessage;
                if (cb != null) cb(client, txt);
            }
            else if (opcode == 0x2) // Binary
            {
                Action<WsClient, byte[], int> cb = OnBinaryMessage;
                if (cb != null) cb(client, data, len);
            }
        }

        private static bool ReadExact(Socket sock, byte[] buf, int offset, int count)
        {
            int got = 0;
            while (got < count)
            {
                int n = sock.Receive(buf, offset + got, count - got, SocketFlags.None);
                if (n <= 0) return false;
                got += n;
            }
            return true;
        }

        public void Dispose()
        {
            _running = false;
            try { if (_listener != null) _listener.Stop(); } catch { }
            foreach (KeyValuePair<string, WsClient> kv in _clients)
            {
                kv.Value.Dispose();
            }
            _clients.Clear();
        }
    }
}
