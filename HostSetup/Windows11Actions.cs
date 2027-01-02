using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using Microsoft.Win32;

namespace SoftSled.HostSetup {

    /// <summary>
    /// Optional step for Windows 11, which lacks two things that pairing needs:
    ///   1. The driver file that marks a network device as a Media Center
    ///      Extender (Microsoft's mcx2.inf). softsled-mcx.inf takes its place.
    ///      It has no program of its own: it uses umpass, which is part of
    ///      Windows. It matches the ID all extenders announce, Xboxes included.
    ///   2. The user's error reporting setting, which Mcx2Prov.exe copies to
    ///      the extender's account. Pairing fails with 0x80070002 without it.
    /// The private key of the driver's signing certificate was deleted after
    /// signing, so changing the .inf means a new certificate and catalog too.
    /// </summary>
    internal static class Windows11Actions {

        private const string InfName      = "softsled-mcx.inf";
        private const string CatName      = "softsled-mcx.cat";
        private const string CertResource = "softsled_driver_signing.cer";

        private const string ErrorReportingKey   = @"SOFTWARE\Microsoft\Windows\Windows Error Reporting";
        private const string ErrorReportingValue = "Disabled";

        private const int FirstWindows11Build = 22000;

        // pnputil exit codes that still mean the driver was added.
        private const int ErrorNoMoreItems           = 259;   // no device uses it yet
        private const int ErrorSuccessRebootRequired = 3010;

        // ---- Detection ------------------------------------------------

        public static bool IsWindows11() {
            using (var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion")) {
                int build;
                return key != null && int.TryParse(key.GetValue("CurrentBuildNumber") as string, out build)
                       && build >= FirstWindows11Build;
            }
        }

        /// <summary>True if both the driver and the registry value are there.</summary>
        public static bool IsInstalled() { return IsDriverInstalled() && HasErrorReportingValue(); }

        public static bool IsDriverInstalled() { return FindInstalledInfs().Length > 0; }

        private static bool HasErrorReportingValue() {
            try {
                using (var hive = OpenUserHive())
                using (var key = hive.OpenSubKey(ErrorReportingKey))
                    return key != null && key.GetValue(ErrorReportingValue) != null;
            } catch {
                return false;
            }
        }

        // ---- Install / remove -----------------------------------------

        public static bool Install(Action<string> log) {
            log("• Enabling extender pairing for Windows 11");
            if (!IsWindows11()) {
                log("    ERROR: this PC doesn't run Windows 11. No changes were made.");
                return false;
            }
            bool ok = InstallDriver(log);
            ok &= AddErrorReportingValue(log);
            // Windows 11 also refuses the extender's session at the Terminal
            // Services licence limit; patch termsrv.dll so it's allowed.
            ok &= TermsrvActions.Patch(log);
            WarnAboutOldMcx2Prov(log);
            return ok;
        }

        public static bool Remove(Action<string> log) {
            log("• Removing extender pairing for Windows 11");
            foreach (string inf in FindInstalledInfs()) {
                string output;
                int code = PnpUtil("/delete-driver " + inf + " /uninstall", out output);
                if (code != 0 && code != ErrorSuccessRebootRequired) {
                    log("    ERROR: pnputil failed (" + code + "): " + output);
                    return false;
                }
                log("    Driver removed (" + inf + ").");
                if (code == ErrorSuccessRebootRequired) log("    Restart this PC to finish removing it.");
            }
            var cert = LoadCertificate();
            SetupActions.RemoveCertificate(StoreName.TrustedPublisher, cert);
            SetupActions.RemoveCertificate(StoreName.Root, cert);
            log("    Driver signing certificate removed.");
            log("    The error reporting value stays: 0 is what Windows uses without it. [OK]");
            // Undo the Terminal Services patch too (part of the same option).
            TermsrvActions.Restore(log);
            return true;
        }

        private static bool InstallDriver(Action<string> log) {
            if (IsDriverInstalled()) {
                log("    The extender driver is already installed. [OK]");
                return true;
            }

            // Windows only accepts the driver if it trusts who signed it.
            var cert = LoadCertificate();
            SetupActions.AddCertificate(StoreName.Root, cert);
            SetupActions.AddCertificate(StoreName.TrustedPublisher, cert);
            log("    Trusted the driver's signing certificate: " + cert.Thumbprint);

            string dir = Path.Combine(Path.GetTempPath(), "SoftSledDriver-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try {
                string inf = Path.Combine(dir, InfName);
                File.WriteAllBytes(inf, SetupActions.GetResourceBytes(InfName));
                File.WriteAllBytes(Path.Combine(dir, CatName), SetupActions.GetResourceBytes(CatName));

                string output;
                int code = PnpUtil("/add-driver \"" + inf + "\" /install", out output);
                bool accepted = code == 0 || code == ErrorNoMoreItems || code == ErrorSuccessRebootRequired;
                if (!accepted || !IsDriverInstalled()) {
                    log("    ERROR: pnputil could not add the driver (" + code + "): " + output);
                    SetupActions.RemoveCertificate(StoreName.TrustedPublisher, cert);
                    SetupActions.RemoveCertificate(StoreName.Root, cert);
                    log("    Removed the signing certificate again.");
                    return false;
                }
                log("    Extender driver installed. [OK]");
                if (code == ErrorSuccessRebootRequired) log("    Restart this PC before pairing.");
                return true;
            } finally {
                try { Directory.Delete(dir, true); } catch { /* only a temporary copy */ }
            }
        }

