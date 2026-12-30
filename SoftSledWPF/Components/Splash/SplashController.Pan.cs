using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using SoftSled.Components.Splash.Objects;

namespace SoftSled.Components.Splash {

    /// <summary>
    /// Finger scrolling in Remote UI mode. WMC's galleries, guide and text pages
    /// were made for Windows 7 touch screens: given the finger's movements they
    /// scroll along with it, bounce at the ends and coast after a flick. They mark
    /// themselves in the scene with the touch data bits. UI thread only.
    /// </summary>
    internal sealed partial class SplashController {

        private uint _panSequence;          // counts up; WMC tells touches apart by it
        private bool _panFinger;            // a finger is down
        private bool _panSideways;
        private uint _panItem;              // what was touched last; kept while it may still coast
        private PointerRouter _panRouter;   // the add-in it belongs to; null = WMC itself
        private int  _panX, _panY;          // last sent, in WMC's window
        private bool _panMoved;
        private int  _panMovedAt, _panEndedAt;
        private bool _panSeek;              // it is the video progress bar
        private Point _panLast;             // where the finger is, in the splash host's units

        // Items that didn't scroll that way. Some only look scrollable, and a list
        // takes one direction.
        private readonly HashSet<(uint item, bool sideways)> _panFixed = new HashSet<(uint, bool)>();

        private const int PanWatchMs = 15000;       // longest a flick may coast
        private const int PanStillMs = 150;         // no movement for this long: at rest

        /// <summary>
        /// A drag started at <paramref name="pt"/>. False if nothing there scrolls
        /// that way by touch.
        /// </summary>
        /// <param name="seekOnly">Only take the drag if it is on the video progress bar.</param>
        public bool PanStart(Point pt, bool sideways, bool seekOnly = false) {
            if (!CanSendPointer) return false;
            if (_panFinger) PanEnd(0, 0);
            var item = HitTestPointer(pt, out Point local, touch: true);
            bool seek = sideways && item != null && IsSeekBar(item, local);
            if (item == null || (seekOnly && !seek) || _panFixed.Contains((item.Handle, sideways))
                || !PanPoint(pt, out Point at)) return false;
            _panSeek = seek;
            _panLast = pt;
            _panItem = item.Handle;
            _panRouter = PointerRouterFor(_panItem);
            _panSideways = sideways;
            _panFinger = true;
            _panMoved = seek;       // the bar always follows: no arrows instead
            _panSequence++;
            _panX = (int)Math.Round(at.X);
            _panY = (int)Math.Round(at.Y);
            _logger?.LogDebug($"[splash] touch: drag {(seek ? "the progress bar" : sideways ? "sideways" : "up/down")} at ({_panX},{_panY}) item=0x{_panItem:X8}" +
                              (_panRouter == null ? "" : $" to add-in context={_panRouter.Context}"));
            SendPan(SplashPointerMessage.TouchStart, 0, _panX, _panY, local);
            SendPan(SplashPointerMessage.Pan, SplashPointerMessage.PanBegin, _panX, _panY, local);
            return true;
        }

        /// <summary>
        /// Whether an item is the video progress bar (SeekBar in WMC's own pages). WMC lets
        /// it be dragged, but for a mouse only if told that the button is held, which it
        /// must not be (see <see cref="SplashPointerMessage.Build"/>). By touch it asks no
        /// such thing. The bar takes the mouse everywhere, and touch only in a low strip
        /// inside it (TouchBounds). Galleries can look like that too, but only the bar has
        /// a second strip just as wide and a little lower (ClickBounds).
        /// </summary>
        private static bool IsSeekBar(SplashVisual item, Point local) {
            if ((item.DataBits & 0x77) != 0x57) return false;
            foreach (var strip in item.Children) {
                if ((strip.DataBits & 0x77) != 0x31 || strip.SizeX < 4 * strip.SizeY) continue;
                Matrix m = strip.DrawingVisual.Transform?.Value ?? Matrix.Identity;
                if (!m.HasInverse) continue;
                m.Invert();
                var at = m.Transform(local);
                if (at.X >= 0 && at.Y >= 0 && at.X < strip.SizeX && at.Y < strip.SizeY
                    && item.Children.Exists(c => c != strip && (c.DataBits & 0x77) == 0x11
                        && Math.Abs(c.SizeX - strip.SizeX) < 1.5f
                        && c.SizeY < strip.SizeY && c.SizeY > strip.SizeY / 2)) return true;
            }
            return false;
        }

        /// <summary>A low strip dragged sideways, such as the page titles of the info
        /// window. Those take touch but don't scroll, so it isn't worth waiting long.</summary>
        public bool PanIsStrip => _panSideways && _registry.TryGetObject(_panItem, out var o)
                                  && o is SplashVisual v && v.SizeY < 120;

        public void PanMove(Point pt) {
            if (!_panFinger || !PanPoint(pt, out Point at)) return;
            _panLast = pt;
            int x = (int)Math.Round(at.X), y = (int)Math.Round(at.Y);
            if (x == _panX && y == _panY) return;
            _panX = x; _panY = y;
            SendPan(SplashPointerMessage.Pan, 0, x, y, PanLocal(pt));
        }

