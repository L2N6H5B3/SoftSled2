// SsldClient — host-side library for the SoftSled SSLDCMD channel.
// .NET 3.5+ / C# 3 (the WMC add-in is built on Win7 hosts with the in-box v3.5 csc), no dependencies besides the
// shared framing file SoftSledWPF/Components/VirtualChannel/SsldProtocol.cs.
// Intended to be dropped into the WMC add-in as-is.
//
//   using (var c = SsldClient.TryOpen())          // null => not a SoftSled extender
//   {
//       var hello = c.Hello("MyAddIn");
//       var r = c.Get("avsync.trimms", "playback.state");
//   }
//
// Spec: Tools/Documents/SSLDCMD-Protocol.md

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using SoftSled.Components.VirtualChannel;

namespace SoftSled.Host {

    /// <summary>Thrown when SoftSled answers with an error response.</summary>
    public sealed class SsldException : Exception {
        public readonly int Code;
        public readonly SsldMessage Response;
        public SsldException(SsldMessage resp)
            : base("SSLDCMD error " + resp.ErrorCode + ": " + resp.ErrorMessage) {
            Code = resp.ErrorCode;
            Response = resp;
        }
    }

    public sealed class SsldClient : IDisposable {
        public const int CurrentSession = -1;   // WTS_CURRENT_SESSION
        public const int DefaultTimeoutMs = 2000;

        private const int ERROR_IO_INCOMPLETE = 996;
        private const int WAIT_TIMEOUT = 258;

        [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Ansi)]
        private static extern IntPtr WTSVirtualChannelOpen(IntPtr hServer, int sessionId, string pVirtualName);
        [DllImport("wtsapi32.dll", SetLastError = true)]
        private static extern bool WTSVirtualChannelWrite(IntPtr h, byte[] buf, int len, out int written);
        [DllImport("wtsapi32.dll", SetLastError = true)]
        private static extern bool WTSVirtualChannelRead(IntPtr h, int timeoutMs, byte[] buf, int size, out int read);
        [DllImport("wtsapi32.dll", SetLastError = true)]
        private static extern bool WTSVirtualChannelClose(IntPtr h);

        private sealed class Pending {
            public readonly ManualResetEvent Done = new ManualResetEvent(false);
            public SsldMessage Response;
        }

        private IntPtr _h;
        // One SSLDCMD user per session at a time (see TryOpen). Released in Dispose.
        private Mutex _sessionLock;
        private readonly object _writeLock = new object();
        private readonly Dictionary<uint, Pending> _pending = new Dictionary<uint, Pending>();
        private readonly SsldFrameReader _reader = new SsldFrameReader();
        private readonly Thread _thread;
        private volatile bool _stop;
        private int _nextId;
        private volatile string _fault;

        /// <summary>Raised on the reader thread for each Event message.</summary>
        public event Action<SsldMessage> EventReceived;
        /// <summary>Raised on the reader thread for framing problems / read failure.</summary>
        public event Action<string> Problem;

        /// <summary>Last Win32 error from a failed <see cref="TryOpen"/>, or
        /// <see cref="ErrorBusy"/>.</summary>
        public static int LastOpenError { get; private set; }

        /// <summary><see cref="LastOpenError"/> value: another SSLDCMD user in
        /// this session held the channel for longer than the wait.</summary>
        public const int ErrorBusy = -2;

        /// <summary>How long TryOpen waits for another user of the channel.</summary>
        public const int DefaultLockWaitMs = 30000;

        // Every process that opens a static channel in a session reads from the
        // same stream: SoftSled's replies go to whichever reader gets there
        // first, so two concurrent users (e.g. the background strip sync and
        // the Extras page) steal each other's replies -> timeouts. Seen
        // 2026-11-16. Hence a per-session ("Local\") named mutex around use.
        private const string SessionLockName = @"Local\SoftSled.SSLDCMD";

        private SsldClient(IntPtr h) {
            _h = h;
            _reader.Problem += RaiseProblem;
            _thread = new Thread(ReadLoop);
            _thread.IsBackground = true;
            _thread.Name = "SSLDCMD reader";
            _thread.Start();
        }

        /// <summary>Open the channel in <paramref name="sessionId"/> (default:
        /// the caller's own session — what a WMC add-in wants). Returns null if
        /// the channel isn't available, which on an extender session means the
        /// client is not SoftSled (or SoftSled has host commands disabled).
        /// See <see cref="LastOpenError"/>.</summary>
        public static SsldClient TryOpen() { return TryOpen(CurrentSession, DefaultLockWaitMs); }

        /// <summary>As <see cref="TryOpen()"/> but for a specific session id
        /// (elevated tools outside the extender session).</summary>
        public static SsldClient TryOpen(int sessionId) { return TryOpen(sessionId, DefaultLockWaitMs); }

        /// <summary>Open after waiting up to <paramref name="lockWaitMs"/> for any
        /// other SSLDCMD user in this session to finish. Null on failure; see
        /// <see cref="LastOpenError"/> (<see cref="ErrorBusy"/> = still in use).
        /// Dispose on the SAME thread that opened (the lock is a mutex).</summary>
        public static SsldClient TryOpen(int sessionId, int lockWaitMs) {
            var m = new Mutex(false, SessionLockName);
            bool owned;
            try { owned = m.WaitOne(lockWaitMs, false); }
            catch (AbandonedMutexException) { owned = true; }   // previous user died holding it
            if (!owned) {
                m.Close();
                LastOpenError = ErrorBusy;
                return null;
            }

            IntPtr h = WTSVirtualChannelOpen(IntPtr.Zero, sessionId, SsldProtocol.ChannelName);
            if (h == IntPtr.Zero) {
                LastOpenError = Marshal.GetLastWin32Error();
                try { m.ReleaseMutex(); } catch { }
                m.Close();
                return null;
            }
            LastOpenError = 0;
            var c = new SsldClient(h);
            c._sessionLock = m;
            return c;
        }

