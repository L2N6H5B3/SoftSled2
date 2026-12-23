namespace SoftSled.Components.VirtualChannel {
    /// <summary>
    /// Works out where playback is in the recording. The audio clock counts the
    /// total time played since the media opened and does NOT restart on a seek,
    /// so the position is the last seek target plus only what has played SINCE
    /// that seek. (Adding the whole clock put the position out by everything
    /// played before the skip, and a later skip that landed near the wrong
    /// position was ignored as a heartbeat.)
    /// </summary>
    internal sealed class PlaybackPositionTracker {

        /// <summary>A Start this close to the current position is WMC reporting
        /// where it is, not asking to move.</summary>
        public const long SamePlaceToleranceMs = 2000;

        private long _baseMs;          // last position WMC asked for
        private long _clockAtBaseMs;   // audio clock at that moment
        private bool _uncertain;       // FF/RW since then — the clock can't follow it

        public void Reset() { _baseMs = 0; _clockAtBaseMs = 0; _uncertain = false; }

        /// <summary>Best estimate of the current position. After FF/RW this is
        /// only a guess until the next seek (see <see cref="IsSamePlace"/>).</summary>
        public long Current(long clockMs) => _baseMs + (clockMs - _clockAtBaseMs);

        /// <summary>WMC started playback at an explicit position.</summary>
        public void StartedAt(long startMs, long clockMs) {
            _baseMs = startMs;
            _clockAtBaseMs = clockMs;
            _uncertain = false;
        }

        /// <summary>FF/RW was requested: the audio clock stands still while the
        /// content moves, so the position is unknown until the next seek.</summary>
        public void TrickPlayStarted() { _uncertain = true; }

        /// <summary>True if <paramref name="startMs"/> is where we already are.
        /// Never true on a guess: ignoring a real skip is worse than an extra
        /// seek.</summary>
        public bool IsSamePlace(long startMs, long clockMs) =>
            IsSamePlace(startMs, clockMs, SamePlaceToleranceMs);

        /// <summary>As above, with a tolerance of its own (music uses a much
        /// smaller one, as its positions are exact).</summary>
        public bool IsSamePlace(long startMs, long clockMs, long toleranceMs) =>
            !_uncertain && System.Math.Abs(startMs - Current(clockMs)) <= toleranceMs;
    }
}
