using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;

namespace SoftSled.Components.Splash.Objects {

    /// <summary>
    /// The live video picture, for drawing INSIDE the scene graph: wherever WMC
    /// draws the video surface into a visual, that visual paints this picture
    /// as part of its own content. WMC can then have the video in several
    /// places at once (behind the home menu and in its Now Playing tile), and
    /// layering, clipping, fades and animations are simply the scene's own.
    ///
    /// <para>The picture is the presenter's D3DImage or WriteableBitmap; new
    /// frames show without repainting the visuals. UI thread only.</para>
    /// </summary>
    internal sealed class SplashVideoSource {

        /// <summary>Off: visuals leave the video out and it is shown on the
        /// separate video plane (see SurfaceRouter).</summary>
        public bool Enabled { get; set; }

        public ImageSource Image { get; set; }

        /// <summary>Frame size WMC was told (its source rectangles are in
        /// these pixels). 0 until the decoder knows it.</summary>
        public int Width { get; set; }
        public int Height { get; set; }

        // What has been drawn, so it can be left out for a moment (see Hide).
        private readonly List<WeakReference<DrawingGroup>> _drawn = new List<WeakReference<DrawingGroup>>();

        /// <param name="src">Part of the frame, in video pixels; no size = all of it.</param>
        /// <param name="dst">Where to, in the visual's coordinates.</param>
        public void Draw(DrawingContext dc, Rect src, Rect dst) {
            if (!Enabled || Image == null || dst.Width <= 0 || dst.Height <= 0) return;
            var box = new Rect(0, 0, 1, 1);
            if (Width > 0 && Height > 0 && src.Width > 0 && src.Height > 0)
                box = new Rect(src.X / Width, src.Y / Height, src.Width / Width, src.Height / Height);
            var brush = new ImageBrush(Image) {
                Viewbox      = box,
                ViewboxUnits = BrushMappingMode.RelativeToBoundingBox,
                Stretch      = Stretch.Fill,
            };
            var group = new DrawingGroup();
            // Strips of the non-linear zoom share edges: no seams between them.
            RenderOptions.SetEdgeMode(group, EdgeMode.Aliased);
            group.Children.Add(new GeometryDrawing(brush, null, new RectangleGeometry(dst)));
            _drawn.RemoveAll(w => !w.TryGetTarget(out _));
            _drawn.Add(new WeakReference<DrawingGroup>(group));
            dc.DrawDrawing(group);
        }

        /// <summary>Leave the video out while <paramref name="work"/> looks at
        /// the scene without it.</summary>
        public void Hide(Action work) {
            SetOpacity(0);
            try { work(); } finally { SetOpacity(1); }
        }

        private void SetOpacity(double value) {
            foreach (var w in _drawn) if (w.TryGetTarget(out var g)) g.Opacity = value;
        }
    }
}
