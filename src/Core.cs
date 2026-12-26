global using System;
global using System.Collections.Generic;
global using System.Linq;
global using System.IO;
global using System.Threading;
global using System.Threading.Tasks;
global using System.Windows;
global using System.Windows.Media;
global using System.Windows.Threading;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Security.Cryptography;

namespace Luma;

sealed class Preferences
{
    public bool Enabled { get; set; } = true;
    public string Font { get; set; } = "Microsoft YaHei UI";
    public int Size { get; set; } = 36;
    public int Opacity { get; set; } = 100;
    public string Tint { get; set; } = "#FFFDF7";
    public bool Words { get; set; } = true;
    public bool Mist { get; set; } = true;
    public bool SingleLift { get; set; }
    public bool Next { get; set; } = true;
    public bool Outline { get; set; } = true;
    public bool Shadow { get; set; } = true;
    public bool Backdrop { get; set; } = true;
    public bool DirectClock { get; set; } = true;
    public bool SupplementWords { get; set; } = true;
    public bool Animate { get; set; } = true;
    public int? X { get; set; }
    public int? Y { get; set; }
    public int? AnchorX { get; set; }
    public int? AnchorY { get; set; }
    public double Width { get; set; } = 880;
    public Dictionary<string, int> Offsets { get; set; } = new();
    public static string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LumaLyrics");
    public static T? Read<T>(string file) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(Path.Combine(Root, file))); }
        catch { return null; }
    }
    public static bool Write<T>(string file, T value)
    {
        try
        {
            var path = Path.Combine(Root, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(value));
            File.Move(path + ".tmp", path, true);
            return true;
        }
        catch { return false; }
    }
    public static Preferences Load()
    {
        var p = Read<Preferences>("settings.json") ?? new();
        p.Size = Math.Clamp(p.Size, 16, 80);
        p.Opacity = Math.Clamp(p.Opacity, 15, 100);
        p.Width = Math.Clamp(p.Width, 240, 12000);
        p.Offsets ??= new();
        if (!Regex.IsMatch(p.Tint ?? "", "^#[0-9a-fA-F]{6}$")) p.Tint = "#FFFDF7";
        if (string.IsNullOrWhiteSpace(p.Font)) p.Font = "Microsoft YaHei UI";
        return p;
    }
}

