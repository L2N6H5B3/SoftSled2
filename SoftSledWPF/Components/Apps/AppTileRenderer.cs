using SoftSled.Components.Configuration;
using SoftSled.Components.VirtualChannel;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SoftSled.Components.Apps {

    /// <summary>
    /// Renders the 16:9 tiles Media Center shows for a launchable app on the
    /// "Extender Apps" Start-menu strip and the All-apps page: a colour tile
    /// (focused) and a dimmed greyscale twin (not focused).
    ///
    /// Source: the user's chosen picture (centre-cropped to fill), else the
    /// program's 256 px shell icon on a Media Center blue gradient, else (URL
    /// / no icon) the app name.
    ///
    /// Results are cached per app and keyed by <see cref="GetHash"/>, which
    /// the WMC add-in also uses to name its copies — so a changed picture
    /// gets a new file name and Media Center's image cache can't serve the
    /// old one. UI (STA) thread only.
    /// </summary>
    static class AppTileRenderer {

        public const int TileWidth = 640;
        public const int TileHeight = 360;
        private const int RenderVersion = 1;   // bump when the look changes

        private sealed class Entry { public string Hash; public byte[] Focus; public byte[] Inactive; }
        private static readonly Dictionary<string, Entry> _cache = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Short content hash of everything that affects the tile.</summary>
        public static string GetHash(LaunchableApp app) {
            var sb = new StringBuilder();
            sb.Append(RenderVersion).Append('|').Append(app.Path).Append('|').Append(app.Name).Append('|').Append(app.ThumbnailPath);
            foreach (var f in new[] { app.ThumbnailPath, app.Path }) {
                try {
                    if (!string.IsNullOrWhiteSpace(f) && File.Exists(f)) {
                        var fi = new FileInfo(f);
                        sb.Append('|').Append(fi.Length).Append('|').Append(fi.LastWriteTimeUtc.Ticks);
                    }
                } catch { }
            }
            using (var sha = SHA1.Create()) {
                var h = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
                return BitConverter.ToString(h, 0, 6).Replace("-", "").ToLowerInvariant();
            }
        }

        /// <summary>PNG bytes of the focused (colour) or inactive (greyscale) tile.</summary>
        public static byte[] GetPng(LaunchableApp app, bool focus) {
            var e = Get(app);
            return focus ? e.Focus : e.Inactive;
        }

        /// <summary>Pseudo app id for the "All apps" tile (last on the strip).</summary>
        public const string AllAppsId = "_all";
        public static string AllAppsHash => "all" + RenderVersion;
        private static Entry _allApps;

        /// <summary>PNG bytes of the "All apps" tile.</summary>
        public static byte[] GetAllAppsPng(bool focus) {
            if (_allApps == null) {
                BitmapSource colour = RenderAllApps();
                _allApps = new Entry { Hash = AllAppsHash, Focus = Png(colour), Inactive = Png(RenderInactive(colour)) };
            }
            return focus ? _allApps.Focus : _allApps.Inactive;
        }

        private static BitmapSource RenderAllApps() {
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen()) {
                dc.DrawRectangle(new LinearGradientBrush(
                    Color.FromRgb(0x2A, 0x78, 0xC8), Color.FromRgb(0x0A, 0x24, 0x52), 90), null,
                    new Rect(0, 0, TileWidth, TileHeight));
                // 3x2 grid of rounded "app" tiles
                var tileBrush = new SolidColorBrush(Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF));
                const double w = 96, h = 54, gap = 16;
                double x0 = (TileWidth - (3 * w + 2 * gap)) / 2, y0 = 92;
                for (int r = 0; r < 2; r++)
                    for (int c = 0; c < 3; c++)
                        dc.DrawRoundedRectangle(tileBrush, null, new Rect(x0 + c * (w + gap), y0 + r * (h + gap), w, h), 6, 6);
                var ft = new FormattedText("All apps", System.Globalization.CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight, new Typeface("Segoe UI"), 40, Brushes.White, 1.0) {
                    MaxTextWidth = TileWidth, TextAlignment = TextAlignment.Center,
                };
                dc.DrawText(ft, new Point(0, y0 + 2 * h + gap + 34));
            }
            var rtb = new RenderTargetBitmap(TileWidth, TileHeight, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();
            return rtb;
        }

        /// <summary>Colour tile as a WPF image (settings-page preview).</summary>
        public static BitmapSource GetPreview(LaunchableApp app) => GetImage(app, focus: true);

        /// <summary>Colour (focused) or greyscale (inactive) tile as a WPF image.</summary>
        public static BitmapSource GetImage(LaunchableApp app, bool focus) {
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.StreamSource = new MemoryStream(focus ? Get(app).Focus : Get(app).Inactive);
            bi.EndInit();
            bi.Freeze();
            return bi;
        }

        private static Entry Get(LaunchableApp app) {
            string hash = GetHash(app);
            if (_cache.TryGetValue(app.Id ?? "", out var e) && e.Hash == hash) return e;

            BitmapSource colour = RenderColour(app);
            e = new Entry { Hash = hash, Focus = Png(colour), Inactive = Png(RenderInactive(colour)) };
            _cache[app.Id ?? ""] = e;
            return e;
        }

        // ---- sending to the add-in ---------------------------------------------

        /// <summary>PNG bytes per reply. Each reply must fit one 1600-byte channel
        /// packet (this is about 1.5 KB once encoded): Media Center's PC silently
        /// drops part of a longer one when it arrives quickly (16 KiB replies: lost on
        /// the 2nd through the relay, on the 9th without), and the add-in gives up.</summary>
        private const int TilePiece = 1050;

        // The picture being sent. A picture takes hundreds of requests, so only the
        // first one reads the settings and checks the files.
        private static string _sendId, _sendVariant, _sendHash;
        private static byte[] _sendPng;

        /// <summary>Answer an SSLDCMD <c>tile</c> request with one piece of the PNG.</summary>
        public static SsldMessage AnswerTile(SsldMessage req) {
            string id = req.Get("id");
            string variant = (req.Get("variant") ?? "focus").ToLowerInvariant();
            if (variant != "focus" && variant != "inactive")
                return SsldMessage.Error(req.RequestId, SsldError.BadValue, "variant must be focus or inactive").Add("key", "variant");
            int.TryParse(req.Get("offset") ?? "0", out int offset);

            if (offset == 0 || _sendPng == null || id != _sendId || variant != _sendVariant) {
                bool allTile = id == AllAppsId;
                var app = allTile ? null : AppLauncher.Find(id);
                if (app == null && !allTile)
                    return SsldMessage.Error(req.RequestId, SsldError.BadValue, $"no application with id '{id}'").Add("key", "id");
                _sendPng = allTile ? GetAllAppsPng(variant == "focus") : GetPng(app, variant == "focus");
                _sendHash = allTile ? AllAppsHash : GetHash(app);
                _sendId = id;
                _sendVariant = variant;
            }
            if (offset < 0 || offset > _sendPng.Length)
                return SsldMessage.Error(req.RequestId, SsldError.BadValue, "offset out of range").Add("key", "offset");
            return SsldMessage.Ok(req.RequestId)
                .Add("hash", _sendHash)
                .Add("total", _sendPng.Length.ToString())
                .Add("offset", offset.ToString())
                .Add("data", Convert.ToBase64String(_sendPng, offset, Math.Min(TilePiece, _sendPng.Length - offset)));
        }

        // ---- rendering ---------------------------------------------------------

        private static BitmapSource RenderColour(LaunchableApp app) {
            var rect = new Rect(0, 0, TileWidth, TileHeight);
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen()) {
                BitmapSource pic = LoadPicture(app.ThumbnailPath);
                if (pic != null) {
                    dc.PushClip(new RectangleGeometry(rect));
                    dc.DrawImage(pic, FillRect(pic.PixelWidth, pic.PixelHeight));
                    dc.Pop();
                } else {
                    dc.DrawRectangle(new LinearGradientBrush(
                        Color.FromRgb(0x2A, 0x78, 0xC8), Color.FromRgb(0x0A, 0x24, 0x52), 90), null, rect);
                    BitmapSource icon = AppLauncher.IsUrl(app.Path) ? null : ShellIcon(app.Path, 256);
                    if (icon != null) {
                        const double s = 200;
                        dc.DrawImage(icon, new Rect((TileWidth - s) / 2, (TileHeight - s) / 2, s, s));
                    } else {
                        var ft = new FormattedText(app.Name ?? "", System.Globalization.CultureInfo.CurrentUICulture,
                            FlowDirection.LeftToRight, new Typeface("Segoe UI"), 44, Brushes.White, 1.0) {
                            MaxTextWidth = TileWidth - 60, TextAlignment = TextAlignment.Center, MaxLineCount = 2,
                            Trimming = TextTrimming.CharacterEllipsis,
                        };
                        dc.DrawText(ft, new Point(30, (TileHeight - ft.Height) / 2));
                    }
                }
            }
            var rtb = new RenderTargetBitmap(TileWidth, TileHeight, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();
            return rtb;
        }

        /// <summary>Greyscale, dimmed to ~75% — reads as "not selected" next to
        /// the colour focused tile, like Media Center's own strips.</summary>
        private static BitmapSource RenderInactive(BitmapSource colour) {
            var grey = new FormatConvertedBitmap(colour, PixelFormats.Gray8, null, 0);
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen()) {
                var rect = new Rect(0, 0, TileWidth, TileHeight);
                dc.DrawRectangle(Brushes.Black, null, rect);
                dc.PushOpacity(0.75);
                dc.DrawImage(grey, rect);
                dc.Pop();
            }
            var rtb = new RenderTargetBitmap(TileWidth, TileHeight, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();
            return rtb;
        }

        /// <summary>Uniform-to-fill destination rect, centred (crops overflow).</summary>
        private static Rect FillRect(double w, double h) {
            double scale = Math.Max(TileWidth / w, TileHeight / h);
            double dw = w * scale, dh = h * scale;
            return new Rect((TileWidth - dw) / 2, (TileHeight - dh) / 2, dw, dh);
        }

        private static BitmapSource LoadPicture(string path) {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
            try {
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;            // don't lock the file
                bi.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                bi.UriSource = new Uri(path, UriKind.Absolute);
                bi.DecodePixelWidth = TileWidth * 2;                   // plenty for a 640 px tile
                bi.EndInit();
                bi.Freeze();
                return bi;
            } catch {
                return null;
            }
        }

        private static byte[] Png(BitmapSource src) {
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(src));
            using (var ms = new MemoryStream()) {
                enc.Save(ms);
                return ms.ToArray();
            }
        }

        // ---- shell icon (large, with alpha) --------------------------------------

        [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItemImageFactory {
            [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr phbm);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SIZE { public int cx, cy; }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAP {
            public int bmType, bmWidth, bmHeight, bmWidthBytes;
            public ushort bmPlanes, bmBitsPixel;
            public IntPtr bmBits;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        private static extern void SHCreateItemFromParsingName(string path, IntPtr pbc, [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
                                                               [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory ppv);
        [DllImport("gdi32.dll")] private static extern int GetObject(IntPtr h, int size, out BITMAP bmp);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr h);

        private const int SIIGBF_BIGGERSIZEOK = 0x1, SIIGBF_ICONONLY = 0x4;

        /// <summary>The file's shell icon at up to <paramref name="size"/> px,
        /// alpha preserved (Imaging.CreateBitmapSourceFromHBitmap drops it).
        /// Null on failure.</summary>
        private static BitmapSource ShellIcon(string path, int size) {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
            IntPtr hbm = IntPtr.Zero;
            try {
                SHCreateItemFromParsingName(path, IntPtr.Zero, typeof(IShellItemImageFactory).GUID, out var factory);
                if (factory.GetImage(new SIZE { cx = size, cy = size }, SIIGBF_BIGGERSIZEOK | SIIGBF_ICONONLY, out hbm) != 0 || hbm == IntPtr.Zero)
                    return null;
                if (GetObject(hbm, Marshal.SizeOf(typeof(BITMAP)), out var bmp) == 0 || bmp.bmBits == IntPtr.Zero || bmp.bmBitsPixel != 32)
                    return Imaging.CreateBitmapSourceFromHBitmap(hbm, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                int h = Math.Abs(bmp.bmHeight);
                BitmapSource src = BitmapSource.Create(bmp.bmWidth, h, 96, 96, PixelFormats.Pbgra32, null,
                                                       bmp.bmBits, bmp.bmWidthBytes * h, bmp.bmWidthBytes);
                // DIB sections are bottom-up when bmHeight > 0.
                if (bmp.bmHeight > 0) src = new TransformedBitmap(src, new ScaleTransform(1, -1));
                src.Freeze();
                return src;
            } catch {
                return null;
            } finally {
                if (hbm != IntPtr.Zero) DeleteObject(hbm);
            }
        }
    }
}
