using System;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;

namespace SoftSled.HostSetup {

    /// <summary>
    /// Single-window host setup utility. Detects the current install state,
    /// and lets the user Install (replace Mcx2Prov.exe + import the CA cert)
    /// or Uninstall (restore the original Mcx2Prov.exe from backup + remove
    /// the CA cert), with the SoftSled relay as an option — both run on a background thread and stream into a log.
    /// </summary>
    internal sealed class MainForm : Form {

        private readonly Label   _lblMcx;
        private readonly Label   _lblCert;
        private readonly Label   _lblRelay;
        private readonly Label   _summary;
        private readonly CheckBox _relayOption;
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
            ClientSize = new Size(660, 640);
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
            _summary = new Label {
                AutoSize = false, Location = new Point(20, 250), Size = new Size(620, 22),
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
            };

            _relayOption = new CheckBox {
                Text = "Install the SoftSled relay (optional). It makes Media Center's screens much faster on " +
                       "extenders that use Wi-Fi. To remove it later, untick this and click Re-install.",
                AutoSize = false, Location = new Point(23, 276), Size = new Size(617, 40),
                CheckAlign = ContentAlignment.TopLeft, TextAlign = ContentAlignment.TopLeft,
            };

            _log = new TextBox {
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                BackColor = Color.FromArgb(245, 245, 245),
                Font = new Font("Consolas", 9f),
                Location = new Point(20, 328),
                Size = new Size(620, 244),
                TabStop = false,
            };

            _installButton = new Button {
                Text = "Install", Location = new Point(300, 584), Size = new Size(96, 28),
            };
            _installButton.Click += InstallButton_Click;

            _uninstallButton = new Button {
                Text = "Uninstall", Location = new Point(404, 584), Size = new Size(112, 28),
            };
            _uninstallButton.Click += UninstallButton_Click;

            _closeButton = new Button {
                Text = "Close", Location = new Point(524, 584), Size = new Size(114, 28),
            };
            _closeButton.Click += (s, e) => Close();

            Controls.Add(heading);
            Controls.Add(intro);
            Controls.Add(statusHeading);
            Controls.Add(_lblMcx);
            Controls.Add(_lblCert);
            Controls.Add(_lblRelay);
            Controls.Add(_summary);
            Controls.Add(_relayOption);
            Controls.Add(_log);
            Controls.Add(_installButton);
            Controls.Add(_uninstallButton);
            Controls.Add(_closeButton);

            Load += (s, e) => {
                RefreshState();
                // Suggest the relay on a new setup. On a PC that is already set
                // up, start from what it has, so Re-install changes nothing extra.
                _relayOption.Checked = RelayActions.IsInstalled()
                    || !(SetupActions.IsMcx2ProvInstalled() && SetupActions.IsCaCertInstalled());
            };
        }

        // ---- State detection ------------------------------------------

        private void RefreshState() {
            bool admin  = SetupActions.IsAdministrator();
            bool mcx    = SetupActions.IsMcx2ProvInstalled();
            bool backup = SetupActions.HasMcx2ProvBackup();
            bool cert   = SetupActions.IsCaCertInstalled();
            bool relay  = RelayActions.IsInstalled();
            bool relayUp = relay && RelayActions.IsAnswering();

            SetStatusLabel(_lblMcx,  "Patched Mcx2Prov.exe:",    mcx,  mcx  ? "Installed" : "Not installed");
            SetStatusLabel(_lblCert, "SoftSled CA certificate:", cert, cert ? "Trusted in root store" : "Not present");
            SetStatusLabel(_lblRelay, "SoftSled relay:", relayUp,
                           relayUp ? "Running" : relay ? "Installed, but not running" : "Not installed (optional)");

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
            _installButton.Text      = (mcx && cert) ? "Re-install" : "Install";
            // Anything to undo? the patch, a backup we could restore, the cert or the relay.
            _uninstallButton.Enabled = admin && (mcx || backup || cert || relay);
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
                     _relayOption.Checked ? RelayActions.Install : (Func<Action<string>, bool>)RemoveRelayIfInstalled);
        }

        private void UninstallButton_Click(object sender, EventArgs e) {
            RunAsync("Uninstalling SoftSled host setup...",
                     SetupActions.RestoreMcx2Prov,
                     SetupActions.RemoveCaCertificate,
                     RemoveRelayIfInstalled);
        }

        private static bool RemoveRelayIfInstalled(Action<string> log) {
            return !RelayActions.IsInstalled() || RelayActions.Remove(log);
        }

        private void RunAsync(string startMessage, params Func<Action<string>, bool>[] steps) {
            _installButton.Enabled = false;
            _uninstallButton.Enabled = false;
            _relayOption.Enabled = false;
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
