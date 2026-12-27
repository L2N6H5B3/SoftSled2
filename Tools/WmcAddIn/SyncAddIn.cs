// Background entry point: runs when Media Center starts in a session. In a
// SoftSled extender session it fills the "Extender Apps" Start-menu strip with
// that extender's apps. Anywhere else (host console, Xbox extender) SSLDCMD
// isn't there and it does nothing.
//
// How the strip is put together (learned on Win7 SP1, see diagnose.ps1):
//   * Win7 builds Start-menu strips ONLY from the all-users list
//     HKLM\...\Media Center\Start Menu\Applications\{app}. install.ps1
//     registers the (empty) "Extender Apps" strip there once.
//   * The tiles may be PER USER: entry points + "Custom Start Menu\<cat>"
//     category entries under HKCU\...\Media Center\Extensibility. Each
//     extender session is its own Mcx user, so each extender gets its own
//     tiles. This class writes exactly the keys RegisterMCEApp writes for a
//     per-user registration — directly, because RegisterApplication pops an
//     "install this extra?" prompt on every change.
//   * Tile order = TimeStamp order (Recorded TV HD's tiles are base+0..3).
//
// Strip rules (max 5 tiles per custom strip):
//   candidates = apps marked "Show on Start menu", or all apps if none are
//   if every app fits (all candidates == all apps and <= 5): show them all
//   else: first 4 candidates + an "All apps" tile (the MCML page)
//
// Media Center reads the Start menu at startup; we also signal its refresh
// event, which may make changes show sooner.
//
// C# 3 / .NET 3.5.

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.MediaCenter.Hosting;
using Microsoft.Win32;
using SoftSled.Host;

namespace SoftSled.WmcAddIn {

    public class SyncAddIn : IAddInModule, IAddInEntryPoint {

        public const int MaxTiles = 5;
        public const string StripAppId = "{d6a1f6b2-5c1e-4a0f-9a59-3f1c2b7e8d41}";
        public const string StripCategory = @"Custom Start Menu\SoftSledApps";
        public const string StripTitle = "Extender Apps";

        private const string ExtKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Media Center\Extensibility";
        private const string StartMenuAppKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Media Center\Start Menu\Applications\" + StripAppId;
        private const string RefreshEvent = "Media Center Refresh Extensibility Applications";

        private class Tile {
            public string Guid, Title, Description, Focus, Inactive, Context;
        }

        public void Initialize(Dictionary<string, object> appInfo, Dictionary<string, object> entryPointInfo) { }
        public void Uninitialize() { }

        public void Launch(AddInHost host) {
            try {
                Sync();
            } catch (Exception ex) {
                AddInLog.Write("sync failed: " + ex);
            }
        }

        private static void Sync() {
            // The channel can lag Media Center's startup slightly; retry briefly.
            SsldClient client = null;
            for (int i = 0; i < 5 && client == null; i++) {
                client = SsldClient.TryOpen();
                if (client == null && SsldClient.LastOpenError == SsldClient.ErrorBusy) {
                    AddInLog.Write("sync: channel busy for 30 s - skipped this time");
                    return;
                }
                if (client == null) Thread.Sleep(1000);
            }
            if (client == null) return;   // not a SoftSled session
            client.Problem += delegate(string p) { AddInLog.Write("sync channel: " + p); };
            DateTime started = DateTime.Now;

            using (client) {
                client.Hello("SoftSled Features sync");
                List<CatalogApp> apps = AppCatalog.Load(client);

                var candidates = new List<CatalogApp>();
                foreach (CatalogApp a in apps) if (a.Favourite) candidates.Add(a);
                if (candidates.Count == 0) candidates.AddRange(apps);

                bool needAll = candidates.Count < apps.Count || apps.Count > MaxTiles;
                var tiles = new List<Tile>();
                for (int i = 0; i < candidates.Count && tiles.Count < (needAll ? MaxTiles - 1 : MaxTiles); i++) {
                    CatalogApp a = candidates[i];
                    tiles.Add(MakeTile("tile:" + a.Id, a.Name, "Start " + a.Name + " on this extender",
                                       a.FocusPath, a.InactivePath, "launch:" + a.Id));
                }
                CatalogApp allTile = null;
                if (needAll) {
                    allTile = AppCatalog.LoadAllAppsTile(client);
                    tiles.Add(MakeTile("tile:" + AppCatalog.AllAppsId, "All apps", "All apps on this extender",
                                       allTile.FocusPath, allTile.InactivePath, "allapps"));
                }

                bool changed = Apply(tiles);

                var keep = new List<string>();
                foreach (CatalogApp a in apps) { keep.Add(a.FocusPath); keep.Add(a.InactivePath); }
                if (allTile != null) { keep.Add(allTile.FocusPath); keep.Add(allTile.InactivePath); }
                AppCatalog.Prune(keep);

                AddInLog.Write("sync: " + apps.Count + " app(s), strip = " + tiles.Count + " tile(s)" +
                               (allTile != null ? " incl. All apps" : "") + (changed ? " (updated)" : " (unchanged)") +
                               " in " + (int)(DateTime.Now - started).TotalMilliseconds + " ms");
            }
        }

        private static Tile MakeTile(string key, string title, string desc, string focus, string inactive, string context) {
            var t = new Tile();
            t.Guid = StableGuid(key);
            t.Title = title;
            t.Description = desc;
            t.Focus = focus;
            t.Inactive = inactive;
            t.Context = context;
            return t;
        }

