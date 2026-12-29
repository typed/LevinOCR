using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media.Ocr;

namespace LevinOCR
{
    internal static partial class Dialogue
    {
        // Locate a single dark dialogue panel, trimming its bright frame. Short
        // lines may have been omitted entirely from Windows' word rectangles.
        static List<Glyph[]> Rows(byte[] pixels, int width, int height, out Rectangle panel)
        {
            panel = Rectangle.Empty;
            int top = 0, bottom = 0, start = 0;
            for (int y=0; y<height; y++)
            {
                int dark = 0;
                for (int p=4*y*width+1; p<4*(y+1)*width; p+=4)
                    if (pixels[p]<90) dark++;
                // A dense line of letters can cover more than half a scanline.
                // Columns still checks that the entire text band is mostly dark.
                if (dark < width*.36) start = y+1;
                if (y+1-start > bottom-top) { top=start; bottom=y+1; }
            }
            if (bottom-top < 15 || bottom-top < height*.25) return null;
            int Edge(int x, int step)
            {
                int edge = x;
                for (int i=0; i<width/5; i++, x+=step)
                {
                    int light = 0;
                    for (int y=top; y<bottom; y++)
                        if (pixels[4*(y*width+x)+1]>=90) light++;
                    if (light > (bottom-top)*.80) edge = x+step;
                }
                return edge;
            }
            int left = Edge(0,1), right = Edge(width-1,-1)+1;
            panel = Rectangle.FromLTRB(left,top,right,bottom);
            var rows = new List<Glyph[]>();
            start = -1;
            int last = -1;
            for (int y=top; y<=bottom; y++)
            {
                int n = 0;
                if (y<bottom)
                    for (int x=left; x<right; x++)
                        if (Bright(pixels,4*(y*width+x))) n++;
                if (n>=2 && n<(right-left)*.72)
                {
                    if (start<0) start=y;
                    last=y;
                }
                if (start<0 || (y<bottom && y-last<4)) continue;
                if (last-start>=9)
                {
                    var glyphs = Columns(pixels,width,left,start,right,last+1);
                    if (glyphs==null || rows.Count>=5) return null;
                    // A bevel can leave two small highlights in the corners.
                    if (glyphs.Any(g=>g.Right>left+width*.02 && g.Left<right-width*.02))
                    {
                        if (glyphs.Count<2) return null;
                        rows.Add(glyphs.ToArray());
                    }
                }
                start=-1;
            }
            return rows;
        }

