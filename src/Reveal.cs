using System.Globalization;
using System.Windows.Media.Imaging;
using System.Windows.Media.Effects;

namespace Luma;

// All cue times use the player's clock. Nothing here accumulates frame deltas.
readonly record struct Cue(int Index, int Length, double Start, double Finish)
{
    public Glow Light { get; init; }
    public double LiftStart { get; init; }
    public double LiftEnd { get; init; }
    public double Lift(double ms)
    {
        if (ms <= LiftStart || ms >= LiftEnd) return 0;
        double ramp = Math.Min(320, (LiftEnd - LiftStart) * .45);
        double u = Math.Min(1, Math.Min(ms - LiftStart, LiftEnd - ms) / ramp);
        return u * u * u * (10 + u * (6 * u - 15));
    }
    public double Progress(double ms)
    {
        if (ms >= Finish) return 1;
        if (ms <= Start) return 0;
        double u = (ms - Start) / (Finish - Start);
        return u * u * (3 - 2 * u);
    }
}

// Times of neighbouring sung syllables, independent of the three-glyph focus blend.
// At the peak of C, A/B/C/D have 24/60/100/28 percent of the maximum halo.
readonly record struct Glow(double Start, double Lead, double Peak, double Tail, double Last, double End)
{
    public double Strength(double ms)
    {
        if (ms <= Start || ms >= End) return 0;
        double Fade(double a, double b, double from, double to)
        {
            double u = (ms - a) / (b - a);
            return from + (to - from) * u * u * (3 - 2 * u);
        }
        if (ms < Lead) return Fade(Start, Lead, 0, .28);
        if (ms < Peak) return Fade(Lead, Peak, Lead == Start ? 0 : .28, 1);
        if (ms < Tail) return Fade(Peak, Tail, 1, Tail == End ? 0 : .60);
        if (ms < Last) return Fade(Tail, Last, .60, Last == End ? 0 : .24);
        return Fade(Last, End, .24, 0);
    }
}

static class Reveal
{
    public const double FrameMs = 1000d / 90;
    const int Overlap = 3;
    public static Cue[] Sequence(Line line, double until)
    {
        // Text elements keep combining marks, surrogate pairs and joined emoji together.
        var indexes = StringInfo.ParseCombiningCharacters(line.Text);
        var cells = new List<(int index, int length)>();
        for (int i = 0; i < indexes.Length; i++)
        {
            int start = indexes[i], length = (i + 1 < indexes.Length ? indexes[i + 1] : line.Text.Length) - start;
            if (!line.Text.AsSpan(start, length).IsWhiteSpace()) cells.Add((start, length));
        }
        var cues = new Cue[cells.Count];
        if (cues.Length == 0) return cues;

        void Set(int i, double start, double finish)
            => cues[i] = new(cells[i].index, cells[i].length, start, finish);
        if (line.Parts.Length == 0)
        {
            // Give each glyph its own beat, while keeping the three overlapping fades.
            double duration = Math.Clamp((until - line.At) * .75, 0, 6000);
            double beat = duration / cells.Count;
            double slot = duration / (cells.Count + Overlap - 1);
            var fades = new Cue[cells.Count];
            for (int i = 0; i < cells.Count; i++)
            {
                bool last = i == cells.Count - 1;
                Set(i, line.At + i * beat, line.At + (last ? duration : (i + 1) * beat));
                fades[i] = cues[i] with { Start = line.At + i * slot,
                    Finish = line.At + (last ? duration : (i + Overlap) * slot) };
            }
            AddAccents(cues, fades);
            return fades;
        }
        int cursor = 0;
        foreach (var part in line.Parts)
        {
            // A prefix outside the timed words (e.g. a credit) is already readable.
            while (cursor < cells.Count && cells[cursor].index < part.Index)
            {
                Set(cursor, line.At, line.At);
                cursor++;
            }
            int first = cursor;
            while (cursor < cells.Count && cells[cursor].index < part.Index + part.Length) cursor++;
            if (first == cursor) continue;
            double limit = Math.Min(until, (double)part.At + Math.Max(1, part.Duration));
            double slot = Math.Max(0, limit - part.At) / (cursor - first);
            for (int i = first; i < cursor; i++)
                Set(i, part.At + (i - first) * slot, part.At + (i - first + 1) * slot);
        }
        while (cursor < cells.Count)
        {
            Set(cursor, line.At, line.At);
            cursor++;
        }
        // Use only the immediate neighbours' original timings. Never propagate
        // overlap down the line, into a rest, or across a change of sentence.
        var blended = new Cue[cues.Length];
        for (int i = 0; i < cues.Length; i++)
        {
            var cue = cues[i];
            double start = cue.Start, finish = cue.Finish;
            double reach = Math.Min(420, (finish - start) * 1.25);
            if (i > 0 && Adjacent(cues[i - 1], cue))
                start = Math.Max(cues[i - 1].Start, start - reach);
            if (i + 1 < cues.Length && Adjacent(cue, cues[i + 1]))
                finish = Math.Min(cues[i + 1].Finish, finish + reach);
            blended[i] = cue with { Start = start, Finish = finish };
        }
        AddAccents(cues, blended);
        return blended;
    }
    static void AddAccents(Cue[] sung, Cue[] result)
    {
        // Clip overlapping word stamps so only one glyph can leave the baseline.
        double next = double.PositiveInfinity;
        for (int i = sung.Length - 1; i >= 0; i--)
        {
            if (sung[i].Finish <= sung[i].Start) continue;
            result[i] = result[i] with { LiftStart = sung[i].Start, LiftEnd = Math.Min(next, sung[i].Finish) };
            next = Math.Min(next, sung[i].Start);
        }
        double Peak(int i) => (sung[i].Start + sung[i].Finish) * .5;
        for (int first = 0; first < sung.Length;)
        {
            int last = first;
            while (last + 1 < sung.Length && Adjacent(sung[last], sung[last + 1]) &&
                   Peak(last + 1) > Peak(last) && result[last + 1].Start <= result[last].Finish) last++;
            double start = sung[first].Start, end = sung[last].Finish;
            for (int i = first; i <= last; i++)
            {
                var light = new Glow(i - 2 >= first ? Peak(i - 2) : start, i > first ? Peak(i - 1) : start,
                    Peak(i), i < last ? Peak(i + 1) : end, i + 2 <= last ? Peak(i + 2) : end,
                    i + 3 <= last ? Peak(i + 3) : end);
                result[i] = result[i] with { Light = light };
            }
            first = last + 1;
        }
    }
    static bool Adjacent(Cue a, Cue b) => a.Start < a.Finish && b.Start < b.Finish &&
        b.Start >= a.Start && b.Finish >= a.Finish && b.Start - a.Finish <= 95;

