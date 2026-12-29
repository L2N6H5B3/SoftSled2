using SoftSled.Components.Diagnostics;
using System;
using System.Collections.Generic;
using System.Linq;

namespace SoftSled.Components.VirtualChannel {

    /// <summary>One entry of the SSLDCMD settings registry (spec §5). Stage 1
    /// is read-only: <see cref="Get"/> only. Setters arrive in stage 2.</summary>
    class SsldSetting {
        public string Key;
        /// <summary>int | bool | enum | string — informational for now.</summary>
        public string Type;
        public bool ReadOnly;
        /// <summary>now | nextmedia | reconnect | "-" (read-only state).</summary>
        public string Applies;
        /// <summary>Runs on the UI thread. Return null/"" for "nothing to
        /// report right now" (e.g. playback keys while idle).</summary>
        public Func<string> Get;
    }

    /// <summary>
    /// SSLDCMD — SoftSled's private command channel. Host-side software (WMC
    /// add-in, Tools/SsldCmdTest) opens it with WTSVirtualChannelOpen and sends
    /// framed requests (see <see cref="SsldProtocol"/> and
    /// Tools/Documents/SSLDCMD-Protocol.md).
    ///
    /// Threading: <see cref="ProcessData"/> runs on the FreeRDP thread; it only
    /// reassembles + rate-limits there, then posts each request to the UI
    /// thread via the injected <c>postToUi</c> and replies from there, so
    /// handlers may touch WPF state freely and the FreeRDP thread never blocks.
    ///
    /// Built in: hello / ping / get / action (dispatch). Owners add more with
    /// <see cref="RegisterCommand"/> and <see cref="RegisterAction"/>; both are
    /// advertised in hello's <c>commands</c> / <c>actions</c> lists.
    /// </summary>
    class VirtualChannelSsldCmdHandler {

        public const string ChannelName = SsldProtocol.ChannelName;
        public const int ProtocolVersion = 1;
        private const int MaxRequestsPerSecond = 2000;   // a tile is fetched in hundreds of small pieces, back-to-back

        public event EventHandler<VirtualChannelSendArgs> VirtualChannelSend;

        private readonly Logger _log;       // verbose, null when the toggle is off
        private readonly Logger _errLog;    // always-on, for errors
        private readonly Action<Action> _postToUi;
        private readonly SsldFrameReader _reader = new SsldFrameReader();
        private readonly List<SsldSetting> _settings = new List<SsldSetting>();
        private readonly Dictionary<string, SsldSetting> _byKey =
            new Dictionary<string, SsldSetting>(StringComparer.OrdinalIgnoreCase);

        private long _rateWindowStartTicks;
        private int _rateCount;

        private static readonly string[] BuiltInCommands = { "hello", "ping", "get" };

        /// <summary>Request handler: gets the request, returns the response
        /// (build it from <c>SsldMessage.Ok(req.RequestId)</c> / <c>Error</c>).
        /// Runs on the UI thread. Exceptions become error 9.</summary>
        public delegate SsldMessage RequestHandler(SsldMessage request);

