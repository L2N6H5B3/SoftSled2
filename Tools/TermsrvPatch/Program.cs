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
using System.Security.Principal;

namespace SoftSled.TermsrvPatch {

    internal static class Program {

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

            string target = fileOverride ?? TermsrvApply.SystemTermsrvPath;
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
            Console.WriteLine("Patch state: " + TermsrvApply.Describe(state));
            string backup = target + TermsrvApply.BackupSuffix;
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

            // Classify before touching anything, so we can refuse / short-circuit
            // and word the confirmation before the real work begins.
            var state = TermsrvPatcher.Inspect(bytes);
            Console.WriteLine("Current patch state: " + TermsrvApply.Describe(state));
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

            if (customFile) {
                // Inspect-a-copy mode: flip the single byte and write it back,
                // never touching services or the live system file.
                var r = TermsrvPatcher.Apply(bytes, patch);
                if ((patch && r != TermsrvPatcher.PatchState.Patched) ||
                    (!patch && r != TermsrvPatcher.PatchState.Original)) {
                    Console.Error.WriteLine("ERROR: could not apply the byte change (" + TermsrvApply.Describe(r) + ").");
                    return 1;
                }
                try { File.WriteAllBytes(target, bytes); }
                catch (Exception ex) { Console.Error.WriteLine("ERROR writing file: " + ex.Message); return 1; }
                Console.WriteLine("Done (file only). [OK]");
                return 0;
            }

            // The live system file: all the on-disk work (ownership, backup,
            // service cycle, write, verify) is shared with Host Setup and the
            // tray monitor via TermsrvApply.
            bool rebootNeeded;
            bool ok = TermsrvApply.ApplyToSystem(patch, !noRestart, Console.WriteLine, out rebootNeeded);
            return ok ? 0 : 1;
        }

        // ---- helpers --------------------------------------------------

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
    }
}
