using System;
using System.IO;
using System.Runtime.InteropServices;

namespace SoftSled.TermsrvPatch {

    /// <summary>
    /// Applies (or reverts) the single-byte extender-session patch to the live
    /// system <c>termsrv.dll</c>: take ownership, keep one pristine backup, cycle
    /// Remote Desktop Services so the DLL is unloaded, write the new bytes, hand
    /// ownership back to TrustedInstaller, then verify on disk.
    ///
    /// <para>This is the one place that does the on-disk work, shared by the
    /// standalone <c>TermsrvPatch</c> CLI, by the <c>SoftSled Host Setup</c>
    /// "Enable Extender pairing for Windows 11" step, and by the tray monitor
    /// that reapplies the patch after a Windows update reverts it. The patch
    /// bytes themselves live once in <see cref="TermsrvPatcher"/>.</para>
    ///
    /// <para>All callers must be elevated. Messages are streamed through a
    /// <see cref="Action{String}"/> log so each host (console, WinForms, tray
    /// balloon) can present them however it likes.</para>
    /// </summary>
    internal static class TermsrvApply {

        public const string BackupSuffix = ".softsled-backup";

        /// <summary>
        /// The on-disk path of the running termsrv.dll. If this is a 32-bit
        /// process on 64-bit Windows, %WINDIR%\System32 is redirected to
        /// SysWOW64 — the Sysnative alias reaches the real 64-bit System32.
        /// </summary>
        public static string SystemTermsrvPath {
            get {
                string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                string sub = (Environment.Is64BitOperatingSystem && !Environment.Is64BitProcess)
                             ? "Sysnative" : "System32";
                return Path.Combine(win, sub, "termsrv.dll");
            }
        }

        /// <summary>Human-readable form of a patch state, for logs.</summary>
        public static string Describe(TermsrvPatcher.PatchState s) {
            switch (s) {
                case TermsrvPatcher.PatchState.Original:   return "ORIGINAL (licence limit enforced)";
                case TermsrvPatcher.PatchState.Patched:    return "PATCHED (extender session allowed)";
                case TermsrvPatcher.PatchState.NotFound:   return "NOT FOUND (unrecognised build)";
                case TermsrvPatcher.PatchState.Ambiguous:  return "AMBIGUOUS (signature matched twice)";
                case TermsrvPatcher.PatchState.Unexpected: return "UNEXPECTED (site holds an unknown byte)";
                default: return s.ToString();
            }
        }

        /// <summary>Read-only state of the live system termsrv.dll.</summary>
        public static TermsrvPatcher.PatchState SystemState() {
            return TermsrvPatcher.InspectFile(SystemTermsrvPath);
        }

