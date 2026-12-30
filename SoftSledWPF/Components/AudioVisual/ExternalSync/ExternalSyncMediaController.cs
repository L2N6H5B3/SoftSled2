using FFmpeg.AutoGen;
using SoftSled.Components.AudioVisual;
using SoftSled.Components.AudioVisual.Utilities;
using SoftSled.Components.Diagnostics;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace SoftSled.Components.AudioVisual.ExternalSync {

    /// <summary>
    /// Sole playback controller. Audio is decoded with libav and rendered
    /// through <see cref="NAudioMasterRenderer"/>, whose device playback
    /// position is the master clock. Video is decoded with libav
    /// (<see cref="LibAvVideoPushDecoder"/>) and presented on a GPU surface
    /// (<see cref="D3DImagePresenter"/>); a <see cref="PtsFramePacer"/> slaves
    /// video presentation to the audio master clock for lip-sync. FFME is no
    /// longer involved.
    ///
    /// <para>The session owns the <see cref="D3DImagePresenter"/> (it needs the
    /// window handle) and hands it to the controller via
    /// <see cref="AttachVideoPresenter"/>. RTSP media is routed in through the
    /// RTSPClient's external audio + video consumers.</para>
    /// </summary>
    internal sealed class ExternalSyncMediaController : IMediaController, IDisposable {

        private readonly Logger _log;
        private LibAvAudioDecoder _decoder;
        private NAudioMasterRenderer _renderer;

        // Manual audio-sync trim (ms) from config — added to the wire A/V
        // offset so the user can nudge lip-sync for downstream HDMI/AVR delay.
        public int AudioSyncOffsetMs { get; }

        // Video jitter-buffer depth (ms) from config — feeds the pacer's
        // pre-roll / max-buffer to absorb bursty RTSP delivery.
        private readonly int _videoJitterBufferMs;

        private bool _playRequested = true;
        private bool _isOpen;
        private bool _paused;   // true between PauseAsync and the next PlayAsync (server RTSP-paused)
        private volatile bool _disposed;

        // ----- Source-level pause/resume PTS continuity -----
        // WMPNss's RTP timestamp is a transmission (Send-Time) clock that keeps
        // advancing THROUGH an RTSP PAUSE, so on resume both streams' wire PTS
        // jump forward by ~the wall time we were paused. Left untouched, that jump
        // looks exactly like missing content: the audio renderer's WritePcm gap
        // fill injects ~pauseDuration of silence and the video pacer holds waiting
        // for the master clock to traverse it — freezing playback for the pause
        // duration (observed: ~4s stall ~1s after resume). We cancel the jump at
        // the SOURCE: carry a cumulative shift (ms) and subtract it from every
        // post-resume wire PTS, in BOTH streams equally so A/V stays locked, so the
        // downstream sync machinery (gap fill, pacer, master clock) never sees the
        // discontinuity. Applied at the wire-arrival handlers (OnAudioMau /
        // OnVideoMau) — retained pre-pause MAUs already passed those before the
        // pause, so only post-resume packets are shifted. Reset to 0 on any
        // re-baseline (seek / trick-play exit) and on new media, where a fresh
        // timeline + re-latched anchors make a carried shift both meaningless and
        // (for video, whose rtpTs it subtracts from) a potential underflow if the
        // new position is earlier than the accumulated shift. 0 until the first
        // resume. Written by the control thread (Pause/PlayAsync), read on the
        // RTSP worker thread (On*Mau) — hence Interlocked.
        private readonly System.Diagnostics.Stopwatch _resumeShiftClock =
            System.Diagnostics.Stopwatch.StartNew();
        private long _pauseStartMs = -1;   // _resumeShiftClock ms at PauseAsync; -1 = not paused
        private long _resumePtsShiftMs;    // cumulative ms subtracted from post-resume wire PTS


        // Smoothed master clock. The raw audio-position clock (min bytes
        // played/written) JUMPS when delivery is bursty (live TV swings ~57-164%
        // of real-time), and the slaved video pacer whipsaws to track it →
        // "video starting and stopping". SmoothedMasterMs advances at wall-clock
        // real-time, never past the raw available-content position (so a genuine
        // underrun still stalls it) and never backwards, with a bounded catch-up
        // — turning the jumpy raw clock into a steady one. No-op for smooth
        // (recorded-TV) delivery where raw already tracks real-time.
        private readonly object _smoothLock = new object();
        private readonly System.Diagnostics.Stopwatch _smoothWall = System.Diagnostics.Stopwatch.StartNew();
        private double _smoothMasterMs = -1;
        private long _smoothLastWallMs;
        private const int MaxClockLagMs = 1000;
        // Above-real-time catch-up rate used to reconverge the smoothed clock to
        // raw when it has fallen behind (see SmoothedMasterMs). Without this the
        // smoother has NO way to close a gap — it only advances at real-time — so
        // after the startup preroll burst raced raw ahead it parked a full
        // MaxClockLagMs behind for the entire session, pacing all video ~1s off
        // the true audio clock even on perfectly smooth recorded delivery. Capped
        // at the same ≤15% momentary video-speed nudge the offset slew uses
        // (PtsFramePacer.OffsetSlewMsPerSec), so a sustained live-TV over-delivery
        // burst still can't be fully chased (smoother falls back toward the floor,
        // preserving the original jitter rejection) while smooth delivery
        // reconverges to raw — a true no-op, as originally intended.
        private const int MaxClockCatchUpMsPerSec = 150;

        private SoftSled.Components.RTSP.RTSPClient _rtsp;
        private long _lastBandwidthBps = -1;
        private bool _lastOptimisedPreroll;
        private double _lastRequestedRate = 1.0;

        // Video pipeline (libav + presenter, audio-slaved). The presenter is
        // created and owned by the session (either the GPU D3DImagePresenter or
        // the software WriteableBitmapPresenter — see IVideoPresenter); the
        // decoder + pacer are owned here.
        private IVideoPresenter _presenter;
        private LibAvVideoPushDecoder _videoDecoder;
        private PtsFramePacer _pacer;
        private readonly object _videoGate = new object();

        // [av-timing] diagnostic: 1 Hz snapshot correlating the audio master
        // clock (and its underlying played/written byte positions vs real
        // wall-clock) against the video content the pacer has released and the
        // present-layer backlog. Purpose: surface the residual A/V skew that the
        // pacer's own drift accounting cannot see — the master→audible-audio and
        // release→on-screen latencies that leave video visibly ahead of audio
        // even when [pacer] drift ≈ 0. Diagnostic-only; never affects the clock.
        private System.Threading.Timer _avTimingTimer;
        private int _avTimingTick;

        // First audio + video MAU wire PTS (ms). Their difference is the wire
        // A/V offset the pacer needs. Each is converted from the stream's RTP
        // timestamp using that stream's RTP clock (90 kHz for wm-MPA/MPV,
        // 1 kHz for x-wmf-pf)
        private long _firstAudioMauWirePtsMs = -1;
        private long _firstVideoMauWirePtsMs = -1;
        private int _audioClockHz = 90000;
        private int _videoClockHz = 90000;

        // Raw first-MAU RTP timestamps (per stream) for the RTCP-SR cross-stream
        // offset, plus a latch so we stop recomputing once both SRs have
        // anchored and the offset is finalised.
        private long _firstAudioMauRtpRaw = -1;
        private long _firstVideoMauRtpRaw = -1;
        private bool _syncFinalized;
        // CONTENT-clock reference per stream: the B57/NPT content-ms of the first
        // (post-gate) MAU that carried one, PAIRED with that same MAU's wire ms.
        // The pair lets UpdateSyncOffset re-express the content time at ANY other
        // wire position (content and wire clocks advance 1:1 in ms within a
        // stream): contentAt(x) = RefContentMs + (x − RefWireMs). This is what
        // fixes the arrived-vs-decoded mismatch — the video sync origin is the
        // first DECODED frame (pacer pts0), which on decode-skip files is LATER
        // than the first arrived MAU the content value was read from. Latched
        // here (gated, per position) rather than read from RTSPClient's latch so
        // the pairing is exact and seek re-latching follows the anchor gate.
        private long _audContentRefMs = -1;      // content-ms of the audio reference MAU
        private long _audContentRefWireMs = -1;  // that MAU's wire pts (ms)
        private long _vidContentRefMs = -1;      // content-ms of the video reference MAU
        private long _vidContentRefWireMs = -1;  // that MAU's wire pts (ms)
        // After a seek, gate (re-)anchoring until the post-seek RTP-Info arrives.
        // _anchorMinRtpInfoGen = the RTSPClient.RtpInfoGeneration we must reach
        // before a MAU may anchor (0 = no gate, e.g. initial play). Without this,
        // a pre-seek in-flight MAU re-anchors ~9ms after the seek using the OLD
        // RTP-Info → wrong offset → A/V out of sync after a scrub.
        private long _anchorMinRtpInfoGen;
        private int  _seekGateTick;
        private const int SeekGateTimeoutMs = 3000; // fallback if RTP-Info never advances
        // No genuine A/V startup skew exceeds a few seconds; beyond this the
        // RTP-Info cross-stream offset is treated as bogus (Live TV npt=now).
        private const int MaxPlausibleOffsetMs = 5000;
        // The B57/NPT CONTENT clock is authoritative (verified shared presentation
        // timeline), so a large offset there is a legitimate long-GOP video I-frame
        // lead-in (e.g. 6.2s), NOT garbage — use a far higher bound so it isn't
        // wrongly clamped to 0 (which desyncs by seconds). Still bounded so a truly
        // absurd value can't make the pacer buffer unbounded decoded frames.
        private const int MaxPlausibleContentOffsetMs = 15000;
        private readonly System.Diagnostics.Stopwatch _srWaitClock = System.Diagnostics.Stopwatch.StartNew();
        private long _lastSrWaitLogMs = -100000;

        private TaskCompletionSource<bool> _openTcs =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        public ExternalSyncMediaController(Logger log) : this(log, 0, 250, false) { }

        public ExternalSyncMediaController(Logger log, int audioSyncOffsetMs)
            : this(log, audioSyncOffsetMs, 250, false) { }

        public ExternalSyncMediaController(Logger log, int audioSyncOffsetMs, int videoJitterBufferMs)
            : this(log, audioSyncOffsetMs, videoJitterBufferMs, false) { }

        public ExternalSyncMediaController(Logger log, int audioSyncOffsetMs, int videoJitterBufferMs,
                                           bool useContentReleaseMode) {
            _log = log;
            AudioSyncOffsetMs = audioSyncOffsetMs;
            _liveTrimMs = audioSyncOffsetMs;   // live-nudgeable starting point
            _videoJitterBufferMs = videoJitterBufferMs > 0 ? videoJitterBufferMs : 250;
            _useContentRelease = useContentReleaseMode;
            _log?.LogInfo($"[ext-sync] controller constructed (audioSyncOffset={audioSyncOffsetMs}ms, " +
                          $"videoJitterBuffer={_videoJitterBufferMs}ms, " +
                          $"contentRelease={_useContentRelease})");
            // Refactor step 1/2: surface the pure offset-policy self-test (fixture
            // status) once at startup. Diagnostic only — proves the module loads
            // and shows which fixtures still need ground truth.
            try { _log?.LogInfo("[av-policy] " + AvSyncPolicy.SelfTest().Replace("\n", " | ")); } catch { }
            _audContentDiag.Attach(log);
            _vidContentDiag.Attach(log);
            _audioLeadIn = new AudioLeadInFilter(AcceptAudioMau, m => _log?.LogInfo(m));
        }

        /// <summary>Bind the session-owned video presenter (GPU or software).
        /// Must be called before video starts (the session does this right after
        /// construction).</summary>
        public void AttachVideoPresenter(IVideoPresenter presenter) {
            _presenter = presenter;
        }

        // ============================================================
        //  RTSPClient hookup
        // ============================================================

        public void AttachRtspClient(SoftSled.Components.RTSP.RTSPClient client) {
            if (ReferenceEquals(_rtsp, client)) return;
            if (_rtsp != null) {
                _rtsp.Disconnected      -= OnRtspDisconnected;
                _rtsp.PtsError          -= OnRtspPtsError;
                _rtsp.UnrecoverableSkew -= OnRtspUnrecoverableSkew;
                _rtsp.EndOfStream       -= OnRtspEndOfStream;
                try { _rtsp.SetExternalAudioConsumer(null, null); } catch { }
                try { _rtsp.SetExternalVideoConsumer(null, null); } catch { }
                // Tear the decode pipeline down on every detach so the NEXT media rebuilds decoders for its own codec.
                ResetPipelineForNewMedia();
            }
            _rtsp = client;
            if (_rtsp != null) {
                _rtsp.Disconnected      += OnRtspDisconnected;
                _rtsp.PtsError          += OnRtspPtsError;
                _rtsp.UnrecoverableSkew += OnRtspUnrecoverableSkew;
                _rtsp.EndOfStream       += OnRtspEndOfStream;
                // NOTE: we deliberately do NOT subscribe CorrespondenceOffsetReady.
                // The Xbox reference capture proved the cross-stream RTP-Info offset
                // is rock-constant (video−audio = 3385 across the whole session), so
                // the Correspondence estimator's growing value was a least-squares
                // extrapolation ARTIFACT. Chasing it slewed the pacer and drained
                // the jitter buffer (judder). Sync is now locked to the stable
                // RTP-Info anchor (UpdateSyncOffset) + the user trim. The estimator
                // still runs in RTSPClient for diagnostics; we just ignore it.
                try {
                    _rtsp.SetExternalAudioConsumer(OnAudioCodecCommitted, OnAudioMau);
                } catch (Exception ex) {
                    _log?.LogError($"[ext-sync] SetExternalAudioConsumer threw: {ex.Message}");
                }
                try {
                    _rtsp.SetExternalVideoConsumer(OnVideoCodecCommitted, OnVideoMau);
                } catch (Exception ex) {
                    _log?.LogError($"[ext-sync] SetExternalVideoConsumer threw: {ex.Message}");
                }
            }
        }

        // ============================================================
        //  Audio
        // ============================================================

        // What the running audio decoder was opened with, so a commit that changes
        // nothing that matters (e.g. MP2 mono ↔ stereo) leaves it alone.
        private string _audioDecoderKey;

        /// <summary>The wire format is known, or has changed mid-stream (a live TV
        /// channel change). Runs on the audio receive thread before that format's
        /// first data. The renderer is kept across a change: it is the master
        /// clock and the playback position.</summary>
        private void OnAudioCodecCommitted(ExternalAudioFormat fmt) {
            if (fmt == null) {
                _log?.LogError("[ext-sync] OnAudioCodecCommitted called with null fmt");
                return;
            }
            string key = AudioDecoderKey(fmt);
            if (_decoder != null) {
                if (key == _audioDecoderKey) return;
                _log?.LogInfo($"[ext-sync] audio format changed mid-stream → {fmt}; replacing decoder");
                var old = _decoder;
                _decoder = null;
                old.OnFormatReady -= OnDecoderFormatReady;
                old.OnPcm         -= OnDecodedPcm;   // its closing flush must not reach the renderer
                try { old.Dispose(); } catch { }
            }
            _audioDecoderKey = key;
            AVCodecID codecId;
            string wc = (fmt.WireCodec ?? "").ToUpperInvariant();
            // x-wmf-pf audio uses a 1 kHz RTP wire clock; WMA uses its rtpmap
            // clock (wma/1000/2 → 1 kHz too); wm-MPA / AC-3 use 90 kHz. This
            // must match the divisor used in OnAudioMau so the wire A/V offset
            // is computed in real milliseconds.
            // The SDP says so directly (AC3 is 48 kHz); the rule is the fallback.
            _audioClockHz = fmt.ClockHz > 0 ? fmt.ClockHz
                          : (wc == "X-WMF-PF" || wc == "WMA") ? 1000 : 90000;
            switch (wc) {
                case "MPA":
                case "VND.MS.WM-MPA":
                    codecId = (fmt.MpegLayer == 1 || fmt.MpegLayer == 2)
                        ? AVCodecID.AV_CODEC_ID_MP2 : AVCodecID.AV_CODEC_ID_MP3;
                    break;
                case "VND.MS.WM-AC3":
                    codecId = AVCodecID.AV_CODEC_ID_AC3;
                    break;
                case "WMA":
                    // Windows Media Audio. profile=1 / version=STD is the
                    // standard WMA (WMAV2); the SDP config= blob carries the
                    // codec-private extradata libav needs, and block_align /
                    // bit_rate / sample_rate / channels come from the fmtp.
                    codecId = AVCodecID.AV_CODEC_ID_WMAV2;
                    break;
                case "X-WMF-PF":
                    switch (fmt.BitsPerSampleHint) {
                        case 8:  codecId = AVCodecID.AV_CODEC_ID_PCM_U8; break;
                        case 16: codecId = fmt.PcmBigEndian
                                          ? AVCodecID.AV_CODEC_ID_PCM_S16BE
                                          : AVCodecID.AV_CODEC_ID_PCM_S16LE; break;
                        case 24: codecId = fmt.PcmBigEndian
                                          ? AVCodecID.AV_CODEC_ID_PCM_S24BE
                                          : AVCodecID.AV_CODEC_ID_PCM_S24LE; break;
                        case 32: codecId = fmt.PcmBigEndian
                                          ? AVCodecID.AV_CODEC_ID_PCM_S32BE
                                          : AVCodecID.AV_CODEC_ID_PCM_S32LE; break;
                        default:
                            codecId = AVCodecID.AV_CODEC_ID_PCM_S16LE;
                            _log?.LogError($"[ext-sync] X-WMF-PF audio has no bitspersample hint " +
                                           $"({fmt}); defaulting to PCM_S16LE");
                            break;
                    }
                    break;
                case "L16":
                    codecId = AVCodecID.AV_CODEC_ID_PCM_S16BE;
                    break;
                default:
                    _log?.LogError($"[ext-sync] unsupported wire codec '{fmt.WireCodec}' — " +
                                   $"audio will not play.");
                    return;
            }
            try {
                int hintRate = 0, hintChannels = 0;
                bool isPcm = wc == "X-WMF-PF" || wc == "L16";
                bool isWma = wc == "WMA";
                if (isPcm) {
                    hintRate = fmt.SampleRateHint > 0 ? fmt.SampleRateHint : 48000;
                    hintChannels = fmt.ChannelsHint > 0 ? fmt.ChannelsHint : 2;
                }
                if (isWma) {
                    // WMA cannot probe rate/channels from the bitstream alone —
                    // they MUST be set on the codec context before open, along
                    // with block_align + the config= extradata. Pull them from
                    // the SDP fmtp (samplerate=44100, blocksize=5945, etc).
                    hintRate = fmt.SampleRateHint > 0 ? fmt.SampleRateHint : 44100;
                    hintChannels = fmt.ChannelsHint > 0 ? fmt.ChannelsHint : 2;
                    _decoder = new LibAvAudioDecoder(codecId, _log, hintRate, hintChannels,
                                                     fmt.BlockAlign, fmt.BitRate, fmt.ExtraData);
                } else {
                    _decoder = new LibAvAudioDecoder(codecId, _log, hintRate, hintChannels);
                }
                _decoder.OnFormatReady += OnDecoderFormatReady;
                _decoder.OnPcm         += OnDecodedPcm;
                // Backpressure: decode at the device's drain rate, not WMPNss's
                // ~121% audio flood. Reads the field at call time, so it safely
                // returns 0 (no backpressure) until the renderer is constructed.
                _decoder.PcmBufferedMsProvider = () => _renderer?.BufferedMs ?? 0;
                _decoder.Start();
                if (_paused || Math.Abs(_lastRequestedRate - 1.0) >= 0.0001) _decoder.Pause();
                _log?.LogInfo($"[ext-sync] audio decoder started: codec={codecId} ({fmt})" +
                              (isPcm ? $" PCM hints: rate={hintRate}Hz ch={hintChannels}" : ""));
            } catch (Exception ex) {
                _log?.LogError($"[ext-sync] decoder init failed: {ex.Message}");
                try { MediaFailed?.Invoke(ex); } catch { }
            }
        }

        private static string AudioDecoderKey(ExternalAudioFormat f) {
            string wc = (f.WireCodec ?? "").ToUpperInvariant();
            // Framed codecs carry rate/channels in the data; raw PCM and WMA don't.
            bool selfDescribing = wc == "VND.MS.WM-MPA" || wc == "MPA" || wc == "VND.MS.WM-AC3";
            return selfDescribing
                ? $"{wc}/{(f.MpegLayer == 3 ? 3 : f.MpegLayer > 0 ? 2 : 0)}/{f.ClockHz}"
                : $"{wc}/{f.ClockHz}/{f.SampleRateHint}/{f.ChannelsHint}/{f.BitsPerSampleHint}/" +
                  $"{f.PcmBigEndian}/{f.BlockAlign}/{f.BitRate}";
        }

        /// <summary>True once it's safe to anchor on incoming MAUs. After a seek
        /// this stays false until the post-seek RTP-Info has been parsed (so we
        /// discard pre-seek in-flight MAUs), with a timeout fallback so we never
        /// stall forever if the server doesn't re-send RTP-Info.</summary>
        /// <summary>Shut the anchor gate for an upcoming position change, so no
        /// MAU or decoded frame can latch a sync anchor until this position's own
        /// RTP-Info has been parsed.
        ///
        /// <para>MUST be called BEFORE the PLAY/SetRate that performs the change:
        /// the request is synchronous and parsing its response already bumps
        /// <see cref="SoftSled.Components.RTSP.RTSPClient.RtpInfoGeneration"/>, so
        /// arming afterwards would demand generation+1 — a value that never
        /// arrives — leaving the gate shut until the timeout fallback and throwing
        /// away seconds of audio in the meantime.</para></summary>
        private void ArmAnchorGate() {
            // Every caller is a position change, which is when the server may
            // send one leftover audio MAU (see AudioLeadInFilter).
            _audioLeadIn.Arm();
            Interlocked.Exchange(ref _anchorMinRtpInfoGen, (_rtsp?.RtpInfoGeneration ?? 0) + 1);
            _seekGateTick = Environment.TickCount;
        }

        private bool AnchorGateOpen() {
            long min = Interlocked.Read(ref _anchorMinRtpInfoGen);
            if (min <= 0) return true;                                  // no seek gate (initial play)
            if ((_rtsp?.RtpInfoGeneration ?? long.MaxValue) >= min) return true; // post-seek RTP-Info arrived
            if (unchecked(Environment.TickCount - _seekGateTick) > SeekGateTimeoutMs) return true; // fallback
            return false;
        }

        private void OnAudioMau(byte[] data, uint rtpTs, long contentMs) {
            NotePacketArrived();
            if (_decoder == null) return;
            // Content-clock survey BEFORE the anchor gate, so gated (discarded)
            // MAUs are surveyed too — whether the content clock keeps running
            // through a gate closure is exactly what we need to know.
            _audContentDiag.Sample(contentMs, (long)rtpTs * 1000L / _audioClockHz);
            // Discard pre-seek in-flight MAUs until the post-seek RTP-Info lands.
            if (Interlocked.Read(ref _firstAudioMauRtpRaw) < 0 && !AnchorGateOpen()) return;
            // Straight through to AcceptAudioMau except just after a seek.
            _audioLeadIn.Push(data, rtpTs, contentMs);
        }

        private readonly AudioLeadInFilter _audioLeadIn;

        private void AcceptAudioMau(byte[] data, uint rtpTs, long contentMs) {
            var decoder = _decoder;
            if (decoder == null) return;
            CheckForStreamRestart(ref _lastAudioContentMs, contentMs, "sound");
            long ptsMs = (long)rtpTs * 1000L / _audioClockHz;
            // Cancel any accumulated pause/resume Send-Time jump so this MAU lands
            // on the continuous timeline (see _resumePtsShiftMs). Applied before
            // every downstream use — content ref, anchor, and the decoder submit —
            // so they all agree. 0 (no-op) until the first resume.
            ptsMs -= Interlocked.Read(ref _resumePtsShiftMs);
            // Latch the content-clock reference (content-ms paired with THIS
            // MAU's wire ms) from the first post-gate MAU carrying one. Wire ms
            // is written first so a reader that sees content ≥ 0 sees both.
            if (contentMs >= 0 && Interlocked.Read(ref _audContentRefMs) < 0) {
                Interlocked.Exchange(ref _audContentRefWireMs, ptsMs);
                Interlocked.Exchange(ref _audContentRefMs, contentMs);
            }
            if (Interlocked.CompareExchange(ref _firstAudioMauWirePtsMs, ptsMs, -1L) == -1L) {
                Interlocked.Exchange(ref _firstAudioMauRtpRaw, rtpTs);
                _log?.LogDebug($"[ext-sync-anchor] first audio MAU rtpTs={rtpTs} ({ptsMs}ms, clk={_audioClockHz})");
                UpdateSyncOffset();
            }
            // Stage B: carry the raw content time (unshifted — the content clock
            // doesn't jump on pause/seek, so it needs no _resumePtsShiftMs) so the
            // renderer can run its gap tracker + clock in content units.
            decoder.SubmitPacket(data, ptsMs, CurrentEpoch, contentMs);
        }

        // ----- Live TV channel changes -----
        // WMC never announces a channel change: the old channel stops, then ~3.5s
        // later the new one starts in the same session with the content clock
        // carrying on, jumped forward by the gap. Left alone, the renderer filled
        // that gap with silence AFTER having already sat silent through it, so the
        // new channel's picture was held back ~5s (log 20261220-125614).
        private const int StreamRestartJumpMs = 1000;
        private const int AudioDryMs = 100;
        private long _lastAudioContentMs = -1;   // newest content received per stream;
        private long _lastVideoContentMs = -1;   // -1 = no reference
        private readonly object _restartGate = new object();
        private int _lastRestartTick;
        // Old-channel video the server sends after the new channel's audio has
        // started: dropped up to this content time. -1 = off.
        private long _dropVideoUpToMs = -1;

        /// <summary>Start afresh if a stream has jumped AND we had already run out
        /// of sound. With audio still buffered it is an ordinary gap in a
        /// recording, which the renderer's silence fill handles. Called on each
        /// stream's receive thread; whichever restarts first does the work and the
        /// other then has no reference to jump from.</summary>
        private void CheckForStreamRestart(ref long lastContentMs, long contentMs, string what) {
            if (contentMs < 0) return;
            long last = Interlocked.Exchange(ref lastContentMs, contentMs);
            if (last < 0) return;
            long jump = contentMs - last;
            if (Math.Abs(jump) < StreamRestartJumpMs) return;
            lock (_restartGate) {
                var r = _renderer;
                if (r == null || r.IsHeld || r.BufferedMs >= AudioDryMs) return;
                if (_paused || Math.Abs(_lastRequestedRate - 1.0) >= 0.0001) return;
                if (_lastRestartTick != 0 && unchecked(Environment.TickCount - _lastRestartTick) < 500) return;
                _lastRestartTick = Environment.TickCount;

                _log?.LogInfo($"[ext-sync] stream restarted ({what} jumped {jump}ms after the sound ran dry) — " +
                              "channel change or long dropout; starting afresh");
                // Sound first: old-channel pictures may still be on their way.
                // Picture first: this IS the new picture, so there is nothing to drop.
                bool pictureFirst = what == "picture";
                long oldVideoEnd = pictureFirst ? -1L : Interlocked.Read(ref _lastVideoContentMs);
                ReBaselineSync("stream restart", expectRtpInfo: false);
                if (oldVideoEnd >= 0) Interlocked.Exchange(ref _dropVideoUpToMs, oldVideoEnd + 500);
                Interlocked.Exchange(ref lastContentMs, contentMs);
                r.RestartPreroll();
                // A new decoder rather than a flush: old-channel frames may be
                // midway through the old one.
                lock (_videoGate) {
                    if (_videoDecoder != null) ReplaceVideoDecoder(_videoCodecId, _videoClockHz);
                }
            }
        }

        // ----- Black between channels -----
        // With nothing arriving and nothing left to hear, show black instead of
        // freezing on the old channel. Off while paused, in FF/RW, after the end
        // of a recording, and after a seek until its data arrives (a seek empties
        // the buffers on purpose).
        private const int BlackAfterIdleMs = 1000;
        // An empty buffer isn't silence yet: the sound card is still playing its
        // last ~100ms, and the last old frames go with it. Going black before that
        // let one of them reappear on top.
        private const int BlackAfterDryMs = 300;
        private int _dryPolls;
        private const int BlackPollMs = 100;
        private System.Threading.Timer _blackTimer;
        private int _lastPacketTick;
        private volatile bool _awaitingData;
        private volatile bool _blackShown;
        private volatile bool _endOfStream;

        private void NotePacketArrived() {
            _lastPacketTick = Environment.TickCount;
            _awaitingData = false;
            _blackShown = false;
        }

        private void ExpectNewData() {
            _awaitingData = true;
            CancelPendingEnd();
            _endOfStream = false;
        }

        private void CheckForBlack() {
            if (_blackShown || _awaitingData || _endOfStream || _paused || !_playRequested || !_isOpen) return;
            if (Math.Abs(_lastRequestedRate - 1.0) >= 0.0001) return;
            var r = _renderer;
            if (r == null || _videoDecoder == null || r.IsHeld || r.BufferedMs > 0) { _dryPolls = 0; return; }
            if (++_dryPolls * BlackPollMs <= BlackAfterDryMs) return;
            int idle = unchecked(Environment.TickCount - _lastPacketTick);
            if (idle < BlackAfterIdleMs) return;
            _blackShown = true;
            _log?.LogInfo($"[ext-sync] no data for {idle}ms and nothing left to play — showing black");
            try { _presenter?.Blank(); } catch { }
        }

        private void OnDecoderFormatReady() {
            if (_renderer != null) {
                // Decoder replaced mid-stream; the renderer carries on.
                _log?.LogInfo("[ext-sync] replacement audio decoder ready");
                return;
            }
            try {
                // Start HELD so the renderer pre-rolls ~1s of audio before
                // playing — the device then starts with a cushion instead of
                // stuttering through the bursty first second of delivery (the
                // startup stutter the user reported on recorded TV / live).
                // The renderer auto-releases at its pre-roll target (or a
                // timeout). Video naturally pre-rolls too: it's slaved to the
                // audio master clock, which stays 0 while audio is held, so the
                // pacer just accumulates frames and releases when audio starts.
                _renderer = new NAudioMasterRenderer(
                    LibAvAudioDecoder.OutSampleRate,
                    LibAvAudioDecoder.OutChannels,
                    LibAvAudioDecoder.OutBitsPerSample,
                    _log,
                    startHeld: true);
                // Feed the RTCP BFR W3 field the renderer's REAL audio buffer
                // occupancy so a drain (server under-delivery) is visible to
                // WMPNss and it speeds up to refill — see ComputeBfrW3Fill.
                try {
                    var r = _renderer;
                    _rtsp?.SetAudioBufferOccupancyProvider(() => r?.BufferedMs ?? 0);
                } catch (Exception ex) {
                    _log?.LogError($"[ext-sync] SetAudioBufferOccupancyProvider failed: {ex.Message}");
                }
                _isOpen = true;
                _log?.LogInfo("[ext-sync] renderer ready, signalling open");
                if (_playRequested) _renderer.Play();
                try { _openTcs.TrySetResult(true); } catch { }
                try { BufferingEnded?.Invoke(); } catch { }
            } catch (Exception ex) {
                _log?.LogError($"[ext-sync] renderer init failed: {ex.Message}");
                try { MediaFailed?.Invoke(ex); } catch { }
            }
        }

        private void OnDecodedPcm(byte[] pcm, int len, long ptsMs, long epoch, long contentMs) {
            // Stage B: feed the renderer CONTENT time when the stream carries it
            // (all tested content: 100% coverage). Fall back to the wire pts only
            // for a stream with no content clock, so such a stream stays on one
            // consistent timeline rather than mixing units.
            long timelineMs = contentMs >= 0 ? contentMs : ptsMs;
            _renderer?.WritePcm(pcm, len, timelineMs, epoch);
        }

        /// <summary>Rate-limited view of the audio master clock for video pacing.
        /// Advances at wall-clock real-time but is clamped to the raw
        /// available-content position (so a real underrun stalls it) and is
        /// monotonic. This removes the jump/stutter the raw clock shows under
        /// bursty delivery (which the slaved pacer would otherwise turn into
        /// visible video start/stop), while staying a no-op when raw is already
        /// smooth. Reset (resync to raw) on seek/pause via ResetMasterSmoothing.</summary>
        private long SmoothedMasterMs() {
            long raw = _renderer?.GetMediaTimeMs() ?? 0L;
            lock (_smoothLock) {
                long wallNow = _smoothWall.ElapsedMilliseconds;
                if (_smoothMasterMs < 0) {
                    _smoothMasterMs = raw; _smoothLastWallMs = wallNow; return raw;
                }
                long dt = wallNow - _smoothLastWallMs;
                if (dt < 0) dt = 0;
                _smoothLastWallMs = wallNow;
                double adv = _smoothMasterMs + dt;     // advance at real-time
                // Reconverge toward raw when behind, at a bounded (≤15%) rate.
                // This is the fix for the "parked a full second behind" bug: the
                // old code had no above-real-time term, so once the startup burst
                // opened a gap it never closed. Bounded so a live-TV over-delivery
                // swing still can't be fully chased (falls back toward the floor
                // below), but smooth recorded delivery converges to raw.
                double lag = raw - adv;
                if (lag > 0) {
                    double catchUp = dt * (MaxClockCatchUpMsPerSec / 1000.0);
                    if (catchUp > lag) catchUp = lag;  // converge exactly, don't overshoot
                    adv += catchUp;
                }
                if (adv > raw) adv = raw;              // never past available content (stall on underrun)
                if (raw - adv > MaxClockLagMs) adv = raw - MaxClockLagMs; // hard safety floor (kept)
                if (adv < _smoothMasterMs) adv = _smoothMasterMs;         // monotonic
                _smoothMasterMs = adv;
                return (long)adv;
            }
        }

        private void ResetMasterSmoothing() {
            lock (_smoothLock) { _smoothMasterMs = -1; _smoothContentMs = -1; }
        }

        // ----- Stage C: smoothed AUDIBLE CONTENT clock -----
        // The content-mode counterpart of SmoothedMasterMs. Same jitter-rejection
        // algorithm, but the raw source is the renderer's AudibleContentMs (the
        // master position expressed on the shared B57/NPT timeline) instead of the
        // 0-relative byte clock. The pacer releases video against this in content
        // mode. Reset alongside the master smoother (ResetMasterSmoothing), and it
        // re-seeds to raw on the first call after a reset — so a seek's content
        // jump (which AudibleContentMs shows once WritePcm re-establishes the
        // reference) is adopted, not fought by the monotonic clamp.
        private double _smoothContentMs = -1;
        private long _smoothContentLastWallMs;
        private long SmoothedAudibleContentMs() {
            long raw = _renderer?.AudibleContentMs ?? long.MinValue;
            if (raw == long.MinValue) return long.MinValue;   // reference not established yet
            lock (_smoothLock) {
                long wallNow = _smoothWall.ElapsedMilliseconds;
                if (_smoothContentMs < 0) {
                    _smoothContentMs = raw; _smoothContentLastWallMs = wallNow; return raw;
                }
                long dt = wallNow - _smoothContentLastWallMs;
                if (dt < 0) dt = 0;
                _smoothContentLastWallMs = wallNow;
                double adv = _smoothContentMs + dt;                 // advance at real-time
                double lag = raw - adv;
                if (lag > 0) {
                    double catchUp = dt * (MaxClockCatchUpMsPerSec / 1000.0);
                    if (catchUp > lag) catchUp = lag;
                    adv += catchUp;
                }
                if (adv > raw) adv = raw;                            // never past available content
                if (raw - adv > MaxClockLagMs) adv = raw - MaxClockLagMs;
                if (adv < _smoothContentMs) adv = _smoothContentMs;  // monotonic within a segment
                _smoothContentMs = adv;
                return (long)adv;
            }
        }

        /// <summary>Current smoothed-clock value WITHOUT advancing it (diagnostic
        /// only — the real advance happens in <see cref="SmoothedMasterMs"/>).
        /// The [av-timing] snapshot logs this next to raw so the smoother's
        /// convergence (or lag) is visible directly.</summary>
        private long SmoothedMasterPeekMs() {
            lock (_smoothLock) { return _smoothMasterMs < 0 ? 0 : (long)_smoothMasterMs; }
        }

        // ============================================================
        //  Video
        // ============================================================

        private void OnVideoCodecCommitted(string wireCodec) {
            lock (_videoGate) {
                if (_videoDecoder != null) {
                    // Known already, or changed mid-stream (a channel change).
                    AVCodecID newId = MapWireCodec(wireCodec);
                    int newHz = MapClockHz(wireCodec);
                    if (newId == _videoCodecId && newHz == _videoClockHz) return;
                    _log?.LogInfo($"[ext-sync] video format changed mid-stream → {wireCodec} ({newId}); replacing decoder");
                    ReplaceVideoDecoder(newId, newHz);
                    return;
                }
                if (_presenter == null) {
                    _log?.LogError("[ext-sync] video committed but no presenter attached — " +
                                   "video will not render.");
                    return;
                }
                AVCodecID id = MapWireCodec(wireCodec);
                int clockHz = MapClockHz(wireCodec);
                _videoClockHz = clockHz;
                _videoCodecId = id;
                // Codec trim starts at 0. With the B57 content clock (the normal
                // case) no per-codec residual exists — the honest master clock +
                // timestamp-faithful audio feed made every recording sync at the
                // content offset alone. UpdateSyncOffset only sets a codec trim
                // on the H.264 RTP-Info FALLBACK path (no content clock), where
                // it carries the derived vPad selection.
                _videoIsH264 = (id == AVCodecID.AV_CODEC_ID_H264);
                Interlocked.Exchange(ref _videoCodecTrimMs, 0L);

                _pacer = new PtsFramePacer(
                    (ptr, stride, w, h) => _presenter?.SubmitFrame(ptr, stride, w, h),
                    prerollMs: _videoJitterBufferMs, _log);
                // Slave video presentation to the audio device clock.
                _pacer.SetMasterClock(SmoothedMasterMs);
                // Stage B2: give the pacer the video stream's content drift so it
                // can express each frame on the shared content timeline.
                _pacer.SetVideoContentDrift(() => _vidContentDiag.CurrentDriftMs);
                // Stage C: in content-release mode, video is released against the
                // audible CONTENT clock + trim, NOT the derived offset. The offset
                // computation still runs (it sizes the jitter buffer via
                // SetSyncOffsetMs → SizeBufferForOffset: |offset| = the video-lead
                // the buffer must hold), but the pacer ignores it for timing.
                if (_useContentRelease) {
                    _pacer.SetContentReleaseMode(true);
                    _pacer.SetContentClock(SmoothedAudibleContentMs);
                    _pacer.SetContentTrimMs(Interlocked.Read(ref _liveTrimMs));
                    _log?.LogInfo("[ext-sync] CONTENT release mode ENABLED — video paced to audible content time");
                }
                // Feed the video RTCP BFR W3 the pacer's REAL buffered span so
                // WMPNss sees the jitter buffer draining and speeds up to refill
                // — without this, video delivery settles ~3% under real-time and
                // the buffer slowly starves mid-playback (mirrors the audio fix).
                try {
                    // Report TOTAL video buffering = pacer's decoded-frame span +
                    // the decoder's undecoded backlog (held by backpressure). If we
                    // reported only the pacer span, the backlog would be invisible
                    // to WMPNss → it floods a post-seek burst, the backlog balloons,
                    // then it over-corrects and stalls (delivery oscillates → the
                    // video freezes and A/V drifts). Fields read at call time so the
                    // decoder (created just below) is picked up once it exists.
                    _rtsp?.SetVideoBufferOccupancyProvider(
                        () => (_pacer?.BufferedMs ?? 0) + (_videoDecoder?.InputQueuedMs ?? 0));
                } catch (Exception ex) {
                    _log?.LogError($"[ext-sync] SetVideoBufferOccupancyProvider failed: {ex.Message}");
                }
                UpdateSyncOffset();
                StartAvTimingDiag();

                if (!StartVideoDecoder(id, clockHz)) {
                    try { _pacer?.Dispose(); } catch { }
                    _pacer = null;
                    return;
                }
                _log?.LogInfo($"[ext-sync] video decoder started: wireCodec={wireCodec} " +
                              $"→ {id} clockHz={clockHz}");
            }
        }

        private AVCodecID _videoCodecId;
        private volatile LibAvVideoPushDecoder _retiredVideoDecoder;

        /// <summary>Swap the video decoder mid-stream. The pacer and presenter
        /// carry on. Hold <see cref="_videoGate"/>.</summary>
        private void ReplaceVideoDecoder(AVCodecID id, int clockHz) {
            var old = _videoDecoder;
            _retiredVideoDecoder = old;   // its closing flush must not reach the pacer
            _videoDecoder = null;
            try { old?.Dispose(); } catch { }
            _videoCodecId = id;
            _videoClockHz = clockHz;
            _videoIsH264 = (id == AVCodecID.AV_CODEC_ID_H264);
            if (StartVideoDecoder(id, clockHz) && _paused) _videoDecoder?.Pause();
        }

        /// <summary>Create, wire up and start the video decoder. Hold
        /// <see cref="_videoGate"/>.</summary>
        private bool StartVideoDecoder(AVCodecID id, int clockHz) {
                var d = new LibAvVideoPushDecoder(id, clockHz, _log);
                // Backpressure: decode at the pacer's (audio-slaved) drain rate,
                // not H.264's bursty ~100fps delivery. The threshold tracks the
                // pacer's BackpressureTargetMs, which is always below its drop cap.
                d.ShouldBackpressure = () => {
                    var p = _pacer;
                    return p != null && p.BufferedMs >= p.BackpressureTargetMs;
                };
                d.OnVideoInputChanged += (w, h, arW, arH, fpsN, fpsD) => {
                    _log?.LogInfo($"[ext-sync] video input {w}x{h} aspect {arW}:{arH} fps {fpsN}/{fpsD}");
                    try { VideoInputChanged?.Invoke(w, h, arW, arH, fpsN, fpsD); }
                    catch (Exception ex) { _log?.LogError($"[ext-sync] VideoInputChanged threw: {ex.Message}"); }
                };
                d.OnFrame += (ptr, stride, w, h, ptsMs, colorspace, range, driftMs) => {
                    if (ReferenceEquals(_retiredVideoDecoder, d)) return;
                    // Capture the VIDEO sync origin from the first DECODED frame,
                    // NOT the first ARRIVED MAU (that was done in OnVideoMau). The
                    // pacer anchors pts0 on the first decoded frame; post-seek the
                    // first arrived MAU is usually a non-decodable P/B frame, so the
                    // decoder skips ~1s to the next I-frame. Computing the offset
                    // from the arrived MAU (an earlier, different origin than pts0)
                    // made it erratic (-2465/-873/+4066) and raced the video.
                    // Anchoring the offset to the SAME frame keeps them consistent.
                    if (Interlocked.Read(ref _firstVideoMauRtpRaw) < 0) {
                        // Post-seek, until the anchor gate opens (new RTP-Info has
                        // arrived) frames are STALE pre-seek frames still draining
                        // the decode pipeline. DROP them — do NOT submit to the
                        // pacer, or it anchors pts0 on a stale frame that differs
                        // from the offset origin (seen on a rapid drag-seek:
                        // pts0=109039 vs origin=101458 → 7.6s desync). Dropping
                        // makes the pacer's first frame == the offset origin.
                        if (!AnchorGateOpen()) return;
                        if (Interlocked.CompareExchange(ref _firstVideoMauWirePtsMs, ptsMs, -1L) == -1L) {
                            long rtp = ptsMs * _videoClockHz / 1000L;
                            Interlocked.Exchange(ref _firstVideoMauRtpRaw, rtp);
                            _log?.LogDebug($"[ext-sync-anchor] first DECODED video frame ptsMs={ptsMs} " +
                                           $"(rtp≈{rtp}, clk={_videoClockHz})");
                            if (!_syncFinalized) UpdateSyncOffset();
                        }
                    }
                    // CONTENT mode: submit the frame's CONTENT time (wire pts +
                    // the drift measured when its data ARRIVED), baked in per-frame.
                    // The current drift is wrong here: after a pause it already
                    // belongs to the new data, while seconds of older video are
                    // still being decoded. That dated them early by the length of
                    // the pause, so they were dropped and the picture froze.
                    // OFFSET mode submits the raw wire pts, as before.
                    long tsForPacer = ptsMs;
                    if (_useContentRelease) {
                        if (driftMs == long.MinValue) return;   // drift not measured yet (startup) — drop this frame
                        tsForPacer = ptsMs + driftMs;
                    }
                    _pacer?.Submit(ptr, stride, w, h, tsForPacer, colorspace, range);
                };
                try {
                    d.Start();
                    _videoDecoder = d;
                    return true;
                } catch (Exception ex) {
                    _log?.LogError($"[ext-sync] video decoder start failed: {ex.Message}");
                    return false;
                }
        }

        private void OnVideoMau(byte[] data, uint rtpTs, long contentMs) {
            // Discard pre-seek in-flight MAUs until the post-seek RTP-Info lands.
            // NOTE: the video sync origin (_firstVideoMauRtpRaw / WirePtsMs) is now
            // captured in the decoder's OnFrame handler (first DECODED frame =
            // the pacer's pts0 anchor), NOT here — the first ARRIVED MAU is often
            // a non-decodable P/B frame that the decoder skips, so anchoring the
            // offset here used a different origin than the pacer and skewed sync.
            // Content-clock survey BEFORE the gate — see OnAudioMau.
            NotePacketArrived();
            bool gated = Interlocked.Read(ref _firstVideoMauRtpRaw) < 0 && !AnchorGateOpen();
            if (contentMs >= 0) {
                long dropTo = Interlocked.Read(ref _dropVideoUpToMs);
                if (dropTo >= 0) {
                    if (contentMs <= dropTo) return;   // tail of the old channel
                    Interlocked.CompareExchange(ref _dropVideoUpToMs, -1L, dropTo);
                }
                // Not while gated: a leftover from before a skip would become the
                // reference, and the skip's own first picture would then look like
                // a channel change (log 20261221-030217, 03:07:51).
                if (!gated) CheckForStreamRestart(ref _lastVideoContentMs, contentMs, "picture");
            }
            _vidContentDiag.Sample(contentMs, (long)rtpTs * 1000L / _videoClockHz);
            if (gated) return;
            if (Math.Abs(_lastRequestedRate - 1.0) >= 0.0001) NoteTrickPicture((long)rtpTs * 1000L / _videoClockHz);
            long driftMs = _vidContentDiag.CurrentDriftMs;   // this data's own: just sampled
            // Cancel any accumulated pause/resume Send-Time jump (see
            // _resumePtsShiftMs) at the source. The decoder derives PTS from the
            // raw rtpTs, so we shift rtpTs itself — converting the ms shift into
            // this stream's RTP clock units — and every downstream use (content
            // ref, diagnostic, decoder submit → OnFrame → pacer) then sees the
            // continuous timeline. 0 (no-op) until the first resume. Mid-stream
            // rtpTs values are far larger than the shift, so no unsigned
            // underflow; a re-baseline/new-media zeroes the shift before any
            // earlier-position stream could make it underflow.
            // OFFSET mode cancels the pause-induced Send-Time jump at the source
            // so the wire-based pacer + gap-fill stay continuous. CONTENT mode must
            // NOT: the content clock doesn't jump across a pause, and the survey
            // tracks the real wire step (as a drift step), so cancelling it here
            // would drop frameContent by the whole pause duration → video races
            // forward while audio is fine (log 20260726-211912: a 15.7s pause →
            // −15725ms shift → rel/s spiked to 150 for seconds).
            long vShiftMs = _useContentRelease ? 0 : Interlocked.Read(ref _resumePtsShiftMs);
            if (vShiftMs > 0 && _videoClockHz > 0)
                rtpTs = (uint)((long)rtpTs - vShiftMs * _videoClockHz / 1000L);
            // Latch the content-clock reference from the first post-gate MAU
            // carrying one (paired with this MAU's wire ms). UpdateSyncOffset
            // re-expresses it at the first DECODED frame's wire pts, which
            // corrects the content offset on decode-skip lead-ins.
            if (contentMs >= 0 && Interlocked.Read(ref _vidContentRefMs) < 0) {
                Interlocked.Exchange(ref _vidContentRefWireMs, (long)rtpTs * 1000L / _videoClockHz);
                Interlocked.Exchange(ref _vidContentRefMs, contentMs);
            }
            // DIAGNOSTIC (temporary): log the first video MAUs' arriving rtpTs so we
            // can tell whether a late first DECODED frame (seen: 12096ms while the
            // play point was 530ms → offset clamped to 0 → seconds out) is a
            // DELIVERY gap (arriving rtpTs jumps) or a DECODE skip (arriving rtpTs
            // contiguous from the play point but no decodable frame until later).
            int n = Interlocked.Increment(ref _videoMauDiagCount);
            if (n <= 20) {
                long ms = (long)rtpTs * 1000L / _videoClockHz;
                _log?.LogDebug($"[ext-sync-diag] video MAU #{n} rtpTs={rtpTs} ({ms}ms) len={data?.Length ?? 0}");
            }
            _videoDecoder?.SubmitPacket(data, rtpTs, driftMs);
        }
        private int _videoMauDiagCount;

        // ---- Content-clock survey (B57/NPT viability study) -------------------
        // Establishes whether the shared file-global content clock is solid
        // enough to DRIVE playback directly (releasing video against the audible
        // audio content time), which would remove the derived cross-stream offset
        // — and with it the whole re-derive-on-discontinuity machinery that
        // mishandled WMC's unattended mid-stream reposition.
        //
        // Today only the FIRST content-carrying MAU per position is ever read, so
        // nothing proves the steady-state case. The three things that decide it:
        //   1. COVERAGE — is contentMs on every MAU of both streams, or sparse?
        //      A sparse clock needs a hold-last + interpolate fallback.
        //   2. CONTINUITY — does it advance monotonically and 1:1 with real time,
        //      including across a dropout/reposition (where the wire Send-Time
        //      clock demonstrably jumps: +7075ms in log 20260725-193615)?
        //   3. CROSS-STREAM AGREEMENT — do audio and video content clocks stay on
        //      one timeline, or drift apart over a long session?
        // Drift (content − wire) is the headline number: constant drift means the
        // two clocks advance together and the content clock is trustworthy; a
        // STEP in drift is exactly a Send-Time discontinuity that the content
        // clock rode through correctly (the behaviour we're betting on).
        private readonly ContentClockDiag _audContentDiag = new ContentClockDiag("audio");
        private readonly ContentClockDiag _vidContentDiag = new ContentClockDiag("video");

        private sealed class ContentClockDiag {
            private readonly string _name;
            private readonly object _gate = new object();
            private Logger _log;
            private long _seen, _withContent, _absent, _backwards, _driftSteps;
            private long _lastContent = long.MinValue, _lastWire = long.MinValue;
            private long _winContentAdv, _winWireAdv, _winSeen, _winWithContent;
            private long _lastDrift = long.MinValue;
            private int  _lastLogTick;
            private int  _detail, _absentLogged, _stepLogged;
            private const int DetailSamples = 8;     // full dump of the opening MAUs
            private const int LogEveryMs    = 5000;

            public ContentClockDiag(string name) { _name = name; }
            public void Attach(Logger log) { lock (_gate) { _log = log; } }

            /// <summary>STAGE A: current (content − wire) for this stream, or
            /// long.MinValue before the first content-carrying MAU. Measured
            /// constant within a position and stepping only at genuine
            /// discontinuities, so it converts a wire ms to content ms:
            /// <c>contentMs = wireMs + CurrentDriftMs</c>. This is the shadow
            /// stand-in for Stage B's per-MAU plumbing — it needs no changes to
            /// the decode path, so Stage A stays behaviour-free.</summary>
            public long CurrentDriftMs { get { lock (_gate) { return _lastDrift; } } }

            /// <summary>STAGE A: most recent content time seen on the wire for
            /// this stream (long.MinValue until the first sample).</summary>
            public long LastContentMs { get { lock (_gate) { return _lastContent; } } }

            /// <summary>Reset the run-state (not the totals) — call on a position
            /// change so a legitimate reposition isn't counted as a fault.</summary>
            public void MarkDiscontinuity(string reason) {
                lock (_gate) {
                    _lastContent = long.MinValue; _lastWire = long.MinValue;
                    _lastDrift = long.MinValue;
                    _log?.LogInfo($"[content-clock] {_name}: discontinuity expected ({reason}) — run-state reset");
                }
            }

            public void Sample(long contentMs, long wireMs) {
                Logger log;
                string line = null;
                lock (_gate) {
                    log = _log;
                    _seen++; _winSeen++;
                    if (contentMs < 0) {
                        _absent++;
                        // A coverage hole is the single most important negative
                        // result: it means the clock cannot carry playback alone.
                        if (log != null && _absentLogged < 20) {
                            _absentLogged++;
                            log.LogInfo($"[content-clock] {_name}: MAU WITHOUT contentMs at wire={wireMs}ms " +
                                        $"(#{_absent} of {_seen} seen) — clock is NOT per-MAU here");
                        }
                        return;
                    }
                    _withContent++; _winWithContent++;

                    long drift = contentMs - wireMs;
                    if (_lastContent != long.MinValue) {
                        long dC = contentMs - _lastContent;
                        long dW = wireMs - _lastWire;
                        _winContentAdv += dC; _winWireAdv += dW;
                        if (dC < 0) _backwards++;
                        // A drift step = content and wire clocks diverged, i.e. the
                        // wire jumped but content did not (or vice versa).
                        if (_lastDrift != long.MinValue && Math.Abs(drift - _lastDrift) > 100) {
                            _driftSteps++;
                            if (log != null && _stepLogged < 40) {
                                _stepLogged++;
                                log.LogInfo($"[content-clock] {_name}: DRIFT STEP {_lastDrift}→{drift}ms " +
                                            $"(Δ{drift - _lastDrift}ms) at content={contentMs} wire={wireMs} " +
                                            $"[contentΔ={dC} wireΔ={dW}] — wire/content clocks diverged here");
                            }
                        }
                    }
                    _lastContent = contentMs; _lastWire = wireMs; _lastDrift = drift;

                    if (_detail < DetailSamples && log != null) {
                        _detail++;
                        line = $"[content-clock] {_name}: sample #{_detail} content={contentMs}ms " +
                               $"wire={wireMs}ms drift={drift}ms";
                    } else {
                        int now = Environment.TickCount;
                        if (_lastLogTick == 0) _lastLogTick = now;
                        else if (unchecked(now - _lastLogTick) >= LogEveryMs && log != null) {
                            int win = unchecked(now - _lastLogTick);
                            _lastLogTick = now;
                            double cov = _winSeen > 0 ? _winWithContent * 100.0 / _winSeen : 0;
                            // contentAdv/realTime ≈ 1.00 proves the clock runs at
                            // real time; contentAdv vs wireAdv proves the two agree.
                            line = $"[content-clock] {_name}: maus={_winSeen} withContent={_winWithContent} " +
                                   $"({cov:F1}%) contentAdv={_winContentAdv}ms wireAdv={_winWireAdv}ms " +
                                   $"over {win}ms (content/real={(win > 0 ? _winContentAdv / (double)win : 0):F3}) " +
                                   $"content={contentMs} drift={drift}ms | totals: seen={_seen} " +
                                   $"withContent={_withContent} absent={_absent} backwards={_backwards} " +
                                   $"driftSteps={_driftSteps}";
                            _winSeen = _winWithContent = 0; _winContentAdv = _winWireAdv = 0;
                        }
                    }
                }
                if (line != null) log?.LogInfo(line);
            }
        }

        // A/V offset via the RTCP Sender Report NTP↔RTP mapping — the canonical
        // cross-stream sync. Each stream's SR ties its RTP clock to absolute
        // NTP wall time, so we can compute the true wall-time gap between the
        // first audio sample (at the play point) and the first video frame
        // (delivered earlier as prior-IDR padding) = how much video to skip.
        // This is epoch-free and server-semantics-free, unlike the earlier
        // first-MAU-PTS-difference (independent epochs → x-wmf-pf raced ahead)
        // and RTP-Info-rtptime (WMPNss reports the first-packet ts, not the
        // play point → no padding skipped → video lagged). Retried per video
        // MAU until both SRs anchor (a few seconds in), then latched.
        private void UpdateSyncOffset() {
            long aRaw = Interlocked.Read(ref _firstAudioMauRtpRaw);
            long vRaw = Interlocked.Read(ref _firstVideoMauRtpRaw);
            if (aRaw < 0 || vRaw < 0) return;
            // NOTE (2026-07-06): a codec-split "MPEG-2 = direct first-MAU diff"
            // path was tried (32nd fix) on the premise that MPEG-2 audio/video
            // share one RTP epoch. Disproven by log softsled-20260706-202311: the
            // first MAUs were 2920ms apart (A0=589,V0=3509) but the play points
            // only ~249ms apart (aInfo=48938,vInfo=26517) — the 2920ms is almost
            // all ASYMMETRIC LEAD-IN PADDING (WMC skips a variable number of
            // lead-in MAUs), NOT content skew. So the raw first-MAU diff is
            // corrupted; the RTP-Info play-point method (below) correctly gave
            // -282ms. RTP-Info is the right method for BOTH codecs — reverted.

            // WMPNss doesn't send RTCP Sender Reports, so the cross-stream
            // offset comes from the PLAY response's RTP-Info (each stream's
            // play-point RTP timestamp) — epoch-free and available immediately.
            if (_rtsp != null && _rtsp.TryGetRtpInfoAvOffsetMs((uint)aRaw, (uint)vRaw, out long offsetMs, out long videoPadMs)) {
                long rtpInfoCandidate = offsetMs;   // raw RTP-Info value, pre content-clock/clamp (candidate logging)

                // PREFERRED: the B57532D6 / NPT file-global CONTENT clock. Both streams'
                // content times are on the shared ASF presentation timeline (not the
                // per-stream Send-Time RTP epoch), so their difference is the true,
                // epoch-free cross-stream offset — no vPad doubling, no direct-vs-
                // rtpinfo selection, no per-session drift. When available it REPLACES the
                // RTP-Info method entirely; the codec trim drops to just the residual.
                //
                // Each stream's content time is re-expressed AT ITS SYNC ORIGIN using
                // the latched (content, wire-ms) reference pair — content and wire
                // clocks advance 1:1 in ms within a stream. For video the origin is
                // the first DECODED frame (the pacer's pts0), which on decode-skip
                // lead-ins is LATER than the arrived MAU the content value came from;
                // using the arrived MAU's content directly mis-aligned the offset by
                // the skipped span (same arrived-vs-decoded class as the old RTP
                // anchor bug). For audio origin == reference MAU, so the delta is 0.
                long aRefC = Interlocked.Read(ref _audContentRefMs);
                long vRefC = Interlocked.Read(ref _vidContentRefMs);
                long a0ms  = Interlocked.Read(ref _firstAudioMauWirePtsMs);
                long v0ms  = Interlocked.Read(ref _firstVideoMauWirePtsMs);
                bool haveContent = aRefC >= 0 && vRefC >= 0 && a0ms >= 0 && v0ms >= 0;
                if (haveContent) {
                    long aContentMs = aRefC + (a0ms - Interlocked.Read(ref _audContentRefWireMs));
                    long vSkipMs    = v0ms - Interlocked.Read(ref _vidContentRefWireMs);
                    long vContentMs = vRefC + vSkipMs;
                    long contentOffset = aContentMs - vContentMs;
                    _log?.LogInfo($"[ext-sync] CONTENT offset (B57/NPT) = {contentOffset}ms " +
                                  $"(audioContent={aContentMs}ms videoContent={vContentMs}ms" +
                                  (vSkipMs != 0 ? $" [decode-skip corrected +{vSkipMs}ms]" : "") +
                                  $"; rtpinfo was {rtpInfoCandidate}ms; Δ={contentOffset - rtpInfoCandidate}ms)");
                    offsetMs = contentOffset;
                    // Content clock in use → no codec trim (clears any value a
                    // prior fallback-path recompute may have set).
                    Interlocked.Exchange(ref _videoCodecTrimMs, 0L);
                }

                // FALLBACK (no content clock from the server): the RTP-Info method.
                // H.264 derives the codec trim = video first-I-frame lead-in pad (vPad),
                // picking min-magnitude of {direct, 2·vPad}. MPEG-2 keeps codec trim 0.
                if (!haveContent && _videoIsH264) {
                    // H.264 cross-stream offset selection. Two candidates:
                    //   • 2·vPad = rtpinfo + vPad (RTP-Info play-point method,
                    //     doubled — right when the A/V RTP epochs are independent).
                    //   • direct = A0 − V0 (first-MAU diff — right when the epochs
                    //     are comparable, in which case it comes out SMALL; when
                    //     they're independent it blows up huge = obviously garbage).
                    // Rule (validated on 3 precisely-tuned files: Play2 direct 3ms,
                    // File2 2·vPad 280ms, Play7 2·vPad 28ms): take whichever has the
                    // SMALLER magnitude — direct when it's plausibly small, else the
                    // RTP-Info fallback. Derivable, no B-frame/fps dependence, no
                    // manual trim. codecTrim carries (chosen − rtpinfo) so the base
                    // (_baseOffsetMs=rtpinfo) + codecTrim lands on the chosen value.
                    long twoVpad = offsetMs + videoPadMs;
                    var dcand = AvSyncPolicy.ComputeDirect(aRaw, _audioClockHz, vRaw, _videoClockHz);
                    long chosen; string src;
                    if (dcand.Valid && Math.Abs(dcand.OffsetMs) < Math.Abs(twoVpad)) {
                        chosen = dcand.OffsetMs; src = "direct";
                    } else {
                        chosen = twoVpad; src = "2·vPad";
                    }
                    Interlocked.Exchange(ref _videoCodecTrimMs, chosen - offsetMs);
                    _log?.LogInfo($"[ext-sync] H.264 offset select: direct={(dcand.Valid ? dcand.OffsetMs.ToString() : "n/a")} " +
                                  $"2·vPad={twoVpad} → chose {src}={chosen}ms " +
                                  $"(codecTrim {chosen - offsetMs})");
                }
                // Refactor step 2: compute + log ALL offset candidates side-by-side
                // via the pure AvSyncPolicy, and cross-check the legacy selection.
                // DIAGNOSTIC ONLY — the applied offset below is unchanged
                // (behaviour-preserving). This yields the direct-vs-rtpinfo-vs-corr
                // data the discriminator needs, per file.
                var cand = new AvSyncPolicy.Candidates(
                    AvSyncPolicy.ComputeDirect(aRaw, _audioClockHz, vRaw, _videoClockHz),
                    new AvSyncPolicy.Candidate(true, rtpInfoCandidate, "rtpinfo"),
                    (_rtsp != null && _rtsp.TryGetCorrespondenceOffsetMs(out long corrMs))
                        ? new AvSyncPolicy.Candidate(true, corrMs, "correspondence")
                        : AvSyncPolicy.Candidate.None);
                var legacy = AvSyncPolicy.ChooseLegacy(cand);
                _log?.LogInfo($"[av-candidates] {cand} | legacy→{legacy.Source}={legacy.OffsetMs}ms" +
                              (legacy.Clamped ? " (clamped)" : "") +
                              $" (audioRtp={aRaw} videoRtp={vRaw} aClk={_audioClockHz} vClk={_videoClockHz})");

                // Sanity gate: no real A/V startup skew exceeds a few seconds.
                // A larger value means the RTP-Info / first-MAU relationship
                // didn't follow the prior-IDR-padding model — e.g. Live TV
                // (npt=now), where the audio RTP-Info play point can sit tens
                // of seconds from the first delivered audio MAU and inflates
                // the offset. In that case the streams' first MAUs actually
                // arrive together (the live edge), so 0 is the right answer.
                int plausibleBound = haveContent ? MaxPlausibleContentOffsetMs : MaxPlausibleOffsetMs;
                if (Math.Abs(offsetMs) > plausibleBound) {
                    _log?.LogInfo($"[ext-sync] {(haveContent ? "content" : "RTP-Info")} offset {offsetMs}ms implausible " +
                                  $"(>{plausibleBound}ms) — falling back to 0 (streams assumed to start together)");
                    offsetMs = 0;
                    // Offset rejected → drop any fallback-path codec trim too.
                    Interlocked.Exchange(ref _videoCodecTrimMs, 0L);
                }
                Interlocked.Exchange(ref _baseOffsetMs, offsetMs);
                long offset = offsetMs + EffectiveTrimMs();
                _pacer?.SetSyncOffsetMs(offset);
                _syncFinalized = true;
                _log?.LogInfo($"[ext-sync] A/V offset = {offsetMs}ms + trim {Interlocked.Read(ref _liveTrimMs)}ms" +
                              (Interlocked.Read(ref _videoCodecTrimMs) != 0 ? $" + codecTrim {Interlocked.Read(ref _videoCodecTrimMs)}ms" : "") +
                              $" → {offset}ms (audioRtp={aRaw} videoRtp={vRaw})");
            } else {
                long now = _srWaitClock.ElapsedMilliseconds;
                if (now - _lastSrWaitLogMs >= 2000) {
                    _lastSrWaitLogMs = now;
                    _log?.LogInfo($"[ext-sync] waiting for RTP-Info (aRtp={aRaw} vRtp={vRaw})");
                }
            }
        }

        // Live A/V trim: the computed cross-stream offset (_baseOffsetMs)
        // aligns the streams' content time, but a residual remains that
        // software can't measure — only the eye can. _liveTrimMs is added on
        // top and can be nudged during playback (Ctrl+]/Ctrl+[) to dial that
        // residual out in real time. Seeded from config's AudioSyncOffsetMs
        // (the user's persistent baseline, e.g. display/AVR latency) in the
        // ctor AND re-seeded to it on every new media — the residual proved
        // per-file, so nudges are per-media tuning and must not carry over.
        private long _baseOffsetMs;
        private long _liveTrimMs;

        // Codec-derived offset correction, used ONLY on the H.264 RTP-Info
        // FALLBACK path (server without the B57 content clock): carries the
        // min-magnitude {direct, 2·vPad} selection as (chosen − rtpinfo) so
        // base + trim lands on the chosen value. 0 whenever the content clock
        // is in use (the normal case — no per-codec residual exists there; the
        // old H264ExtraSyncOffsetMs config constant was a workaround for
        // master-clock corruption, removed once the clock was fixed).
        // Combined with the user's _liveTrimMs wherever the pacer offset is set.
        private long _videoCodecTrimMs;
        private bool _videoIsH264;   // set at codec commit; gates the derived-vPad H.264 offset
        private readonly bool _useContentRelease;   // Stage C: release video on content time, not offset
        private long EffectiveTrimMs() =>
            Interlocked.Read(ref _liveTrimMs) + Interlocked.Read(ref _videoCodecTrimMs);

        /// <summary>Current user A/V trim in ms (positive = video earlier /
        /// less lag). Persist this back to config so it survives the session.</summary>
        public int CurrentAudioSyncTrimMs => (int)Interlocked.Read(ref _liveTrimMs);

        /// <summary>Adjust the A/V sync trim live and re-apply it to the pacer
        /// immediately. Positive deltas advance video (reduce video-lags-audio);
        /// negative delay it. Returns the new total trim (ms).</summary>
        public int NudgeAudioSyncTrim(int deltaMs) {
            long trim = Interlocked.Add(ref _liveTrimMs, deltaMs);
            long offset = Interlocked.Read(ref _baseOffsetMs) + trim + Interlocked.Read(ref _videoCodecTrimMs);
            _pacer?.SetSyncOffsetMs(offset);
            // Content mode: the trim is applied directly (the base offset is not
            // used for timing there), so push it separately.
            if (_useContentRelease) _pacer?.SetContentTrimMs(trim);
            _log?.LogInfo($"[ext-sync] A/V trim nudged {(deltaMs >= 0 ? "+" : "")}{deltaMs}ms " +
                          $"→ trim {trim}ms (base {Interlocked.Read(ref _baseOffsetMs)}ms → offset {offset}ms)");
            return (int)trim;
        }

        private static AVCodecID MapWireCodec(string wireCodec) {
            switch ((wireCodec ?? "").ToUpperInvariant()) {
                case "VND.MS.WM-MPV": return AVCodecID.AV_CODEC_ID_MPEG2VIDEO;
                case "H264":
                case "X-WMF-PF":      return AVCodecID.AV_CODEC_ID_H264;
                default:              return AVCodecID.AV_CODEC_ID_H264;
            }
        }

        private static int MapClockHz(string wireCodec) {
            switch ((wireCodec ?? "").ToUpperInvariant()) {
                case "VND.MS.WM-MPV": return 90000;
                case "X-WMF-PF":      return 1000;
                default:              return 90000;
            }
        }

        // ============================================================
        //  IMediaController surface
        // ============================================================

        public TimeSpan Position {
            get {
                if (_renderer == null) return TimeSpan.Zero;
                return TimeSpan.FromMilliseconds(_renderer.GetMediaTimeMs());
            }
        }

        public TimeSpan? Duration => _rtsp?.MusicDuration;

        public void WaitUntilDescribed(int timeoutMs) => _rtsp?.WaitUntilDescribed(timeoutMs);

        public TimeSpan SeekedAt => TimeSpan.FromMilliseconds(_renderer?.ContentAtClearMs ?? 0L);

        public bool IsOpen => _isOpen && _renderer != null;

        /// <summary>True while RTSP-paused (between PauseAsync and the next PlayAsync).</summary>
        public bool IsPaused => _paused;

        public Task WaitUntilOpenAsync(int timeoutMs) {
            if (IsOpen) return Task.CompletedTask;
            var tcs = _openTcs;
            if (timeoutMs < 0) return tcs.Task;
            if (timeoutMs == 0) return Task.CompletedTask;
            return Task.WhenAny(tcs.Task, Task.Delay(timeoutMs));
        }

        public Task PlayAsync() {
            _playRequested = true;
            bool resuming = _paused;

            // Un-pause the LOCAL pipeline so the decoders + pacer are live again,
            // and resume the audio device from its RETAINED buffer (instant).
            lock (_videoGate) {
                _videoDecoder?.Resume();
                _pacer?.SetPaused(false);
            }
            // The AVCTRL Start handler calls SetRateAsync THEN PlayAsync, so a FF/RW
            // Start lands here right after SetRateAsync silenced audio for trick
            // play — do NOT resume audio while in trick play (rate ≠ 1×), or it
            // plays out the reservoir for several seconds. WMC stops sending audio
            // during trick play; the return-to-1× Start (via SetRateAsync) resumes.
            bool trickPlay = Math.Abs(_lastRequestedRate - 1.0) >= 0.0001;
            if (!trickPlay) {
                _decoder?.Resume();
                _renderer?.Play();
            }

            if (resuming && _pausedAfterEnd && _endPending) {
                // The server had already sent everything: nothing to ask it for.
                _paused = false;
                _pausedAfterEnd = false;
                Interlocked.Exchange(ref _pauseStartMs, -1L);
                ResetMasterSmoothing();
                _log?.LogInfo("[ext-sync] resume from pause — server already finished, playing out the rest");
            } else if (resuming) {
                _paused = false;
                _pausedAfterEnd = false;
                // Resume EXACTLY like the reference Xbox extender: a bare PLAY
                // with NO Range (and "Scale: 1.000", which RTSPClient now always
                // sends). WMPNss resumes at the pause point and CONTINUES the same
                // RTP timeline — so the retained audio buffer + video queue + sync
                // anchors stay valid. No Range, no re-baseline, no buffer flush,
                // no position bookkeeping. (The earlier +30s jump was purely from
                // omitting Scale on the resume PLAY.)
                // RTSPClient.Pause() armed _resumeNextPlay so this PLAY hits the
                // wire even though (startMs,rate) match the pre-pause values.
                ResetMasterSmoothing();   // re-seed the smoothed clock across the pause gap
                // Cancel the Send-Time pause jump at the source: grow the shared
                // PTS shift by how long we were paused, BEFORE sending the PLAY
                // (so it's in place before any post-resume MAU can arrive). The
                // wire jump ≈ this wall duration; the sub-GapFillMinMs (60ms)
                // residual is ignored by the gap tracker, so no silence is
                // injected and the pacer sees a continuous timeline.
                long pauseStart = Interlocked.Exchange(ref _pauseStartMs, -1L);
                if (pauseStart >= 0) {
                    long pausedMs = _resumeShiftClock.ElapsedMilliseconds - pauseStart;
                    if (pausedMs > 0) {
                        long total = Interlocked.Add(ref _resumePtsShiftMs, pausedMs);
                        _log?.LogInfo($"[ext-sync] resume PTS shift += {pausedMs}ms (cumulative {total}ms) — cancelling Send-Time pause gap at source");
                    }
                }
                ExpectNewData();
                try { _rtsp?.Play(-1L, _lastRequestedRate); }
                catch (Exception ex) { _log?.LogError($"[ext-sync] resume PLAY failed: {ex.Message}"); }
                _log?.LogInfo("[ext-sync] resume from pause — bare PLAY (Scale, no Range); timeline continues, buffers kept");
            }
            return Task.CompletedTask;
        }

        public Task PauseAsync() {
            _playRequested = false;
            _paused = true;
            // Timestamp the pause so the resume can measure how long the
            // Send-Time clock advanced and cancel that jump (see _resumePtsShiftMs).
            Interlocked.Exchange(ref _pauseStartMs, _resumeShiftClock.ElapsedMilliseconds);

            // Freeze the LOCAL pipeline FIRST, retaining every buffer so the
            // resume is instant. Pausing the audio device stalls the master
            // clock → the pacer holds the last video frame; explicitly pausing
            // the decoders + pacer stops any further decode/release so the
            // already-decoded PCM (in NAudio's BufferedWaveProvider) and the
            // queued video frames stay intact.
            lock (_videoGate) {
                _videoDecoder?.Pause();
                _pacer?.SetPaused(true);
            }
            _decoder?.Pause();
            _renderer?.Pause();  // master clock stalls → video holds on its last frame

            if (_endPending) {
                _pausedAfterEnd = true;
                _log?.LogInfo("[ext-sync] pause — server already finished, local pipeline frozen");
                return Task.CompletedTask;
            }

            // THEN PAUSE the RTSP server so it stops sending RTP — otherwise it
            // keeps streaming into a now-frozen (non-draining) buffer, which
            // overflows on a long pause, the honest BFR W3 goes full, and the
            // server throttles/stops on its own (messy resume).
            try { _rtsp?.Pause(); }
            catch (Exception ex) { _log?.LogError($"[ext-sync] RTSP PAUSE failed: {ex.Message}"); }
            _log?.LogInfo("[ext-sync] pause — local pipeline frozen (buffers retained), RTSP PAUSE");
            return Task.CompletedTask;
        }

        public Task SeekAsync(TimeSpan position) {
            try {
                // Seeking a PLAYING WMPNss stream: a bare PLAY-with-Range on the
                // live session makes the server ACK (200 OK + new RTP-Info) but
                // then STOP sending RTP — audio/video MAUs cease at the seek and
                // A/V freeze; only a full stop/restart recovers (confirmed in
                // logs: libav-audio stats stop at the seek instant, RTCP w3→0,
                // highest-seq frozen). The standard RTSP seek for a playing
                // stream is PAUSE → PLAY(Range): the PAUSE resets the server's
                // streaming/BFR state so it resumes cleanly from the new point.
                // Pause() arms _resumeNextPlay so the following Play hits the
                // wire even though the Range differs.
                //
                // ONLY pause when the stream is ALREADY playing (a true
                // mid-session seek). A "seek" with StartTime>0 also arrives at
                // OPEN as a resume-from-last-position, BEFORE the stream is
                // established (renderer not ready, _isOpen=false). PAUSE→PLAY
                // there disrupts WMPNss's initial handshake/pacing — observed:
                // audio delivery thrashes 30%↔172%, the min(played,written)
                // master clock stutters, and the video pacer wedges and never
                // recovers. At open/resume there's nothing to pause; just PLAY
                // with the start position (the server seeks on the initial PLAY).
                if (_isOpen) {
                    // Not when the server is ALREADY paused (WMC pauses before
                    // replaying a song from the start): a second PAUSE is
                    // refused with 400, and that refused PAUSE got sent again
                    // just after our PLAY, pausing the server once more and
                    // leaving silence. The earlier PAUSE already armed
                    // RTSPClient's resume flag, so the PLAY below still goes out.
                    // After the end of the stream the server wasn't told of the pause.
                    if (!_paused || _pausedAfterEnd) _rtsp?.Pause();
                    _pausedAfterEnd = false;
                    // Freeze the audio device clock too, so ReBaselineSync's
                    // ClearBuffer captures a CLEAN segment-start (the frozen
                    // playhead). Without this the still-playing device outputs
                    // silence through the seek's brief underrun, drifting the
                    // playhead past the true segment start → the re-anchor
                    // over-catches-up and the seek lands slightly out of sync.
                    // FF already freezes the renderer (trick-play audio stop),
                    // which is why FF is clean and a seek wasn't.
                    try { _renderer?.Pause(); } catch { }
                }
                // Re-baseline BEFORE the PLAY, not after. The PLAY is synchronous
                // (it returns once the response — and its RTP-Info — has been
                // parsed), and parsing RTP-Info BUMPS RtpInfoGeneration. Doing the
                // re-baseline afterwards broke the anchor gate two ways (both seen
                // in log softsled-20260725-193615, seek at 19:39:51):
                //   • the gate was armed at (already-bumped gen)+1, a generation
                //     that never arrives → it stayed shut for the full 3s timeout,
                //     discarding ~3.3s of audio and injecting a 4013ms silence gap;
                //   • the anchors were cleared while the gate was still open (it is
                //     0 = open on the initial play), so a stale PRE-seek decoded
                //     frame latched the video sync origin (ptsMs=231776, the last
                //     pre-seek frame) while the pacer anchored a post-seek pts0
                //     (238851) — a 7s origin mismatch that made the computed offset
                //     10251ms instead of ~0 and desynced playback for good.
                // Re-baselining first arms the gate against the PRE-PLAY generation
                // and purges the pipeline while the gate is still shut, so the gate
                // opens exactly when this seek's RTP-Info lands — with nothing stale
                // left to latch.
                ExpectNewData();
                ReBaselineSync($"seek to {(long)position.TotalMilliseconds}ms");
                _rtsp?.Play(startMs: (long)position.TotalMilliseconds, rate: _lastRequestedRate);
            } catch (Exception ex) { _log?.LogError($"[ext-sync] RTSP seek failed: {ex.Message}"); }

            // Resume the device now that the clean segment-start is captured.
            if (_isOpen && _playRequested) { try { _renderer?.Play(); } catch { } }
            return Task.CompletedTask;
        }

        /// <summary>Re-baseline the A/V sync after a position change (seek, or
        /// returning to 1× from server-side trick play). Both streams restart
        /// from a new position with a NEW RTP-Info and new first-MAU timestamps,
        /// so the prior cross-stream offset no longer applies — keeping it leaves
        /// audio/video out of sync. Clears the sync anchors + finalized flag
        /// (WITHOUT tearing down decoders/renderer — playback continues; same
        /// media so codec/clock stay intact), gates re-anchoring until the new
        /// RTP-Info arrives (discards pre-change in-flight MAUs), resets the
        /// Correspondence estimator, and re-anchors the pacer. The user trim
        /// (_liveTrimMs) persists as the fixed residual.</summary>
        /// <summary>Clear the per-position content-clock reference pairs so the
        /// next position's first MAUs re-latch them. Must accompany every anchor
        /// reset — stale refs would make the recomputed offset reuse the PREVIOUS
        /// position's content times.</summary>
        /// <summary>Tell the content-clock survey that the coming timestamp jump
        /// is a legitimate position change, so it isn't scored as a fault. The
        /// survey still records what the clocks actually do across it — which is
        /// the case we most need evidence for.</summary>
        // ---- Sync epoch ----
        // Incremented on every position change (seek, trick-play exit, new
        // media). Every audio MAU is stamped with the epoch current at SUBMIT
        // time and carries it through the decoder to NAudioMasterRenderer.WritePcm,
        // which drops anything older than the accepted epoch. This is the audio
        // counterpart of the video anchor gate: the decoder's Flush() is async, so
        // without it, pre-seek PCM still in flight arrives AFTER ClearBuffer has
        // re-seeded the gap tracker and re-anchors it on the OLD timeline — the
        // first real post-seek chunk then reads as a multi-second forward gap and
        // is "filled" with silence, permanently delaying audio behind video.
        private long _syncEpoch;
        private long CurrentEpoch => Interlocked.Read(ref _syncEpoch);

        /// <summary>Bump the sync epoch and point the renderer at it. Call at the
        /// START of every position change, before the pipeline is flushed.</summary>
        private long BumpSyncEpoch(string reason) {
            long e = Interlocked.Increment(ref _syncEpoch);
            _log?.LogInfo($"[ext-sync] sync epoch → {e} ({reason})");
            return e;
        }

        private void MarkContentDiscontinuity(string reason) {
            _audContentDiag.MarkDiscontinuity(reason);
            _vidContentDiag.MarkDiscontinuity(reason);
        }

        private void ResetContentRefs() {
            Interlocked.Exchange(ref _audContentRefMs, -1L);
            Interlocked.Exchange(ref _audContentRefWireMs, -1L);
            Interlocked.Exchange(ref _vidContentRefMs, -1L);
            Interlocked.Exchange(ref _vidContentRefWireMs, -1L);
        }

        private void ForgetLastContent() {
            Interlocked.Exchange(ref _lastAudioContentMs, -1L);
            Interlocked.Exchange(ref _lastVideoContentMs, -1L);
            Interlocked.Exchange(ref _dropVideoUpToMs, -1L);
        }

        /// <param name="expectRtpInfo">False when the server restarted the stream by
        /// itself (channel change): there is no PLAY, so no RTP-Info to wait for.</param>
        private void ReBaselineSync(string reason, bool expectRtpInfo = true) {
            // A seek RECOMPUTES the offset (unlike trick-play, which keeps it):
            // each seek lands at a new point with new lead-in, so the offset
            // genuinely differs. Correctness now relies on the video origin being
            // captured from the first DECODED frame (see the decoder OnFrame
            // handler) so it matches the pacer's pts0 anchor — the earlier erratic
            // -2465/-873/+4066 values came from using the first ARRIVED MAU.
            //
            // SHUT THE ANCHOR GATE FIRST — before clearing the anchors below.
            // Clearing them while the gate is still open leaves a window in which
            // a stale pre-seek decoded frame can latch the video sync origin (the
            // decoder emits in bursts while draining its backlog, so the window is
            // hit in practice — see the SeekAsync note). Callers must invoke this
            // BEFORE sending the PLAY so the generation snapshot is the pre-PLAY
            // one and the gate reopens on this position's own RTP-Info.
            BumpSyncEpoch(reason);
            if (expectRtpInfo) ArmAnchorGate();
            else Interlocked.Exchange(ref _anchorMinRtpInfoGen, 0L);
            _syncFinalized = false;
            Interlocked.Exchange(ref _firstAudioMauRtpRaw, -1L);
            Interlocked.Exchange(ref _firstVideoMauRtpRaw, -1L);
            Interlocked.Exchange(ref _firstAudioMauWirePtsMs, -1L);
            Interlocked.Exchange(ref _firstVideoMauWirePtsMs, -1L);
            // A re-baseline establishes a fresh timeline with re-latched anchors,
            // so any accumulated pause/resume shift is both meaningless here and a
            // video-rtpTs underflow hazard if this position is earlier than it —
            // drop it (and any in-progress pause).
            Interlocked.Exchange(ref _resumePtsShiftMs, 0L);
            Interlocked.Exchange(ref _pauseStartMs, -1L);
            ResetContentRefs();   // new position = new content anchors
            ForgetLastContent();
            MarkContentDiscontinuity(reason);
            // The estimator still runs for diagnostics; reset it so its logged
            // fit restarts cleanly at the new position (we don't act on it).
            try { _rtsp?.ResetCorrespondenceEstimator(); } catch { }
            // Drop stale pre-seek audio: the deep coded reservoir (input queue)
            // plus the renderer's PCM backlog would otherwise play the OLD
            // position's audio at the NEW one. Flush both so audio restarts clean.
            // Flush video too so no stale pre-seek frame reaches the pacer and
            // becomes its pts0 anchor (which would skew the recomputed offset).
            try { _decoder?.Flush(); } catch { }
            try { _videoDecoder?.Flush(); } catch { }
            try { _renderer?.ClearBuffer(CurrentEpoch); } catch { }
            // Anchor the re-anchored video to where the new audio segment ACTUALLY
            // starts playing (not the later video-frame-arrival master), so video
            // catches up instead of baking in its decode latency as audio-ahead.
            try { long seg = _renderer?.SegmentStartMasterMs ?? -1L; if (seg >= 0) _pacer?.SetReanchorMasterOverride(seg); } catch { }
            _pacer?.Reanchor();
            ResetMasterSmoothing();
            _log?.LogInfo($"[ext-sync] {reason} — re-baselining A/V sync");
        }

        /// <summary>
        /// Re-anchor the timeline after a trick-play (FF/RW) return to 1×.
        /// Deliberately SEPARATE from <see cref="ReBaselineSync"/> (used by
        /// seek/resume) so the two can evolve independently — in particular the
        /// pending pause/resume rework must not disturb trick-play, and vice
        /// versa.
        ///
        /// <para>Like a seek it re-anchors the pacer, re-arms the anchor gate to
        /// discard the trick-play frame backlog until the new (1×) RTP-Info
        /// arrives, and RECOMPUTES the cross-stream offset. Trick-play exit lands
        /// at a new position whose A/V lead-in differs from the initial play, so
        /// the offset is NOT constant (keeping the old value left audio ~3.4s out
        /// of sync). Recompute is now reliable because the video origin comes from
        /// the first DECODED frame (matching the pacer's pts0 anchor) — the old
        /// "recompute → 0ms, raced the video" failure was that origin mismatch
        /// (first ARRIVED MAU), since fixed. Kept SEPARATE from ReBaselineSync so
        /// the two can still evolve independently.</para>
        /// </summary>
        private void ReanchorAfterTrickPlay() {
            // Epoch + gate first, then clear the anchors — same ordering
            // requirement as ReBaselineSync (see there); the caller invokes this
            // BEFORE the rate-change PLAY so the gate reopens on the new RTP-Info.
            BumpSyncEpoch("trick-play exit → 1×");
            ArmAnchorGate();
            _syncFinalized = false;
            Interlocked.Exchange(ref _firstAudioMauRtpRaw, -1L);
            Interlocked.Exchange(ref _firstVideoMauRtpRaw, -1L);
            Interlocked.Exchange(ref _firstAudioMauWirePtsMs, -1L);
            Interlocked.Exchange(ref _firstVideoMauWirePtsMs, -1L);
            // A re-baseline establishes a fresh timeline with re-latched anchors,
            // so any accumulated pause/resume shift is both meaningless here and a
            // video-rtpTs underflow hazard if this position is earlier than it —
            // drop it (and any in-progress pause).
            Interlocked.Exchange(ref _resumePtsShiftMs, 0L);
            Interlocked.Exchange(ref _pauseStartMs, -1L);
            ResetContentRefs();   // new position = new content anchors
            ForgetLastContent();
            MarkContentDiscontinuity("trick-play exit → 1×");
            try { _rtsp?.ResetCorrespondenceEstimator(); } catch { }
            // Drop the trick-play audio backlog (deep coded queue + PCM buffer)
            // and stale video frames so 1× resumes from the new position without
            // replaying stale audio or anchoring the pacer on a stale frame.
            try { _decoder?.Flush(); } catch { }
            try { _videoDecoder?.Flush(); } catch { }
            try { _renderer?.ClearBuffer(CurrentEpoch); } catch { }
            // Anchor the re-anchored video to where the new audio segment ACTUALLY
            // starts playing (not the later video-frame-arrival master), so video
            // catches up instead of baking in its decode latency as audio-ahead.
            try { long seg = _renderer?.SegmentStartMasterMs ?? -1L; if (seg >= 0) _pacer?.SetReanchorMasterOverride(seg); } catch { }
            _pacer?.Reanchor();
            ResetMasterSmoothing();
            _log?.LogInfo("[ext-sync] trick-play exit → 1× — re-anchored, recomputing offset");
        }

        public Task SetRateAsync(double rate) {
            // NO-OP when the rate isn't actually changing. WMC's AVCTRL handler
            // calls SetRateAsync on EVERY Start for rate-forwarding — including
            // the StartTime=0 at open and every resume/seek Start (all at 1×).
            // Acting on those (sending an RTSP SetRate→PLAY and re-baselining)
            // fires a redundant PLAY during the open handshake / alongside the
            // seek's own PLAY — a double-PLAY that disrupts WMPNss and yields NO
            // playback on resume, plus a spurious re-baseline that arms the
            // anchor gate before anything is streaming. Only a genuine rate
            // CHANGE (entering or exiting trick play) should do anything.
            double prevRate = _lastRequestedRate;
            if (Math.Abs(rate - prevRate) < 0.0001) return Task.CompletedTask;
            _lastRequestedRate = rate;
            bool normal = Math.Abs(rate - 1.0) < 0.0001;
            // Non-1x = server-side trick play: audio drops, so the master clock
            // stalls. Switch the pacer to free-run so the (fast-PTS) video keeps
            // updating; return to audio-slaved at 1x.
            _pacer?.SetFreeRun(!normal);
            TrickRateChanged(prevRate, rate);
            ExpectNewData();
            if (!normal) {
                // Entering trick play: WMC stops sending audio, but our decode
                // reservoir (the deep backpressure queue) still holds buffered
                // audio that would keep playing through the FF/RW. Silence audio
                // NOW — pause the device + hold the decoder. Returning to 1× below
                // resumes them, and ReanchorAfterTrickPlay flushes the stale
                // reservoir + clears the PCM buffer so audio restarts clean.
                try { _renderer?.Pause(); } catch { }
                try { _decoder?.Pause(); } catch { }
                // Drop the undecoded 1x video too, or it would race past on screen
                // before the first FF/RW pictures.
                if (Math.Abs(prevRate - 1.0) < 0.0001) { try { _videoDecoder?.Flush(); } catch { } }
            }
            // Reaching here with normal=true means we were in trick play (prev
            // rate ≠ 1×) and are returning to 1× — that lands at a NEW position
            // with NEW RTP-Info, so re-anchor the timeline and RECOMPUTE the
            // offset (the exit position's A/V lead-in differs from the initial
            // play's, so the old offset no longer applies). Kept on a dedicated
            // path (NOT ReBaselineSync) so it can evolve independently of
            // seek/resume. Entering trick play (rate≠1) needs nothing — the
            // pacer is free-run and ignores the offset.
            //
            // Re-anchor BEFORE SetRate (which sends the PLAY and parses its
            // RTP-Info): arming the gate afterwards would key it to an
            // already-bumped generation and it would never reopen except by
            // timeout — the seek-path bug documented in SeekAsync/ArmAnchorGate.
            if (normal) {
                // Returning to 1×: re-anchor (flushes the stale reservoir + clears
                // the PCM buffer) so the new 1× audio/video streams in fresh.
                ReanchorAfterTrickPlay();
            }
            try { _rtsp?.SetRate(rate); }
            catch (Exception ex) { _log?.LogError($"[ext-sync] RTSP SetRate({rate}) failed: {ex.Message}"); }
            if (normal) {
                // Resume audio decode + playback now the pipeline is clean.
                try { _decoder?.Resume(); } catch { }
                if (_playRequested) { try { _renderer?.Play(); } catch { } }
            }
            return Task.CompletedTask;
        }

        public void SetAvailableBandwidth(long bitsPerSecond) {
            try { _rtsp?.SetBufferInfo(bitsPerSecond, _lastOptimisedPreroll); }
            catch (Exception ex) { _log?.LogError($"[ext-sync] SetBufferInfo (bandwidth) failed: {ex.Message}"); }
            _lastBandwidthBps = bitsPerSecond;
        }

        public void SetOptimisedPreroll(bool optimised) {
            try { _rtsp?.SetBufferInfo(_lastBandwidthBps, optimised); }
            catch (Exception ex) { _log?.LogError($"[ext-sync] SetBufferInfo (preroll) failed: {ex.Message}"); }
            _lastOptimisedPreroll = optimised;
        }

        // ============================================================
        //  Events
        // ============================================================

        /// <summary>Decoded video format known/changed: (width, height,
        /// displayAspectW, displayAspectH, fpsNum, fpsDen). Raised on the
        /// video decode thread. The session forwards it to the Splash
        /// controller, which reports it to WMC (LocalVideoPoolCallback_
        /// OnInputChanged) so WMC places the video in its scene graph.</summary>
        public event Action<int, int, int, int, int, int> VideoInputChanged;

        public event Action BufferingEnded;
        public event Action MediaEnded;
        public event Action<Exception> MediaFailed;
        public event Action<Exception> RtspDisconnected;
        public event Action<PtsErrorInfo> PtsError;
        public event Action<SkewInfo> UnrecoverableSkew;

        private void OnRtspDisconnected(Exception ex) {
            if (_endPending) {
                // Everything has been sent, so losing the connection now costs
                // nothing. Reporting it would cut off what is left to play.
                _log?.LogInfo($"[ext-sync] server gone after the end of the stream ({ex?.Message}) — playing out the rest");
                return;
            }
            try { RtspDisconnected?.Invoke(ex); } catch { }
        }
        private void OnRtspPtsError(PtsErrorInfo info) { try { PtsError?.Invoke(info); } catch { } }
        private void OnRtspUnrecoverableSkew(SkewInfo info) { try { UnrecoverableSkew?.Invoke(info); } catch { } }
        // ----- End of the recording -----
        // The server's end-of-stream event means everything has been SENT, and it
        // sends several seconds ahead. WMC stops playback as soon as it gets
        // END_OF_MEDIA, so MediaEnded waits until what we hold has been played
        // (it used to go out at once, cutting ~3s off a 9s clip).
        private const int EndPollMs = 50;
        private const int EndDryMs = 300;        // the sound card's last ~100ms + margin
        private const int EndIdleMs = 500;       // last packets (UDP) can trail the event (TCP)
        private const int EndStallMs = 5000;     // nothing moving: give up and report the end
        private const int EndMaxVideoTailMs = 10000;
        private readonly object _endGate = new object();
        private System.Threading.Timer _endTimer;
        private volatile bool _endPending;
        private bool _pausedAfterEnd;            // paused without telling the (finished) server
        private bool _endTailAdded;
        private bool _endDrained;
        private bool _endInTrickPlay;
        private long _endTrickLeadMs;
        private int _endEventTick, _endMovedTick, _endDrySinceTick;
        private bool _endDry;
        private long _endLastState;

        // FF/RW pictures are shown as they arrive, and the server sends them ~8%
        // faster than their timestamps say. At 100x that puts them minutes of the
        // show ahead of WMC's own position by the end, so ending on arrival cut
        // the fast-forward short. This measures how far ahead they are.
        private const int TrickJumpMs = 1500;
        private const int TrickMaxLeadMs = 15000;
        private readonly object _trickGate = new object();
        private long _trickLastPtsMs = -1, _trickAdvanceMs;
        private readonly System.Diagnostics.Stopwatch _trickWall = new System.Diagnostics.Stopwatch();

        // WMC starts its own FF clock a little after the first pictures come.
        private const int TrickEndMarginMs = 300;
        private long _trickCarryMs;   // lead from slower speeds, in ms of the show

        private void TrickRateChanged(double from, double to) {
            lock (_trickGate) {
                bool sameWay = Math.Abs(from - 1.0) >= 0.0001 && Math.Abs(to - 1.0) >= 0.0001 && from * to > 0;
                _trickCarryMs = sameWay ? _trickCarryMs + (long)(OwnTrickLeadMs() * Math.Abs(from)) : 0;
                _trickLastPtsMs = -1;
                _trickAdvanceMs = 0;
            }
        }

        private long OwnTrickLeadMs() =>
            _trickLastPtsMs < 0 ? 0 : Math.Max(0, _trickAdvanceMs - _trickWall.ElapsedMilliseconds);

        private void NoteTrickPicture(long ptsMs) {
            lock (_trickGate) {
                long step = ptsMs - _trickLastPtsMs;
                if (_trickLastPtsMs < 0 || step < -TrickJumpMs || step > TrickJumpMs) {
                    // First picture at this speed (or a leftover from the last one).
                    _trickAdvanceMs = 0;
                    _trickWall.Restart();
                } else _trickAdvanceMs += step;
                _trickLastPtsMs = ptsMs;
            }
        }

        private long TrickLeadMs() {
            lock (_trickGate) {
                long carried = (long)(_trickCarryMs / Math.Max(1.0, Math.Abs(_lastRequestedRate)));
                return Math.Min(TrickMaxLeadMs, OwnTrickLeadMs() + carried + TrickEndMarginMs);
            }
        }

        private void OnRtspEndOfStream() {
            lock (_endGate) {
                if (_endOfStream) return;        // already being handled
                _endOfStream = true;
                _endInTrickPlay = Math.Abs(_lastRequestedRate - 1.0) >= 0.0001;
                _endTrickLeadMs = _endInTrickPlay ? TrickLeadMs() : 0;
                _endPending = true;
                _endTailAdded = false;
                _endDrained = false;
                _endDry = false;
                _endLastState = -1;
                _endEventTick = _endMovedTick = Environment.TickCount;
                _endTimer?.Dispose();
                _endTimer = new System.Threading.Timer(
                    _ => { try { CheckForEnd(); } catch (Exception ex) { _log?.LogError($"[ext-sync] end check failed: {ex.Message}"); } },
                    null, EndPollMs, EndPollMs);
            }
            if (_endInTrickPlay)
                _log?.LogInfo($"[ext-sync] server has sent everything at {_lastRequestedRate}x — pictures are {_endTrickLeadMs}ms ahead of time");
            else
                _log?.LogInfo($"[ext-sync] server has sent everything — still to play: sound {_renderer?.BufferedMs ?? 0}ms " +
                              $"+ {_decoder?.QueuedPackets ?? 0} packets, picture {_pacer?.BufferedMs ?? 0}ms " +
                              $"+ {_videoDecoder?.InputQueuedMs ?? 0}ms");
        }

        private void CancelPendingEnd() {
            lock (_endGate) {
                if (_endPending) _log?.LogInfo("[ext-sync] end of stream no longer applies (skip, speed change or stop)");
                _endPending = false;
                _endTimer?.Dispose();
                _endTimer = null;
            }
        }

        private void CheckForEnd() {
            if (!System.Threading.Monitor.TryEnter(_endGate)) return;   // previous check still running
            string why;
            try {
                if (!_endPending) return;
                int now = Environment.TickCount;
                if (_paused || !_playRequested) { _endMovedTick = now; _endDry = false; return; }

                var r = _renderer;
                int soundMs = r?.BufferedMs ?? 0;
                int soundPackets = _decoder?.QueuedPackets ?? 0;
                int frames = _pacer?.QueuedFrames ?? 0;
                int undecodedMs = _videoDecoder?.InputQueuedMs ?? 0;

                long state = unchecked((((r?.GetMediaTimeMs() ?? 0) * 31 + soundMs) * 31 + soundPackets) * 31
                                       + frames * 1009L + undecodedMs);
                if (state != _endLastState) { _endLastState = state; _endMovedTick = now; }

                bool settled = unchecked(now - _endEventTick) >= EndIdleMs
                            && unchecked(now - _lastPacketTick) >= EndIdleMs;
                if (settled && !_endDrained) {
                    _endDrained = true;
                    _videoDecoder?.Drain();
                    return;
                }
                if (_endInTrickPlay) {
                    if (!_endDrained || unchecked(now - _endEventTick) < _endTrickLeadMs) return;
                    why = "fast-forward/rewind reached the end";
                    goto ended;
                }
                // Too short to fill the start-up cushion: play what there is.
                if (settled && soundPackets == 0 && r != null && r.IsHeld) r.ReleaseHold(0);

                bool pictureLeft = frames > 0 || undecodedMs > 0;
                if (settled && soundPackets == 0 && soundMs < 200 && pictureLeft && r != null && !_endTailAdded) {
                    // The picture follows the sound, so pictures after the last
                    // sound would never be shown. Carry the clock on in silence.
                    _endTailAdded = true;
                    int tail = Math.Min(EndMaxVideoTailMs, (_pacer?.BufferedMs ?? 0) + undecodedMs + 100);
                    r.WriteSilence(tail);
                    _log?.LogInfo($"[ext-sync] sound finished first — {tail}ms of silence for the remaining picture");
                    return;
                }

                bool dry = settled && soundMs == 0 && soundPackets == 0
                           && (!pictureLeft || _endTailAdded || r == null);
                if (!dry) _endDry = false;
                else if (!_endDry) { _endDry = true; _endDrySinceTick = now; }

                if (_endDry && unchecked(now - _endDrySinceTick) >= EndDryMs) why = "everything played";
                else if (unchecked(now - _endMovedTick) >= EndStallMs)
                    why = $"playback stuck with sound {soundMs}ms + {soundPackets} packets, picture {frames} frames + {undecodedMs}ms";
                else return;

            ended:
                _endPending = false;
                _endTimer?.Dispose();
                _endTimer = null;
                why += $", {unchecked(now - _endEventTick)}ms after the server finished";
            } finally { System.Threading.Monitor.Exit(_endGate); }
            _log?.LogInfo($"[ext-sync] {why} → MediaEnded");
            try { MediaEnded?.Invoke(); } catch { }
        }

        // ============================================================
        //  Teardown
        // ============================================================

        /// <summary>
        /// Stop all audio/video output RIGHT NOW. Used on CloseMedia/Stop so
        /// playback ceases the instant WMC asks, rather than continuing through
        /// the decode-pipeline teardown below (whose Dispose Joins, and the
        /// audio device's buffered PCM, would otherwise keep sound playing for a
        /// noticeable tail). <see cref="NAudioMasterRenderer.Stop"/> halts the
        /// WaveOut device and discards its queued buffers immediately;
        /// ClearBuffer drops the provider's backlog; freezing the pacer stops
        /// any further video frame from being presented. The on-screen surface
        /// is blanked separately by the session (VideoPipelineClosed). Safe to
        /// call repeatedly / from any thread.
        /// </summary>
        public void HaltPlaybackNow() {
            CancelPendingEnd();
            try { _renderer?.Stop(); } catch { }
            try { _renderer?.ClearBuffer(CurrentEpoch); } catch { }
            lock (_videoGate) { try { _pacer?.SetPaused(true); } catch { } }
        }

        /// <summary>Tear down the per-media decode pipeline (video decoder +
        /// pacer, audio decoder + renderer) and reset the sync-anchor state so
        /// the next media starts clean and rebuilds decoders for ITS codec.
        /// Preserves the session-owned presenter. The live A/V trim is reset to
        /// the config baseline (<see cref="AudioSyncOffsetMs"/>): the residual
        /// turned out to be per-file, so carrying one file's tuned trim into the
        /// next contaminated its sync (and any subsequent tuning). Idempotent.</summary>
        private void ResetPipelineForNewMedia() {
            // Silence the device + freeze video BEFORE the dispose Joins below,
            // so a media switch (or any teardown) doesn't leak the old media's
            // buffered audio while we wait on the decode threads to exit.
            HaltPlaybackNow();
            StopAvTimingDiag();
            lock (_videoGate) {
                try { _videoDecoder?.Complete(); } catch { }
                try { _videoDecoder?.Dispose(); } catch { }
                _videoDecoder = null;
                try { _pacer?.Dispose(); } catch { }
                _pacer = null;
            }
            try { _decoder?.Complete(); } catch { }
            try { _decoder?.Dispose(); } catch { }
            _decoder = null;
            try { _renderer?.Dispose(); } catch { }
            _renderer = null;
            // Reset the smoothed master clock. It's monotonic (never decreases)
            // WITHIN a video, but the new media's renderer restarts its byte
            // position at 0 — without this reset, _smoothMasterMs stays pinned at
            // the PREVIOUS video's end (e.g. 21371ms), so every frame of the next
            // video is instantly "due" and the pacer races it forward instead of
            // matching audio. (Manifested as 2nd/3rd plays speeding up; a restart
            // "fixed" it only because that cleared the stale value.)
            ResetMasterSmoothing();

            // Reset sync anchors / per-media clocks so the new stream's first
            // MAUs re-anchor and the offset is recomputed from scratch.
            _isOpen = false;
            _syncFinalized = false;
            _videoMauDiagCount = 0;        // re-arm the first-MAU arrival diagnostic
            Interlocked.Exchange(ref _videoCodecTrimMs, 0L);  // re-set on next codec commit
            _audioClockHz = 90000;
            _videoClockHz = 90000;
            Interlocked.Exchange(ref _firstAudioMauRtpRaw, -1L);
            Interlocked.Exchange(ref _firstVideoMauRtpRaw, -1L);
            // BOTH WirePts capture-gates must reset, not just video. OnAudioMau
            // gates its first-MAU anchor capture on _firstAudioMauWirePtsMs; if
            // it isn't reset, the 2nd media in a session never re-captures the
            // audio anchor → _firstAudioMauRtpRaw stays -1 → UpdateSyncOffset
            // bails (aRaw<0) → the offset is never applied → pacer runs at
            // off=0 → 2nd recording plays out of sync. (Was missing here.)
            Interlocked.Exchange(ref _firstAudioMauWirePtsMs, -1L);
            Interlocked.Exchange(ref _firstVideoMauWirePtsMs, -1L);
            ResetContentRefs();
            ForgetLastContent();
            _retiredVideoDecoder = null;
            _awaitingData = false; _blackShown = false; _endOfStream = false;
            _pausedAfterEnd = false;
            // New media = a brand-new content timeline (both clocks restart), so
            // tell the survey it's expected. Without this the media change scored
            // a false DRIFT STEP, inflating the very metric we're using to judge
            // whether the content clock is trustworthy.
            MarkContentDiscontinuity("new media");
            Interlocked.Exchange(ref _baseOffsetMs, 0L);
            // Reset the live trim to the config baseline. The trim was designed
            // to carry a FIXED pipeline/display residual across media, but the
            // residual is per-file — carrying one file's tuned value poisons the
            // next file's sync and any tuning done from it (seen repeatedly:
            // a trim dialled for one recording applied to the next).
            long prevTrim = Interlocked.Exchange(ref _liveTrimMs, AudioSyncOffsetMs);
            if (prevTrim != AudioSyncOffsetMs) {
                _log?.LogInfo($"[ext-sync] live trim reset for new media: {prevTrim}ms → " +
                              $"{AudioSyncOffsetMs}ms (per-media nudges don't carry over)");
            }
            // New media gets a fresh RTSPClient (RtpInfoGeneration restarts at 0),
            // so clear the seek anchor-gate or it would block the new media.
            Interlocked.Exchange(ref _anchorMinRtpInfoGen, 0L);
            _audioLeadIn.Disarm();
            // Reset rate so a prior media that ended in trick play doesn't make
            // the new media's first 1× Start look like a rate change (→ spurious
            // SetRate/re-baseline during the new open).
            _lastRequestedRate = 1.0;
            _paused = false;
            // Fresh timeline for the new media — drop any pause/resume PTS shift
            // carried from the previous media (the controller is reused across media).
            Interlocked.Exchange(ref _resumePtsShiftMs, 0L);
            Interlocked.Exchange(ref _pauseStartMs, -1L);
            // Fresh open gate so the next media's OpenAsync waits for the new
            // renderer rather than returning the previous media's result.
            if (!_disposed) _openTcs = new TaskCompletionSource<bool>();

            // Return the just-freed decoded-frame buffers to the OS. Each queued
            // video frame is a multi-MB Large Object Heap allocation; the LOH is
            // NOT compacted by default, so without this the process working set
            // lingers near its playback high-water even after the pacer/decoder
            // are gone — costly on a 1 GB target. Media teardown is the right
            // moment: playback has stopped, so the brief blocking gen2 GC is
            // invisible, and the next media starts from a small baseline.
            try {
                System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
                    System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect();
            } catch { }

            _log?.LogInfo("[ext-sync] pipeline reset for new media");
        }

        // ----- [av-timing] pipeline-latency diagnostic -----
        //
        // The cross-stream RTP-Info offset SoftSled applies is content-correct
        // (verified against the Xbox, which syncs the same file with the same
        // offset). Yet video still renders visibly ahead of audio, scaling with
        // content complexity. That residual lives in SoftSled's OWN pipeline —
        // the gaps the pacer's drift accounting is blind to:
        //   • master→audible: the master clock is min(GetPosition, written); does
        //     GetPosition (bytes the device "played") lead the audible audio, and
        //     is the device chronically underrunning (played > written → silence)?
        //   • release→on-screen: SubmitFrame coalesces on the UI thread, so
        //     on-screen video lags the pacer's released frame by (submitted −
        //     presented) frames.
        // This snapshot logs both, 1 Hz, so the residual becomes a measurable
        // number instead of a visual estimate. It reads only; it never feeds back
        // into the clock or the offset.
        private void StartAvTimingDiag() {
            if (_avTimingTimer != null) return;
            _lastPacketTick = Environment.TickCount;
            _blackTimer = new System.Threading.Timer(
                _ => { try { CheckForBlack(); } catch { } }, null, BlackPollMs, BlackPollMs);
            _dryPolls = 0;
            _avTimingTick = 0;
            try {
                _avTimingTimer = new System.Threading.Timer(
                    _ => { try { LogAvTimingSnapshot(); } catch { } },
                    null, 1000, 1000);
            } catch { _avTimingTimer = null; }
        }

        private void StopAvTimingDiag() {
            var b = _blackTimer;
            _blackTimer = null;
            if (b != null) { try { b.Dispose(); } catch { } }
            var t = _avTimingTimer;
            _avTimingTimer = null;
            if (t != null) { try { t.Dispose(); } catch { } }
        }

        private void LogAvTimingSnapshot() {
            var r = _renderer;
            var pc = _pacer;
            var pr = _presenter;
            if (r == null || pc == null) return;

            long master   = r.GetMediaTimeMs();   // min(played, written) — the RAW clock
            long smoothed = SmoothedMasterPeekMs();// what the pacer is actually slaved to
            long smoothLag = master - smoothed;    // >0 ⇒ pacer clock lags true audio (the residual)
            long played   = r.AudioPlayedMs;      // uncapped device GetPosition
            long written  = r.AudioWrittenMs;     // real content handed to device
            long wall     = r.WallSincePlayMs;    // real elapsed since Play()
            long devSilence = played - written;   // >0 ⇒ device playing silence (underrun)
            long padSil   = r.SilencePaddedMs;    // cumulative rendered silence (clock subtracts it)
            long gapFill  = r.GapFilledMs;        // cumulative content-gap silence (played as dead air)
            long masterVsWall = master - wall;    // clock drift from real-time

            long vidRel   = pc.LastReleasedElapsedMs;  // video content the pacer released
            long offset   = pc.CurrentSyncOffsetMs;
            // Video content the pacer BELIEVES is on screen ≈ master + offset. The
            // actual content presented lags that by the coalescing backlog.
            long relLag   = vidRel - (master + offset); // pacer's own drift (≈0 normally)

            long submitted = pr?.FramesSubmitted ?? 0;
            long presented = pr?.FramesPresented ?? 0;
            long presentBacklog = submitted - presented; // frames released but not on screen

            _log?.LogInfo(
                $"[av-timing] t={++_avTimingTick}s master={master} smoothed={smoothed} " +
                $"smoothLag={smoothLag} wall={wall} (masterVsWall={masterVsWall}) " +
                $"played={played} written={written} devSilence={devSilence} padSil={padSil} gapFill={gapFill} | " +
                $"vidRelEl={vidRel} offset={offset} pacerDrift={relLag} | " +
                $"present sub={submitted} pres={presented} backlog={presentBacklog}");

            LogContentShadow(r, pc);
        }

        /// <summary>
        /// STAGE A of the content-clock migration (see CONTENT-CLOCK-MIGRATION.md).
        /// Computes what the CONTENT rule would decide and compares it with what
        /// the offset rule actually did — changing nothing.
        ///
        /// <para>Target rule: release when <c>frameContent &lt;= audibleContent + trim</c>.
        /// So at the moment a frame is actually released, </para>
        /// <code>shadowDelta = frameContent - (audibleContent + trim)</code>
        /// <para>is zero if the two rules agree. Negative ⇒ the content rule would
        /// have released it EARLIER (we are running late); positive ⇒ later (we are
        /// running early). A stable near-zero delta across steady play, a seek and a
        /// stall is the go/no-go for Stage B.</para>
        ///
        /// <para>Wire→content conversion uses the per-stream drift measured by the
        /// <see cref="ContentClockDiag"/> survey (content − wire), which the logs
        /// show is constant within a position and steps only at genuine
        /// discontinuities. Using it here avoids touching the decode path, so
        /// Stage A stays strictly behaviour-free — Stage B replaces it with real
        /// per-MAU plumbing.</para>
        /// </summary>
        private void LogContentShadow(NAudioMasterRenderer r, PtsFramePacer pc) {
            // Stage B: BOTH sides are now productionised on the content timeline —
            // audibleContent straight from the renderer (runs on content time),
            // frameContent from the pacer (released frame's wire pts + measured
            // video drift). No ad-hoc reconstruction in the shadow itself.
            long audibleContent = r.AudibleContentMs;
            long frameContent = pc.LastReleasedContentMs;
            if (audibleContent == long.MinValue || frameContent == long.MinValue) {
                _log?.LogInfo("[content-shadow] not ready " +
                              $"(audibleContent={(audibleContent == long.MinValue ? "-" : audibleContent.ToString())} " +
                              $"frameContent={(frameContent == long.MinValue ? "-" : frameContent.ToString())})");
                return;
            }
            long trim = EffectiveTrimMs();
            long shadowDelta = frameContent - (audibleContent + trim);
            long axisSkew = r.AuthoredMinusPlayableBytes;
            _log?.LogInfo(
                $"[content-shadow] audibleContent={audibleContent}ms frameContent={frameContent}ms " +
                $"trim={trim}ms → shadowDelta={shadowDelta}ms " +
                $"(offsetRuleDrift={vidRelLagForShadow(r, pc)}ms) | " +
                $"vDrift={_vidContentDiag.CurrentDriftMs} vidPts={pc.LastReleasedPtsMs} " +
                $"axisSkewBytes={axisSkew} trimmed={r.OverlapTrimmedMs}ms " +
                $"staleChunks={r.StaleEpochChunks}");
        }

        /// <summary>The offset rule's own drift, recomputed here so the shadow line
        /// is self-contained when grepped apart from [av-timing].</summary>
        private long vidRelLagForShadow(NAudioMasterRenderer r, PtsFramePacer pc) =>
            pc.LastReleasedElapsedMs - (r.GetMediaTimeMs() + pc.CurrentSyncOffsetMs);

        public void Dispose() {
            _disposed = true;
            StopAvTimingDiag();
            AttachRtspClient(null);   // detaches + resets the pipeline
            ResetPipelineForNewMedia();
            // _presenter is owned by the session; it disposes it.
            _log?.LogInfo("[ext-sync] controller disposed");
        }
    }
}
