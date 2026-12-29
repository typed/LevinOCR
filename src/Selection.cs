using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using Forms = System.Windows.Forms;
using DRect = System.Drawing.Rectangle;
using DPoint = System.Drawing.Point;

namespace LevinOCR
{
    internal static class Desktop
    {
        [DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int left, int top,
                                        int width, int height, int flags);
        [DllImport("user32.dll")]
        static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
        [DllImport("user32.dll")]
        static extern bool GetWindowRect(IntPtr hwnd, out Bounds rect);
        [StructLayout(LayoutKind.Sequential)]
        struct Bounds { public int Left, Top, Right, Bottom; }

        public static void Place(Window window, DRect rect)
        {
            var handle = new WindowInteropHelper(window).Handle;
            SetWindowPos(handle, IntPtr.Zero, rect.Left, rect.Top, rect.Width, rect.Height, 0x14);
        }

        public static DRect BoundsOf(Window window)
        {
            GetWindowRect(new WindowInteropHelper(window).Handle, out var r);
            return DRect.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
        }

        public static bool Exclude(Window window) =>
            Environment.OSVersion.Version.Build >= 19041 &&
            SetWindowDisplayAffinity(new WindowInteropHelper(window).Handle, 0x11);

        public static DRect Near(DRect area, System.Drawing.Size size, DRect screen)
        {
            var candidates = new[] {
                new DPoint(area.Left + (area.Width - size.Width) / 2, area.Bottom + 14),
                new DPoint(area.Left + (area.Width - size.Width) / 2, area.Top - size.Height - 14),
                new DPoint(area.Right + 14, area.Top), new DPoint(area.Left - size.Width - 14, area.Top)
            };
            return candidates.Select(p => new DRect(
                Math.Max(screen.Left, Math.Min(p.X, screen.Right - size.Width)),
                Math.Max(screen.Top, Math.Min(p.Y, screen.Bottom - size.Height)), size.Width, size.Height))
                .OrderBy(r => {
                    var overlap = DRect.Intersect(area, r);
                    return (long)overlap.Width * overlap.Height;
                }).First();
        }
    }

    // This transparent window draws only a mask. No full-screen image is needed.
    internal sealed class Selection : Window
    {
        readonly Canvas canvas = new Canvas { Background = new SolidColorBrush(Color.FromArgb(1,0,0,0)) };
        readonly Path mask = new Path { Fill = new SolidColorBrush(Color.FromArgb(105, 6, 18, 24)) };
        readonly Rectangle border = new Rectangle {
            Stroke = new SolidColorBrush(Color.FromRgb(64, 252, 209)), StrokeThickness = 2,
            Visibility = Visibility.Collapsed
        };
        readonly TextBlock text = new TextBlock {
            FontFamily = new FontFamily("Microsoft YaHei UI"), FontSize = 14, Foreground = Brushes.White
        };
        readonly Border badge;
        readonly DRect desktop = Forms.SystemInformation.VirtualScreen;
        DPoint? start;
        bool done;
        public DRect Region { get; private set; }

        public Selection()
        {
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            Cursor = Cursors.Cross;
            Content = canvas;
            badge = new Border {
                Background = new SolidColorBrush(Color.FromRgb(11, 46, 48)), Padding = new Thickness(14, 8, 14, 8),
                CornerRadius = new CornerRadius(7), Child = text
            };
            canvas.Children.Add(mask);
            canvas.Children.Add(border);
            canvas.Children.Add(badge);
            SourceInitialized += (_,_) => Desktop.Place(this, desktop);
            Loaded += (_,_) => {
                Desktop.Place(this, desktop);
                Activate();
                UpdateMask();
            };
            SizeChanged += (_,_) => { if (IsLoaded) UpdateMask(); };
            KeyDown += (_,e) => { if (e.Key == Key.Escape) Finish(false); };
            MouseRightButtonDown += (_,_) => Finish(false);
            MouseLeftButtonDown += (_,_) => {
                start = Forms.Cursor.Position;
                CaptureMouse();
                UpdateMask();
            };
            MouseMove += (_,_) => UpdateMask();
            MouseLeftButtonUp += (_,_) => {
                if (!start.HasValue) return;
                UpdateMask();
                ReleaseMouseCapture();
                if (Region.Width >= 24 && Region.Height >= 14) Finish(true);
                else { start = null; UpdateMask("选区太小，请重新拖动"); }
            };
            Deactivated += (_,_) => { if (IsLoaded) Finish(false); };
            Closing += (_,_) => done = true;
        }

        internal static DRect Between(DPoint a, DPoint b) => DRect.FromLTRB(
            Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));

        void Finish(bool ok)
        {
            if (done) return;
            done = true;
            DialogResult = ok;
        }

        void UpdateMask(string message = null)
        {
            if (done || !IsLoaded) return;
            var cursor = Forms.Cursor.Position;
            var point = PointFromScreen(new Point(cursor.X, cursor.Y));
            var full = new RectangleGeometry(new Rect(0, 0, ActualWidth, ActualHeight));
            if (start.HasValue)
            {
                Region = Between(start.Value, cursor);
                var anchor = PointFromScreen(new Point(start.Value.X, start.Value.Y));
                var hole = new Rect(anchor, point);
                mask.Data = new CombinedGeometry(GeometryCombineMode.Exclude, full, new RectangleGeometry(hole));
                border.Visibility = Visibility.Visible;
                Canvas.SetLeft(border, hole.Left);
                Canvas.SetTop(border, hole.Top);
                border.Width = hole.Width;
                border.Height = hole.Height;
                text.Text = Region.Width + " × " + Region.Height + "    松开确认  ·  Esc 取消";
            }
            else
            {
                mask.Data = full;
                border.Visibility = Visibility.Collapsed;
                text.Text = message ?? "拖动鼠标框选翻译区域    ·    Esc 取消";
            }
            badge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var limit = Forms.Screen.FromPoint(cursor).Bounds;
            var bottomRight = PointFromScreen(new Point(limit.Right, limit.Bottom));
            double x = point.X + 16, y = point.Y + 20;
            if (x + badge.DesiredSize.Width > bottomRight.X) x = point.X - badge.DesiredSize.Width - 16;
            if (y + badge.DesiredSize.Height > bottomRight.Y) y = point.Y - badge.DesiredSize.Height - 20;
            Canvas.SetLeft(badge, Math.Max(0, x));
            Canvas.SetTop(badge, Math.Max(0, y));
        }
    }
}
