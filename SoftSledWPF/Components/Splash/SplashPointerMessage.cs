using System;

namespace SoftSled.Components.Splash {

    /// <summary>
    /// Builds the message that tells WMC about the mouse in Remote UI mode:
    /// LocalInputCallback_OnInput (Splash::Desktop, not in MS-RRSP2), as read by
    /// InputManager in Microsoft.MediaCenter.UI.dll.
    ///
    /// <para>For an extender WMC runs in "split desktop" mode: drawing goes over
    /// the wire, but its input router lives on a second, local connection inside
    /// ehshell.exe, so it is never announced to us. Incoming messages are matched
    /// to a connection by the sender context they carry, and everything on that
    /// connection is numbered in creation order, so the address can be worked out:
    /// see <see cref="InputCallback"/>, <see cref="InputRouter"/> and
    /// <see cref="ContextFor"/>. WMC ignores a message for an object that isn't
    /// an input router.</para>
    ///
    /// <para>An add-in runs in a process of its own (ehexthost) and does announce
    /// its input router to us, so its address comes from that: see
    /// SplashController.DispatchInputRouter.</para>
    /// </summary>
    internal static class SplashPointerMessage {

        // Win32 mouse messages, which WMC takes as they are.
        public const uint Move = 0x200, LeftDown = 0x201, LeftUp = 0x202,
                          RightDown = 0x204, RightUp = 0x205,
                          MiddleDown = 0x207, MiddleUp = 0x208,
                          Wheel = 0x20A, Leave = 0x2A3;

        // WMC's MouseButtons.
        public const uint ButtonLeft = 1, ButtonRight = 2, ButtonMiddle = 4;

        // Callbacks count from 2: render port, data buffer, then input.
        public const uint InputCallback = 4, FormCallback = 5;

        // Handles count from 0x01000000: broker and three messaging classes (0-3),
        // three desktop classes (4-6), desktop manager (7), then what
        // RenderingSession.StartRendering adds to this connection too: twenty
        // rendering classes (8-27) and a null device (28). Form (29), router (30).
        public const uint Form = 0x0100001D, InputRouter = 0x0100001E;

        /// <summary>The local connection is made straight after the drawing one.</summary>
        public static uint ContextFor(uint renderContext) => renderContext + 1;

        private const int OuterSize = 20, InnerSize = 68, WindowInput = 4;
        private const uint OnMouseIdle = 9;

        /// <summary>
        /// LocalFormWindowCallback_OnMouseIdle: whether the mouse is resting. WMC
        /// shows its mouse toolbars (back, home, clock, transport) while it isn't.
        /// </summary>
        public static byte[] BuildIdle(bool idle) {
            var buf = new byte[20];
            void Put(int p, uint v) => Buffer.BlockCopy(BitConverter.GetBytes(v), 0, buf, p, 4);
            Put(0, (uint)buf.Length);       // cbSize
            Put(4, OnMouseIdle);            // nMsg
            Put(8, FormCallback);           // idObjectSubject
            Put(12, Form);                  // target
            Put(16, idle ? 1u : 0u);        // fNewIdle
            return buf;
        }

        /// <summary>
        /// Positions are in the item's own pixels (x, y for the target; naturalX,
        /// naturalY for the item actually under the pointer, which differs while a
        /// button is held). Little-endian for WMC itself, whose connection is local
        /// to its PC; big-endian for an add-in, whose connection is the one to us.
        /// </summary>
        public static byte[] Build(uint callback, uint router, bool bigEndian, uint message, uint target, int x, int y,
                                   uint natural, int naturalX, int naturalY,
                                   int screenX, int screenY,
                                   uint button, int wheelDelta) {
            var buf = new byte[OuterSize + InnerSize];
            int p = 0;
            void Put16(int v) {
                buf[p++] = (byte)(bigEndian ? v >> 8 : v);
                buf[p++] = (byte)(bigEndian ? v : v >> 8);
            }
            void Put(uint v) {
                Put16((int)(bigEndian ? v >> 16 : v & 0xFFFF));
                Put16((int)(bigEndian ? v & 0xFFFF : v >> 16));
            }
            Put((uint)buf.Length);                          // cbSize
            Put(0);                                         // nMsg = OnInput
            Put(callback);                                  // idObjectSubject
            Put(router);                                    // target
            Put((uint)InnerSize << 16 | (uint)OuterSize);   // inputInfo: size, offset

            Put(InnerSize);                                 // cbSize
            Put(0);                                         // nMsg
            Put(0);                                         // idObjectSubject
            Put(0);                                         // ownerCookie
            Put(WindowInput);                               // ownerMessage
            Put(message);
            Put(target);
            Put((uint)x); Put((uint)y);
            Put(natural);
            Put((uint)naturalX); Put((uint)naturalY);
            Put((uint)screenX); Put((uint)screenY);
            // nModifiers must not say that a button is held (0x10, 0x20, 0x40).
            // WMC would then capture the mouse, which passes one of our items to
            // its local window. That window doesn't know the item, and ehshell
            // dies: "Shell exited unexpectedly". WMC's own simulated click
            // (Gadget.AccSimulateClick) sends 0 as well.
            Put(0);
            Put(button);
            Put16((short)Math.Max(short.MinValue, Math.Min(short.MaxValue, wheelDelta)));
            return buf;
        }

        // WMC's GestureType and GestureFlags.
        public const uint TouchStart = 1, TouchEnd = 2, Pan = 4;
        public const uint PanBegin = 1, PanEnd = 2, PanInertia = 4;

        private const int GestureSize = 52, GestureInput = 5;

        /// <summary>
        /// A finger on the screen, as Windows 7's touch would report it. In order:
        /// TouchStart; Pan with PanBegin; any number of Pan with no flags (WMC drops
        /// them without the begin); Pan with PanEnd, plus PanInertia after a flick;
        /// TouchEnd. <paramref name="sequence"/> is the same for all of them.
        ///
        /// <para>x and y are in WMC's window, or for a flick the speed in pixels a
        /// second. WMC then slows the list down by itself.</para>
        /// </summary>
        public static byte[] BuildGesture(uint callback, uint router, bool bigEndian, uint type, uint flags,
                                          uint sequence, uint target, int x, int y, int itemX, int itemY) {
            var buf = new byte[OuterSize + GestureSize];
            int p = 0;
            void Put(uint v, bool swap) {
                for (int i = 0; i < 4; i++) buf[p++] = (byte)(v >> (swap ? 24 - 8 * i : 8 * i));
            }
            Put((uint)buf.Length, bigEndian);                          // cbSize
            Put(0, bigEndian);                                         // nMsg = OnInput
            Put(callback, bigEndian);                                  // idObjectSubject
            Put(router, bigEndian);                                    // target
            Put((uint)GestureSize << 16 | (uint)OuterSize, bigEndian); // inputInfo: size, offset

            Put(GestureSize, bigEndian);                               // cbSize
            Put(0, bigEndian);                                         // nMsg
            Put(0, bigEndian);                                         // idObjectSubject
            Put(0, bigEndian);                                         // ownerCookie
            Put(GestureInput, bigEndian);                              // ownerMessage
            Put(target, bigEndian);
            Put(type, bigEndian);
            Put(flags, bigEndian);
            Put(sequence, bigEndian);
            // For TouchStart and TouchEnd WMC forgets to swap the points
            // (InputManager.OnInput starts at the end of the message).
            bool big = bigEndian && type == Pan;
            Put((uint)x, big); Put((uint)y, big);
            Put((uint)itemX, big); Put((uint)itemY, big);
            return buf;
        }
    }
}
