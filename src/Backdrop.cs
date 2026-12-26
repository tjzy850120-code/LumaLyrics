using System.Numerics;
using System.Runtime.InteropServices;
using Windows.Graphics.Effects;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;
using WinRT;
using WColor = Windows.UI.Color;

namespace Luma;

// All geometry is in overlay DIPs. Only the small opacity mask contains these
// rectangles. Desktop pixels stay in the compositor and never enter the app.
readonly record struct FogArea(Rect Bounds, double Alpha, double Em);
readonly record struct FogFrame(FogArea Current, FogArea Preview, FogArea Leaving, FogArea Focus);

sealed class Backdrop : IDisposable
{
    // Distances in em. Leave room for the full feather even against a window edge.
    internal const double PadX = 1.85, PadY = 1.32, FocusX = .34, FocusY = .25;
    // Outer detail softening, intermediate diffusion, then the broad central blur.
    // Overlapping feathers crossfade the three radii before the desktop becomes sharp.
    internal readonly record struct Band(double Radius, double Padding, double Feather)
    {
        public Rect Bounds(FogArea area)
        {
            var b = area.Bounds;
            b.Inflate((Padding - 1) * PadX * area.Em, (Padding - 1) * PadY * area.Em);
            return b;
        }
    }
    internal static readonly Band[] Bands = [new(.065, 1, .75), new(.245, .64, .55), new(1, .30, .47)];
    // A transparent gap in the blur lets a sharp copy of desktop text bleed through.
    // Reduce that leakage without changing lyric alpha or the show/hide animation.
    internal static double Coverage(int percent)
    {
        double gap = 1 - percent / 100d;
        return 1 - gap * gap;
    }
    const int RegionCount = 4;
    const float MaskDensity = 12;
    internal static double BlurSigma(double emPixels) => Math.Clamp(emPixels * .54, 12, 64);
    [DllImport("CoreMessaging.dll")] static extern int CreateDispatcherQueueController(QueueOptions options, out nint controller);
    [StructLayout(LayoutKind.Sequential)] readonly record struct QueueOptions(int Size, int Type, int Apartment);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int data, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint CreateWindowExW(int flags, string cls, string title, uint style, int x, int y, int w, int h,
        nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] static extern bool DestroyWindow(nint h);
    [DllImport("user32.dll")] static extern bool ShowWindow(nint h, int cmd);
    [DllImport("user32.dll")] static extern bool GetWindowRect(nint h, out Box box);
    [DllImport("user32.dll")] static extern bool SetWindowPos(nint h, nint after, int x, int y, int w, int height, int flags);
    [StructLayout(LayoutKind.Sequential)] struct Box { public int Left, Top, Right, Bottom; }
    [ComImport, Guid("29E691FA-4567-4DCA-B319-D0F207EB6807"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDesktopInterop { void CreateDesktopWindowTarget(nint hwnd, int top, out nint target); }

    static Windows.System.DispatcherQueueController? dispatcher;
    readonly nint lyrics;
    nint window;
    Compositor? compositor;
    DesktopWindowTarget? target;
    Windows.UI.Composition.ContainerVisual? root;
    readonly SpriteVisual[,] regions = new SpriteVisual[Bands.Length, RegionCount];
    readonly List<CompositionVisualSurface> surfaces = new();
    FogFrame previous;
    Vector2 size;
    string? tint;
    int margin;
    double scale;
    int font;
    bool visible;
    bool failed, legacy;
    internal bool ColorAdjusted { get; private set; }
#if DEBUG
    internal nint VisibleHandle => visible ? window : 0;
    internal bool UsingMix => visible && !legacy && root?.Children.Count == 1;
#endif
    public Backdrop(nint lyrics) => this.lyrics = lyrics;

    void Initialize()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) throw new PlatformNotSupportedException();
        if (Windows.System.DispatcherQueue.GetForCurrentThread() == null)
        {
            Marshal.ThrowExceptionForHR(CreateDispatcherQueueController(new(12, 2, 2), out var ptr));
            try { dispatcher = Windows.System.DispatcherQueueController.FromAbi(ptr); }
            finally { Marshal.Release(ptr); }
        }
        compositor = new Compositor();
        // A separate, nonactivating, click-through surface keeps WPF's layered
        // text window and its hit testing intact. It is never shown by itself.
        const int NoActivate = 0x08000000, NoRedirectionBitmap = 0x00200000, Layered = 0x80000,
            ToolWindow = 0x80, Transparent = 0x20, Topmost = 8;
        window = CreateWindowExW(NoActivate | NoRedirectionBitmap | Layered | ToolWindow | Transparent | Topmost,
            "STATIC", "", 0x80000000, 0, 0, 1, 1, 0, 0, 0, 0);
        if (window == 0) throw new System.ComponentModel.Win32Exception();
        int enabled = 1; // DWMWA_USE_HOSTBACKDROPBRUSH
        Marshal.ThrowExceptionForHR(DwmSetWindowAttribute(window, 17, ref enabled, sizeof(int)));
        compositor.As<IDesktopInterop>().CreateDesktopWindowTarget(window, 0, out var raw);
        try { target = DesktopWindowTarget.FromAbi(raw); }
        finally { Marshal.Release(raw); }
    }

