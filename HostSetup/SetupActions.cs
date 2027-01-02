using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;

namespace SoftSled.HostSetup {

    /// <summary>
    /// The two host-side actions that let SoftSled pair with a Windows Media
    /// Center PC:
    ///   1. Patch %WINDIR%\ehome\Mcx2Prov.exe in place (one byte) to skip the
    ///      CRL check that SoftSled's CRL-less certs would otherwise fail.
    ///   2. Import the SoftSled CA certificate into the Local Machine
    ///      "Trusted Root Certification Authorities" store.
    /// Both require administrator rights (the app manifest forces elevation).
    /// Only the CA cert is embedded; Mcx2Prov.exe is patched in place on the
    /// host (see <see cref="Mcx2ProvPatcher"/>), so no Microsoft binary is
    /// redistributed and the host's own build is preserved.
    /// </summary>
    internal static class SetupActions {

        private const string CaCertResource = "softsled_ca.cer";

        // Earlier SoftSled CAs. Their private keys are public and nothing limits
        // what they can sign, so they are removed wherever they are found.
        private static readonly string[] RetiredCaThumbprints = {
            "120BA2E51FCC6692497FB31EA065057A81844D5D",   // CN=SoftSled CA (2026)
            "B8154BAD538DD8243175D159F0B1B8E6D07ACEC6",   // CN=SoftSled CA, O=SoftSled Project, C=AU (2023)
            "E3A47379547C59AE887C47E934497ABA95157568",   // CN=SoftSled CA, O=Softsled Open Source Project
        };

        // ---- Admin check ----------------------------------------------

        public static bool IsAdministrator() {
            try {
                using (var id = WindowsIdentity.GetCurrent())
                    return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            } catch {
                return false;
            }
        }

        // ---- Action 1: patch Mcx2Prov.exe in place --------------------

        /// <summary>The on-disk path of the host's Mcx2Prov.exe.</summary>
        public static string Mcx2ProvPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                         "ehome", "Mcx2Prov.exe");

        public static bool PatchMcx2Prov(Action<string> log) {
            string target = Mcx2ProvPath;
            log("• Patching Mcx2Prov.exe (skip the CRL check for SoftSled certs)");
            log("    Target: " + target);

            string ehome = Path.GetDirectoryName(target);
            if (!Directory.Exists(ehome)) {
                log("    ERROR: " + ehome + " was not found.");
                log("    Windows Media Center does not appear to be installed on this PC.");
                return false;
            }
            if (!File.Exists(target)) {
                log("    ERROR: " + target + " was not found.");
                return false;
            }

            byte[] bytes;
            try {
                bytes = File.ReadAllBytes(target);
            } catch (Exception ex) {
                log("    ERROR: could not read the file: " + ex.Message);
                return false;
            }

            // Locate / classify the patch site before touching anything.
            switch (Mcx2ProvPatcher.Inspect(bytes)) {
                case Mcx2ProvPatcher.PatchState.Patched:
                    log("    Already patched — nothing to do. [OK]");
                    return true;
                case Mcx2ProvPatcher.PatchState.NotFound:
                    log("    ERROR: the CRL-check patch site was not found in this binary.");
                    log("    This build of Mcx2Prov.exe isn't recognised (expected Windows 7, 8.1 or 10).");
                    log("    No changes were made.");
                    return false;
                case Mcx2ProvPatcher.PatchState.Ambiguous:
                    log("    ERROR: the patch signature matched more than once — refusing to guess.");
                    log("    No changes were made.");
                    return false;
                case Mcx2ProvPatcher.PatchState.Unexpected:
                    log("    ERROR: the patch site was found but holds an unexpected value.");
                    log("    No changes were made.");
                    return false;
            }

            // PatchState.Original — safe to patch.
            try {
                // The original is owned by TrustedInstaller with a DACL that
                // blocks writes even for administrators, so take ownership and
                // grant the Administrators group full control first (done
                // in-process — no takeown/icacls child processes).
                log("    Taking ownership / granting Administrators full control...");
                HostFileAccess.GrantAdminsFullControl(target);

                // Keep one pristine backup of the original (never overwrite a
                // backup, so re-running the tool can't lose the original).
                string backup = target + ".softsled-backup";
                if (!File.Exists(backup)) {
                    File.Copy(target, backup);
                    log("    Backed up the original to " + Path.GetFileName(backup));
                } else {
                    log("    Existing backup found — leaving it intact.");
                }

                Mcx2ProvPatcher.Apply(bytes, patch: true);   // flips the single byte
                File.WriteAllBytes(target, bytes);
                log("    Patched the CRL check in place (1 byte changed). [OK]");
                return true;
            } catch (UnauthorizedAccessException ex) {
                log("    ERROR: access denied writing " + target + ".");
                log("    " + ex.Message);
                log("    Make sure the tool is running as administrator and that " +
                    "Windows Media Center is not currently pairing.");
                return false;
            } catch (Exception ex) {
                log("    ERROR: " + ex.Message);
                return false;
            }
        }

