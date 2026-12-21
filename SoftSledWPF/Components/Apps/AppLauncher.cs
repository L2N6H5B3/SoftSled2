using SoftSled.Components.Configuration;
using SoftSled.Components.Diagnostics;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows.Threading;

namespace SoftSled.Components.Apps {

    /// <summary>
    /// Launches configured local applications (<see cref="SoftSledConfig.LaunchableApps"/>)
    /// on request from the WMC host (SSLDCMD <c>app.launch</c>) or the Apps
    /// settings page's Test button.
    ///
    /// While an app with <see cref="LaunchableApp.MinimizeSoftSled"/> runs,
    /// SoftSled is minimized (WITHOUT folding to the tray — the RDP session
    /// stays up so Media Center is right where it was) and remote input is NOT
    /// forwarded to WMC (Raw Input is INPUTSINK, so it would otherwise drive
    /// Media Center behind the app). SoftSled comes back when the app exits, or
    /// when the user presses the remote's Green button.
    ///
    /// Launcher stubs (Steam URLs, .lnk to a launcher, a .bat that starts
    /// something and exits) end within seconds while the real app keeps
    /// running; auto-returning then would yank SoftSled over the app. So an
    /// exit within <see cref="MinRunForAutoReturn"/> does NOT auto-return —
    /// Green does.
    ///
    /// UI-thread only.
    /// </summary>
    class AppLauncher {

        public static readonly TimeSpan MinRunForAutoReturn = TimeSpan.FromSeconds(5);

        public sealed class Result {
            public bool Ok;
            public bool NotFound;
            public bool Busy;
            public int Pid;            // 0 = no trackable process (URL / reused process)
            public string Error = "";
        }

        private readonly Logger _log;
        private readonly Dispatcher _ui;
        private readonly Action _hideSoftSled;
        private readonly Action _showSoftSled;

        private Process _proc;
        private DateTime _startedUtc;

        /// <summary>Id of the app most recently launched while it is (as far
        /// as we can tell) still running; null otherwise.</summary>
        public string RunningAppId { get; private set; }

        /// <summary>True while SoftSled is minimized for a launched app. Remote
        /// input must not reach WMC, and minimizing must not fold to the tray.</summary>
        public bool IsHidingSoftSled { get; private set; }

        /// <summary>Raised (UI thread) when <see cref="RunningAppId"/> or
        /// <see cref="IsHidingSoftSled"/> changes.</summary>
        public event EventHandler StateChanged;

        public AppLauncher(Logger log, Dispatcher ui, Action hideSoftSled, Action showSoftSled) {
            _log = log;
            _ui = ui;
            _hideSoftSled = hideSoftSled;
            _showSoftSled = showSoftSled;
        }

        public static LaunchableApp Find(string id) {
            if (string.IsNullOrEmpty(id)) return null;
            var apps = SoftSledConfigManager.ReadConfig()?.LaunchableApps;
            return apps?.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));
        }

        public static bool IsUrl(string path) => path != null && path.Contains("://");

        public Result Launch(string id) {
            var r = new Result();
            if (IsHidingSoftSled) {
                r.Busy = true;
                r.Error = "an application is already running (press Green to return)";
                return r;
            }
            var app = Find(id);
            if (app == null) { r.NotFound = true; r.Error = $"no application with id '{id}'"; return r; }
            if (string.IsNullOrWhiteSpace(app.Path)) { r.Error = $"'{app.Name}' has no path set"; return r; }

            bool url = IsUrl(app.Path);
            if (!url && !File.Exists(app.Path)) {
                r.Error = $"'{app.Name}': file not found ({app.Path})";
                return r;
            }

            var psi = new ProcessStartInfo {
                FileName = app.Path,
                Arguments = app.Arguments ?? "",
                UseShellExecute = true,   // .lnk, scripts, URLs, file associations
            };
            if (!string.IsNullOrWhiteSpace(app.WorkingDirectory)) psi.WorkingDirectory = app.WorkingDirectory;
            else if (!url) psi.WorkingDirectory = Path.GetDirectoryName(app.Path) ?? "";

            Process p;
            try {
                p = Process.Start(psi);
            } catch (Exception ex) {
                r.Error = $"'{app.Name}' failed to start: {ex.Message}";
                _log?.LogError($"[apps] launch '{app.Name}' ({app.Path}) failed: {ex}");
                return r;
            }

            _proc = p;
            _startedUtc = DateTime.UtcNow;
            RunningAppId = app.Id;
            r.Ok = true;
            try { r.Pid = p?.Id ?? 0; } catch { r.Pid = 0; }
            _log?.LogInfo($"[apps] launched '{app.Name}' ({app.Path} {app.Arguments}) pid={(r.Pid == 0 ? "?" : r.Pid.ToString())}" +
                          (app.MinimizeSoftSled ? " — minimizing SoftSled" : ""));

            if (p != null) {
                try {
                    p.EnableRaisingEvents = true;
                    p.Exited += (s, e) => _ui.BeginInvoke(new Action(() => OnExited(p)));
                } catch (Exception ex) {
                    // Access denied on an elevated / already-gone process: just
                    // don't track it; Green still returns.
                    _log?.LogInfo($"[apps] can't track pid {r.Pid}: {ex.Message}");
                }
            }

            if (app.MinimizeSoftSled) {
                IsHidingSoftSled = true;
                try { _hideSoftSled(); } catch (Exception ex) { _log?.LogError($"[apps] hide failed: {ex.Message}"); }
            }
            StateChanged?.Invoke(this, EventArgs.Empty);
            return r;
        }

        private void OnExited(Process p) {
            if (!ReferenceEquals(p, _proc)) return;
            var ran = DateTime.UtcNow - _startedUtc;
            int code = 0;
            try { code = p.ExitCode; } catch { }
            _proc = null;
            RunningAppId = null;
            _log?.LogInfo($"[apps] app exited after {ran.TotalSeconds:F1}s (code {code})");

            if (IsHidingSoftSled) {
                if (ran >= MinRunForAutoReturn) {
                    ReturnToSoftSled("app exited");
                    return;
                }
                _log?.LogInfo("[apps] exited quickly — probably a launcher stub; staying minimized. Press Green to return.");
            }
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>Bring SoftSled back (app exit, or the Green button). The
        /// launched app, if still running, is left alone.</summary>
        public void ReturnToSoftSled(string why) {
            if (!IsHidingSoftSled) return;
            IsHidingSoftSled = false;
            _log?.LogInfo($"[apps] returning to SoftSled ({why})");
            try { _showSoftSled(); } catch (Exception ex) { _log?.LogError($"[apps] restore failed: {ex.Message}"); }
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>New random 8-hex-char id not already used in <paramref name="cfg"/>.</summary>
        public static string NewId(SoftSledConfig cfg) {
            string id;
            do { id = Guid.NewGuid().ToString("N").Substring(0, 8); }
            while (cfg.LaunchableApps.Any(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase)));
            return id;
        }
    }
}
