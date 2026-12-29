using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using SoftSled.Components.Splash.Objects;

namespace SoftSled.Components.Splash {

    /// <summary>
    /// The mouse in Remote UI mode. A renderer decides which item the pointer is
    /// over and reports that to WMC, so this finds the item in the scene and sends
    /// it (see <see cref="SplashPointerMessage"/>). UI thread only.
    /// </summary>
    internal sealed partial class SplashController {

        // What WMC's low data bits mean for the mouse (Visual.MouseOption):
        // look at this item and its children; it can be hit; it is the control
        // to report when it, or something inside it, was hit.
        private const uint MouseTraversable = 1, MouseHittable = 2, MouseReturnable = 4;

        private uint _pointerHeld;          // buttons down (ButtonLeft / Right / Middle)
        private uint _pointerCapture;       // item a button went down on, until released
        private uint _pointerOver;
        private int  _pointerX = int.MinValue, _pointerY;
        private bool _pointerLogged;

        // WMC's own window reports the mouse as active when it moves more than 2
        // pixels and as idle after 5 seconds (PageBasedUCPForm), but it never sees
        // this mouse. WMC can also go idle by itself (a key, or that window's timer
        // after a click), so "active" is repeated while the mouse keeps moving.
        private const int PointerTolerance = 2, PointerIdleMs = 5000, PointerRepeatMs = 1000;
        private DispatcherTimer _pointerIdleTimer;
        private int  _pointerActiveAt;
        private Point _pointerRest = new Point(double.NaN, double.NaN);

        /// <summary>Whether there is a Remote UI scene to point at.</summary>
        public bool CanSendPointer => _host != null && _idContextRender != 0 && _sceneRootHandle != 0;

        /// <summary>Reports a move. <paramref name="pt"/> is in the splash host's units.</summary>
        public void PointerMove(Point pt) {
            if (!(Math.Abs(pt.X - _pointerRest.X) <= PointerTolerance
                  && Math.Abs(pt.Y - _pointerRest.Y) <= PointerTolerance)) {
                _pointerRest = pt;
                PointerActive();
            }
            SendPointer(SplashPointerMessage.Move, pt, 0, 0);
        }

        private void PointerActive() {
            if (!CanSendPointer) return;
            if (_pointerIdleTimer == null) {
                _pointerIdleTimer = new DispatcherTimer(DispatcherPriority.Background, _uiDispatcher) {
                    Interval = TimeSpan.FromMilliseconds(PointerIdleMs)
                };
                _pointerIdleTimer.Tick += (s, e) => PointerIdle();
            }
            int now = Environment.TickCount;
            if (!_pointerIdleTimer.IsEnabled || unchecked(now - _pointerActiveAt) >= PointerRepeatMs) {
                _pointerActiveAt = now;
                SendPointerIdle(false);
            }
            _pointerIdleTimer.Stop();
            _pointerIdleTimer.Start();
        }

        /// <summary>The mouse came to rest, or a key took over from it. Any thread.</summary>
        public void PointerIdle() {
            if (!_uiDispatcher.CheckAccess()) {
                _uiDispatcher.BeginInvoke(new Action(PointerIdle));
                return;
            }
            if (_pointerIdleTimer == null || !_pointerIdleTimer.IsEnabled) return;
            _pointerIdleTimer.Stop();
            if (CanSendPointer) SendPointerIdle(true);
        }

        private void SendPointerIdle(bool idle) {
            try {
                SendIndividualMessageToServer(_idContextApp, SplashPointerMessage.BuildIdle(idle),
                                              SplashPointerMessage.ContextFor(_idContextRender));
            } catch (Exception ex) {
                _logger?.LogError("[splash] mouse: " + ex.Message);
            }
        }

        /// <summary>Reports a wheel turn, 120 per notch.</summary>
        public void PointerWheel(Point pt, int delta) => SendPointer(SplashPointerMessage.Wheel, pt, 0, delta);

        /// <summary>Reports a button (SplashPointerMessage.ButtonLeft / Right / Middle).</summary>
        public void PointerButton(Point pt, uint button, bool down) {
            uint msg;
            switch (button) {
                case SplashPointerMessage.ButtonLeft:
                    msg = down ? SplashPointerMessage.LeftDown : SplashPointerMessage.LeftUp;
                    break;
                case SplashPointerMessage.ButtonRight:
                    msg = down ? SplashPointerMessage.RightDown : SplashPointerMessage.RightUp;
                    break;
                case SplashPointerMessage.ButtonMiddle:
                    msg = down ? SplashPointerMessage.MiddleDown : SplashPointerMessage.MiddleUp;
                    break;
                default: return;
            }
            // A release only counts if we sent the press.
            if (!down && (_pointerHeld & button) == 0) return;
            if (down) {
                if (_pointerHeld == 0) _pointerCapture = HitTestPointer(pt, out _)?.Handle ?? 0;
                _pointerHeld |= button;
            } else {
                _pointerHeld &= ~button;
            }
            SendPointer(msg, pt, button, 0);
            if (_pointerHeld == 0) _pointerCapture = 0;
        }

