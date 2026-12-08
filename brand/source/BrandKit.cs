#:property TargetFramework=net10.0-windows
#:property UseWPF=true
#:property OutputType=Exe
#:property Nullable=disable
#:property ImplicitUsings=disable
#:property PublishAot=false
#:property PublishTrimmed=false

// Lunyx brand kit generator, made from Sunyx's (c:\@projects\legion\brand). Builds every logo file from one
// definition: the wordmark "lunyx" in Space Grotesk SemiBold, with the u drawn as a crescent moon lying
// on its back, lit in RGB from left to right; the mark (the crescent alone); the app icon (the mark on a tile).
// Sunyx's u is a power button (the sun's half of the pair), Lunyx's a moon.
// Text is converted to outlines, so the SVG files need no font installed.
// Usage: dotnet run BrandKit.cs -- <SpaceGrotesk-SemiBold.ttf> <output folder>

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

static class Program
{
    // ---------- brand definition ----------
    const string INK = "#0B0C12", CHALK = "#ECEAE4", COAL = "#12131A", PAPER = "#F6F4EE";
    static readonly (double o, string c)[] RGB_ON_DARK = { (0, "#FF3355"), (0.25, "#FFB020"), (0.5, "#2EE57A"), (0.75, "#19C8F0"), (1, "#3D5BFF") };
    static readonly (double o, string c)[] RGB_ON_LIGHT = { (0, "#E11D48"), (0.25, "#E08A00"), (0.5, "#16A34A"), (0.75, "#0891B2"), (1, "#3B4CF0") };

    // The crescent, in its own units: x-height = 0..100, baseline at y = 100 (the same box as Sunyx's power symbol).
    // A disc of radius 53.5 around (50, 50) with a disc of radius 42.26 around (50, 35.24) taken out of it:
    // what is left is 26 thick at the bottom and comes to points 35 degrees either side of the top, at
    // (19.3, 6.2) and (80.7, 6.2), so it reads as a u.
    static readonly Geometry CRESCENT = MakeCrescent();
    static Geometry MakeCrescent()
    {
        var g = PathGeometry.CreateFromGeometry(new CombinedGeometry(GeometryCombineMode.Exclude,
            new EllipseGeometry(new Point(50, 50), 53.5, 53.5), new EllipseGeometry(new Point(50, 35.24), 42.26, 42.26)));
        g.Freeze();
        return g;
    }
    const double GX0 = -3.5, GX1 = 103.5, GY0 = 6.18, GY1 = 103.5;   // its ink
    const double GRAD_Y = 60;                                         // the gradient runs left to right across it

    sealed record Theme(string Name, string Text, string Arc, (double o, string c)[] Bar, string BarSolid);
    static readonly Theme OnDark = new("on-dark", CHALK, CHALK, RGB_ON_DARK, null);
    static readonly Theme OnLight = new("on-light", COAL, COAL, RGB_ON_LIGHT, null);
    static readonly Theme MonoWhite = new("mono-white", "#FFFFFF", "#FFFFFF", null, "#FFFFFF");
    static readonly Theme MonoBlack = new("mono-black", "#000000", "#000000", null, "#000000");
    static readonly Theme[] Themes = { OnDark, OnLight, MonoWhite, MonoBlack };

