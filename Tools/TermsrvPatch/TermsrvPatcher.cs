using System.IO;

namespace SoftSled.TermsrvPatch {

    /// <summary>
    /// In-place, single-byte patch for the Windows Terminal Services core
    /// (<c>%WINDIR%\System32\termsrv.dll</c>) that removes the per-machine
    /// session-licence limit, so a Media Center Extender host can accept the
    /// extender's session while the console session is already live.
    ///
    /// <para><b>What is being patched.</b> The limit is enforced in
    /// <c>CDefPolicy::Query</c>. Reverse-engineered from the shipped x64 binary
    /// (build 10.0.26100.8115), the decisive code is:</para>
    ///
    /// <code>
    ///   mov  r8d, [rdi+63Ch]      ; MaxAllowed
    ///   mov  r9d, [rdi+638h]      ; InUse
    ///   cmp  r8d, r9d
    ///   jne  short ok             ; 75 14  -- if MaxAllowed != InUse, allow
    ///   lea  rdx, "CDefPolicy::Query FAILED - License not available ( InUse=%d, MaxAllowed=%d)"
    ///   call &lt;log&gt;
    ///   mov  esi, 0D00A0013h      ; <-- the failure code the extender host reports
    /// ok:
    ///   mov  eax, esi             ; success leaves esi = 0 (set earlier)
    ///   ret
    /// </code>
    ///
    /// <para>When every licence is in use (<c>InUse == MaxAllowed</c>, e.g. the
    /// console session plus the incoming extender session) the compare is equal,
    /// the <c>jne</c> is NOT taken, and the function falls through to set the
    /// return value to <c>0xD00A0013</c> ("License not available") — exactly the
    /// error a Windows 11 host gives when refusing an EH-Tcp extender session.
    /// Turning the conditional <c>jne</c> (<c>75</c>) into an unconditional
    /// <c>jmp</c> (<c>EB</c>) — the displacement byte is untouched — makes the
    /// query always skip the failure path and report a licence as available.</para>
    ///
    /// <para><b>On the wire this is one byte</b> (<c>75 → EB</c>). It is located
    /// by a signature that is unique in the whole file rather than by an absolute
    /// offset, so the host's OWN termsrv.dll is edited in place: no Microsoft
    /// binary is redistributed, and a build whose code differs is detected and
    /// refused rather than silently mis-patched. This is the same approach,
    /// register/offset aside, that the public concurrent-RDP-session patchers use
    /// for Windows 10/11; here its purpose is purely to let the extender's second
    /// session start.</para>
    ///
    /// <para><b>Coverage.</b> The signature below is verified byte-exact against
    /// termsrv.dll 10.0.26100.8115 (Windows 11 24H2/25H2 x64), where it matches
    /// uniquely. Microsoft re-emits this function slightly differently between
    /// feature updates (older 24H2 builds used a <c>mov eax,[rcx+638h]; cmp
    /// [rcx+63Ch],eax; jnz</c> form patched over 12 bytes; pre-24H2 used
    /// <c>cmp [rcx+63Ch],eax; jz</c>). Those forms are documented in the comments
    /// but deliberately NOT applied blind: if this signature is absent the tool
    /// reports the file's version and refuses, rather than risk corrupting an
    /// unrecognised build. Add a new <see cref="Signature"/> once its bytes are
    /// confirmed against a real file of that build.</para>
    /// </summary>
    internal static class TermsrvPatcher {

        /// <summary>A prefix/suffix pair bracketing the single patch byte.</summary>
        private sealed class Signature {
            public readonly byte[] Prefix;
            public readonly byte[] Suffix;
            public readonly string Build;
            public Signature(string build, byte[] prefix, byte[] suffix) {
                Build = build; Prefix = prefix; Suffix = suffix;
            }
        }

        // Each entry brackets the one target byte (the jne opcode). Exactly one
        // entry must match, uniquely, across the whole file.
        private static readonly Signature[] Signatures = {
            // x64, 10.0.26100.8115 (verified). CDefPolicy::Query:
            //   mov r9d,[rdi+638h] ; cmp r8d,r9d ; <jne> short +14h
            //   44 8B 8F 38 06 00 00  45 3B C1   <75>  14
            new Signature(
                build:  "x64 10.0.26100.x (CDefPolicy::Query, jne->jmp)",
                prefix: new byte[] { 0x44, 0x8B, 0x8F, 0x38, 0x06, 0x00, 0x00, 0x45, 0x3B, 0xC1 },
                suffix: new byte[] { 0x14 }),
        };

        private const byte OriginalByte = 0x75; // jne short  — licence limit enforced
        private const byte PatchedByte  = 0xEB; // jmp short  — limit bypassed (always "available")

        public enum PatchState {
            NotFound,    // signature absent — unknown / unsupported build
            Ambiguous,   // signature matched more than once — refuse to guess
            Original,    // located, currently un-patched
            Patched,     // located, already patched
            Unexpected,  // located, but the target byte is neither known value
        }

        /// <summary>Index of the single patch byte, or -1 if not uniquely found.</summary>
        private static int Locate(byte[] bytes, out bool ambiguous) {
            ambiguous = false;
            int found = -1;
            foreach (Signature sig in Signatures) {
                int limit = bytes.Length - (sig.Prefix.Length + 1 + sig.Suffix.Length);
                for (int i = 0; i <= limit; i++) {
                    if (!Match(bytes, i, sig.Prefix)) continue;
                    int target = i + sig.Prefix.Length;
                    if (!Match(bytes, target + 1, sig.Suffix)) continue;
                    if (found != -1) { ambiguous = true; return -1; }
                    found = target;
                }
            }
            return found;
        }

        private static bool Match(byte[] b, int at, byte[] pat) {
            if (at + pat.Length > b.Length) return false;
            for (int k = 0; k < pat.Length; k++)
                if (b[at + k] != pat[k]) return false;
            return true;
        }

        /// <summary>Classify the patch site in an in-memory image.</summary>
        public static PatchState Inspect(byte[] bytes) {
            bool ambiguous;
            int t = Locate(bytes, out ambiguous);
            if (t == -1) return ambiguous ? PatchState.Ambiguous : PatchState.NotFound;
            byte v = bytes[t];
            if (v == PatchedByte)  return PatchState.Patched;
            if (v == OriginalByte) return PatchState.Original;
            return PatchState.Unexpected;
        }

        /// <summary>Classify the patch site of a file on disk (read-only).</summary>
        public static PatchState InspectFile(string path) {
            try {
                if (!File.Exists(path)) return PatchState.NotFound;
                return Inspect(File.ReadAllBytes(path));
            } catch {
                return PatchState.NotFound;
            }
        }

        /// <summary>
        /// Apply (<paramref name="patch"/>=true) or revert (false) the single
        /// byte, mutating <paramref name="bytes"/> in place when a change is
        /// made. Returns the resulting / blocking state — only
        /// <see cref="PatchState.Patched"/> (when patching) or
        /// <see cref="PatchState.Original"/> (when reverting) means success.
        /// </summary>
        public static PatchState Apply(byte[] bytes, bool patch) {
            bool ambiguous;
            int t = Locate(bytes, out ambiguous);
            if (t == -1) return ambiguous ? PatchState.Ambiguous : PatchState.NotFound;
            byte v    = bytes[t];
            byte want = patch ? PatchedByte  : OriginalByte;
            byte from = patch ? OriginalByte : PatchedByte;
            if (v == want) return patch ? PatchState.Patched : PatchState.Original; // already done
            if (v != from) return PatchState.Unexpected;
            bytes[t] = want;
            return patch ? PatchState.Patched : PatchState.Original;
        }
    }
}
