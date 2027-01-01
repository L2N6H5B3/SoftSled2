using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace SoftSled.HostSetup {

    /// <summary>
    /// Installs or removes the optional SoftSled relay: a small Windows service
    /// that stops Wi-Fi from slowing down Media Center's screens (see
    /// HostRelay\SoftSledRelay.cs for why). Its program is embedded in this
    /// tool. Media Center itself is not changed.
    /// </summary>
    internal static class RelayActions {

        private const string ServiceName = "SoftSledRelay";
        private const string RuleName    = "SoftSled Relay";
        private const string ExeName     = "SoftSledRelay.exe";
        private const int    Port        = 3392;

        private const int ErrorServiceNotActive = 1062;

        private static string ProgramDir =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "SoftSled", "Relay");
        private static string ProgramPath => Path.Combine(ProgramDir, ExeName);
        private static string LogDir =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SoftSled", "Relay");

        public static bool IsInstalled() {
            using (var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + ServiceName))
                return key != null;
        }

        /// <summary>True if a SoftSled relay answers on this PC.</summary>
        public static bool IsAnswering() {
            try {
                using (var client = new TcpClient()) {
                    client.Connect("127.0.0.1", Port);
                    client.ReceiveTimeout = 2000;
                    var stream = client.GetStream();
                    byte[] hello = Encoding.ASCII.GetBytes("SSLD-RELAY?\n");
                    stream.Write(hello, 0, hello.Length);
                    string reply = new StreamReader(stream, Encoding.ASCII).ReadLine();
                    return reply != null && reply.StartsWith("SSLD-RELAY ");
                }
            } catch (SocketException) { return false; }
              catch (IOException) { return false; }
        }

        public static bool Install(Action<string> log) {
            log("• Installing the SoftSled relay (faster screens over Wi-Fi)");
            bool existed = IsInstalled();
            if (existed) StopService(log);

            // With our own service stopped, whatever holds the port is someone else's.
            for (int i = 0; existed && i < 20 && PortInUse(); i++) Thread.Sleep(500);
            if (PortInUse()) {
                log("    ERROR: port " + Port + " is already in use by another program.");
                log("    If the relay.ps1 test window is open, close it and try again.");
                if (existed) Sc(log, "start " + ServiceName);
                return false;
            }

            Directory.CreateDirectory(ProgramDir);
            WriteProgram(SetupActions.GetResourceBytes(ExeName));
            log("    Program: " + ProgramPath);

            // The service account may write its log, and nothing else.
            Directory.CreateDirectory(LogDir);
            if (!Run(log, "icacls.exe", "\"" + LogDir + "\" /grant *S-1-5-19:(OI)(CI)M")) return false;

            string settings = ServiceName + " binPath= \"\\\"" + ProgramPath + "\\\"\" start= auto"
                            + " obj= \"NT AUTHORITY\\LocalService\" DisplayName= \"SoftSled Relay\"";
            if (!Sc(log, (existed ? "config " : "create ") + settings)) return false;
            Sc(log, "description " + ServiceName +
                    " \"Passes extender traffic to Windows Media Center so that Wi-Fi does not slow it down.\"");
            // Start it again if it ever stops unexpectedly.
            Sc(log, "failure " + ServiceName + " reset= 86400 actions= restart/5000/restart/5000/restart/60000");
            log("    Service: SoftSled Relay (starts with Windows)");

            RemoveFirewallRule();
            if (!Run(log, "netsh.exe", "advfirewall firewall add rule name=\"" + RuleName + "\" dir=in action=allow" +
                    " protocol=TCP localport=" + Port + " program=\"" + ProgramPath + "\" remoteip=localsubnet"))
                return false;
            log("    Firewall: TCP " + Port + " opened to the local network only");

            if (!Sc(log, "start " + ServiceName)) return false;
            for (int i = 0; i < 20; i++) {
                if (IsAnswering()) {
                    log("    The relay is running. [OK]");
                    return true;
                }
                Thread.Sleep(500);
            }
            log("    ERROR: the service was started but does not answer. See " + Path.Combine(LogDir, "relay.log"));
            return false;
        }

        public static bool Remove(Action<string> log) {
            log("• Removing the SoftSled relay");
            if (!IsInstalled()) {
                log("    Not installed — nothing to remove. [OK]");
                return true;
            }
            StopService(log);
            if (!Sc(log, "delete " + ServiceName)) return false;
            RemoveFirewallRule();
            Retry(() => { if (File.Exists(ProgramPath)) File.Delete(ProgramPath); });
            if (Directory.Exists(ProgramDir) && !Directory.EnumerateFileSystemEntries(ProgramDir).Any())
                Directory.Delete(ProgramDir);
            log("    Service, firewall rule and program removed. [OK]");
            return true;
        }

        // ---- Helpers --------------------------------------------------

        private static bool PortInUse() {
            return IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == Port);
        }

        // Asks the service to stop; it finishes stopping a moment later.
        private static void StopService(Action<string> log) {
            string output;
            int code = Execute("sc.exe", "stop " + ServiceName, out output);
            if (code != 0 && code != ErrorServiceNotActive)
                log("    WARNING: could not stop the service: " + output);
        }

        // The program file stays locked for a moment after the service stops.
        private static void WriteProgram(byte[] bytes) {
            Retry(() => File.WriteAllBytes(ProgramPath, bytes));
        }

        private static void Retry(Action action) {
            for (int attempt = 1; ; attempt++) {
                try { action(); return; }
                catch (Exception ex) {
                    if (attempt >= 20 || !(ex is IOException || ex is UnauthorizedAccessException)) throw;
                    Thread.Sleep(500);
                }
            }
        }

        private static void RemoveFirewallRule() {
            string output;   // fails harmlessly when there is no such rule
            Execute("netsh.exe", "advfirewall firewall delete rule name=\"" + RuleName + "\"", out output);
        }

        private static bool Sc(Action<string> log, string arguments) { return Run(log, "sc.exe", arguments); }

        private static bool Run(Action<string> log, string file, string arguments) {
            string output;
            int code = Execute(file, arguments, out output);
            if (code == 0) return true;
            log("    ERROR: " + file + " failed (" + code + "): " + output);
            return false;
        }

        internal static int Execute(string file, string arguments, out string output) {
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, file), arguments) {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            };
            using (var process = Process.Start(info)) {
                output = process.StandardOutput.ReadToEnd().Trim();
                process.WaitForExit();
                return process.ExitCode;
            }
        }
    }
}
