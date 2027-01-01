using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace SoftSled.TermsrvPatch {

    /// <summary>
    /// Takes ownership of a protected (TrustedInstaller-owned) file and grants
    /// the Administrators group Full Control, using the Win32 privilege APIs and
    /// .NET ACL classes directly — no <c>takeown.exe</c> / <c>icacls.exe</c>
    /// child processes (that shell-out pattern is one heuristic AV engines flag).
    /// Ported unchanged in behaviour from SoftSled.HostSetup.HostFileAccess.
    /// </summary>
    internal static class HostFileAccess {

        /// <summary>
        /// Take ownership of <paramref name="path"/> (owner = Administrators) and
        /// add an ACE granting Administrators Full Control. Requires the process
        /// to be elevated. Throws on failure.
        /// </summary>
        public static void GrantAdminsFullControl(string path) {
            EnablePrivilege("SeTakeOwnershipPrivilege");
            EnablePrivilege("SeRestorePrivilege");

            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

            // 1) Take ownership: set the owner to Administrators.
            var ownerSec = new FileSecurity();
            ownerSec.SetOwner(admins);
            File.SetAccessControl(path, ownerSec);

            // 2) As owner we can rewrite the DACL — grant Administrators Full
            //    Control so the patch write that follows is permitted.
            var daclSec = File.GetAccessControl(path);
            daclSec.AddAccessRule(new FileSystemAccessRule(
                admins, FileSystemRights.FullControl, AccessControlType.Allow));
            File.SetAccessControl(path, daclSec);
        }

        /// <summary>
        /// Restore TrustedInstaller as owner of <paramref name="path"/>, best
        /// effort. Called after a patch/restore so the file's protection matches
        /// how Windows shipped it. Never throws.
        /// </summary>
        public static void RestoreTrustedInstallerOwner(string path) {
            try {
                // NT SERVICE\TrustedInstaller
                var ti = new SecurityIdentifier(
                    "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");
                var sec = new FileSecurity();
                sec.SetOwner(ti);
                File.SetAccessControl(path, sec);
            } catch {
                /* best effort — leaving Administrators as owner is harmless */
            }
        }

        // ---- Win32 token-privilege plumbing ---------------------------

        private const int  TOKEN_ADJUST_PRIVILEGES = 0x0020;
        private const int  TOKEN_QUERY             = 0x0008;
        private const uint SE_PRIVILEGE_ENABLED    = 0x0002;
        private const int  ERROR_NOT_ALL_ASSIGNED  = 1300;

        [StructLayout(LayoutKind.Sequential)]
        private struct LUID { public uint LowPart; public int HighPart; }

        [StructLayout(LayoutKind.Sequential)]
        private struct TOKEN_PRIVILEGES {
            public uint PrivilegeCount;
            public LUID Luid;
            public uint Attributes;
        }

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr process, int access, out IntPtr token);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool LookupPrivilegeValue(string host, string name, out LUID luid);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool AdjustTokenPrivileges(
            IntPtr token, bool disableAll, ref TOKEN_PRIVILEGES newState,
            int bufferLength, IntPtr previous, IntPtr returnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        private static void EnablePrivilege(string name) {
            IntPtr token;
            if (!OpenProcessToken(GetCurrentProcess(),
                                  TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out token))
                throw new InvalidOperationException(
                    "OpenProcessToken failed (" + Marshal.GetLastWin32Error() + ").");
            try {
                LUID luid;
                if (!LookupPrivilegeValue(null, name, out luid))
                    throw new InvalidOperationException(
                        "LookupPrivilegeValue(" + name + ") failed (" + Marshal.GetLastWin32Error() + ").");

                var tp = new TOKEN_PRIVILEGES {
                    PrivilegeCount = 1,
                    Luid           = luid,
                    Attributes     = SE_PRIVILEGE_ENABLED,
                };
                bool ok = AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
                int err = Marshal.GetLastWin32Error();
                if (!ok)
                    throw new InvalidOperationException(
                        "AdjustTokenPrivileges(" + name + ") failed (" + err + ").");
                if (err == ERROR_NOT_ALL_ASSIGNED)
                    throw new InvalidOperationException(
                        "Privilege " + name + " is not held — is the tool running as administrator?");
            } finally {
                CloseHandle(token);
            }
        }
    }
}
