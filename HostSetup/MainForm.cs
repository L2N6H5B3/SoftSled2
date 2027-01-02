using System;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;

namespace SoftSled.HostSetup {

    /// <summary>
    /// Single-window host setup utility. Detects the current install state,
    /// and lets the user Install (patch Mcx2Prov.exe + import the CA cert)
    /// or Uninstall (undo the Mcx2Prov.exe patch in place + remove
    /// the CA cert), with the SoftSled relay,
    /// the SoftSled Features add-in and Windows 11 pairing as options — both run on a background thread and stream into a log.
    /// </summary>
    internal sealed class MainForm : Form {

        private readonly Label   _lblMcx;
        private readonly Label   _lblCert;
        private readonly Label   _lblRelay;
        private readonly Label   _lblAddIn;
        private readonly Label   _lblWin11;
        private readonly Label   _lblTermsrv;
        private readonly Label   _lblMonitor;
        private readonly Label   _summary;
        private readonly CheckBox _relayOption;
        private readonly CheckBox _addInOption;
        private readonly CheckBox _win11Option;
        private readonly CheckBox _monitorOption;
        private readonly Button  _installButton;
        private readonly Button  _uninstallButton;
        private readonly Button  _closeButton;
        private readonly TextBox _log;

        public MainForm() {
            Text = "SoftSled Host Setup";
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ClientSize = new Size(660, 772);
            Font = new Font("Segoe UI", 9f);
            BackColor = Color.White;

            var heading = new Label {
                Text = "Windows Media Center Host Setup",
                Font = new Font("Segoe UI Light", 18f),
                AutoSize = false,
                TextAlign = ContentAlignment.MiddleLeft,
                Location = new Point(20, 16),
                Size = new Size(620, 34),
            };

            var intro = new Label {
                Text =
                    "This tool prepares this PC (the Windows Media Center host) so SoftSled can pair " +
                    "with it. It patches  %WINDIR%\\ehome\\Mcx2Prov.exe  in place (one byte, backing up " +
                    "the original first) to skip the CRL check that SoftSled's certificates would fail, " +
                    "and imports the SoftSled CA certificate into the Local Machine Trusted Root store. " +
                    "Uninstall reverses everything. Run this on the Media Center PC, not the device running " +
                    "SoftSled.",
                AutoSize = false,
                Location = new Point(20, 54),
                Size = new Size(620, 92),
            };

            var statusHeading = new Label {
                Text = "Current status",
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                AutoSize = false,
                Location = new Point(20, 150),
                Size = new Size(620, 20),
            };

            _lblMcx = new Label {
                AutoSize = false, Location = new Point(20, 174), Size = new Size(620, 22),
            };
            _lblCert = new Label {
                AutoSize = false, Location = new Point(20, 198), Size = new Size(620, 22),
            };
            _lblRelay = new Label {
                AutoSize = false, Location = new Point(20, 222), Size = new Size(620, 22),
            };
            _lblAddIn = new Label {
                AutoSize = false, Location = new Point(20, 246), Size = new Size(620, 22),
            };
            _lblWin11 = new Label {
                AutoSize = false, Location = new Point(20, 270), Size = new Size(620, 22),
            };
            _lblTermsrv = new Label {
                AutoSize = false, Location = new Point(20, 294), Size = new Size(620, 22),
            };
            _lblMonitor = new Label {
                AutoSize = false, Location = new Point(20, 318), Size = new Size(620, 22),
            };
            _summary = new Label {
                AutoSize = false, Location = new Point(20, 346), Size = new Size(620, 22),
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
            };

            _relayOption = new CheckBox {
                Text = "Install the SoftSled relay (optional). It makes Media Center's screens much faster on " +
                       "extenders that use Wi-Fi. To remove it later, untick this and click Re-install.",
                AutoSize = false, Location = new Point(23, 374), Size = new Size(617, 40),
                CheckAlign = ContentAlignment.TopLeft, TextAlign = ContentAlignment.TopLeft,
            };

            _addInOption = new CheckBox {
                Text = "Install the SoftSled Features WMC Add-in (optional). It lets you start apps on your " +
                       "extender from Media Center. To remove it later, untick this and click Re-install.",
                AutoSize = false, Location = new Point(23, 416), Size = new Size(617, 40),
                CheckAlign = ContentAlignment.TopLeft, TextAlign = ContentAlignment.TopLeft,
            };

            _win11Option = new CheckBox {
                Text = "Enable Extender pairing for Windows 11 (optional). It adds a driver and its signing " +
                       "certificate, a registry value, and patches Terminal Services (termsrv.dll) so the " +
                       "extender's session is allowed. To remove it later, untick this and click Re-install.",
                AutoSize = false, Location = new Point(23, 458), Size = new Size(617, 54),
                CheckAlign = ContentAlignment.TopLeft, TextAlign = ContentAlignment.TopLeft,
            };

            _monitorOption = new CheckBox {
                Text = "Watch for Windows updates that undo the Terminal Services patch (optional). Installs a " +
                       "small tray app that starts at sign-in and shows a notification, with an option to " +
                       "reapply, if an update reverts the patch. To remove it later, untick this and click Re-install.",
                AutoSize = false, Location = new Point(23, 514), Size = new Size(617, 54),
                CheckAlign = ContentAlignment.TopLeft, TextAlign = ContentAlignment.TopLeft,
            };

            _log = new TextBox {
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                BackColor = Color.FromArgb(245, 245, 245),
                Font = new Font("Consolas", 9f),
                Location = new Point(20, 574),
                Size = new Size(620, 140),
                TabStop = false,
            };

            _installButton = new Button {
                Text = "Install", Location = new Point(300, 724), Size = new Size(96, 28),
            };
            _installButton.Click += InstallButton_Click;

            _uninstallButton = new Button {
                Text = "Uninstall", Location = new Point(404, 724), Size = new Size(112, 28),
            };
            _uninstallButton.Click += UninstallButton_Click;

            _closeButton = new Button {
                Text = "Close", Location = new Point(524, 724), Size = new Size(114, 28),
            };
            _closeButton.Click += (s, e) => Close();

            Controls.Add(heading);
            Controls.Add(intro);
            Controls.Add(statusHeading);
            Controls.Add(_lblMcx);
            Controls.Add(_lblCert);
            Controls.Add(_lblRelay);
            Controls.Add(_lblAddIn);
            Controls.Add(_lblWin11);
            Controls.Add(_lblTermsrv);
            Controls.Add(_lblMonitor);
            Controls.Add(_summary);
            Controls.Add(_relayOption);
            Controls.Add(_addInOption);
            Controls.Add(_win11Option);
            Controls.Add(_monitorOption);
            Controls.Add(_log);
            Controls.Add(_installButton);
            Controls.Add(_uninstallButton);
            Controls.Add(_closeButton);

            Load += (s, e) => {
                RefreshState();
                // Suggest every option on a new setup. On a PC that is already set
                // up, start from what it has, so Re-install changes nothing extra.
                bool newSetup = !(SetupActions.IsMcx2ProvInstalled() &&
                                  (SetupActions.IsCaCertInstalled() || SetupActions.HasRetiredCa()));
                _relayOption.Checked = newSetup || RelayActions.IsInstalled();
                _addInOption.Checked = newSetup || AddInActions.IsPresent();
                _win11Option.Checked = Windows11Actions.IsWindows11() && (newSetup || Windows11Actions.IsDriverInstalled());
                _monitorOption.Checked = Windows11Actions.IsWindows11() &&
                                         (newSetup || TermsrvMonitorActions.IsInstalled());
            };
        }

