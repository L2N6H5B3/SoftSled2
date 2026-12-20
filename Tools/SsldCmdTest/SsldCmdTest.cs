// SsldCmdTest — host-side CLI for the SoftSled SSLDCMD channel.
// Run ON THE WMC HOST (elevated, or inside the extender session).
//
// Usage:
//   SsldCmdTest list                         sessions (find the Mcx extender session)
//   SsldCmdTest [-s <id|auto|current>] hello
//   SsldCmdTest [-s ...] ping
//   SsldCmdTest [-s ...] get [key ...]        no keys = everything readable
//   SsldCmdTest [-s ...] apps                 list launchable apps configured on the client
//   SsldCmdTest [-s ...] launch <id>          start one of them (action name=app.launch)
//   SsldCmdTest [-s ...] tile <id|_all> <focus|inactive> <out.png>   download a tile image
//   SsldCmdTest [-s ...] raw <verb> [k=v ...]  send any request (test error paths)
//   SsldCmdTest selftest                     offline framing tests, no channel needed
//
//   -s defaults to "auto" = first active session whose user starts with "Mcx".
//
// Build (from this folder; build.cmd does the same):
//   %WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe /nologo /platform:anycpu /out:SsldCmdTest.exe
//       SsldCmdTest.cs SsldClient.cs ..\..\SoftSledWPF\Components\VirtualChannel\SsldProtocol.cs

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using SoftSled.Components.VirtualChannel;
using SoftSled.Host;

static class SsldCmdTest
{
    static readonly IntPtr WTS_CURRENT_SERVER_HANDLE = IntPtr.Zero;

    enum WTS_CONNECTSTATE_CLASS { Active, Connected, ConnectQuery, Shadow, Disconnected, Idle, Listen, Reset, Down, Init }
    enum WTS_INFO_CLASS { WTSUserName = 5, WTSClientName = 10, WTSClientAddress = 14 }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WTS_SESSION_INFO { public int SessionId; public string pWinStationName; public WTS_CONNECTSTATE_CLASS State; }

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool WTSEnumerateSessions(IntPtr hServer, int reserved, int version, out IntPtr ppSessionInfo, out int count);
    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool WTSQuerySessionInformation(IntPtr hServer, int sessionId, WTS_INFO_CLASS cls, out IntPtr buf, out int bytes);
    [DllImport("wtsapi32.dll")]
    static extern void WTSFreeMemory(IntPtr p);
    [DllImport("kernel32.dll")]
    static extern bool ProcessIdToSessionId(int pid, out int sessionId);

    static int Main(string[] args)
    {
        var a = new List<string>(args);
        string target = "auto";
        int si = a.IndexOf("-s");
        if (si >= 0)
        {
            if (si + 1 >= a.Count) return Usage();
            target = a[si + 1];
            a.RemoveRange(si, 2);
        }
        if (a.Count == 0) return Usage();
        string verb = a[0].ToLowerInvariant();
        a.RemoveAt(0);

        try
        {
            switch (verb)
            {
                case "list": List(); return 0;
                case "selftest": return SelfTest();
                case "hello":
                case "ping":
                case "get":
                case "apps":
                case "launch":
                case "tile":
                case "raw":
                    return RunOnChannel(target, verb, a);
                default: return Usage();
            }
        }
        catch (SsldException e) { Console.WriteLine("ERROR " + e.Code + ": " + e.Response.ErrorMessage); Dump(e.Response); return 1; }
        catch (Exception e) { Console.WriteLine("ERROR: " + e.Message); return 1; }
    }

    static int Usage()
    {
        Console.WriteLine("Usage: SsldCmdTest list | selftest | [-s <id|auto|current>] hello | ping | get [key ...] | apps | launch <id> | tile <id> <focus|inactive> <out.png> | raw <verb> [k=v ...]");
        return 2;
    }