        // ---- Action 2: import the CA certificate ----------------------

        public static bool ImportCaCertificate(Action<string> log) {
            // Only once the new one is in, so a failure leaves things as they were.
            return ImportCurrentCa(log) && RemoveRetiredCas(log);
        }

        /// <summary>True if an earlier SoftSled CA is still trusted.</summary>
        public static bool HasRetiredCa() {
            try {
                return WithStore(OpenFlags.ReadOnly, store => RetiredCaThumbprints.Any(t => Contains(store, t)));
            } catch {
                return false;
            }
        }

        private static bool RemoveRetiredCas(Action<string> log) {
            try {
                WithStore(OpenFlags.ReadWrite, store => {
                    foreach (string thumbprint in RetiredCaThumbprints) {
                        var match = store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, false);
                        if (match.Count == 0) continue;
                        string subject = match[0].Subject;
                        store.RemoveRange(match);
                        log("    Removed an older SoftSled CA: " + subject);
                    }
                });
            } catch (Exception ex) {
                log("    ERROR removing older SoftSled CAs: " + ex.GetType().Name + ": " + ex.Message);
                return false;
            }
            if (!HasRetiredCa()) return true;
            log("    ERROR: an older SoftSled CA is still in Trusted Root.");
            return false;
        }

        private static bool ImportCurrentCa(Action<string> log) {
            log("• Importing the SoftSled CA certificate (Local Machine → Trusted Root)");

            X509Certificate2 cert;
            try {
                cert = LoadEmbeddedCaCert();
                log("    Certificate: " + cert.Subject);
                log("    Thumbprint:  " + cert.Thumbprint);
            } catch (Exception ex) {
                log("    ERROR loading the embedded certificate: "
                    + ex.GetType().Name + ": " + ex.Message);
                return false;
            }

            // Add (idempotent). Report the exception TYPE on failure so we can
            // tell EntryPointNotFound / access-denied / etc. apart.
            try {
                bool already = WithStore(OpenFlags.ReadWrite, store => {
                    bool present = Contains(store, cert.Thumbprint);
                    if (!present) store.Add(cert);
                    return present;
                });
                if (already) {
                    log("    Already present in Trusted Root — nothing to do. [OK]");
                    return true;
                }
            } catch (Exception ex) {
                log("    ERROR adding to the store: " + ex.GetType().Name + ": " + ex.Message);
                return false;
            }

            // Verify by re-reading, so we report what actually persisted rather
            // than trusting that the add call returned cleanly.
            try {
                bool present = WithStore(OpenFlags.ReadOnly, store => Contains(store, cert.Thumbprint));
                if (present) {
                    log("    Imported into Local Machine Trusted Root. [OK]");
                    return true;
                }
                log("    ERROR: the certificate did not persist in the store after add.");
                return false;
            } catch (Exception ex) {
                log("    WARNING: added without error, but could not verify the store: "
                    + ex.GetType().Name + ": " + ex.Message);
                return true;
            }
        }

        // ---- Detection ------------------------------------------------

        /// <summary>True if the host's Mcx2Prov.exe has the CRL-check patch
        /// applied (the single patch byte is in its patched state).</summary>
        public static bool IsMcx2ProvInstalled() {
            return Mcx2ProvPatcher.InspectFile(Mcx2ProvPath)
                   == Mcx2ProvPatcher.PatchState.Patched;
        }

        /// <summary>True if the SoftSled CA cert is in Local Machine Trusted
        /// Root. Read-only store access — does not require elevation.</summary>
        public static bool IsCaCertInstalled() {
            try {
                var cert = LoadEmbeddedCaCert();
                return WithStore(OpenFlags.ReadOnly, store => Contains(store, cert.Thumbprint));
            } catch {
                return false;
            }
        }

        // ---- Uninstall ------------------------------------------------

        /// <summary>Undoes the one-byte patch in the Mcx2Prov.exe that is there
        /// now. Never copies the backup over it: the file may have been replaced
        /// with another version since (Windows 11 needs the Windows 10 one).</summary>
        public static bool UnpatchMcx2Prov(Action<string> log) {
            string target = Mcx2ProvPath;
            log("• Undoing the Mcx2Prov.exe patch");
            log("    Target: " + target);

            if (!File.Exists(target)) {
                log("    ERROR: " + target + " was not found.");
                return false;
            }

            try {
                byte[] bytes = File.ReadAllBytes(target);
                switch (Mcx2ProvPatcher.Inspect(bytes)) {
                    case Mcx2ProvPatcher.PatchState.Original:
                        log("    Not patched — nothing to undo. [OK]");
                        break;
                    case Mcx2ProvPatcher.PatchState.Patched:
                        log("    Taking ownership / granting Administrators full control...");
                        HostFileAccess.GrantAdminsFullControl(target);
                        Mcx2ProvPatcher.Apply(bytes, patch: false);
                        File.WriteAllBytes(target, bytes);
                        log("    Patch undone in place (1 byte changed). [OK]");
                        break;
                    default:
                        log("    ERROR: the patch site is not in a known state. No changes were made.");
                        return false;
                }
                RemoveBackupIfSame(bytes, log);
                return true;
            } catch (Exception ex) {
                log("    ERROR: " + ex.Message);
                return false;
            }
        }

        // The backup is only clutter once the file matches it again. If it is
        // another version, it may be the only copy, so it stays.
        private static void RemoveBackupIfSame(byte[] current, Action<string> log) {
            string backup = Mcx2ProvPath + ".softsled-backup";
            if (!File.Exists(backup)) return;
            if (File.ReadAllBytes(backup).SequenceEqual(current)) {
                File.Delete(backup);
                log("    Removed the backup, which is now the same as the file.");
            } else {
                log("    Kept " + Path.GetFileName(backup) + ", which is a different version.");
            }
        }

        public static bool RemoveCaCertificate(Action<string> log) {
            log("• Removing the SoftSled CA certificate from Trusted Root");
            try {
                var cert = LoadEmbeddedCaCert();
                WithStore(OpenFlags.ReadWrite, store => {
                    var match = store.Certificates.Find(
                        X509FindType.FindByThumbprint, cert.Thumbprint, false);
                    if (match.Count == 0) {
                        log("    Not present — nothing to remove. [OK]");
                    } else {
                        store.RemoveRange(match);
                        log("    Removed from Local Machine Trusted Root. [OK]");
                    }
                });
                return RemoveRetiredCas(log);
            } catch (Exception ex) {
                log("    ERROR: " + ex.GetType().Name + ": " + ex.Message);
                return false;
            }
        }

        // ---- Helpers --------------------------------------------------

        // X509Store only implements IDisposable from .NET 4.6 onwards. WMC
        // hosts commonly run .NET 4.0 (Win7), where a `using`/Dispose() on the
        // store throws EntryPointNotFoundException on scope exit — which is
        // exactly what masked an otherwise-successful cert import. So we open
        // the store, run the body, and Close() explicitly (Close has existed
        // since .NET 2.0); we never call Dispose().
        private static T WithStore<T>(OpenFlags flags, Func<X509Store, T> body) {
            return WithStore(StoreName.Root, flags, body);
        }

        private static T WithStore<T>(StoreName name, OpenFlags flags, Func<X509Store, T> body) {
            var store = new X509Store(name, StoreLocation.LocalMachine);
            store.Open(flags);
            try {
                return body(store);
            } finally {
                try { store.Close(); } catch { /* best-effort commit/close */ }
            }
        }

        private static void WithStore(OpenFlags flags, Action<X509Store> body) {
            WithStore<bool>(flags, s => { body(s); return false; });
        }

        /// <summary>Adds a certificate to a Local Machine store (no-op if present).</summary>
        internal static void AddCertificate(StoreName name, X509Certificate2 cert) {
            WithStore<bool>(name, OpenFlags.ReadWrite, store => {
                if (!Contains(store, cert.Thumbprint)) store.Add(cert);
                return true;
            });
        }

        /// <summary>Removes a certificate from a Local Machine store, if present.</summary>
        internal static void RemoveCertificate(StoreName name, X509Certificate2 cert) {
            WithStore<bool>(name, OpenFlags.ReadWrite, store => {
                store.RemoveRange(store.Certificates.Find(X509FindType.FindByThumbprint, cert.Thumbprint, false));
                return true;
            });
        }

        private static bool Contains(X509Store store, string thumbprint) {
            return store.Certificates
                        .Find(X509FindType.FindByThumbprint, thumbprint, false)
                        .Count > 0;
        }

        private static X509Certificate2 LoadEmbeddedCaCert() {
            return new X509Certificate2(GetResourceBytes(CaCertResource));  // DER .cer
        }

        internal static byte[] GetResourceBytes(string suffix) {
            using (var s = GetResourceStream(suffix))
            using (var ms = new MemoryStream()) {
                s.CopyTo(ms);
                return ms.ToArray();
            }
        }

        private static Stream GetResourceStream(string suffix) {
            var asm = Assembly.GetExecutingAssembly();
            string name = asm.GetManifestResourceNames()
                             .FirstOrDefault(n => n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
            if (name == null)
                throw new FileNotFoundException("Embedded resource not found: " + suffix);
            return asm.GetManifestResourceStream(name);
        }
    }
}
