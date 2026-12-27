using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace SoftSledWPF.Components.Shell {

    /// <summary>
    /// SoftSled's volume display, laid out like Media Center's own (Volume.mcml):
    /// a box at the top right with the number, or a mute sign, above a bar.
    /// Media Center's can't be used: on an extender it always shows half.
    /// Sizes are in Media Center's 1280×720 layout, scaled to the window. The
    /// images are SoftSled's own, drawn to match and stretched at the same points.
    /// </summary>
    public sealed class VolumeOverlay : FrameworkElement {

        private const double BoxWidth = 150, Pad = 5, PanelHeight = 60, BarHeight = 10, MarginTop = 58, MarginRight = 58;
        private static readonly TimeSpan ShowFor = TimeSpan.FromSeconds(3);
        private static readonly Duration FadeTime = new Duration(TimeSpan.FromMilliseconds(180));

        private static readonly NineGrid Outline = new NineGrid("outline", 4, 283, 4, 82);
        private static readonly NineGrid Panel = new NineGrid("background.dark", 4, 146, 4, 56);
        private static readonly NineGrid BarOff = new NineGrid("volume.bar.off", 4, 146, 2, 8);
        private static readonly NineGrid BarOn = new NineGrid("volume.bar.on", 4, 146, 2, 8);
        private static readonly BitmapSource MuteIcon = NineGrid.Load("volume.mute");
        private static readonly Brush OffWhite = FrozenBrush(Color.FromRgb(242, 242, 242));
        private static readonly Typeface Face = new Typeface(
            new FontFamily("Segoe Media Center Semibold, Segoe UI Semibold"),
            FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

        // The bar's drawn length; animated towards the level.
        private static readonly DependencyProperty BarProperty = DependencyProperty.Register(
            "Bar", typeof(double), typeof(VolumeOverlay),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

        private readonly DispatcherTimer _hide;
        private int _percent;
        private bool _muted, _shown;

        public VolumeOverlay() {
            IsHitTestVisible = false;
            Opacity = 0;
            RenderOptions.SetEdgeMode(this, EdgeMode.Aliased);   // no seams between the image parts
            _hide = new DispatcherTimer { Interval = ShowFor };
            _hide.Tick += (s, e) => Hide();
        }

        /// <summary>Show a level (0–1) for a few seconds.</summary>
        public void Show(float level, bool muted) {
            _percent = (int)Math.Round(level * 100);
            _muted = muted;
            // The bar slides only while the box is already up.
            BeginAnimation(BarProperty, new DoubleAnimation(level, _shown ? FadeTime : new Duration(TimeSpan.Zero)));
            InvalidateVisual();
            if (!_shown) { _shown = true; BeginAnimation(OpacityProperty, new DoubleAnimation(1, FadeTime)); }
            _hide.Stop();
            _hide.Start();
        }

        public void Hide() {
            _hide.Stop();
            if (!_shown) return;
            _shown = false;
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, FadeTime));
        }

        protected override void OnRender(DrawingContext dc) {
            double s = ActualHeight / 720.0;
            if (s <= 0) return;
            dc.PushTransform(new TranslateTransform(ActualWidth - (MarginRight + BoxWidth) * s, MarginTop * s));
            dc.PushTransform(new ScaleTransform(s, s));

            Outline.Draw(dc, new Rect(0, 0, BoxWidth, PanelHeight + BarHeight + 2 * Pad));
            double w = BoxWidth - 2 * Pad;
            Panel.Draw(dc, new Rect(Pad, Pad, w, PanelHeight));
            var bar = new Rect(Pad, Pad + PanelHeight, w, BarHeight);
            BarOff.Draw(dc, bar);
            double on = Math.Max(0, Math.Min(1, (double)GetValue(BarProperty)));
            if (on > 0) BarOn.Draw(dc, new Rect(bar.X, bar.Y, w * on, BarHeight));

            if (_muted) {
                double iw = MuteIcon.PixelWidth, ih = MuteIcon.PixelHeight;
                dc.DrawImage(MuteIcon, new Rect((BoxWidth - iw) / 2, Pad + (PanelHeight - ih) / 2, iw, ih));
            } else {
#pragma warning disable CS0618   // the DPI overload needs a newer framework; the text is scaled anyway
                var text = new FormattedText(_percent.ToString(CultureInfo.CurrentCulture), CultureInfo.CurrentCulture,
                                             FlowDirection.LeftToRight, Face, 32, OffWhite);
#pragma warning restore CS0618
                dc.DrawText(text, new Point((BoxWidth - text.Width) / 2, Pad + (PanelHeight - text.Height) / 2));
            }
            dc.Pop();
            dc.Pop();
        }

        private static Brush FrozenBrush(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

        /// <summary>An image whose corners keep their size while the middle stretches.</summary>
        private sealed class NineGrid {
            private readonly int[] _x, _y;
            private readonly BitmapSource[,] _parts = new BitmapSource[3, 3];

            public NineGrid(string name, int x1, int x2, int y1, int y2) {
                var image = Load(name);
                _x = new[] { 0, x1, x2, image.PixelWidth };
                _y = new[] { 0, y1, y2, image.PixelHeight };
                for (int i = 0; i < 3; i++)
                    for (int j = 0; j < 3; j++) {
                        var part = new CroppedBitmap(image, new Int32Rect(_x[i], _y[j], _x[i + 1] - _x[i], _y[j + 1] - _y[j]));
                        part.Freeze();
                        _parts[i, j] = part;
                    }
            }

            public void Draw(DrawingContext dc, Rect r) {
                double[] x = Edges(_x, r.X, r.Width), y = Edges(_y, r.Y, r.Height);
                for (int i = 0; i < 3; i++)
                    for (int j = 0; j < 3; j++)
                        if (x[i + 1] > x[i] && y[j + 1] > y[j])
                            dc.DrawImage(_parts[i, j], new Rect(new Point(x[i], y[j]), new Point(x[i + 1], y[j + 1])));
            }

            private static double[] Edges(int[] src, double start, double size) {
                double a = src[1], b = src[3] - src[2];
                if (a + b > size) { double k = size / (a + b); a *= k; b *= k; }   // narrower than its two ends
                return new[] { start, start + a, start + size - b, start + size };
            }

            public static BitmapSource Load(string name) {
                var b = new BitmapImage(new Uri("pack://application:,,,/SoftSled;component/Resources/image/volume/overlays." + name + ".png"));
                b.Freeze();
                return b;
            }
        }
    }
}