        // ---- high-level helpers ------------------------------------------------

        public SsldMessage Hello(string appName) {
            return RequestOk("hello", "protocol", SsldProtocol.Version.ToString(), "app", appName ?? "");
        }

        public void Ping() { RequestOk("ping"); }

        /// <summary>Read settings/state; no keys = everything readable.</summary>
        public SsldMessage Get(params string[] keys) {
            if (keys == null || keys.Length == 0) return RequestOk("get");
            return RequestOk("get", "keys", string.Join(",", keys));
        }

        /// <summary>Request with alternating key, value args; throws
        /// <see cref="SsldException"/> on an error response.</summary>
        public SsldMessage RequestOk(string command, params string[] keyValues) {
            var r = Request(command, keyValues);
            if (!r.IsOk) throw new SsldException(r);
            return r;
        }

        /// <summary>Request with alternating key, value args; returns the
        /// response whether ok or error. Throws TimeoutException /
        /// InvalidOperationException on transport problems.</summary>
        public SsldMessage Request(string command, params string[] keyValues) {
            var req = new SsldMessage(SsldMessageType.Request, 0, command);
            if (keyValues != null) {
                if (keyValues.Length % 2 != 0) throw new ArgumentException("keyValues must be key,value pairs");
                for (int i = 0; i < keyValues.Length; i += 2) req.Add(keyValues[i], keyValues[i + 1]);
            }
            return Send(req, DefaultTimeoutMs);
        }

        // ---- core --------------------------------------------------------------

        public SsldMessage Send(SsldMessage request, int timeoutMs) {
            if (_h == IntPtr.Zero) throw new ObjectDisposedException("SsldClient");
            if (_fault != null) throw new InvalidOperationException("channel failed: " + _fault);

            uint id = (uint)Interlocked.Increment(ref _nextId);
            request.Type = SsldMessageType.Request;
            request.RequestId = id;
            byte[] bytes = SsldProtocol.Encode(request);

            var p = new Pending();
            lock (_pending) _pending[id] = p;
            try {
                lock (_writeLock) {
                    int written;
                    if (!WTSVirtualChannelWrite(_h, bytes, bytes.Length, out written))
                        throw new InvalidOperationException("WTSVirtualChannelWrite failed, err=" + Marshal.GetLastWin32Error());
                }
                if (!p.Done.WaitOne(timeoutMs))
                    throw new TimeoutException("no response to '" + request.Verb + "' within " + timeoutMs + " ms");
                if (p.Response == null)
                    throw new InvalidOperationException("channel failed: " + (_fault ?? "closed"));
                return p.Response;
            } finally {
                lock (_pending) _pending.Remove(id);
                p.Done.Close();
            }
        }

        private void ReadLoop() {
            byte[] buf = new byte[64 * 1024];
            while (!_stop) {
                int read;
                if (!WTSVirtualChannelRead(_h, 250, buf, buf.Length, out read)) {
                    if (_stop) break;
                    int err = Marshal.GetLastWin32Error();
                    // A read that times out with no data FAILS on Win7 with
                    // ERROR_IO_INCOMPLETE (996) rather than returning 0 bytes;
                    // other builds may use WAIT_TIMEOUT (258). Both = idle.
                    if (err == ERROR_IO_INCOMPLETE || err == WAIT_TIMEOUT) continue;
                    _fault = "WTSVirtualChannelRead failed, err=" + err;
                    RaiseProblem(_fault);
                    FailAllPending();
                    return;
                }
                if (read == 0) continue;   // timeout

                List<SsldMessage> msgs;
                try { msgs = _reader.Append(buf, 0, read); }
                catch (Exception ex) { RaiseProblem("reassembly: " + ex.Message); _reader.Reset(); continue; }

                foreach (var m in msgs) {
                    if (m.Type == SsldMessageType.Response) {
                        Pending p;
                        lock (_pending) _pending.TryGetValue(m.RequestId, out p);
                        if (p == null) { RaiseProblem("response for unknown/expired request " + m.RequestId); continue; }
                        p.Response = m;
                        try { p.Done.Set(); } catch (ObjectDisposedException) { }
                    } else if (m.Type == SsldMessageType.Event) {
                        var h = EventReceived;
                        if (h != null) { try { h(m); } catch { } }
                    } else {
                        RaiseProblem("unexpected message type " + m.Type);
                    }
                }
            }
        }

        private void FailAllPending() {
            lock (_pending) {
                foreach (var p in _pending.Values) { try { p.Done.Set(); } catch (ObjectDisposedException) { } }
            }
        }

        private void RaiseProblem(string s) {
            var h = Problem;
            if (h != null) { try { h(s); } catch { } }
        }

        public void Dispose() {
            if (_h == IntPtr.Zero) return;
            _stop = true;
            _thread.Join(1000);
            WTSVirtualChannelClose(_h);
            _h = IntPtr.Zero;
            FailAllPending();
            if (_sessionLock != null) {
                try { _sessionLock.ReleaseMutex(); } catch { }   // wrong thread / already released
                _sessionLock.Close();
                _sessionLock = null;
            }
        }
    }
}
