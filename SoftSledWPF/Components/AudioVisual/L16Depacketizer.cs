using System;

namespace SoftSled.Components.AudioVisual {
    /// <summary>
    /// Unpacks plain PCM sound (RFC 3551 "L16"): big-endian 16-bit samples straight
    /// after the RTP header, with none of the WMRTP wrapper the other formats have.
    /// The host uses it for sound it has converted itself, e.g. an add-in's H.264/AAC.
    ///
    /// <para>Packets hold only ~2 ms, so they are joined into ~20 ms blocks. The
    /// format carries no content clock; it is worked out from the PLAY reply, which
    /// pairs a position (<c>Range: npt=</c>) with an RTP timestamp
    /// (<c>RTP-Info: rtptime=</c>). Receive thread only.</para>
    /// </summary>
    internal sealed class L16Depacketizer {
        private const int BlockMs = 20;

        public delegate void Deliver(byte[] data, uint rtpTs, long contentMs);
        private readonly Deliver _deliver;

        private byte[] _block = new byte[0];
        private int _filled;
        private uint _startTs;

        public L16Depacketizer(Deliver deliver) { _deliver = deliver; }

        /// <summary>Forget a half-filled block (new position or format).</summary>
        public void Reset() { _filled = 0; }

        /// <param name="playRtpTime">RTP timestamp of the play point, -1 if unknown.</param>
        /// <param name="playNptMs">Position of the play point, in ms.</param>
        public void Process(byte[] payload, int len, uint rtpTs, int clockHz, int channels,
                            long playRtpTime, long playNptMs) {
            int frame = 2 * channels;
            if (channels <= 0 || clockHz <= 0) return;
            len -= len % frame;
            if (len <= 0) return;

            // Lost packets: send what we have, so the gap keeps its right place.
            if (_filled > 0 && rtpTs != unchecked(_startTs + (uint)(_filled / frame)))
                Send(clockHz, playRtpTime, playNptMs);
            if (_filled == 0) _startTs = rtpTs;
            if (_block.Length < _filled + len) Array.Resize(ref _block, _filled + len);
            Buffer.BlockCopy(payload, 0, _block, _filled, len);
            _filled += len;
            if (_filled >= clockHz / 1000 * BlockMs * frame) Send(clockHz, playRtpTime, playNptMs);
        }

        private void Send(int clockHz, long playRtpTime, long playNptMs) {
            var data = new byte[_filled];
            Buffer.BlockCopy(_block, 0, data, 0, _filled);
            _filled = 0;
            long contentMs = -1;
            if (playRtpTime >= 0) {
                int since = unchecked((int)(_startTs - (uint)playRtpTime));   // wrap-safe
                contentMs = Math.Max(0, playNptMs + since * 1000L / clockHz);
            }
            _deliver(data, _startTs, contentMs);
        }
    }
}