    void Build(Preferences p)
    {
        if (!legacy)
        {
            try
            {
                BuildLayers(p, mix: true);
                return;
            }
            catch (Exception ex) when (ex is ArgumentException or COMException or NotSupportedException or NotImplementedException)
            {
                // Older compositors may reject a chained effect. Don't retry on each style change.
                System.Diagnostics.Debug.WriteLine(ex);
                legacy = true;
            }
        }
        BuildLayers(p, mix: false);
    }

    void BuildLayers(Preferences p, bool mix)
    {
        var c = compositor!;
        surfaces.Clear();
        CompositionSurfaceBrush Surface(Windows.UI.Composition.Visual visual)
        {
            var surface = c.CreateVisualSurface();
            surface.SourceVisual = visual;
            surfaces.Add(surface);
            var brush = c.CreateSurfaceBrush(surface);
            brush.Stretch = CompositionStretch.Fill;
            return brush;
        }
        CompositionEffectBrush Apply(CompositionBrush source, Filter effect)
        {
            using var factory = c.CreateEffectFactory(effect);
            var brush = factory.CreateBrush();
            brush.SetSourceParameter("Input", source);
            return brush;
        }
        var group = c.CreateContainerVisual();
        var white = c.CreateColorBrush(WColor.FromArgb(255, 255, 255, 255));
        var tint = (Color)ColorConverter.ConvertFromString(p.Tint);
        bool lightText = tint.R * .2126 + tint.G * .7152 + tint.B * .0722 >= 135;
        var sigma = (float)BlurSigma(font * scale);
        var host = c.CreateHostBackdropBrush();
        // Start on transparency. Outside the blur footprint the application
        // underneath must be visible directly, not through a delayed sharp copy.
        CompositionBrush? combined = null;
        ColorAdjusted = false;
        for (int band = 0; band < Bands.Length; band++)
        {
            var profile = Bands[band];
            var masks = c.CreateContainerVisual();
            for (int i = 0; i < RegionCount; i++)
            {
                var rect = regions[band, i] = c.CreateSpriteVisual();
                rect.Brush = white;
                masks.Children.InsertAtTop(rect);
            }
            var feather = c.CreateSpriteVisual();
            feather.Brush = Apply(Surface(masks), Filter.Blur((float)(MaskDensity * profile.Feather)));
            var weight = Surface(feather);
            float radius = (float)(sigma * profile.Radius);
            bool center = band == Bands.Length - 1;
            if (mix)
            {
                // Use one factory per band. Windows rejects a single graph containing
                // all three blurs. Only the final brush is attached to a visual.
                using var factory = c.CreateEffectFactory(Filter.Mix(radius, band == 0, center, lightText));
                var result = factory.CreateBrush();
                if (combined != null) result.SetSourceParameter("Base", combined);
                result.SetSourceParameter("Input", host);
                result.SetSourceParameter("Weight", weight);
                combined = result;
                continue;
            }
            var brush = c.CreateMaskBrush();
            brush.Mask = weight;
            if (center)
            {
                try
                {
                    brush.Source = Apply(host, Filter.Material(radius, lightText));
                    ColorAdjusted = true;
                }
                catch (Exception ex) when (ex is ArgumentException or COMException or NotImplementedException)
                {
                    brush.Source = Apply(host, Filter.Blur(radius));
                }
            }
            else brush.Source = Apply(host, Filter.Blur(radius));
            var layer = c.CreateSpriteVisual();
            layer.RelativeSizeAdjustment = Vector2.One;
            layer.Brush = brush;
            group.Children.InsertAtTop(layer);
        }
        if (mix)
        {
            using var factory = c.CreateEffectFactory(Filter.Resolve());
            var resolved = factory.CreateBrush();
            resolved.SetSourceParameter("Soft", combined!);
            resolved.SetSourceParameter("Sharp", c.CreateBackdropBrush());
            var output = c.CreateSpriteVisual();
            output.RelativeSizeAdjustment = Vector2.One;
            output.Brush = resolved;
            group.Children.InsertAtTop(output);
            ColorAdjusted = true;
        }
        target!.Root = group;
        root?.Dispose();
        root = group;
    }

