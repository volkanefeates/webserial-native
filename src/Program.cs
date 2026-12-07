using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace UsbSerialBridge
{
    public static class Program
    {
        public static int Main(string[] args)
        {
            string host = "127.0.0.1";
            int port = 8765;
            string token = "";
            string allowOrigin = "";
            string staticDir = "";
            double idleExitMin = 0;
            bool includeVirtual = true;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--host" && i + 1 < args.Length) host = args[++i];
                else if (a == "--port" && i + 1 < args.Length) int.TryParse(args[++i], out port);
                else if (a == "--token" && i + 1 < args.Length) token = args[++i];
                else if (a == "--allow-origin" && i + 1 < args.Length) allowOrigin = args[++i];
                else if (a == "--static" && i + 1 < args.Length) staticDir = args[++i];
                else if (a == "--idle-exit" && i + 1 < args.Length) double.TryParse(args[++i], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out idleExitMin);
                else if (a == "--no-virtual") includeVirtual = false;
                else if (a == "--help" || a == "-h")
                {
                    PrintUsage();
                    return 0;
                }
            }

            // Raise process priority slightly so browser/OS background load doesn't jitter serial I/O
            try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High; } catch { }

            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            string rootDir = FindRootDir(exeDir);

            Console.WriteLine("============================================================");
            Console.WriteLine("  USB-Serial Ultra-Low-Latency Bridge v" + BridgeController.VERSION);
            Console.WriteLine("============================================================");
            Console.WriteLine("  WebSocket : ws://" + host + ":" + port + "/ws  (SDK multiplexed)");
            Console.WriteLine("  Raw WS    : ws://" + host + ":" + port + "/raw?com=COMx&baud=115200&minGapMs=0");
            Console.WriteLine("  JS SDK    : http://" + host + ":" + port + "/sdk/usb-bridge.js");
            if (!string.IsNullOrEmpty(staticDir)) Console.WriteLine("  Web App   : http://" + host + ":" + port + "/  (" + staticDir + ")");
            if (!string.IsNullOrEmpty(token)) Console.WriteLine("  Auth      : token enabled");
            if (!string.IsNullOrEmpty(allowOrigin)) Console.WriteLine("  Origins   : " + allowOrigin);
            if (idleExitMin > 0) Console.WriteLine("  Idle Exit : " + idleExitMin + " min");
            Console.WriteLine("------------------------------------------------------------");

            List<SerialPortInfo> initialPorts = SerialPortDiscovery.ListPorts(includeVirtual);
            Console.WriteLine("  Detected Ports (" + initialPorts.Count + "):");
            for (int i = 0; i < initialPorts.Count; i++)
            {
                SerialPortInfo p = initialPorts[i];
                string lat = p.FtdiLatencyMs > 0
                    ? (" [FTDI LatencyTimer=" + p.FtdiLatencyMs + "ms" + (p.FtdiLatencyMs > 1 ? " -> WARNING: set to 1ms!" : " OK") + "]")
                    : "";
                Console.WriteLine(string.Format("    - {0,-16} {1} ({2}){3}", p.Path, p.FriendlyName, p.Chipset, lat));
            }
            Console.WriteLine("============================================================");
            Console.WriteLine("  Press Ctrl+C to stop.");

            ManualResetEventSlim exitEvent = new ManualResetEventSlim(false);
            Console.CancelKeyPress += delegate(object sender, ConsoleCancelEventArgs e)
            {
                e.Cancel = true;
                exitEvent.Set();
            };

            try
            {
                using (PortManager portManager = new PortManager())
                using (LowLatencyWsServer server = new LowLatencyWsServer(host, port, token, allowOrigin))
                using (BridgeController controller = new BridgeController(server, portManager, rootDir, staticDir, includeVirtual))
                {
                    server.Start();

                    if (idleExitMin > 0)
                    {
                        Stopwatch idleSw = Stopwatch.StartNew();
                        Thread idleThread = new Thread(delegate()
                        {
                            while (!exitEvent.IsSet)
                            {
                                Thread.Sleep(3000);
                                if (server.ClientCount > 0)
                                {
                                    idleSw.Restart();
                                }
                                else if (idleSw.Elapsed.TotalMinutes >= idleExitMin)
                                {
                                    Console.WriteLine("No active clients for " + idleExitMin + " min; shutting down.");
                                    exitEvent.Set();
                                }
                            }
                        });
                        idleThread.IsBackground = true;
                        idleThread.Start();
                    }

                    exitEvent.Wait();
                }
            }
            catch (System.Net.Sockets.SocketException sex)
            {
                Console.WriteLine("[ERROR] Cannot bind " + host + ":" + port + " (" + sex.Message + ")");
                Console.WriteLine("        Shared UsbSerialBridge may already be running on this port.");
                return 2;
            }

            Console.WriteLine("Bridge stopped cleanly.");
            return 0;
        }

        private static string FindRootDir(string exeDir)
        {
            // When running from usb-serial-bridge\bin\UsbSerialBridge.exe, parent is rootDir
            if (Directory.Exists(Path.Combine(exeDir, "sdk"))) return exeDir;
            DirectoryInfo parent = Directory.GetParent(exeDir.TrimEnd('\\', '/'));
            if (parent != null && Directory.Exists(Path.Combine(parent.FullName, "sdk")))
                return parent.FullName;
            return exeDir;
        }

        private static void PrintUsage()
        {
            Console.WriteLine("Usage: UsbSerialBridge.exe [options]");
            Console.WriteLine("  --host <ip>              Bind IP (default: 127.0.0.1)");
            Console.WriteLine("  --port <num>             TCP port (default: 8765)");
            Console.WriteLine("  --token <secret>         Require ?token=<secret> on WebSocket");
            Console.WriteLine("  --allow-origin <list>    Comma-separated allowed Origin headers (e.g. null,http://localhost:8080)");
            Console.WriteLine("  --static <dir>           Optional folder of static web app files served at /");
            Console.WriteLine("  --idle-exit <minutes>    Auto-exit after N idle minutes with 0 clients (0 = stay running)");
            Console.WriteLine("  --no-virtual             Hide built-in VIRTUAL_LOOPBACK port");
        }
    }
}
