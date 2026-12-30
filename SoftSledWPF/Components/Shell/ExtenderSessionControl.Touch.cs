using System.Windows;
using System.Windows.Input;
using SoftSled.Components.Communication;
using SoftSled.Components.Splash;

namespace SoftSledWPF.Components.Shell {

    // Touch screens: what the gestures in TouchGestures do to the session.
    public partial class ExtenderSessionControl : TouchGestures.IHost {

        // PS/2 Set-1 scan codes, 0x100 = extended.
        private static readonly int[] ChordBack = { 0x0E };                 // Backspace
        private static readonly int[] ChordInfo = { 0x1D, 0x20 };           // Ctrl+D
        private static readonly int[] ChordPlayPause = { 0x1D, 0x19 };      // Ctrl+P
        private static readonly int[] ChordSkipForward = { 0x119 };         // Next Track
        private static readonly int[] ChordSkipBack = { 0x110 };            // Previous Track
        private static readonly int[] ChordLeft = { 0x14B }, ChordRight = { 0x14D },
                                      ChordUp = { 0x148 }, ChordDown = { 0x150 };

        private TouchGestures _touch;
        private bool _touchEnabled = true;      // SoftSledConfig.EnableTouchGestures

        private void AttachTouch() {
            if (_touch == null) _touch = new TouchGestures(MouseInputLayer, this);
            ApplyTouchPolicy();
        }

        private void DetachTouch() {
            _touch?.Detach();
            _touch = null;
        }

        /// <summary>Windows' own press-and-hold and pen flicks would hold touches back
        /// to see what they become.</summary>
        private void ApplyTouchPolicy() {
            Stylus.SetIsPressAndHoldEnabled(MouseInputLayer, !_touchEnabled);
            Stylus.SetIsFlicksEnabled(MouseInputLayer, !_touchEnabled);
            Stylus.SetIsTapFeedbackEnabled(MouseInputLayer, !_touchEnabled);
        }

        /// <summary>A mouse event Windows made from a touch that is ours.</summary>
        private bool IsFromTouch(MouseEventArgs e) =>
            _touchEnabled && _sessionActive && e.StylusDevice?.TabletDevice?.Type == TabletDeviceType.Touch;

        private bool RemoteUi => _splashController != null && _splashController.CanSendPointer
                                 && splashHost.Visibility == Visibility.Visible;

        private Point ToSplash(Point pt) => MouseInputLayer.TranslatePoint(pt, splashHost);

        bool TouchGestures.IHost.GesturesEnabled => _touchEnabled && _sessionActive && freeRdpClient != null;

        bool TouchGestures.IHost.IsWatchingVideo => IsMediaFocused();

        Rect TouchGestures.IHost.GestureArea {
            get {
                var all = new Rect(0, 0, MouseInputLayer.ActualWidth, MouseInputLayer.ActualHeight);
                var bmp = RemoteUi ? null : freeRdpClient?.Bitmap;
                if (bmp == null || all.Width <= 0 || all.Height <= 0) return all;
                double scale = System.Math.Min(all.Width / bmp.PixelWidth, all.Height / bmp.PixelHeight);
                double w = bmp.PixelWidth * scale, h = bmp.PixelHeight * scale;
                return new Rect((all.Width - w) / 2, (all.Height - h) / 2, w, h);
            }
        }

        void TouchGestures.IHost.GestureArrow(int dx, int dy) =>
            SendChord(dx < 0 ? ChordLeft : dx > 0 ? ChordRight : dy < 0 ? ChordUp : ChordDown);
        void TouchGestures.IHost.GestureSkip(bool forward) => SendChord(forward ? ChordSkipForward : ChordSkipBack);
        void TouchGestures.IHost.GesturePlayPause() => SendChord(ChordPlayPause);
        void TouchGestures.IHost.GestureBack() => SendChord(ChordBack);

        void TouchGestures.IHost.GestureTap(Point pt) {
            MouseInputLayer.Focus();
            if (_mouseEnabled) TouchClick(pt, false);
        }

        void TouchGestures.IHost.GestureLongPress(Point pt, bool video) {
            MouseInputLayer.Focus();
            if (_mouseEnabled && !video) TouchClick(pt, true);
            else SendChord(ChordInfo);
        }

        private void TouchClick(Point pt, bool right) {
            if (RemoteUi) {
                _splashController.PointerTap(ToSplash(pt), right ? SplashPointerMessage.ButtonRight : SplashPointerMessage.ButtonLeft);
                return;
            }
            if (!MouseGatesOpen() || !TryMapToRdp(MouseInputLayer.TranslatePoint(pt, rdpDisplay), out var x, out var y)) return;
            ushort button = right ? SoftSledNative.PTR_FLAGS_BUTTON2 : SoftSledNative.PTR_FLAGS_BUTTON1;
            SendMouseMove(x, y);
            freeRdpClient.SendMouse((ushort)(SoftSledNative.PTR_FLAGS_DOWN | button), x, y);
            freeRdpClient.SendMouse(button, x, y);
        }

        // Real scrolling is only possible with Remote Rendering, where the list under
        // the finger is known.
        bool TouchGestures.IHost.GesturePanStart(Point pt, bool sideways, bool seekOnly) =>
            RemoteUi && _splashController.PanStart(ToSplash(pt), sideways, seekOnly);
        void TouchGestures.IHost.GesturePanMove(Point pt) { if (RemoteUi) _splashController.PanMove(ToSplash(pt)); }
        void TouchGestures.IHost.GesturePanEnd(double speedX, double speedY) => _splashController?.PanEnd(speedX, speedY);
        bool TouchGestures.IHost.GesturePanIsStrip => _splashController?.PanIsStrip == true;
        double TouchGestures.IHost.GestureFocus(Point pt) => RemoteUi ? _splashController.PointerFocus(ToSplash(pt)) : 0;
        void TouchGestures.IHost.GestureFocusDone() => _splashController?.PointerLeave();
        bool TouchGestures.IHost.GesturePanMoved => _splashController?.PanMoved == true;
        void TouchGestures.IHost.GesturePanNothing() => _splashController?.PanNothing();
        bool TouchGestures.IHost.GesturePanStop() => RemoteUi && _splashController.PanStop();
    }
}
