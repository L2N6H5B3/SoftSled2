// SoftSled Features: an add-in for Windows Media Center. Its first feature is Extender Apps:
// starting applications on the SoftSled extender from Media Center.
//
// One add-in class, several entry points told apart by their `context`:
//   launch:<id>   a Start-menu strip tile: start that app on the extender PC
//   allapps / ""  the "All apps" strip tile, or Extras: the MCML All-apps page
// (The strip itself is maintained per user by SyncAddIn, a background entry
// point.)
//
// Runs on the WMC host inside the extender's session (ehExtHost), so
// SsldClient.TryOpen() opens SSLDCMD for that session. On any other kind of
// extender, or on the host's own screen, the channel doesn't exist and the
// add-in says so.
//
// C# 3 / .NET 3.5: built ON THE HOST by build.cmd with the in-box compiler,
// against the host's own Microsoft.MediaCenter(.UI).dll (Win7 = 6.1, Win8.1 =
// 6.3; a binary built against one doesn't load on the other).

using System;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.MediaCenter;
using Microsoft.MediaCenter.Hosting;
using SoftSled.Components.VirtualChannel;
using SoftSled.Host;

[assembly: AssemblyTitle("SoftSled Features")]
[assembly: AssemblyVersion("1.3.0.0")]

namespace SoftSled.WmcAddIn {

    public class AppsAddIn : IAddInModule, IAddInEntryPoint {

        private const string Caption = "Extender Apps";
        private const string PageUrl = "resx://SoftSled.WmcAddIn/SoftSled.WmcAddIn.Resources/AllApps";

        // Keeps the page session alive while the All-apps page is shown.
        private static HistoryOrientedPageSession _session;

        private string _context = "";

        public void Initialize(Dictionary<string, object> appInfo, Dictionary<string, object> entryPointInfo) {
            // The registration's context="..." arrives here; key casing isn't
            // documented, so match it case-insensitively.
            if (entryPointInfo != null) {
                foreach (KeyValuePair<string, object> kv in entryPointInfo) {
                    if (string.Equals(kv.Key, "context", StringComparison.OrdinalIgnoreCase) && kv.Value != null)
                        _context = kv.Value.ToString();
                }
            }
        }

        public void Uninitialize() { }

        public void Launch(AddInHost host) {
            try {
                if (_context.StartsWith("launch:", StringComparison.OrdinalIgnoreCase)) {
                    LaunchApp(_context.Substring(7), null);
                    return;
                }
                ShowAllApps(host);
            } catch (Exception ex) {
                AddInLog.Write("launch (" + _context + ") failed: " + ex);
                Message("Something went wrong talking to SoftSled:\n" + ex.Message);
            }
        }

        private static void ShowAllApps(AddInHost host) {
            List<CatalogApp> apps;
            using (SsldClient client = OpenOrExplain()) {
                if (client == null) return;
                client.Hello("SoftSled Features");
                apps = AppCatalog.Load(client);
            }
            if (apps.Count == 0) {
                Message("No applications are set up on this extender yet.\n" +
                        "On the SoftSled PC, open Settings > Apps and choose Add application.");
                return;
            }

            if (host.ApplicationContext != null) host.ApplicationContext.SingleInstance = true;
            _session = new HistoryOrientedPageSession();
            var props = new Dictionary<string, object>();
            props["Page"] = new AllAppsPage(apps);
            _session.GoToPage(PageUrl, props);
        }

        /// <summary>Start app <paramref name="id"/> on the extender. Safe on any
        /// thread. <paramref name="name"/> is only used in error text.</summary>
        public static void LaunchApp(string id, string name) {
            try {
                using (SsldClient client = OpenOrExplain()) {
                    if (client == null) return;
                    SsldMessage r = client.Request("action", "name", "app.launch", "id", id);
                    if (r.IsOk) {
                        AddInLog.Write("launched " + id + " (" + r.Get("name") + ")");
                        return;
                    }
                    AddInLog.Write("launch " + id + " refused: " + r.Verb);
                    Message("Couldn't start " + (name ?? r.Get("name") ?? "the application") + ":\n" + r.ErrorMessage);
                }
            } catch (Exception ex) {
                AddInLog.Write("launch " + id + " failed: " + ex);
                Message("Couldn't reach SoftSled:\n" + ex.Message);
            }
        }

        private static SsldClient OpenOrExplain() {
            SsldClient c = SsldClient.TryOpen();
            if (c == null) {
                if (SsldClient.LastOpenError == SsldClient.ErrorBusy)
                    Message("SoftSled is busy updating the Extender Apps row.\nPlease try again in a moment.");
                else
                    Message("Extender Apps works only on a SoftSled extender.\n" +
                            "(This screen isn't one, or SoftSled is too old. Code " + SsldClient.LastOpenError + ")");
                return null;
            }
            c.Problem += delegate(string p) { AddInLog.Write("channel: " + p); };
            return c;
        }

        private static void Message(string text) {
            try {
                AddInHost.Current.MediaCenterEnvironment.Dialog(text, Caption, DialogButtons.Ok, 0, true);
            } catch (Exception ex) {
                AddInLog.Write("dialog failed: " + ex.Message + " (text: " + text + ")");
            }
        }
    }
}
