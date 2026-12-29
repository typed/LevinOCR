using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Globalization;
using Windows.Media.Ocr;

namespace LevinOCR
{
    internal sealed class LanguageOption
    {
        public static readonly LanguageOption Target = new("zh-CN", "简体中文");
        public string Code { get; }
        public string Name { get; }
        public Language Pack { get; }
        public bool Compatible => Pack != null && Code != LanguageCode(Pack.LanguageTag);
        LanguageOption(string code, string name, Language pack = null) { Code = code; Name = name; Pack = pack; }
        public override string ToString() => Name;

        static string LanguageCode(string tag)
        {
            string lower = tag.ToLowerInvariant();
            if (lower.StartsWith("zh"))
                return lower.Contains("hant") || lower.EndsWith("-tw") || lower.EndsWith("-hk") ? "zh-TW" : "zh-CN";
            return lower.Split('-')[0];
        }

        public static LanguageOption[] LoadSources()
        {
            var packs = OcrEngine.AvailableRecognizerLanguages;
            Language Find(string code) => packs.FirstOrDefault(pack => LanguageCode(pack.LanguageTag) == code);
            // Only English can fall back to the Latin support of a Chinese OCR pack.
            return new LanguageOption[] {
                new("en", "英语", Find("en") ?? Find("zh-CN") ?? Find("zh-TW")),
                new("ja", "日语", Find("ja"))
            };
        }
    }

    internal sealed class ScreenReader
    {
        readonly Rectangle region;
        readonly OcrEngine engine;
        readonly bool compatibleEnglish;
        byte[] current, previous;
        string recognized;
        [DllImport("msvcrt.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int memcmp(byte[] a, byte[] b, UIntPtr n);

        public ScreenReader(Rectangle region, LanguageOption source)
        {
            this.region = region;
            compatibleEnglish = source.Code == "en" && source.Compatible;
            engine = source.Pack == null ? null : OcrEngine.TryCreateFromLanguage(source.Pack);
            if (engine == null) throw new InvalidOperationException("请先在 Windows 安装对应的文字识别语言包。");
        }

        public async Task<string> ReadAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            using var capture = new Bitmap(region.Width, region.Height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(capture))
                g.CopyFromScreen(region.Location, Point.Empty, region.Size, CopyPixelOperation.SourceCopy);
            return await ReadBitmapAsync(capture, ct).ConfigureAwait(false);
        }

        internal async Task<string> ReadBitmapAsync(Bitmap bitmap, CancellationToken ct)
        {
            int w = bitmap.Width, h = bitmap.Height;
            current = Pixels(bitmap, current);
            if (previous != null && previous.Length == current.Length &&
                memcmp(previous, current, (UIntPtr)(uint)current.Length) == 0) return recognized;
            ct.ThrowIfCancellationRequested();
            // Enlarge small subtitle lines, while keeping large captures inside the OCR limit.
            double scale = Math.Min(h < 100 && w < 2000 ? 1.75 : 1.0,
                                    (double)OcrEngine.MaxImageDimension / Math.Max(w, h));
            byte[] input = current;
            if (scale != 1.0)
            {
                w = Math.Max(1, (int)(w * scale));
                h = Math.Max(1, (int)(h * scale));
                using var resized = new Bitmap(w, h, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(resized))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawImage(bitmap, new Rectangle(0, 0, w, h));
                }
                input = Pixels(resized, null);
            }
            var result = await Recognize(engine, input, w, h, ct).ConfigureAwait(false);
            string text = string.Join("\n", result.Lines.Select(line =>
                (compatibleEnglish ? Dialogue.Read(line, input, w, h) : null) ?? JoinWords(line))
                .Where(text => text.Length > 0));
            bool sparse = text.Length==0 && w>=3*h && h>=16;
            if (compatibleEnglish && (sparse || result.Text.Contains("0") || text.Contains("|") ||
                                      text.Any(Cjk) || Regex.IsMatch(text, @"[a-z]I\b")))
                text = await Dialogue.Recheck(engine, input, w, h, result, text, ct).ConfigureAwait(false) ?? text;
            recognized = text;
            (previous, current) = (current, previous);
            return recognized;
        }

        internal static async Task<OcrResult> Recognize(OcrEngine engine, byte[] input, int w, int h, CancellationToken ct)
        {
            using var image = SoftwareBitmap.CreateCopyFromBuffer(input.AsBuffer(),
                BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Ignore);
            return await engine.RecognizeAsync(image).AsTask(ct).ConfigureAwait(false);
        }

