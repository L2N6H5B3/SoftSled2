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
        private bool _pointerSeeking;       // the mouse is dragging the video progress bar
        private int  _pointerSeekAt;
        private const int PointerSeekMs = 30;

        /// <summary>Where an add-in (a process of its own) takes its input.</summary>
        private sealed class PointerRouter {
            public uint Handle, Callback, Context, Group;
            public bool Registered;
        }
        private readonly System.Collections.Generic.Dictionary<uint, PointerRouter> _pointerRouters
            = new System.Collections.Generic.Dictionary<uint, PointerRouter>();
        private PointerRouter _pointerRouter;       // who was told last; null = WMC itself

        private void PointerRouterCreated(uint handle, uint callback, uint context) =>
            _pointerRouters[handle] = new PointerRouter { Handle = handle, Callback = callback, Context = context };

        /// <summary>An add-in asks for the input of its own group of items.</summary>
        private void PointerRouterRegistered(uint handle, uint group) {
            if (!_pointerRouters.TryGetValue(handle, out var r)) return;
            r.Group = group;
            r.Registered = true;
            _logger?.LogInfo($"[splash] mouse: add-in input router 0x{handle:X8} context={r.Context} " +
                             $"callback={r.Callback} for group {group}");
        }

        private void PointerRouterGone(uint handle) {
            if (!_pointerRouters.TryGetValue(handle, out var r)) return;
            _pointerRouters.Remove(handle);
            if (_pointerRouter == r) _pointerRouter = null;
        }

        private PointerRouter PointerRouterFor(uint item) {
            uint group = GroupOfHandle(item);
            if (group != 0)
                foreach (var r in _pointerRouters.Values)
                    if (r.Registered && r.Group == group) return r;
            return null;
        }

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
            if (_pointerSeeking) {
                // Not as a mouse move as well: that would end the drag.
                int now = Environment.TickCount;
                if (unchecked(now - _pointerSeekAt) < PointerSeekMs) return;
                _pointerSeekAt = now;
                PanMove(pt);
                return;
            }
            SendPointer(SplashPointerMessage.Move, pt, 0, 0);
        }

        /// <summary>A finger tap: a click with no pointer left behind. Media Center
        /// would otherwise think it still rests there, and keep scrolling if that is
        /// one of its scroll arrows.</summary>
        public void PointerTap(Point pt, uint button) {
            if (!CanSendPointer) return;
            PointerLeave();
            PointerMove(pt);
            PointerButton(pt, button, true);
            PointerButton(pt, button, false);
            PointerLeave();
        }

        /// <summary>
        /// Rest the pointer on what is at <paramref name="pt"/>, so that WMC gives it the
        /// focus and arrow presses act on it. Doesn't bring up the mouse toolbars. End it
        /// with <see cref="PointerLeave"/>. Returns the item's width in the splash host's
        /// units; 0 if there is nothing.
        /// </summary>
        public double PointerFocus(Point pt) {
            if (!CanSendPointer) return 0;
            PointerLeave();
            var item = HitTestPointer(pt, out Point local);
            if (item == null) return 0;
            SendPointer(SplashPointerMessage.Move, pt, 0, 0);
            return TryMapToVisual(item, new Point(pt.X + 100, pt.Y), out Point right) && right.X > local.X
                ? item.SizeX * 100 / (right.X - local.X) : 0;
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
            // The video progress bar takes a mouse press as a finger (see IsSeekBar).
            if (_pointerSeeking) {
                if (button == SplashPointerMessage.ButtonLeft && !down) PointerSeekEnd(pt);
                return;
            }
            if (down && button == SplashPointerMessage.ButtonLeft && _pointerHeld == 0 && PanStart(pt, true, seekOnly: true)) {
                _pointerSeeking = true;
                _pointerSeekAt = Environment.TickCount;
                return;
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

        private void PointerSeekEnd(Point pt) {
            _pointerSeeking = false;
            PanMove(pt);
            PanEnd(0, 0);
        }

        /// <summary>The pointer left the picture: let go of any button, then drop the hover.</summary>
        public void PointerLeave() {
            // Let go far from the bar, which WMC takes as never mind.
            if (_pointerSeeking) PointerSeekEnd(new Point(-10000, -10000));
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
            _pointerSeeking = false;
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

                // Moving between WMC and an add-in: the one left behind has to drop its hover.
                var router = PointerRouterFor(target);
                if (router != _pointerRouter) {
                    SendPointerTo(_pointerRouter, SplashPointerMessage.Leave, 0, default(Point),
                                  0, default(Point), sx, sy, 0, 0);
                    _pointerRouter = router;
                }
                // An add-in doesn't know anyone else's items.
                if (router != null && PointerRouterFor(natural) != router) { natural = 0; local = default(Point); }

                if (!_pointerLogged) {
                    _pointerLogged = true;
                    _logger?.LogInfo($"[splash] mouse: first message to WMC, context={SplashPointerMessage.ContextFor(_idContextRender)} " +
                                     $"router=0x{SplashPointerMessage.InputRouter:X8} item=0x{target:X8}");
                }
                if (msg != SplashPointerMessage.Move)
                    _logger?.LogDebug($"[splash] mouse 0x{msg:X} at ({sx},{sy}) item=0x{target:X8} " +
                                      $"({(int)targetLocal.X},{(int)targetLocal.Y}) under=0x{natural:X8}" +
                                      (router == null ? "" : $" to add-in context={router.Context}"));
                SendPointerTo(router, msg, target, targetLocal, natural, local, sx, sy, button, wheel);
            } catch (Exception ex) {
                _logger?.LogError("[splash] mouse: " + ex.Message);
            }
        }

        private void SendPointerTo(PointerRouter router, uint msg, uint target, Point at,
                                   uint natural, Point naturalAt, int sx, int sy, uint button, int wheel) {
            var body = SplashPointerMessage.Build(
                router?.Callback ?? SplashPointerMessage.InputCallback,
                router?.Handle ?? SplashPointerMessage.InputRouter,
                router != null && _payloadBigEndian,
                msg, target, (int)Math.Floor(at.X), (int)Math.Floor(at.Y),
                natural, (int)Math.Floor(naturalAt.X), (int)Math.Floor(naturalAt.Y),
                sx, sy, button, wheel);
            if (router != null) SendIndividualMessageToServer(router.Context, body);
            else SendIndividualMessageToServer(_idContextApp, body, SplashPointerMessage.ContextFor(_idContextRender));
        }

        /// <summary>The topmost clickable item at a point, and the point in its own pixels.</summary>
        private SplashVisual HitTestPointer(Point pt, out Point local, bool touch = false) {
            local = default(Point);
            if (_registry.TryGetObject(_sceneRootHandle, out var o) && o is SplashVisual root
                && TryMapToVisual(root, pt, out Point rootPt)) {
                bool found = false;
                return HitTestPointer(root, rootPt, ref local, ref found, 0, touch ? 4 : 0);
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
        /// <param name="shift">0 for the mouse's data bits, 4 for touch.</param>
        private static SplashVisual HitTestPointer(SplashVisual v, Point pt, ref Point local,
                                                   ref bool found, int depth, int shift) {
            uint bits = v.DataBits >> shift;
            if (depth > 128 || (bits & MouseTraversable) == 0) return null;
            // Last child is drawn on top.
            for (int i = v.Children.Count - 1; i >= 0 && !found; i--) {
                var child = v.Children[i];
                Matrix m = child.DrawingVisual.Transform?.Value ?? Matrix.Identity;
                if (!m.HasInverse) continue;
                m.Invert();
                var hit = HitTestPointer(child, m.Transform(pt), ref local, ref found, depth + 1, shift);
                if (hit != null) return hit;
            }
            if (!found) {
                if ((bits & MouseHittable) == 0
                    || !(pt.X >= 0 && pt.Y >= 0 && pt.X < v.SizeX && pt.Y < v.SizeY)) return null;
                found = true;
            }
            if ((bits & MouseReturnable) == 0) return null;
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
