using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace SoftSledWPF.Components.Shell {

    /// <summary>
    /// Touch gestures over a session, sent to Media Center as remote buttons so that
    /// they work the same with and without Remote Rendering. In menus a drag presses
    /// one arrow per item's worth of travel, the page following the finger, and a flick
    /// carries on and slows down. With Remote Rendering, lists that scroll by touch get
    /// the finger's movements instead. Over full-screen video, sideways drags skip and a
    /// double tap skips or pauses. The Android app has the same (App/TouchGestures.cs);
    /// here WPF's touch events take the place of Android's gesture detector. UI thread only.
    /// </summary>
    internal sealed class TouchGestures {

        public interface IHost {
            /// <summary>Whether touch is ours now. If not, Windows turns it into mouse input.</summary>
            bool GesturesEnabled { get; }
            /// <summary>Full-screen video with nothing of Media Center's over it.</summary>
            bool IsWatchingVideo { get; }
            /// <summary>Where the session is drawn, in the view's units.</summary>
            Rect GestureArea { get; }
            /// <summary>One arrow press: (-1,0) left, (1,0) right, (0,-1) up, (0,1) down.</summary>
            void GestureArrow(int dx, int dy);
            void GestureSkip(bool forward);
            void GesturePlayPause();
            void GestureBack();
            void GestureTap(Point pt);
            void GestureLongPress(Point pt, bool video);

            /// <summary>A drag began: false if the list there doesn't scroll by touch.</summary>
            bool GesturePanStart(Point pt, bool sideways, bool seekOnly);
            void GesturePanMove(Point pt);
            /// <summary>Speeds in units a second, 0 if the finger was still.</summary>
            void GesturePanEnd(double speedX, double speedY);
            /// <summary>What was touched is a low strip, which most likely doesn't scroll.</summary>
            bool GesturePanIsStrip { get; }
            /// <summary>Give the item there the focus, so that arrows act on it.
            /// Returns its width, 0 if there is none.</summary>
            double GestureFocus(Point pt);
            /// <summary>It has it: let go of the item.</summary>
            void GestureFocusDone();
            /// <summary>The list has moved since the drag began.</summary>
            bool GesturePanMoved { get; }
            /// <summary>It never did: remember that.</summary>
            void GesturePanNothing();
            /// <summary>Stop a list still moving after a flick; false if none was.</summary>
            bool GesturePanStop();
        }

        private const int MenuIntervalMs = 60;      // Media Center can't usefully take arrows faster
        private const int SkipIntervalMs = 300;
        private const int DoubleTapMs = 300;
        private const int TwoFingerTapMs = 300;
        private const int LongPressMs = 500;
        private const int PanIntervalMs = 30;       // each one makes Media Center redraw the list
        private const int PanAnswerMs = 600;        // by then a list that scrolls has moved
        private const int StripAnswerMs = 250;
        private const int FocusMs = 120;            // for Media Center to move the focus: arrows travel separately
        private const int SpeedMs = 100;            // a flick's speed is that of its last moments

        // In WPF units, 96 to the inch.
        private const double Slop = 8;              // less than this isn't a drag
        private const double TwoFingerSlop = 16;
        private const double DoubleTapSlop = 60;
        private const double MinFlickSpeed = 180;

        private readonly FrameworkElement _view;
        private readonly IHost _host;
        private readonly DispatcherTimer _pump, _panAnswer, _longPress;

        private int _finger = -1, _finger2 = -1;    // touch device ids, -1 = none
        private Point _down, _last;
        private readonly int[] _speedAt = new int[16];
        private readonly Point[] _speedPt = new Point[16];
        private int _speedCount;

        private bool _video;            // decided when the finger goes down
        private int _axis;              // 0 = not decided, 1 = sideways, 2 = up/down
        private double _stepX, _stepY;
        private double _travel;         // finger travel not yet turned into presses
        private int _lastPress;
        private bool _stoppedFlick;     // this touch only stopped a flick
        private bool _longPressed;

        private bool _flinging;
        private int _flungAt;
        private double _flungTo, _flingDistance, _flingMs;

        private bool _panning;          // this drag goes to the list itself
        private bool _panUnsure;        // and the list hasn't moved yet
        private int _panFrom, _panSentAt;
        private bool _panWaiting;       // _last not sent yet
        private bool _focusing;         // resting on an item until the first arrow

        private int _lastTapAt;
        private bool _tapped;           // _lastTapAt / _lastTap are valid
        private Point _lastTap;

        private bool _ignoreRest;       // a second finger came down: the rest isn't a drag
        private bool _twoFingers;
        private int _twoFingersAt;
        private Point _down2, _last2;

        public TouchGestures(FrameworkElement view, IHost host) {
            _view = view;
            _host = host;
            _pump = Timer(15, Pump);
            _panAnswer = Timer(PanAnswerMs, PanAnswer);
            _longPress = Timer(LongPressMs, LongPress);
            view.TouchDown += OnTouchDown;
            view.TouchMove += OnTouchMove;
            view.TouchUp += OnTouchUp;
            view.LostTouchCapture += OnTouchLost;
        }

        private static DispatcherTimer Timer(int ms, Action tick) {
            var t = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(ms) };
            t.Tick += (s, e) => tick();
            return t;
        }

        /// <summary>Stop watching for touches.</summary>
        public void Detach() {
            _view.TouchDown -= OnTouchDown;
            _view.TouchMove -= OnTouchMove;
            _view.TouchUp -= OnTouchUp;
            _view.LostTouchCapture -= OnTouchLost;
            _finger = _finger2 = -1;
            Stop();
        }

        /// <summary>Drop a running flick and anything not yet sent.</summary>
        public void Stop() {
            EndPan(0, 0);
            EndFocus();
            _panUnsure = false;
            _panAnswer.Stop();
            _longPress.Stop();
            _pump.Stop();
            _flinging = false;
            _travel = 0;
        }

        // ---- WPF's touch events ----

        private void OnTouchDown(object sender, TouchEventArgs e) {
            if (_finger == -1 && !_host.GesturesEnabled) return;
            e.Handled = true;           // or Windows makes a mouse click of it as well
            var pt = e.GetTouchPoint(_view).Position;
            if (_finger == -1) {
                _finger = e.TouchDevice.Id;
                _view.CaptureTouch(e.TouchDevice);
                Down(pt);
            } else if (_finger2 == -1) {
                // Not if a drag was under way: that's a stray finger.
                _twoFingers = _axis == 0 && !_ignoreRest && !_longPressed;
                _ignoreRest = true;
                Stop();
                if (!_twoFingers) return;
                _finger2 = e.TouchDevice.Id;
                _view.CaptureTouch(e.TouchDevice);
                _twoFingersAt = Now;
                _down2 = _last2 = pt;
                _down = _last;
            } else {
                _twoFingers = false;
            }
        }

        private void OnTouchMove(object sender, TouchEventArgs e) {
            int id = e.TouchDevice.Id;
            if (_finger == -1) return;
            e.Handled = true;
            var pt = e.GetTouchPoint(_view).Position;
            if (id == _finger2) _last2 = pt;
            else if (id == _finger) {
                if (!_ignoreRest) { Move(pt); return; }
                _last = pt;
            }
            if (_twoFingers && (Far(_last, _down, TwoFingerSlop) || Far(_last2, _down2, TwoFingerSlop))) _twoFingers = false;
        }

        private void OnTouchUp(object sender, TouchEventArgs e) {
            int id = e.TouchDevice.Id;
            if (_finger == -1) return;
            e.Handled = true;
            if (id != _finger && id != _finger2) return;
            if (_twoFingers && Now - _twoFingersAt < TwoFingerTapMs) _host.GestureBack();
            _twoFingers = false;
            if (id == _finger2) { _finger2 = -1; }
            else {
                _finger = -1;
                if (!_ignoreRest) Up(e.GetTouchPoint(_view).Position);
            }
            _view.ReleaseTouchCapture(e.TouchDevice);
        }

        /// <summary>Windows took the touch, e.g. for one of its own gestures.</summary>
        private void OnTouchLost(object sender, TouchEventArgs e) {
            int id = e.TouchDevice.Id;
            if (id == _finger2) { _finger2 = -1; _twoFingers = false; }
            if (id != _finger) return;      // an ordinary lift has cleared it already
            _finger = -1;
            Stop();
        }

        // ---- One finger ----

        private static int Now => Environment.TickCount;

        private static bool Far(Point a, Point b, double distance) => (a - b).LengthSquared > distance * distance;

        private double Step => _axis == 1 ? _stepX : _stepY;

        private void Down(Point pt) {
            _ignoreRest = _twoFingers = _longPressed = false;
            _stoppedFlick = _host.GesturePanStop() || _flinging;
            // Swiping again before the last one had its answer.
            if (_panUnsure && !_host.GesturePanMoved && Now - _panFrom > StripAnswerMs) _host.GesturePanNothing();
            Stop();
            _axis = 0;
            _down = _last = pt;
            _speedCount = 0;
            NoteSpeed(pt);
            _video = _host.IsWatchingVideo;
            var area = _host.GestureArea;
            // About one list row, and somewhat under one tile.
            _stepY = Math.Max(17, area.Height * 0.08);
            _stepX = Math.Max(26, area.Width * (_video ? 0.16 : 0.08));
            if (!_stoppedFlick) _longPress.Start();
        }

        private void Move(Point pt) {
            if (_longPressed) return;
            NoteSpeed(pt);
            if (_axis == 0) {
                if (!Far(pt, _down, Slop)) return;
                _longPress.Stop();
                _tapped = false;
                var t = pt - _down;
                _axis = Math.Abs(t.X) > Math.Abs(t.Y) ? 1 : 2;
                if (_host.GesturePanStart(_down, _axis == 1, seekOnly: _video)) {
                    _panning = _panUnsure = true;
                    _panFrom = Now;
                    _panAnswer.Interval = TimeSpan.FromMilliseconds(_host.GesturePanIsStrip ? StripAnswerMs : PanAnswerMs);
                    _panAnswer.Start();
                } else {
                    StartArrows();
                }
                // The first item needs less travel, so that a short swipe moves one.
                _travel = Math.Sign(_axis == 1 ? t.X : t.Y) * 0.35 * Step;
            }
            _travel += _axis == 1 ? pt.X - _last.X : pt.Y - _last.Y;
            _last = pt;
            if (_video && _axis == 2) { _travel = 0; return; }      // means nothing over video
            if (_panning) {
                _panWaiting = true;
                if (Now - _panSentAt >= PanIntervalMs) SendPan(); else _pump.Start();
                return;
            }
            Send(4);
        }

        private void Up(Point pt) {
            _longPress.Stop();
            if (_longPressed) return;
            if (_axis == 0) {
                if (!_stoppedFlick) Tap(pt);
                return;
            }
            NoteSpeed(pt);
            var speed = Speed();
            double v = _axis == 1 ? speed.X : speed.Y;
            if (!_video && Math.Abs(v) >= MinFlickSpeed) {
                if (_panning) EndPan(_axis == 1 ? v : 0, _axis == 2 ? v : 0);
                else Fling(v);
            }
            EndPan(0, 0);       // unless it was a flick
            if (!_flinging && !_panUnsure && Math.Abs(_travel) < Step) EndFocus();
        }

        private void NoteSpeed(Point pt) {
            _speedAt[_speedCount % 16] = Now;
            _speedPt[_speedCount % 16] = pt;
            _speedCount++;
        }

        /// <summary>In units a second. 0 if the finger rested before it lifted.</summary>
        private Vector Speed() {
            int newest = _speedCount - 1, oldest = newest;
            for (int i = newest - 1; i >= 0 && i > newest - 16; i--) {
                if (Now - _speedAt[i % 16] > SpeedMs) break;
                oldest = i;
            }
            int ms = _speedAt[newest % 16] - _speedAt[oldest % 16];
            return ms < 5 ? new Vector() : (_speedPt[newest % 16] - _speedPt[oldest % 16]) * (1000.0 / ms);
        }

        // ---- Dragging ----

        /// <summary>This drag presses arrows: let them act on what is under the finger,
        /// and sideways take one step for each of its widths.</summary>
        private void StartArrows() {
            if (_video) return;
            double width = _host.GestureFocus(_down);
            if (width <= 0) return;
            _focusing = true;
            _lastPress = Now + FocusMs - MenuIntervalMs;
            double area = _host.GestureArea.Width;
            if (width < area * 0.3) _stepX = Math.Max(_stepX, Math.Min(width, area * 0.2));
        }

        private void EndFocus() {
            if (!_focusing) return;
            _focusing = false;
            _host.GestureFocusDone();
        }

        private void EndPan(double vx, double vy) {
            if (!_panning) return;
            if (_panWaiting) SendPan();
            _panning = false;
            if (!_panUnsure) _travel = 0;       // the list took it all
            _host.GesturePanEnd(vx, vy);
        }

        private void SendPan() {
            _panWaiting = false;
            _panSentAt = Now;
            _host.GesturePanMove(_last);
        }

        /// <summary>The list had time to move. If it didn't, use arrows after all: for
        /// the rest of the drag, or if that is over, for what it added up to.</summary>
        private void PanAnswer() {
            _panAnswer.Stop();
            if (!_panUnsure) return;
            if (_host.GesturePanMoved) { _panUnsure = false; _travel = 0; return; }
            if (_panning && Math.Abs(_travel) < Step) {     // hardly dragged yet
                _panAnswer.Interval = TimeSpan.FromMilliseconds(100);
                _panAnswer.Start();
                return;
            }
            _panUnsure = _panning = _panWaiting = false;
            _host.GesturePanNothing();
            StartArrows();
            _travel = Clamp(_travel, 2.5 * Step);
            Send(4);
            if (_finger == -1 && Math.Abs(_travel) < Step) EndFocus();
        }

        private static double Clamp(double v, double limit) => Math.Max(-limit, Math.Min(limit, v));

        /// <summary>Turn travel into presses, no faster than Media Center can follow.
        /// Up to <paramref name="maxWaiting"/> are kept for later.</summary>
        private void Send(int maxWaiting) {
            double step = Step;
            if (Math.Abs(_travel) < step) return;
            int now = Now;
            if (now - _lastPress >= (_video ? SkipIntervalMs : MenuIntervalMs)) {
                _lastPress = now;
                EndFocus();
                bool positive = _travel > 0;        // finger moving right or down
                _travel -= positive ? step : -step;
                if (_video) _host.GestureSkip(positive);
                else if (_axis == 1) _host.GestureArrow(positive ? -1 : 1, 0);
                else _host.GestureArrow(0, positive ? -1 : 1);
            }
            _travel = Clamp(_travel, maxWaiting * step);
            if (Math.Abs(_travel) >= step) _pump.Start();
        }

        /// <summary>Carry on after a flick, as far as Android's own lists would with
        /// twice the friction: further than in proportion for a fast one.</summary>
        private void Fling(double v) {
            const double PerInch = 160.0 / 96, Friction = 1556.7;
            double k = Math.Log(0.35 * Math.Abs(v) * PerInch / Friction);
            _flingDistance = Math.Sign(v) * Friction * Math.Exp(k * 2.358 / 1.358) / PerInch;
            _flingMs = 1000 * Math.Exp(k / 1.358);
            _flungAt = Now;
            _flungTo = 0;
            _flinging = true;
            _pump.Start();
        }

        private void Pump() {
            _pump.Stop();
            if (!_view.IsVisible) { Stop(); return; }
            if (_panning) {
                if (!_panWaiting) return;
                if (Now - _panSentAt >= PanIntervalMs) SendPan(); else _pump.Start();
                return;
            }
            if (_panUnsure) return;     // these presses may not be needed
            if (_flinging) {
                double t = Math.Min(1, (Now - _flungAt) / _flingMs);
                double at = _flingDistance * (1 - Math.Pow(1 - t, 2.358));
                _travel += at - _flungTo;
                _flungTo = at;
                if (t >= 1) _flinging = false;
            }
            Send(_flinging ? 1 : 4);
            if (_flinging) _pump.Start();
            else if (_finger == -1 && Math.Abs(_travel) < Step) EndFocus();
        }

        // ---- Tapping ----

        private void Tap(Point pt) {
            bool twice = _video && _tapped && Now - _lastTapAt < DoubleTapMs && !Far(pt, _lastTap, DoubleTapSlop);
            _tapped = _video;
            _lastTapAt = Now;
            _lastTap = pt;
            if (!twice) { _host.GestureTap(pt); return; }

            // Sides skip, and each further tap skips again; the centre pauses.
            var area = _host.GestureArea;
            double third = area.Width / 3;
            if (pt.X < area.Left + third) _host.GestureSkip(false);
            else if (pt.X > area.Right - third) _host.GestureSkip(true);
            else { _tapped = false; _host.GesturePlayPause(); }
        }

        private void LongPress() {
            _longPress.Stop();
            if (_finger == -1 || _axis != 0 || _ignoreRest) return;
            _longPressed = true;
            _tapped = false;
            _host.GestureLongPress(_last, _video);
        }
    }
}