    public static double Next(Cue[] cues, double time, double rate)
    {
        double delay = double.PositiveInfinity;
        if (rate <= 0) return delay;
        foreach (var cue in cues)
        {
            if (time >= cue.Finish) continue;
            if (time < cue.Start) delay = Math.Min(delay, (cue.Start - time) / rate);
            else delay = Math.Min(delay, Math.Min(FrameMs, (cue.Finish - time) / rate));
        }
        return delay;
    }
}

// Pack glyphs with gutters before blurring so the adjacent characters don't
// leak into one another. The focus levels and halo are baked at layout time.
sealed class MistStrip
{
    // Blend premultiplied pixels rather than stacking translucent images.
    // Each character keeps the same bitmap and destination, including its last frame.
    sealed class Cell
    {
        public readonly double X;
        public readonly Rect Bounds;
        public readonly BitmapSource Halo;
        readonly byte[] clear, middle, soft;
        readonly WriteableBitmap bitmap;
        readonly int stride;
        readonly double travel;
        int previous = -1, previousShift = -1;

        public Cell(double x, Rect bounds, Int32Rect source, double lift, BitmapSource full, BitmapSource mid,
                    BitmapSource blurred, BitmapSource halo)
        {
            X = x;
            Bounds = bounds;
            Halo = new CroppedBitmap(halo, source);
            Halo.Freeze();
            stride = source.Width * 4;
            travel = lift * full.DpiY / 96;
            bitmap = new WriteableBitmap(source.Width, source.Height, full.DpiX, full.DpiY, PixelFormats.Pbgra32, null);
            byte[] Read(BitmapSource image)
            {
                var pixels = new byte[stride * source.Height];
                image.CopyPixels(source, pixels, stride, 0);
                return pixels;
            }
            clear = Read(full);
            middle = Read(mid);
            soft = Read(blurred);
        }