        private readonly Dictionary<string, RequestHandler> _commands =
            new Dictionary<string, RequestHandler>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, RequestHandler> _actions =
            new Dictionary<string, RequestHandler>(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _commandOrder = new List<string>();
        private readonly List<string> _actionOrder = new List<string>();

        public VirtualChannelSsldCmdHandler(Logger verboseLogger, Logger errorLogger, Action<Action> postToUi) {
            _log = verboseLogger;
            _errLog = errorLogger;
            _postToUi = postToUi ?? (a => a());
            _reader.Problem += p => _errLog?.LogError($"[ssldcmd] framing: {p}");
        }

        public void Register(SsldSetting s) {
            if (_byKey.ContainsKey(s.Key)) throw new InvalidOperationException("duplicate SSLDCMD key " + s.Key);
            _settings.Add(s);
            _byKey[s.Key] = s;
        }

        /// <summary>Add a top-level command (e.g. "apps").</summary>
        public void RegisterCommand(string name, RequestHandler handler) {
            if (BuiltInCommands.Contains(name, StringComparer.OrdinalIgnoreCase) ||
                string.Equals(name, "action", StringComparison.OrdinalIgnoreCase) || _commands.ContainsKey(name))
                throw new InvalidOperationException("duplicate SSLDCMD command " + name);
            _commands[name] = handler;
            _commandOrder.Add(name);
        }

        /// <summary>Add an <c>action name=…</c> (e.g. "app.launch").</summary>
        public void RegisterAction(string name, RequestHandler handler) {
            if (_actions.ContainsKey(name)) throw new InvalidOperationException("duplicate SSLDCMD action " + name);
            _actions[name] = handler;
            _actionOrder.Add(name);
        }

        /// <summary>Drop any half-received frame (call on disconnect).</summary>
        public void Reset() {
            lock (_reader) _reader.Reset();
        }

        /// <summary>FreeRDP thread.</summary>
        public void ProcessData(byte[] data) {
            List<SsldMessage> msgs;
            lock (_reader) msgs = _reader.Append(data, 0, data.Length);

            foreach (var msg in msgs) {
                _log?.LogInfo($"[ssldcmd] <- {msg}");
                if (msg.Type != SsldMessageType.Request) {
                    _errLog?.LogError($"[ssldcmd] ignoring non-request message from host: {msg.Type}");
                    continue;
                }
                if (msg.Verb == SsldFrameReader.BadVersionVerb) {
                    Send(SsldMessage.Error(msg.RequestId, SsldError.BadVersion,
                        $"unsupported frame version {msg.Get("version")}, this client speaks {ProtocolVersion}"));
                    continue;
                }
                if (!TakeRateToken()) {
                    Send(SsldMessage.Error(msg.RequestId, SsldError.Busy, "rate limit exceeded"));
                    continue;
                }
                var m = msg;
                _postToUi(() => HandleRequest(m));
            }
        }

        private bool TakeRateToken() {
            long now = DateTime.UtcNow.Ticks;
            if (now - _rateWindowStartTicks >= TimeSpan.TicksPerSecond) {
                _rateWindowStartTicks = now;
                _rateCount = 0;
            }
            return ++_rateCount <= MaxRequestsPerSecond;
        }

        /// <summary>UI thread.</summary>
        private void HandleRequest(SsldMessage req) {
            SsldMessage resp;
            try {
                switch (req.Verb.ToLowerInvariant()) {
                    case "hello": resp = HandleHello(req); break;
                    case "ping":  resp = SsldMessage.Ok(req.RequestId); break;
                    case "get":   resp = HandleGet(req); break;
                    case "action": resp = HandleAction(req); break;
                    default:
                        resp = _commands.TryGetValue(req.Verb, out var cmd)
                            ? cmd(req)
                            : SsldMessage.Error(req.RequestId, SsldError.UnknownCommand, $"unknown command '{req.Verb}'");
                        break;
                }
            } catch (Exception ex) {
                _errLog?.LogError($"[ssldcmd] '{req.Verb}' failed: {ex}");
                resp = SsldMessage.Error(req.RequestId, SsldError.Internal, ex.GetType().Name + ": " + ex.Message);
            }
            Send(resp);
        }

        private SsldMessage HandleHello(SsldMessage req) {
            string p = req.Get("protocol");
            if (p != null) {
                if (!int.TryParse(p, out int theirs) || theirs < 1)
                    return SsldMessage.Error(req.RequestId, SsldError.BadVersion, $"bad protocol '{p}'");
            }
            string app = req.Get("app");
            _log?.LogInfo($"[ssldcmd] hello from '{app ?? "?"}' (protocol {p ?? "?"})");

            var asm = typeof(VirtualChannelSsldCmdHandler).Assembly.GetName();
            return SsldMessage.Ok(req.RequestId)
                .Add("protocol", ProtocolVersion.ToString())
                .Add("product", "SoftSled")
                .Add("version", asm.Version.ToString())
                .Add("arch", Environment.Is64BitProcess ? "x64" : "x86")
                .Add("commands", string.Join(",", AllCommands()))
                .Add("actions", string.Join(",", _actionOrder))
                .Add("settings", string.Join(",", _settings.Select(s => s.Key)))
                .Add("events", "");
        }

        private IEnumerable<string> AllCommands() {
            foreach (var c in BuiltInCommands) yield return c;
            if (_actionOrder.Count > 0) yield return "action";
            foreach (var c in _commandOrder) yield return c;
        }

        private SsldMessage HandleAction(SsldMessage req) {
            string name = req.Get("name");
            if (string.IsNullOrWhiteSpace(name))
                return SsldMessage.Error(req.RequestId, SsldError.BadValue, "action needs name=").Add("key", "name");
            if (!_actions.TryGetValue(name, out var h))
                return SsldMessage.Error(req.RequestId, SsldError.UnknownCommand, $"unknown action '{name}'");
            return h(req);
        }

        private SsldMessage HandleGet(SsldMessage req) {
            string keysArg = req.Get("keys");
            IEnumerable<SsldSetting> wanted;
            if (string.IsNullOrWhiteSpace(keysArg)) {
                wanted = _settings;
            } else {
                var list = new List<SsldSetting>();
                foreach (var raw in keysArg.Split(',')) {
                    string k = raw.Trim();
                    if (k.Length == 0) continue;
                    if (!_byKey.TryGetValue(k, out var s))
                        return SsldMessage.Error(req.RequestId, SsldError.UnknownKey, $"unknown key '{k}'").Add("key", k);
                    list.Add(s);
                }
                wanted = list;
            }

            var resp = SsldMessage.Ok(req.RequestId);
            foreach (var s in wanted)
                resp.Add(s.Key, s.Get?.Invoke() ?? "");
            return resp;
        }

        private void Send(SsldMessage msg) {
            if (_log != null) {
                string t = msg.ToString();
                _log.LogInfo("[ssldcmd] -> " + (t.Length > 400 ? t.Substring(0, 400) + "…" : t));
            }
            byte[] bytes;
            try {
                bytes = SsldProtocol.Encode(msg);
            } catch (Exception ex) {
                _errLog?.LogError($"[ssldcmd] encode failed: {ex.Message}");
                bytes = SsldProtocol.Encode(SsldMessage.Error(msg.RequestId, SsldError.Internal, "response encode failed"));
            }
            VirtualChannelSend?.Invoke(this, new VirtualChannelSendArgs(ChannelName, bytes));
        }
    }
}
