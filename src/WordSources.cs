using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using Lyricify.Lyrics.Helpers;
using Lyricify.Lyrics.Models;
using Lyricify.Lyrics.Searchers;
using QQApi = Lyricify.Lyrics.Providers.Web.QQMusic.Api;
using KugouApi = Lyricify.Lyrics.Providers.Web.Kugou.Api;

namespace Luma;

// Only request a word timeline for a specific, already identified recording.
static class WordSources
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

    static string Key(string text) => Regex.Replace(text.Normalize(NormalizationForm.FormKC).ToLowerInvariant(),
        @"[^\p{L}\p{Nd}]", "");
    static string Primary(string artist) => Key(artist.Split([" / ", "/", "、", " & ", ",", "，", "；"],
        StringSplitOptions.TrimEntries)[0]);

    internal static bool Matches(Track song, string? title, string? artist, int? duration)
    {
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist) ||
            duration is not > 0 || song.Duration <= 0 || Math.Abs(song.Duration - duration.Value) > 2000 ||
            Key(title) != Key(song.Title) || Key(title).Length == 0) return false;
        var expected = Key(song.Artist);
        return expected.Length > 0 && (expected == Key(artist) ||
            Primary(song.Artist) == expected && expected == Primary(artist));
    }

    static bool Matches(Track song, ISearchResult result) =>
        Matches(song, result.Title, string.Join(" / ", result.Artists ?? []), result.DurationMs);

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

    internal static async Task<Sheet?> FromQQ(Track song, CancellationToken token)
    {
        string query = song.Title + " " + song.Artist;
        QQMusicSearchResult? match = null;
        try { match = await Suggest(song, query, token); }
        catch (Exception ex) when (ex is not OutOfMemoryException && !token.IsCancellationRequested) { }
        token.ThrowIfCancellationRequested();
        if (match == null)
        {
            var results = await Await(QQSearch.SearchForResults(query), token);
            match = results?.OfType<QQMusicSearchResult>().FirstOrDefault(x => Matches(song, x));
        }
        if (string.IsNullOrEmpty(match?.Id)) return null;
        token.ThrowIfCancellationRequested();
        var response = await Await(QQ.GetLyricsAsync(match.Id), token);
        return Parse(response?.Lyrics, false);
    }

    internal static async Task<Sheet?> FromKugou(Track song, CancellationToken token)
    {
        var results = await Await(KugouSearch.SearchForResults(Uri.EscapeDataString(song.Title + " " + song.Artist)), token);
        var track = results?.OfType<KugouSearchResult>().Where(x => Matches(song, x))
            .OrderByDescending(x => !string.IsNullOrEmpty(song.Album) && x.Album == song.Album)
            .ThenBy(x => Math.Abs(song.Duration - x.DurationMs!.Value)).FirstOrDefault();
        if (string.IsNullOrEmpty(track?.Hash)) return null;
        token.ThrowIfCancellationRequested();
        var list = await Await(Kugou.GetSearchLyrics(hash: track.Hash), token);
        var lyric = list?.Candidates?.Where(x => !string.IsNullOrWhiteSpace(x.Id) &&
                !string.IsNullOrWhiteSpace(x.AccessKey) && Matches(song, x.Song, x.Singer, x.Duration))
            .OrderBy(x => Math.Abs(song.Duration - x.Duration)).ThenByDescending(x => x.Score).FirstOrDefault();
        if (lyric == null) return null;
        token.ThrowIfCancellationRequested();
        var text = await Await(Lyricify.Lyrics.Decrypter.Krc.Helper.GetLyricsAsync(lyric.Id, lyric.AccessKey), token);
        return Parse(text, true);
    }

    internal static Sheet? Parse(string? source, bool kugou)
    {
        if (source is not { Length: > 0 and <= 1000000 }) return null;
        var data = ParseHelper.ParseLyrics(source, kugou ? LyricsRawTypes.Krc : LyricsRawTypes.Qrc);
        if (data?.Lines is not { Count: > 0 and <= 3000 }) return null;
        List<Line> lines = [];
        foreach (var row in data.Lines)
        {
            if (row is not SyllableLineInfo { Syllables.Count: > 0 } line) continue;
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
        return lines.Any(l => l.Parts.Length > 1)
            ? new(kugou ? "酷狗 · 逐字" : "QQ 音乐 · 逐字", lines.ToArray()) : null;
    }
}