        static byte[] Pixels(Bitmap bitmap, byte[] buffer)
        {
            var rect = new Rectangle(Point.Empty, bitmap.Size);
            var data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try {
                int count = data.Width * data.Height * 4;
                if (buffer == null || buffer.Length != count) buffer = new byte[count];
                Marshal.Copy(data.Scan0, buffer, 0, count);
                return buffer;
            } finally { bitmap.UnlockBits(data); }
        }

        static bool Cjk(char c) => (c >= '\u3000' && c <= '\u9fff') || (c >= '\uff01' && c <= '\uff60');
        // The Chinese OCR pack can read lowercase l as a capital I inside English words.
        static readonly Regex EmbeddedI = new Regex("(?<=[a-z])I+(?=[a-z])", RegexOptions.CultureInvariant);
        static readonly Regex Letters = new Regex("^[a-zA-Z0]+$", RegexOptions.CultureInvariant);
        static readonly Regex RoundWords = new Regex(@"(?<![\w-])[A-Z]?[a-z0]+(?![\w-])", RegexOptions.CultureInvariant);

        // Fallback when glyphs couldn't be aligned. Restrict very short words
        // to plausible English spellings. Leave codes and numeric units alone.
        internal static string FixZeros(string text)
        {
            if (!text.Contains("0")) return text;
            return RoundWords.Replace(text, match => {
                string word = match.Value;
                if (!word.Contains("0") || word.Contains("000")) return word;
                if (!Regex.IsMatch(word, @"[a-z]0{1,2}[a-z]|^(?:[dgnst]0|[bctwz]00|0[fhnrs])$")) return word;
                return word.Replace('0','o');
            });
        }

        // A fallback Latin model can report separate boxes for individual glyphs.
        // Estimate word spacing from each line instead of deleting all short spaces.
        internal static string[] RepairSpacing(string[] words, double[] gaps, double height)
        {
            if (words.Length < 2) return words;
            if ((words[0] == "丨" || words[0] == "|" || words[0] == "工") && Letters.IsMatch(words[1]))
                words[0] = "I";
            var distances = gaps.Where(g => g > 0 && g < height * 1.6).OrderByDescending(g => g).ToArray();
            if (distances.Length < 2) return words;
            double typical = distances[distances.Length >= 5 ? 1 : 0];
            double threshold = Math.Min(height * 0.55, typical * 0.54);
            var result = new List<string>();
            for (int i = 0; i < words.Length; i++)
            {
                int end = i;
                while (end < gaps.Length && gaps[end] < threshold &&
                       Letters.IsMatch(words[end]) && Letters.IsMatch(words[end + 1]) &&
                       (words[end].Length <= 2 || words[end + 1].Length <= 2 || gaps[end] < threshold * 0.6))
                    end++;
                string token = words[i];
                if (end > i)
                {
                    token = string.Concat(words.Skip(i).Take(end - i + 1));
                    if (token.Any(c => c >= 'a' && c <= 'z'))
                    {
                        if (end - i >= 2)
                            token = token.Substring(0,1) + token.Substring(1).ToLowerInvariant();
                        token = FixZeros(token);
                    }
                }
                result.Add(token);
                i = end;
            }
            return result.ToArray();
        }

        string JoinWords(OcrLine line)
        {
            var sb = new StringBuilder();
            var words = line.Words.Select(w => w.Text.Trim()).ToArray();
            if (compatibleEnglish && words.Length > 1)
            {
                var boxes = line.Words.Select(w => w.BoundingRect).ToArray();
                var gaps = boxes.Zip(boxes.Skip(1), (a,b) => b.Left - a.Right).ToArray();
                words = RepairSpacing(words, gaps, boxes.Max(b => b.Height));
            }
            foreach (var word in words)
            {
                string s = word;
                if (s.Length == 0) continue;
                if (compatibleEnglish && s.IndexOf('I') >= 0)
                    s = EmbeddedI.Replace(s, m => new string('l', m.Length));
                if (sb.Length > 0 && !Cjk(sb[sb.Length - 1]) && !Cjk(s[0]) &&
                    !",.?!:;)]}%".Contains(s[0]) && !"([{".Contains(sb[sb.Length - 1]))
                    sb.Append(' ');
                sb.Append(s);
            }
            return compatibleEnglish ? FixZeros(sb.ToString()) : sb.ToString();
        }
    }
}