    // Reuse the effects while dragging either grip. Only the mask needs a
    // low-resolution intermediate surface, at 12 pixels per em.
    void Resize()
    {
        var maskSize = size * (float)(MaskDensity / (font * scale));
        foreach (var surface in surfaces)
        {
            surface.SourceVisual.Size = maskSize;
            surface.SourceSize = maskSize;
        }
        root!.Size = size;
    }

    public void Render(FogFrame frame, Preferences p, double dpi, double opacity)
    {
        if (failed) return;
        if (!p.Backdrop || frame == default || SystemParameters.HighContrast) { Hide(); return; }
        try
        {
            if (window == 0) Initialize();
            if (!GetWindowRect(lyrics, out var box)) { Hide(); return; }
            margin = (int)Math.Ceiling(p.Size * dpi * (Math.Max(PadX + FocusX, PadY + FocusY) + 3 * Bands[0].Feather));
            var next = new Vector2(box.Right - box.Left + 2 * margin, box.Bottom - box.Top + 2 * margin);
            bool rebuild = root == null || scale != dpi || font != p.Size || tint != p.Tint;
            bool resize = rebuild || next != size;
            if (rebuild)
            {
                scale = dpi;
                font = p.Size;
                tint = p.Tint;
                Build(p);
            }
            if (resize) { size = next; Resize(); }
            void Place(int index, FogArea area, FogArea old)
            {
                if (!rebuild && area == old) return;
                float k = MaskDensity / font, pad = (float)(margin / scale * k);
                for (int band = 0; band < Bands.Length; band++)
                {
                    var layer = regions[band, index];
                    if (area.Alpha <= 0 || area.Bounds.IsEmpty) { layer.IsVisible = false; continue; }
                    var b = Bands[band].Bounds(area);
                    layer.Offset = new Vector3((float)b.X * k + pad, (float)b.Y * k + pad, 0);
                    layer.Size = new Vector2((float)b.Width * k, (float)b.Height * k);
                    layer.Opacity = (float)area.Alpha;
                    layer.IsVisible = true;
                }
            }
            Place(0, frame.Current, previous.Current);
            Place(1, frame.Preview, previous.Preview);
            Place(2, frame.Leaving, previous.Leaving);
            Place(3, frame.Focus, previous.Focus);
            previous = frame;
            SetOpacity(opacity);
            if (!visible || resize) Move(true);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            failed = true;
            Dispose();
        }
    }
    public void SetOpacity(double opacity)
    {
        if (root != null) root.Opacity = (float)Math.Clamp(opacity, 0, 1);
    }
    public void Move(bool show = false)
    {
        if ((!show && !visible) || root == null || !GetWindowRect(lyrics, out var b)) return;
        visible = SetWindowPos(window, lyrics, b.Left - margin, b.Top - margin, (int)size.X, (int)size.Y,
            0x10 | 0x40 | 0x200); // no activation, show, don't move owner
    }
    public void Hide()
    {
        if (visible) ShowWindow(window, 0);
        visible = false;
    }
    public void Dispose()
    {
        Hide();
        if (window != 0) DestroyWindow(window);
        window = 0;
        target?.Dispose();
        target = null;
        root?.Dispose();
        root = null;
        surfaces.Clear();
        Array.Clear(regions);
        compositor?.Dispose();
        compositor = null;
    }
}

