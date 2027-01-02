using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

namespace SoftSled.HostSetup {

    /// <summary>
    /// Installs or removes the optional tray monitor that watches termsrv.dll and
    /// offers to reapply the extender-session patch after a Windows update reverts
    /// it. Like the Features add-in, the monitor's source is embedded in this tool
    /// and compiled on the host with the in-box .NET compiler, so there's nothing
    /// extra to build or ship and the patch logic stays identical to the rest of
    /// SoftSled (Tools\TermsrvMonitor + the shared Tools\TermsrvPatch files).
    ///
    /// <para>The compiled <c>SoftSledTermsrvMonitor.exe</c> goes in
    /// <c>%ProgramFiles%\SoftSled\TermsrvMonitor</c>, and a Task Scheduler entry
    /// starts it at the signed-in user's logon with highest privileges (interactive
    /// token, no stored password) so it runs elevated in their session without a
    /// UAC prompt each time.</para>
    /// </summary>
    internal static class TermsrvMonitorActions {

        private const string ResourcePrefix = "Monitor/";
        private const string ExeName        = "SoftSledTermsrvMonitor.exe";
        private const string TaskName       = "SoftSled Termsrv Monitor";

        private static string InstallDir =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                         "SoftSled", "TermsrvMonitor");
        private static string ExePath => Path.Combine(InstallDir, ExeName);