        // ---- State detection ------------------------------------------

        private void RefreshState() {
            bool admin  = SetupActions.IsAdministrator();
            bool mcx    = SetupActions.IsMcx2ProvInstalled();
            bool cert   = SetupActions.IsCaCertInstalled();
            bool oldCert = SetupActions.HasRetiredCa();
            bool relay  = RelayActions.IsInstalled();
            bool relayUp = relay && RelayActions.IsAnswering();
            bool addIn  = AddInActions.IsPresent();
            bool addInOk = AddInActions.IsInstalled();
            bool win11   = Windows11Actions.IsWindows11();
            bool driver  = Windows11Actions.IsDriverInstalled();
            bool win11Ok = Windows11Actions.IsInstalled();
            bool termsrvPatched = win11 && TermsrvActions.IsPatched();
            bool monitorOn = TermsrvMonitorActions.IsInstalled();

            SetStatusLabel(_lblMcx,  "Patched Mcx2Prov.exe:",    mcx,  mcx  ? "Installed" : "Not installed");
            SetStatusLabel(_lblCert, "SoftSled CA certificate:", cert && !oldCert,
                           oldCert ? "Older one trusted, install again to replace it"
                                   : cert ? "Trusted in root store" : "Not present");
            SetStatusLabel(_lblRelay, "SoftSled relay:", relayUp,
                           relayUp ? "Running" : relay ? "Installed, but not running" : "Not installed (optional)");
            SetStatusLabel(_lblAddIn, "SoftSled Features WMC Add-in:", addInOk,
                           addInOk ? "Installed" : addIn ? "Partly installed" : "Not installed (optional)");
            SetStatusLabel(_lblWin11, "Extender pairing for Windows 11:", win11Ok,
                           win11Ok ? "Enabled" : driver ? "Partly enabled" : win11 ? "Not enabled (optional)"
                                   : "Not needed on this version of Windows");
            SetStatusLabel(_lblTermsrv, "Terminal Services patch:", termsrvPatched, TermsrvActions.StatusText());
            SetStatusLabel(_lblMonitor, "Patch monitor (tray):", monitorOn,
                           !win11 ? "Not needed on this version of Windows"
                                  : monitorOn ? "Installed" : "Not installed (optional)");

            if (!admin) {
                _summary.ForeColor = Color.Firebrick;
                _summary.Text = "NOT running as administrator — actions will fail. Re-launch as admin.";
            } else if (mcx && cert) {
                _summary.ForeColor = Color.ForestGreen;
                _summary.Text = "This PC is set up for SoftSled.";
            } else if (!mcx && !cert) {
                _summary.ForeColor = Color.DimGray;
                _summary.Text = "Not set up yet.";
            } else {
                _summary.ForeColor = Color.DarkOrange;
                _summary.Text = "Partially set up.";
            }

            _installButton.Enabled   = admin;
            _relayOption.Enabled     = admin;
            _addInOption.Enabled     = admin;
            _win11Option.Enabled     = admin && win11;
            _monitorOption.Enabled   = admin && win11;
            _installButton.Text      = (mcx && cert) ? "Re-install" : "Install";
            // Anything to undo? the patch, the cert or an option.
            _uninstallButton.Enabled = admin && (mcx || cert || oldCert || relay || addIn
                                                 || driver || termsrvPatched || TermsrvActions.HasBackup()
                                                 || monitorOn);
            _closeButton.Enabled     = true;
        }

