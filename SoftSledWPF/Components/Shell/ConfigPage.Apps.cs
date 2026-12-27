using SoftSled.Components.Apps;
using SoftSled.Components.Configuration;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SoftSledWPF.Components.Shell {

    /// <summary>
    /// "Apps" settings sub-view: the list of local applications the WMC host
    /// may launch on this PC through SSLDCMD (the SoftSled Features add-in).
    /// Rows are built in code like the Remote page. Edits persist immediately.
    /// </summary>
    public partial class ConfigPage {

        private void BuildAppsRows(string focusAppId = null) {
            if (_config == null) _config = SoftSledConfigManager.ReadConfig();
            if (_config.LaunchableApps == null) _config.LaunchableApps = new System.Collections.Generic.List<LaunchableApp>();
            AppsList.Children.Clear();

            var bodyStyle   = (Style)TryFindResource("WmcBodyStyle");
            var buttonStyle = (Style)TryFindResource("WmcButtonStyle");
            var checkStyle  = (Style)TryFindResource("WmcCheckBoxStyle");
            var subtleBrush = TryFindResource("WmcSubtleTextBrush") as Brush;

            if (_config.LaunchableApps.Count == 0) {
                AppsList.Children.Add(new TextBlock {
                    Style = bodyStyle,
                    Foreground = subtleBrush,
                    Margin = new Thickness(10, 8, 0, 0),
                    TextWrapping = TextWrapping.Wrap,
                    Text = "No applications yet. Choose Add application to pick a program, shortcut or script.",
                });
                return;
            }

            Button focusTarget = null;
            foreach (var app in _config.LaunchableApps) {
                // Each line is its own panel: a spanning line in one shared Grid
                // feeds its (long, untrimmed) desired width into the Auto
                // columns and squeezes the name box to nothing.
                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                // Line 1: name (editable) | Test | Remove
                var name = MakeTextBox(app.Name, 20);
                name.ToolTip = "Name shown in Media Center";
                name.LostFocus += (s, e) => {
                    string v = name.Text.Trim();
                    if (v.Length == 0) { name.Text = app.Name; return; }
                    if (v != app.Name) { app.Name = v; SaveAppsConfig(); }
                };
                Grid.SetColumn(name, 0);
                row.Children.Add(name);

                var minimize = new CheckBox {
                    Style = checkStyle,
                    Content = "Step aside while running",
                    IsChecked = app.MinimizeSoftSled,
                    Margin = new Thickness(14, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                minimize.Click += (s, e) => { app.MinimizeSoftSled = minimize.IsChecked == true; SaveAppsConfig(); };

                var test = new Button {
                    Style = buttonStyle, Content = "Test", MinWidth = 100,
                    Margin = new Thickness(8, 0, 0, 0), Tag = app.Id,
                };
                test.Click += OnAppTestClick;
                Grid.SetColumn(test, 1);
                row.Children.Add(test);

                var remove = new Button {
                    Style = buttonStyle, Content = "Remove", MinWidth = 110,
                    Margin = new Thickness(8, 0, 0, 0), Tag = app.Id,
                };
                remove.Click += OnAppRemoveClick;
                Grid.SetColumn(remove, 2);
                row.Children.Add(remove);

                // Line 2: path | arguments (editable)
                var line2 = new Grid { Margin = new Thickness(0, 6, 0, 0) };
                line2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                line2.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                line2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
                bool missing = !AppLauncher.IsUrl(app.Path) && !File.Exists(app.Path ?? "");
                var path = new TextBlock {
                    Style = bodyStyle,
                    Foreground = missing ? Brushes.OrangeRed : subtleBrush,
                    FontSize = 14,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextWrapping = TextWrapping.NoWrap,   // WmcBodyStyle wraps; we want one trimmed line
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Text = (missing ? "(not found) " : "") + app.Path,
                    ToolTip = app.Path,
                };
                Grid.SetColumn(path, 0);
                line2.Children.Add(path);
                var argsLabel = new TextBlock {
                    Style = bodyStyle, Foreground = subtleBrush, FontSize = 14,
                    Text = "Arguments", Margin = new Thickness(16, 0, 8, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(argsLabel, 1);
                line2.Children.Add(argsLabel);
                var args = MakeTextBox(app.Arguments ?? "", 14);
                args.LostFocus += (s, e) => {
                    if (args.Text != (app.Arguments ?? "")) { app.Arguments = args.Text; SaveAppsConfig(); }
                };
                Grid.SetColumn(args, 2);
                line2.Children.Add(args);


                // Line 3: Start-menu favourite | step aside
                var line3 = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
                var fav = new CheckBox {
                    Style = checkStyle,
                    Content = "Show on Start menu",
                    IsChecked = app.Favourite,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                fav.Click += (s, e) => { app.Favourite = fav.IsChecked == true; SaveAppsConfig(); };
                line3.Children.Add(fav);
                line3.Children.Add(minimize);

                // Left column: tile preview (what Media Center shows when it's
                // selected) with the picture buttons under it.
                var left = new StackPanel { Width = 192, Margin = new Thickness(10, 10, 6, 10) };
                var pick = new Button {
                    Style = buttonStyle, Content = "Choose picture",
                    Margin = new Thickness(0, 8, 0, 0), Tag = app.Id,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                };
                pick.Click += OnAppPictureClick;
                Button clear = null;
                if (!string.IsNullOrWhiteSpace(app.ThumbnailPath)) {
                    clear = new Button {
                        Style = buttonStyle, Content = "Use icon",
                        Margin = new Thickness(0, 6, 0, 0), Tag = app.Id,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                    };
                    clear.Click += OnAppPictureClearClick;
                }

                var outer = new Grid();
                outer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                outer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var preview = new Image { Width = 192, Height = 108, Stretch = Stretch.UniformToFill };
                try { preview.Source = AppTileRenderer.GetPreview(app); } catch { }
                left.Children.Add(preview);
                left.Children.Add(pick);
                if (clear != null) left.Children.Add(clear);
                outer.Children.Add(left);
                var lines = new StackPanel { Margin = new Thickness(10, 6, 0, 10) };
                lines.Children.Add(row);
                lines.Children.Add(line2);
                lines.Children.Add(line3);
                Grid.SetColumn(lines, 1);
                outer.Children.Add(lines);

                AppsList.Children.Add(outer);
                if (focusAppId != null && app.Id == focusAppId) focusTarget = test;
            }

            if (focusTarget != null) {
                var t = focusTarget;
                Dispatcher.BeginInvoke(new Action(() => { t.BringIntoView(); t.Focus(); }),
                                       System.Windows.Threading.DispatcherPriority.Background);
            }
        }

        /// <summary>Plain WMC-toned text box (the app has no TextBox style yet).</summary>
        private TextBox MakeTextBox(string text, double fontSize) {
            return new TextBox {
                Text = text ?? "",
                FontSize = fontSize,
                Foreground = TryFindResource("WmcTextBrush") as Brush ?? Brushes.White,
                CaretBrush = Brushes.White,
                Background = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)),
                BorderBrush = TryFindResource("WmcSelectionBorderBrush") as Brush ?? Brushes.Gray,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(6, 3, 6, 3),
                VerticalContentAlignment = VerticalAlignment.Center,
            };
        }

        private void BtnAppsAdd_Click(object sender, RoutedEventArgs e) {
            if (_config == null) _config = SoftSledConfigManager.ReadConfig();
            var dlg = new Microsoft.Win32.OpenFileDialog {
                Title = "Choose an application for Media Center to launch",
                Filter = "Programs and shortcuts (*.exe;*.lnk;*.bat;*.cmd)|*.exe;*.lnk;*.bat;*.cmd|All files (*.*)|*.*",
                CheckFileExists = true,
                DereferenceLinks = false,   // keep the .lnk itself (its own args/working dir)
            };
            if (dlg.ShowDialog(Window.GetWindow(this)) != true) { BtnAppsAdd.Focus(); return; }

            var app = new LaunchableApp {
                Id = AppLauncher.NewId(_config),
                Name = DefaultAppName(dlg.FileName),
                Path = dlg.FileName,
            };
            _config.LaunchableApps.Add(app);
            SaveAppsConfig();
            BuildAppsRows(focusAppId: app.Id);
        }

        private static string DefaultAppName(string path) {
            try {
                if (string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase)) {
                    string desc = FileVersionInfo.GetVersionInfo(path).FileDescription;
                    if (!string.IsNullOrWhiteSpace(desc)) return desc.Trim();
                }
            } catch { }
            return Path.GetFileNameWithoutExtension(path);
        }

        private void OnAppTestClick(object sender, RoutedEventArgs e) {
            if (!(sender is Button b) || !(b.Tag is string id)) return;
            var launcher = (Window.GetWindow(this) as ShellWindow)?.AppLauncher;
            if (launcher == null) return;
            var r = launcher.Launch(id);
            if (!r.Ok) MessageBox.Show(Window.GetWindow(this), r.Error, "SoftSled", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        private void OnAppPictureClick(object sender, RoutedEventArgs e) {
            if (!(sender is Button b) || !(b.Tag is string id) || _config == null) return;
            var app = _config.LaunchableApps.FirstOrDefault(a => a.Id == id);
            if (app == null) return;
            var dlg = new Microsoft.Win32.OpenFileDialog {
                Title = $"Choose a picture for {app.Name} (shown 16:9, centre-cropped)",
                Filter = "Pictures (*.png;*.jpg;*.jpeg;*.bmp;*.gif)|*.png;*.jpg;*.jpeg;*.bmp;*.gif|All files (*.*)|*.*",
                CheckFileExists = true,
            };
            if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
            app.ThumbnailPath = dlg.FileName;
            SaveAppsConfig();
            BuildAppsRows(focusAppId: app.Id);
        }

        private void OnAppPictureClearClick(object sender, RoutedEventArgs e) {
            if (!(sender is Button b) || !(b.Tag is string id) || _config == null) return;
            var app = _config.LaunchableApps.FirstOrDefault(a => a.Id == id);
            if (app == null) return;
            app.ThumbnailPath = "";
            SaveAppsConfig();
            BuildAppsRows(focusAppId: app.Id);
        }

        private void OnAppRemoveClick(object sender, RoutedEventArgs e) {
            if (!(sender is Button b) || !(b.Tag is string id) || _config == null) return;
            int idx = _config.LaunchableApps.FindIndex(a => a.Id == id);
            if (idx < 0) return;
            _config.LaunchableApps.RemoveAt(idx);
            SaveAppsConfig();
            // Land focus on the neighbouring row's Test button, else on Add.
            var next = _config.LaunchableApps.Count == 0 ? null
                     : _config.LaunchableApps[Math.Min(idx, _config.LaunchableApps.Count - 1)].Id;
            BuildAppsRows(focusAppId: next);
            if (next == null) BtnAppsAdd.Focus();
        }

        private void SaveAppsConfig() {
            try {
                SoftSledConfigManager.WriteConfig(_config);
                ConfigChanged?.Invoke(this, EventArgs.Empty);
            } catch (Exception ex) {
                MessageBox.Show("Failed to save applications: " + ex.Message);
            }
        }
    }
}