        /// <summary>The finger lifted, at a speed in the splash host's units a second
        /// (0 = held still).</summary>
        public void PanEnd(double speedX, double speedY) {
            if (!_panFinger) return;
            _panFinger = false;
            _panEndedAt = Environment.TickCount;
            int x = _panX, y = _panY;
            uint flags = SplashPointerMessage.PanEnd;
            if (_panSeek) {
                // Goes to where it was let go. A plain move first: hovering just before can
                // have told WMC that the bar isn't being dragged. No coasting.
                var local = PanLocal(_panLast);
                SendPan(SplashPointerMessage.Pan, 0, x, y, local);
                SendPan(SplashPointerMessage.Pan, flags, x, y, local);
                SendPan(SplashPointerMessage.TouchEnd, 0, x, y, local);
                _logger?.LogDebug($"[splash] touch: progress bar let go at ({(int)local.X},{(int)local.Y})");
                _panSeek = false;
                _panItem = 0;
                return;
            }
            if ((speedX != 0 || speedY != 0) && PanPoint(new Point(0, 0), out Point zero)
                && PanPoint(new Point(speedX, speedY), out Point speed)) {
                flags |= SplashPointerMessage.PanInertia;
                x = (int)(speed.X - zero.X); y = (int)(speed.Y - zero.Y);
            }
            SendPan(SplashPointerMessage.Pan, flags, x, y, default(Point));
            SendPan(SplashPointerMessage.TouchEnd, 0, _panX, _panY, default(Point));
        }

        /// <summary>Whether what was dragged has moved since <see cref="PanStart"/>.</summary>
        public bool PanMoved => _panMoved;

        /// <summary>It didn't: don't try it again for this item and direction.</summary>
        public void PanNothing() {
            PanEnd(0, 0);
            if (_panItem == 0) return;
            _logger?.LogDebug($"[splash] touch: item=0x{_panItem:X8} doesn't scroll {(_panSideways ? "sideways" : "up/down")}, using arrows");
            _panFixed.Add((_panItem, _panSideways));
            _panItem = 0;
        }

        /// <summary>A finger came down: stop a list that is still coasting.
        /// False if none was.</summary>
        public bool PanStop() {
            if (_panFinger || _panItem == 0 || !_panMoved || !CanSendPointer
                || unchecked(Environment.TickCount - _panMovedAt) > PanStillMs) return false;
            _panSequence++;
            SendPan(SplashPointerMessage.TouchStart, 0, _panX, _panY, default(Point));
            SendPan(SplashPointerMessage.TouchEnd, 0, _panX, _panY, default(Point));
            _panItem = 0;
            return true;
        }

        /// <summary>An item was moved from (x, y): is it part of the list being dragged?
        /// Or does it hold that list: on the home menu, dragging a row of tiles up or
        /// down scrolls the menu it is in.</summary>
        private void PanWatch(SplashVisual v, float x, float y) {
            if (_panItem == 0) return;
            if (Math.Abs(_panSideways ? v.PosX - x : v.PosY - y) < 0.5f) return;
            int now = Environment.TickCount;
            if (!_panFinger && unchecked(now - _panEndedAt) > PanWatchMs) { _panItem = 0; return; }
            if (IsInside(v, _panItem)
                || (_registry.TryGetObject(_panItem, out var o) && o is SplashVisual item && IsInside(item, v.Handle))) {
                _panMoved = true;
                _panMovedAt = now;
            }
        }

        private static bool IsInside(SplashVisual v, uint parent) {
            int depth = 0;
            for (var n = v; n != null && depth < 64; n = n.Parent, depth++)
                if (n.Handle == parent) return true;
            return false;
        }

        private void ResetPan() {
            _panFinger = _panMoved = _panSeek = false;
            _panItem = 0;
            _panRouter = null;
            _panFixed.Clear();
        }

        /// <summary>From the splash host's units to pixels of WMC's window.</summary>
        private bool PanPoint(Point pt, out Point at) {
            at = default(Point);
            return _registry.TryGetObject(_sceneRootHandle, out var o) && o is SplashVisual root
                && TryMapToVisual(root, pt, out at);
        }

        private Point PanLocal(Point pt) =>
            _registry.TryGetObject(_panItem, out var o) && o is SplashVisual v && TryMapToVisual(v, pt, out Point local)
                ? local : default(Point);

        private void SendPan(uint type, uint flags, int x, int y, Point local) {
            try {
                var r = _panRouter;
                // The add-in was closed meanwhile.
                if (!CanSendPointer || (r != null && !_pointerRouters.ContainsKey(r.Handle))) return;
                var body = SplashPointerMessage.BuildGesture(
                    r?.Callback ?? SplashPointerMessage.InputCallback, r?.Handle ?? SplashPointerMessage.InputRouter,
                    r != null && _payloadBigEndian, type, flags, _panSequence, _panItem,
                    x, y, (int)Math.Floor(local.X), (int)Math.Floor(local.Y));
                if (r != null) SendIndividualMessageToServer(r.Context, body);
                else SendIndividualMessageToServer(_idContextApp, body, SplashPointerMessage.ContextFor(_idContextRender));
            } catch (Exception ex) {
                _logger?.LogError("[splash] touch: " + ex.Message);
            }
        }
    }
}
