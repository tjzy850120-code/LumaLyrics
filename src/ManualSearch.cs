using Lyricify.Lyrics.Searchers;

namespace Luma;

enum LyricProvider { NetEase, QQMusic, Kugou }

// Keep the provider's exact ID/hash with each row, even for identical titles.
record SongChoice(string Title, string Artist, string Album, int Duration,
    Func<CancellationToken, Task<Entry?>> Download)
{
    public string Details => string.Join("  ·  ", new[] { Artist, Album }.Where(s => !string.IsNullOrWhiteSpace(s)));
    public string LengthLabel => Duration > 0 ? $"{Duration / 60000}:{Duration / 1000 % 60:00}" : "—";
    public override string ToString() => $"{Title}  {Details}  {LengthLabel}";
}

static partial class WordSources
{
    internal static async Task<SongChoice[]> SearchManual(LyricProvider provider, string query, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (provider == LyricProvider.NetEase)
            return (await Catalog.Search(query, token)).Select(song => new SongChoice(song.Title, song.Artist,
                song.Album, song.Duration, ct => Catalog.Download(song, ct))).ToArray();

        var results = provider == LyricProvider.QQMusic
            ? await Await(QQSearch.SearchForResults(query), token)
            : await Await(KugouSearch.SearchForResults(Uri.EscapeDataString(query)), token);
        if (results == null) throw new System.Net.Http.HttpRequestException();

        List<SongChoice> choices = [];
        HashSet<string> seen = [];
        foreach (var item in results)
        {
            if (string.IsNullOrWhiteSpace(item.Title)) continue;
            int duration = item.DurationMs.GetValueOrDefault();
            var artist = string.Join(" / ", item.Artists ?? []);
            if (item is QQMusicSearchResult qq && !string.IsNullOrWhiteSpace(qq.Id) && seen.Add(qq.Id))
                choices.Add(new(item.Title, artist, item.Album ?? "", duration, ct => DownloadQQ(qq, ct)));
            if (item is KugouSearchResult kg && !string.IsNullOrWhiteSpace(kg.Hash) && seen.Add(kg.Hash))
                choices.Add(new(item.Title, artist, item.Album ?? "", duration, ct => DownloadKugou(kg.Hash, duration, ct)));
        }
        return choices.ToArray();
    }

    static async Task<Entry?> DownloadQQ(QQMusicSearchResult song, CancellationToken token)
    {
        Sheet? sheet;
        try
        {
            var lyrics = await Await(QQ.GetLyricsAsync(song.Id!), token);
            sheet = Parse(lyrics?.Lyrics, false, manual: true);
        }
        catch (Exception e) when (e is not OutOfMemoryException && !token.IsCancellationRequested &&
            !string.IsNullOrEmpty(song.Mid)) { sheet = null; }
        if (sheet == null && !string.IsNullOrEmpty(song.Mid))
        {
            token.ThrowIfCancellationRequested();
            var fallback = await Await(QQ.GetLyric(song.Mid), token);
            if (fallback is { Code: 0 }) sheet = Parse(fallback.Lyric, false, manual: true);
        }
        return sheet == null ? null : new(sheet, "", song.DurationMs.GetValueOrDefault());
    }

    static async Task<Entry?> DownloadKugou(string hash, int duration, CancellationToken token)
    {
        var list = await Await(Kugou.GetSearchLyrics(hash: hash), token);
        var candidates = (list?.Candidates ?? []).Where(x => !string.IsNullOrWhiteSpace(x.Id) &&
            !string.IsNullOrWhiteSpace(x.AccessKey)).OrderBy(x => duration > 0 ? Math.Abs((long)duration - x.Duration) : 0)
            .ThenByDescending(x => x.Score).DistinctBy(x => x.Id).Take(3).ToArray();
        for (int i = 0; i < candidates.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var lyric = candidates[i];
            try
            {
                var raw = await Await(Lyricify.Lyrics.Decrypter.Krc.Helper.GetLyricsAsync(lyric.Id, lyric.AccessKey), token);
                if (Parse(raw, true, manual: true) is { } sheet)
                    return new(sheet, "", duration > 0 ? duration : lyric.Duration);
            }
            catch (Exception e) when (e is not OutOfMemoryException && !token.IsCancellationRequested && i + 1 < candidates.Length)
            {
                // Try another lyric for the same recording only.
            }
        }
        return null;
    }
}
