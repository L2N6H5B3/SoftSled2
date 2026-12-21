// SSLDCMD protocol framing — SHARED between SoftSled (client) and the host-side
// tools/add-in (Tools/SsldCmdTest and the WMC add-in compile this exact file;
// the add-in with the Win7 in-box v3.5 csc = C# 3). Keep it C# 3 compatible:
// no string interpolation, nameof, ?., expression-bodied members, auto-property
// initialisers, optional/named arguments or dynamic.
//
// Spec: Tools/Documents/SSLDCMD-Protocol.md (§3 framing).
//
//   off size field
//   0   4    magic      "SSLD"
//   4   1    version    1
//   5   1    type       1=Request 2=Response 3=Event
//   6   2    flags      reserved (0)
//   8   4    requestId  LE
//   12  4    bodyLength LE
//   16  n    body       UTF-8, '\n'-separated: line 1 = verb, then key=value

using System;
using System.Collections.Generic;
using System.Text;

namespace SoftSled.Components.VirtualChannel {

    public enum SsldMessageType : byte { Request = 1, Response = 2, Event = 3 }

    /// <summary>Error codes (spec §7).</summary>
    public static class SsldError {
        public const int UnknownCommand = 1;
        public const int UnknownKey = 2;
        public const int BadValue = 3;
        public const int NotAvailable = 4;
        public const int ReadOnly = 5;
        public const int BadVersion = 6;
        public const int Busy = 7;
        public const int Internal = 9;
    }

    /// <summary>One decoded/encodable SSLDCMD message. <see cref="Verb"/> is the
    /// first body line (command name, "ok"/"error ...", or event name); the
    /// remaining lines are ordered key=value pairs. Keys are lower-cased.</summary>
    public sealed class SsldMessage {
        public SsldMessageType Type;
        public uint RequestId;
        public string Verb = "";
        public readonly List<KeyValuePair<string, string>> Args = new List<KeyValuePair<string, string>>();

        public SsldMessage() { }

        public SsldMessage(SsldMessageType type, uint requestId, string verb) {
            Type = type;
            RequestId = requestId;
            Verb = verb ?? "";
        }

        public SsldMessage Add(string key, string value) {
            Args.Add(new KeyValuePair<string, string>(key.ToLowerInvariant(), value ?? ""));
            return this;
        }

        /// <summary>First value for <paramref name="key"/>, or null.</summary>
        public string Get(string key) {
            string k = key.ToLowerInvariant();
            for (int i = 0; i < Args.Count; i++)
                if (Args[i].Key == k) return Args[i].Value;
            return null;
        }

        public bool IsOk { get { return Type == SsldMessageType.Response && Verb == "ok"; } }

        /// <summary>For an error Response: the numeric code, else 0.</summary>
        public int ErrorCode {
            get {
                if (Type != SsldMessageType.Response || !Verb.StartsWith("error ")) return 0;
                string rest = Verb.Substring(6);
                int sp = rest.IndexOf(' ');
                int code;
                return int.TryParse(sp < 0 ? rest : rest.Substring(0, sp), out code) ? code : 0;
            }
        }

        /// <summary>For an error Response: the message text after the code.</summary>
        public string ErrorMessage {
            get {
                if (ErrorCode == 0) return "";
                int sp = Verb.IndexOf(' ', 6);
                return sp < 0 ? "" : Verb.Substring(sp + 1);
            }
        }

        public static SsldMessage Ok(uint requestId) {
            return new SsldMessage(SsldMessageType.Response, requestId, "ok");
        }

        public static SsldMessage Error(uint requestId, int code, string message) {
            return new SsldMessage(SsldMessageType.Response, requestId,
                "error " + code + " " + SsldProtocol.Sanitize(message));
        }

        public override string ToString() {
            var sb = new StringBuilder();
            sb.Append(Type).Append('#').Append(RequestId).Append(" \"").Append(Verb).Append('"');
            for (int i = 0; i < Args.Count; i++)
                sb.Append(' ').Append(Args[i].Key).Append('=').Append(Args[i].Value);
            return sb.ToString();
        }
    }

    public static class SsldProtocol {
        public const string ChannelName = "SSLDCMD";
        public const byte Version = 1;
        public const int HeaderSize = 16;
        public const int MaxMessageSize = 64 * 1024;

        private static readonly byte[] Magic = { (byte)'S', (byte)'S', (byte)'L', (byte)'D' };

        /// <summary>Replace characters that are illegal inside a value/verb.</summary>
        public static string Sanitize(string s) {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace('\r', ' ').Replace('\n', ' ');
        }

        public static byte[] Encode(SsldMessage msg) {
            var sb = new StringBuilder();
            sb.Append(Sanitize(msg.Verb));
            for (int i = 0; i < msg.Args.Count; i++) {
                string k = msg.Args[i].Key;
                if (string.IsNullOrEmpty(k) || k.IndexOf('=') >= 0 || k.IndexOf('\n') >= 0 || k.IndexOf('\r') >= 0)
                    throw new ArgumentException("illegal key: " + k);
                sb.Append('\n').Append(k).Append('=').Append(Sanitize(msg.Args[i].Value));
            }
            byte[] body = Encoding.UTF8.GetBytes(sb.ToString());
            if (HeaderSize + body.Length > MaxMessageSize)
                throw new ArgumentException("message exceeds " + MaxMessageSize + " bytes");

            byte[] buf = new byte[HeaderSize + body.Length];
            Buffer.BlockCopy(Magic, 0, buf, 0, 4);
            buf[4] = Version;
            buf[5] = (byte)msg.Type;
            buf[6] = 0; buf[7] = 0;
            WriteU32(buf, 8, msg.RequestId);
            WriteU32(buf, 12, (uint)body.Length);
            Buffer.BlockCopy(body, 0, buf, HeaderSize, body.Length);
            return buf;
        }

