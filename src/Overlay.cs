using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Globalization;
using Screen = System.Windows.Forms.Screen;

namespace Luma;

sealed class Overlay : Window
{
    [DllImport("user32.dll")] static extern int GetWindowLongW(nint h, int i);
    [DllImport("user32.dll")] static extern int SetWindowLongW(nint h, int i, int value);
    [DllImport("user32.dll")] static extern bool SetWindowPos(nint h, nint after, int x, int y, int w, int height, uint flags);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out System.Drawing.Point point);
    [DllImport("user32.dll")] static extern bool GetWindowRect(nint h, out Box box);
    [StructLayout(LayoutKind.Sequential)] struct Box { public int L, T, R, B; }
    const int Transparent = 0x20, Tool = 0x80, NoActivate = 0x08000000;
    readonly Preferences p;
    readonly Subtitle canvas;
    readonly Backdrop backdrop;
#if DEBUG
    internal nint BackdropHandle => backdrop.VisibleHandle;
    internal bool BackdropColorAdjusted => backdrop.ColorAdjusted;
    internal bool BackdropMixed => backdrop.UsingMix;
#endif
    readonly Action changed;
    nint hwnd;
    int drag;
    int biasX, biasY, grabX, grabY;
    Box start;
    System.Drawing.Point mouse;
    double scale => VisualTreeHelper.GetDpi(this).DpiScaleX;
    public bool Editing { get; private set; }
    public bool PassThrough => (GetWindowLongW(hwnd, -20) & Transparent) != 0;
    bool shown;
    public Overlay(Preferences settings, Action save)
    {
        p = settings; changed = save;
        Title = "Luma · 桌面歌词";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true; Background = Brushes.Transparent;
        ShowInTaskbar = false; ShowActivated = false; Topmost = true; Focusable = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Content = canvas = new Subtitle(p);
        Opacity = 0;
        Width = p.Width; Height = HeightForText();
        hwnd = new WindowInteropHelper(this).EnsureHandle();
        backdrop = new Backdrop(hwnd);
        canvas.FogChanged = frame =>
        {
            if (IsVisible) backdrop.Render(frame, p, scale, Opacity * Backdrop.Coverage(p.Opacity));
        };
        LocationChanged += (_, _) => backdrop.Move();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) canvas.InvalidateVisual();
            else backdrop.Hide();
        };
        Closed += (_, _) => backdrop.Dispose();
        SetEdit(false);
        Place(false);
        MouseEnter += (_, _) => Hover(true);
        MouseLeave += (_, _) => Hover(false);
        MouseLeftButtonDown += (_, e) =>
        {
            if (!Editing) return;
            GetWindowRect(hwnd, out start); GetCursorPos(out mouse);
            drag = Zone(e.GetPosition(this).X);
            grabX = drag == 1 ? (int)Math.Round(canvas.EffectiveX * scale) : biasX;
            grabY = drag == 1 ? (int)Math.Round(canvas.EffectiveY * scale) : biasY;
            CaptureMouse(); e.Handled = true;
        };
        MouseLeftButtonUp += (_, _) => EndDrag();
        LostMouseCapture += (_, _) => drag = 0;
        MouseMove += (_, e) =>
        {
            if (!Editing) return;
            if (drag == 0) { Cursor = Zone(e.GetPosition(this).X) == 1 ? Cursors.SizeAll : Cursors.SizeWE; return; }
            if (e.LeftButton != MouseButtonState.Pressed) { EndDrag(); return; }
            GetCursorPos(out var pt);
            int dx = pt.X - mouse.X, dy = pt.Y - mouse.Y;
            int left = start.L, top = start.T;
            int min = (int)(240 * scale);
            if (drag == 1)
            {
                var area = Screen.FromPoint(pt).WorkingArea;
                Position(area, start.L + grabX + dx, start.T + grabY + dy,
                    start.R - start.L, start.B - start.T);
                Remember(); changed();
                return;
            }
            else
            {
                var work = Screen.FromHandle(hwnd).WorkingArea;
                if (drag == 2) left = Math.Clamp(start.L + dx, Math.Min(work.Left, start.R - min), start.R - min);
                int right = drag == 3 ? Math.Clamp(start.R + dx, left + min, Math.Max(left + min, work.Right)) : start.R;
                Width = p.Width = (right - left) / scale;
                biasX = (int)Math.Round(grabX * (right - left) / (double)(start.R - start.L));
                canvas.SetBias(biasX / scale, biasY / scale);
            }
            Move(left, top);
            Remember(); changed();
        };
        MouseWheel += (_, e) =>
        {
            if (!Editing) return;
            p.Size = Math.Clamp(p.Size + 2 * Math.Sign(e.Delta), 16, 80);
            RefreshStyle(); changed(); e.Handled = true;
        };
    }
    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == OpacityProperty && backdrop != null)
            backdrop.SetOpacity(Opacity * Backdrop.Coverage(p.Opacity));
    }
    int Zone(double x) => x < 16 ? 2 : x > ActualWidth - 16 ? 3 : 1;
    double HeightForText() => Math.Ceiling(p.Size * (p.Next ? 2.35 : 1.55) + 28);
    void Hover(bool value) { canvas.Hover = Editing && value; canvas.InvalidateVisual(); }
    void EndDrag()
    {
        if (drag == 0) return;
        drag = 0; ReleaseMouseCapture(); Remember(); Place(false); changed();
    }
    // Settings store the virtual centered frame. Its transparent margins can extend
    // past a monitor even though the actual HWND and both grips stay reachable.
    void Remember()
    {
        GetWindowRect(hwnd, out var b);
        p.X = b.L + biasX; p.Y = b.T + biasY;
        p.AnchorX = p.X + (b.R - b.L) / 2;
        p.AnchorY = p.Y + (b.B - b.T) / 2;
    }
    void Move(int x, int y) => SetWindowPos(hwnd, 0, x, y, 0, 0, 0x15);
    internal static (int x, int y, int dx, int dy) Fit(System.Drawing.Rectangle area, int left, int top, int w, int h)
    {
        int x = Math.Clamp(left, area.Left, Math.Max(area.Left, area.Right - w));
        int y = Math.Clamp(top, area.Top, Math.Max(area.Top, area.Bottom - h));
        return (x, y, Math.Clamp(left - x, -w / 2, (w - 1) / 2), Math.Clamp(top - y, -h / 2, (h - 1) / 2));
    }
    void Position(System.Drawing.Rectangle area, int left, int top, int w, int h)
    {
        var pos = Fit(area, left, top, w, h);
        Move(pos.x, pos.y);
        biasX = pos.dx; biasY = pos.dy;
        canvas.SetBias(biasX / scale, biasY / scale);
    }
    public void Place(bool reset)
    {
        if (reset) { p.X = p.Y = p.AnchorX = p.AnchorY = null; p.Width = 880; }
        var screen = p.X is int x && p.Y is int y ?
            Screen.AllScreens.FirstOrDefault(s => s.WorkingArea.Contains(
                p.AnchorX ?? x + (int)(p.Width * scale / 2), p.AnchorY ?? y + (int)(HeightForText() * scale / 2))) : null;
        var area = (screen ?? Screen.PrimaryScreen!).WorkingArea;
        if (Screen.FromHandle(hwnd).DeviceName != (screen ?? Screen.PrimaryScreen!).DeviceName)
            Move(area.Left + 20, area.Top + 20);
        var dpi = scale;
        Width = Math.Min(p.Width, area.Width / dpi);
        Height = HeightForText();
        int w = (int)Math.Ceiling(Width * dpi), h = (int)Math.Ceiling(Height * dpi);
        int left = screen == null ? area.Left + (area.Width - w) / 2 : p.AnchorX - w / 2 ?? p.X!.Value;
        int top = screen == null ? area.Bottom - h - (int)(80 * dpi) : p.AnchorY - h / 2 ?? p.Y!.Value;
        Position(area, left, top, w, h);
        if (reset) changed();
    }
    public void RefreshStyle()
    {
        Height = HeightForText(); canvas.Clear();
        if (drag == 0) Place(false);
    }
    public void SetEdit(bool edit)
    {
        Editing = edit;
        if (!edit) { EndDrag(); ReleaseMouseCapture(); }
        int style = GetWindowLongW(hwnd, -20) | Tool | NoActivate;
        SetWindowLongW(hwnd, -20, edit ? style & ~Transparent : style | Transparent);
        canvas.Edit = edit;
        Hover(edit && IsMouseOver);
    }
    public double Display(Line? current, Line? next, double ms, double until, bool visible, double rate, bool timed, bool timedPreview)
    {
        visible &= p.Enabled;
        if (visible != shown)
        {
            shown = visible;
            if (visible && !IsVisible) Show();
            var fade = new DoubleAnimation(visible ? 1 : 0, TimeSpan.FromMilliseconds(p.Animate ? 200 : 0));
            fade.Completed += (_, _) => { if (!shown) Hide(); };
            BeginAnimation(OpacityProperty, fade);
        }
        return visible ? canvas.Frame(current, next, ms, until, rate, timed, timedPreview) : double.PositiveInfinity;
    }
}