        /// <summary>
        /// Apply (<paramref name="patch"/>=true) or revert (false) the patch on
        /// the live system termsrv.dll. When <paramref name="restartService"/> is
        /// true (the normal case) Remote Desktop Services is stopped before the
        /// write and started after, so the change takes effect without a reboot;
        /// when false, or when the service can't be cycled cleanly, the file is
        /// still written and <paramref name="rebootNeeded"/> is set.
        ///
        /// <para>Returns true only when the file ends in the intended state.
        /// Never throws — failures are logged and return false.</para>
        /// </summary>
        public static bool ApplyToSystem(bool patch, bool restartService,
                                         Action<string> log, out bool rebootNeeded) {
            rebootNeeded = false;
            string target = SystemTermsrvPath;

            if (!File.Exists(target)) { log("ERROR: " + target + " was not found."); return false; }

            byte[] bytes;
            try { bytes = File.ReadAllBytes(target); }
            catch (Exception ex) { log("ERROR reading " + target + ": " + ex.Message); return false; }

            // Classify before touching anything.
            var state = TermsrvPatcher.Inspect(bytes);
            log("Current patch state: " + Describe(state));
            switch (state) {
                case TermsrvPatcher.PatchState.NotFound:
                    log("ERROR: the patch site was not found — this termsrv.dll build isn't recognised.");
                    log("No changes were made. Report the file version so a signature can be added.");
                    return false;
                case TermsrvPatcher.PatchState.Ambiguous:
                    log("ERROR: the signature matched more than once — refusing to guess. No changes made.");
                    return false;
                case TermsrvPatcher.PatchState.Unexpected:
                    log("ERROR: the patch site holds an unexpected byte. No changes made.");
                    return false;
            }
            if (patch && state == TermsrvPatcher.PatchState.Patched) {
                log("Already patched — nothing to do. [OK]");
                return true;
            }
            if (!patch && state == TermsrvPatcher.PatchState.Original) {
                log("Not patched — nothing to undo. [OK]");
                RemoveBackupIfSame(target, bytes, log);
                return true;
            }

            // Change the one byte in the file that is there now. The backup is
            // never written back: Windows may have updated the file since.
            string backup = target + BackupSuffix;
            var r = TermsrvPatcher.Apply(bytes, patch);
            if ((patch && r != TermsrvPatcher.PatchState.Patched) ||
                (!patch && r != TermsrvPatcher.PatchState.Original)) {
                log("ERROR: could not apply the byte change (" + Describe(r) + ").");
                return false;
            }

            // Take ownership so the protected file is writable.
            try {
                log("Taking ownership / granting Administrators full control...");
                HostFileAccess.GrantAdminsFullControl(target);
            } catch (Exception ex) {
                log("ERROR taking ownership: " + ex.Message);
                return false;
            }

            // Keep one pristine backup of the original (never overwrite it).
            if (patch && !File.Exists(backup)) {
                try { File.Copy(target, backup); log("Backed up original to " + Path.GetFileName(backup)); }
                catch (Exception ex) { log("WARNING: could not back up: " + ex.Message); }
            }

            // Stop the service so the DLL is unloaded, then write, then start.
            bool stopped = false;
            if (restartService) stopped = ServiceControl.TryStopTermService(log);

            if (!WriteProtected(target, bytes, log, out rebootNeeded)) {
                // WriteProtected already logged; it only returns false on a hard failure.
                return false;
            }
            if (!stopped && restartService) rebootNeeded = true; // couldn't cycle the service cleanly

            if (restartService) ServiceControl.TryStartTermService(log);

            // Restore TrustedInstaller ownership to match how Windows ships it.
            HostFileAccess.RestoreTrustedInstallerOwner(target);

            // Verify the on-disk result.
            var after = TermsrvPatcher.InspectFile(target);
            log("On-disk state now: " + Describe(after));
            bool ok = patch ? after == TermsrvPatcher.PatchState.Patched
                            : after == TermsrvPatcher.PatchState.Original;
            if (!ok) {
                log("ERROR: the file is not in the expected state after writing.");
                return false;
            }

            if (!patch) RemoveBackupIfSame(target, bytes, log);

            if (rebootNeeded || !restartService)
                log("REBOOT REQUIRED for the running Terminal Services to load the new file.");
            else
                log(patch ? "Patched and service restarted. [OK]"
                          : "Patch undone and service restarted. [OK]");
            return true;
        }

        // The backup is only clutter once the file matches it again. If it is
        // another version, it may be the only copy, so it stays.
        private static void RemoveBackupIfSame(string target, byte[] current, Action<string> log) {
            string backup = target + BackupSuffix;
            try {
                if (!File.Exists(backup)) return;
                if (SameBytes(File.ReadAllBytes(backup), current)) {
                    File.Delete(backup);
                    log("Removed the backup, which is now the same as the file.");
                } else {
                    log("Kept " + Path.GetFileName(backup) + ", which is a different version.");
                }
            } catch (Exception ex) {
                log("WARNING: could not remove the backup: " + ex.Message);
            }
        }

        private static bool SameBytes(byte[] a, byte[] b) {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) return false;
            return true;
        }

        /// <summary>
        /// Write <paramref name="bytes"/> to <paramref name="target"/>. Tries a
        /// direct overwrite first; if the file is still mapped by a running
        /// service (sharing violation), renames the live file aside and drops the
        /// new one in its place, which takes effect on reboot. Returns false only
        /// on an unrecoverable error.
        /// </summary>
        private static bool WriteProtected(string target, byte[] bytes,
                                           Action<string> log, out bool rebootNeeded) {
            rebootNeeded = false;
            try {
                File.WriteAllBytes(target, bytes);
                log("Wrote file in place (" + bytes.Length + " bytes). [OK]");
                return true;
            } catch (Exception exDirect) {
                log("    Direct write blocked (file in use): " + exDirect.Message);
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
                log("Swapped the file via rename; old copy will be removed on reboot. [OK]");
                return true;
            } catch (Exception exSwap) {
                log("ERROR: could not replace the file: " + exSwap.Message);
                log("Stop Remote Desktop Services (or reboot) and try again.");
                return false;
            }
        }

        // ---- MoveFileEx -----------------------------------------------

        private const int MOVEFILE_REPLACE_EXISTING   = 0x1;
        private const int MOVEFILE_DELAY_UNTIL_REBOOT = 0x4;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool MoveFileEx(string existing, string newName, int flags);
    }
}
