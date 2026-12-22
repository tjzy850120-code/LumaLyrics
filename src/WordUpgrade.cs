using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Luma;

static class WordUpgrade
{
    internal delegate Task<Sheet?> Source(Track track, CancellationToken token);
    internal static bool Eligible(Track track, Entry entry) =>
        track.Cloud && !entry.Manual && !entry.Lyrics.Instrumental && entry.Lyrics.Timed &&
        entry.Lyrics.Origin.StartsWith("网易云", StringComparison.Ordinal) &&
        entry.Lyrics.Lines.Length is >= 2 and <= 3000 && entry.Lyrics.Lines.All(l => l.Parts.Length == 0) &&
        !string.IsNullOrWhiteSpace(track.Artist) && !string.IsNullOrWhiteSpace(track.Title) &&
        (track.Duration > 0 || entry.Duration > 0) &&
        (track.Duration <= 0 || entry.Duration <= 0 || Math.Abs(track.Duration - entry.Duration) <= 2000);

    // Different editions often move production credits from the end to the intro.
    // Keep the original rows on screen and compare only sung text.
    static readonly Regex Credit = new(
        @"^\s*(?:作[词詞曲]|[词詞曲]|词曲|填词|编曲|編曲|制作人?|製作人?|监制|出品.*?|发行.*?|企划|策划|经纪公司|封面.*?|宣传.*?|统筹|版权.*?|录音.*?|混音.*?|混缩.*?|母带.*?|和声.*?|和音.*?|人声.*?|配唱.*?|吉他.*?|贝斯.*?|钢琴.*?|鼓手?|键盘.*?|弦乐.*?|小提琴|大提琴|音频编辑|编写|演唱|原唱|歌手|专辑|lyrics.*?|composer.*?|arrang.*?|produc.*?|mix.*?|master.*?|written by.*?)[ \t]*[:：]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    static bool Info(Track song, Line line)
    {
        if (Credit.IsMatch(line.Text)) return true;
        if (line.At > 8000) return false;
        var text = line.Text.Trim();
        return text.StartsWith(song.Title + " - ", StringComparison.OrdinalIgnoreCase) ||
               text.EndsWith(" - " + song.Title, StringComparison.OrdinalIgnoreCase);
    }

    // One slot per sung text element. Retain the native UTF-16 offsets, including
    // any punctuation, while using the other recording's actual syllable times.
    static IEnumerable<(int Index, string Text)> Units(string text)
    {
        var it = StringInfo.GetTextElementEnumerator(text);
        while (it.MoveNext())
        {
            var unit = it.GetTextElement().Normalize(NormalizationForm.FormKC);
            if (!string.IsNullOrWhiteSpace(unit) && !char.IsPunctuation(unit, 0))
                yield return (it.ElementIndex, unit.ToUpperInvariant());
        }
    }

    internal static Sheet? Merge(Track song, Sheet original, Sheet other)
    {
        if (song.Duration <= 0 || other.Lines.Length is < 1 or > 3000 || other.Instrumental) return null;
        var timed = new List<(string Text, Syllable Part)>();
        foreach (var line in other.Lines)
        {
            if (Info(song, line)) continue;
            int offset = 0;
            foreach (var part in line.Parts)
            {
                if (part.Index < offset || part.Length <= 0 || part.Index > line.Text.Length - part.Length ||
                    part.At < 0 || part.Duration < 0 || (long)part.At + part.Duration > (long)song.Duration + 1500)
                    return null;
                if (Units(line.Text[offset..part.Index]).Any()) return null;
                offset = part.Index + part.Length;
                foreach (var unit in Units(line.Text[part.Index..offset]))
                {
                    if (part.Duration == 0 || timed.Count > 60000 ||
                        timed.Count > 0 && part.At < timed[^1].Part.At) return null;
                    timed.Add((unit.Text, part));
                }
            }
            if (Units(line.Text[offset..]).Any()) return null;
        }

        int cursor = 0, sung = 0, late = 0, lastStart = -1;
        bool hasWords = false;
        List<Line> output = [];
        foreach (var row in original.Lines)
        {
            if (Info(song, row)) { output.Add(row); continue; }
            var units = Units(row.Text).ToArray();
            if (units.Length == 0) { output.Add(row); continue; }
            int first = cursor;
            List<Syllable> parts = [];
            for (int i = 0; i < units.Length; i++, cursor++)
            {
                if (cursor >= timed.Count || units[i].Text != timed[cursor].Text) return null;
                var stamp = timed[cursor].Part;
                if (cursor > 0 && ReferenceEquals(stamp, timed[cursor - 1].Part))
                {
                    if (i == 0) return null; // A split inside a word has no verified start.
                    continue;
                }
                if (parts.Count > 0) parts[^1] = parts[^1] with { Length = units[i].Index - parts[^1].Index };
                parts.Add(stamp with { Index = units[i].Index, Length = row.Text.Length - units[i].Index });
            }
            int start = timed[first].Part.At;
            if (start <= lastStart) return null;
            lastStart = start;
            int delta = row.At - start;
            if (Math.Abs((long)delta) > 1250)
            {
                // One late interior stamp is tolerable only inside the actual phrase
                // and when at least 95% of all vocal anchors agree.
                if (++late > 1 || sung == 0 || cursor == timed.Count || delta is < 0 or > 2500 ||
                    row.At >= parts[^1].At + parts[^1].Duration) return null;
            }
            hasWords |= parts.Count > 1 && parts[^1].At > start;
            sung++;
            output.Add(new(start, row.Text, parts.ToArray()));
        }
        if (cursor != timed.Count || !hasWords || sung < 2 || late * 20 > sung ||
            output.Zip(output.Skip(1), (a,b) => a.At >= b.At).Any(x => x)) return null;
        return new(other.Origin, output.ToArray());
    }

    sealed record CachedWords(long ClientId, int Duration, Sheet Words);
    internal static string Cache(Track song) => Path.Combine("lyrics", "words", song.Key + ".json");

    internal static async Task<Sheet?> Find(Track song, Entry native, CancellationToken token,
        Source? qq = null, Source? kugou = null)
    {
        token.ThrowIfCancellationRequested();
        if (!Eligible(song, native)) return null;
        if (song.Duration <= 0) song = song with { Duration = native.Duration };
        var path = Cache(song);
        var cache = Preferences.Read<CachedWords>(path);
        if (cache?.ClientId == native.ClientId && cache.Words?.Origin is "QQ 音乐 · 逐字" or "酷狗 · 逐字" &&
            Math.Abs((long)cache.Duration - song.Duration) <= 2000)
        {
            try
            {
                if (Merge(song, native.Lyrics, cache.Words) is { } saved) return saved;
            }
            catch (Exception e) when (e is not OutOfMemoryException) { /* Re-fetch malformed cache. */ }
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(5000);
        async Task<(Sheet Raw, Sheet Result)?> Try(Source source)
        {
            try
            {
                var other = await source(song, limit.Token).WaitAsync(limit.Token);
                if (other != null && Merge(song, native.Lyrics, other) is { } result) return (other, result);
            }
            catch (Exception e) when (e is not OutOfMemoryException) { /* An optional source failed. */ }
            return null;
        }
        var preferred = Try(qq ?? WordSources.FromQQ);
        var alternative = Try(kugou ?? WordSources.FromKugou);
        var winner = await preferred ?? await alternative;
        limit.Cancel();
        token.ThrowIfCancellationRequested();
        if (winner == null) return null;
        Preferences.Write(path, new CachedWords(native.ClientId, song.Duration, winner.Value.Raw));
        return winner.Value.Result;
    }
}
