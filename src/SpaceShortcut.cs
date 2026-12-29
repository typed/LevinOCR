using System;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace LevinOCR
{
    // Observe only the space key and its modifiers. Never consume game input.
    internal sealed class SpaceShortcut : IDisposable
    {
        [DllImport("user32.dll")]
        static extern short GetAsyncKeyState(int key);
        readonly Func<int, bool> down;

        readonly DispatcherTimer timer = new(DispatcherPriority.Input) {
            Interval = TimeSpan.FromMilliseconds(15)
        };
        readonly Action trigger;
        bool wasDown;

        public SpaceShortcut(Action trigger, Func<int, bool> isKeyDown = null)
        {
            this.trigger = trigger;
            down = isKeyDown ?? (key => GetAsyncKeyState(key) < 0);
            wasDown = down(0x20);
            timer.Tick += Poll;
            timer.Start();
        }

        void Poll(object sender, EventArgs args)
        {
            bool space = down(0x20);
            bool modified = space && (down(0x10) || down(0x11) || down(0x12) || down(0x5B) || down(0x5C));
            if (Pressed(ref wasDown, space, modified)) trigger();
        }

        internal static bool Pressed(ref bool previous, bool down, bool modified)
        {
            bool pressed = down && !previous && !modified;
            previous = down;
            return pressed;
        }

        public void Dispose()
        {
            timer.Stop();
            timer.Tick -= Poll;
        }
    }
}
