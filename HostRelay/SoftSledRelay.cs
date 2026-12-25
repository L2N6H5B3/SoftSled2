// SoftSled relay — runs on the WMC HOST as a small Windows service.
//
// Why: the extender's RDP server sends 8,000 bytes of Remote UI data, then
// waits for the network to acknowledge them before sending more. Over Wi-Fi
// that wait is 2-3 ms, which holds pictures to about 20 Mbit/s however fast
// the link is. With the relay on the same PC, WMC's data is acknowledged at
// once and the relay sends it on over the network without stopping.
//
// It copies bytes both ways between port 3392 and the extender port (3390) on
// this PC. It does not read, change or store them.
//
// SoftSledHostSetup.exe carries this program inside it and installs it as a
// service. It is a separate program because Host Setup always asks for
// administrator rights, and this runs as LocalService, which has few rights.
// To try it in a console window:  SoftSledRelay.exe /console [listenPort [targetPort]]

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.ServiceProcess;
using System.Text;
using System.Threading;

namespace SoftSled.Relay {

    public class RelayService : ServiceBase {
        public const string Name = "SoftSledRelay";
        private Relay _relay;

        public RelayService() { ServiceName = Name; CanStop = true; CanShutdown = true; }

        protected override void OnStart(string[] args) {
            _relay = new Relay(Relay.DefaultListenPort, Relay.DefaultTargetPort);
            _relay.Start();
        }
        protected override void OnStop() { if (_relay != null) _relay.Stop(); }
        protected override void OnShutdown() { OnStop(); }

        public static int Main(string[] args) {
            if (args.Length > 0 && args[0].ToLowerInvariant() == "/console") {
                int listen = args.Length > 1 ? int.Parse(args[1]) : Relay.DefaultListenPort;
                int target = args.Length > 2 ? int.Parse(args[2]) : Relay.DefaultTargetPort;
                Log.ToConsole = true;
                Relay relay = new Relay(listen, target);
                relay.Start();
                Console.WriteLine("Press Enter to stop.");
                Console.ReadLine();
                relay.Stop();
                return 0;
            }
            ServiceBase.Run(new RelayService());
            return 0;
        }
    }

    public class Relay {
        public const int DefaultListenPort = 3392;
        public const int DefaultTargetPort = 3390;

        // SoftSled sends Hello to check that a relay is really what answers on
        // this port. An RDP connection starts with 0x03, so the two can't be confused.
        private const string Hello = "SSLD-RELAY?\n";
        private const string HelloReply = "SSLD-RELAY 1\n";

        private const int MaxConnections = 16;
        private const int FirstDataTimeoutMs = 10000;
        private const int CopyBufferSize = 64 * 1024;
        // Room to take WMC's data while earlier data is still crossing the network.
        private const int NetworkSendBuffer = 1024 * 1024;

        private readonly int _listenPort;
        private readonly int _targetPort;
        private readonly object _lock = new object();
        private readonly List<Socket> _open = new List<Socket>();
        private TcpListener _listener;
        private int _connections;
        private volatile bool _stopping;

        public Relay(int listenPort, int targetPort) { _listenPort = listenPort; _targetPort = targetPort; }

        public void Start() {
            _listener = new TcpListener(IPAddress.Any, _listenPort);
            _listener.Start();
            Log.Write("listening on port " + _listenPort + ", passing to 127.0.0.1:" + _targetPort);
            StartThread(AcceptLoop);
        }

        public void Stop() {
            _stopping = true;
            try { _listener.Stop(); } catch (SocketException) { }
            lock (_lock) {
                foreach (Socket s in _open) s.Close();
                _open.Clear();
            }
            Log.Write("stopped");
        }

        private void AcceptLoop() {
            while (!_stopping) {
                Socket client;
                try {
                    client = _listener.AcceptSocket();
                } catch (Exception e) {
                    if (_stopping) return;
                    Log.Write("accept failed: " + e.Message);
                    Thread.Sleep(500);
                    continue;
                }
                if (Interlocked.Increment(ref _connections) > MaxConnections) {
                    Interlocked.Decrement(ref _connections);
                    Log.Write("refused a connection: " + MaxConnections + " are already open");
                    client.Close();
                    continue;
                }
                Socket accepted = client;
                StartThread(delegate {
                    try { Serve(accepted); }
                    catch (Exception e) { if (!_stopping) Log.Write("connection error: " + e.Message); }
                    finally { Untrack(accepted); Interlocked.Decrement(ref _connections); }
                });
            }
        }

