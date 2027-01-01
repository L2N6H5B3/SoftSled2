// TermsrvPatch — re-applyable patcher for the Windows Terminal Services
// session-licence limit that blocks Media Center Extender (EH-Tcp) sessions.
//
// Runs ON THE EXTENDER HOST, elevated. It edits the host's OWN
// %WINDIR%\System32\termsrv.dll in place (one byte in CDefPolicy::Query), so no
// Microsoft binary is shipped. See TermsrvPatcher.cs for the full rationale.
//
// Usage:
//   TermsrvPatch                 show the current state of termsrv.dll
//   TermsrvPatch status
//   TermsrvPatch patch           apply the patch (stops/starts TermService)
//   TermsrvPatch restore         revert to the original (from backup or byte)
//
// Options:
//   -y, --yes        don't prompt for confirmation
//   --no-restart     edit the file only; don't stop/start TermService
//                    (the change then takes effect on the next reboot)
//   --file <path>    operate on a specific DLL instead of the system one
//                    (for inspecting a copy; never touches services)
//
// Re-applying: a Windows feature/quality update can replace termsrv.dll and
// revert the patch. Just run `TermsrvPatch patch` again (e.g. from a scheduled
// task at logon). The tool is idempotent and refuses any build it doesn't
// recognise rather than risk corrupting it.
//
// Build (from this folder; build.cmd does the same):
//   %WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe /nologo /platform:anycpu
//       /win32manifest:app.manifest /out:TermsrvPatch.exe *.cs

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace SoftSled.TermsrvPatch {

    internal static class Program {

        private const string BackupSuffix = ".softsled-backup";

        private static int Main(string[] args) {
            Console.WriteLine("SoftSled TermsrvPatch — Terminal Services extender-session licence patch");
            Console.WriteLine();

            string cmd = "status";
            bool yes = false, noRestart = false;
            string fileOverride = null;

            for (int i = 0; i < args.Length; i++) {
                string a = args[i];
                switch (a.ToLowerInvariant()) {
                    case "status": case "patch": case "restore": case "help":
                    case "-h": case "--help": case "/?":
                        cmd = a.TrimStart('-', '/').ToLowerInvariant();
                        if (cmd == "h") cmd = "help";
                        break;
                    case "-y": case "--yes": yes = true; break;
                    case "--no-restart": noRestart = true; break;
                    case "--file":
                        if (i + 1 >= args.Length) { Console.Error.WriteLine("--file needs a path."); return 2; }
                        fileOverride = args[++i];
                        break;
                    default:
                        Console.Error.WriteLine("Unknown argument: " + a);
                        return 2;
                }
            }

            if (cmd == "help") { PrintHelp(); return 0; }

            string target = fileOverride ?? SystemTermsrvPath();
            bool customFile = fileOverride != null;
            Console.WriteLine("Target: " + target);
            if (File.Exists(target)) Console.WriteLine("Version: " + SafeVersion(target));
            Console.WriteLine();

            switch (cmd) {
                case "status":  return DoStatus(target);
                case "patch":   return DoPatchOrRestore(target, patch: true,  yes: yes, noRestart: noRestart || customFile, customFile: customFile);
                case "restore": return DoPatchOrRestore(target, patch: false, yes: yes, noRestart: noRestart || customFile, customFile: customFile);
                default:        PrintHelp(); return 2;
            }
        }

        // ---- status ---------------------------------------------------

        private static int DoStatus(string target) {
            if (!File.Exists(target)) { Console.WriteLine("File not found."); return 1; }
            var state = TermsrvPatcher.InspectFile(target);
            Console.WriteLine("Patch state: " + Describe(state));
            string backup = target + BackupSuffix;
            if (File.Exists(backup)) Console.WriteLine("Backup present: " + Path.GetFileName(backup));
            return state == TermsrvPatcher.PatchState.NotFound
                || state == TermsrvPatcher.PatchState.Ambiguous ? 1 : 0;
        }

        // ---- patch / restore ------------------------------------------

        private static int DoPatchOrRestore(string target, bool patch, bool yes, bool noRestart, bool customFile) {
            if (!customFile && !IsAdministrator()) {
                Console.Error.WriteLine("ERROR: run this elevated (as administrator).");
                return 3;
            }
            if (!File.Exists(target)) { Console.Error.WriteLine("ERROR: " + target + " not found."); return 1; }

            byte[] bytes;
            try { bytes = File.ReadAllBytes(target); }
            catch (Exception ex) { Console.Error.WriteLine("ERROR reading file: " + ex.Message); return 1; }

            // Classify before touching anything.
            var state = TermsrvPatcher.Inspect(bytes);
            Console.WriteLine("Current patch state: " + Describe(state));
            switch (state) {
                case TermsrvPatcher.PatchState.NotFound:
                    Console.Error.WriteLine("ERROR: the patch site was not found in this build.");
                    Console.Error.WriteLine("This termsrv.dll isn't recognised; no changes were made.");
                    Console.Error.WriteLine("Report the version above so a signature can be added.");
                    return 1;
                case TermsrvPatcher.PatchState.Ambiguous:
                    Console.Error.WriteLine("ERROR: the signature matched more than once — refusing to guess.");
                    return 1;
                case TermsrvPatcher.PatchState.Unexpected:
                    Console.Error.WriteLine("ERROR: the patch site holds an unexpected byte; no changes were made.");
                    return 1;
            }
            if (patch && state == TermsrvPatcher.PatchState.Patched) {
                Console.WriteLine("Already patched — nothing to do. [OK]");
                return 0;
            }
            if (!patch && state == TermsrvPatcher.PatchState.Original) {
                Console.WriteLine("Already at the original — nothing to do. [OK]");
                return 0;
            }

            Console.WriteLine();
            Console.WriteLine(patch
                ? "About to PATCH termsrv.dll to allow the extender session (removes the licence limit)."
                : "About to RESTORE the original termsrv.dll.");
            if (!customFile && !noRestart)
                Console.WriteLine("Remote Desktop Services will be briefly stopped and restarted.");
            if (!Confirm(yes)) { Console.WriteLine("Cancelled."); return 0; }

            // For a restore, prefer a pristine backup if we have one.
            byte[] newBytes;
            string backup = target + BackupSuffix;
            if (!patch && File.Exists(backup)) {
                try { newBytes = File.ReadAllBytes(backup); Console.WriteLine("Using backup copy for restore."); }
                catch (Exception ex) { Console.Error.WriteLine("ERROR reading backup: " + ex.Message); return 1; }
            } else {
                var r = TermsrvPatcher.Apply(bytes, patch);
                if ((patch && r != TermsrvPatcher.PatchState.Patched) ||
                    (!patch && r != TermsrvPatcher.PatchState.Original)) {
                    Console.Error.WriteLine("ERROR: could not apply the byte change (" + Describe(r) + ").");
                    return 1;
                }
                newBytes = bytes;
            }

            if (customFile) {
                // Inspect-a-copy mode: just write it back, no services.
                try { File.WriteAllBytes(target, newBytes); }
                catch (Exception ex) { Console.Error.WriteLine("ERROR writing file: " + ex.Message); return 1; }
                Console.WriteLine("Done (file only). [OK]");
                return 0;
            }

            // Take ownership so the protected file is writable.
            try {
                Console.WriteLine("Taking ownership / granting Administrators full control...");
                HostFileAccess.GrantAdminsFullControl(target);
            } catch (Exception ex) {
                Console.Error.WriteLine("ERROR taking ownership: " + ex.Message);
                return 1;
            }

            // Keep one pristine backup of the original (never overwrite it).
            if (patch && !File.Exists(backup)) {
                try { File.Copy(target, backup); Console.WriteLine("Backed up original to " + Path.GetFileName(backup)); }
                catch (Exception ex) { Console.WriteLine("WARNING: could not back up: " + ex.Message); }
            }

            // Stop the service so the DLL is unloaded, then write, then start.
            bool stopped = false;
            if (!noRestart) stopped = ServiceControl.TryStopTermService(Console.WriteLine);

            bool rebootNeeded;
            if (!WriteProtected(target, newBytes, out rebootNeeded)) {
                // WriteProtected already logged; it only returns false on a hard failure.
                return 1;
            }
            if (!stopped && !noRestart) rebootNeeded = true; // couldn't cycle the service cleanly

            if (!noRestart) {
                ServiceControl.TryStartTermService(Console.WriteLine);
            }

            // Restore TrustedInstaller ownership to match how Windows ships it.
            HostFileAccess.RestoreTrustedInstallerOwner(target);

            // Verify the on-disk result.
            var after = TermsrvPatcher.InspectFile(target);
            Console.WriteLine();
            Console.WriteLine("On-disk state now: " + Describe(after));
            bool ok = patch ? after == TermsrvPatcher.PatchState.Patched
                            : after == TermsrvPatcher.PatchState.Original;
            if (!ok) {
                Console.Error.WriteLine("ERROR: the file is not in the expected state after writing.");
                return 1;
            }

            if (rebootNeeded || noRestart)
                Console.WriteLine("REBOOT REQUIRED for the running Terminal Services to load the new file.");
            else
                Console.WriteLine(patch ? "Patched and service restarted. [OK]"
                                        : "Restored and service restarted. [OK]");
            return 0;
        }

        /// <summary>
        /// Write <paramref name="bytes"/> to <paramref name="target"/>. Tries a
        /// direct overwrite first; if the file is still mapped by a running
        /// service (sharing violation), renames the live file aside and drops the
        /// new one in its place, which takes effect on reboot. Returns false only
        /// on an unrecoverable error.
        /// </summary>
        private static bool WriteProtected(string target, byte[] bytes, out bool rebootNeeded) {
            rebootNeeded = false;
            try {
                File.WriteAllBytes(target, bytes);
                Console.WriteLine("Wrote patched file in place (" + bytes.Length + " bytes). [OK]");
                return true;
            } catch (Exception exDirect) {
                Console.WriteLine("    Direct write blocked (file in use): " + exDirect.Message);
            }

            // Fallback: rename the in-use file aside, write the new one, schedule
            // the old to be removed on reboot.
            try {
                string aside = target + ".softsled-old-" + DateTime.Now.ToString("yyyyMMddHHmmss");
                if (!MoveFileEx(target, aside, MOVEFILE_REPLACE_EXISTING))
                    throw new IOException("rename aside failed (" + Marshal.GetLastWin32Error() + ")");
                File.WriteAllBytes(target, bytes);
                MoveFileEx(aside, null, MOVEFILE_DELAY_UNTIL_REBOOT); // delete old copy on reboot
                rebootNeeded = true;
                Console.WriteLine("Swapped the file via rename; old copy will be removed on reboot. [OK]");
                return true;
            } catch (Exception exSwap) {
                Console.Error.WriteLine("ERROR: could not replace the file: " + exSwap.Message);
                Console.Error.WriteLine("Stop Remote Desktop Services (or reboot) and try again.");
                return false;
            }
        }

        // ---- helpers --------------------------------------------------

        private static string SystemTermsrvPath() {
            // If we're a 32-bit process on 64-bit Windows, %WINDIR%\System32 is
            // redirected to SysWOW64 — use the Sysnative alias to reach the real
            // (64-bit) System32 where the running termsrv.dll lives.
            string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string sub = (Environment.Is64BitOperatingSystem && !Environment.Is64BitProcess)
                         ? "Sysnative" : "System32";
            return Path.Combine(win, sub, "termsrv.dll");
        }

        private static string SafeVersion(string path) {
            try { return FileVersionInfoString(path); } catch { return "(unknown)"; }
        }

        private static string FileVersionInfoString(string path) {
            var fvi = System.Diagnostics.FileVersionInfo.GetVersionInfo(path);
            return fvi.FileVersion ?? "(none)";
        }

        private static bool IsAdministrator() {
            try {
                using (var id = WindowsIdentity.GetCurrent())
                    return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            } catch { return false; }
        }

        private static bool Confirm(bool yes) {
            if (yes) return true;
            Console.Write("Proceed? [y/N] ");
            string s = Console.ReadLine();
            return s != null && (s.Trim().ToLowerInvariant() == "y" || s.Trim().ToLowerInvariant() == "yes");
        }

        private static string Describe(TermsrvPatcher.PatchState s) {
            switch (s) {
                case TermsrvPatcher.PatchState.Original:   return "ORIGINAL (licence limit enforced)";
                case TermsrvPatcher.PatchState.Patched:    return "PATCHED (extender session allowed)";
                case TermsrvPatcher.PatchState.NotFound:   return "NOT FOUND (unrecognised build)";
                case TermsrvPatcher.PatchState.Ambiguous:  return "AMBIGUOUS (signature matched twice)";
                case TermsrvPatcher.PatchState.Unexpected: return "UNEXPECTED (site holds an unknown byte)";
                default: return s.ToString();
            }
        }

        private static void PrintHelp() {
            Console.WriteLine("Commands:");
            Console.WriteLine("  status           show the current patch state (default)");
            Console.WriteLine("  patch            apply the extender-session licence patch");
            Console.WriteLine("  restore          revert to the original termsrv.dll");
            Console.WriteLine();
            Console.WriteLine("Options:");
            Console.WriteLine("  -y, --yes        don't prompt for confirmation");
            Console.WriteLine("  --no-restart     edit the file only; change takes effect on next reboot");
            Console.WriteLine("  --file <path>    inspect/patch a specific DLL copy (never touches services)");
            Console.WriteLine();
            Console.WriteLine("Run elevated. A Windows update can revert the patch — just run `patch` again.");
        }

        // ---- MoveFileEx -----------------------------------------------

        private const int MOVEFILE_REPLACE_EXISTING   = 0x1;
        private const int MOVEFILE_DELAY_UNTIL_REBOOT = 0x4;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool MoveFileEx(string existing, string newName, int flags);
    }
}