        /// <summary>Parse a body (after the header) into verb + args.</summary>
        public static void DecodeBody(byte[] buf, int offset, int count, SsldMessage into) {
            string text = Encoding.UTF8.GetString(buf, offset, count);
            string[] lines = text.Split('\n');
            into.Verb = lines.Length > 0 ? lines[0].TrimEnd('\r') : "";
            for (int i = 1; i < lines.Length; i++) {
                string line = lines[i].TrimEnd('\r');
                if (line.Length == 0) continue;
                int eq = line.IndexOf('=');
                if (eq < 0) into.Add(line, "");
                else into.Add(line.Substring(0, eq), line.Substring(eq + 1));
            }
        }

        internal static void WriteU32(byte[] b, int o, uint v) {
            b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); b[o + 2] = (byte)(v >> 16); b[o + 3] = (byte)(v >> 24);
        }

        internal static uint ReadU32(byte[] b, int o) {
            return (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24));
        }

        internal static bool MagicAt(byte[] b, int o) {
            return b[o] == Magic[0] && b[o + 1] == Magic[1] && b[o + 2] == Magic[2] && b[o + 3] == Magic[3];
        }
    }

    /// <summary>
    /// Stream reassembler: feed it raw channel bytes in any chunking (the host
    /// side gets ≤1600-byte pieces from WTSVirtualChannelRead) and it returns
    /// complete messages. On garbage (bad magic, oversize length) it discards
    /// bytes up to the next "SSLD" and reports a problem, so one bad write
    /// can't wedge the channel. Not thread-safe; use from one reader.
    /// </summary>
    public sealed class SsldFrameReader {
        private byte[] _buf = new byte[4096];
        private int _len;

        /// <summary>Called for recoverable framing problems (bad magic, bad
        /// version, oversize). The message is skipped/discarded.</summary>
        public event Action<string> Problem;

        public List<SsldMessage> Append(byte[] data, int offset, int count) {
            EnsureCapacity(_len + count);
            Buffer.BlockCopy(data, offset, _buf, _len, count);
            _len += count;

            var result = new List<SsldMessage>();
            int pos = 0;
            while (_len - pos >= SsldProtocol.HeaderSize) {
                if (!SsldProtocol.MagicAt(_buf, pos)) {
                    int next = FindMagic(pos + 1);
                    RaiseProblem("bad magic: discarded " + ((next < 0 ? _len - 3 : next) - pos) + " byte(s)");
                    if (next < 0) { pos = Math.Max(pos, _len - 3); break; } // keep a possible partial magic
                    pos = next;
                    continue;
                }
                uint bodyLen = SsldProtocol.ReadU32(_buf, pos + 12);
                if (bodyLen > SsldProtocol.MaxMessageSize - SsldProtocol.HeaderSize) {
                    RaiseProblem("oversize message (" + bodyLen + " B body): discarded header");
                    pos += 4; // skip this magic, resync on the next one
                    continue;
                }
                int total = SsldProtocol.HeaderSize + (int)bodyLen;
                if (_len - pos < total) break; // wait for more

                byte version = _buf[pos + 4];
                var msg = new SsldMessage();
                msg.Type = (SsldMessageType)_buf[pos + 5];
                msg.RequestId = SsldProtocol.ReadU32(_buf, pos + 8);
                if (version != SsldProtocol.Version) {
                    // Surface it as a message so the receiver can answer error 6
                    // with the right requestId; body is not interpreted.
                    msg.Verb = BadVersionVerb;
                    msg.Add("version", version.ToString());
                } else {
                    SsldProtocol.DecodeBody(_buf, pos + SsldProtocol.HeaderSize, (int)bodyLen, msg);
                }
                result.Add(msg);
                pos += total;
            }

            if (pos > 0) {
                Buffer.BlockCopy(_buf, pos, _buf, 0, _len - pos);
                _len -= pos;
            }
            return result;
        }

        /// <summary>Verb marker used for a frame whose header version this
        /// build doesn't understand.</summary>
        public const string BadVersionVerb = "\u0000badversion";

        public void Reset() { _len = 0; }

        private int FindMagic(int from) {
            for (int i = from; i + 4 <= _len; i++)
                if (SsldProtocol.MagicAt(_buf, i)) return i;
            return -1;
        }

        private void EnsureCapacity(int need) {
            if (need <= _buf.Length) return;
            int n = _buf.Length;
            while (n < need) n *= 2;
            var nb = new byte[n];
            Buffer.BlockCopy(_buf, 0, nb, 0, _len);
            _buf = nb;
        }

        private void RaiseProblem(string s) {
            var h = Problem;
            if (h != null) h(s);
        }
    }
}