        private static bool AddErrorReportingValue(Action<string> log) {
            try {
                using (var hive = OpenUserHive())
                using (var key = hive.CreateSubKey(ErrorReportingKey)) {
                    // Any value will do, so never change one that is there.
                    if (key.GetValue(ErrorReportingValue) != null) {
                        log("    The error reporting value is already there. [OK]");
                        return true;
                    }
                    key.SetValue(ErrorReportingValue, 0, RegistryValueKind.DWord);
                }
                log("    Added the error reporting value (Disabled = 0, so reporting stays on). [OK]");
                return true;
            } catch (Exception ex) {
                log("    ERROR adding the error reporting value: " + ex.Message);
                return false;
            }
        }

        // Builds before Windows 10 call a Windows function that has since
        // changed, and crash as soon as pairing starts.
        private static void WarnAboutOldMcx2Prov(Action<string> log) {
            string path = SetupActions.Mcx2ProvPath;
            if (!File.Exists(path)) return;
            var version = FileVersionInfo.GetVersionInfo(path);
            if (version.FileMajorPart >= 10) return;
            log("    WARNING: this PC has Mcx2Prov.exe " + version.FileMajorPart + "." + version.FileMinorPart + "." +
                version.FileBuildPart + ", which crashes on Windows 11.");
            log("    Pairing also needs the Windows 10 version of that file (10.0.10537). This tool doesn't include it.");
        }

        // ---- Helpers --------------------------------------------------

        // Windows keeps added drivers as oemNN.inf; ours is known by its catalog.
        private static string[] FindInstalledInfs() {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF");
            return Directory.GetFiles(dir, "oem*.inf").Where(IsOurInf).Select(Path.GetFileName).ToArray();
        }

        private static bool IsOurInf(string path) {
            try {
                return File.ReadAllText(path).IndexOf("CatalogFile=" + CatName, StringComparison.OrdinalIgnoreCase) >= 0;
            } catch (IOException) { return false; }
              catch (UnauthorizedAccessException) { return false; }
        }

        private static X509Certificate2 LoadCertificate() {
            return new X509Certificate2(SetupActions.GetResourceBytes(CertResource));
        }

        private static int PnpUtil(string arguments, out string output) {
            return RelayActions.Execute("pnputil.exe", arguments, out output);
        }

        // The value belongs to whoever runs Media Center. That's the person
        // signed in, who may have used another account to start this tool as
        // administrator, so HKEY_CURRENT_USER can be the wrong one.
        private static RegistryKey OpenUserHive() {
            string user = SessionInfo(WtsUserName), domain = SessionInfo(WtsDomainName);
            var sid = (SecurityIdentifier)new NTAccount(domain, user).Translate(typeof(SecurityIdentifier));
            var hive = Registry.Users.OpenSubKey(sid.Value, true);
            if (hive == null) throw new InvalidOperationException("The settings of " + user + " aren't loaded.");
            return hive;
        }

        private const int WtsCurrentSession = -1, WtsUserName = 5, WtsDomainName = 7;

        /// <summary>The interactive (console) user as DOMAIN\User — who should run
        /// the tray monitor at logon. This is the signed-in Media Center user,
        /// even when the tool was elevated with a different admin account.</summary>
        public static string CurrentSessionUser() {
            return SessionInfo(WtsDomainName) + "\\" + SessionInfo(WtsUserName);
        }

        private static string SessionInfo(int what) {
            IntPtr buffer;
            int bytes;
            if (!WTSQuerySessionInformation(IntPtr.Zero, WtsCurrentSession, what, out buffer, out bytes))
                throw new Win32Exception();
            try { return Marshal.PtrToStringUni(buffer); }
            finally { WTSFreeMemory(buffer); }
        }

        [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool WTSQuerySessionInformation(IntPtr server, int session, int what, out IntPtr buffer, out int bytes);

        [DllImport("wtsapi32.dll")]
        private static extern void WTSFreeMemory(IntPtr memory);
    }
}
