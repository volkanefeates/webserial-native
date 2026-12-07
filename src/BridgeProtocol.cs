using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace WebSerialNative
{
    public sealed class BridgeController : IDisposable
    {
        public const string VERSION = "1.1.0";

        public const byte OP_RX_DATA = 0x01;
        public const byte OP_TX_DATA = 0x02;
        public const byte OP_PIN_EVENT = 0x03;
        public const byte OP_TX_ACK = 0x04;
        public const byte OP_PING = 0x05;

        private readonly LowLatencyWsServer _server;
        private readonly PortManager _ports;
        private readonly string _rootDir;
        private readonly string _staticDir;
        private readonly bool _includeVirtual;
        private readonly ulong _startedAtUs;

        // Tracks clients connected via /raw (direct headerless binary mode)
        private readonly Dictionary<string, byte> _rawClientPorts = new Dictionary<string, byte>();
        private readonly object _rawLock = new object();

        private Thread _hotPlugThread;
        private volatile bool _running = true;
        private string _lastPortSignature = "";

        public BridgeController(LowLatencyWsServer server, PortManager ports, string rootDir, string staticDir, bool includeVirtual)
        {
            _server = server;
            _ports = ports;
            _rootDir = rootDir;
            string cleanStatic = (staticDir ?? "").Trim().Trim('"');
            _staticDir = string.IsNullOrEmpty(cleanStatic) ? "" : Path.GetFullPath(cleanStatic);
            _includeVirtual = includeVirtual;
            _startedAtUs = HighResClock.NowUs();

            _server.OnClientConnected += HandleClientConnected;
            _server.OnClientDisconnected += HandleClientDisconnected;
            _server.OnTextMessage += HandleTextMessage;
            _server.OnBinaryMessage += HandleBinaryMessage;
            _server.OnHttpRequest = HandleHttpRequest;

            _ports.OnPortData += HandlePortData;
            _ports.OnPortPins += HandlePortPins;
            _ports.OnPortTxAck += HandlePortTxAck;
            _ports.OnPortClosed += HandlePortClosed;

            _lastPortSignature = ComputePortSignature(SerialPortDiscovery.ListPorts(_includeVirtual));

            _hotPlugThread = new Thread(HotPlugLoop);
            _hotPlugThread.IsBackground = true;
            _hotPlugThread.Name = "UsbHotPlug";
            _hotPlugThread.Start();
        }

        private void HandleClientConnected(WsClient client)
        {
            bool isRaw = string.Equals(client.Path, "/raw", StringComparison.OrdinalIgnoreCase);
            Console.WriteLine(string.Format("[WS+] Client {0} connected (path={1}, origin={2})", client.Id, client.Path, client.Origin));

            if (isRaw)
            {
                HandleRawClientConnect(client);
                return;
            }

            Dictionary<string, object> hello = new Dictionary<string, object>();
            hello["event"] = "hello";
            hello["version"] = VERSION;
            hello["clientId"] = client.Id;
            hello["serverTimeUs"] = HighResClock.NowUs();
            client.SendText(ToJson(hello));
        }

        private void HandleRawClientConnect(WsClient client)
        {
            try
            {
                Dictionary<string, string> q = ParseQuery(client.Query);
                string com = GetQueryString(q, "com", GetQueryString(q, "path", ""));
                if (string.IsNullOrEmpty(com))
                {
                    client.SendText("ERR:Missing 'com' query parameter (e.g. /raw?com=COM6&baud=115200&minGapMs=0)");
                    Thread.Sleep(30);
                    client.Dispose();
                    return;
                }

                SerialOpenOptions opt = new SerialOpenOptions();
                opt.BaudRate = GetQueryInt(q, "baud", GetQueryInt(q, "baudRate", 115200));
                opt.Dtr = GetQueryBool(q, "dtr", true);
                opt.Rts = GetQueryBool(q, "rts", true);

                FramingOptions framing = new FramingOptions();
                framing.Mode = GetQueryString(q, "mode", "raw");
                framing.CoalesceUs = GetQueryInt(q, "coalesceUs", 0);

                TxPolicyOptions tx = new TxPolicyOptions();
                int minGapUs = GetQueryInt(q, "minGapUs", -1);
                if (minGapUs < 0)
                {
                    double minGapMs = GetQueryDouble(q, "minGapMs", 0.0);
                    minGapUs = (int)Math.Round(Math.Max(0.0, minGapMs) * 1000.0);
                }
                tx.MinGapUs = minGapUs;
                tx.MaxChunkBytes = GetQueryInt(q, "maxChunk", 0);

                ManagedPort mp = _ports.OpenOrAttach(client.Id, com, opt, framing, tx);
                lock (_rawLock)
                {
                    _rawClientPorts[client.Id] = mp.PortId;
                }
                Console.WriteLine(string.Format("[RAW+] {0} -> {1} (id={2}, baud={3}, minGapUs={4}, maxChunk={5})",
                    client.Id, mp.Path, mp.PortId, mp.Options.BaudRate, tx.MinGapUs, tx.MaxChunkBytes));
                client.SendText("OK");
            }
            catch (Exception ex)
            {
                Console.WriteLine(string.Format("[RAW!] {0} open failed: {1}", client.Id, ex.Message));
                client.SendText("ERR:" + ex.Message);
                Thread.Sleep(30);
                client.Dispose();
            }
        }

        private void HandleClientDisconnected(WsClient client)
        {
            Console.WriteLine(string.Format("[WS-] Client {0} disconnected", client.Id));
            lock (_rawLock) { _rawClientPorts.Remove(client.Id); }
            _ports.OnClientDisconnected(client.Id);
        }

        private bool IsRawClient(string clientId, out byte rawPortId)
        {
            lock (_rawLock)
            {
                return _rawClientPorts.TryGetValue(clientId, out rawPortId);
            }
        }

        private void HandleBinaryMessage(WsClient client, byte[] data, int len)
        {
            if (len < 1) return;

            byte rawPortId;
            if (IsRawClient(client.Id, out rawPortId))
            {
                ManagedPort rawPort = _ports.GetById(rawPortId);
                if (rawPort != null)
                {
                    rawPort.EnqueueTx(client.Id, data, 0, len, 0, 0, 0, 0);
                }
                return;
            }

            byte op = data[0];

            if (op == OP_TX_DATA)
            {
                // [0]=0x02 [1]=portId [2]=txFlags [3]=seq [4..5]=settleUs [6..7]=timeoutMs [8..]=payload
                if (len < 9) return;
                byte portId = data[1];
                byte txFlags = data[2];
                byte seq = data[3];
                int settleUs = (data[4] & 0xFF) | ((data[5] & 0xFF) << 8);
                int timeoutMs = (data[6] & 0xFF) | ((data[7] & 0xFF) << 8);
                int payloadLen = len - 8;

                ManagedPort mp = _ports.GetById(portId);
                if (mp == null)
                {
                    if ((txFlags & ManagedPort.TX_FLAG_ACK) != 0)
                    {
                        SendTxAckToClient(client, portId, 2, seq, 0, 0);
                    }
                    return;
                }
                mp.EnqueueTx(client.Id, data, 8, payloadLen, txFlags, seq, settleUs, timeoutMs);
            }
            else if (op == OP_PING)
            {
                // Echo back 17-byte PONG immediately: [0x05][8-byte clientTs][8-byte bridgeNowUs]
                byte[] pong = new byte[17];
                pong[0] = OP_PING;
                if (len >= 9)
                {
                    Buffer.BlockCopy(data, 1, pong, 1, 8);
                }
                WriteU64LE(pong, 9, HighResClock.NowUs());
                client.SendBinary(pong, 0, 17);
            }
        }

        private void HandlePortData(ManagedPort port, byte[] buf, int count, ulong tsUs)
        {
            List<string> subs = port.GetSubscribersSnapshot();
            if (subs.Count == 0) return;

            byte[] sdkWire = null;
            byte[] rawWire = null;

            for (int i = 0; i < subs.Count; i++)
            {
                string cid = subs[i];
                WsClient c = _server.GetClient(cid);
                if (c == null) continue;

                byte dummy;
                if (IsRawClient(cid, out dummy))
                {
                    if (rawWire == null) rawWire = WsClient.BuildWsFrame(0x82, buf, 0, count);
                    c.SendRawFrame(rawWire);
                }
                else
                {
                    if (sdkWire == null)
                    {
                        int payloadLen = 12 + count;
                        byte[] payload = new byte[payloadLen];
                        payload[0] = OP_RX_DATA;
                        payload[1] = port.PortId;
                        payload[2] = 0;
                        payload[3] = 0;
                        WriteU64LE(payload, 4, tsUs);
                        Buffer.BlockCopy(buf, 0, payload, 12, count);
                        sdkWire = WsClient.BuildWsFrame(0x82, payload, 0, payloadLen);
                    }
                    c.SendRawFrame(sdkWire);
                }
            }
        }

        private void HandlePortPins(ManagedPort port, byte pinMask, byte changedMask, ulong tsUs)
        {
            List<string> subs = port.GetSubscribersSnapshot();
            if (subs.Count == 0) return;

            byte[] payload = new byte[12];
            payload[0] = OP_PIN_EVENT;
            payload[1] = port.PortId;
            payload[2] = pinMask;
            payload[3] = changedMask;
            WriteU64LE(payload, 4, tsUs);

            byte[] wire = WsClient.BuildWsFrame(0x82, payload, 0, 12);
            for (int i = 0; i < subs.Count; i++)
            {
                byte dummy;
                if (IsRawClient(subs[i], out dummy)) continue;
                WsClient c = _server.GetClient(subs[i]);
                if (c != null) c.SendRawFrame(wire);
            }
        }

        private void HandlePortTxAck(ManagedPort port, string clientId, byte status, byte seq, uint waitUs, uint writeUs)
        {
            WsClient c = _server.GetClient(clientId);
            if (c != null)
            {
                SendTxAckToClient(c, port.PortId, status, seq, waitUs, writeUs);
            }
        }

        private static void SendTxAckToClient(WsClient client, byte portId, byte status, byte seq, uint waitUs, uint writeUs)
        {
            byte[] payload = new byte[12];
            payload[0] = OP_TX_ACK;
            payload[1] = portId;
            payload[2] = status;
            payload[3] = seq;
            WriteU32LE(payload, 4, waitUs);
            WriteU32LE(payload, 8, writeUs);
            client.SendBinary(payload, 0, 12);
        }

        private void HandlePortClosed(ManagedPort port, string reason)
        {
            Console.WriteLine(string.Format("[PORT-] {0} (id={1}) closed: {2}", port.Path, port.PortId, reason));
            Dictionary<string, object> evt = new Dictionary<string, object>();
            evt["event"] = "port_closed";
            evt["portId"] = port.PortId;
            evt["path"] = port.Path;
            evt["reason"] = reason;
            string json = ToJson(evt);

            List<string> subs = port.GetSubscribersSnapshot();
            for (int i = 0; i < subs.Count; i++)
            {
                WsClient c = _server.GetClient(subs[i]);
                if (c != null) c.SendText(json);
            }
        }

        private void HandleTextMessage(WsClient client, string text)
        {
            object reqId = null;
            try
            {
                Dictionary<string, object> msg = FromJson(text);
                if (msg == null)
                {
                    SendError(client, null, "Invalid JSON");
                    return;
                }
                msg.TryGetValue("id", out reqId);
                string cmd = GetString(msg, "cmd", "");

                switch (cmd)
                {
                    case "list_ports":
                        {
                            List<SerialPortInfo> list = SerialPortDiscovery.ListPorts(_includeVirtual);
                            SendOk(client, reqId, SerializePorts(list));
                            break;
                        }
                    case "open":
                        {
                            string path = GetString(msg, "path", "");
                            if (string.IsNullOrEmpty(path)) throw new ArgumentException("Missing 'path'");
                            SerialOpenOptions opt = ParseOpenOptions(msg);
                            FramingOptions framing = ParseFramingOptions(GetDict(msg, "framing"));
                            TxPolicyOptions tx = ParseTxPolicyOptions(GetDict(msg, "tx"));
                            ManagedPort mp = _ports.OpenOrAttach(client.Id, path, opt, framing, tx);
                            Console.WriteLine(string.Format("[PORT+] {0} (id={1}, baud={2}, mode={3}, coalesceUs={4}, minGapUs={5}, maxChunk={6})",
                                mp.Path, mp.PortId, mp.Options.BaudRate, mp.Framing.Mode, mp.Framing.CoalesceUs, mp.TxPolicy.MinGapUs, mp.TxPolicy.MaxChunkBytes));

                            byte pins = mp.ReadPins();
                            Dictionary<string, object> data = new Dictionary<string, object>();
                            data["portId"] = mp.PortId;
                            data["path"] = mp.Path;
                            data["isVirtual"] = mp.IsVirtual;
                            data["baudRate"] = mp.Options.BaudRate;
                            data["pins"] = PinsToDict(pins);
                            SendOk(client, reqId, data);
                            break;
                        }
                    case "close":
                        {
                            byte portId = (byte)GetInt(msg, "portId", 0);
                            bool force = GetBool(msg, "force", false);
                            bool closed = _ports.DetachOrClose(client.Id, portId, force);
                            Dictionary<string, object> data = new Dictionary<string, object>();
                            data["closed"] = closed;
                            SendOk(client, reqId, data);
                            break;
                        }
                    case "configure":
                        {
                            byte portId = (byte)GetInt(msg, "portId", 0);
                            ManagedPort mp = _ports.GetById(portId);
                            if (mp == null) throw new InvalidOperationException("Port not open");
                            Dictionary<string, object> fDict = GetDict(msg, "framing");
                            if (fDict != null) mp.UpdateFraming(ParseFramingOptions(fDict));
                            Dictionary<string, object> tDict = GetDict(msg, "tx");
                            if (tDict != null) mp.UpdateTxPolicy(ParseTxPolicyOptions(tDict));
                            SendOk(client, reqId, new Dictionary<string, object> { { "updated", true } });
                            break;
                        }
                    case "set_signals":
                        {
                            byte portId = (byte)GetInt(msg, "portId", 0);
                            ManagedPort mp = _ports.GetById(portId);
                            if (mp == null) throw new InvalidOperationException("Port not open");
                            bool? dtr = GetNullableBool(msg, "dtr");
                            bool? rts = GetNullableBool(msg, "rts");
                            bool? brk = GetNullableBool(msg, "break");
                            mp.SetControlPins(dtr, rts, brk);
                            SendOk(client, reqId, PinsToDict(mp.ReadPins()));
                            break;
                        }
                    case "get_signals":
                        {
                            byte portId = (byte)GetInt(msg, "portId", 0);
                            ManagedPort mp = _ports.GetById(portId);
                            if (mp == null) throw new InvalidOperationException("Port not open");
                            SendOk(client, reqId, PinsToDict(mp.ReadPins()));
                            break;
                        }
                    case "purge":
                        {
                            byte portId = (byte)GetInt(msg, "portId", 0);
                            ManagedPort mp = _ports.GetById(portId);
                            if (mp == null) throw new InvalidOperationException("Port not open");
                            bool rx = GetBool(msg, "rx", true);
                            bool tx = GetBool(msg, "tx", true);
                            mp.Purge(rx, tx);
                            SendOk(client, reqId, new Dictionary<string, object> { { "purged", true } });
                            break;
                        }
                    case "stats":
                        {
                            SendOk(client, reqId, BuildStatsDict());
                            break;
                        }
                    default:
                        SendError(client, reqId, "Unknown cmd: " + cmd);
                        break;
                }
            }
            catch (Exception ex)
            {
                SendError(client, reqId, ex.Message);
            }
        }

        private byte[] HandleHttpRequest(HttpRequestInfo req)
        {
            string rawPath = req.Path ?? "/";
            string p = rawPath.ToLowerInvariant();
            if (p == "/health")
            {
                Dictionary<string, object> h = BuildStatsDict();
                h["ok"] = true;
                return LowLatencyWsServer.BuildHttpResponse("200 OK", "application/json; charset=utf-8", Encoding.UTF8.GetBytes(ToJson(h)));
            }
            if (p == "/ports")
            {
                List<SerialPortInfo> list = SerialPortDiscovery.ListPorts(_includeVirtual);
                Dictionary<string, object> res = new Dictionary<string, object>();
                res["ok"] = true;
                res["ports"] = SerializePorts(list);
                return LowLatencyWsServer.BuildHttpResponse("200 OK", "application/json; charset=utf-8", Encoding.UTF8.GetBytes(ToJson(res)));
            }
            if (p == "/sdk/webserial-native.js" || p == "/sdk/usb-bridge.js")
            {
                return ServeFile(Path.Combine(_rootDir, "sdk", "webserial-native.js"), "application/javascript; charset=utf-8");
            }
            if (!string.IsNullOrEmpty(_staticDir))
            {
                return ServeStaticFile(rawPath);
            }
            if (p == "/")
            {
                Dictionary<string, object> info = BuildStatsDict();
                info["ok"] = true;
                info["ws"] = "/ws";
                info["rawWs"] = "/raw?com=COMx&baud=115200";
                info["sdk"] = "/sdk/webserial-native.js";
                return LowLatencyWsServer.BuildHttpResponse("200 OK", "application/json; charset=utf-8", Encoding.UTF8.GetBytes(ToJson(info)));
            }
            return null;
        }

        private byte[] ServeStaticFile(string reqPath)
        {
            string rel = Uri.UnescapeDataString(reqPath ?? "/").TrimStart('/');
            if (string.IsNullOrEmpty(rel)) rel = "index.html";
            rel = rel.Replace('/', Path.DirectorySeparatorChar);
            string fullPath = Path.GetFullPath(Path.Combine(_staticDir, rel));

            // Path traversal protection: must remain strictly inside _staticDir
            string rootPrefix = _staticDir.EndsWith(Path.DirectorySeparatorChar.ToString())
                ? _staticDir
                : _staticDir + Path.DirectorySeparatorChar;
            if (!fullPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(fullPath, _staticDir, StringComparison.OrdinalIgnoreCase))
            {
                return LowLatencyWsServer.BuildHttpResponse("403 Forbidden", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Forbidden"));
            }
            if (Directory.Exists(fullPath))
            {
                fullPath = Path.Combine(fullPath, "index.html");
            }
            if (!File.Exists(fullPath)) return null;
            return ServeFile(fullPath, GetMimeType(Path.GetExtension(fullPath)));
        }

        private static string GetMimeType(string ext)
        {
            switch ((ext ?? "").ToLowerInvariant())
            {
                case ".html": case ".htm": return "text/html; charset=utf-8";
                case ".js": case ".mjs": return "application/javascript; charset=utf-8";
                case ".css": return "text/css; charset=utf-8";
                case ".json": return "application/json; charset=utf-8";
                case ".svg": return "image/svg+xml";
                case ".png": return "image/png";
                case ".jpg": case ".jpeg": return "image/jpeg";
                case ".ico": return "image/x-icon";
                case ".wasm": return "application/wasm";
                default: return "application/octet-stream";
            }
        }

        private static byte[] ServeFile(string filePath, string contentType)
        {
            if (!File.Exists(filePath))
            {
                return LowLatencyWsServer.BuildHttpResponse("404 Not Found", "text/plain; charset=utf-8",
                    Encoding.UTF8.GetBytes("File not found: " + filePath));
            }
            byte[] bytes = File.ReadAllBytes(filePath);
            return LowLatencyWsServer.BuildHttpResponse("200 OK", contentType, bytes);
        }

        private void HotPlugLoop()
        {
            while (_running)
            {
                Thread.Sleep(1000);
                if (!_running || _server.ClientCount == 0) continue;
                try
                {
                    List<SerialPortInfo> list = SerialPortDiscovery.ListPorts(_includeVirtual);
                    string sig = ComputePortSignature(list);
                    if (sig != _lastPortSignature)
                    {
                        _lastPortSignature = sig;
                        Dictionary<string, object> evt = new Dictionary<string, object>();
                        evt["event"] = "ports_changed";
                        evt["ports"] = SerializePorts(list);
                        _server.BroadcastText(ToJson(evt), delegate(WsClient c)
                        {
                            byte dummy;
                            return !IsRawClient(c.Id, out dummy);
                        });
                    }
                }
                catch { }
            }
        }

        private static string ComputePortSignature(List<SerialPortInfo> list)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < list.Count; i++)
            {
                sb.Append(list[i].Path).Append('|').Append(list[i].FtdiLatencyMs).Append(';');
            }
            return sb.ToString();
        }

        private Dictionary<string, object> BuildStatsDict()
        {
            List<ManagedPort> open = _ports.GetOpenPortsSnapshot();
            List<object> portStats = new List<object>();
            for (int i = 0; i < open.Count; i++)
            {
                ManagedPort mp = open[i];
                Dictionary<string, object> ps = new Dictionary<string, object>();
                ps["portId"] = mp.PortId;
                ps["path"] = mp.Path;
                ps["baudRate"] = mp.Options.BaudRate;
                ps["isVirtual"] = mp.IsVirtual;
                ps["rxBytes"] = Interlocked.Read(ref mp.RxBytes);
                ps["txBytes"] = Interlocked.Read(ref mp.TxBytes);
                ps["rxFrames"] = Interlocked.Read(ref mp.RxFrames);
                ps["txFrames"] = Interlocked.Read(ref mp.TxFrames);
                ps["txErrors"] = Interlocked.Read(ref mp.TxErrors);
                ps["subscribers"] = mp.GetSubscribersSnapshot().Count;
                portStats.Add(ps);
            }

            Dictionary<string, object> d = new Dictionary<string, object>();
            d["version"] = VERSION;
            d["uptimeMs"] = (long)((HighResClock.NowUs() - _startedAtUs) / 1000);
            d["clients"] = _server.ClientCount;
            d["openPorts"] = portStats;
            return d;
        }

        private static List<object> SerializePorts(List<SerialPortInfo> list)
        {
            List<object> arr = new List<object>(list.Count);
            for (int i = 0; i < list.Count; i++)
            {
                SerialPortInfo p = list[i];
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["path"] = p.Path;
                d["friendlyName"] = p.FriendlyName;
                d["manufacturer"] = p.Manufacturer;
                d["hardwareId"] = p.HardwareId;
                d["vendorId"] = p.VendorId;
                d["productId"] = p.ProductId;
                d["chipset"] = p.Chipset;
                d["ftdiLatencyMs"] = p.FtdiLatencyMs;
                d["isVirtual"] = p.IsVirtual;
                d["latencyWarning"] = (p.FtdiLatencyMs > 1);
                arr.Add(d);
            }
            return arr;
        }

        private static Dictionary<string, object> PinsToDict(byte mask)
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["cts"] = (mask & NativeSerialPort.PIN_CTS) != 0;
            d["dsr"] = (mask & NativeSerialPort.PIN_DSR) != 0;
            d["ri"] = (mask & NativeSerialPort.PIN_RING) != 0;
            d["dcd"] = (mask & NativeSerialPort.PIN_DCD) != 0;
            d["mask"] = mask;
            return d;
        }

        private static SerialOpenOptions ParseOpenOptions(Dictionary<string, object> msg)
        {
            SerialOpenOptions opt = new SerialOpenOptions();
            opt.BaudRate = GetInt(msg, "baudRate", 115200);
            opt.DataBits = (byte)GetInt(msg, "dataBits", 8);
            opt.StopBits = (byte)GetInt(msg, "stopBits", 1);
            opt.Parity = GetString(msg, "parity", "none");
            opt.FlowControl = GetString(msg, "flowControl", "none");
            opt.Dtr = GetBool(msg, "dtr", true);
            opt.Rts = GetBool(msg, "rts", true);
            opt.RxBufferSize = GetInt(msg, "rxBufferSize", 65536);
            opt.TxBufferSize = GetInt(msg, "txBufferSize", 65536);
            opt.OpenRetries = GetInt(msg, "openRetries", 5);
            opt.OpenRetryDelayMs = GetInt(msg, "openRetryDelayMs", 200);
            return opt;
        }

        private static TxPolicyOptions ParseTxPolicyOptions(Dictionary<string, object> t)
        {
            TxPolicyOptions opt = new TxPolicyOptions();
            if (t == null) return opt;
            opt.MinGapUs = GetInt(t, "minGapUs", 0);
            opt.MaxChunkBytes = GetInt(t, "maxChunkBytes", 0);
            return opt;
        }

        private static Dictionary<string, string> ParseQuery(string query)
        {
            Dictionary<string, string> res = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(query)) return res;
            string[] pairs = query.Split('&');
            for (int i = 0; i < pairs.Length; i++)
            {
                int eq = pairs[i].IndexOf('=');
                if (eq > 0)
                {
                    string k = Uri.UnescapeDataString(pairs[i].Substring(0, eq));
                    string v = Uri.UnescapeDataString(pairs[i].Substring(eq + 1));
                    res[k] = v;
                }
            }
            return res;
        }

        private static string GetQueryString(Dictionary<string, string> q, string key, string def)
        {
            string v;
            return (q != null && q.TryGetValue(key, out v) && !string.IsNullOrEmpty(v)) ? v : def;
        }

        private static int GetQueryInt(Dictionary<string, string> q, string key, int def)
        {
            string v;
            int n;
            return (q != null && q.TryGetValue(key, out v) && int.TryParse(v, out n)) ? n : def;
        }

        private static double GetQueryDouble(Dictionary<string, string> q, string key, double def)
        {
            string v;
            double n;
            return (q != null && q.TryGetValue(key, out v) && double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out n)) ? n : def;
        }

        private static bool GetQueryBool(Dictionary<string, string> q, string key, bool def)
        {
            string v;
            if (q == null || !q.TryGetValue(key, out v) || string.IsNullOrEmpty(v)) return def;
            if (v == "1" || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase)) return true;
            if (v == "0" || string.Equals(v, "false", StringComparison.OrdinalIgnoreCase)) return false;
            return def;
        }

        private static FramingOptions ParseFramingOptions(Dictionary<string, object> f)
        {
            FramingOptions opt = new FramingOptions();
            if (f == null) return opt;
            opt.Mode = GetString(f, "mode", "raw");
            opt.IdleGapUs = GetInt(f, "idleGapUs", 2000);
            opt.CoalesceUs = GetInt(f, "coalesceUs", 0);
            opt.MaxFrameBytes = GetInt(f, "maxFrameBytes", 16384);
            string delimHex = GetString(f, "delimiterHex", null);
            if (!string.IsNullOrEmpty(delimHex))
            {
                opt.Delimiter = ParseHex(delimHex);
            }
            return opt;
        }

        private static byte[] ParseHex(string hex)
        {
            string clean = hex.Replace(" ", "").Replace("-", "").Replace("0x", "").Replace("0X", "");
            if (clean.Length == 0 || (clean.Length & 1) != 0) return new byte[] { 0x0A };
            byte[] res = new byte[clean.Length / 2];
            for (int i = 0; i < res.Length; i++)
            {
                res[i] = Convert.ToByte(clean.Substring(i * 2, 2), 16);
            }
            return res;
        }

        private static void SendOk(WsClient client, object id, object data)
        {
            Dictionary<string, object> res = new Dictionary<string, object>();
            if (id != null) res["id"] = id;
            res["ok"] = true;
            res["data"] = data;
            client.SendText(ToJson(res));
        }

        private static void SendError(WsClient client, object id, string error)
        {
            Dictionary<string, object> res = new Dictionary<string, object>();
            if (id != null) res["id"] = id;
            res["ok"] = false;
            res["error"] = error;
            client.SendText(ToJson(res));
        }

        private static string ToJson(object obj)
        {
            JavaScriptSerializer ser = new JavaScriptSerializer();
            ser.MaxJsonLength = 4 * 1024 * 1024;
            return ser.Serialize(obj);
        }

        private static Dictionary<string, object> FromJson(string json)
        {
            JavaScriptSerializer ser = new JavaScriptSerializer();
            return ser.Deserialize<Dictionary<string, object>>(json);
        }

        private static Dictionary<string, object> GetDict(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v))
            {
                return v as Dictionary<string, object>;
            }
            return null;
        }

        private static string GetString(Dictionary<string, object> d, string key, string def)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null) return v.ToString();
            return def;
        }

        private static int GetInt(Dictionary<string, object> d, string key, int def)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null)
            {
                try { return Convert.ToInt32(v); } catch { }
            }
            return def;
        }

        private static bool GetBool(Dictionary<string, object> d, string key, bool def)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null)
            {
                try { return Convert.ToBoolean(v); } catch { }
            }
            return def;
        }

        private static bool? GetNullableBool(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null)
            {
                try { return Convert.ToBoolean(v); } catch { }
            }
            return null;
        }

        private static void WriteU32LE(byte[] buf, int off, uint v)
        {
            buf[off] = (byte)(v & 0xFF);
            buf[off + 1] = (byte)((v >> 8) & 0xFF);
            buf[off + 2] = (byte)((v >> 16) & 0xFF);
            buf[off + 3] = (byte)((v >> 24) & 0xFF);
        }

        private static void WriteU64LE(byte[] buf, int off, ulong v)
        {
            buf[off] = (byte)(v & 0xFF);
            buf[off + 1] = (byte)((v >> 8) & 0xFF);
            buf[off + 2] = (byte)((v >> 16) & 0xFF);
            buf[off + 3] = (byte)((v >> 24) & 0xFF);
            buf[off + 4] = (byte)((v >> 32) & 0xFF);
            buf[off + 5] = (byte)((v >> 40) & 0xFF);
            buf[off + 6] = (byte)((v >> 48) & 0xFF);
            buf[off + 7] = (byte)((v >> 56) & 0xFF);
        }

        public void Dispose()
        {
            _running = false;
        }
    }
}
