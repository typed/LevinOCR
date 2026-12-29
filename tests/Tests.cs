using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Forms = System.Windows.Forms;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using DRect = System.Drawing.Rectangle;
using DPoint = System.Drawing.Point;

namespace LevinOCR
{
    internal static class Tests
    {
        static int status = 1;
        static void Check(bool ok, string message)
        {
            if (!ok) throw new Exception("FAIL " + message);
            Console.WriteLine("OK  " + message);
        }

        [STAThread]
        static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Startup += async (_,_) => {
                try {
                    await Test();
                    foreach (var file in args) await TestDialogueImage(file);
                    status = 0;
                } catch (Exception e) { Console.WriteLine(e); }
                finally { app.Shutdown(); }
            };
            app.Run();
            return status;
        }

        static void Render(Window window, string name)
        {
            window.UpdateLayout();
            var image = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth * 1.5),
                (int)Math.Ceiling(window.ActualHeight * 1.5), 144, 144, System.Windows.Media.PixelFormats.Pbgra32);
            image.Render(window);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var output = File.Create("build/" + name + ".png");
            encoder.Save(output);
        }

        class Handler : HttpMessageHandler
        {
            public int Count;
            public string Query;
            public string Host;
            public string Path, Authorization, Body;
            public HttpMethod Method;
            public HttpStatusCode Code = HttpStatusCode.OK;
            public string Json = @"{""responseStatus"":200,""responseData"":{""translatedText"":""你好，世界！""}}";
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                Count++;
                Query = request.RequestUri.Query;
                Host = request.RequestUri.Host;
                Path = request.RequestUri.AbsolutePath;
                Method = request.Method;
                Authorization = request.Headers.Authorization?.ToString();
                Body = request.Content == null ? null : await request.Content.ReadAsStringAsync();
                return new HttpResponseMessage(Code) {
                    Content = new StringContent(Json)
                };
            }
        }

        static void Click(Window panel, string name) =>
            panel.Get<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        static Window TestKeyFile()
        {
            // Always use a sandboxed test directory, never the user's key.
            var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "LevinOCR-" + Guid.NewGuid().ToString("N")));
            string file = Path.Combine(directory.FullName, "deepseek_apikey.txt");
            try
            {
                File.WriteAllText(file, "   test-key-only \r\n", Encoding.UTF8);
                var main = new ControlPanel(directory.FullName).Window;
                var service = main.Get<ComboBox>("Provider");
                var secret = main.Get<PasswordBox>("ApiKey");
                Check(service.SelectedIndex==(int)Service.DeepSeek && secret.Password=="test-key-only" &&
                      main.Get<TextBlock>("KeyLabel").Text.Contains("已从文件读取"),
                      "DeepSeek default reads trimmed UTF-8 key from the app directory");
                secret.Password = "temporary-override";
                Check(File.ReadAllText(file).Trim()=="test-key-only" &&
                      !main.Get<TextBlock>("KeyLabel").Text.Contains("已从文件读取"), "manual override leaves key file unchanged");
                service.SelectedIndex = (int)Service.Google;
                Check(secret.Password=="","switch clears loaded API key");
                File.WriteAllText(file,"one\ntwo");
                service.SelectedIndex = (int)Service.DeepSeek;
                Check(secret.Password=="" && !main.Get<Button>("Start").IsEnabled,"malformed key not used");
                service.SelectedIndex = (int)Service.MyMemory;
                File.WriteAllText(file, "updated-fake-key");
                service.SelectedIndex = (int)Service.DeepSeek;
                Check(secret.Password=="updated-fake-key","switching back reloads key file");
                return main;
            }
            finally
            {
                File.Delete(file);
                directory.Delete();
            }
        }

        static async Task Test()
        {
            Check(Selection.Between(new DPoint(12,45),new DPoint(-342,-14)) == new DRect(-342,-14,354,59),
                  "reverse drag and negative coordinates");
            var r = new DRect(-1600,900,900,160);
            var side = new DRect(-1920,0,1920,1080);
            var placed = Desktop.Near(r, new System.Drawing.Size(500,150), side);
            Check(side.Contains(placed) && !placed.IntersectsWith(r), "float placement away from screen edge");
            var fixedWords = ScreenReader.RepairSpacing("工 recommend a r e S 0 r t located".Split(' '),
                new double[] {37,34,35,6,8,5,8,4,33},32);
            Check(string.Join(" ",fixedWords) == "I recommend a resort located", "repair spaced OCR fragments");
            Check(ScreenReader.FixZeros("d0n't f0rget t0 talk t0 me, t00.") == "don't forget to talk to me, too.",
                  "internal, final and doubled zeros in English");
            const string numbers = "0 00 10 100 0.01 $10.00 A0 A00 B0B 0xFF Room 0 0ms v0.1 ID-00 foo_0";
            Check(ScreenReader.FixZeros(numbers)==numbers, "numbers, prices, codes and units preserved");
            Check(Translator.JoinWrappedLines("Let's see.\nI recommend a resort located\nOn the outskirts of the city.")
                == "Let's see.\nI recommend a resort located On the outskirts of the city.", "wrapped dialogue");
            string s = "x " + new string('a', 502) + new string('。', 360) +
                       string.Concat(Enumerable.Repeat("🙌🏼", 150)) + "\n끝";
            var pieces = Translator.Split(s).ToArray();
            Check(string.Concat(pieces) == s && pieces.All(x=>Encoding.UTF8.GetByteCount(x)<=500 && x.Length>0 &&
                !char.IsLowSurrogate(x[0]) && !char.IsHighSurrogate(x[x.Length-1])), "UTF-8 service limit and emoji");
            var handler = new Handler();
            var tl = new Translator("en", "zh-CN", new HttpClient(handler));
            var ct = CancellationToken.None;
            string translated = await tl.TranslateAsync("Hello & World!", ct);
            Check(translated == "你好，世界！" && handler.Query.Contains("en%7Czh-CN") &&
                handler.Query.Contains("Hello%20%26%20World%21"), "language pair, URL encoding and JSON (mock HTTP)");
            await tl.TranslateAsync("Hello & World!", ct);
            Check(handler.Count == 1, "cache");
            bool limited = false;
            try { Translator.Parse(@"{""responseStatus"":""429"",""quotaFinished"":true}"); }
            catch (QuotaException) { limited = true; }
            Check(limited, "limit response rejected");
            await TestServices();
            await TestDeepSeek();
            await TestTiming();
            await TestManual();
            Check(Translator.Parse(@"{""responseStatus"":""200"",""responseData"":{""translatedText"":""A &amp; B""}}") == "A & B", "escaped text");
            await TestSession();

            var options = LanguageOption.LoadSources();
            var source = options.FirstOrDefault(x=>x.Code=="en" && x.Pack!=null);
            Check(source != null, "English OCR or compatible pack");
            var main = TestKeyFile();
            main.ShowActivated = false;
            main.ShowInTaskbar = false;
            main.WindowStartupLocation = WindowStartupLocation.Manual;
            main.Left = -5000; main.Top = -5000;
            main.Show();
            await Task.Delay(120);
            Render(main,"main");
            var interval = main.Get<TextBox>("Interval");
            Check(main.Title=="LevinOCR · 屏幕翻译" && main.Get<RadioButton>("Manual").IsChecked==true &&
                  main.Get<RadioButton>("Auto").IsChecked==false && main.Get<TextBlock>("ManualHint").IsVisible &&
                  !interval.IsVisible && main.Get<Button>("Start").IsEnabled, "LevinOCR starts in manual mode");
            main.Get<RadioButton>("Auto").IsChecked = true;
            Check(interval.IsVisible && interval.Text=="0.75","automatic mode default interval");
            interval.Text = "0";
            Check(!main.Get<Button>("Start").IsEnabled,"invalid interval blocked");
            main.Get<RadioButton>("Manual").IsChecked = true;
            Check(!interval.IsVisible && main.Get<Button>("Start").IsEnabled && main.Get<TextBlock>("ManualHint").IsVisible,
                "manual mode ignores the hidden timer");
            Render(main,"manual");
            main.Get<RadioButton>("Auto").IsChecked = true;
            Check(interval.IsVisible && !main.Get<Button>("Start").IsEnabled, "automatic mode restores interval validation");
            var presets = main.Get<Panel>("Presets").Children.OfType<Button>().ToArray();
            foreach(var preset in presets)
            {
                preset.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(interval.Text==(string)preset.Tag && main.Get<Button>("Start").IsEnabled, "preset "+preset.Tag+" s");
            }
            interval.Text = "2.5";
            var service = main.Get<ComboBox>("Provider");
            service.SelectedIndex = 1;
            Check(!main.Get<Button>("Start").IsEnabled,"missing email blocked");
            main.Get<TextBox>("Email").Text = "user+test@example.com";
            Check(main.Get<Button>("Start").IsEnabled,"valid email accepted");
            await Task.Delay(80);
            Render(main,"mail");
            service.SelectedIndex = 2;
            Check(main.Get<TextBox>("Email").Text == "" && !main.Get<TextBox>("Email").IsVisible,"switch clears email");
            service.SelectedIndex = (int)Service.DeepSeek;
            var secret = main.Get<PasswordBox>("ApiKey");
            Check(!main.Get<Button>("Start").IsEnabled && secret.IsVisible, "missing API key blocked");
            secret.Password = "dummy-test-key";
            Check(main.Get<Button>("Start").IsEnabled && main.Get<TextBlock>("StartLabel").Text.Contains("计费"),
                  "DeepSeek explicitly billed before start");
            await Task.Delay(120);
            Render(main,"deepseek");
            service.SelectedIndex = 0;
            Check(secret.Password.Length==0 && !secret.IsVisible && interval.Text=="2.5","change clears key and preserves interval");
            var from = main.Get<ComboBox>("From");
            var to = main.Get<TextBlock>("To");
            Check(from.Items.Cast<LanguageOption>().Select(x=>x.Code).SequenceEqual(new[]{"en","ja"}) &&
                  ((LanguageOption)from.SelectedItem).Name=="英语", "only English and Japanese as sources");
            Check(main.FindName("Swap")==null && LanguageOption.Target.Code=="zh-CN" && to.Text=="简体中文",
                  "fixed Simplified Chinese target with no swap");
            from.SelectedIndex = 1;
            var japanese = (LanguageOption)from.SelectedItem;
            Check(japanese.Name=="日语" && !japanese.Compatible && to.Text=="简体中文" &&
                  main.Get<Button>("Start").IsEnabled==(japanese.Pack!=null), "Japanese needs its own OCR pack");
            if (japanese.Pack==null)
            {
                Check(main.Get<Button>("Languages").IsVisible && main.Get<TextBlock>("Hint").Text.Contains("日语"),
                      "missing Japanese OCR pack offers settings");
                Render(main, "missing");
            }
            from.SelectedIndex = 0;
            Check(main.Get<Button>("Start").IsEnabled && !main.Get<Button>("Languages").IsVisible &&
                  to.Text=="简体中文", "return to English without changing target");
            main.Close();
            var floating = Views.Load("Float.xaml");
            Check(floating.Title=="LevinOCR · 翻译浮窗","LevinOCR floating window title");
            floating.Left = -5000; floating.Top = -5000;
            floating.ShowInTaskbar = false;
            floating.Show();
            floating.Get<TextBlock>("Result").Text = translated;
            floating.Get<TextBlock>("Original").Text = "Hello World!";
            floating.Get<TextBlock>("Pair").Text = "英语  →  简体中文";
            floating.Get<Button>("Copy").IsEnabled = true;
            Render(floating,"layout");
            floating.Close();
            Check(true, "WPF layouts loaded");

            var ocr = new ScreenReader(new DRect(0,0,800,110), source);
            using (var blank = new Bitmap(1000,96))
            {
                using (var g=Graphics.FromImage(blank))
                {
                    g.Clear(Color.FromArgb(25,25,25));
                    using var border = new Pen(Color.Silver,4);
                    g.DrawRectangle(border,5,5,989,85);
                }
                Check(await ocr.ReadBitmapAsync(blank,ct)=="", "empty framed panel remains blank");
            }
            foreach (string line in new[]{"Hello World", "你好世界"})
            {
                if (line[0]=='你' && !source.Pack.LanguageTag.StartsWith("zh")) continue;
                using var bmp = new Bitmap(500,92);
                using (var g = Graphics.FromImage(bmp)) {
                    g.Clear(Color.White);
                    using var f = new Font("Microsoft YaHei",27);
                    g.DrawString(line,f,System.Drawing.Brushes.Black,18,12);
                }
                string a = await ocr.ReadBitmapAsync(bmp,ct);
                string b = await ocr.ReadBitmapAsync(bmp,ct);
                Check(a.Replace(" ","").Equals(line.Replace(" ",""), StringComparison.OrdinalIgnoreCase) && a==b,
                    "OCR twice: " + a);
            }
            TestSelector();
            await TestCapture(source);
        }

        // Optional regression fixture supplied separately, never packaged or
        // transmitted. Compare the exact raw lines before translation.
        static async Task TestDialogueImage(string file)
        {
            var decoder=BitmapDecoder.Create(new Uri(Path.GetFullPath(file)), BitmapCreateOptions.None,
                                           BitmapCacheOption.OnLoad);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(decoder.Frames[0]);
            using var stream = new MemoryStream();
            encoder.Save(stream);
            stream.Position = 0;
            using var original = new Bitmap(stream);
            (DRect area, string expected)[] cases;
            if (original.Width==2130 && original.Height==648)
            {
                string[] lines = {
                    "“It says,", "Costa del Sol is the gateway to the West,",
                    "and is a prominent world renown resort,", "which has been around for ages.”"
                };
                string all = string.Join("\n", lines);
                cases = new[] {
                    (new DRect(0,0,2130,648),all), (new DRect(169,87,1718,440),all),
                    (new DRect(187,109,1675,395),all), (new DRect(204,116,1510,375),all),
                    (new DRect(235,209,1480,282),string.Join("\n",lines.Skip(1))),
                    (new DRect(192,110,1530,92),lines[0]), (new DRect(218,207,1500,90),lines[1]),
                    (new DRect(249,307,1430,88),lines[2]), (new DRect(240,401,1305,94),lines[3]),
                    (new DRect(269,210,470,85),"Costa del Sol")
                };
            }
            else if (original.Width==1870 && original.Height==535)
            {
                const string second = "heh heh...don't forget to talk to me, too.”";
                const string all = "“Hey...\n"+second;
                cases = new[] {
                    (new DRect(0,0,1870,535),all), (new DRect(57,140,1766,245),all),
                    (new DRect(77,161,1722,204),all), (new DRect(90,166,1560,182),all),
                    (new DRect(120,258,1550,96),second)
                };
            }
            else if (original.Width==2048 && original.Height==1380)
            {
                const string first = "“If you're looking for souvenirs,";
                const string second = "we recommend Butch's.”";
                const string all = first+"\n"+second;
                cases = new[] {
                    (new DRect(140,115,1750,231),all), (new DRect(158,135,1710,194),all),
                    (new DRect(175,140,1060,170),all), (new DRect(158,135,1200,86),first),
                    (new DRect(225,232,880,72),second)
                };
            }
            else throw new ArgumentException("Unknown dialogue fixture dimensions: "+original.Size);
            var source = LanguageOption.LoadSources().First(x=>x.Code=="en");
            int count=0;
            var errors = new List<string>();
            for(int i=0;i<cases.Length;i++)
            {
                var (area, expected) = cases[i];
                using var crop=original.Clone(area, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                foreach(double scale in new[]{0.5,0.625,0.75,0.85,0.90,1.0,1.125,1.25,1.5,1.667,1.875,2.0})
                {
                    var reader = new ScreenReader(area,source);
                    using var frame = new Bitmap((int)Math.Round(crop.Width*scale), (int)Math.Round(crop.Height*scale));
                    using (var g=Graphics.FromImage(frame))
                    {
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                        g.DrawImage(crop, new DRect(0,0,frame.Width,frame.Height));
                    }
                    string result = await reader.ReadBitmapAsync(scale == 1 ? crop : frame, CancellationToken.None);
                    count++;
                    if (result!=expected) errors.Add($"area {i} scale {scale}: {result}");
                    if (i==1 && scale==1) Console.WriteLine("Recognized: "+Translator.JoinWrappedLines(result));
                }
            }
            foreach(var error in errors) Console.WriteLine(error);
            Check(errors.Count==0,$"dialogue crops, case, punctuation and spacing: {count-errors.Count}/{count}");
        }

        static async Task TestServices()
        {
            var ct = CancellationToken.None;
            var jp = new Handler();
            var japanese = LanguageOption.LoadSources().Single(x=>x.Code=="ja");
            var jpTranslator = new Translator(japanese.Code,LanguageOption.Target.Code,new HttpClient(jp));
            await jpTranslator.TranslateAsync("こんにちは",ct);
            Check(jp.Query.Contains("ja%7Czh-CN"), "Japanese to Simplified Chinese (mock HTTP)");
            var handler = new Handler();
            var withMail = new Translator("en","zh-CN",new HttpClient(handler),Service.MyMemoryEmail,"user+test@example.com");
            await withMail.TranslateAsync("We stayed at a resort located\non the outskirts.",ct);
            Check(handler.Host=="api.mymemory.translated.net" && handler.Query.Contains("&de=user%2Btest%40example.com")
                 && handler.Query.Contains("located%20on"), "optional email and soft line break");
            handler.Code = (HttpStatusCode)429;
            handler.Json = "Too many requests";
            int throttles=0;
            for(int i=0;i<2;i++){
                try { await withMail.TranslateAsync("Next",ct); }
                catch (RateLimitException e) { if (e.Seconds > 0) throttles++; }
            }
            Check(handler.Count==2 && throttles==2, "bare 429 is temporary and cooldown is respected");
            var tl = new Translator("en","zh-CN",new HttpClient(handler));
            handler.Json = @"{""responseStatus"":429,""quotaFinished"":true}";
            int quotas=0;
            foreach (var s in new[]{"first","second"}) {
                try { await tl.TranslateAsync(s,ct); } catch (QuotaException){ quotas++; }
            }
            Check(quotas==2 && handler.Count==3, "explicit quota blocks more requests");
            handler.Code = HttpStatusCode.OK;
            handler.Json = @"[[[""我看看。"",""Let’s see.""],[""我推荐一家度假村。"",""I recommend a resort.""]],null,""en""]";
            var alt = new Translator("en","zh-CN",new HttpClient(handler),Service.Google,"user@example.com");
            var message = await alt.TranslateAsync("Let's see. I recommend a resort.",ct);
            Check(handler.Host=="translate.googleapis.com" && !handler.Query.Contains("de=") &&
                !handler.Query.Contains("example") && message=="我看看。我推荐一家度假村。", "Google parts and no email (mock HTTP)");
        }

        static async Task TestDeepSeek()
        {
            const string fake = "dummy-key-for-tests";
            var ct = CancellationToken.None;
            var handler = new Handler {
                Json = @"{""choices"":[{""finish_reason"":""stop"",""message"":{""role"":""assistant"",""content"":""附近有一家度假村。""}}]}"
            };
            var client = new HttpClient(handler);
            Translator Make() => new Translator("en","zh-CN",client,Service.DeepSeek,apiKey:fake);
            var ds = Make();
            var input = "A \"resort\" nearby!\n" + new string('x',550);
            var answer = await ds.TranslateAsync(input,ct);
            Check(answer=="附近有一家度假村。" && handler.Count==1 && handler.Host=="api.deepseek.com" &&
                handler.Method==HttpMethod.Post && handler.Path=="/chat/completions" && handler.Query=="",
                "DeepSeek official endpoint, single POST and result (mock HTTP)");
            Check(handler.Authorization=="Bearer "+fake && !handler.Body.Contains(fake) &&
                !handler.Body.Contains("image_url") && !handler.Body.Contains("base64"), "authorization header only and no image");
            var body = (Dictionary<string,object>)new JavaScriptSerializer().DeserializeObject(handler.Body);
            var thinking = (Dictionary<string,object>)body["thinking"];
            var messages = ((object[])body["messages"]).Cast<Dictionary<string,object>>().ToArray();
            Check((string)body["model"]=="deepseek-flash" && (string)thinking["type"]=="disabled" &&
                (string)messages[1]["content"]==input && ((string)messages[0]["content"]).Contains("简体中文"),
                "model, target, OCR text and disabled thinking");
            await ds.TranslateAsync(input,ct);
            Check(handler.Count==1,"repeated DeepSeek text cached");
            var jp = new Translator("ja",LanguageOption.Target.Code,client,Service.DeepSeek,apiKey:fake);
            await jp.TranslateAsync("こんにちは",ct);
            Check(handler.Body.Contains("日语") && handler.Body.Contains("简体中文"),
                  "DeepSeek instructed to translate Japanese to Simplified Chinese");
            handler.Json = @"{""choices"":[{""finish_reason"":""length"",""message"":{""content"":""partial""}}]}";
            bool rejected = false;
            try { await ds.TranslateAsync("different",ct); } catch(DeepSeekError e){ rejected = !e.AccountError; }
            Check(rejected,"partial output not cached or shown");
            foreach(int code in new[]{401,402,403}) {
                handler.Code=(HttpStatusCode)code;
                handler.Json=fake;
                int before=handler.Count;
                string error=null;
                var account=Make();
                var session=new LiveSession(_=>Task.FromResult("text"),account.TranslateAsync,()=>false,
                    (phase,value,_)=>{if (phase==Phase.Error) error=value;},40);
                var run=session.RunAsync();
                await Task.WhenAny(run,Task.Delay(1500));
                bool stopped = run.IsCompleted;
                session.Stop();
                await run;
                Check(stopped && handler.Count==before+1 && error!=null && !error.Contains(fake),
                      "account error "+code+" halts without repeating or exposing details");
            }
            handler.Code=(HttpStatusCode)429;
            bool limited=false;
            try { await Make().TranslateAsync("test",ct); } catch(RateLimitException) { limited=true; }
            Check(limited,"DeepSeek rate limit");
            handler.Code=HttpStatusCode.OK;
            handler.Json=@"{""responseStatus"":200,""responseData"":{""translatedText"":""测试""}}";
            await new Translator("en","zh-CN",client).TranslateAsync("test",ct);
            Check(handler.Authorization==null && handler.Body==null && !handler.Query.Contains(fake),
                  "no key sent to another service through shared client");
        }

        static async Task TestTiming()
        {
            Check(ControlPanel.ParseInterval("0.25",out int fast) && fast==250 &&
                  ControlPanel.ParseInterval("3600",out int slow) && slow==3600000 &&
                  ControlPanel.ParseInterval("2.375",out int special) && special==2375, "interval values converted to ms");
            Check(new[]{"", "abc", "-1", "0.249", "3600.1", "1.2345"}.All(s=>!ControlPanel.ParseInterval(s,out _)),
                  "interval range and precision");
            ControlPanel.ParseInterval("2", out int period);
            var times=new List<long>();
            var clock=System.Diagnostics.Stopwatch.StartNew();
            var translated=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var session=new LiveSession(_=> {
                times.Add(clock.ElapsedMilliseconds);
                return Task.FromResult("test");
            },(_,_)=>Task.FromResult("测试"),()=>false,(phase,_,_)=>{
                if(phase==Phase.Ready) translated.TrySetResult(true);
            },period);
            var run=session.RunAsync();
            await Task.WhenAny(translated.Task, Task.Delay(5000));
            session.Stop();
            await run;
            Check(translated.Task.IsCompleted && times.Count==2 && times[1]-times[0]>=1900,
                  "2-second interval includes confirmation, reads at "+string.Join(", ",times)+" ms");
        }

        static async Task TestManual()
        {
            bool down = false;
            bool Press(bool key, bool modified=false) => SpaceShortcut.Pressed(ref down, key, modified);
            Check(Press(true) && !Press(true) && !Press(false) && !Press(true,true) && !Press(true) &&
                  !Press(false) && Press(true), "space ignores hold, release and modifier shortcuts");
            int reads=0, requests=0;
            var pending = new TaskCompletionSource<string>();
            var answers = new List<string>();
            var session = new LiveSession(_=>Task.FromResult(Interlocked.Increment(ref reads).ToString()),
                (text,_)=>Interlocked.Increment(ref requests)==1 ? pending.Task : Task.FromResult(text),
                ()=>false, (phase,result,_)=>{ if(phase==Phase.Ready) answers.Add(result); }, null);
            var run = session.RunAsync();
            await Task.Delay(100);
            Check(reads==0 && requests==0, "manual session waits without capturing");
            session.Trigger();
            for(int i=0; i<100 && requests==0; i++) await Task.Delay(10);
            Check(reads==1 && requests==1,"one key press captures once with no confirmation delay");
            session.Trigger();
            for(int i=0; i<100 && reads<2; i++) await Task.Delay(10);
            session.Trigger();
            for(int i=0; i<100 && reads<3; i++) await Task.Delay(10);
            Check(reads==3 && requests==1,"further key presses capture immediately during a slow request");
            pending.SetResult("obsolete");
            for(int i=0; i<100 && answers.Count==0; i++) await Task.Delay(10);
            await Task.Delay(100);
            session.Stop();
            await run;
            session.Trigger();
            Check(reads==3 && requests==2 && answers.SequenceEqual(new[]{"3"}),
                  "only the latest pending text is translated, no stale reply or capture after stop");
        }

        static void TestSelector()
        {
            var picker = new Selection();
            var actual = DRect.Empty;
            var size = new System.Windows.Size();
            picker.ContentRendered += (_,_) => {
                actual = Desktop.BoundsOf(picker);
                size = picker.RenderSize;
                picker.DialogResult = false;
            };
            var accepted = picker.ShowDialog();
            Console.WriteLine("overlay " + actual + " logical " + size + " desktop " + Forms.SystemInformation.VirtualScreen);
            Check(actual == Forms.SystemInformation.VirtualScreen && accepted != true, "DPI-aware overlay and cancellation");
        }

        static async Task TestSession()
        {
            string seen = "first";
            var answers = new List<string>();
            var inFlight = new TaskCompletionSource<string>();
            int calls = 0;
            var session = new LiveSession(_ => Task.FromResult(Volatile.Read(ref seen)), (x,_) => {
                Interlocked.Increment(ref calls);
                return x == "first" ? inFlight.Task : Task.FromResult("second result");
            }, () => false, (phase,value,text) => {
                if (phase == Phase.Ready) answers.Add(value);
            }, 40);
            var complete = session.RunAsync();
            await Task.Delay(140);
            Volatile.Write(ref seen, "second");
            await Task.Delay(160);
            inFlight.SetResult("obsolete");
            await Task.Delay(250);
            session.Stop();
            await complete;
            Check(answers.SequenceEqual(new[] {"second result"}) && calls==2, "late reply ignored and unchanged text skipped");
            var pending = new TaskCompletionSource<string>();
            var pause = new LiveSession(_=>Task.FromResult("test"), (_,token)=>pending.Task, ()=>false,
                (phase,value,text)=>{ if (phase==Phase.Ready) answers.Add(value); },40);
            complete = pause.RunAsync();
            await Task.Delay(80);
            pause.Stop();
            pending.SetResult("cancelled");
            await complete;
            Check(answers.Count == 1,"pause discards delayed responses");
            int attempts = 0;
            string fallback = null;
            var offline = new LiveSession(_ => Task.FromResult("sample"), (_,_) => {
                Interlocked.Increment(ref attempts);
                return Task.FromException<string>(new HttpRequestException());
            }, () => false, (phase,value,text) => {
                if (phase == Phase.Error) fallback = text;
            },40);
            complete = offline.RunAsync();
            await Task.Delay(300);
            offline.Stop();
            await complete;
            Check(fallback=="sample" && attempts==1, "network failure shows original with retry cooldown");
            int frame = 0;
            var typed = new List<string>();
            var game = new LiveSession(_ => Task.FromResult(new[] {"r","re","res","resort"}[Math.Min(frame++,3)]),
                (input,_)=>{ typed.Add(input); return Task.FromResult("度假村"); },()=>false, (_,_,_)=>{},40);
            complete = game.RunAsync();
            await Task.Delay(450);
            game.Stop();
            await complete;
            Check(typed.SequenceEqual(new[]{"resort"}), "only stable dialogue is submitted");
        }

        static async Task TestCapture(LanguageOption source)
        {
            var sample = new Window {
                WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterScreen, Width = 530, Height = 110,
                Topmost = true, ShowInTaskbar = false, ShowActivated = false, Background = Brushes.AliceBlue,
                Content = new TextBlock { Text = "Hello World", FontSize = 36, Foreground = Brushes.Black,
                  FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei"),
                  HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            };
            try {
                sample.Show();
                await Task.Delay(700);
                var bounds = Desktop.BoundsOf(sample);
                bounds.Inflate(-6,-6);
                using var check = new Bitmap(bounds.Width,bounds.Height);
                using (var g = Graphics.FromImage(check))
                    g.CopyFromScreen(bounds.Location, DPoint.Empty, bounds.Size);
                bool onScreen = check.GetPixel(12,12).ToArgb() == Color.AliceBlue.ToArgb();
                Check(onScreen, "capture bounds align with sample window");
                var reader = new ScreenReader(bounds, source);
                string actual = await Task.Run(()=>reader.ReadAsync(CancellationToken.None));
                Check(actual.Replace(" ","").IndexOf("HelloWorld",StringComparison.OrdinalIgnoreCase)>=0,
                      "actual desktop capture of our test window and OCR");
                var handler = new Handler();
                using var highlight = new RegionHighlight();
                await TestHighlight(sample,bounds,highlight,reader,actual);
                var testPanel = new FloatingPanel(source, x=>{},
                    new Translator("en","zh-CN",new HttpClient(handler)),highlight);
                testPanel.Start(bounds);
                var window = testPanel.Window;
                try {
                    var result = window.Get<TextBlock>("Result");
                    for(int i=0; i<40 && !window.Get<Button>("Copy").IsEnabled;i++) await Task.Delay(100);
                    Check(result.Text=="你好，世界！" && handler.Count == 1 && handler.Query.Contains("Hello%20World"),
                          "screen → OCR → mock translator → real floating window");
                    Check(!Desktop.BoundsOf(window).IntersectsWith(bounds) && window.Topmost, "floating panel positioned outside region");
                    Render(window, "float");
                    if (Desktop.Exclude(window)) {
                        Desktop.Place(window, new DRect(bounds.Location, Desktop.BoundsOf(window).Size));
                        await Task.Delay(400);
                        string same = await Task.Run(()=>reader.ReadAsync(CancellationToken.None));
                        Check(actual == same, "self-capture exclusion over sample");
                    }
                    Click(window,"Pause");
                    Check(window.Get<Button>("Pause").Content.ToString() == "继续" &&
                          window.Get<TextBlock>("Pair").Text == "已暂停", "pause UI");
                    ((TextBlock)sample.Content).Text = "New text";
                    await Task.Delay(850);
                    Check(handler.Count==1,"no translation during pause");
                    Click(window,"Pause");
                    for(int i=0;i<35 && handler.Count == 1;i++) await Task.Delay(100);
                    Check(handler.Count==2 && !handler.Query.Contains("Hello"),"resume translates changed text");
                } finally { window.Close(); }
                bool space = false;
                var manualHttp = new Handler();
                var manual = new FloatingPanel(source, _=>{},
                    new Translator("en","zh-CN",new HttpClient(manualHttp)),highlight,null,key=>key==0x20 && space);
                manual.Start(bounds);
                window = manual.Window;
                try {
                    await Task.Delay(160);
                    Check(window.Get<TextBlock>("Result").Text.Contains("空格") && manualHttp.Count==0,
                          "manual float starts idle");
                    space = true;
                    for(int i=0; i<40 && !window.Get<Button>("Copy").IsEnabled; i++) await Task.Delay(60);
                    Check(window.Get<TextBlock>("Result").Text=="你好，世界！" && manualHttp.Count==1,
                          "simulated space → real capture and OCR → mock translation → manual float");
                    ((TextBlock)sample.Content).Text = "Hello World";
                    await Task.Delay(200);
                    Check(manualHttp.Count==1, "holding space does not translate new text");
                    space = false;
                    await Task.Delay(100);
                    Click(window,"Pause");
                    space = true;
                    await Task.Delay(120);
                    Click(window,"Pause");
                    await Task.Delay(120);
                    Check(manualHttp.Count==1 && window.Get<TextBlock>("Result").Text.Contains("空格"),
                          "paused and held on resume stays idle");
                    space = false;
                    await Task.Delay(100);
                    space = true;
                    for(int i=0; i<40 && manualHttp.Count<2;i++) await Task.Delay(60);
                    Check(manualHttp.Count==2 && manualHttp.Query.Contains("Hello"), "release and press translates again");
                } finally { window.Close(); }
            } finally { sample.Close(); }
        }
        [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(DPoint point);
        static async Task TestHighlight(Window sample, DRect bounds, RegionHighlight mark, ScreenReader reader, string original)
        {
            var inside = new DPoint(bounds.Left+35,bounds.Top+30);
            mark.Track(bounds);
            mark.Update(inside);
            Check(mark.Visible,"hover shows highlight");
            Console.WriteLine("highlight bounds "+mark.Bounds+" excluded="+mark.Excluded);
            Check(mark.Excluded ? mark.Bounds == bounds : mark.Bounds.Contains(bounds),"highlight placement");
            var sampleHwnd = new System.Windows.Interop.WindowInteropHelper(sample).Handle;
            Check(WindowFromPoint(inside)==sampleHwnd,"no mouse blocking");
            // Keep the synthetic pointer in the rectangle during composition.
            var tick = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(12) };
            tick.Tick += (_,_)=> mark.Update(inside);
            tick.Start();
            try {
                await Task.Delay(200);
                string recognized = await Task.Run(()=>reader.ReadAsync(CancellationToken.None));
                Check(recognized==original, "OCR unchanged under highlight");
            } finally { tick.Stop(); }
            mark.Update(new DPoint(bounds.Right,bounds.Bottom));
            Check(!mark.Visible,"moving outside hides highlight");
            mark.Track(null);
            mark.Update(inside);
            Check(!mark.Visible,"reselection clears old highlight");
        }
    }
}