    const double EM = 100;          // the wordmark is laid out with 1 em = 100 units
    const double TRACKING = -0.03;  // letter-spacing, in em
    static GlyphTypeface GT;
    static Typeface TF;

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length < 2) { Console.WriteLine("usage: BrandKit <font.ttf> <outdir>"); return 2; }
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var font = Path.GetFullPath(args[0]);
        var outDir = Path.GetFullPath(args[1]);
        GT = new GlyphTypeface(new Uri(font));
        TF = KerningTypeface(font);

        var xb = GT.GetGlyphOutline(GT.CharacterToGlyphMap['x'], EM, EM).Bounds;
        Console.WriteLine($"font: {GT.FamilyNames.Values.FirstOrDefault()} weight {GT.Weight}, x-height {GT.XHeight:0.###} em, 'x' bounds {xb}, kerning {(TF != null ? "on" : "off")}");

        var word = BuildWord();
        Console.WriteLine($"wordmark bounds {word.Bounds}");

        string D(params string[] p) { var d = Path.Combine(new[] { outDir }.Concat(p).ToArray()); Directory.CreateDirectory(d); return d; }
        var logoDir = D("logo"); var markDir = D("mark"); var iconDir = D("app-icon");

        // ---- logo: the wordmark ----
        var wv = Pad(word.Bounds, 0.06 * word.Bounds.Height);
        foreach (var t in Themes)
        {
            File.WriteAllText(Path.Combine(logoDir, $"lunyx-logo-{t.Name}.svg"), WordSvg(word, t, wv));
            foreach (var w in new[] { 512, 1024, 2048 })
                SavePng(Render(WordDrawing(word, t), wv, w, (int)Math.Round(w * wv.Height / wv.Width)), Path.Combine(logoDir, $"lunyx-logo-{t.Name}-{w}w.png"));
        }

        // ---- mark: the crescent alone ----
        var mv = new Rect(50 - 59.5, (GY0 + GY1) / 2 - 59.5, 119, 119);
        foreach (var t in Themes)
        {
            File.WriteAllText(Path.Combine(markDir, $"lunyx-mark-{t.Name}.svg"),
                Svg(mv, GradDef(t) is var gd && gd.Length > 0 ? $"<defs>{gd}</defs>" + GlyphSvg(t, null) : GlyphSvg(t, null), "Lunyx mark"));
            foreach (var s in new[] { 128, 256, 512, 1024 })
                SavePng(Render(GlyphDrawing(t), mv, s, s), Path.Combine(markDir, $"lunyx-mark-{t.Name}-{s}.png"));
        }

        // ---- app icon: the mark on a dark tile ----
        File.WriteAllText(Path.Combine(iconDir, "lunyx-app-icon.svg"), TileSvg(0.58));
        var icoSizes = new[] { 16, 20, 24, 32, 40, 48, 64, 96, 128, 256 };
        var frames = new List<(int size, BitmapSource bmp)>();
        foreach (var s in icoSizes.Concat(new[] { 512, 1024 }).Distinct())
        {
            var bmp = Render(TileDrawing(Ratio(s), true), new Rect(0, 0, 256, 256), s, s);
            SavePng(bmp, Path.Combine(iconDir, $"lunyx-app-icon-{s}.png"));
            if (icoSizes.Contains(s)) frames.Add((s, bmp));
        }
        WriteIco(frames, Path.Combine(iconDir, "lunyx.ico"));

        // The sidebar logo inside the app: a square (the page rounds its corners itself).
        SavePng(Render(TileDrawing(0.6, false), new Rect(0, 0, 256, 256), 144, 144), Path.Combine(iconDir, "lunyx-sidebar-logo-144.png"));

        // ---- one picture of it all ----
        SavePng(Overview(word, wv), Path.Combine(outDir, "lunyx-brand-overview.png"));

        Console.WriteLine("done: " + outDir);
        return 0;
    }

    // Glyph size inside the tile: larger at small sizes so the stroke stays readable.
    static double Ratio(int px) => px <= 24 ? 0.72 : px <= 48 ? 0.64 : 0.58;

    // ---------- the wordmark ----------
    sealed class Word { public Geometry Text; public double Tx, Ty, K; public Rect Bounds; }

    static ushort Gi(char c) => GT.CharacterToGlyphMap[c];
    static double Adv(char c) => GT.AdvanceWidths[Gi(c)] * EM;
    static double Lsb(char c) => GT.LeftSideBearings[Gi(c)] * EM;
    static double Rsb(char c) => GT.RightSideBearings[Gi(c)] * EM;

    static Word BuildWord()
    {
        double k = GT.XHeight * EM / 100.0;    // crescent unit -> wordmark unit
        double ls = TRACKING * EM;
        var group = new GeometryGroup { FillRule = FillRule.Nonzero };
        void Put(char c, double pen)
        {
            var g = GT.GetGlyphOutline(Gi(c), EM, EM).Clone();
            g.Transform = new TranslateTransform(pen, 0);
            group.Children.Add(g);
        }

        // l, then the crescent spaced like a round letter (an o), then n y x.
        Put('l', 0);
        double sInkRight = Adv('l') - Rsb('l');
        double gapLeft = Rsb('l') + Lsb('o') + ls;
        double gapRight = Rsb('o') + Lsb('n') + ls;
        double tx = sInkRight + gapLeft - GX0 * k;
        double ty = -100 * k;
        double glyphRight = tx + GX1 * k;
        double pen = glyphRight + gapRight - Lsb('n');
        Put('n', pen);
        pen += Adv('n') + ls + Kern('n', 'y'); Put('y', pen);
        pen += Adv('y') + ls + Kern('y', 'x'); Put('x', pen);

        var text = PathGeometry.CreateFromGeometry(group);
        var b = text.Bounds;
        b.Union(new Rect(tx + GX0 * k, ty + GY0 * k, (GX1 - GX0) * k, (GY1 - GY0) * k));
        return new Word { Text = text, Tx = tx, Ty = ty, K = k, Bounds = b };
    }

    static Typeface KerningTypeface(string font)
    {
        try
        {
            var dir = new Uri(Path.GetDirectoryName(font) + "\\");
            var fam = new FontFamily(dir, "./#" + GT.FamilyNames.Values.First());
            var tf = new Typeface(fam, FontStyles.Normal, GT.Weight, FontStretches.Normal);
            if (tf.TryGetGlyphTypeface(out var g) && string.Equals(g.FontUri.LocalPath, GT.FontUri.LocalPath, StringComparison.OrdinalIgnoreCase)) return tf;
        }
        catch { }
        return null;
    }

    static double Width(string s) => new FormattedText(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, TF, EM, Brushes.Black, 1.0).WidthIncludingTrailingWhitespace;
    static double Kern(char a, char b) => TF == null ? 0 : Width($"{a}{b}") - Width(a.ToString()) - Width(b.ToString());

    // ---------- drawings (for PNG) ----------
    static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);
    static Brush Solid(string hex) { var b = new SolidColorBrush(C(hex)); b.Freeze(); return b; }

    static Brush BarBrush(Theme t)
    {
        if (t.Bar == null) return Solid(t.BarSolid);
        var g = new LinearGradientBrush { MappingMode = BrushMappingMode.Absolute, StartPoint = new Point(GX0, GRAD_Y), EndPoint = new Point(GX1, GRAD_Y) };
        foreach (var (o, c) in t.Bar) g.GradientStops.Add(new GradientStop(C(c), o));
        g.Freeze();
        return g;
    }

    static Drawing GlyphDrawing(Theme t)
    {
        var dg = new DrawingGroup();
        dg.Children.Add(new GeometryDrawing(BarBrush(t), null, CRESCENT));
        return dg;
    }

    static Drawing WordDrawing(Word w, Theme t)
    {
        var dg = new DrawingGroup();
        dg.Children.Add(new GeometryDrawing(Solid(t.Text), null, w.Text));
        var g = new DrawingGroup { Transform = new MatrixTransform(w.K, 0, 0, w.K, w.Tx, w.Ty) };
        g.Children.Add(GlyphDrawing(t));
        dg.Children.Add(g);
        return dg;
    }

    static (double s, double tx, double ty) TileFit(double ratio)
    {
        double s = 256 * ratio / (GY1 - GY0);
        double cx = (GX0 + GX1) / 2, cy = (GY0 + GY1) / 2;
        return (s, 128 - cx * s, 128 - cy * s);
    }

    static Drawing TileDrawing(double ratio, bool rounded)
    {
        var dg = new DrawingGroup();
        double r = rounded ? 256 * 0.225 : 0;
        dg.Children.Add(new GeometryDrawing(Solid(INK), null, new RectangleGeometry(new Rect(0, 0, 256, 256), r, r)));
        var (s, tx, ty) = TileFit(ratio);
        var g = new DrawingGroup { Transform = new MatrixTransform(s, 0, 0, s, tx, ty) };
        g.Children.Add(GlyphDrawing(OnDark));
        dg.Children.Add(g);
        return dg;
    }

    static void DrawFit(DrawingContext dc, Drawing d, Rect view, Rect into)
    {
        double s = Math.Min(into.Width / view.Width, into.Height / view.Height);
        double ox = into.X + (into.Width - view.Width * s) / 2 - view.X * s;
        double oy = into.Y + (into.Height - view.Height * s) / 2 - view.Y * s;
        dc.PushTransform(new MatrixTransform(s, 0, 0, s, ox, oy));
        dc.DrawDrawing(d);
        dc.Pop();
    }

    static BitmapSource Render(Drawing d, Rect view, int pw, int ph)
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen()) DrawFit(dc, d, view, new Rect(0, 0, pw, ph));
        var rtb = new RenderTargetBitmap(pw, ph, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    static BitmapSource Overview(Word word, Rect wv)
    {
        const int W = 1600, H = 1000;
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(Solid(INK), null, new Rect(0, 0, W, 600));
            DrawFit(dc, WordDrawing(word, OnDark), wv, new Rect(380, 170, 840, 260));
            dc.DrawRectangle(Solid(PAPER), null, new Rect(0, 600, W, 400));
            DrawFit(dc, WordDrawing(word, OnLight), wv, new Rect(140, 720, 600, 160));
            DrawFit(dc, TileDrawing(0.58, true), new Rect(0, 0, 256, 256), new Rect(980, 700, 200, 200));
            DrawFit(dc, TileDrawing(0.64, true), new Rect(0, 0, 256, 256), new Rect(1230, 750, 100, 100));
            DrawFit(dc, TileDrawing(0.72, true), new Rect(0, 0, 256, 256), new Rect(1380, 776, 48, 48));
        }
        var rtb = new RenderTargetBitmap(W, H, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        return rtb;
    }

    static void SavePng(BitmapSource b, string path)
    {
        var e = new PngBitmapEncoder();
        e.Frames.Add(BitmapFrame.Create(b));
        using var fs = File.Create(path);
        e.Save(fs);
    }

    // ---------- SVG ----------
    static string Num(double v)
    {
        var r = Math.Round(v, 2);
        if (r == 0) r = 0;
        return r.ToString("0.##", CultureInfo.InvariantCulture);
    }
    static string Pt(Point p) => Num(p.X) + " " + Num(p.Y);

    static string SvgPath(Geometry g)
    {
        var pg = PathGeometry.CreateFromGeometry(g);
        var sb = new StringBuilder();
        foreach (var f in pg.Figures)
        {
            sb.Append('M').Append(Pt(f.StartPoint));
            foreach (var seg in f.Segments)
            {
                switch (seg)
                {
                    case LineSegment l: sb.Append('L').Append(Pt(l.Point)); break;
                    case PolyLineSegment pl: foreach (var p in pl.Points) sb.Append('L').Append(Pt(p)); break;
                    case BezierSegment bz: sb.Append('C').Append(Pt(bz.Point1)).Append(' ').Append(Pt(bz.Point2)).Append(' ').Append(Pt(bz.Point3)); break;
                    case PolyBezierSegment pb:
                        for (int i = 0; i + 2 < pb.Points.Count; i += 3)
                            sb.Append('C').Append(Pt(pb.Points[i])).Append(' ').Append(Pt(pb.Points[i + 1])).Append(' ').Append(Pt(pb.Points[i + 2]));
                        break;
                    case QuadraticBezierSegment q: sb.Append('Q').Append(Pt(q.Point1)).Append(' ').Append(Pt(q.Point2)); break;
                    case PolyQuadraticBezierSegment pq:
                        for (int i = 0; i + 1 < pq.Points.Count; i += 2)
                            sb.Append('Q').Append(Pt(pq.Points[i])).Append(' ').Append(Pt(pq.Points[i + 1]));
                        break;
                    default: throw new NotSupportedException(seg.GetType().Name);
                }
            }
            if (f.IsClosed) sb.Append('Z');
        }
        return sb.ToString();
    }

    static string GradDef(Theme t) => t.Bar == null ? "" :
        $"<linearGradient id=\"lunyx-rgb\" gradientUnits=\"userSpaceOnUse\" x1=\"{Num(GX0)}\" y1=\"{Num(GRAD_Y)}\" x2=\"{Num(GX1)}\" y2=\"{Num(GRAD_Y)}\">"
        + string.Concat(t.Bar.Select(s => $"<stop offset=\"{Num(s.o)}\" stop-color=\"{s.c}\"/>")) + "</linearGradient>";

    static string GlyphSvg(Theme t, string transform) =>
        $"<path{(transform == null ? "" : $" transform=\"{transform}\"")} fill=\"{(t.Bar == null ? t.BarSolid : "url(#lunyx-rgb)")}\" d=\"{SvgPath(CRESCENT)}\"/>";

    static string Svg(Rect vb, string body, string title) =>
        $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"{Num(vb.X)} {Num(vb.Y)} {Num(vb.Width)} {Num(vb.Height)}\" width=\"{Num(vb.Width * 2)}\" height=\"{Num(vb.Height * 2)}\" role=\"img\" aria-label=\"{title}\">"
        + $"<title>{title}</title>{body}</svg>\n";

    static string WordSvg(Word w, Theme t, Rect vb)
    {
        var defs = GradDef(t);
        var body = (defs.Length > 0 ? $"<defs>{defs}</defs>" : "")
            + $"<path fill=\"{t.Text}\" d=\"{SvgPath(w.Text)}\"/>"
            + GlyphSvg(t, $"matrix({Num(w.K)} 0 0 {Num(w.K)} {Num(w.Tx)} {Num(w.Ty)})");
        return Svg(vb, body, "lunyx");
    }

    static string TileSvg(double ratio)
    {
        var (s, tx, ty) = TileFit(ratio);
        var body = $"<defs>{GradDef(OnDark)}</defs><rect width=\"256\" height=\"256\" rx=\"{Num(256 * 0.225)}\" fill=\"{INK}\"/>"
            + GlyphSvg(OnDark, $"matrix({Num(s)} 0 0 {Num(s)} {Num(tx)} {Num(ty)})");
        return $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 256 256\" width=\"256\" height=\"256\" role=\"img\" aria-label=\"Lunyx\"><title>Lunyx</title>{body}</svg>\n";
    }

    static Rect Pad(Rect r, double p) => new(r.X - p, r.Y - p, r.Width + 2 * p, r.Height + 2 * p);

    // ---------- ICO: 32-bit images, PNG-compressed at 256 px ----------
    static void WriteIco(List<(int size, BitmapSource bmp)> frames, string path)
    {
        var images = new List<byte[]>();
        foreach (var (size, bmp) in frames)
        {
            var bgra = new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
            if (size >= 256)
            {
                var e = new PngBitmapEncoder(); e.Frames.Add(BitmapFrame.Create(bgra));
                using var ms = new MemoryStream(); e.Save(ms); images.Add(ms.ToArray());
                continue;
            }
            int stride = size * 4;
            var px = new byte[stride * size];
            bgra.CopyPixels(px, stride, 0);
            int maskStride = ((size + 31) / 32) * 4;
            using var m = new MemoryStream();
            using var w = new BinaryWriter(m);
            w.Write(40); w.Write(size); w.Write(size * 2); w.Write((short)1); w.Write((short)32);
            w.Write(0); w.Write(stride * size + maskStride * size); w.Write(0); w.Write(0); w.Write(0); w.Write(0);
            for (int y = size - 1; y >= 0; y--) w.Write(px, y * stride, stride);      // bottom-up
            w.Write(new byte[maskStride * size]);                                       // AND mask: alpha does the work
            w.Flush();
            images.Add(m.ToArray());
        }
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
        bw.Write((short)0); bw.Write((short)1); bw.Write((short)frames.Count);
        int offset = 6 + 16 * frames.Count;
        for (int i = 0; i < frames.Count; i++)
        {
            int s = frames[i].size;
            bw.Write((byte)(s >= 256 ? 0 : s)); bw.Write((byte)(s >= 256 ? 0 : s));
            bw.Write((byte)0); bw.Write((byte)0); bw.Write((short)1); bw.Write((short)32);
            bw.Write(images[i].Length); bw.Write(offset);
            offset += images[i].Length;
        }
        foreach (var img in images) bw.Write(img);
    }
}