        private static string SoftSledDir =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "SoftSled");

        // ---- Detection ------------------------------------------------

        /// <summary>True if the monitor is installed (program present and a logon
        /// task registered for it).</summary>
        public static bool IsInstalled() { return File.Exists(ExePath) && TaskExists(); }

        private static bool TaskExists() {
            try {
                string output;
                return RelayActions.Execute("schtasks.exe", "/Query /TN \"" + TaskName + "\"", out output) == 0;
            } catch {
                return false;
            }
        }

        // ---- Install --------------------------------------------------

        public static bool Install(Action<string> log) {
            log("• Installing the Terminal Services patch monitor (tray)");
            if (!Windows11Actions.IsWindows11()) {
                log("    Not Windows 11 — the monitor isn't needed here. [OK]");
                return true;
            }

            string csc = CscPath();
            if (csc == null) {
                log("    ERROR: the in-box .NET compiler (csc.exe) was not found. Cannot build the monitor.");
                return false;
            }

            // 1) Compile the monitor from the embedded source.
            if (!Build(log, csc)) return false;
            if (!File.Exists(ExePath)) {
                log("    ERROR: the monitor was not built. See the messages above.");
                return false;
            }
            log("    Built " + ExePath);

            // 2) Register the logon task (runs it elevated in the user's session).
            if (!RegisterTask(log)) return false;

            // 3) Start it now so the user doesn't have to sign out and back in.
            string runOut;
            int run = RelayActions.Execute("schtasks.exe", "/Run /TN \"" + TaskName + "\"", out runOut);
            if (run == 0) log("    Monitor started. It will also start automatically at sign-in. [OK]");
            else          log("    Installed; it will start at your next sign-in. [OK]");

            return true;
        }

        private static bool Build(Action<string> log, string csc) {
            string buildDir = Path.Combine(SoftSledDir, "Build-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(buildDir);
            try {
                // Unpack every embedded Monitor/* source file.
                foreach (string name in Assembly.GetExecutingAssembly().GetManifestResourceNames()
                                                .Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal)))
                    File.WriteAllBytes(Path.Combine(buildDir, name.Substring(ResourcePrefix.Length)),
                                       SetupActions.GetResourceBytes(name));

                Directory.CreateDirectory(InstallDir);
                string outExe = Path.Combine(buildDir, ExeName);

                string args =
                    "/nologo /target:winexe /platform:anycpu " +
                    "/win32manifest:app.manifest " +
                    "/reference:System.dll /reference:System.Core.dll /reference:System.Drawing.dll " +
                    "/reference:System.Windows.Forms.dll /reference:System.ServiceProcess.dll " +
                    "/out:\"" + outExe + "\" " +
                    "TrayProgram.cs TermsrvApply.cs TermsrvPatcher.cs ServiceControl.cs HostFileAccess.cs";

                int code = RunCapturing(log, csc, args, buildDir);
                if (code != 0) { log("    ERROR: compiling the monitor failed (" + code + ")."); return false; }

                // Copy the built program into place (replacing any older copy).
                File.Copy(outExe, ExePath, true);
                return true;
            } catch (Exception ex) {
                log("    ERROR building the monitor: " + ex.Message);
                return false;
            } finally {
                try { Directory.Delete(buildDir, true); }
                catch (Exception ex) { log("    WARNING: could not delete " + buildDir + ": " + ex.Message); }
            }
        }

        // Registers a logon task for the console user, elevated, no stored
        // password (interactive token). schtasks reads the XML as UTF-16.
        private static bool RegisterTask(Action<string> log) {
            string user;
            try { user = Windows11Actions.CurrentSessionUser(); }
            catch (Exception ex) { log("    ERROR: could not determine the signed-in user: " + ex.Message); return false; }

            string xml = TaskXml(user, ExePath);
            string xmlPath = Path.Combine(Path.GetTempPath(), "SoftSledTermsrvMonitor-" + Guid.NewGuid().ToString("N") + ".xml");
            try {
                File.WriteAllText(xmlPath, xml, Encoding.Unicode);
                string output;
                int code = RelayActions.Execute("schtasks.exe",
                    "/Create /TN \"" + TaskName + "\" /XML \"" + xmlPath + "\" /F", out output);
                if (code != 0) {
                    log("    ERROR: could not register the logon task (" + code + "). " + output);
                    return false;
                }
                log("    Registered the logon task for " + user + " (runs at sign-in, elevated). [OK]");
                return true;
            } catch (Exception ex) {
                log("    ERROR registering the task: " + ex.Message);
                return false;
            } finally {
                try { File.Delete(xmlPath); } catch { /* temporary */ }
            }
        }

        // ---- Remove ---------------------------------------------------

        public static bool Remove(Action<string> log) {
            log("• Removing the Terminal Services patch monitor (tray)");

            // Stop any running instance first.
            string endOut;
            RelayActions.Execute("schtasks.exe", "/End /TN \"" + TaskName + "\"", out endOut);
            foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ExeName))) {
                try { p.Kill(); p.WaitForExit(3000); } catch { /* best effort */ }
            }

            // Delete the task.
            if (TaskExists()) {
                string output;
                int code = RelayActions.Execute("schtasks.exe", "/Delete /TN \"" + TaskName + "\" /F", out output);
                if (code != 0) { log("    ERROR: could not remove the task (" + code + "). " + output); return false; }
                log("    Logon task removed.");
            }

            // Delete the installed program / folder.
            try {
                if (File.Exists(ExePath)) File.Delete(ExePath);
                if (Directory.Exists(InstallDir) && !Directory.EnumerateFileSystemEntries(InstallDir).Any())
                    Directory.Delete(InstallDir);
                if (Directory.Exists(SoftSledDir) && !Directory.EnumerateFileSystemEntries(SoftSledDir).Any())
                    Directory.Delete(SoftSledDir);
            } catch (Exception ex) {
                log("    WARNING: could not delete the program files: " + ex.Message);
            }

            log("    Monitor removed. [OK]");
            return true;
        }

        // ---- Helpers --------------------------------------------------

        private static string CscPath() {
            string p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                                    "Microsoft.NET", "Framework", "v4.0.30319", "csc.exe");
            return File.Exists(p) ? p : null;
        }

        // Like RelayActions.Execute but takes a full path, sets a working
        // directory, and captures stdout+stderr (so compiler errors are logged).
        private static int RunCapturing(Action<string> log, string exe, string args, string workDir) {
            var info = new ProcessStartInfo(exe, args) {
                WorkingDirectory       = workDir,
                UseShellExecute        = false,
                CreateNoWindow         = true,
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
            };
            using (var process = new Process { StartInfo = info }) {
                DataReceivedEventHandler show = (s, e) => {
                    if (!string.IsNullOrWhiteSpace(e.Data)) log("    " + e.Data.TrimEnd());
                };
                process.OutputDataReceived += show;
                process.ErrorDataReceived += show;
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                process.WaitForExit();
                return process.ExitCode;
            }
        }

        private static string TaskXml(string user, string exePath) {
            string u = Xml(user);
            return
"<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
"<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
"  <RegistrationInfo>\r\n" +
"    <Description>Watches termsrv.dll and offers to reapply the SoftSled extender-session patch after a Windows update reverts it.</Description>\r\n" +
"    <Author>SoftSled Host Setup</Author>\r\n" +
"  </RegistrationInfo>\r\n" +
"  <Triggers>\r\n" +
"    <LogonTrigger>\r\n" +
"      <Enabled>true</Enabled>\r\n" +
"      <UserId>" + u + "</UserId>\r\n" +
"    </LogonTrigger>\r\n" +
"  </Triggers>\r\n" +
"  <Principals>\r\n" +
"    <Principal id=\"Author\">\r\n" +
"      <UserId>" + u + "</UserId>\r\n" +
"      <LogonType>InteractiveToken</LogonType>\r\n" +
"      <RunLevel>HighestAvailable</RunLevel>\r\n" +
"    </Principal>\r\n" +
"  </Principals>\r\n" +
"  <Settings>\r\n" +
"    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n" +
"    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n" +
"    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n" +
"    <AllowHardTerminate>true</AllowHardTerminate>\r\n" +
"    <StartWhenAvailable>true</StartWhenAvailable>\r\n" +
"    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>\r\n" +
"    <IdleSettings>\r\n" +
"      <StopOnIdleEnd>false</StopOnIdleEnd>\r\n" +
"      <RestartOnIdle>false</RestartOnIdle>\r\n" +
"    </IdleSettings>\r\n" +
"    <AllowStartOnDemand>true</AllowStartOnDemand>\r\n" +
"    <Enabled>true</Enabled>\r\n" +
"    <Hidden>false</Hidden>\r\n" +
"    <RunOnlyIfIdle>false</RunOnlyIfIdle>\r\n" +
"    <WakeToRun>false</WakeToRun>\r\n" +
"    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n" +
"    <Priority>7</Priority>\r\n" +
"  </Settings>\r\n" +
"  <Actions Context=\"Author\">\r\n" +
"    <Exec>\r\n" +
"      <Command>" + Xml(exePath) + "</Command>\r\n" +
"    </Exec>\r\n" +
"  </Actions>\r\n" +
"</Task>\r\n";
        }

        private static string Xml(string s) {
            return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
        }
    }
}
