// SoftSled Terminal Services patch monitor — a small tray app that watches the
// host's termsrv.dll and, if a Windows update reverts the extender-session
// patch, shows a Windows notification offering to reapply it.
//
// Runs ON THE EXTENDER HOST, elevated (its manifest requests administrator, and
// Host Setup registers it as a logon scheduled task with highest privileges so
// it starts silently in the signed-in user's session). It shares the exact
// patch logic with the standalone TermsrvPatch tool and Host Setup
// (TermsrvPatcher / TermsrvApply), so there is one source of truth for the
// patch bytes.
//
// Behaviour:
//   * On start, and on every termsrv.dll change (plus a periodic safety check),
//     it reads the patch state.
//   * PATCHED  -> quiet; shield tray icon.
//   * ORIGINAL -> the patch was reverted: warning icon + a clickable
//     notification ("click to reapply"). It never reapplies on its own.
//   * NOT FOUND -> termsrv.dll is an unrecognised build; it says so and advises
//     updating SoftSled (it will not guess at an unknown binary).
//   * Clicking the notification, or the tray menu's "Reapply patch now", applies
//     the patch (it is already elevated, so no extra prompt).
//
// Build: see build.cmd (in-box csc, no Visual Studio needed).

using System;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using SoftSled.TermsrvPatch;

namespace SoftSled.TermsrvMonitor {