        public BitmapSource At(double u, double lift, byte[] pixels)
        {
            int step = (int)Math.Round(u * 1024);
            int shift = (int)Math.Round(travel * lift * 256);
            if (step == previous && shift == previousShift) return bitmap;
            previous = step;
            previousShift = shift;
            // Match both endpoint opacity and position before the timer stops.
            double t = step / 1024d;
            int rows = shift >> 8, fraction = shift & 255;
            var first = t < .5 ? soft : middle;
            var second = t < .5 ? middle : clear;
            double mix = t < .5 ? t * 2 : t * 2 - 1;
            int opacity = (int)Math.Round((.34 + .66 * t) * 256);
            int b = (int)Math.Round(opacity * mix), a = opacity - b;
            int offset = Math.Min(rows * stride, first.Length);
            int length = first.Length - offset;
            for (int i = 0; i < length; i++)
                pixels[i] = (byte)((first[i + offset] * a + second[i + offset] * b + 128) >> 8);
            Array.Clear(pixels, length, offset);
            // Sample the row below for fractional upward travel, top to bottom.
            if (fraction != 0)
                for (int i = 0; i < first.Length - stride; i++)
                    pixels[i] = (byte)((pixels[i] * (256 - fraction) + pixels[i + stride] * fraction + 128) >> 8);
            bitmap.WritePixels(new Int32Rect(0, 0, bitmap.PixelWidth, bitmap.PixelHeight), pixels, stride, 0);
            return bitmap;
        }
    }
    readonly Cell[] cells;
    readonly BitmapSource wave;
    readonly byte[] scratch;
    readonly double size, inset;
    public double LiftHeight => size * .10;
    public Rect Ink { get; }
    public MistStrip(string value, FormattedText text, Func<string, FormattedText> format, Cue[] cues,
                     double em, double pixelsPerDip, SolidColorBrush tint, Action<DrawingContext, Geometry> draw)
    {
        size = em;
        inset = Math.Ceiling(em * .19 + 3);
        double radius = Math.Clamp(em * .112, 1.8, 8);
        double width = text.WidthIncludingTrailingWhitespace + cues.Length * (2 * inset + 3);
        double scale = Math.Min(pixelsPerDip, 8190 / Math.Max(width, 1));
        int height = Math.Max(1, (int)Math.Ceiling((text.Height + 2 * inset) * scale));
        var cuts = new (int left, int width, double x, Rect bounds)[cues.Length];
        var shapes = new GeometryGroup { FillRule = FillRule.Nonzero };
        var ink = Rect.Empty;
        int column = 0;
        for (int i = 0; i < cues.Length; i++)
        {
            var cue = cues[i];
            var glyph = format(value.Substring(cue.Index, cue.Length));
            var bounds = text.BuildHighlightGeometry(new Point(), cue.Index, cue.Length)?.Bounds ?? Rect.Empty;
            double x = bounds.IsEmpty ? 0 : bounds.Left;
            double y = text.Baseline - glyph.Baseline;
            var shape = glyph.BuildGeometry(new Point(column / scale + inset, inset + y));
            var b = shape.Bounds;
            var local = b;
            if (!local.IsEmpty) local.Offset(-column / scale, 0);
            if (!b.IsEmpty)
            {
                b.Offset(x - column / scale - inset, -inset);
                ink.Union(b);
            }
            shapes.Children.Add(shape);
            int cw = Math.Max(1, (int)Math.Ceiling((glyph.WidthIncludingTrailingWhitespace + inset * 2) * scale));
            cuts[i] = (column, cw, x, local);
            column += cw;
        }
        Ink = ink;
        shapes.Freeze();
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen()) draw(dc, shapes);
        BitmapSource Raster(double blur)
        {
            visual.Effect = blur == 0 ? null : new BlurEffect { Radius = blur, KernelType = KernelType.Gaussian };
            var image = new RenderTargetBitmap(column, height, scale * 96, scale * 96, PixelFormats.Pbgra32);
            image.Render(visual);
            image.Freeze();
            return image;
        }
        var clear = Raster(0);
        var middle = Raster(radius * .53);
        var soft = Raster(radius);
        // Light is paler than the lettering. Leave the original foreground untouched.
        static byte Pale(byte channel) => (byte)Math.Round(.70 * channel + .30 * 255);
        var color = tint.Color;
        var light = new SolidColorBrush(Color.FromRgb(Pale(color.R), Pale(color.G), Pale(color.B)));
        using (var dc = visual.RenderOpen())
            dc.DrawGeometry(light, new Pen(light, em * .075) { LineJoin = PenLineJoin.Round }, shapes);
        var halo = Raster(em * .19);
        wave = WaveStamp(light.Color);
        scratch = new byte[cuts.Max(c => c.width) * height * 4];
        cells = new Cell[cues.Length];
        for (int i = 0; i < cuts.Length; i++)
        {
            var cut = cuts[i];
            cells[i] = new(cut.x, cut.bounds, new Int32Rect(cut.left, 0, cut.width, height),
                LiftHeight, clear, middle, soft, halo);
        }
    }

    // Scale a single feathered texture for every pulse, regardless of font size.
    static BitmapSource? lastStamp;
    static Color lastColor;
    static BitmapSource WaveStamp(Color color)
    {
        if (lastStamp != null && color == lastColor) return lastStamp;
        const int side = 96;
        var pixels = new byte[side * side * 4];
        for (int y = 0; y < side; y++)
        for (int x = 0; x < side; x++)
        {
            double dx = (2 * x + 1d) / side - 1, dy = (2 * y + 1d) / side - 1;
            double r = Math.Sqrt(dx * dx + dy * dy);
            double t = Math.Max(0, 1 - Math.Abs(r - .64) / .36);
            double alpha = t * t * (3 - 2 * t);
            int i = (y * side + x) * 4;
            pixels[i] = (byte)Math.Round(color.B * alpha);
            pixels[i + 1] = (byte)Math.Round(color.G * alpha);
            pixels[i + 2] = (byte)Math.Round(color.R * alpha);
            pixels[i + 3] = (byte)Math.Round(255 * alpha);
        }
        var stamp = BitmapSource.Create(side, side, 96, 96, PixelFormats.Pbgra32, null, pixels, side * 4);
        stamp.Freeze();
        lastColor = color;
        return lastStamp = stamp;
    }

    // Integrate each glyph's actual advance, including intervening spaces.
    // The blur front stays aligned when mixed-width lyrics scroll.
    public double FocusEdge(Cue[] cues, double ms)
    {
        double edge = Ink.Left, previous = Ink.Left;
        for (int i = 0; i < cells.Length; i++)
        {
            double right = i + 1 < cells.Length ? Math.Clamp(cells[i + 1].X, previous, Ink.Right) : Ink.Right;
            edge += (right - previous) * cues[i].Progress(ms);
            previous = right;
        }
        return edge;
    }

    public void Paint(DrawingContext dc, Cue[] cues, double ms, double x, double top, double zoom, double dpi)
    {
        double Snap(double value) => Math.Round(value * dpi) / dpi;
        double baseline = Snap(top - inset * zoom);
        // Draw all the light first so an expanding wave can't wash out adjacent strokes.
        // The trailing halo lingers after focus settles. Keep the outward wave subtle.
        if (double.IsFinite(ms))
            for (int i = 0; i < cells.Length; i++)
            {
                double strength = cues[i].Light.Strength(ms);
                if (strength <= 0) continue;
                var cell = cells[i];
                var b = cell.Bounds;
                if (b.IsEmpty) continue;
                double u = cues[i].Progress(ms);
                double left = Snap(x + (cell.X - inset) * zoom);
                double y = baseline - LiftHeight * cues[i].Lift(ms) * zoom;
                dc.PushOpacity(.68 * strength);
                dc.DrawImage(cell.Halo, new Rect(left, y, cell.Halo.Width * zoom, cell.Halo.Height * zoom));
                dc.Pop();

                if (u <= 0 || u >= 1) continue;
                var center = new Point(left + (b.Left + b.Width / 2) * zoom, y + (b.Top + b.Height / 2) * zoom);
                double radius = size * zoom * (.51 + .65 * u);
                double weight = Math.Clamp((b.Width + b.Height) / (size * 1.6), .15, 1);
                dc.PushOpacity(.09 * 4 * u * (1 - u) * strength * weight);
                dc.DrawImage(wave, new Rect(center.X - radius, center.Y - radius, 2 * radius, 2 * radius));
                dc.Pop();
            }
        for (int i = 0; i < cells.Length; i++)
        {
            var cell = cells[i];
            var image = cell.At(cues[i].Progress(ms), cues[i].Lift(ms), scratch);
            var rect = new Rect(Snap(x + (cell.X - inset) * zoom), baseline, image.Width * zoom, image.Height * zoom);
            dc.DrawImage(image, rect);
        }
    }
}
