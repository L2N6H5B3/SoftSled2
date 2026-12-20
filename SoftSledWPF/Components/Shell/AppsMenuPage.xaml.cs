using SoftSled.Components.Apps;
using SoftSled.Components.Configuration;
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SoftSledWPF.Components.Shell {

    /// <summary>
    /// "Apps" page off SoftSled's home screen: the launchable apps
    /// (Settings > Apps) as a grid of 16:9 tiles — the same art as Media
    /// Center's Extender Apps row, greyscale until selected. OK / Enter / click
    /// starts the app via the shell's AppLauncher (SoftSled steps aside while it
    /// runs and comes back to this page). Back returns to the home screen.
    /// </summary>
    public partial class AppsMenuPage : UserControl {

        /// <summary>Raised when the page should be popped (Back).</summary>
        public event EventHandler CloseRequested;

        /// <summary>Binding source for one tile.</summary>
        public sealed class TileItem {
            public string Id { get; set; }
            public string Name { get; set; }
            public BitmapSource FocusImage { get; set; }
            public BitmapSource InactiveImage { get; set; }
        }

        private Brush _defaultStatusBrush;

        public AppsMenuPage() {
            InitializeComponent();
            Loaded += (s, e) => Build();
        }

        private void Build() {
            _defaultStatusBrush = _defaultStatusBrush ?? StatusText.Foreground;
            TileGrid.Children.Clear();
            var apps = SoftSledConfigManager.ReadConfig().LaunchableApps;
            var style = (Style)FindResource("AppTileButtonStyle");

            Button first = null;
            if (apps != null) {
                foreach (var app in apps) {
                    var item = new TileItem { Id = app.Id, Name = app.Name };
                    try {
                        item.FocusImage = AppTileRenderer.GetImage(app, focus: true);
                        item.InactiveImage = AppTileRenderer.GetImage(app, focus: false);
                    } catch { /* tile still works with just its name */ }

                    var tile = new Button { Style = style, DataContext = item, Tag = app.Id };
                    tile.Click += OnTileClick;
                    // Mouse-over selects, so mouse and remote share one highlight.
                    tile.MouseEnter += (s, e) => ((Button)s).Focus();
                    TileGrid.Children.Add(tile);
                    if (first == null) first = tile;
                }
            }

            bool empty = first == null;
            EmptyText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            StatusText.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;

            // Focus after layout so the first tile shows its highlight at once.
            if (first != null) {
                var f = first;
                Dispatcher.BeginInvoke(new Action(() => { f.Focus(); Keyboard.Focus(f); }),
                                       System.Windows.Threading.DispatcherPriority.Input);
            }
        }

        private void OnTileClick(object sender, RoutedEventArgs e) {
            if (!(sender is Button b) || !(b.Tag is string id)) return;
            var launcher = (Window.GetWindow(this) as ShellWindow)?.AppLauncher;
            if (launcher == null) return;
            var r = launcher.Launch(id);
            if (r.Ok) {
                StatusText.Text = "Choose an application to start";
                StatusText.Foreground = _defaultStatusBrush;
            } else {
                // Inline rather than a message box — this page is driven from
                // the sofa with a remote.
                StatusText.Text = r.Error;
                StatusText.Foreground = Brushes.OrangeRed;
            }
        }

        private void BackButton_Click(object sender, RoutedEventArgs e) => HandleBack();

        /// <summary>Back from the shell (Esc / Backspace / remote Back).</summary>
        public bool HandleBack() {
            CloseRequested?.Invoke(this, EventArgs.Empty);
            return true;
        }
    }
}
