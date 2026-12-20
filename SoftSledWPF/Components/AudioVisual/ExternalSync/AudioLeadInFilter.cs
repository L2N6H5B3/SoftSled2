using System;

namespace SoftSled.Components.AudioVisual.ExternalSync {
    /// <summary>
    /// Drops the leftover audio chunk WMPNss sends at the start of a new position.
    ///
    /// <para>After a seek the server emits one audio MAU from the OLD position
    /// before the new position's audio, numbered as part of the new stream, so
    /// RTP sequence checks cannot spot it. It is timestamped LATER than the audio
    /// that follows (by however far ahead the server had sent, seen up to 3.6s).
    /// Taken as the sync origin it made video race ahead and the real audio get
    /// trimmed as "overlap" (log 20261220-131653, seq 8116).</para>
    ///
    /// <para>While armed, one MAU is held until the next arrives. Audio time only
    /// moves forward within a position, so if the next is EARLIER the held one was
    /// a leftover and is dropped; otherwise both are released and the filter gets
    /// out of the way until the next seek. Cost: one MAU (~20ms of audio) of
    /// look-ahead after a seek, nothing during normal playback.</para>
    /// </summary>
    internal sealed class AudioLeadInFilter {

        public delegate void Deliver(byte[] data, uint rtpTs, long contentMs);

        private readonly object _gate = new object();
        private readonly Deliver _deliver;
        private readonly Action<string> _log;

        private bool _armed;
        private bool _held;
        private byte[] _data;
        private uint _rtpTs;
        private long _contentMs;

        public AudioLeadInFilter(Deliver deliver, Action<string> log) {
            _deliver = deliver;
            _log = log;
        }

        /// <summary>Expect a new position. Any held MAU belongs to the previous
        /// one and is discarded. Any thread.</summary>
        public void Arm() { lock (_gate) { _armed = true; Clear(); } }

        /// <summary>Stop filtering and discard any held MAU. Any thread.</summary>
        public void Disarm() { lock (_gate) { _armed = false; Clear(); } }

        /// <summary>Feed one MAU. Receive thread only. Delivery happens outside
        /// the lock so Arm/Disarm never wait on the decoder.</summary>
        public void Push(byte[] data, uint rtpTs, long contentMs) {
            byte[] first = null; uint firstTs = 0; long firstContent = -1;
            long droppedAheadMs = -1;
            lock (_gate) {
                if (_armed) {
                    if (!_held) { Hold(data, rtpTs, contentMs); return; }
                    bool useContent = contentMs >= 0 && _contentMs >= 0;
                    bool backwards = useContent
                        ? contentMs < _contentMs
                        : unchecked((int)(rtpTs - _rtpTs)) < 0;   // wrap-safe
                    if (backwards) {
                        droppedAheadMs = useContent ? _contentMs - contentMs : 0;
                        Hold(data, rtpTs, contentMs);
                    } else {
                        first = _data; firstTs = _rtpTs; firstContent = _contentMs;
                        _armed = false;
                        Clear();
                    }
                }
            }
            if (droppedAheadMs >= 0) {
                _log?.Invoke("[ext-sync] dropped leftover audio from before the position change" +
                             (droppedAheadMs > 0 ? $" ({droppedAheadMs}ms ahead of the new audio)" : ""));
                return;
            }
            if (first != null) _deliver(first, firstTs, firstContent);
            _deliver(data, rtpTs, contentMs);
        }

        private void Hold(byte[] data, uint rtpTs, long contentMs) {
            _held = true; _data = data; _rtpTs = rtpTs; _contentMs = contentMs;
        }

        private void Clear() { _held = false; _data = null; }
    }
}