    static int RunOnChannel(string target, string verb, List<string> rest)
    {
        int sid = ResolveSession(target);
        using (var c = SsldClient.TryOpen(sid))
        {
            if (c == null)
            {
                int err = SsldClient.LastOpenError;
                Console.WriteLine("Could not open SSLDCMD in session " + (sid == -1 ? "current" : sid.ToString()) + ", err=" + err);
                Console.WriteLine(err == 5
                    ? "  Access denied: run elevated, or inside the session: psexec -s -i <id> SsldCmdTest.exe -s current ..."
                    : "  The client in that session is not SoftSled (or a build without SSLDCMD).");
                return 1;
            }
            c.Problem += delegate(string p) { Console.WriteLine("[problem] " + p); };

            var sw = Stopwatch.StartNew();
            SsldMessage r;
            switch (verb)
            {
                case "hello": r = c.Hello("SsldCmdTest"); break;
                case "ping": c.Ping(); Console.WriteLine("pong (" + sw.ElapsedMilliseconds + " ms)"); return 0;
                case "get": r = c.Get(rest.ToArray()); break;
                case "apps": r = c.Request("apps"); break;
                case "tile":
                    if (rest.Count != 3) return Usage();
                    var png = new System.IO.MemoryStream();
                    int total = -1;
                    r = null;
                    while (total < 0 || png.Length < total)
                    {
                        r = c.RequestOk("tile", "id", rest[0], "variant", rest[1], "offset", png.Length.ToString());
                        total = int.Parse(r.Get("total"));
                        byte[] chunk = Convert.FromBase64String(r.Get("data"));
                        if (chunk.Length == 0) break;
                        png.Write(chunk, 0, chunk.Length);
                    }
                    System.IO.File.WriteAllBytes(rest[2], png.ToArray());
                    Console.WriteLine("Saved " + png.Length + " B (hash " + r.Get("hash") + ") to " + rest[2] + "  (" + sw.ElapsedMilliseconds + " ms)");
                    return 0;
                case "launch":
                    if (rest.Count != 1) return Usage();
                    r = c.Request("action", "name", "app.launch", "id", rest[0]);
                    break;
                default: // raw
                    if (rest.Count == 0) return Usage();
                    var kv = new List<string>();
                    for (int i = 1; i < rest.Count; i++)
                    {
                        int eq = rest[i].IndexOf('=');
                        kv.Add(eq < 0 ? rest[i] : rest[i].Substring(0, eq));
                        kv.Add(eq < 0 ? "" : rest[i].Substring(eq + 1));
                    }
                    r = c.Request(rest[0], kv.ToArray());
                    break;
            }
            Console.WriteLine(r.Verb + "  (" + sw.ElapsedMilliseconds + " ms)");
            Dump(r);
            return r.IsOk ? 0 : 1;
        }
    }

    static void Dump(SsldMessage m)
    {
        int w = 0;
        foreach (var kv in m.Args) w = Math.Max(w, kv.Key.Length);
        foreach (var kv in m.Args) Console.WriteLine("  " + kv.Key.PadRight(w) + " = " + kv.Value);
    }

    // ---- sessions ----------------------------------------------------------

    static string QueryString(int sid, WTS_INFO_CLASS cls)
    {
        IntPtr p; int n;
        if (!WTSQuerySessionInformation(WTS_CURRENT_SERVER_HANDLE, sid, cls, out p, out n)) return "";
        try { return Marshal.PtrToStringUni(p) ?? ""; } finally { WTSFreeMemory(p); }
    }

    static string QueryAddress(int sid)
    {
        IntPtr p; int n;
        if (!WTSQuerySessionInformation(WTS_CURRENT_SERVER_HANDLE, sid, WTS_INFO_CLASS.WTSClientAddress, out p, out n)) return "";
        try
        {
            int family = Marshal.ReadInt32(p);
            if (family != 2) return family == 0 ? "" : "af=" + family;
            byte[] b = new byte[20]; Marshal.Copy(new IntPtr(p.ToInt64() + 4), b, 0, 20);
            return b[2] + "." + b[3] + "." + b[4] + "." + b[5];
        }
        finally { WTSFreeMemory(p); }
    }

    static WTS_SESSION_INFO[] Sessions()
    {
        IntPtr p; int count;
        if (!WTSEnumerateSessions(WTS_CURRENT_SERVER_HANDLE, 0, 1, out p, out count))
            throw new Exception("WTSEnumerateSessions failed, err=" + Marshal.GetLastWin32Error());
        try
        {
            var res = new WTS_SESSION_INFO[count];
            int sz = Marshal.SizeOf(typeof(WTS_SESSION_INFO));
            for (int i = 0; i < count; i++)
                res[i] = (WTS_SESSION_INFO)Marshal.PtrToStructure(new IntPtr(p.ToInt64() + i * sz), typeof(WTS_SESSION_INFO));
            return res;
        }
        finally { WTSFreeMemory(p); }
    }

