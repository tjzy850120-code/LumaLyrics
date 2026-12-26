using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Luma;

static class WordUpgrade
{
    internal delegate Task<Sheet?> Source(Track track, CancellationToken token);
    static bool HasWords(Line line) => line.Parts.Length > 1 && line.Parts[^1].At > line.Parts[0].At;
    internal static int Count(Sheet sheet) => sheet.Lines.Count(HasWords);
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
        @"^\s*(?:作[词詞曲]|[词詞曲]|词曲|填词|编曲|編曲|制作人?|製作人?|监制|出品.*?|发行.*?|企划|策划|经纪公司|封面.*?|宣传.*?|统筹|版权.*?|" +
        @"录音.*?|混音.*?|混缩.*?|母带.*?|和声.*?|和音.*?|人声.*?|配唱.*?|吉他.*?|贝斯.*?|钢琴.*?|鼓手?|键盘.*?|弦乐.*?|小提琴|大提琴|竖琴|制谱|乐队|合唱|" +
        @"音频编辑|编写|演唱|原唱|歌手|专辑|lyrics.*?|composer.*?|arrang.*?|produc.*?|mix.*?|master.*?|written by.*?)" +
        @"(?:[ \t]+[a-z][a-z &/.-]{0,40})?[ \t]*[:：]",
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
        var it = StringInfo.GetTextElementEnumerator(WordSources.Simplify(text));
        while (it.MoveNext())
        {
            var unit = it.GetTextElement().Normalize(NormalizationForm.FormKC);
            if (!string.IsNullOrWhiteSpace(unit) && !char.IsPunctuation(unit, 0))
                yield return (it.ElementIndex, unit.ToUpperInvariant());
        }
    }

    // Keep positions in the original string. A literal match can cross source line
    // breaks, but never start or end in the middle of a multi-character word.
    readonly record struct TimedUnit(string Text, Syllable Part);
    static List<TimedUnit>? Timeline(Track song, Sheet other)
    {
        List<TimedUnit> timed = [];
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
                    if (part.Duration == 0 || timed.Count >= 60000 ||
                        timed.Count > 0 && part.At < timed[^1].Part.At) return null;
                    timed.Add(new(unit.Text, part));
                }
            }
            if (Units(line.Text[offset..]).Any()) return null;
        }
        return timed;
    }

    static Line Project(Line row, (int Index, string Text)[] units, List<TimedUnit> timed, int first)
    {
        List<Syllable> parts = [];
        for (int i = 0; i < units.Length; i++)
        {
            var stamp = timed[first + i].Part;
            if (i > 0 && ReferenceEquals(stamp, timed[first + i - 1].Part)) continue;
            if (parts.Count > 0) parts[^1] = parts[^1] with { Length = units[i].Index - parts[^1].Index };
            parts.Add(stamp with { Index = units[i].Index, Length = row.Text.Length - units[i].Index });
        }
        return new(parts[0].At, row.Text, parts.ToArray());
    }

    internal static Sheet? Merge(Track song, Sheet original, Sheet other)
    {
        if (song.Duration <= 0 || other.Lines.Length is < 1 or > 3000 || other.Instrumental || other.Static ||
            Timeline(song, other) is not { Count: > 0 } timed) return null;

        bool Boundary(int i) => i == 0 || i == timed.Count || !ReferenceEquals(timed[i - 1].Part, timed[i].Part);
        var output = original.Lines.ToArray();
        int cursor = 0, rows = 0, total = 0;
        bool haveAnchor = false;
        var lengths = new int[output.Length];
        for (int r = 0; r < output.Length; r++)
        {
            var row = output[r];
            if (Info(song, row)) continue;
            var units = Units(row.Text).ToArray();
            if (units.Length == 0) continue;
            rows++;
            total += units.Length;
            lengths[r] = units.Length;

            // Search only near this particular performance of the phrase. Never
            // reuse a word for another occurrence of a repeated chorus.
            while (cursor < timed.Count && timed[cursor].Part.At < row.At - 2500L) cursor++;
            int best = -1;
            long distance = long.MaxValue;
            for (int i = cursor; i <= timed.Count - units.Length; i++)
            {
                int start = timed[i].Part.At;
                if (start > row.At + 1250L) break;
                int end = i + units.Length;
                if (!Boundary(i) || !Boundary(end) || r > 0 && start <= output[r - 1].At) continue;
                long delta = Math.Abs((long)row.At - start);
                // Retain the old exception for an interior LRC stamp inside a
                // longer phrase, only with supporting anchors on a long track.
                var last = timed[end - 1].Part;
                if (delta > 1250 && (!haveAnchor || end == timed.Count ||
                    original.Lines.Length < 20 || row.At >= (long)last.At + last.Duration)) continue;
                int j = 0;
                while (j < units.Length && timed[i + j].Text == units[j].Text) j++;
                if (j != units.Length || delta > distance) continue;
                best = delta == distance ? -1 : i;
                distance = delta;
            }
            if (best < 0) continue;
            output[r] = Project(row, units, timed, best);
            haveAnchor = true;
            cursor = best + units.Length;
        }

        // Only now is the next line's actual start known. Work backwards so
        // restoring a line cannot clip the end of an earlier phrase.
        int matched = 0, covered = 0, words = 0, late = 0;
        for (int r = output.Length - 1; r >= 0; r--)
        {
            var mapped = output[r];
            if (mapped.Parts.Length == 0) continue;
            bool delayed = original.Lines[r].At - (long)mapped.At > 1250;
            if (r + 1 < output.Length && mapped.Parts[^1].At >= output[r + 1].At ||
                delayed && (matched == 0 || rows < 20 || late > 0))
            {
                output[r] = original.Lines[r];
                continue;
            }
            if (delayed) late++;
            matched++;
            covered += lengths[r];
            if (HasWords(mapped)) words++;
        }
        // Short lyrics need a complete match. Longer ones can leave uncertain
        // rows untouched, provided most of the recording agrees on both sides.
        bool complete = matched == rows && covered == timed.Count;
        if (words == 0 || matched < 2) return null;
        if (!complete && (matched < 4 || covered < 16 || matched < rows * .60 ||
            covered < total * .60 || covered < timed.Count * .50)) return null;
        return new(other.Origin, output);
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
        async Task<(Sheet Raw, Sheet Result)?> Try(Source? source, bool useQQ)
        {
            try
            {
                var ct = limit.Token;
                if (source != null)
                {
                    var raw = await source(song, ct).WaitAsync(ct);
                    return raw != null && Merge(song, native.Lyrics, raw) is { } merged ? (raw, merged) : null;
                }
                Sheet? result = null;
                bool Accept(Sheet candidate) => (result = Merge(song, native.Lyrics, candidate)) != null;
                var other = useQQ ? await WordSources.FromQQ(song, ct, Accept) : await WordSources.FromKugou(song, ct, Accept);
                if (other != null && result != null) return (other, result);
            }
            catch (Exception e) when (e is not OutOfMemoryException) { /* An optional source failed. */ }
            return null;
        }
        var preferred = Try(qq, true);
        var alternative = Try(kugou, false);
        var first = await Task.WhenAny(preferred, alternative);
        var second = first == preferred ? alternative : preferred;
        var winner = await first;
        if (winner == null) winner = await second;
        else
        {
            // Give the other provider a short chance to improve coverage.
            await Task.WhenAny(second, Task.Delay(650, limit.Token));
            if (second.IsCompletedSuccessfully && second.Result is { } next)
            {
                int gain = Count(next.Result) - Count(winner.Value.Result);
                if (gain > 0 || gain == 0 && second == preferred) winner = next;
            }
        }
        limit.Cancel();
        token.ThrowIfCancellationRequested();
        if (winner == null) return null;
        Preferences.Write(path, new CachedWords(native.ClientId, song.Duration, winner.Value.Raw));
        return winner.Value.Result;
    }
}