record Track(string Title, string Artist, string Album, int Duration, string Source)
{
    public string Key { get; } = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"{Title}\n{Artist}\n{Album}\n{Source}")));
    public bool Cloud => Source.Contains("cloudmusic", StringComparison.OrdinalIgnoreCase)
        || Source.Contains("网易云");
}
record Syllable(int At, int Duration, int Index, int Length);
[method: System.Text.Json.Serialization.JsonConstructor]
record Line(int At, string Text, Syllable[] Parts)
{
    public Line(int at, string text) : this(at, text, []) { }
}
record Sheet(string Origin, Line[] Lines, bool Instrumental = false, bool Static = false)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Timed => !Static && Lines.Length > 0 && (Lines.Length > 1 || Lines[0].Parts.Length > 0 || Lines[0].At > 0);
    static readonly Regex InstrumentalNote = new(@"^\s*[\[【（(]?\s*纯音乐(?:\s*[,，、。！!\s]*\s*(?:请欣赏|敬请欣赏))?[\s。！!~～\]】）)]*$");
    public static bool IsNote(string text) => InstrumentalNote.IsMatch(text);
    static Line? Credit(string json, int offset)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var row = doc.RootElement;
            if (!row.TryGetProperty("c", out var parts) || parts.ValueKind != JsonValueKind.Array) return null;
            var text = new StringBuilder();
            foreach (var part in parts.EnumerateArray())
                if (part.ValueKind == JsonValueKind.Object && part.TryGetProperty("tx", out var label) && label.ValueKind == JsonValueKind.String)
                    text.Append(label.GetString());
            var value = text.ToString().Trim();
            if (value.Length == 0) return null;
            int at = row.TryGetProperty("t", out var stamp) && int.TryParse(stamp.ToString(), out var n) ? Math.Clamp(n, 0, 999999999) : 0;
            return new(at - offset, value);
        }
        catch (JsonException) { return null; }
    }
    public int Index(double ms)
    {
        int lo = 0, hi = Lines.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (Lines[mid].At <= ms) lo = mid + 1; else hi = mid;
        }
        return lo - 1;
    }
    static readonly Regex Time = new(@"\[(\d{1,3}):(\d{1,2})(?:[.:](\d{1,3}))?\]");
    static readonly Regex Stamp = new(@"^\[(\d{1,9}),\d+\]");
    static readonly Regex Word = new(@"\((\d{1,9}),(\d{1,8})(?:,\d+)?\)");
    public static Sheet Parse(string raw, string origin)
    {
        var lines = new List<Line>();
        var plain = new List<Line>();
        int.TryParse(Regex.Match(raw, @"(?i)\[offset:\s*([+-]?\d+)\]").Groups[1].Value, out var offset);
        offset = Math.Clamp(offset, -600000, 600000);
        foreach (var s in raw.TrimStart('\uFEFF').Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (s.StartsWith('{'))
            {
                if (Credit(s, offset) is {} credit) lines.Add(credit);
                continue;
            }
            var stamp = Stamp.Match(s);
            if (stamp.Success)
            {
                var start = int.Parse(stamp.Groups[1].Value) - offset;
                var text = new StringBuilder();
                List<Syllable> parts = [];
                var tokens = Word.Matches(s);
                for (int i = 0; i < tokens.Count; i++)
                {
                    var m = tokens[i];
                    int end = i + 1 < tokens.Count ? tokens[i + 1].Index : s.Length;
                    var part = s[(m.Index + m.Length)..end];
                    if (part.Length == 0) continue;
                    parts.Add(new(int.Parse(m.Groups[1].Value) - offset, int.Parse(m.Groups[2].Value), text.Length, part.Length));
                    text.Append(part);
                }
                if (text.Length > 0) lines.Add(new(start, text.ToString(), parts.ToArray()));
                continue;
            }
            if (!Time.IsMatch(s))
            {
                if (!Regex.IsMatch(s, @"^\[[A-Za-z]+\s*:.*\]$|^\[\d+[,:\.].*") && !s.StartsWith('<'))
                    plain.Add(new(0, s));
                continue;
            }
            var value = Time.Replace(s, "").Trim();
            if (value.Length == 0) continue;
            foreach (Match m in Time.Matches(s))
            {
                int at = (int.Parse(m.Groups[1].Value) * 60 + int.Parse(m.Groups[2].Value)) * 1000
                       + int.Parse(m.Groups[3].Value.PadRight(3, '0')) - offset;
                lines.Add(new(at, value));
            }
        }
        if (lines.Count == 0 || (plain.Count > 0 && lines.All(l => l.Parts.Length == 0 && l.At == lines[0].At)))
        {
            var content = lines.Concat(plain).ToArray();
            return new(origin, content, content.Any(l => IsNote(l.Text)), true);
        }
        // Keep an untimed notice alongside the last credit instead of assigning it a fake duration.
        if (plain.Count > 0 && !lines.Any(l => IsNote(l.Text)) && plain.FirstOrDefault(l => IsNote(l.Text)) is {} note)
            lines.Add(note with { At = lines.Max(l => l.At) });
        return FromRows(origin, lines);
    }
    internal static Sheet FromRows(string origin, List<Line> lines)
    {
        bool instrumental = lines.Any(l => IsNote(l.Text));
        if (lines.Count == 0 || lines.All(l => l.At == lines[0].At && l.Parts.Length == 0) &&
            (lines.Count > 1 || lines[0].At <= 0 || instrumental))
            return new(origin, lines.DistinctBy(l => l.Text).ToArray(), instrumental, true);

        var ordered = lines.OrderBy(l => l.At).GroupBy(l => l.At).Select(group =>
        {
            var first = group.First();
            if (group.Count() == 1) return first;
            var wordLine = group.FirstOrDefault(l => l.Parts.Length > 0);
            if (wordLine == null) return new Line(first.At, string.Join("  ·  ", group.Select(l => l.Text).Distinct()));
            var extra = group.Where(l => l.Parts.Length == 0 && l.Text != wordLine.Text).Select(l => l.Text).Distinct();
            var prefix = string.Join("  ·  ", extra);
            if (prefix.Length == 0) return wordLine;
            prefix += "  ·  ";
            return new Line(first.At, prefix + wordLine.Text,
                wordLine.Parts.Select(p => p with { Index = p.Index + prefix.Length }).ToArray());
        }).ToArray();
        return new(origin, ordered, instrumental);
    }
}

// Only authoritative time samples may reset the clock. Duplicate snapshots must not stall playback.
sealed class PlayClock
{
    internal static double Milliseconds => System.Diagnostics.Stopwatch.GetTimestamp() *
        (1000d / System.Diagnostics.Stopwatch.Frequency);
    double tick;
    double anchor, rate;
    double? directAdjustment;
    public bool ManuallyAligned => directAdjustment.HasValue;
    public double Now => Position(Milliseconds);
    public double Position(double t) => Math.Max(0, anchor + (t - tick) * rate);
    public void Set(double? at, bool playing, double speed = 1, double? now = null)
    {
        directAdjustment = null;
        double t = now ?? Milliseconds;
        anchor = at ?? Position(t);
        rate = playing ? speed : 0;
        tick = t;
    }
    public void AlignDirect(double ms, double? now = null)
    {
        var t = now ?? Milliseconds;
        directAdjustment = (directAdjustment ?? 0) + ms - Position(t);
        anchor = ms;
        tick = t;
    }

    public void Follow(double? at, bool playing, double speed, double sampledAt, bool continuous)
    {
        // Keep a temporary manual alignment across ordinary polls, until a seek or source change.
        double predicted = Position(sampledAt);
        if (!continuous || at.HasValue && Math.Abs(at.Value + (directAdjustment ?? 0) - predicted) > 800)
            directAdjustment = null;
        double target = at.HasValue ? at.Value + (directAdjustment ?? 0) : predicted;
        // A small quantization error shouldn't move a glyph backwards on every sample.
        double nextRate = playing ? speed : 0;
        if (continuous && playing && rate == nextRate && Math.Abs(target - predicted) < 32) return;
        anchor = target;
        rate = nextRate;
        tick = sampledAt;
    }
}
