using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DPoint = System.Drawing.Point;
using DRect = System.Drawing.Rectangle;
using Forms = System.Windows.Forms;

namespace LevinOCR
{
    // No mouse hooks. Check the pointer in physical desktop pixels, including
    // negative coordinates on monitors to the left of the primary display.
    internal sealed class RegionHighlight : IDisposable
    {
        const int ExtendedStyle = -20;
        const int Transparent = 0x20, ToolWindow = 0x80, NoActivate = 0x08000000;
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        static extern IntPtr GetStyle(IntPtr hwnd, int index);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
        static extern IntPtr SetStyle(IntPtr hwnd, int index, IntPtr value);

        readonly DispatcherTimer timer = new DispatcherTimer(DispatcherPriority.Background) {
            Interval = TimeSpan.FromMilliseconds(75)
        };
        DRect? area;
        Window overlay;
        bool excluded, disposed;
        internal bool Visible => overlay?.IsVisible == true;
        internal bool Excluded => excluded;
        internal DRect Bounds => overlay == null ? DRect.Empty : Desktop.BoundsOf(overlay);

        public RegionHighlight()
        {
            timer.Tick += (_,_) => Update(Forms.Cursor.Position);
        }

        public void Track(DRect? region)
        {
            if (disposed) return;
            timer.Stop();
            overlay?.Hide();
            area = region;
            if (area.HasValue) timer.Start();
        }

        void Create(DRect region)
        {
            var edge = new Border {
                BorderBrush = new SolidColorBrush(Color.FromArgb(224, 21, 218, 187)),
                BorderThickness = new Thickness(2), SnapsToDevicePixels = true
            };
            overlay = new Window {
                ShowActivated = false, ShowInTaskbar = false, Focusable = false,
                Topmost = true, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.Manual,
                AllowsTransparency = true, Background = Brushes.Transparent,
                IsHitTestVisible = false, Content = edge, Width = 1, Height = 1
            };
            var hwnd = new WindowInteropHelper(overlay).EnsureHandle();
            var old = GetStyle(hwnd, ExtendedStyle).ToInt64();
            var styles = new IntPtr(old | Transparent | ToolWindow | NoActivate);
            SetStyle(hwnd, ExtendedStyle, styles);
            if ((GetStyle(hwnd, ExtendedStyle).ToInt64() & Transparent) == 0)
                throw new InvalidOperationException("无法启用鼠标穿透。");
            Desktop.Place(overlay, region);
            excluded = Desktop.Exclude(overlay);
            if (excluded) edge.Background = new SolidColorBrush(Color.FromArgb(32, 19, 215, 183));
        }

        internal void Update(DPoint pointer)
        {
            if (disposed || !area.HasValue) return;
            bool inside = area.Value.Contains(pointer);
            if (inside == Visible) return;
            if (!inside) { overlay.Hide(); return; }
            try {
                var bounds = area.Value;
                if (overlay == null) Create(bounds);
                // If the OS cannot exclude a layered window, only draw the
                // outline outside the OCR region. Never tint the sampled pixels.
                if (!excluded) bounds.Inflate(8, 8);
                Desktop.Place(overlay, bounds);
                overlay.Show();
                Desktop.Place(overlay, bounds);
            }
            catch (Exception) {
                // A display change or unavailable layered window should not stop OCR.
                Track(null);
                overlay?.Close();
                overlay = null;
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            timer.Stop();
            overlay?.Close();
            overlay = null;
        }
    }
}
