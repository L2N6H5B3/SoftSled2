using System;
using System.Windows.Input;
using SoftSled.Components.AudioVisual;
using SoftSled.Components.Configuration;
using SoftSled.Components.Input;

namespace SoftSledWPF.Components.Shell {

    /// <summary>
    /// Volume in a session. The buttons change the PC's volume, shown by SoftSled's
    /// own <see cref="VolumeOverlay"/>. Media Center never sees volume up / down: for
    /// an extender its level is hard-coded to half and its up / down do nothing.
    /// Mute is kept the same on both sides, because Media Center can turn captions
    /// on while muted.
    /// </summary>
    public partial class ExtenderSessionControl {

        private const int CmdVolumeUp = 21, CmdVolumeDown = 22, CmdMute = 26;
        private static readonly int[] MuteChord = { 0x42 };   // F8

        private SystemVolume _volume;
        // Whether Media Center has itself down as muted (it starts unmuted).
        private bool _wmcMuted;

        private bool _showVolume = true;   // Settings › Audio › On-screen volume override

        private void ShowVolume() {
            if (_showVolume) volumeOverlay.Show(_volume.Level, _volume.Muted);
        }

        private void StartVolume() {
            try { _showVolume = SoftSledConfigManager.ReadConfig().OnScreenVolumeOverride; } catch { }
            _wmcMuted = false;
            _volume = new SystemVolume();
            _volume.Changed += () => Dispatcher.BeginInvoke(new Action(OnSystemVolumeChanged));
            _volume.Refresh();
            AvCtrlHandler.WmcMuteReceived += (muted, onOpen) =>
                Dispatcher.BeginInvoke(new Action(() => OnWmcMute(muted, onOpen)));
        }

        private void StopVolume() {
            _volume?.Dispose();
            _volume = null;
            volumeOverlay.Hide();
        }

        private void OnSystemVolumeChanged() {
            if (_volume == null || !_sessionActive) return;
            ShowVolume();
            TellWmcMute();
        }

        /// <summary>A volume key Windows acts on itself: only show the result. The
        /// level is shown even if nothing changes (already at the top or bottom).</summary>
        private void OnVolumeKey() {
            if (_volume != null && _volume.Refresh()) ShowVolume();
        }

        /// <summary>
        /// A mapped remote button. Returns false if it isn't a volume command.
        /// <paramref name="usageKey"/> is the button behind it: Windows already
        /// acts on the standard volume buttons, so only others change the level.
        /// </summary>
        public bool TryHandleVolumeCommand(int cmdId, int usageKey) {
            if (cmdId != CmdVolumeUp && cmdId != CmdVolumeDown && cmdId != CmdMute) return false;
            if (_volume == null || !_sessionActive) return true;
            if (!RemoteCommandCatalog.IsWindowsVolumeButton(usageKey)) {
                if (cmdId == CmdMute) { if (_volume.Refresh()) _volume.SetMute(!_volume.Muted); }
                else _volume.Adjust(up: cmdId == CmdVolumeUp);
            }
            OnVolumeKey();
            return true;
        }

        private static bool IsVolumeKey(Key k) => k == Key.VolumeUp || k == Key.VolumeDown || k == Key.VolumeMute;

        /// <summary>Press Media Center's Mute if it doesn't match the PC.</summary>
        private void TellWmcMute() {
            if (_volume == null || !_sessionActive || _volume.Muted == _wmcMuted) return;
            if (SendRemoteCommandToWmc(CmdMute) || SendScanCodeChordToWmc(MuteChord)) _wmcMuted = _volume.Muted;
        }

        /// <summary>Media Center sent its mute state. When a player opens it only
        /// repeats what it had, so the PC's state wins; at any other time a change
        /// means Mute was pressed inside Media Center.</summary>
        private void OnWmcMute(bool muted, bool onOpen) {
            if (_volume == null) return;
            bool changed = muted != _wmcMuted;
            _wmcMuted = muted;
            if (onOpen) { if (_volume.Refresh()) TellWmcMute(); }
            else if (changed) _volume.SetMute(muted);
        }
    }
}
