using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.Versioning;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;
using Forms = System.Windows.Forms;
using DRect = System.Drawing.Rectangle;

[assembly: AssemblyTitle("LevinOCR 屏幕翻译")]
[assembly: AssemblyProduct("LevinOCR")]
[assembly: AssemblyVersion("1.6.0.0")]
[assembly: TargetFramework(".NETFramework,Version=v4.8")]

namespace LevinOCR
{
    internal static class Program
    {
        [STAThread]
        static void Main()
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            try {
                var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
                var panel = new ControlPanel();
                app.Run(panel.Window);
            }
            catch (Exception e) {
                MessageBox.Show(e.GetBaseException().Message, "LevinOCR 启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    internal static class Views
    {
        public static Window Load(string file)
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(file);
            var window = (Window)XamlReader.Load(stream);
            var title = (Grid)window.FindName("TitleBar");
            title.MouseLeftButtonDown += (_, e) => {
                if (e.LeftButton == MouseButtonState.Pressed) window.DragMove();
            };
            return window;
        }
        public static T Get<T>(this Window window, string name) where T : FrameworkElement =>
            (T)window.FindName(name);

        public static async Task<DRect?> Pick(Window parent)
        {
            parent.Hide();
            await Task.Delay(150);
            try {
                var overlay = new Selection();
                bool ok = overlay.ShowDialog() == true;
                await Task.Delay(100);
                if (ok) return overlay.Region;
            }
            catch (Exception e) { MessageBox.Show(e.Message, "无法打开选区"); }
            return null;
        }
    }

    internal sealed class ControlPanel
    {
        public Window Window { get; } = Views.Load("Main.xaml");
        readonly ComboBox from, provider;
        readonly TextBox email, interval;
        readonly RadioButton manual;
        int intervalMs;
        readonly PasswordBox apiKey;
        readonly RegionHighlight highlight = new();
        Translator translator;
        readonly Button start, languages;
        readonly TextBlock hint;
        LanguageOption Source => (LanguageOption)from.SelectedItem;
        DRect? region;
        bool picking;

        public ControlPanel(string appDirectory = null)
        {
            from = Window.Get<ComboBox>("From");
            Window.Get<TextBlock>("To").Text = LanguageOption.Target.Name;
            provider = Window.Get<ComboBox>("Provider");
            email = Window.Get<TextBox>("Email");
            interval = Window.Get<TextBox>("Interval");
            manual = Window.Get<RadioButton>("Manual");
            manual.Checked += (_,_) => Validate();
            manual.Unchecked += (_,_) => Validate();
            interval.TextChanged += (_,_) => Validate();
            foreach (Button preset in Window.Get<Panel>("Presets").Children)
                preset.Click += (_,_) => interval.Text = (string)preset.Tag;
            apiKey = Window.Get<PasswordBox>("ApiKey");
            var keyLabel = Window.Get<TextBlock>("KeyLabel");
            provider.ItemsSource = new[] { "MyMemory · 匿名", "MyMemory · 使用邮箱", "Google 翻译 · 非官方接口",
                                          "DeepSeek Flash · 按量计费" };
            start = Window.Get<Button>("Start");
            languages = Window.Get<Button>("Languages");
            hint = Window.Get<TextBlock>("Hint");
            var options = LanguageOption.LoadSources();
            from.ItemsSource = options;
            from.SelectedItem = options.FirstOrDefault(o => o.Pack != null) ?? options[0];
            from.SelectionChanged += (_,_) => { translator = null; Validate(); };
            provider.SelectionChanged += (_,_) => {
                translator = null;
                if ((Service)provider.SelectedIndex != Service.MyMemoryEmail) email.Clear();
                if ((Service)provider.SelectedIndex == Service.DeepSeek) {
                    var key = DeepSeekApi.ReadKey(appDirectory ?? AppDomain.CurrentDomain.BaseDirectory);
                    apiKey.Password = key;
                    if (key.Length>0) keyLabel.Text = "DeepSeek API Key · 已从文件读取";
                } else apiKey.Clear();
                Validate();
            };
            email.TextChanged += (_,_) => { translator = null; Validate(); };
            apiKey.PasswordChanged += (_,_) => {
                translator = null;
                keyLabel.Text = "DeepSeek API Key · 手动输入不会保存";
                Validate();
            };
            Window.Get<Button>("CreateKey").Click += (_,_) => {
                const string url = "https://platform.deepseek.com/api_keys";
                try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
                catch { MessageBox.Show(Window, "请在浏览器中打开 " + url, "获取密钥"); }
            };
            Window.Closed += (_,_) => highlight.Dispose();
            Window.StateChanged += (_,_) => highlight.Track(Window.WindowState == WindowState.Minimized ? null : region);
            Window.Get<Button>("Quit").Click += (_,_) => Window.Close();
            Window.Get<Button>("Minimize").Click += (_,_) => Window.WindowState = WindowState.Minimized;
            Window.Get<Button>("Select").Click += async (_,_) => await PickRegion();
            languages.Click += (_,_) => {
                try { Process.Start(new ProcessStartInfo("ms-settings:regionlanguage") { UseShellExecute = true }); }
                catch { MessageBox.Show("请打开 Windows 设置 → 时间和语言 → 语言和区域。"); }
            };
            start.Click += async (_,_) => {
                if (picking || !start.IsEnabled) return;
                if (!region.HasValue && !await PickRegion(false)) return;
                Begin();
            };
            provider.SelectedIndex = (int)Service.DeepSeek;
        }

        internal static bool ParseInterval(string input, out int milliseconds)
        {
            milliseconds = 0;
            if (!decimal.TryParse(input.Trim().Replace('。','.').Replace('．','.'),
                                  NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture,
                                  out var seconds) || seconds < 0.25m || seconds > 3600m ||
                seconds * 1000 != decimal.Truncate(seconds * 1000)) return false;
            milliseconds = (int)(seconds * 1000);
            return true;
        }

        void Validate()
        {
            bool missing = Source?.Pack == null;
            var service = (Service)provider.SelectedIndex;
            bool useMail = service == Service.MyMemoryEmail;
            bool paid = service == Service.DeepSeek;
            bool valid = paid ? DeepSeekApi.ValidKey(apiKey.Password.Trim()) :
                         !useMail || Translator.ValidEmail(email.Text.Trim());
            Window.Get<StackPanel>("EmailPanel").Visibility = useMail ? Visibility.Visible : Visibility.Collapsed;
            Window.Get<StackPanel>("KeyPanel").Visibility = paid ? Visibility.Visible : Visibility.Collapsed;
            Window.Get<TextBlock>("StartLabel").Text = paid ? "开始翻译 · 按量计费" : "开始翻译";
            Window.Get<TextBlock>("Privacy").Text = paid ? (valid ?
                "仅发送识别文字至 DeepSeek，输入和输出均按量计费" :
                "请填写 API Key，或检查程序目录中的 deepseek_apikey.txt") :
                !valid ? "请输入有效的联系邮箱，或切换翻译服务" :
                useMail ? "本地识别 · MyMemory 邮箱模式每天可用 50,000 字符" :
                service == Service.Google ? "截图在本机识别，识别文字发送至 Google 翻译" :
                "本地识别 · 文字发送至 MyMemory，匿名每天 5,000 字符";
            bool useSpace = manual.IsChecked == true;
            Window.Get<Grid>("Timing").Visibility = useSpace ? Visibility.Collapsed : Visibility.Visible;
            Window.Get<TextBlock>("ManualHint").Visibility = useSpace ? Visibility.Visible : Visibility.Collapsed;
            bool validTime = useSpace || ParseInterval(interval.Text, out intervalMs);
            if (!validTime)
                Window.Get<TextBlock>("Privacy").Text = "检查间隔应为 0.25 至 3600 秒，最多三位小数";
            interval.Foreground = validTime ? Brushes.Black : Brushes.Firebrick;
            start.IsEnabled = !missing && valid && validTime;
            languages.Visibility = missing ? Visibility.Visible : Visibility.Collapsed;
            hint.Foreground = (Brush)new BrushConverter().ConvertFromString(
                missing ? "#A65115" : "#627A77");
            hint.Text = missing ? $"缺少{Source?.Name} OCR 包，安装后请重启 LevinOCR。" :
                Source.Compatible ? "使用中文 OCR 兼容识别英语，安装英语包可提高准确率。" :
                "已启用 Windows 本机文字识别";
        }

        void SetRegion(DRect rect)
        {
            region = rect;
            highlight.Track(rect);
            Window.Get<TextBlock>("RegionTitle").Text = rect.Width + " × " + rect.Height + " 像素";
            Window.Get<TextBlock>("RegionDetail").Text = "起点 (" + rect.Left + ", " + rect.Top + ")  ·  点击重新框选";
        }

        async Task<bool> PickRegion(bool restore = true)
        {
            if (picking) return false;
            picking = true;
            highlight.Track(null);
            var selected = await Views.Pick(Window);
            picking = false;
            if (selected.HasValue) SetRegion(selected.Value);
            else highlight.Track(region);
            if (restore || !selected.HasValue) { Window.Show(); Window.Activate(); }
            return selected.HasValue;
        }

        void Begin()
        {
            try
            {
                Window.Hide();
                translator ??= new Translator(Source.Code, LanguageOption.Target.Code, service: (Service)provider.SelectedIndex,
                                              email: email.Text.Trim(), apiKey: apiKey.Password.Trim());
                var floating = new FloatingPanel(Source, SetRegion, translator, highlight,
                                                 manual.IsChecked == true ? null : intervalMs);
                floating.Window.Closed += (_,_) => { Window.Show(); Window.Activate(); };
                floating.Start(region.Value);
            }
            catch (Exception e) {
                Window.Show();
                MessageBox.Show(Window, e.GetBaseException().Message, "无法开始翻译");
            }
        }
    }

    internal sealed class FloatingPanel
    {
        public Window Window { get; } = Views.Load("Float.xaml");
        readonly LanguageOption source;
        readonly Translator translator;
        readonly int? intervalMs;
        readonly Func<int, bool> isKeyDown;
        SpaceShortcut shortcut;
        readonly RegionHighlight highlight;
        readonly Action<DRect> remember;
        readonly Button pause, copy;
        readonly TextBlock result, original;
        readonly Ellipse light;
        LiveSession session;
        DRect area;
        bool excluded, paused;
        string translation;
        Phase phase;

        public FloatingPanel(LanguageOption source, Action<DRect> remember,
                             Translator translator, RegionHighlight highlight, int? intervalMs = 750,
                             Func<int, bool> isKeyDown = null)
        {
            this.source = source;
            this.remember = remember;
            this.translator = translator;
            this.highlight = highlight;
            this.intervalMs = intervalMs;
            this.isKeyDown = isKeyDown;
            Window.Get<TextBlock>("Pair").ToolTip = intervalMs.HasValue ?
                $"检查间隔 {intervalMs / 1000.0:0.###} 秒" : "手动翻译 · 在游戏中按空格翻译一次";
            // Don't let space also click a previously focused toolbar button.
            if (!intervalMs.HasValue)
                Window.PreviewKeyDown += (_,e) => { if (e.Key == Key.Space) e.Handled = true; };
            pause = Window.Get<Button>("Pause");
            copy = Window.Get<Button>("Copy");
            result = Window.Get<TextBlock>("Result");
            original = Window.Get<TextBlock>("Original");
            light = Window.Get<Ellipse>("Light");
            pause.Click += (_,_) => {
                if (!paused) {
                    Stop();
                    pause.Content = "继续";
                    paused = true;
                    Status();
                    if (translation == null) result.Text = "已暂停";
                }
                else Resume();
            };
            copy.Click += async (_,_) => {
                if (translation == null) return;
                try { Clipboard.SetText(translation); copy.Content = "已复制"; }
                catch { copy.Content = "请重试"; }
                await Task.Delay(1200);
                copy.Content = "复制";
            };
            Window.Get<Button>("Back").Click += (_,_) => Window.Close();
            Window.Closed += (_,_) => Stop();
            Window.Get<Button>("Reselect").Click += async (_,_) => {
                Stop();
                highlight.Track(null);
                var selected = await Views.Pick(Window);
                if (selected.HasValue) {
                    area = selected.Value;
                    remember(area);
                }
                else highlight.Track(area);
                Window.Show();
                if (selected.HasValue) Position();
                if (!paused) Resume();
                else if (selected.HasValue) Show(Phase.Waiting, "已暂停", "");
            };
        }

        public void Start(DRect region)
        {
            area = region;
            Window.SourceInitialized += (_,_) => excluded = Desktop.Exclude(Window);
            Window.Show();
            Position();
            Resume();
        }

        void Position()
        {
            var screen = Forms.Screen.FromRectangle(area).WorkingArea;
            Desktop.Place(Window, Desktop.Near(area, Desktop.BoundsOf(Window).Size, screen));
        }

        void Stop()
        {
            shortcut?.Dispose();
            shortcut = null;
            session?.Stop();
            session = null;
        }

        void Resume()
        {
            paused = false;
            pause.Content = "暂停";
            try
            {
                var reader = new ScreenReader(area, source);
                session = new LiveSession(reader.ReadAsync, translator.TranslateAsync,
                    () => !excluded && Desktop.BoundsOf(Window).IntersectsWith(area), Show, intervalMs);
                _ = session.RunAsync();
                if (!intervalMs.HasValue) shortcut = new SpaceShortcut(session.Trigger, isKeyDown);
            }
            catch (Exception e) { Show(Phase.Error, e.Message, ""); }
        }

        void Status()
        {
            Window.Get<TextBlock>("Pair").Text = paused ? "已暂停" :
                (intervalMs.HasValue ? "" : "空格 · ") + source.Name + "  →  " + LanguageOption.Target.Name;
            light.Fill = new SolidColorBrush(paused ? Color.FromRgb(164, 181, 182) :
                phase == Phase.Error ? Color.FromRgb(255, 176, 110) : Color.FromRgb(77, 224, 183));
        }

        void Show(Phase next, string value, string text)
        {
            phase = next;
            Status();
            translation = next == Phase.Ready ? value : null;
            copy.IsEnabled = translation != null;
            result.Text = value;
            result.FontSize = translation == null ? 17 : 21;
            result.Foreground = next == Phase.Error ? Brushes.PeachPuff : Brushes.White;
            original.Text = text;
            original.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            Window.Get<ScrollViewer>("Scroll").ScrollToHome();
        }
    }
}
