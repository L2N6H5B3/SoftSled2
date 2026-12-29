using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace SoftSled.Components.Configuration {

    /// <summary>How SoftSled launches when Windows starts. Persisted in config
    /// and applied to the HKCU Run key by StartupRegistration.</summary>
    public enum BootStartMode {
        Off = 0,
        Tray = 1,
        Ui = 2,
    }

    public class SoftSledConfig {
        public bool IsPaired = false;
        public string DeviceUDN = "";
        public string RdpLoginHost = "";
        public string RdpLoginUserName = "";
        public string RdpLoginPassword = "";
        // The WMC PC's computer name, and its network card's MAC address
        // (AA:BB:CC:DD:EE:FF; empty if it didn't send one). Both are saved
        // whenever it sends its login details. The MAC is for future use.
        public string HostName = "";
        public string HostMacAddress = "";
        public bool EnableRemoteRendering = true;
        public bool EnableOverscanMargin = false;
        // Connect through the SoftSled relay when the WMC PC has one (installed
        // by Host Setup); falls back to the normal connection. See RelayFinder.
        public bool UseRelay = true;
        // SCR devcap: tell Media Center the extender has a screensaver of its own (Windows').
        public bool EnableNativeScreensaver = true;
        public bool Enable2DAnimations = true;
        // When true (default) video is composited on the GPU via a
        // Direct3D9Ex-backed D3DImage (D3DImagePresenter). When false, video
        // falls back to a plain WPF WriteableBitmap (WriteableBitmapPresenter) —
        // no GPU surface. Useful on machines where the D3D path is unavailable
        // or misbehaves (RDP sessions, old/virtual GPUs). If 3D is enabled but
        // the D3D device can't be created, the session auto-falls back to the
        // software presenter so video still renders. Takes effect next session.
        public bool Enable3DAcceleration = true;
        public bool EnableIntenseAnimations = false;
        public bool InitialSetupComplete = false;
        public bool UseTvSkin = false;
        public bool RunFullScreen = true;
        public bool AutoStartWmcOnOpen = false;
        public bool LockWindowAspectRatio = true;
        public bool MediaPlaybackModeEnabled = false;
        public bool KeepScreenAwake = true;
        public bool CloseOnWmcClose = false;
        public bool MinimizeToTray = false;
        public bool ShowCloseOption = true;
        public BootStartMode BootStartMode = BootStartMode.Off;
        public bool EnableHdContent = true;
        public bool EnableUiSounds = true;
        // Show SoftSled's Media Center-style volume bar in a session. Off: only Windows' own.
        public bool OnScreenVolumeOverride = true;
        public bool EnablePopups   = true;
        public bool EnableToolbar  = true;
        public bool EnableMouseInput = true;
        // Touch screens: drags, flicks and double taps sent as remote buttons, or to the
        // list itself (TouchGestures). Off: touch only acts as a mouse.
        public bool EnableTouchGestures = true;
        public bool EnableSplashAudio = true;
        // Remote Rendering: draw the video as part of Media Center's own screens,
        // everywhere it asks for it, instead of on one separate plane. Experimental.
        public bool DrawVideoInScene = false;
        public bool LogDevCapsChannel = false;
        public bool LogMcxSessChannel = false;
        public bool LogAvCtrlChannel  = false;
        public bool LogSsldCmdChannel = false;
        public bool LogRdpFastpath    = false;
        public bool LogRdpFps         = false;
        public bool LogAvPlayback     = true;
        public bool   LogToFile        = true;
        public string DiagnosticsDirectory = "";

        // ---- Legacy, migration-only ----------------------------------
        // Superseded by DiagnosticsDirectory (which is a ROOT holding Logs\ and
        // Dumps\, where these two were the leaf dirs themselves). Kept public so
        // XmlSerializer still reads the elements out of an existing Config.xml —
        // MigrateLegacyPaths() folds them into DiagnosticsDirectory so an
        // upgrade doesn't silently relocate a user's chosen folder. Not
        // surfaced in the UI and not read by anything else. Safe to delete once
        // no config in the wild carries them.
        public string LogFileDirectory = "";
        public string DumpsDirectory   = "";

        /// <summary>What to call the WMC PC on screen: its name, or its address
        /// if the name isn't known.</summary>
        internal string GetHostDisplayName() {
            // Pairings made before HostName existed still have the user name.
            string name = string.IsNullOrWhiteSpace(HostName) ? HostNameFromUser(RdpLoginUserName) : HostName;
            return name.Length > 0 ? name : RdpLoginHost;
        }

        /// <summary>The computer name in an extender user name. Media Center
        /// names these users "Mcx&lt;number&gt;-&lt;computer name&gt;". Empty if
        /// <paramref name="user"/> isn't one.</summary>
        internal static string HostNameFromUser(string user) {
            var match = Regex.Match(user ?? "", @"^Mcx\d+-([\w-]+)$", RegexOptions.IgnoreCase);
            return match.Success ? match.Groups[1].Value : "";
        }

        /// <summary>The MAC address in the application data the WMC PC sends
        /// ("version=...;wolmac=AABBCCDDEEFF;"), as AA:BB:CC:DD:EE:FF. Empty if
        /// there is none.</summary>
        internal static string MacFromApplicationData(string data) {
            var match = Regex.Match(data ?? "", @"(?:^|;)\s*wolmac=([0-9a-f]{12})(?![0-9a-f])", RegexOptions.IgnoreCase);
            string mac = match.Success ? match.Groups[1].Value.ToUpperInvariant() : "000000000000";
            return mac == "000000000000" ? "" : Regex.Replace(mac, "(..)(?!$)", "$1:");
        }

        /// <summary>
        /// Fold the pre-merge <see cref="LogFileDirectory"/> /
        /// <see cref="DumpsDirectory"/> settings into the single
        /// <see cref="DiagnosticsDirectory"/> root. In-memory only and
        /// idempotent — deliberately NOT written back from the read path (that
        /// would race across the many threads that call ReadConfig); the next
        /// ordinary settings write persists it. LogFileDirectory wins when the
        /// two disagree, since it's the one the app log used.
        /// </summary>
        internal void MigrateLegacyPaths() {
            if (string.IsNullOrWhiteSpace(DiagnosticsDirectory)) {
                string legacy = !string.IsNullOrWhiteSpace(LogFileDirectory)
                    ? LogFileDirectory
                    : DumpsDirectory;
                if (!string.IsNullOrWhiteSpace(legacy)) DiagnosticsDirectory = legacy;
            }
            // Folded (or nothing to fold) — clear them so the next ordinary
            // WriteConfig drops the dead elements from Config.xml.
            LogFileDirectory = "";
            DumpsDirectory   = "";
        }

        // ---- Advanced / env-var-driven diagnostics --------------------
        //
        // Each of these mirrors a SOFTSLED_* environment variable that
        // call sites already check at session-start time. At session
        // start, ExtenderSessionControl applies these into the process-
        // scope env vars so existing consumers (RtspWireDumper.cs,
        // SplashRawDumper.cs, WmcFastpathRawDumper.cs,
        // WmcFastpathAudioPlayer.cs) don't
        // need to change. Path-style dumps auto-route to
        // %LocalAppData%/SoftSled/Dumps/<x>; the Debugging page surfaces
        // an "Open" button so you can find them without typing the
        // path.
        //
        // Mutual relationship with the env vars themselves: the config
        // values OVERRIDE any pre-existing env var when the session
        // starts. So a checkbox click in the GUI always wins over a
        // `set SOFTSLED_X=1` in the shell. If you need shell-set vars
        // to win, leave the GUI checkbox UNticked — we only WRITE the
        // env var when the box is ticked.

        // Dump the splash MS-RRSP2 wire bytes and the decoded event
        // log to disk (mirrors SOFTSLED_SPLASH_RAW_DUMP). Default OFF
        // because the wire dump is big (~60 MB for a 30-minute session).
        public bool EnableSplashRawDump   = false;
        // Dump the RDP fastpath raw payloads (mirrors
        // SOFTSLED_FASTPATH_RAW_DUMP). Useful for the GDI-mode overlay
        // diagnostics. Off by default.
        public bool EnableFastpathRawDump = false;
        // Wire-level dump of every RTSP request and response on the
        // control channel (mirrors SOFTSLED_RTSP_WIRE_DUMP). Off by
        // default — the dump grows with session activity but is
        // small per request.
        public bool EnableRtspWireDump    = false;
        // Verbose tracing of the fastpath audio decoder state machine
        // (mirrors SOFTSLED_AUDIO_TRACE). Off by default — gets
        // noisy when audio is actively playing.
        public bool EnableAudioTrace      = false;
        // DEBUG: keep the raw RDP framebuffer on screen for the whole session.
        // Normally the "connecting" curtain covers everything until the WMC
        // shell reports open, and rdpDisplay is deliberately kept Hidden in RUI
        // mode (there the splash channel IS the UI, and the host's fallback
        // framebuffer would paint over the splash composition and the video
        // plane). Both of those hide exactly what you need to see when a
        // connection never completes — so this toggle suppresses the curtain
        // and forces rdpDisplay Visible from session start regardless of render
        // mode or shell state. Expect a broken-looking picture in RUI: that's
        // the point. Off by default. Takes effect on the next session.
        public bool AlwaysShowRdp         = false;

        // Initial desktop / session resolution requested from the RDP
        // server. Picked from the resolution overlay in the Video sub-
        // page.
        public int SessionWidth  = 1280;
        public int SessionHeight = 720;

        // Manual A/V sync offset, in milliseconds. Applied by the
        // (Phase 2) sync controller to compensate for downstream
        // audio/video latency that's outside our pipeline:
        //   * HDMI displays often add 30-100 ms of video processing
        //     lag (TV picture processing, motion smoothing, scaler)
        //     that audio doesn't see.
        //   * AVRs (A/V receivers) sometimes add their own audio
        //     delay for DSP processing.
        //
        // Positive value = "audio is later than video" → controller
        // delays audio output by this many ms to match.
        // Negative value = "audio is earlier than video" → controller
        // delays video instead (via FFME SpeedRatio nudges) to wait
        // for audio.
        //
        // Clamped at ±500 ms in the settings page (AudioSyncOffsetClampMs)
        // — beyond that any pipeline problem is structural rather than
        // offsettable. Consumed by ExternalSyncMediaController as its
        // per-media trim baseline; the live Ctrl+[ / Ctrl+] nudge adjusts
        // the running pacer only and is deliberately NOT persisted here.
        public int AudioSyncOffsetMs = 0;

        // (H264ExtraSyncOffsetMs removed 2026-07-15: the "H.264 residual" it
        // compensated turned out to be master-clock corruption — startup/underrun
        // silence and unhandled audio content gaps — fixed in NAudioMasterRenderer.
        // All codecs now sync at the content offset alone. XmlSerializer ignores
        // the stale element in existing config files.)

        // Video jitter-buffer depth (ms) for the libav + D3DImage player.
        // Larger values buffer more decoded video to absorb bursty RTSP
        // delivery (the wire delivers in ~160 ms bursts around I-frames),
        // smoothing judder at the cost of more start-up latency. Feeds
        // PtsFramePacer's pre-roll / max-buffer. Default 250 ms; clamped
        // 0–4000 ms in the UI. Takes effect on the next playback.
        public int VideoJitterBufferMs = 250;

        // Content-clock migration. When true, the video pacer releases each frame
        // against the AUDIBLE CONTENT time (frameContent <= audible + trim) on the
        // shared B57/NPT timeline, instead of the derived cross-stream OFFSET +
        // anchor. Removes the offset re-derivation that made seeks/repositions
        // fragile, nulls the ~60ms H.264 residual, and is resilient to
        // pause/reposition/loss (all validated on recorded + live TV, MPEG-2 +
        // H.264, across a stack of testing).
        //
        // DEFAULT true as of Stage D-1 (2026-07-27): content mode is now the
        // shipping path. The offset rule is still present as the flag-off fallback
        // (set this false to revert) until Stage D deletes it — at which point a
        // minimal wire-PTS fallback is retained for any stream lacking the content
        // clock. See Components/AudioVisual/ExternalSync/CONTENT-CLOCK-MIGRATION.md.
        public bool UseContentReleaseMode = true;

        // User-customised remote-control button → command mappings, set from
        // the Remote settings page's "learn" flow. Each entry pins a catalog
        // command (by its stable Key, see RemoteCommandCatalog) to a specific
        // HID usage. An EMPTY list means "use the built-in defaults" — that's
        // the shipped mapping, and "Reset to defaults" simply clears this list.
        // XmlSerializer handles a List&lt;T&gt; of a public class with public
        // fields, so this round-trips in the config file automatically.
        public List<RemoteButtonBinding> RemoteButtonBindings = new List<RemoteButtonBinding>();

        // Applications the WMC host may launch ON THIS PC via the SSLDCMD
        // channel (the SoftSled Features add-in). Only entries in this list
        // can ever be launched — the host picks by Id, never by path — so the
        // host can't run arbitrary programs here. Managed on the Apps
        // settings page. Empty by default.
        public List<LaunchableApp> LaunchableApps = new List<LaunchableApp>();
        // Show an "Apps" tile grid on SoftSled's own home screen, so the
        // launchable apps can be started without connecting to Media Center.
        public bool ShowAppsOnHome = true;

    }

    /// <summary>
    /// One learned remote-control mapping: pins a catalog command (identified
    /// by its stable <see cref="CommandKey"/>) to a captured HID usage. Public
    /// with a parameterless ctor + public fields so it serialises cleanly in
    /// the XML config.
    /// </summary>
    public class RemoteButtonBinding {
        /// <summary>Stable command id — matches a RemoteCommandCatalog def Key.</summary>
        public string CommandKey;
        /// <summary>Captured HID usage as (reportId &lt;&lt; 16) | usage. -1 = unbound.</summary>
        public int UsageKey;
    }

    /// <summary>
    /// A local application the WMC host may launch through SSLDCMD
    /// (<c>apps</c> / <c>action name=app.launch</c>). Public fields + ctor for
    /// XmlSerializer.
    /// </summary>
    public class LaunchableApp {
        /// <summary>Stable short id the host uses to pick this app (8 hex chars).</summary>
        public string Id;
        /// <summary>Display name shown in Media Center.</summary>
        public string Name;
        /// <summary>Executable, shortcut (.lnk), script, or a URL (e.g. steam://…).</summary>
        public string Path;
        public string Arguments = "";
        /// <summary>Blank = the executable's folder.</summary>
        public string WorkingDirectory = "";
        /// <summary>Minimize SoftSled while the app runs and bring it back when
        /// the app exits (or the remote's Green button is pressed).</summary>
        public bool MinimizeSoftSled = true;
        /// <summary>Show on Media Center's Start menu ribbon ("Extender Apps"
        /// strip). The strip holds 5 tiles: with more apps than fit, the first
        /// 4 favourites plus an "All apps" tile. No favourites = first apps.</summary>
        public bool Favourite = false;
        /// <summary>User-chosen picture for the 16:9 Start-menu / All-apps
        /// tile (any image; centre-cropped). Blank = generated from the
        /// program's icon.</summary>
        public string ThumbnailPath = "";
    }
}
