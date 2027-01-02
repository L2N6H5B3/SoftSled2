using System;
using System.IO;
using SoftSled.TermsrvPatch;

namespace SoftSled.HostSetup {

    /// <summary>
    /// The Windows 11 part of enabling extenders that the pairing driver can't
    /// cover: patching Terminal Services (<c>termsrv.dll</c>) so the host accepts
    /// the extender's session.
    ///
    /// <para>Windows 11 refuses the EH-Tcp extender session with
    /// <c>0xD00A0013</c> ("License not available") once the console session is
    /// already using the one per-machine session licence. The single-byte patch
    /// in <see cref="TermsrvPatcher"/> removes that limit. This wraps the shared
    /// <see cref="TermsrvApply"/> on-disk routine (take ownership, back up, cycle
    /// Remote Desktop Services, write, verify) in the Host Setup log style, and
    /// is driven from <see cref="Windows11Actions"/> as part of the
    /// "Enable Extender pairing for Windows 11" option.</para>
    ///
    /// <para>A Windows feature/quality update can replace termsrv.dll and revert
    /// the patch; the optional tray monitor (<see cref="TermsrvMonitorActions"/>)
    /// watches for that and offers to reapply it.</para>
    /// </summary>
    internal static class TermsrvActions {

        public static bool IsWindows11() { return Windows11Actions.IsWindows11(); }

        /// <summary>Read-only patch state of the live system termsrv.dll.</summary>
        public static TermsrvPatcher.PatchState State() { return TermsrvApply.SystemState(); }

        /// <summary>True if the live termsrv.dll currently carries the patch.</summary>
        public static bool IsPatched() { return State() == TermsrvPatcher.PatchState.Patched; }

        /// <summary>True if the patch site is present (patched or not) in a build
        /// the tool recognises — i.e. the patch can be applied here.</summary>
        public static bool IsSupported() {
            var s = State();
            return s == TermsrvPatcher.PatchState.Patched || s == TermsrvPatcher.PatchState.Original;
        }

        /// <summary>True if a pristine backup of the original termsrv.dll exists.</summary>
        public static bool HasBackup() {
            return File.Exists(TermsrvApply.SystemTermsrvPath + TermsrvApply.BackupSuffix);
        }

        /// <summary>One-line status for the Host Setup window.</summary>
        public static string StatusText() {
            if (!IsWindows11()) return "Not needed on this version of Windows";
            switch (State()) {
                case TermsrvPatcher.PatchState.Patched:  return "Patched (extender session allowed)";
                case TermsrvPatcher.PatchState.Original: return "Not patched — reverted or not yet applied";
                default:                                 return "termsrv.dll build not recognised";
            }
        }

        // ---- Install / remove -----------------------------------------

        public static bool Patch(Action<string> log) {
            log("• Patching Terminal Services (termsrv.dll) to allow the extender session");
            if (!IsWindows11()) {
                log("    Not Windows 11 — the Terminal Services patch isn't needed here. [OK]");
                return true;
            }
            bool reboot;
            bool ok = TermsrvApply.ApplyToSystem(true, true, Indent(log), out reboot);
            if (ok && reboot)
                log("    Restart this PC so Terminal Services loads the patched file before connecting.");
            return ok;
        }

        public static bool Restore(Action<string> log) {
            log("• Restoring the original Terminal Services (termsrv.dll)");
            if (!IsSupported()) {
                log("    termsrv.dll is not in a recognised state — leaving it unchanged. [OK]");
                return true;
            }
            bool reboot;
            bool ok = TermsrvApply.ApplyToSystem(false, true, Indent(log), out reboot);
            if (ok && reboot)
                log("    Restart this PC so Terminal Services loads the original file.");
            return ok;
        }

        // TermsrvApply logs flush-left; indent to match Host Setup's log style.
        private static Action<string> Indent(Action<string> log) {
            return delegate(string s) { log("    " + s); };
        }
    }
}