        /// <summary>Write this user's tiles (replacing ours from before). Returns
        /// false when nothing changed since the last run.</summary>
        private static bool Apply(List<Tile> tiles) {
            string addin = "SoftSled.WmcAddIn.AppsAddIn, " + typeof(SyncAddIn).Assembly.FullName;

            var sig = new StringBuilder(StripTitle).Append('|').Append(addin);
            foreach (Tile t in tiles)
                sig.Append('|').Append(t.Guid).Append(t.Title).Append(t.Focus).Append(t.Inactive).Append(t.Context);
            string statePath = Path.Combine(AppCatalog.RootDir, "strip.state");
            if (File.Exists(statePath) && File.ReadAllText(statePath) == sig.ToString()) return false;

            int ts = MediaCenterTimeStamp();
            using (RegistryKey ext = Registry.CurrentUser.CreateSubKey(ExtKey)) {
                // Remove our previous tiles (category entries name the entry points).
                using (RegistryKey cat = ext.OpenSubKey(@"Categories\" + StripCategory)) {
                    if (cat != null) {
                        foreach (string ep in cat.GetSubKeyNames()) DeleteTree(ext, @"Entry Points\" + ep);
                    }
                }
                DeleteTree(ext, @"Categories\" + StripCategory);

                if (tiles.Count == 0) {
                    DeleteTree(ext, @"Applications\" + StripAppId);
                    DeleteTree(Registry.CurrentUser, StartMenuAppKey);
                } else {
                    using (RegistryKey app = ext.CreateSubKey(@"Applications\" + StripAppId)) {
                        app.SetValue("Title", StripTitle, RegistryValueKind.String);
                        app.SetValue("CompanyName", "SoftSled", RegistryValueKind.String);
                    }
                    for (int i = 0; i < tiles.Count; i++) {
                        Tile t = tiles[i];
                        using (RegistryKey ep = ext.CreateSubKey(@"Entry Points\" + t.Guid)) {
                            ep.SetValue("AppId", StripAppId, RegistryValueKind.String);
                            ep.SetValue("Title", t.Title, RegistryValueKind.String);
                            ep.SetValue("Description", t.Description, RegistryValueKind.String);
                            ep.SetValue("Context", t.Context, RegistryValueKind.String);
                            ep.SetValue("AddIn", addin, RegistryValueKind.String);
                            ep.SetValue("ImageUrl", t.Focus, RegistryValueKind.String);
                            ep.SetValue("InactiveImageUrl", t.Inactive, RegistryValueKind.String);
                            ep.SetValue("TimeStamp", ts + i, RegistryValueKind.DWord);
                        }
                        using (RegistryKey c = ext.CreateSubKey(@"Categories\" + StripCategory + @"\" + t.Guid)) {
                            c.SetValue("AppId", StripAppId, RegistryValueKind.String);
                            c.SetValue("TimeStamp", ts + i, RegistryValueKind.DWord);   // tile order
                        }
                    }
                    using (RegistryKey sm = Registry.CurrentUser.CreateSubKey(StartMenuAppKey)) {
                        sm.SetValue("Title", StripTitle, RegistryValueKind.String);
                        sm.SetValue("Category", StripCategory, RegistryValueKind.String);
                        sm.SetValue("OnStartMenu", "True", RegistryValueKind.String);
                        sm.SetValue("TimeStamp", ts, RegistryValueKind.DWord);
                    }
                }
            }

            File.WriteAllText(statePath, sig.ToString());
            try { File.Delete(Path.Combine(AppCatalog.RootDir, "strip.xml")); } catch { }   // pre-1.2 state
            AddInLog.Write("strip: wrote " + tiles.Count + " tile(s) for this user");
            SignalRefresh();
            return true;
        }

        private static void DeleteTree(RegistryKey root, string path) {
            try {
                using (RegistryKey k = root.OpenSubKey(path)) { if (k == null) return; }
                root.DeleteSubKeyTree(path);
            } catch (Exception ex) {
                AddInLog.Write("strip: couldn't delete " + path + ": " + ex.Message);
            }
        }

        /// <summary>Ask Media Center to re-read extensibility registrations
        /// (the event RegisterMCEApp uses). Best effort.</summary>
        private static void SignalRefresh() {
            try {
                using (EventWaitHandle e = EventWaitHandle.OpenExisting(RefreshEvent)) e.Set();
                AddInLog.Write("strip: signalled Media Center refresh");
            } catch (Exception ex) {
                AddInLog.Write("strip: refresh event not available (" + ex.GetType().Name + ") - shows on next connect");
            }
        }

        /// <summary>Media Center's registration TimeStamp: seconds since
        /// 2000-01-01 (matches the values RegisterMCEApp wrote on the host).</summary>
        private static int MediaCenterTimeStamp() {
            return (int)(DateTime.UtcNow - new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
        }

        /// <summary>Same GUID for the same key every time, so a re-run
        /// replaces tiles instead of piling up new ones.</summary>
        private static string StableGuid(string key) {
            using (MD5 md5 = MD5.Create()) {
                byte[] h = md5.ComputeHash(Encoding.UTF8.GetBytes("SoftSled.WmcAddIn:" + key));
                return new Guid(h).ToString("B");
            }
        }
    }
}