        // Preserve punctuation and word breaks from the pixels. Give Windows
        // just the letters at a consistent x-height and less ambiguous spacing.
        internal static async Task<string> Recheck(OcrEngine engine, byte[] pixels, int width, int height,
                                                   OcrResult first, string initial, CancellationToken ct)
        {
            bool sparse = initial.Length==0;
            if (!sparse && initial.Count(char.IsLower)<4) return null;
            var rows = Rows(pixels,width,height,out var panel);
            if (rows==null || rows.Count==0 || (sparse && rows.Count!=1)) return null;
            // A bright border outside the text area can itself be read as "1".
            // Preserve actual numbers within the panel.
            foreach (var word in first.Lines.SelectMany(line=>line.Words))
            {
                var box = word.BoundingRect;
                if (panel.Contains((int)(box.X+box.Width/2),(int)(box.Y+box.Height/2)) &&
                    word.Text.Any(c=>char.IsDigit(c) && c!='0')) return null;
            }
            var all = rows.SelectMany(r=>r).ToArray();
            int max = all.Max(g=>g.Height);
            var heights = all.Select(g=>g.Height).Where(h=>h>=max*.55).OrderBy(h=>h).ToArray();
            int body = heights[heights.Length/4];
            if (body<10 || max>body*1.8 || all.Any(g=>g.Width>body*1.6)) return null;
            var letters = new List<Glyph>();
            var boxes = new List<Rectangle>();
            const int size = 24;
            int Scale(int n) => (int)Math.Round(n*(double)size/body);
            int x = size;
            bool repeatedStops = false;
            foreach (var row in rows)
            {
                int baseline = Median(row.Where(g=>g.Height>body*.70).Select(g=>g.Bottom));
                int end = -body, stops = 0;
                if (baseline==0) return null;
                foreach (var g in row)
                {
                    if (IsStop(g,body,baseline))
                    {
                        g.Letter = g.Bottom>baseline+body*.1 ? ',' : '.';
                        if (++stops>=3) repeatedStops = true;
                        continue;
                    }
                    stops=0;
                    g.Raised = g.Height<body*.66 && g.Bottom<baseline-body*.53 && g.Width<=body*.84;
                    if (g.Raised) continue;
                    if (g.Height<body*.70 || Scale(g.Width)<1) return null;
                    // Separate narrow stems so the model doesn't combine two
                    // neighboring Latin letters into a single ideogram.
                    x+=(int)Math.Round(size*(g.Left-end>body*.53 ? .72 : sparse ? .30 : .21));
                    var box = new Rectangle(x,70+Scale(g.Top-baseline),Scale(g.Width),Scale(g.Height));
                    if (box.Top<0 || box.Bottom>=125) return null;
                    letters.Add(g);
                    boxes.Add(box);
                    x=box.Right;
                    end=g.Right;
                }
            }
            if (letters.Count<=initial.Count(char.IsLetterOrDigit) &&
                !repeatedStops && !initial.Contains("0") && !initial.Contains("|") &&
                !initial.Any(c=>c>=0x3400 && c<=0x9fff)) return null;
            if (x+size>OcrEngine.MaxImageDimension || letters.Count<4 ||
                letters.Count<initial.Count(char.IsLetter)*.8) return null;
            ct.ThrowIfCancellationRequested();
            int stride = x+size;
            byte[] strip = new byte[4*stride*125];
            for (int i=0; i<strip.Length; i++) strip[i]=255;
            int Light(int col, int y) => pixels[4*(y*width+col)+1];
            for (int i=0; i<letters.Count; i++)
            {
                // Sample only glyph pixels, without cloning the whole screen
                // for each letter. Contrast is inverted to dark text on white.
                var g=letters[i];
                var box=boxes[i];
                for (int j=0; j<box.Height; j++)
                {
                    double y = Math.Max(0,(j+.5)*g.Height/box.Height-.5);
                    int y0 = g.Top+(int)y, y1 = Math.Min(g.Bottom-1,y0+1);
                    double v = y-(int)y;
                    for (int k=0; k<box.Width; k++)
                    {
                        double col = Math.Max(0,(k+.5)*g.Width/box.Width-.5);
                        int x0 = g.Left+(int)col, x1 = Math.Min(g.Right-1,x0+1);
                        double u = col-(int)col;
                        double light = (1-v)*((1-u)*Light(x0,y0)+u*Light(x1,y0)) +
                                           v*((1-u)*Light(x0,y1)+u*Light(x1,y1));
                        int p = 4*((box.Y+j)*stride+box.X+k);
                        strip[p]=strip[p+1]=strip[p+2]=(byte)Math.Max(0,Math.Min(255,311-light*1.3));
                    }
                }
            }
            var result = await ScreenReader.Recognize(engine, strip, stride, 125, ct).ConfigureAwait(false);
            string chars = string.Concat(result.Lines.SelectMany(l=>l.Words).Select(w=>w.Text.Trim()));
            if (chars.Length!=letters.Count) return null;
            for (int i=0;i<chars.Length;i++)
            {
                char c = CheckStem(chars[i],letters[i],body,pixels,width);
                if (c!='0' && !(c>='a' && c<='z') && !(c>='A' && c<='Z')) return null;
                letters[i].Letter=c;
            }
            var lines = rows.Select(row=>Compose(row,body)).ToArray();
            return lines.Any(string.IsNullOrEmpty) ? null : string.Join("\n",lines);
        }
    }
}