        private static void SetStatusLabel(Label l, string name, bool ok, string state) {
            l.Text = "    " + name + "   " + state;
            l.ForeColor = ok ? Color.ForestGreen : Color.FromArgb(110, 110, 110);
        }

        // ---- Actions --------------------------------------------------

        private void InstallButton_Click(object sender, EventArgs e) {
            RunAsync("Installing SoftSled host setup...",
                     SetupActions.PatchMcx2Prov,
                     SetupActions.ImportCaCertificate,
                     _relayOption.Checked ? RelayActions.Install : (Func<Action<string>, bool>)RemoveRelayIfInstalled,
                     _addInOption.Checked ? AddInActions.Install : (Func<Action<string>, bool>)RemoveAddInIfPresent,
                     _win11Option.Checked ? Windows11Actions.Install : (Func<Action<string>, bool>)RemoveWin11IfInstalled,
                     _monitorOption.Checked ? TermsrvMonitorActions.Install : (Func<Action<string>, bool>)RemoveMonitorIfInstalled);
        }

        private void UninstallButton_Click(object sender, EventArgs e) {
            RunAsync("Uninstalling SoftSled host setup...",
                     SetupActions.UnpatchMcx2Prov,
                     SetupActions.RemoveCaCertificate,
                     RemoveRelayIfInstalled,
                     RemoveAddInIfPresent,
                     RemoveMonitorIfInstalled,
                     RemoveWin11IfInstalled);
        }

        private static bool RemoveRelayIfInstalled(Action<string> log) {
            return !RelayActions.IsInstalled() || RelayActions.Remove(log);
        }

        private static bool RemoveAddInIfPresent(Action<string> log) {
            return !AddInActions.IsPresent() || AddInActions.Remove(log);
        }

        private static bool RemoveWin11IfInstalled(Action<string> log) {
            // "Anything to undo" now covers the termsrv patch, so unticking the
            // Win11 option reverts it even when the driver was never added.
            bool anything = Windows11Actions.IsDriverInstalled()
                            || TermsrvActions.IsPatched() || TermsrvActions.HasBackup();
            return !anything || Windows11Actions.Remove(log);
        }

        private static bool RemoveMonitorIfInstalled(Action<string> log) {
            return !TermsrvMonitorActions.IsInstalled() || TermsrvMonitorActions.Remove(log);
        }

        private void RunAsync(string startMessage, params Func<Action<string>, bool>[] steps) {
            _installButton.Enabled = false;
            _uninstallButton.Enabled = false;
            _relayOption.Enabled = false;
            _addInOption.Enabled = false;
            _win11Option.Enabled = false;
            _monitorOption.Enabled = false;
            _closeButton.Enabled = false;
            _log.Clear();
            Log(startMessage);
            Log("");

            ThreadPool.QueueUserWorkItem(_ => {
                bool all = true;
                foreach (var step in steps) {
                    bool ok = false;
                    try { ok = step(Log); }
                    catch (Exception ex) { Log("    UNEXPECTED ERROR: " + ex.Message); }
                    all &= ok;
                    Log("");
                }
                Log(all ? "Done." : "Finished with errors — see the messages above.");

                BeginInvoke(new Action(RefreshState));
            });
        }

        /// <summary>Append a line to the log box (thread-safe).</summary>
        private void Log(string line) {
            if (InvokeRequired) {
                BeginInvoke(new Action<string>(Log), line);
                return;
            }
            _log.AppendText(line + Environment.NewLine);
        }
    }
}
