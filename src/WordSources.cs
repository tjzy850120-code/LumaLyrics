using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Runtime.InteropServices;
using Lyricify.Lyrics.Helpers;
using Lyricify.Lyrics.Models;
using Lyricify.Lyrics.Searchers;
using QQApi = Lyricify.Lyrics.Providers.Web.QQMusic.Api;
using KugouApi = Lyricify.Lyrics.Providers.Web.Kugou.Api;

namespace Luma;

// Shared provider clients. Manual picks use the selected recording directly,
// while automatic upgrades require a verified track and timeline.
static partial class WordSources
{
    static readonly QQApi QQ = new();
    static readonly KugouApi Kugou = new();
    static readonly KugouSearcher KugouSearch = new();
    static readonly QQMusicSearcher QQSearch = new();

    // The SDK has no CancellationToken overload. Stop waiting on a song change,
    // and observe any late network error without applying its result.
    static async Task<T> Await<T>(Task<T> task, CancellationToken token)
    {
        try { return await task.WaitAsync(token); }
        catch (OperationCanceledException)
        {
            _ = task.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            throw;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int LCMapStringEx(string locale, uint flags, string source, int length,
        [Out] char[] dest, int capacity, nint version, nint reserved, nint handle);

    internal static string Simplify(string text)
    {
        if (!text.Any(c => c is >= '\u3400' and <= '\u9fff')) return text;
        // LCMAP_SIMPLIFIED_CHINESE. Only fold when UTF-16 offsets are preserved.
        var buffer = new char[text.Length];
        return LCMapStringEx("zh-CN", 0x02000000, text, text.Length, buffer, buffer.Length, 0, 0, 0)
            == text.Length ? new string(buffer) : text;
    }

    static string Key(string text) => Regex.Replace(Simplify(text).Normalize(NormalizationForm.FormKC).ToLowerInvariant(),
        @"[^\p{L}\p{Nd}]", "");
    static string[] Artists(string text) => text.Split(["/", "、", "&", ",", "，", "；", ";", "＆"],
        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    internal static bool Matches(Track song, string? title, string? artist, int? duration)
    {
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist) ||
            duration is not > 0 || song.Duration <= 0 || Math.Abs(song.Duration - duration.Value) > 2000 ||
            Key(title) != Key(song.Title) || Key(title).Length == 0) return false;
        var expected = Artists(song.Artist).Select(Key).ToArray();
        var actual = Artists(artist).Select(Key).ToArray();
        if (expected.Length == 0 || expected.Any(string.IsNullOrEmpty)) return false;
        // Windows can expose a single singer. A collaboration can list that
        // singer in another position. Require a whole credit, not a substring.
        return expected.Length == 1 ? actual.Contains(expected[0])
            : expected.Order().SequenceEqual(actual.Order());
    }

    static bool Matches(Track song, ISearchResult result) =>
        Matches(song, result.Title, string.Join(" / ", result.Artists ?? []), result.DurationMs);

    static IEnumerable<string> Queries(Track song)
    {
        yield return song.Title + " " + song.Artist;
        var primary = Artists(song.Artist).FirstOrDefault();
        yield return primary != null && primary != song.Artist ? song.Title + " " + primary : song.Title;
    }

    // Reserve time for a second candidate if one endpoint stalls. The outer
    // request still owns cancellation and the five-second total deadline.
    static async Task<T?> Attempt<T>(Func<CancellationToken, Task<T?>> fetch, CancellationToken token) where T : class
    {
        token.ThrowIfCancellationRequested();
        using var step = CancellationTokenSource.CreateLinkedTokenSource(token);
        step.CancelAfter(1600);
        try { return await fetch(step.Token); }
        catch (Exception e) when (e is not OutOfMemoryException && !token.IsCancellationRequested) { return null; }
    }

    static async Task<QQMusicSearchResult?> Suggest(Track song, string query, CancellationToken token)
    {
        var root = await Catalog.Json("https://c.y.qq.com/splcloud/fcgi-bin/smartbox_new.fcg?format=json&key=" +
            Uri.EscapeDataString(query), token);
        if (!root.TryGetProperty("data", out var data) || !data.TryGetProperty("song", out var songs) ||
            !songs.TryGetProperty("itemlist", out var list) || list.ValueKind != JsonValueKind.Array) return null;
        foreach (var row in list.EnumerateArray().Take(5))
        {
            if (!row.TryGetProperty("mid", out var mid) || !row.TryGetProperty("name", out var name) ||
                Key(name.ToString()) != Key(song.Title) || !Regex.IsMatch(mid.ToString(), @"^[A-Za-z0-9]{5,32}$")) continue;
            token.ThrowIfCancellationRequested();
            var details = await Await(QQ.GetSong(mid.ToString()), token);
            if (details?.Data?.FirstOrDefault() is not { } item || item.Mid != mid.ToString()) continue;
            var result = new QQMusicSearchResult(item);
            if (Matches(song, result)) return result;
        }
        return null;
    }

    internal static async Task<Sheet?> FromQQ(Track song, CancellationToken token, Func<Sheet, bool>? accept = null)
    {
        HashSet<string> seen = [];
        async Task<Sheet?> Fetch(string id)
        {
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) return null;
            var sheet = await Attempt(async ct => Parse((await Await(QQ.GetLyricsAsync(id), ct))?.Lyrics, false), token);
            return sheet != null && (accept == null || accept(sheet)) ? sheet : null;
        }

        foreach (var query in Queries(song))
        {
            var suggestion = await Attempt(ct => Suggest(song, query, ct), token);
            if (suggestion?.Id is { } id && await Fetch(id) is { } hit) return hit;
            if (seen.Count >= 3) break;
            var results = await Attempt(ct => Await(QQSearch.SearchForResults(query), ct), token);
            foreach (var candidate in (results ?? []).OfType<QQMusicSearchResult>().Where(x => Matches(song, x))
                .OrderByDescending(x => !string.IsNullOrEmpty(song.Album) && x.Album == song.Album)
                .ThenBy(x => Math.Abs(song.Duration - x.DurationMs!.Value)))
            {
                if (candidate.Id is { } key && await Fetch(key) is { } sheet) return sheet;
                if (seen.Count >= 3) return null;
            }
        }
        return null;
    }

