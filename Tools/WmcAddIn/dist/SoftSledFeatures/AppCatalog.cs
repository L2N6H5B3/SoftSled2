// Shared by the background sync (Start-menu strip) and the All-apps page:
// fetches the app list from SoftSled over SSLDCMD and makes sure each app's
// focus/inactive tile PNGs are cached on the host, where Media Center (same
// user, same session) can load them by file path.
//
// Cache: %LOCALAPPDATA%\SoftSled\Tiles\<id>-<hash>-f.png / -i.png. Each
// extender session runs as its own Mcx user, so every extender gets its own
// cache (and its own strip). The hash comes from SoftSled and changes with the
// picture, so a new picture gets a new file name — Media Center caches images
// by URL and would otherwise keep showing the old one.
//
// C# 3 / .NET 3.5 (built on Win7 hosts with the in-box compiler).

using System;
using System.Collections.Generic;
using System.IO;
using SoftSled.Components.VirtualChannel;
using SoftSled.Host;

namespace SoftSled.WmcAddIn {

    public class CatalogApp {
        public string Id;
        public string Name;
        public bool Favourite;
        public string Hash;
        public string FocusPath;
        public string InactivePath;
    }

    public static class AppCatalog {

        public const string AllAppsId = "_all";   // SoftSled's pseudo id for the All-apps tile

        public static string RootDir {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SoftSled"); }
        }

        public static string TileDir { get { return Path.Combine(RootDir, "Tiles"); } }

        /// <summary>All apps in SoftSled's order, with tiles cached locally.</summary>
        public static List<CatalogApp> Load(SsldClient client) {
            SsldMessage r = client.RequestOk("apps");
            int count;
            if (!int.TryParse(r.Get("count"), out count)) count = 0;
            var apps = new List<CatalogApp>();
            for (int i = 0; i < count; i++) {
                string id = r.Get("app." + i + ".id");
                if (string.IsNullOrEmpty(id)) continue;
                string name = r.Get("app." + i + ".name");
                var a = new CatalogApp();
                a.Id = id;
                a.Name = string.IsNullOrEmpty(name) ? id : name;
                a.Favourite = r.Get("app." + i + ".fav") == "true";
                a.Hash = r.Get("app." + i + ".tile") ?? "";
                EnsureTiles(client, a);
                apps.Add(a);
            }
            return apps;
        }

        /// <summary>The "All apps" tile, cached like an app tile.</summary>
        public static CatalogApp LoadAllAppsTile(SsldClient client) {
            var a = new CatalogApp();
            a.Id = AllAppsId;
            a.Name = "All apps";
            a.Hash = "";   // filled from the tile response
            EnsureTiles(client, a);
            return a;
        }

        private static void EnsureTiles(SsldClient client, CatalogApp a) {
            Directory.CreateDirectory(TileDir);
            if (string.IsNullOrEmpty(a.Hash)) {
                // Unknown hash (All-apps tile): ask once, name by the reply's hash.
                SsldMessage probe = RequestTile(client, a.Id, "focus", 0);
                a.Hash = probe.Get("hash") ?? "x";
            }
            a.FocusPath = Path.Combine(TileDir, Safe(a.Id) + "-" + Safe(a.Hash) + "-f.png");
            a.InactivePath = Path.Combine(TileDir, Safe(a.Id) + "-" + Safe(a.Hash) + "-i.png");
            if (!File.Exists(a.FocusPath)) Download(client, a.Id, "focus", a.FocusPath);
            if (!File.Exists(a.InactivePath)) Download(client, a.Id, "inactive", a.InactivePath);
        }

        private static void Download(SsldClient client, string id, string variant, string path) {
            var ms = new MemoryStream();
            int offset = 0, total = -1;
            while (total < 0 || offset < total) {
                SsldMessage r = RequestTile(client, id, variant, offset);
                if (!int.TryParse(r.Get("total"), out total)) throw new InvalidOperationException("tile: bad total");
                byte[] chunk = Convert.FromBase64String(r.Get("data") ?? "");
                if (chunk.Length == 0 && offset < total) throw new InvalidOperationException("tile: empty chunk");
                ms.Write(chunk, 0, chunk.Length);
                offset += chunk.Length;
            }
            string tmp = path + ".tmp";
            File.WriteAllBytes(tmp, ms.ToArray());
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }

        // SoftSled renders tiles on its UI thread, which can be busy for a few
        // seconds while a session is starting (seen: >2 s), and the first
        // render of a picture/icon isn't instant either. Be patient.
        private const int TileTimeoutMs = 15000;

        private static SsldMessage RequestTile(SsldClient client, string id, string variant, int offset) {
            var req = new SsldMessage(SsldMessageType.Request, 0, "tile");
            req.Add("id", id).Add("variant", variant).Add("offset", offset.ToString());
            SsldMessage r = client.Send(req, TileTimeoutMs);
            if (!r.IsOk) throw new SsldException(r);
            return r;
        }

        /// <summary>Delete cached tiles no longer referenced by <paramref name="keep"/>.</summary>
        public static void Prune(List<string> keep) {
            try {
                if (!Directory.Exists(TileDir)) return;
                var set = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                foreach (string k in keep) set[k] = true;
                foreach (string f in Directory.GetFiles(TileDir, "*.png"))
                    if (!set.ContainsKey(f)) { try { File.Delete(f); } catch { } }
            } catch { }
        }

        private static string Safe(string s) {
            var sb = new System.Text.StringBuilder();
            foreach (char c in s) sb.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
            return sb.ToString();
        }
    }

    /// <summary>Tiny append-only log at %LOCALAPPDATA%\SoftSled\addin.log
    /// (per extender user) — the add-in has no other way to report.</summary>
    public static class AddInLog {
        private static readonly object Gate = new object();

        public static void Write(string msg) {
            try {
                lock (Gate) {
                    Directory.CreateDirectory(AppCatalog.RootDir);
                    string path = Path.Combine(AppCatalog.RootDir, "addin.log");
                    var fi = new FileInfo(path);
                    if (fi.Exists && fi.Length > 256 * 1024) fi.Delete();
                    File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + msg + Environment.NewLine);
                }
            } catch { }
        }
    }
}