    internal static class Program {
        [STAThread]
        private static void Main() {
            bool createdNew;
            // One instance per machine session is enough (the scheduled task uses
            // IgnoreNew too, but a manual double-launch should also no-op).
            using (var mutex = new Mutex(true, "SoftSledTermsrvMonitor_SingleInstance", out createdNew)) {
                if (!createdNew) return;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayContext());
                GC.KeepAlive(mutex);
            }
        }
    }

    internal sealed class TrayContext : ApplicationContext {

        private readonly NotifyIcon         _icon;
        private readonly Control            _sync;       // marshals watcher-thread events to the UI
        private readonly FileSystemWatcher  _watcher;
        private readonly System.Windows.Forms.Timer _debounce;   // coalesce bursts of file events
        private readonly System.Windows.Forms.Timer _poll;       // periodic safety re-check
        private readonly ToolStripMenuItem  _statusItem;
        private readonly ToolStripMenuItem  _reapplyItem;

        private readonly object _logLock = new object();
        private readonly string _logPath;

        // -1 is not a valid PatchState, so the first Recheck always reports.
        private TermsrvPatcher.PatchState _last = (TermsrvPatcher.PatchState)(-1);
        private volatile bool _busy;

        public TrayContext() {
            _logPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "SoftSled", "TermsrvMonitor", "monitor.log");

            // Hidden control whose handle lets us marshal background-thread
            // (FileSystemWatcher) callbacks onto the UI thread.
            _sync = new Control();
            var force = _sync.Handle; // force handle creation on the UI thread
            GC.KeepAlive(force);

            _statusItem  = new ToolStripMenuItem("Checking…");
            _statusItem.Enabled = false;
            _reapplyItem = new ToolStripMenuItem("Reapply patch now", null, delegate { Reapply("menu"); });
            var checkItem = new ToolStripMenuItem("Check now", null, delegate { Recheck("manual"); });
            var logItem   = new ToolStripMenuItem("Open log", null, delegate { OpenLog(); });
            var exitItem  = new ToolStripMenuItem("Exit", null, delegate { ExitThread(); });

            var menu = new ContextMenuStrip();
            menu.Items.Add(_statusItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(_reapplyItem);
            menu.Items.Add(checkItem);
            menu.Items.Add(logItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(exitItem);

            _icon = new NotifyIcon();
            _icon.Icon = SystemIcons.Shield;
            _icon.Text = "SoftSled extender patch monitor";
            _icon.Visible = true;
            _icon.ContextMenuStrip = menu;
            _icon.BalloonTipClicked += delegate { Reapply("notification"); };
            _icon.DoubleClick += delegate { Recheck("double-click"); };

            // Watch the System32 directory for changes to termsrv.dll.
            string dir = Path.GetDirectoryName(TermsrvApply.SystemTermsrvPath);
            _watcher = new FileSystemWatcher(dir, "termsrv.dll");
            _watcher.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size
                                  | NotifyFilters.FileName | NotifyFilters.CreationTime;
            _watcher.Changed += OnFileEvent;
            _watcher.Created += OnFileEvent;
            _watcher.Deleted += OnFileEvent;
            _watcher.Renamed += OnFileRenamed;
            _watcher.Error   += OnWatcherError;
            try { _watcher.EnableRaisingEvents = true; }
            catch (Exception ex) { Log("Watcher could not start (" + ex.Message + "); relying on periodic checks."); }

            _debounce = new System.Windows.Forms.Timer();
            _debounce.Interval = 2500;
            _debounce.Tick += delegate { _debounce.Stop(); Recheck("file changed"); };

            _poll = new System.Windows.Forms.Timer();
            _poll.Interval = 5 * 60 * 1000; // every 5 minutes, as a safety net
            _poll.Tick += delegate { Recheck("periodic"); };
            _poll.Start();

            Log("Monitor started. Watching " + TermsrvApply.SystemTermsrvPath);
            Recheck("startup");
        }

        // ---- file-system events (background thread) -------------------

        private void OnFileEvent(object sender, FileSystemEventArgs e) { QueueRecheck(); }
        private void OnFileRenamed(object sender, RenamedEventArgs e)  { QueueRecheck(); }
        private void OnWatcherError(object sender, ErrorEventArgs e) {
            Log("Watcher error: " + e.GetException().Message);
            QueueRecheck();
        }

        // Restart the debounce timer on the UI thread after a burst of events.
        private void QueueRecheck() {
            try {
                _sync.BeginInvoke((Action)delegate {
                    _debounce.Stop();
                    _debounce.Start();
                });
            } catch { /* shutting down */ }
        }

        // ---- checking / reapplying (UI thread) -----------------------

        private void Recheck(string reason) {
            TermsrvPatcher.PatchState state = TermsrvApply.SystemState();
            UpdateUi(state);

            if (state != _last) {
                Log("State: " + state + "  (" + reason + ")");
                if (state == TermsrvPatcher.PatchState.Original) {
                    Notify("Extender patch removed",
                           "A Windows update reverted the Terminal Services patch, so the extender's "
                           + "session will be refused. Click here to reapply it.",
                           ToolTipIcon.Warning);
                } else if (state == TermsrvPatcher.PatchState.NotFound
                           || state == TermsrvPatcher.PatchState.Ambiguous
                           || state == TermsrvPatcher.PatchState.Unexpected) {
                    Notify("termsrv.dll changed",
                           "termsrv.dll is a build this version of SoftSled doesn't recognise, so the "
                           + "patch can't be reapplied automatically. Check for a SoftSled update.",
                           ToolTipIcon.Warning);
                } else if (state == TermsrvPatcher.PatchState.Patched
                           && _last == TermsrvPatcher.PatchState.Original) {
                    Notify("Extender patch active",
                           "The Terminal Services patch is in place again.", ToolTipIcon.Info);
                }
                _last = state;
            }
        }

        private void UpdateUi(TermsrvPatcher.PatchState state) {
            bool patched    = state == TermsrvPatcher.PatchState.Patched;
            bool canReapply = state == TermsrvPatcher.PatchState.Original;

            _icon.Icon = patched ? SystemIcons.Shield : SystemIcons.Warning;
            _statusItem.Text = "Status: " + TermsrvApply.Describe(state);
            _reapplyItem.Enabled = canReapply && !_busy;

            string tip = patched ? "SoftSled: extender patch active"
                       : canReapply ? "SoftSled: extender patch REMOVED — click to reapply"
                       : "SoftSled: termsrv.dll not recognised";
            _icon.Text = Truncate(tip, 63); // NotifyIcon.Text is limited to 63 chars
        }

        private void Reapply(string how) {
            if (_busy) return;
            TermsrvPatcher.PatchState state = TermsrvApply.SystemState();
            if (state == TermsrvPatcher.PatchState.Patched) {
                Notify("Already patched", "The Terminal Services patch is already in place.", ToolTipIcon.Info);
                return;
            }
            if (state != TermsrvPatcher.PatchState.Original) {
                Notify("Can't reapply",
                       "termsrv.dll isn't in a recognised state, so the patch can't be reapplied.",
                       ToolTipIcon.Warning);
                return;
            }

            _busy = true;
            _reapplyItem.Enabled = false;
            _statusItem.Text = "Reapplying…";
            Log("Reapply requested (" + how + ").");

            ThreadPool.QueueUserWorkItem(delegate {
                bool reboot = false;
                bool ok = false;
                try {
                    ok = TermsrvApply.ApplyToSystem(true, true, Log, out reboot);
                } catch (Exception ex) {
                    Log("Reapply threw: " + ex.Message);
                }
                bool okFinal = ok, rebootFinal = reboot;
                try {
                    _sync.BeginInvoke((Action)delegate {
                        _busy = false;
                        Recheck("after reapply");
                        if (okFinal && !rebootFinal)
                            Notify("Extender patch reapplied",
                                   "The Terminal Services patch is active again.", ToolTipIcon.Info);
                        else if (okFinal)
                            Notify("Reapplied — restart needed",
                                   "Restart this PC so Terminal Services loads the patched file.",
                                   ToolTipIcon.Warning);
                        else
                            Notify("Reapply failed",
                                   "Couldn't reapply the patch. Open the monitor log for details.",
                                   ToolTipIcon.Error);
                    });
                } catch { /* shutting down */ }
            });
        }

        // ---- helpers --------------------------------------------------

        private void Notify(string title, string text, ToolTipIcon icon) {
            _icon.BalloonTipTitle = title;
            _icon.BalloonTipText  = text;
            _icon.BalloonTipIcon  = icon;
            try { _icon.ShowBalloonTip(10000); } catch { /* no tray / session */ }
        }

        private void OpenLog() {
            try {
                if (!File.Exists(_logPath)) { Log("(log opened)"); }
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_logPath) {
                    UseShellExecute = true,
                });
            } catch (Exception ex) {
                Notify("Couldn't open log", ex.Message, ToolTipIcon.Warning);
            }
        }

        private void Log(string line) {
            string stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            lock (_logLock) {
                try {
                    Directory.CreateDirectory(Path.GetDirectoryName(_logPath));
                    File.AppendAllText(_logPath, stamp + "  " + line + Environment.NewLine);
                } catch { /* logging is best effort */ }
            }
        }

        private static string Truncate(string s, int max) {
            if (s == null) return "";
            return s.Length <= max ? s : s.Substring(0, max);
        }

        protected override void Dispose(bool disposing) {
            if (disposing) {
                try { Log("Monitor stopping."); } catch { }
                if (_watcher != null) { try { _watcher.EnableRaisingEvents = false; _watcher.Dispose(); } catch { } }
                if (_debounce != null) { try { _debounce.Dispose(); } catch { } }
                if (_poll != null) { try { _poll.Dispose(); } catch { } }
                if (_icon != null) { try { _icon.Visible = false; _icon.Dispose(); } catch { } }
                if (_sync != null) { try { _sync.Dispose(); } catch { } }
            }
            base.Dispose(disposing);
        }
    }
}