        /// <summary>The pointer left the picture: let go of any button, then drop the hover.</summary>
        public void PointerLeave() {
            if (CanSendPointer && _pointerX != int.MinValue) {
                // Released over nothing, so it isn't taken as a click.
                var away = new Point(-1, -1);
                PointerButton(away, SplashPointerMessage.ButtonLeft, false);
                PointerButton(away, SplashPointerMessage.ButtonRight, false);
                PointerButton(away, SplashPointerMessage.ButtonMiddle, false);
                SendPointer(SplashPointerMessage.Leave, away, 0, 0);
            }
            ResetPointer();
        }

        private void ResetPointer() {
            _pointerHeld = _pointerCapture = _pointerOver = 0;
            _pointerX = int.MinValue;
        }

        private void SendPointer(uint msg, Point pt, uint button, int wheel) {
            if (!CanSendPointer) return;
            try {
                var under = HitTestPointer(pt, out Point local);
                uint natural = under?.Handle ?? 0, target = natural;
                Point targetLocal = local;
                if (_pointerCapture != 0) {
                    if (_registry.TryGetObject(_pointerCapture, out var o) && o is SplashVisual held
                        && TryMapToVisual(held, pt, out Point heldLocal)) {
                        target = _pointerCapture;
                        targetLocal = heldLocal;
                    } else {
                        _pointerCapture = 0;    // WMC took the item away
                    }
                }

                int sx = (int)Math.Floor(pt.X), sy = (int)Math.Floor(pt.Y);
                if (msg == SplashPointerMessage.Move
                    && sx == _pointerX && sy == _pointerY && natural == _pointerOver) return;
                _pointerX = sx; _pointerY = sy; _pointerOver = natural;

                uint context = SplashPointerMessage.ContextFor(_idContextRender);
                if (!_pointerLogged) {
                    _pointerLogged = true;
                    _logger?.LogInfo($"[splash] mouse: first message to WMC, context={context} " +
                                     $"router=0x{SplashPointerMessage.InputRouter:X8} item=0x{target:X8}");
                }
                if (msg != SplashPointerMessage.Move)
                    _logger?.LogDebug($"[splash] mouse 0x{msg:X} at ({sx},{sy}) item=0x{target:X8} " +
                                      $"({(int)targetLocal.X},{(int)targetLocal.Y}) under=0x{natural:X8}");
                SendIndividualMessageToServer(_idContextApp, SplashPointerMessage.Build(
                    msg, target, (int)Math.Floor(targetLocal.X), (int)Math.Floor(targetLocal.Y),
                    natural, (int)Math.Floor(local.X), (int)Math.Floor(local.Y),
                    sx, sy, button, wheel), context);
            } catch (Exception ex) {
                _logger?.LogError("[splash] mouse: " + ex.Message);
            }
        }

        /// <summary>The topmost clickable item at a point, and the point in its own pixels.</summary>
        private SplashVisual HitTestPointer(Point pt, out Point local) {
            local = default(Point);
            if (_registry.TryGetObject(_sceneRootHandle, out var o) && o is SplashVisual root
                && TryMapToVisual(root, pt, out Point rootPt)) {
                bool found = false;
                return HitTestPointer(root, rootPt, ref local, ref found, 0);
            }
            return null;
        }

        /// <summary>
        /// Same search as WMC's own renderer (ehui.dll). Children may stick out of
        /// their parent and are still found: the home menu's tiles left of the
        /// selected one do. Opacity doesn't matter; WMC clears the bits instead.
        /// </summary>
        /// <param name="found">Set once something was hit; its nearest returnable
        /// parent is then the result.</param>
        private static SplashVisual HitTestPointer(SplashVisual v, Point pt, ref Point local,
                                                   ref bool found, int depth) {
            if (depth > 128 || (v.DataBits & MouseTraversable) == 0) return null;
            // Last child is drawn on top.
            for (int i = v.Children.Count - 1; i >= 0 && !found; i--) {
                var child = v.Children[i];
                Matrix m = child.DrawingVisual.Transform?.Value ?? Matrix.Identity;
                if (!m.HasInverse) continue;
                m.Invert();
                var hit = HitTestPointer(child, m.Transform(pt), ref local, ref found, depth + 1);
                if (hit != null) return hit;
            }
            if (!found) {
                if ((v.DataBits & MouseHittable) == 0
                    || !(pt.X >= 0 && pt.Y >= 0 && pt.X < v.SizeX && pt.Y < v.SizeY)) return null;
                found = true;
            }
            if ((v.DataBits & MouseReturnable) == 0) return null;
            local = pt;
            return v;
        }

        private bool TryMapToVisual(SplashVisual v, Point pt, out Point local) {
            local = default(Point);
            try {
                // Throws if the item isn't in the scene (any more).
                var t = _host.TransformToDescendant(v.DrawingVisual);
                return t != null && t.TryTransform(pt, out local);
            } catch (InvalidOperationException) { return false; }
        }
    }
}
