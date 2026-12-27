using System;
using NAudio.CoreAudioApi;

namespace SoftSled.Components.AudioVisual {

    /// <summary>
    /// The PC's own volume (the default playback device), with a change
    /// notification. Create and use it on the UI thread; <see cref="Changed"/>
    /// is raised on a Core Audio thread.
    /// </summary>
    internal sealed class SystemVolume : IDisposable {

        private const float Step = 0.02f;   // same step as Windows' volume keys

        private MMDevice _device;
        private AudioEndpointVolume _volume;

        /// <summary>The level (0–1) or the mute state changed, whoever changed it.</summary>
        public event Action Changed;

        public float Level { get; private set; }
        public bool Muted { get; private set; }

        /// <summary>Read the level from the current default device, following a
        /// change of default device. False when the PC has no playback device.</summary>
        public bool Refresh() {
            try {
                var current = new MMDeviceEnumerator().GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                if (_device == null || _device.ID != current.ID) {
                    Release();
                    _device = current;
                    _volume = _device.AudioEndpointVolume;
                    _volume.OnVolumeNotification += OnNotification;
                }
                Level = _volume.MasterVolumeLevelScalar;
                Muted = _volume.Mute;
                return true;
            } catch {
                Release();   // no device, or it was unplugged
                return false;
            }
        }

        /// <summary>One step up or down. Turning it up also unmutes.</summary>
        public void Adjust(bool up) {
            if (!Refresh()) return;
            try {
                if (up && Muted) _volume.Mute = false;
                _volume.MasterVolumeLevelScalar = Math.Max(0f, Math.Min(1f, Level + (up ? Step : -Step)));
                Refresh();
            } catch { }
        }

        public void SetMute(bool mute) {
            if (!Refresh() || Muted == mute) return;
            try { _volume.Mute = mute; Muted = mute; } catch { }
        }

        private void OnNotification(AudioVolumeNotificationData data) {
            Level = data.MasterVolume;
            Muted = data.Muted;
            Changed?.Invoke();
        }

        private void Release() {
            if (_volume != null) {
                try { _volume.OnVolumeNotification -= OnNotification; } catch { }
                try { _volume.Dispose(); } catch { }
            }
            _volume = null;
            _device = null;
        }

        public void Dispose() {
            Changed = null;
            Release();
        }
    }
}
