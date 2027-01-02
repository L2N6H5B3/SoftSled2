# TermsrvMonitor

A tiny **tray app** for the extender **host** that watches
`%WINDIR%\System32\termsrv.dll` and, when a Windows update reverts the
extender-session patch, shows a **Windows notification** offering to reapply it.

It is the safety net for [`TermsrvPatch`](../TermsrvPatch/README.md): the patch is
a real on-disk byte change, so a feature or quality update that replaces
`termsrv.dll` silently undoes it and the extender's session starts being refused
again (`0xD00A0013`). The monitor notices and lets you put the patch back with one
click — it never reapplies on its own.

## What it does

* On start, on every change to `termsrv.dll`, and on a 5-minute safety timer, it
  reads the patch state.
  * **Patched** → quiet; a shield tray icon.
  * **Reverted** (the patch site is present but un-patched) → a warning icon and a
    clickable notification: *"A Windows update reverted the Terminal Services
    patch… Click here to reapply it."*
  * **Unrecognised build** → it says so and advises checking for a SoftSled update;
    it will **not** guess at an unknown `termsrv.dll`.
* Clicking the notification — or the tray menu's **Reapply patch now** — applies
  the patch. The monitor runs elevated, so there's no extra prompt.
* Tray menu: current status · Reapply patch now · Check now · Open log · Exit.
* A log is kept at `%ProgramData%\SoftSled\TermsrvMonitor\monitor.log`.

## How it's installed

You don't normally build or place this yourself — **SoftSled Host Setup** does it.
The monitor's source is embedded in Host Setup and compiled on the host with the
in-box .NET compiler (the same approach as the Features add-in), then:

* the program is written to `%ProgramFiles%\SoftSled\TermsrvMonitor\`;
* a **Task Scheduler** entry (`SoftSled Termsrv Monitor`) starts it at the
  signed-in user's logon with **highest privileges** using an *interactive token*
  — so it runs elevated in their session, silently, with no stored password.

Tick **"Watch for Windows updates that undo the Terminal Services patch"** in Host
Setup to install it; untick it and click Re-install to remove it (that stops the
app, deletes the task and removes the program).

> The monitor needs the signed-in user to be a local administrator (so the logon
> task can run elevated without a password). That's the normal case for a Media
> Center host.

## Build (standalone, for development)

No Visual Studio required — uses the in-box .NET Framework compiler:

```
build.cmd
```

Produces `SoftSledTermsrvMonitor.exe`. It shares its patch logic with the
`TermsrvPatch` tool: `build.cmd` compiles `TrayProgram.cs` together with
`..\TermsrvPatch\TermsrvApply.cs`, `TermsrvPatcher.cs`, `ServiceControl.cs` and
`HostFileAccess.cs`, so there is **one source of truth** for the patch bytes.

## Notes

* Notifications use the standard `NotifyIcon` balloon, which Windows 10/11 present
  as toasts (and keep in the Action Center). Clicking the toast reapplies.
* Only one instance runs per machine session (a named mutex; the scheduled task
  also uses `IgnoreNew`).