// Direct2D effect descriptors for Windows.UI.Composition.
// GetProperty returns a caller-owned IPropertyValue, not the boxed IInspectable.
[ComVisible(true), Guid("2FC57384-A068-44D7-A331-30982FCF7177"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IEffectInterop
{
    void GetEffectId(out Guid id);
    void GetNamedPropertyMapping(nint name, out uint index, out uint mapping);
    void GetPropertyCount(out uint count);
    void GetProperty(uint index, out nint value);
    void GetSource(uint index, out nint source);
    void GetSourceCount(out uint count);
}
[ComVisible(true)]
sealed class Filter(Guid effect, IGraphicsEffectSource input, string[] names, object[] values,
    IGraphicsEffectSource? second = null)
    : IGraphicsEffect, ICustomQueryInterface, IEffectInterop
{
    public string Name { get; set; } = "Blur";
    // D2D Composite takes destination first. SourceIn multiplies by the
    // destination alpha. SourceOver puts a premultiplied layer on top.
    const uint SourceOver = 0, SourceIn = 2;
    static Filter Composite(IGraphicsEffectSource dest, IGraphicsEffectSource src, uint mode, string name) =>
        new Filter(new("48fc9f51-f6ac-48f1-8b58-3b28ac46f76d"), dest, ["Mode"], [mode], src) { Name = name };

    public static Filter Mix(float sigma, bool first, bool center, bool lightText)
    {
        var blur = center ? Material(sigma, lightText) : Blur(sigma);
        var weighted = Composite(new CompositionEffectSourceParameter("Weight"), blur, SourceIn, "Weighted");
        return first ? weighted : Composite(new CompositionEffectSourceParameter("Base"), weighted, SourceOver, "Mix");
    }

    public static Filter Resolve()
    {
        // Luma 08 D: fill through the feather, stopping just before it becomes
        // transparent. Switching at 60% left a visible contour in scrolling Edge.
        // This is the combined blur coverage, independent of lyric opacity.
        const float cutoff = 5f; // 5/255 to 6/255, about 2%.
        var soft = new CompositionEffectSourceParameter("Soft");
        float[] threshold = [0,0,0,0, 0,0,0,0, 0,0,0,0, 0,0,0,255, 0,0,0,-cutoff];
        var core = new Filter(new("921f03d6-641c-47df-852d-b4bb6153ae11"), soft,
            ["ColorMatrix", "AlphaMode", "ClampOutput"], [threshold, 1u, true]) { Name = "Core" };
        var fill = Composite(core, new CompositionEffectSourceParameter("Sharp"), SourceIn, "Fill");
        return Composite(fill, soft, SourceOver, "Output");
    }

    public static Filter Blur(float sigma) => new(new("1feb6d69-2fe6-4ac9-8c58-1d7f93e7a6a5"),
        new CompositionEffectSourceParameter("Input"), ["BlurAmount", "Optimization", "BorderMode"], [sigma, 1u, 1u]);

    public static Filter Material(float sigma, bool lightText) =>
        new Filter(new("921f03d6-641c-47df-852d-b4bb6153ae11"), Blur(sigma),
            ["ColorMatrix", "AlphaMode", "ClampOutput"], [Matrix(lightText), 1u, true]) { Name = "Material" };

    // Keep hue from the live desktop. Recover chroma after averaging fine details.
    // Each RGB output is gain * (luma + saturation * (channel - luma)) + lift.
    internal static float[] Matrix(bool lightText)
    {
        // Keep white white. Light lyrics only need chroma recovery, with no dimming.
        float lift = lightText ? 0 : .14f, gain = 1 - lift;
        float chroma = gain * 1.26f, gray = gain - chroma;
        float r = .2126f * gray, g = .7152f * gray, b = .0722f * gray;
        return [r + chroma, r, r, 0, g, g + chroma, g, 0, b, b, b + chroma, 0,
                0, 0, 0, 1, lift, lift, lift, 0];
    }
    public void GetEffectId(out Guid id) => id = effect;
    public void GetNamedPropertyMapping(nint name, out uint index, out uint mapping)
    {
        int slot = Array.IndexOf(names, Marshal.PtrToStringUni(name));
        if (slot < 0) throw new ArgumentException();
        index = (uint)slot;
        mapping = 1;
    }
    public void GetPropertyCount(out uint count) => count = (uint)values.Length;
    public void GetProperty(uint index, out nint value)
    {
        var p = MarshalInspectable<object>.FromManaged(values[index]);
        var id = new Guid("4BD682DD-7554-40E9-9A9B-82654EDE7E62");
        try { Marshal.ThrowExceptionForHR(Marshal.QueryInterface(p, in id, out value)); }
        finally { Marshal.Release(p); }
    }
    public void GetSource(uint index, out nint source) =>
        source = MarshalInterface<IGraphicsEffectSource>.FromManaged(index switch
        {
            0 => input,
            1 when second != null => second,
            _ => throw new ArgumentOutOfRangeException(nameof(index))
        });
    public void GetSourceCount(out uint count) => count = second == null ? 1u : 2u;
    public CustomQueryInterfaceResult GetInterface(ref Guid iid, out nint ppv)
    {
        ppv = 0;
        if (iid != typeof(IEffectInterop).GUID) return CustomQueryInterfaceResult.NotHandled;
        ppv = Marshal.GetComInterfaceForObject(this, typeof(IEffectInterop), CustomQueryInterfaceMode.Ignore);
        return CustomQueryInterfaceResult.Handled;
    }
}
