using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace SoftSled.Components.AudioVisual {
    /// <summary>
    /// WMRTP / x-wmf-pf depacketizer for audio streams (WMA / PCM / etc. encapsulated in
    /// x-wmf-pf). Mirrors <see cref="WmrptVideoDepacketizer"/> — see that class for the
    /// detailed compliance notes; the parsing rules are identical between audio and video.
    /// </summary>
    public class WmrptAudioDepacketizer {

        // BF1
        private const byte BF1_ST  = 0x80;
        private const byte BF1_CP  = 0x40;
        private const byte BF1_R1  = 0x20;
        private const byte BF1_R2  = 0x10;
        private const byte BF1_R3  = 0x08;
        private const byte BF1_B2P = 0x01;

        // BF2
        private const int  BF2_F_SHIFT = 6;
        private const byte BF2_F_MASK  = 0xC0;
        private const byte BF2_OP      = 0x20;
        private const byte BF2_S       = 0x10;
        private const byte BF2_D1      = 0x08;
        private const byte BF2_D2      = 0x04;
        private const byte BF2_E       = 0x02;
        private const byte BF2_B3P     = 0x01;

        // BF3
        private const byte BF3_D3 = 0x80;
        private const byte BF3_P  = 0x40;
        private const byte BF3_N  = 0x20;
        private const byte BF3_R6 = 0x10;
        private const byte BF3_R7 = 0x08;
        private const byte BF3_R8 = 0x04;
        private const byte BF3_R9 = 0x02;
        private const byte BF3_X  = 0x01;

        private const int F_MIDDLE_FRAGMENT = 0;
        private const int F_FIRST_FRAGMENT  = 1;
        private const int F_LAST_FRAGMENT   = 2;
        private const int F_COMPLETE_MAU    = 3;

        // Type-4 payload extension: first 8 bytes (LE) = B57532D6, a 10 MHz (100 ns)
        // file-global content clock → content-ms (the shared cross-stream timeline).
        private const int EXT_TYPE_CONTENT  = 4;

        private class StreamState {
            public List<byte[]> Fragments;
            public ushort?      ExpectedNextSeq;
            public bool         FirstFragmentSync;
            public bool         FirstFragmentDiscont;
            public bool         FirstFragmentEncrypt;
            public uint         FirstFragmentTs;
            public long         FirstFragmentContentMs;
            public bool         PendingPostLossFlag;
        }

        private readonly Dictionary<uint, StreamState> _streams = new Dictionary<uint, StreamState>();

        public event EventHandler<EventData> AudioDataReady;

        /// <summary>Diagnostic sink — see WmrptVideoDepacketizer.DiagLog. Logs
        /// the first few MAUs' timing fields so audio and video Correspondence
        /// NTP timelines can be compared for a stable cross-stream A/V offset.</summary>
        public Action<string> DiagLog;

        /// <summary>Loss/corruption sink routed to the MAIN application log —
        /// see WmrptVideoDepacketizer.WarnLog. Audio loss matters as much as
        /// video here: a dropped audio MAU shows up downstream as a content gap
        /// the renderer fills with silence, which looks identical to a server
        /// delivery stall unless the loss itself is logged.</summary>
        public Action<string> WarnLog;

        /// <summary>Total loss/corruption events since construction.</summary>
        public long WarnCount => System.Threading.Interlocked.Read(ref _warnCount);
        private long _warnCount;
        // Split loss accounting (see the sequence-gap check): packets genuinely
        // missing vs packets that merely arrived out of order.
        private long _seqLost, _seqReordered;
        /// <summary>Packets confirmed missing (sum of positive sequence gaps).</summary>
        public long PacketsLost => System.Threading.Interlocked.Read(ref _seqLost);
        /// <summary>Out-of-order / duplicate arrivals — NOT loss.</summary>
        public long PacketsReordered => System.Threading.Interlocked.Read(ref _seqReordered);
        private const int WarnVerboseLimit = 200;
        private const int WarnThrottleEvery = 100;

        private void Warn(string msg) {
            Trace.WriteLine(msg);
            long n = System.Threading.Interlocked.Increment(ref _warnCount);
            if (n > WarnVerboseLimit && (n % WarnThrottleEvery) != 0) return;
            try { WarnLog?.Invoke($"{msg} [total={n}]"); } catch { }
        }

        /// <summary>Per-MAU timing sample for the Correspondence-offset
        /// cross-check: (NTP seconds, header RTP timestamp raw). See
        /// WmrptVideoDepacketizer.TimingSample.</summary>
        public Action<double, long> TimingSample;
        private int _diagCount;
        private int _mauSeen;
        private const int DiagMaxLines = 64;
        // First 12 MAUs (startup burst) then 1 in every 100 — captures
        // steady-state timing so Correspondence NTP can be judged as
        // content-clock vs transmission-clock. See video depacketizer.
        private bool DiagShouldLog() => _mauSeen <= 12 || (_mauSeen % 100) == 0;

        private static uint ReadU32(byte[] b, int o) =>
            (uint)((b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3]);
        private static ulong ReadU64(byte[] b, int o) =>
            ((ulong)ReadU32(b, o) << 32) | ReadU32(b, o + 4);
        private static ulong ReadU64LE(byte[] b, int o) {
            ulong v = 0;
            for (int i = 7; i >= 0; i--) v = (v << 8) | b[o + i];
            return v;
        }
        private static double NtpToSeconds(ulong ntp) =>
            (ntp >> 32) + (ntp & 0xFFFFFFFF) / 4294967296.0;

        /// <summary>Drop any half-assembled MAU and forget the expected sequence
        /// number, so data from before a seek is never joined to data after it.
        /// Call on the receive thread. Audio counterpart of
        /// WmrptVideoDepacketizer.ResetPostLossState.</summary>
        public void ResetPostLossState() {
            foreach (var kv in _streams) {
                var s = kv.Value;
                s.Fragments = null;
                s.ExpectedNextSeq = null;
                s.PendingPostLossFlag = false;
                s.FirstFragmentSync = false;
                s.FirstFragmentDiscont = false;
                s.FirstFragmentEncrypt = false;
                s.FirstFragmentTs = 0;
            }
        }

        public void ProcessWmrptPayload(byte[] rtpPayload, int rtpPayloadLength,
                                         uint rtpSsrc, ushort rtpSequenceNumber,
                                         uint rtpTimestamp, bool rtpMarker) {
            if (rtpPayload == null || rtpPayloadLength < 1) return;

            StreamState stream = GetOrCreateStream(rtpSsrc);

            if (stream.ExpectedNextSeq.HasValue) {
                ushort expected = stream.ExpectedNextSeq.Value;
                if (rtpSequenceNumber != expected) {
                    int gap = unchecked((short)(rtpSequenceNumber - expected));
                    // A POSITIVE delta is genuine loss (packets missing). A
                    // NEGATIVE delta is a late/reordered (or duplicate) packet —
                    // the data did arrive, just out of order. Both are handled
                    // identically below (behaviour unchanged), but they are
                    // labelled and counted apart: conflating them overstates the
                    // loss rate, and only true loss can cause visual artifacting.
                    if (gap > 0) _seqLost += gap; else _seqReordered++;
                    Warn($"WMRTP Audio: SN {(gap > 0 ? "LOSS" : "REORDER")} on SSRC {rtpSsrc} — expected {expected}, got {rtpSequenceNumber} (delta {gap}; lostPkts={_seqLost} reordered={_seqReordered})");
                    if (stream.Fragments != null) {
                        Warn($"WMRTP Audio: dropping partial fragment buffer ({stream.Fragments.Count} frags) due to SN gap");
                        stream.Fragments = null;
                    }
                    stream.PendingPostLossFlag = true;
                }
            }
            stream.ExpectedNextSeq = unchecked((ushort)(rtpSequenceNumber + 1));

            int currentOffset = 0;
            byte bitField1 = rtpPayload[currentOffset++];
            bool stPresent  = (bitField1 & BF1_ST)  != 0;
            bool cpPresent  = (bitField1 & BF1_CP)  != 0;
            bool r1Present  = (bitField1 & BF1_R1)  != 0;
            bool r2Present  = (bitField1 & BF1_R2)  != 0;
            bool r3Present  = (bitField1 & BF1_R3)  != 0;
            bool b2pPresent = (bitField1 & BF1_B2P) != 0;
            long  sendTime = -1; bool hasCorr = false; ulong corrNtp = 0; uint corrRtp = 0;
            if (stPresent) {
                if (currentOffset + 4 <= rtpPayloadLength) sendTime = ReadU32(rtpPayload, currentOffset);
                currentOffset += 4;
            }
            if (cpPresent) {
                if (currentOffset + 12 <= rtpPayloadLength) {
                    corrNtp = ReadU64(rtpPayload, currentOffset);
                    corrRtp = ReadU32(rtpPayload, currentOffset + 8);
                    hasCorr = true;
                }
                currentOffset += 12;
            }
            if (r1Present) currentOffset += 4;
            if (r2Present) currentOffset += 4;
            if (r3Present) currentOffset += 4;
            if (currentOffset > rtpPayloadLength) {
                Warn($"WMRTP Audio Error SN {rtpSequenceNumber}: BF1 + optional fields overrun ({currentOffset} > {rtpPayloadLength})");
                return;
            }
            if (!b2pPresent) return;

            bool sawAnyTerminator = false;
            while (currentOffset < rtpPayloadLength) {
                bool ok = ProcessOnePayload(rtpPayload, rtpPayloadLength, ref currentOffset,
                                             stream, rtpSsrc, rtpSequenceNumber, rtpTimestamp,
                                             sendTime, hasCorr, corrNtp, corrRtp,
                                             out bool emittedMau);
                if (!ok) return;
                if (emittedMau) sawAnyTerminator = true;
            }

            if (rtpMarker && !sawAnyTerminator)
                Warn($"WMRTP Audio: SN {rtpSequenceNumber} M=1 but no F=2/F=3 payload found");
        }

        private bool ProcessOnePayload(byte[] buf, int bufLen, ref int currentOffset,
                                        StreamState stream, uint ssrc, ushort seqNum, uint rtpTs,
                                        long sendTime, bool hasCorr, ulong corrNtp, uint corrRtp,
                                        out bool emittedMau) {
            emittedMau = false;
            long contentMs = -1;   // B57/NPT file-global content presentation time (ms); -1 if absent

            byte bitField2 = buf[currentOffset++];
            int  fragType   = (bitField2 & BF2_F_MASK) >> BF2_F_SHIFT;
            bool opPresent  = (bitField2 & BF2_OP)  != 0;
            bool sBit       = (bitField2 & BF2_S)   != 0;
            bool d1Bit      = (bitField2 & BF2_D1)  != 0;
            bool eBit       = (bitField2 & BF2_E)   != 0;
            bool b3pPresent = (bitField2 & BF2_B3P) != 0;

            bool firstOrComplete = (fragType == F_FIRST_FRAGMENT || fragType == F_COMPLETE_MAU);

            int offsetFieldStart = currentOffset;
            int payloadOffsetField = -1;
            if (opPresent) {
                if (currentOffset + 2 > bufLen) {
                    Warn($"WMRTP Audio Error SN {seqNum}: short Offset field");
                    return false;
                }
                payloadOffsetField = (buf[currentOffset] << 8) | buf[currentOffset + 1];
                currentOffset += 2;
            }

            if (b3pPresent) {
                if (currentOffset >= bufLen) return false;
                byte bitField3 = buf[currentOffset++];
                bool d3Present = (bitField3 & BF3_D3) != 0;
                bool pPresent  = (bitField3 & BF3_P)  != 0;
                bool nPresent  = (bitField3 & BF3_N)  != 0;
                bool r6Present = (bitField3 & BF3_R6) != 0;
                bool r7Present = (bitField3 & BF3_R7) != 0;
                bool r8Present = (bitField3 & BF3_R8) != 0;
                bool r9Present = (bitField3 & BF3_R9) != 0;
                bool xPresent  = (bitField3 & BF3_X)  != 0;
                long decodeTime = -1, presTime = -1; ulong npt = 0; bool hasNpt = false;
                if (d3Present) { if (currentOffset + 4 <= bufLen) decodeTime = ReadU32(buf, currentOffset); currentOffset += 4; }
                if (pPresent)  { if (currentOffset + 4 <= bufLen) presTime   = ReadU32(buf, currentOffset); currentOffset += 4; }
                if (nPresent)  { if (currentOffset + 8 <= bufLen) { npt = ReadU64(buf, currentOffset); hasNpt = true; } currentOffset += 8; }
                if (hasNpt) contentMs = (long)npt;   // NPT is plain content-ms; B57 (below) overrides
                if (hasCorr && TimingSample != null
                    && (fragType == F_FIRST_FRAGMENT || fragType == F_COMPLETE_MAU)) {
                    try { TimingSample(NtpToSeconds(corrNtp), rtpTs); } catch { }
                }
                if (DiagLog != null && (fragType == F_FIRST_FRAGMENT || fragType == F_COMPLETE_MAU)) {
                    _mauSeen++;
                    if (_diagCount < DiagMaxLines && DiagShouldLog()) {
                        _diagCount++;
                        DiagLog($"[wmrpt-audio] seq={seqNum} F={fragType} hdrRtpTs={rtpTs} " +
                                $"sendTime={(sendTime < 0 ? "-" : sendTime.ToString())} " +
                                $"corr={(hasCorr ? $"ntp={NtpToSeconds(corrNtp):F3}s/rtp={corrRtp}" : "-")} " +
                                $"decodeTime={(decodeTime < 0 ? "-" : decodeTime.ToString())} " +
                                $"presTime={(presTime < 0 ? "-" : presTime.ToString())} " +
                                $"npt={(hasNpt ? NtpToSeconds(npt).ToString("F3") + "s" : "-")}");
                    }
                }
                if (r6Present) currentOffset += 4;
                if (r7Present) currentOffset += 4;
                if (r8Present) currentOffset += 4;
                if (r9Present) currentOffset += 4;
                if (xPresent) {
                    while (currentOffset < bufLen) {
                        if (currentOffset + 2 > bufLen) {
                            Warn($"WMRTP Audio Error SN {seqNum}: short Extension header");
                            return false;
                        }
                        byte extHeader = buf[currentOffset++];
                        bool lastExt   = (extHeader & 0x80) != 0;
                        byte extType   = (byte)(extHeader & 0x7F);
                        byte extLength = buf[currentOffset++];
                        if (extType == EXT_TYPE_CONTENT && extLength >= 8 && currentOffset + 8 <= bufLen)
                            contentMs = (long)(ReadU64LE(buf, currentOffset) / 10000UL);   // B57 10 MHz → ms
                        currentOffset += extLength;
                        if (currentOffset > bufLen) return false;
                        if (lastExt) break;
                    }
                }
                if (currentOffset > bufLen) return false;
            }

            int payloadDataStart = currentOffset;
            int payloadDataEnd;
            if (opPresent) {
                payloadDataEnd = offsetFieldStart + 2 + payloadOffsetField;
                if (payloadDataEnd < payloadDataStart || payloadDataEnd > bufLen) {
                    Warn($"WMRTP Audio Error SN {seqNum}: Offset {payloadOffsetField} → end {payloadDataEnd} out of range");
                    return false;
                }
            } else {
                payloadDataEnd = bufLen;
            }
            int payloadDataLen = payloadDataEnd - payloadDataStart;
            if (payloadDataLen < 0) return false;

            if (firstOrComplete && eBit) {
                Warn($"WMRTP Audio: SN {seqNum} E=1 (encrypted) — dropping payload (DRM not supported)");
                if (stream.Fragments != null) stream.Fragments = null;
                stream.PendingPostLossFlag = true;
                currentOffset = payloadDataEnd;
                return true;
            }

            byte[] data;
            if (payloadDataLen > 0) {
                data = new byte[payloadDataLen];
                Buffer.BlockCopy(buf, payloadDataStart, data, 0, payloadDataLen);
            } else {
                data = new byte[0];
            }
            currentOffset = payloadDataEnd;

            switch (fragType) {
                case F_COMPLETE_MAU:
                    if (stream.Fragments != null) {
                        Warn($"WMRTP Audio Warning SN {seqNum}: F=3 received while assembling — discarding {stream.Fragments.Count} prior frags");
                        stream.Fragments = null;
                    }
                    EmitMau(data, rtpTs, sBit, d1Bit || stream.PendingPostLossFlag, eBit, stream.PendingPostLossFlag, contentMs);
                    stream.PendingPostLossFlag = false;
                    emittedMau = true;
                    break;

                case F_FIRST_FRAGMENT:
                    if (stream.Fragments != null)
                        Warn($"WMRTP Audio Warning SN {seqNum}: F=1 received while assembling — overwriting prior buffer");
                    stream.Fragments = new List<byte[]> { data };
                    stream.FirstFragmentSync    = sBit;
                    stream.FirstFragmentDiscont = d1Bit;
                    stream.FirstFragmentEncrypt = eBit;
                    stream.FirstFragmentTs      = rtpTs;
                    stream.FirstFragmentContentMs = contentMs;
                    break;

                case F_MIDDLE_FRAGMENT:
                    if (stream.Fragments == null) {
                        Warn($"WMRTP Audio Warning SN {seqNum}: F=0 with no buffer — dropping");
                        stream.PendingPostLossFlag = true;
                    } else {
                        stream.Fragments.Add(data);
                    }
                    break;

                case F_LAST_FRAGMENT:
                    if (stream.Fragments == null) {
                        Warn($"WMRTP Audio Warning SN {seqNum}: F=2 with no buffer — dropping");
                        stream.PendingPostLossFlag = true;
                    } else {
                        stream.Fragments.Add(data);
                        try {
                            byte[] complete = Reassemble(stream.Fragments);
                            uint mauTs = stream.FirstFragmentTs != 0 ? stream.FirstFragmentTs : rtpTs;
                            EmitMau(complete, mauTs,
                                    stream.FirstFragmentSync,
                                    stream.FirstFragmentDiscont || stream.PendingPostLossFlag,
                                    stream.FirstFragmentEncrypt,
                                    stream.PendingPostLossFlag,
                                    stream.FirstFragmentContentMs);
                            stream.PendingPostLossFlag = false;
                            emittedMau = true;
                        } catch (Exception ex) {
                            Warn($"WMRTP Audio Error SN {seqNum}: reassembly failed: {ex.Message}");
                        } finally {
                            stream.Fragments = null;
                        }
                    }
                    break;
            }

            return true;
        }

        private StreamState GetOrCreateStream(uint ssrc) {
            if (!_streams.TryGetValue(ssrc, out StreamState s)) {
                s = new StreamState();
                _streams[ssrc] = s;
            }
            return s;
        }

        private static byte[] Reassemble(List<byte[]> fragments) {
            int total = 0;
            foreach (byte[] f in fragments) total += f.Length;
            byte[] result = new byte[total];
            int pos = 0;
            foreach (byte[] f in fragments) {
                Buffer.BlockCopy(f, 0, result, pos, f.Length);
                pos += f.Length;
            }
            return result;
        }

        private void EmitMau(byte[] mau, uint ts, bool syncPoint, bool discontinuity, bool encrypted, bool postLoss, long contentMs = -1) {
            if (mau == null || mau.Length == 0) return;
            // Audio block-alignment hint (16-bit stereo = 4 bytes/frame). Misalignment after a
            // post-loss reassembly would produce L/R channel swap or static.
            if (postLoss && mau.Length % 4 != 0)
                Warn($"WMRTP Audio Warning: post-loss MAU length {mau.Length} not block-aligned (16-bit stereo)");
            AudioDataReady?.Invoke(this, new EventData {
                data          = mau,
                timestamp     = ts,
                SyncPoint     = syncPoint,
                Discontinuity = discontinuity,
                Encrypted     = encrypted,
                PostLoss      = postLoss,
                ContentMs     = contentMs,
            });
        }

        public void Reset() {
            _streams.Clear();
            Trace.WriteLine("WMRTP Audio Depacketizer state cleared.");
        }
    }

    /// <summary>
    /// Output of the WMRTP depacketizers — one per complete reassembled MAU. The original
    /// shape (data + timestamp) is preserved so legacy consumers keep working; the new flag
    /// fields default to false and are populated from the WMRTP header bits + any sequence
    /// gap detection performed by the depacketizer.
    /// </summary>
    public class EventData {
        public byte[] data { get; set; }
        public uint timestamp { get; set; }

        /// <summary>S bit from BF2 of the first/complete fragment. True for sync points
        /// (e.g. H.264 IDR frame). Decoders should resync from sync points after loss.</summary>
        public bool SyncPoint { get; set; }

        /// <summary>D1 bit from BF2 of the first/complete fragment, OR a sequence-number gap
        /// was detected before this MAU. Either way: data preceding this MAU was lost.</summary>
        public bool Discontinuity { get; set; }

        /// <summary>E bit from BF2. Encrypted MAUs are dropped at the depacketizer (DRM
        /// unsupported) so this currently stays false on emitted events; reserved for
        /// future DRM support.</summary>
        public bool Encrypted { get; set; }

        /// <summary>This MAU was emitted directly after a packet-loss event. Consumer should
        /// probably skip it unless <see cref="SyncPoint"/> is also true (for video).</summary>
        public bool PostLoss { get; set; }

        /// <summary>File-global CONTENT presentation time of this MAU, in ms, decoded from
        /// the type-4 payload extension (the B57532D6 ASF payload-extension system, a 10 MHz
        /// / 100 ns clock) — falling back to the NPT field. -1 if neither is present. Unlike
        /// <see cref="timestamp"/> (a per-stream RTP epoch = ASF Send Time), this is the shared
        /// presentation timeline, so (videoContentMs − audioContentMs) is the true, epoch-free
        /// cross-stream A/V offset. See ExternalSyncMediaController / RTSPClient.</summary>
        public long ContentMs { get; set; } = -1;
    }
}
