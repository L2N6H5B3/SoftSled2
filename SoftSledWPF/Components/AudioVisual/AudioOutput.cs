using NAudio.Wave;
using SoftSled.Components.Diagnostics;
using System;
using System.Diagnostics;
using System.Threading;

namespace SoftSled.Components.AudioVisual {

    /// <summary>
    /// A <see cref="WaveOutEvent"/> that copes with the PC having no working
    /// sound device. Without one (nothing plugged in, PC locked, headset or TV
    /// unplugged mid-play) the source is still used up at real-time speed, just
    /// not heard, so <see cref="GetPosition"/> keeps advancing: video is paced
    /// by it. The device is tried again every few seconds.
    ///
    /// <para>The source must never run dry (return 0): that is how a
    /// device that has stopped by itself is recognised.</para>
    /// </summary>
    internal sealed class AudioOutput : IDisposable {

        private const int RetryMs = 3000;
        private const int WatchMs = 250;      // checking that the device still plays
        private const int StalledMs = 2000;   // device takes no data for this long = gone
        private const int SilentTickMs = 20;
        private const int MaxCatchUpMs = 500; // e.g. after the PC has been asleep

        /// <summary>What one device reads from. Counts the bytes, and is closed
        /// when the device is given up so a late read can't take any more.</summary>
        private sealed class Feed : IWaveProvider {
            private readonly IWaveProvider _source;
            private long _bytes;
            public volatile bool Closed;
            public Feed(IWaveProvider source) { _source = source; }
            public WaveFormat WaveFormat => _source.WaveFormat;
            public long Bytes => Interlocked.Read(ref _bytes);
            public void ResetBytes() { Interlocked.Exchange(ref _bytes, 0); }
            public int Read(byte[] buffer, int offset, int count) {
                if (Closed) return 0;
                int got = _source.Read(buffer, offset, count);
                Interlocked.Add(ref _bytes, got);
                return got;
            }
        }

        private readonly IWaveProvider _source;
        private readonly int _latencyMs;
        private readonly string _name;
        private readonly Logger _log;
        private readonly object _gate = new object();
        private readonly Timer _timer;
        private int _ticking;

        private WaveOutEvent _device;         // null = carrying on without sound
        private Feed _feed;
        private long _basePosition;           // bytes played before the current device/silent spell
        private long _lastPosition;
        private PlaybackState _state = PlaybackState.Stopped;
        private bool _disposed;

        private readonly Stopwatch _silentWall = new Stopwatch();
        private long _silentBytes;            // used up in this silent spell
        private double _silentDue;            // fraction of a block carried to the next tick
        private byte[] _scratch;
        private int _lastAttemptTick;

        private long _watchedBytes;
        private int _watchedTick;

        public AudioOutput(IWaveProvider source, int latencyMs, string name, Logger log) {
            _source = source;
            _latencyMs = latencyMs;
            _name = name;
            _log = log;
            _lastAttemptTick = Environment.TickCount;
            string error;
            _device = TryOpen(out _feed, out error);
            if (_device == null)
                _log?.LogError($"[audio-output] {_name}: no working sound device ({error}) — carrying on without sound");
            _timer = new Timer(_ => Tick(), null, Period, Period);
        }

        /// <summary>False while there is no working sound device.</summary>
        public bool HasDevice { get { lock (_gate) return _device != null; } }

        public PlaybackState PlaybackState { get { lock (_gate) return _state; } }

        private int Period => _device != null ? WatchMs : SilentTickMs;

        private WaveOutEvent TryOpen(out Feed feed, out string error) {
            WaveOutEvent device = null;
            feed = new Feed(_source);
            error = null;
            try {
                device = new WaveOutEvent { DesiredLatency = _latencyMs };
                device.Init(feed);
                return device;
            } catch (Exception ex) {
                error = ex.Message;
                Close(device);
                feed = null;
                return null;
            }
        }

        public void Play() {
            lock (_gate) {
                if (_disposed) return;
                if (_state != PlaybackState.Playing) { _silentWall.Restart(); Watch(); }
                _state = PlaybackState.Playing;
                // A failure here is picked up by the next tick.
                try { _device?.Play(); }
                catch (Exception ex) { _log?.LogError($"[audio-output] {_name}: play failed: {ex.Message}"); }
            }
        }

        public void Pause() {
            lock (_gate) {
                if (_disposed || _state != PlaybackState.Playing) return;
                _state = PlaybackState.Paused;
                try { _device?.Pause(); }
                catch (Exception ex) { _log?.LogError($"[audio-output] {_name}: pause failed: {ex.Message}"); }
            }
        }

