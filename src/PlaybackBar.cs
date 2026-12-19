using Accessibility;
using System.Runtime.InteropServices;
using System.Text;

namespace Luma;

// NetEase 3.x exposes the played part of the seek bar even when SMTC has no timeline.
// Use the renderer's accessibility provider directly. Never enumerate the document.
sealed class PlaybackBar
{
    delegate bool ChildCallback(nint window, nint data);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(nint hwnd, ChildCallback callback, nint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(nint hwnd, StringBuilder name, int count);
    [DllImport("user32.dll")] static extern bool GetWindowRect(nint hwnd, out RECT rect);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out System.Drawing.Point point);
    [DllImport("user32.dll")] static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("oleacc.dll")] static extern int AccessibleObjectFromWindow(nint hwnd, int id, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IAccessible result);
    [DllImport("oleacc.dll")] static extern int AccessibleChildren(IAccessible parent, int start, int count,
        [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2), Out] object[] children, out int read);
    struct RECT { public int Left, Top, Right, Bottom; }

    public record struct Reading(double Fraction, int Width, bool? Playing, long Tick);
    nint renderer;
    IAccessible? bar, fill, toggle;
    long retryAt;
    int misses;
    static IAccessible[] Children(IAccessible parent, int limit)
    {
        int count = parent.accChildCount;
        if (count < 1 || count > limit) return [];
        var items = new object[count];
        if (AccessibleChildren(parent, 0, count, items, out int read) < 0 || read != count) return [];
        return items.OfType<IAccessible>().ToArray();
    }

    static nint Renderer(nint window)
    {
        nint found = 0;
        var name = new StringBuilder(128);
        EnumChildWindows(window, (w, _) =>
        {
            GetClassName(w, name, name.Capacity);
            if (name.ToString() != "Chrome_RenderWidgetHostHWND" || !IsWindowVisible(w)) return true;
            found = w;
            return false;
        }, 0);
        return found;
    }

    bool Locate(nint window, bool needToggle)
    {
        Guid iid = typeof(IAccessible).GUID;
        if (!GetWindowRect(renderer, out var rect) ||
            AccessibleObjectFromWindow(renderer, -4, ref iid, out var node) < 0 || node == null) return false;
        int x = rect.Left + (rect.Right - rect.Left) / 2;
        int y = rect.Bottom - (int)(20 * Math.Max(96u, GetDpiForWindow(window)) / 96);
        for (int i = 0; i < 12; i++)
        {
            if (node.accHitTest(x, y) is not IAccessible hit || hit == node) break;
            node = hit;
        }
        for (int depth = 0; depth < 5 && node.accParent is IAccessible row; depth++, node = row)
        {
            var parts = Children(row, 4);
            var progress = parts.FirstOrDefault(a => a.get_accName(0) == "播放进度调节");
            if (progress == null) continue;
            var layers = Children(progress, 6);
            // Hit target, full track, elapsed track, optional chapter marker.
            if (layers.Length < 3) return false;
            if (needToggle)
                toggle = Children(node, 24).FirstOrDefault(a => a.get_accName(0) is "play" or "pause" or "播放" or "暂停");
            bar = progress;
            fill = layers[2];
            return true;
        }
        return false;
    }

    public Reading? Read(nint window, bool needToggle)
    {
        try
        {
            if (window == 0 || IsIconic(window) || !IsWindowVisible(window)) return null;
            var host = Renderer(window);
            if (host == 0) return null;
            if (renderer != host || bar == null || fill == null || (needToggle && toggle == null))
            {
                // Detail view removes the entire row when it auto-hides. Retry sooner
                // when the pointer is near the bar so a brief seek is not missed.
                if (renderer == host && Environment.TickCount64 < retryAt &&
                    (!GetWindowRect(host, out var r) || !GetCursorPos(out var pt) ||
                     pt.X < r.Left || pt.X >= r.Right || pt.Y < r.Bottom - (r.Bottom - r.Top) / 4 || pt.Y >= r.Bottom))
                    return null;
                renderer = host;
                bar = fill = toggle = null;
                if (!Locate(window, needToggle))
                {
                    if (++misses >= 3) retryAt = Environment.TickCount64 + 3200;
                    return null;
                }
                misses = 0;
                retryAt = 0;
            }
            bar!.accLocation(out int x, out int y, out int width, out int height, 0);
            fill!.accLocation(out int fx, out int fy, out int played, out int fh, 0);
            if (width >= 160 && height > 0 && Math.Abs(x - fx) <= 2 && Math.Abs(y - fy) <= 2 &&
                Math.Abs(height - fh) <= 2 && played >= 0 && played <= width)
            {
                bool? state = toggle?.get_accName(0) switch
                {
                    "pause" or "暂停" => true, "play" or "播放" => false, _ => null
                };
                return new((double)played / width, width, state, Environment.TickCount64);
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidComObjectException or ArgumentException or NotImplementedException) { }
        bar = fill = toggle = null;
        return null;
    }
}

// Let the local clock interpolate. Re-anchoring to each pixel would make the lyrics stutter.
sealed class BarClock
{
    double? position;
    double? lastFraction;
    long tick;
    double rate;
    public double? Correct(PlaybackBar.Reading sample, int duration, bool playing, double speed, long now)
    {
        if (duration <= 0 || sample.Width <= 0 || sample.Fraction is < 0 or > 1 || now - sample.Tick > 1200) return null;
        double ms = sample.Fraction * duration;
        double predicted = (position ?? 0) + (sample.Tick - tick) * rate;
        // A covered or hidden Chromium view can keep returning the same stale pixel.
        bool stale = playing && rate > 0 && sample.Fraction == lastFraction;
        bool jump = position == null || (!stale && Math.Abs(predicted - ms) > Math.Max(800, 2d * duration / sample.Width));
        lastFraction = sample.Fraction;
        position = jump ? ms : predicted;
        tick = sample.Tick;
        rate = playing ? speed : 0;
        return jump ? ms + (now - tick) * rate : null;
    }
}
