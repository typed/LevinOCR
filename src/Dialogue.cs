using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Windows.Media.Ocr;

namespace LevinOCR
{
    // English, light text on a dark dialogue panel. An isolated bright column
    // run can represent a letter or punctuation. Use the pixels to disambiguate
    // OCR tokens only when the glyphs can be lined up with the recognized words.
    internal static partial class Dialogue
    {
        sealed class Glyph
        {
            internal int Left, Right, Top, Bottom;
            internal int Width => Right - Left;
            internal int Height => Bottom - Top;
            internal double Center => (Right + Left) / 2.0;
            internal char Letter;
            internal bool Raised;
        }

        static int Median(IEnumerable<int> items)
        {
            var values = items.OrderBy(v=>v).ToArray();
            return values.Length == 0 ? 0 : values[values.Length / 2];
        }

        static bool Bright(byte[] bgra, int p) =>
            bgra[p+1] >= 113 && bgra[p] >= 92 && bgra[p+2] >= 92;

        static List<Glyph> Columns(byte[] pixels, int width, int left, int top, int right, int bottom)
        {
            var glyphs = new List<Glyph>();
            int stride = 4 * width;
            var low = new int[right-left];
            var high = new int[low.Length];
            int dark = 0;
            for (int y=top; y<bottom; y++)
            {
                int start = y*stride+4*left, count = 0;
                for (int p=start; p<start+4*low.Length; p+=4)
                {
                    if (pixels[p+1] < 90) dark++;
                    if (Bright(pixels,p)) count++;
                }
                // Ignore the horizontal rules at the edge of a dialogue box.
                if (count == 0 || count > low.Length * 0.72) continue;
                for (int x=0; x<low.Length; x++)
                {
                    if (!Bright(pixels,start+4*x)) continue;
                    if (low[x]==0) high[x] = y;
                    low[x] = y+1;
                }
            }
            if (dark < low.Length * (bottom-top) * 0.60) return null;
            for (int x=0; x<low.Length;)
            {
                if (low[x] == 0) { x++; continue; }
                var glyph = new Glyph{ Left = left+x, Top = high[x] };
                while (x<low.Length && low[x]!=0)
                {
                    glyph.Top = Math.Min(glyph.Top, high[x]);
                    glyph.Bottom = Math.Max(glyph.Bottom, low[x++]);
                }
                glyph.Right = left+x;
                if (glyph.Height >= 2) glyphs.Add(glyph);
            }
            return glyphs;
        }

        public static string Read(OcrLine line, byte[] pixels, int width, int height)
        {
            var words = line.Words;
            if (words.Count == 0 || words.Count > 300) return null;
            // Don't reinterpret codes, prices or HUD counters as prose.
            var raw = line.Text;
            if (raw.Count(c=>c>='a' && c<='z')<3 ||
                raw.Any(c=>char.IsDigit(c) && c!='0')) return null;
            var boxes = words.Select(w=>w.BoundingRect).ToArray();
            int minX = (int)boxes.Min(b=>b.Left), maxX = (int)Math.Ceiling(boxes.Max(b=>b.Right));
            int h = Median(boxes.Select(b=>(int)b.Height));
            if (h<12 || maxX-minX < h*3) return null;
            int left = Math.Max(0, minX-h*3/2), right = Math.Min(width, maxX+h*3/2);
            int top = Math.Max(0, (int)boxes.Min(b=>b.Top)-h/3);
            int bottom = Math.Min(height, (int)Math.Ceiling(boxes.Max(b=>b.Bottom))+h/5);
            if (left>=right || top>=bottom) return null;
            var glyphs = Columns(pixels, width, left, top, right, bottom);
            if (glyphs == null || glyphs.Count < 5) return null;
            var core = glyphs.Where(g=>g.Center>=minX && g.Center<maxX).ToArray();
            int body = Median(core.Select(g=>g.Height)), baseline = Median(core.Select(g=>g.Bottom));
            if (body < 10 || body > h*1.4) return null;
            foreach (var g in glyphs)
                g.Raised = g.Height < body*.66 && g.Bottom < baseline-body*.53 && g.Width <= body*.84;
            // Allow quotation marks omitted by OCR. Ignore vertical borders and
            // adjacent UI elements beyond the first/last recognized word.
            glyphs.RemoveAll(g => (g.Center<minX || g.Center>=maxX) && !g.Raised &&
                !(g.Center>=maxX && g.Left-maxX<body*.65 && IsStop(g,body,baseline)));
            if (glyphs.Count < 5) return null;
            var runs = glyphs.ToArray();
            int index = 0;
            for (int i=0;i<words.Count;i++)
            {
                var rect = boxes[i];
                while (index<runs.Length && runs[index].Center < rect.Left-1)
                {
                    if (!runs[index].Raised) return null;
                    index++;
                }
                int start = index;
                while (index<runs.Length && runs[index].Center <= rect.Right+1) index++;
                var token = words[i].Text.Trim().Normalize(NormalizationForm.FormKC);
                bool missing = index-start > token.Length;
                int j = 0;
                for (int k=start; k<index; k++)
                {
                    if (missing && runs[k].Raised && (j==token.Length || !IsQuote(token[j]))) continue;
                    if (j==token.Length) return null;
                    runs[k].Letter = token[j++];
                }
                if (j != token.Length) return null;
            }
            foreach (var g in runs)
            {
                // A period ends at the baseline. A comma extends below it.
                if (IsStop(g,body,baseline) && "\0,.·。".Contains(g.Letter))
                    g.Letter = g.Bottom>baseline+body*.1 ? ',' : '.';
                if (!g.Raised && g.Letter=='\0') return null;
                g.Letter = CheckStem(g.Letter, g, body, pixels, width);
            }
            return Compose(runs, body);
        }

