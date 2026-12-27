using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.Win32;

namespace SoftSled.HostSetup {

    /// <summary>
    /// Installs or removes the optional SoftSled Features add-in for Media
    /// Center (Tools\WmcAddIn). Its source files and install script are embedded
    /// in this tool, because the add-in has to be built on this PC, against its
    /// own version of Media Center.
    /// </summary>
    internal static class AddInActions {

        private const string ResourcePrefix = "AddIn/";
        // The Start menu row install.ps1 registers. Keep in step with it.
        private const string StripKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Media Center\Start Menu\Applications\{d6a1f6b2-5c1e-4a0f-9a59-3f1c2b7e8d41}";

        private static string SoftSledDir =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "SoftSled");
        private static string ProgramPath => Path.Combine(SoftSledDir, "WmcAddIn", "SoftSled.WmcAddIn.dll");

        /// <summary>True if any part of the add-in is on this PC, however it was installed.</summary>
        public static bool IsPresent() { return File.Exists(ProgramPath) || IsRegistered(); }

        /// <summary>True if the add-in is completely installed.</summary>
        public static bool IsInstalled() { return File.Exists(ProgramPath) && IsRegistered(); }

        private static bool IsRegistered() {
            using (var key = Registry.LocalMachine.OpenSubKey(StripKey)) return key != null;
        }

        public static bool Install(Action<string> log) {
            log("• Installing the SoftSled Features WMC Add-in");
            if (!RunScript(log, "")) return false;
            if (!IsInstalled()) {
                log("    ERROR: the add-in was not installed. See the messages above.");
                return false;
            }
            log("    The SoftSled Features WMC Add-in is installed. [OK]");
            return true;
        }

        public static bool Remove(Action<string> log) {
            log("• Removing the SoftSled Features WMC Add-in");
            if (!RunScript(log, " -Uninstall")) return false;
            if (IsPresent()) {
                log("    ERROR: part of the add-in is still installed. See the messages above.");
                return false;
            }
            log("    The SoftSled Features WMC Add-in is removed. [OK]");
            return true;
        }

        // Unpacks the files, runs install.ps1 and deletes them again. They go in
        // Program Files, not Temp: this runs as administrator, and there only an
        // administrator can change them first.
        private static bool RunScript(Action<string> log, string arguments) {
            string dir = Path.Combine(SoftSledDir, "Setup-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try {
                foreach (string name in Assembly.GetExecutingAssembly().GetManifestResourceNames()
                                                .Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal)))
                    File.WriteAllBytes(Path.Combine(dir, name.Substring(ResourcePrefix.Length)),
                                       SetupActions.GetResourceBytes(name));

                int code = RunPowerShell(log, dir, "-File \"" + Path.Combine(dir, "install.ps1") + "\"" + arguments);
                if (code == 0) return true;
                log("    ERROR: the install script failed (" + code + ").");
                return false;
            } finally {
                try { Directory.Delete(dir, true); }
                catch (Exception ex) { log("    WARNING: could not delete " + dir + ": " + ex.Message); }
                if (!Directory.EnumerateFileSystemEntries(SoftSledDir).Any()) Directory.Delete(SoftSledDir);
            }
        }

        private static int RunPowerShell(Action<string> log, string dir, string arguments) {
            var info = new ProcessStartInfo(
                Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                "-NoProfile -NonInteractive -ExecutionPolicy Bypass " + arguments) {
                WorkingDirectory = dir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using (var process = new Process { StartInfo = info }) {
                DataReceivedEventHandler show = (s, e) => {
                    if (!string.IsNullOrWhiteSpace(e.Data)) log("    " + e.Data.TrimEnd());
                };
                process.OutputDataReceived += show;
                process.ErrorDataReceived += show;
                process.Start();
                process.StandardInput.Close();   // PowerShell 2.0 can wait for input forever otherwise
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                process.WaitForExit();
                return process.ExitCode;
            }
        }
    }
}