        /// <summary>Stop, and start counting the position from 0 again (as
        /// <see cref="WaveOutEvent"/> does).</summary>
        public void Stop() {
            lock (_gate) {
                if (_disposed) return;
                _state = PlaybackState.Stopped;
                try { _device?.Stop(); } catch { /* may already be stopped */ }
                _feed?.ResetBytes();
                _basePosition = _lastPosition = _silentBytes = 0;
            }
        }

        /// <summary>Bytes played since the last <see cref="Stop"/>, heard or not.</summary>
        public long GetPosition() {
            lock (_gate) {
                if (_disposed) return _lastPosition;
                if (_device == null) return _lastPosition = _basePosition + _silentBytes;
                try { _lastPosition = _basePosition + _device.GetPosition(); }
                catch { /* the device has just gone; the next tick deals with it */ }
                return _lastPosition;
            }
        }

        private void Watch() {
            _watchedBytes = _feed?.Bytes ?? 0;
            _watchedTick = Environment.TickCount;
        }

        private void Tick() {
            if (Interlocked.Exchange(ref _ticking, 1) != 0) return;
            try {
                if (HasDevice) CheckDevice();
                else {
                    PlaySilently();
                    if (unchecked(Environment.TickCount - _lastAttemptTick) >= RetryMs) TryReturnToDevice();
                }
            } catch (Exception ex) {
                _log?.LogError($"[audio-output] {_name}: {ex.Message}");
            } finally {
                Interlocked.Exchange(ref _ticking, 0);
            }
        }

        private void CheckDevice() {
            WaveOutEvent lost;
            lock (_gate) {
                if (_disposed || _device == null || _state != PlaybackState.Playing) return;
                bool stopped = _device.PlaybackState == PlaybackState.Stopped;
                if (!stopped) {
                    if (_feed.Bytes != _watchedBytes) { Watch(); return; }
                    if (unchecked(Environment.TickCount - _watchedTick) < StalledMs) return;
                }
                lost = _device;
                // Carry on from what the device had taken in: its last few
                // unplayed milliseconds are gone from the source.
                _feed.Closed = true;
                _basePosition += _feed.Bytes;
                _device = null;
                _feed = null;
                _silentBytes = 0;
                _silentDue = 0;
                _silentWall.Restart();
                _lastAttemptTick = Environment.TickCount;
                _timer.Change(SilentTickMs, SilentTickMs);
            }
            _log?.LogError($"[audio-output] {_name}: the sound device stopped working — carrying on without sound");
            Close(lost);
        }

        private void PlaySilently() {
            lock (_gate) {
                if (_disposed || _device != null || _state != PlaybackState.Playing) return;
                double ms = Math.Min(_silentWall.Elapsed.TotalMilliseconds, MaxCatchUpMs);
                _silentWall.Restart();
                WaveFormat f = _source.WaveFormat;
                _silentDue += ms * f.AverageBytesPerSecond / 1000.0;
                int count = (int)_silentDue;
                count -= count % f.BlockAlign;
                if (count <= 0) return;
                _silentDue -= count;
                if (_scratch == null || _scratch.Length < count) _scratch = new byte[count];
                _source.Read(_scratch, 0, count);
                _silentBytes += count;
            }
        }

        private void TryReturnToDevice() {
            // Opening can be slow, so not under the lock: that would hold up
            // whoever is reading the position.
            _lastAttemptTick = Environment.TickCount;
            Feed feed;
            string error;
            WaveOutEvent device = TryOpen(out feed, out error);
            if (device == null) return;
            lock (_gate) {
                if (!_disposed) {
                    _basePosition += _silentBytes;
                    _silentBytes = 0;
                    _device = device;
                    _feed = feed;
                    Watch();
                    if (_state == PlaybackState.Playing) {
                        try { device.Play(); } catch { /* next tick */ }
                    }
                    _timer.Change(WatchMs, WatchMs);
                    device = null;
                }
            }
            if (device != null) { Close(device); return; }   // disposed meanwhile
            _log?.LogInfo($"[audio-output] {_name}: sound device available again");
        }

        private static void Close(WaveOutEvent device) {
            if (device == null) return;
            try { device.Stop(); } catch { }
            try { device.Dispose(); } catch { }
        }

        public void Dispose() {
            WaveOutEvent device;
            lock (_gate) {
                if (_disposed) return;
                _disposed = true;
                _state = PlaybackState.Stopped;
                device = _device;
                _device = null;
                if (_feed != null) _feed.Closed = true;
                _timer.Dispose();
            }
            Close(device);
        }
    }
}