    static void List()
    {
        int mine; ProcessIdToSessionId(Process.GetCurrentProcess().Id, out mine);
        Console.WriteLine("This process is in session " + mine);
        Console.WriteLine("{0,5}  {1,-13} {2,-16} {3,-16} {4,-16} {5}", "Id", "State", "WinStation", "User", "Client", "Address");
        foreach (var s in Sessions())
            Console.WriteLine("{0,5}  {1,-13} {2,-16} {3,-16} {4,-16} {5}", s.SessionId, s.State, s.pWinStationName,
                QueryString(s.SessionId, WTS_INFO_CLASS.WTSUserName), QueryString(s.SessionId, WTS_INFO_CLASS.WTSClientName),
                QueryAddress(s.SessionId));
    }

    static int ResolveSession(string target)
    {
        if (target == "current") return SsldClient.CurrentSession;
        int id;
        if (int.TryParse(target, out id)) return id;
        foreach (var s in Sessions())
        {
            string user = QueryString(s.SessionId, WTS_INFO_CLASS.WTSUserName);
            if (s.State == WTS_CONNECTSTATE_CLASS.Active && user.StartsWith("Mcx", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("(session " + s.SessionId + ", " + user + ")");
                return s.SessionId;
            }
        }
        throw new Exception("auto: no active Mcx* session found — is SoftSled connected? Try 'list'.");
    }

    // ---- offline framing tests ----------------------------------------------

    static int _fails;
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "  PASS  " : "  FAIL  ") + what); if (!ok) _fails++; }

    static int SelfTest()
    {
        var m = new SsldMessage(SsldMessageType.Request, 42, "get").Add("Keys", "a,b").Add("x", "line1\nline2");
        byte[] f = SsldProtocol.Encode(m);
        Check(f.Length > SsldProtocol.HeaderSize && f[0] == 'S' && f[3] == 'D' && f[4] == 1 && f[5] == 1, "header magic/version/type");

        var r = new SsldFrameReader();
        var got = r.Append(f, 0, f.Length);
        Check(got.Count == 1 && got[0].RequestId == 42 && got[0].Verb == "get", "whole-frame decode");
        Check(got.Count == 1 && got[0].Get("keys") == "a,b", "keys lower-cased + value");
        Check(got.Count == 1 && got[0].Get("x") == "line1 line2", "newline in value sanitised");

        // byte-at-a-time (worse than the 1600-byte host chunking)
        r = new SsldFrameReader(); int n = 0;
        for (int i = 0; i < f.Length; i++) n += r.Append(f, i, 1).Count;
        Check(n == 1, "1-byte chunked reassembly");

        // two frames in one buffer + garbage in front
        var problems = new List<string>();
        r = new SsldFrameReader(); r.Problem += problems.Add;
        byte[] two = new byte[5 + f.Length * 2];
        byte[] junk = System.Text.Encoding.ASCII.GetBytes("hello");
        Buffer.BlockCopy(junk, 0, two, 0, 5);
        Buffer.BlockCopy(f, 0, two, 5, f.Length);
        Buffer.BlockCopy(f, 0, two, 5 + f.Length, f.Length);
        got = r.Append(two, 0, two.Length);
        Check(got.Count == 2 && problems.Count == 1, "resync past garbage, 2 frames (" + got.Count + " msgs, " + problems.Count + " problem)");

        // version mismatch surfaces as BadVersionVerb with the request id
        byte[] v2 = (byte[])f.Clone(); v2[4] = 2;
        got = new SsldFrameReader().Append(v2, 0, v2.Length);
        Check(got.Count == 1 && got[0].Verb == SsldFrameReader.BadVersionVerb && got[0].RequestId == 42, "bad version detected");

        // oversize length is rejected, not waited on
        byte[] big = (byte[])f.Clone(); big[15] = 0x7F;
        problems.Clear(); r = new SsldFrameReader(); r.Problem += problems.Add;
        r.Append(big, 0, big.Length);
        Check(problems.Count >= 1, "oversize length rejected");

        var e = SsldMessage.Error(7, SsldError.UnknownKey, "unknown key 'foo'");
        got = new SsldFrameReader().Append(SsldProtocol.Encode(e), 0, SsldProtocol.Encode(e).Length);
        Check(got.Count == 1 && got[0].ErrorCode == 2 && got[0].ErrorMessage == "unknown key 'foo'" && !got[0].IsOk, "error response parse");

        Console.WriteLine(_fails == 0 ? "ALL PASS" : _fails + " FAILED");
        return _fails == 0 ? 0 : 1;
    }
}
