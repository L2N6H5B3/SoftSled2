# TermsrvPatch

A small, standalone, **re-applyable** tool that patches Windows Terminal
Services (`termsrv.dll`) on the extender **host** so it stops refusing the Media
Center Extender's session with the per-machine session-**licence limit**.

This is the piece that was still missing after Windows 11 pairing started
working: pairing succeeded, but the extender session itself was rejected with
`0xD00A0013` ("License not available"). That refusal comes from
`CDefPolicy::Query` inside `termsrv.dll`. This tool removes it.

It is a **proper on-disk binary patch** (one byte), not a runtime hook — the
change survives until a Windows update replaces the file, at which point you just
run `patch` again.

---

## What it changes

Reverse-engineered from the shipped x64 `termsrv.dll` (build `10.0.26100.8115`,
on Windows 11 24H2/25H2), the decisive code in `CDefPolicy::Query` is:

```asm
mov  r8d, [rdi+63Ch]      ; MaxAllowed
mov  r9d, [rdi+638h]      ; InUse
cmp  r8d, r9d
jne  short ok             ; 75 14   <-- the one byte we change
lea  rdx, "CDefPolicy::Query FAILED - License not available ( InUse=%d, MaxAllowed=%d)"
call <log>
mov  esi, 0D00A0013h      ; <-- the exact error the extender host reports
ok:
mov  eax, esi             ; success path leaves esi = 0
ret
```

When every licence is in use — e.g. the console session **plus** the incoming
extender session (`InUse == MaxAllowed`) — the compare is equal, the `jne` is
**not** taken, and the function returns `0xD00A0013`. Changing the conditional
`jne` (`75`) into an unconditional `jmp` (`EB`) — the displacement byte is left
alone — makes the query always skip the failure path, so the extender's second
session is allowed to start.

On the wire: **one byte, `75` → `EB`**, located by a signature that is unique in
the whole file (`44 8B 8F 38 06 00 00 45 3B C1  75  14`). The host's own
`termsrv.dll` is edited in place; no Microsoft binary is shipped. This is the
same technique the public concurrent-RDP-session patches use; here its only
purpose is to let the extender session in.

---

## Build

No Visual Studio required — uses the in-box .NET Framework compiler:

```
build.cmd
```

Produces `TermsrvPatch.exe` (a single, elevated, self-contained console tool).

## Use (run elevated, on the host)

```
TermsrvPatch            show the current state (default)
TermsrvPatch status
TermsrvPatch patch      apply the patch, then restart Remote Desktop Services
TermsrvPatch restore    undo the patch by changing the one byte back
```

Options:

| Option | Meaning |
| --- | --- |
| `-y`, `--yes` | don't prompt for confirmation |
| `--no-restart` | edit the file only; change takes effect on the next reboot |
| `--file <path>` | inspect/patch a specific copy of the DLL (never touches services) |

`patch` keeps one pristine `termsrv.dll.softsled-backup` the first time, takes
ownership of the protected file, stops `TermService` (and `UmRdpService`) so the
DLL is unloaded, writes the patched file, then starts the service again. If the
service can't be cycled cleanly it falls back to a rename-swap and tells you a
reboot is required.

`restore` works the same way on the file that is there now. It never copies the
backup over it, because Windows may have updated `termsrv.dll` since the backup
was made. It deletes the backup if it matches the restored file, and keeps it if
it is a different version.

## Re-applying after a Windows update

A feature or quality update can replace `termsrv.dll` and revert the patch. Just
run `TermsrvPatch patch` again — it's idempotent. To make it automatic you can
register it as a scheduled task at logon (run as `SYSTEM`/highest privileges):

```
schtasks /create /tn "SoftSled TermsrvPatch" /ru SYSTEM /rl HIGHEST /sc ONLOGON ^
    /tr "\"C:\path\to\TermsrvPatch.exe\" patch -y"
```

**Easier: the tray monitor.** SoftSled Host Setup (the "Enable Extender pairing
for Windows 11" option applies this patch, and a separate tickbox installs a tray
monitor) can do this for you: `Tools\TermsrvMonitor` is a small tray app that
watches `termsrv.dll` and, when an update reverts the patch, shows a Windows
notification you can click to reapply — rather than silently patching behind your
back. It shares this tool's patch logic exactly (`TermsrvApply.cs` /
`TermsrvPatcher.cs`), so there is one source of truth for the patch bytes.

## Safety / scope

- **Unknown builds are refused, not guessed.** The signature is verified
  byte-exact against `termsrv.dll 10.0.26100.8115` (SHA-256
  `8B04ACB1…858CF`), where it matches uniquely. If a future build re-emits the
  function differently, the tool reports the version and makes **no change** —
  report the version so a new signature can be added. (Known older forms for
  earlier 24H2 / pre-24H2 builds are documented in `TermsrvPatcher.cs` but are
  deliberately not applied blind.)
- **Fully reversible.** `restore` reproduces the original file byte-for-byte
  (verified: the restored copy's SHA-256 equals the original's).
- This lifts the Terminal Services session-licence check machine-wide (the same
  effect as the well-known multi-session patch). That is required for the second
  (extender) session to start; apply it only on a host you own and intend to use
  this way.

## Status

Confirmed end-to-end on the Windows 11 host DELL-XPS-13:

- the signature matches uniquely; the target is `CDefPolicy::Query`;
- `patch` flips `75`→`EB` and `restore` flips it back, byte-perfect;
- the live service stop → replace → start sequence works (no reboot needed);
- with the licence refusal removed, the EH-Tcp extender session starts and a real
  extender connects after pairing.

The on-disk patch logic is shared with SoftSled Host Setup and the tray monitor
via `TermsrvApply.cs` (and the patch bytes via `TermsrvPatcher.cs`), so all three
stay in lock-step.

## Related

This is the host-side counterpart to the Win11 pairing fixes and to the
`Mcx2Prov.exe` CRL patch in `HostSetup` (same in-place, signature-based,
reversible approach). It is the alternative to running the session over ordinary
RDP (port 3389) — here the real extender session is kept and only the licence
block is removed.