        private void Serve(Socket client) {
            Track(client);
            string who = client.RemoteEndPoint.ToString();
            client.NoDelay = true;

            // RDP clients speak first, so wait for data before touching WMC.
            // That way a check, or a port scan, never opens an extender session.
            client.ReceiveTimeout = FirstDataTimeoutMs;
            byte[] first = new byte[CopyBufferSize];
            int count = client.Receive(first);
            if (count == 0) return;
            if (first[0] == (byte)Hello[0]) {
                while (count < Hello.Length) {
                    int n = client.Receive(first, count, Hello.Length - count, SocketFlags.None);
                    if (n == 0) return;
                    count += n;
                }
                if (Encoding.ASCII.GetString(first, 0, Hello.Length) == Hello) {
                    client.Send(Encoding.ASCII.GetBytes(HelloReply));
                    client.Shutdown(SocketShutdown.Send);
                }
                return;
            }
            client.ReceiveTimeout = 0;

            Socket server = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            Track(server);
            try {
                try {
                    server.Connect(IPAddress.Loopback, _targetPort);
                } catch (SocketException e) {
                    Log.Write(who + ": the extender port " + _targetPort + " did not answer: " + e.Message);
                    return;
                }
                server.NoDelay = true;
                client.SendBufferSize = NetworkSendBuffer;
                KeepAlive(client);
                Log.Write(who + ": connected");
                SendAll(server, first, count);

                // One direction on its own thread, the other on this one.
                long down = 0;
                Thread fromServer = StartThread(delegate { down = Copy(server, client); });
                long up = count + Copy(client, server);
                fromServer.Join();
                Log.Write(who + ": closed, " + (down / 1024) + " KB to the extender, " + (up / 1024) + " KB from it");
            } finally {
                Untrack(server);
            }
        }

        // Copies until one side finishes. A clean finish passes the "no more
        // data" on, so anything already sent still arrives; an error closes both.
        private static long Copy(Socket from, Socket to) {
            byte[] buffer = new byte[CopyBufferSize];
            long total = 0;
            try {
                int n;
                while ((n = from.Receive(buffer)) > 0) {
                    SendAll(to, buffer, n);
                    total += n;
                }
                to.Shutdown(SocketShutdown.Send);
            } catch (SocketException) {
                from.Close(); to.Close();
            } catch (ObjectDisposedException) {
                from.Close(); to.Close();
            }
            return total;
        }

        private static void SendAll(Socket to, byte[] data, int count) {
            int sent = 0;
            while (sent < count) sent += to.Send(data, sent, count - sent, SocketFlags.None);
        }

        // Notice an extender that vanished (Wi-Fi gone, power cut) so its
        // Media Center session is let go: first check after 15 s, then every 3 s.
        private static void KeepAlive(Socket s) {
            byte[] v = new byte[12];
            BitConverter.GetBytes(1u).CopyTo(v, 0);
            BitConverter.GetBytes(15000u).CopyTo(v, 4);
            BitConverter.GetBytes(3000u).CopyTo(v, 8);
            s.IOControl(IOControlCode.KeepAliveValues, v, null);
        }

        private void Track(Socket s) {
            lock (_lock) {
                if (!_stopping) { _open.Add(s); return; }
            }
            s.Close();
        }
        private void Untrack(Socket s) {
            lock (_lock) _open.Remove(s);
            s.Close();
        }

        private static Thread StartThread(ThreadStart body) {
            Thread t = new Thread(body);
            t.IsBackground = true;
            t.Start();
            return t;
        }
    }

    public static class Log {
        public static bool ToConsole;
        private const long MaxBytes = 1024 * 1024;
        private static readonly object Gate = new object();
        private static readonly string Dir = Path.Combine(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SoftSled"), "Relay");

        // Logging must never stop the relay, so a failed write is dropped.
        public static void Write(string message) {
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + message;
            lock (Gate) {
                if (ToConsole) { Console.WriteLine(line); return; }
                try {
                    Directory.CreateDirectory(Dir);
                    string file = Path.Combine(Dir, "relay.log");
                    FileInfo info = new FileInfo(file);
                    if (info.Exists && info.Length > MaxBytes) {
                        string old = Path.Combine(Dir, "relay.old.log");
                        File.Delete(old);
                        File.Move(file, old);
                    }
                    File.AppendAllText(file, line + Environment.NewLine);
                } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }
}