    internal static async Task<Sheet?> FromKugou(Track song, CancellationToken token, Func<Sheet, bool>? accept = null)
    {
        HashSet<string> hashes = [], ids = [];
        foreach (var query in Queries(song))
        {
            var results = await Attempt(ct => Await(KugouSearch.SearchForResults(Uri.EscapeDataString(query)), ct), token);
            foreach (var track in (results ?? []).OfType<KugouSearchResult>().Where(x => Matches(song, x))
                .OrderByDescending(x => !string.IsNullOrEmpty(song.Album) && x.Album == song.Album)
                .ThenBy(x => Math.Abs(song.Duration - x.DurationMs!.Value)))
            {
                if (string.IsNullOrEmpty(track.Hash) || !hashes.Add(track.Hash)) continue;
                var list = await Attempt(ct => Await(Kugou.GetSearchLyrics(hash: track.Hash), ct), token);
                foreach (var lyric in (list?.Candidates ?? []).Where(x => !string.IsNullOrWhiteSpace(x.Id) &&
                    !string.IsNullOrWhiteSpace(x.AccessKey) && Matches(song, x.Song, x.Singer, x.Duration))
                    .OrderBy(x => Math.Abs(song.Duration - x.Duration)).ThenByDescending(x => x.Score))
                {
                    if (!ids.Add(lyric.Id)) continue;
                    var sheet = await Attempt(async ct => Parse(await Await(
                        Lyricify.Lyrics.Decrypter.Krc.Helper.GetLyricsAsync(lyric.Id, lyric.AccessKey), ct), true), token);
                    if (sheet != null && (accept == null || accept(sheet))) return sheet;
                    if (ids.Count >= 3) return null;
                }
                if (hashes.Count >= 3) return null;
            }
        }
        return null;
    }

    internal static Sheet? Parse(string? source, bool kugou, bool manual = false)
    {
        if (source is not { Length: > 0 and <= 1000000 }) return null;
        var provider = kugou ? "酷狗" : "QQ 音乐";
        if (manual && !Regex.IsMatch(source, @"\[\d+,\d+\]"))
            return Catalog.Classify(Sheet.Parse(source, provider), false);
        var data = ParseHelper.ParseLyrics(source, kugou ? LyricsRawTypes.Krc : LyricsRawTypes.Qrc);
        if (data?.Lines is not { Count: > 0 and <= 3000 }) return null;
        List<Line> lines = [];
        foreach (var row in data.Lines)
        {
            if (row is not SyllableLineInfo { Syllables.Count: > 0 } line)
            {
                if (manual && !string.IsNullOrWhiteSpace(row.Text) && row.StartTime is >= 0 and <= 86400000)
                    lines.Add(new(row.StartTime.Value, row.Text));
                continue;
            }
            var text = new StringBuilder();
            List<Syllable> parts = [];
            foreach (var word in line.Syllables)
            {
                if (string.IsNullOrEmpty(word.Text)) continue;
                if (word.StartTime is < 0 or > 86400000 || word.EndTime > 86400000 || word.EndTime < word.StartTime)
                    return null;
                parts.Add(new(word.StartTime, word.EndTime - word.StartTime, text.Length, word.Text.Length));
                text.Append(word.Text);
            }
            if (parts.Count > 0) lines.Add(new(parts[0].At, text.ToString(), parts.ToArray()));
        }
        if (manual) return Catalog.Classify(Sheet.FromRows(provider, lines), false);
        return lines.Any(l => l.Parts.Length > 1) ? new(provider + " · 逐字", lines.ToArray()) : null;
    }
}