        static bool IsStop(Glyph g, int body, int baseline) =>
            g.Height >= body*.15 && g.Height <= body*.63 && g.Width < body*.42 &&
            g.Top >= baseline-body*.47 && Math.Abs(g.Bottom-baseline) < body*.31;

        static bool IsQuote(char c) => "'\"“”‘’".IndexOf(c)>=0;

        // A dotted i has a blank band between its dot and stem. A lowercase
        // l or an uppercase I in this font has one continuous vertical stroke.
        static char CheckStem(char ch, Glyph g, int body, byte[] pixels, int width)
        {
            if ("iIl|\\丨".IndexOf(ch)<0 || g.Width>body*.35 || g.Height<body*1.1) return ch;
            for (int y=g.Top+1; y<g.Top+g.Height*.42; y++)
            {
                int x = g.Left;
                while (x<g.Right && !Bright(pixels,4*(y*width+x))) x++;
                if (x==g.Right) return 'i';
            }
            return "|\\丨".IndexOf(ch)>=0 ? 'l' : ch;
        }

        // A capital I and lowercase l have the same silhouette in many games.
        // Restrict this correction to common standalone English forms.
        static readonly Regex InitialI = new Regex(@"(?<![A-Za-z])(?:l|[|丨工])(?=([fn]|t(?:'s)?|'(?:m|d|ve|ll))?\b)",
                                                   RegexOptions.CultureInvariant);

        static string Compose(Glyph[] runs, int body)
        {
            int normal = Median(runs.Skip(1).Select((g,i)=>g.Left-runs[i].Right));
            if (normal < body*.10 || normal > body*.5) return null;
            double gap = Math.Max(body*.48, Math.Min(body*.66, normal*1.85));
            int capTop = runs.Where(g=>!g.Raised).Select(g=>g.Top).DefaultIfEmpty(0).Min();
            var text = new StringBuilder();
            for (int i=0;i<runs.Length;i++)
            {
                var g = runs[i];
                var prev = i>0 ? runs[i-1] : null;
                var next = i+1<runs.Length ? runs[i+1] : null;
                if (g.Raised)
                {
                    bool pair = next != null && next.Raised && next.Left-g.Right < body*.22;
                    bool opening = i==0 || g.Left-prev.Right > gap;
                    bool outer = i==0 || i==runs.Length-1 || (pair && i+2==runs.Length);
                    if (outer && (pair || g.Width>body*.43 || g.Letter=='"'))
                        text.Append(i==0 ? '“' : '”');
                    else if (outer || !opening || next==null || next.Left-g.Right<gap)
                        text.Append('\'');
                    else return null;
                    if (pair) i++;
                    continue;
                }
                bool before = prev != null && g.Left-prev.Right<gap;
                bool after = next != null && next.Left-g.Right<gap;
                char ch = g.Letter;
                // Some language packs combine a quotation mark and the
                // following tall, narrow vertical stroke into a single ideogram.
                if (prev?.Raised == true && i<=2 && ch>=0x3400 && ch<=0x9fff &&
                    g.Height>body*1.14 && g.Width<g.Height*.25 && after && char.IsLower(next.Letter))
                    ch='I';
                if (ch=='(' && before && after && g.Width>body*.42 && g.Height<body*1.2 &&
                    char.IsLetter(prev.Letter) && char.IsLetterOrDigit(next.Letter)) ch='c';
                // Only lower a round capital after a capital when its top is
                // visibly lower. Equal-height acronyms retain their case.
                bool lowerBefore = before && char.IsLower(text[text.Length-1]);
                bool belowCapital = before && char.IsUpper(prev.Letter) &&
                    prev.Height>body*1.15 && g.Top-prev.Top>body*.13;
                if (ch=='0' && g.Height<body*1.15 &&
                    (lowerBefore || (belowCapital && after && char.IsLetter(next.Letter)) ||
                     (after && char.IsLower(next.Letter) && (!before || char.IsLetter(prev.Letter)))))
                    ch='o';
                // A lowercase y starts at x-height but extends below the
                // baseline. Compare its top rather than its total height.
                bool lowerTop = g.Top>capTop+body*.14;
                if ("COSUVWXYZ".Contains(ch) && (g.Height<=body*1.11 || (ch=='Y' && lowerTop)) &&
                    (lowerBefore || belowCapital || (!before && lowerTop && after &&
                     (char.IsLetter(next.Letter) || next.Letter=='0')) ||
                     (before && prev.Raised && i>1 && text.Length>1 && char.IsLower(text[text.Length-2]))))
                    ch=char.ToLowerInvariant(ch);
                if (ch=='I' && lowerBefore && (g.Width<body*.35 || (after && char.IsLower(next.Letter))))
                    ch='l';
                if (ch=='·' || ch=='。') ch='.';
                if (ch>127 && "丨工".IndexOf(ch)<0) return null;
                if (prev != null && !before && !prev.Raised && ",.?!:;)]}".IndexOf(ch)<0)
                    text.Append(' ');
                text.Append(ch);
            }
            return InitialI.Replace(text.ToString(), "I");
        }
    }
}