sealed class Subtitle(Preferences p) : FrameworkElement
{
    internal Action<FogFrame>? FogChanged;
    FogFrame fog;
#if DEBUG
    internal FogFrame RenderedFog => fog;
#endif
    double biasX, biasY;
    internal double EffectiveX { get; private set; }
    internal double EffectiveY { get; private set; }
    public void SetBias(double x, double y)
    {
        if (biasX == x && biasY == y) return;
        biasX = x; biasY = y; InvalidateVisual();
    }
    public bool Edit, Hover;
    Line? current, next, old;
    double time, end;
    double transition;
    bool advancing;
    readonly Dictionary<(Line, double, double), Layout> cache = new();
    record Layout(BitmapSource? Full, BitmapSource? Dim, Rect[] Words, double Width, double Height, Rect Ink,
        MistStrip? Strip = null, Cue[]? Cues = null);
    Cue[] cues = [];
    Layout? leaving;
    bool mist, mistNext;
#if DEBUG
    internal MistStrip? RenderedStrip(Line line) => cache.GetValueOrDefault((line, p.Size, ActualWidth - 44))?.Strip;
#endif
    const double Pad = 6;
    bool scrolling, transitioning;
    double lastEdge = -1;
    public void Clear() { cache.Clear(); leaving = null; InvalidateVisual(); }
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        Clear();
    }

    // Return the next useful wakeup in real milliseconds. The playback clock
    // runs independently of paint frequency, including through instrumental breaks.
    public double Frame(Line? line, Line? after, double ms, double until, double rate, bool timed = true, bool timedPreview = true)
    {
        bool changed = current != line;
        bool useMist = timed && p.Words && p.Mist && line is { Text.Length: > 0 and <= 512 };
        bool softNext = timedPreview && p.Next && p.Words && p.Mist && after is { Text.Length: > 0 and <= 512 };
        bool retime = useMist != mist || (useMist && until != end) || softNext != mistNext;
        if (changed)
        {
            advancing = line != null && line == next && current != null;
            old = advancing ? current : null;
            leaving = old == null ? null : cache.GetValueOrDefault((old, p.Size, ActualWidth - 44));
            transition = PlayClock.Milliseconds;
            current = line;
            lastEdge = -1;
        }
        if (changed || retime)
        {
            mist = useMist;
            mistNext = softNext;
            cues = mist ? Reveal.Sequence(line!, until) : [];
            // Keep the preview's exact atlas when it becomes the current line.
            // Only the cue timings need the newly available next timestamp.
            var promoted = mist ? cache.GetValueOrDefault((line!, p.Size, ActualWidth - 44)) : null;
            cache.Clear();
            if (promoted?.Strip != null)
                cache[(line!, p.Size, ActualWidth - 44)] = promoted with { Cues = cues };
        }
        double age = PlayClock.Milliseconds - transition;
        bool motion = p.Animate && age < 300;
        if (!motion) leaving = null;
        bool redraw = changed || retime || next != after || motion || transitioning;
        transitioning = motion;
        double delay = double.PositiveInfinity;
        if (line != null && rate > 0)
        {
            if (after != null) delay = (until - ms) / rate;
            if (changed) delay = Math.Min(delay, Reveal.FrameMs);
            if (scrolling)
            {
                double duration = Math.Max(1, until - line.At);
                if (ms < line.At + duration * .92)
                    delay = Math.Min(delay, Math.Max(Reveal.FrameMs, (line.At + duration * .08 - ms) / rate));
                redraw |= time != ms || end != until;
            }
        }
        if (cues.Length > 0)
        {
            delay = Math.Min(delay, Reveal.Next(cues, ms, rate));
            if (time != ms && !redraw)
            {
                foreach (var cue in cues)
                    if (cue.Progress(time) != cue.Progress(ms) || ms >= cue.BeatStart && ms < cue.BeatEnd ||
                        time >= cue.BeatStart && time < cue.BeatEnd) { redraw = true; break; }
            }
        }
        next = after; time = ms; end = until;
        if (cues.Length == 0 && line != null && p.Words && line.Parts.Length > 0)
        {
            if (cache.TryGetValue((line, p.Size, ActualWidth - 44), out var layout))
            {
                var edge = ProgressEdge(line, layout, out var wait);
                redraw |= lastEdge != edge;
                lastEdge = edge;
                if (rate > 0) delay = Math.Min(delay, wait == 0 ? Reveal.FrameMs : wait / rate);
            }
            else if (rate > 0) delay = Math.Min(delay, Reveal.FrameMs);
        }
        if (redraw) InvalidateVisual();
        return motion ? Math.Min(delay, Reveal.FrameMs) : delay;
    }
    double ProgressEdge(Line line, Layout layout, out double wait)
    {
        wait = double.PositiveInfinity;
        double right = 0;
        for (int i = 0; i < line.Parts.Length; i++)
        {
            var part = line.Parts[i];
            if (time < part.At) { wait = part.At - time; break; }
            var box = layout.Words[i];
            if (box.IsEmpty) continue;
            double a = Math.Clamp((time - part.At) / Math.Max(1, part.Duration), 0, 1);
            right = box.Left + box.Width * a;
            if (a < 1) { wait = 0; break; }
        }
        return Math.Round(right);
    }
    Layout MeasureLine(Line line, double size, double available)
    {
        var key = (line, size, available);
        if (cache.TryGetValue(key, out var found)) return found;
        if (cache.Count >= 6) cache.Clear();
        var dpi = VisualTreeHelper.GetDpi(this);
        var face = new Typeface(new FontFamily(p.Font), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        FormattedText Format(double em) => new(line.Text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, em,
            Brushes.White, dpi.PixelsPerDip);
        var f = Format(size);
        if (f.Width > available) { size *= Math.Max(.68, available / f.Width); f = Format(size); }
        var tint = new SolidColorBrush((Color)ColorConverter.ConvertFromString(p.Tint));
        void DrawShape(DrawingContext dc, Geometry glyphs, bool dim)
        {
            if (p.Shadow)
            {
                dc.PushTransform(new TranslateTransform(0, 1.6));
                dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(90, 0, 0, 0)),
                    new Pen(new SolidColorBrush(Color.FromArgb(42, 0, 0, 0)), 4) { LineJoin = PenLineJoin.Round }, glyphs);
                dc.Pop();
            }
            if (p.Outline) dc.DrawGeometry(null, new Pen(new SolidColorBrush(Color.FromArgb(202, 13, 13, 23)),
                Math.Max(1.5, size * .075)) { LineJoin = PenLineJoin.Round }, glyphs);
            if (dim) dc.PushOpacity(.54);
            dc.DrawGeometry(tint, null, glyphs);
            if (dim) dc.Pop();
        }
        var glyphCues = line == current ? cues : line == next && mistNext ? Reveal.Sequence(line, line.At + 6000d) : [];
        if (key.size == p.Size && glyphCues.Length > 0)
        {
            var strip = new MistStrip(line.Text, f, value => new FormattedText(value, CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight, face, size, Brushes.White, dpi.PixelsPerDip), glyphCues, size, dpi.DpiScaleX,
                tint, (dc, shape) => DrawShape(dc, shape, false));
            if (!strip.Ink.IsEmpty)
                return cache[key] = new(null, null, [], f.Width, f.Height, strip.Ink, strip, glyphCues);
        }
        bool highlight = p.Words && key.size == p.Size && line.Parts.Length != 0;
        var shape = f.BuildGeometry(new Point(Pad, Pad)); shape.Freeze();
        var bounds = highlight ? line.Parts.Select(part => f.BuildHighlightGeometry(new Point(0, 0), part.Index, part.Length)?.Bounds ?? Rect.Empty).ToArray() : [];
        var ink = shape.Bounds;
        if (ink.IsEmpty) ink = new Rect(Pad, Pad, f.Width, f.Height);
        ink.Offset(-Pad, -Pad);
        double raster = Math.Min(dpi.DpiScaleX, 8192 / (f.Width + 2 * Pad));
        BitmapSource Bake(bool dim)
        {
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen()) DrawShape(dc, shape, dim);
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling((f.Width + 2 * Pad) * raster),
                Math.Max(1, (int)Math.Ceiling((f.Height + 2 * Pad) * raster)), 96 * raster, 96 * raster, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            bitmap.Freeze();
            return bitmap;
        }
        return cache[key] = new(Bake(false), highlight ? Bake(true) : null, bounds, f.Width, f.Height, ink);
    }
    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var w = ActualWidth; var h = ActualHeight;
        fog = default;
        if (w < 48 || h < 16) { FogChanged?.Invoke(default); return; }
        if (Edit)
        {
            var edge = new SolidColorBrush(Color.FromArgb(Hover ? (byte)220 : (byte)95, 196, 186, 255));
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(Hover ? (byte)60 : (byte)22, 22, 20, 44)),
                new Pen(edge, 1.3), new Rect(1, 1, w - 2, h - 2), 14, 14);
            foreach (var x in new[] { biasX < 0 ? 1.5 : 6, w - (biasX > 0 ? 4.5 : 9) })
                dc.DrawRoundedRectangle(edge, null, new Rect(x, h / 2 - 11, 3, 22), 2, 2);
        }
        if (current == null) { FogChanged?.Invoke(default); return; }
        double a = p.Animate ? 1 - Math.Pow(1 - Math.Clamp((PlayClock.Milliseconds - transition) / 300d, 0, 1), 3) : 1;
        var main = MeasureLine(current, p.Size, w - 44);
        var preview = p.Next && next != null ? MeasureLine(next, mistNext ? p.Size : p.Size * .64, w - 44) : null;
        double previewScale = preview?.Strip == null ? 1 : .64;
        scrolling = main.Width > w - 44;
        double gap = p.Size * 1.18;
        double margin = p.SingleLift ? 0 : main.Strip?.VerticalMargin ?? 0;
        double top = main.Ink.Top - main.Height / 2 - (p.SingleLift ? main.Strip?.LiftHeight ?? 0 : margin);
        double bottom = preview == null ? main.Ink.Bottom - main.Height / 2 + margin :
            gap + (preview.Ink.Bottom - preview.Height / 2) * previewScale;
        double y = Math.Clamp(h / 2 - (p.Next ? p.Size * .5 : 0) + biasY, 5 - top, Math.Max(5 - top, h - 5 - bottom));
        EffectiveY = y - h / 2 + (p.Next ? p.Size * .5 : 0);
        EffectiveX = scrolling ? biasX : Align(w, biasX, main.Width, main.Ink) - (w - main.Width) / 2;
        dc.PushClip(new RectangleGeometry(new Rect(1, 1, w - 2, h - 2)));
        if (p.Opacity != 100) dc.PushOpacity(p.Opacity / 100d);
        bool softRise = advancing && p.Next && main.Strip != null;
        if (old != null && a < 1)
        {
            var exit = softRise ? (1 - a) * (1 - a) : 1 - a;
            Paint(dc, old, leaving ?? MeasureLine(old, p.Size, w - 44),
                y - a * (softRise ? gap : p.Size * .55), 1 - a * .12, exit, false);
        }
        double lift = advancing && p.Next ? gap : p.Size * .2;
        double fromOpacity = main.Strip == null ? .55 : 1;
        Paint(dc, current, main, y + lift * (1 - a), advancing && p.Next ? .64 + .36 * a : 1,
            advancing && p.Next ? fromOpacity + (1 - fromOpacity) * a : a, true);
        if (preview != null) Paint(dc, next!, preview, y + gap + (1 - a) * (softRise ? gap : 10), previewScale,
            preview.Strip == null ? .55 * a : softRise ? a * a : a, false, true);
        if (p.Opacity != 100) dc.Pop();
        dc.Pop();
        FogChanged?.Invoke(fog);
    }
    internal static double Align(double width, double bias, double advance, Rect ink, double zoom = 1)
    {
        double min = 5 - ink.Left * zoom;
        return Math.Clamp((width - advance * zoom) / 2 + bias, min, Math.Max(min, width - 5 - ink.Right * zoom));
    }
    void Paint(DrawingContext dc, Line line, Layout l, double y, double zoom, double opacity, bool main, bool waiting = false)
    {
        if (opacity <= 0 || line.Text.Length == 0) return;
        double x = Align(ActualWidth, biasX, l.Width, l.Ink, zoom);
        double available = ActualWidth - 44;
        if (l.Width * zoom > available)
        {
            double progress = (time - line.At) / Math.Max(1, end - line.At);
            x = 22 - (l.Width * zoom - available) * (main ? Math.Clamp((progress - .08) / .84, 0, 1) : 0);
        }
        if (p.Backdrop && FogChanged != null)
        {
            var bounds = new Rect(x + l.Ink.Left * zoom, y + (l.Ink.Top - l.Height / 2) * zoom,
                l.Ink.Width * zoom, l.Ink.Height * zoom);
            bounds.Intersect(new Rect(0, 0, ActualWidth, ActualHeight));
            if (!bounds.IsEmpty)
            {
                double em = p.Size * zoom;
                double padX = Backdrop.PadX * em, padY = Backdrop.PadY * em;
                var ink = bounds;
                bounds.Inflate(padX, padY);
                if (waiting) fog = fog with { Preview = new(bounds, opacity * .98, em) };
                else if (!main) fog = fog with { Leaving = new(bounds, opacity, em) };
                else
                {
                    var area = new FogArea(bounds, opacity, em);
                    fog = fog with { Current = area };
                    if (l.Strip is { } stripForFog && l.Cues is { Length: > 0 } active)
                    {
                        // Keep both lines readable, then extend the stronger blur with the vocals.
                        double edge = x + stripForFog.FocusEdge(active, time) * zoom;
                        var width = Math.Clamp(edge - ink.Left, 0, ink.Width);
                        var focus = ink;
                        focus.Width = width;
                        focus.Inflate(padX + Backdrop.FocusX * em, padY + Backdrop.FocusY * em);
                        fog = fog with { Current = new(bounds, opacity * .90, em),
                            Focus = new(focus, opacity * Math.Min(1, width / (.85 * em)), em) };
                    }
                }
            }
        }
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (l.Strip is {} strip)
        {
            if (opacity < 1) dc.PushOpacity(opacity);
            strip.Paint(dc, l.Cues!, waiting ? double.NegativeInfinity : main ? time : double.PositiveInfinity,
                x, y - l.Height * zoom / 2, zoom, dpi, scrolling ? double.PositiveInfinity : ActualWidth, p.SingleLift);
            if (opacity < 1) dc.Pop();
            return;
        }
        double Snap(double v) => Math.Round(v * dpi) / dpi;
        var rect = new Rect(Snap(x - Pad * zoom), Snap(y - (l.Height / 2 + Pad) * zoom), l.Full!.Width * zoom, l.Full.Height * zoom);
        if (opacity < 1) dc.PushOpacity(opacity);
        if (main && l.Dim != null)
        {
            double edge = Snap(x + ProgressEdge(line, l, out _) * zoom);
            if (edge <= rect.Left) dc.DrawImage(l.Dim, rect);
            else if (edge >= rect.Right) dc.DrawImage(l.Full, rect);
            else
            {
                dc.PushClip(new RectangleGeometry(new Rect(rect.Left, rect.Top, edge - rect.Left, rect.Height)));
                dc.DrawImage(l.Full, rect); dc.Pop();
                dc.PushClip(new RectangleGeometry(new Rect(edge, rect.Top, rect.Right - edge, rect.Height)));
                dc.DrawImage(l.Dim, rect); dc.Pop();
            }
        }
        else dc.DrawImage(l.Full, rect);
        if (opacity < 1) dc.Pop();
    }
}
