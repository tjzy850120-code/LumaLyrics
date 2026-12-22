using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Luma;

record Candidate(long Id, string Title, string Artist, string Album, int Duration, string Cover)
{
    public override string ToString() => $"{Title}  ·  {Artist}  [{Duration / 60000}:{Duration / 1000 % 60:00}]";
}
record Entry(Sheet Lyrics, string Cover, int Duration = 0, long ClientId = 0, bool Manual = false);
static class Catalog
{
    static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(7), MaxResponseContentBufferSize = 5_000_000 };
    static Catalog()
    {
        Client.DefaultRequestHeaders.UserAgent.ParseAdd("LumaLyrics/1.0 (Windows Desktop)");
    }
    static JsonElement Prop(this JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var p) ? p : default;
    static string Field(this JsonElement el, string name) => el.Prop(name).ToString();
    internal static async Task<JsonElement> Json(string url, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (request.RequestUri!.Host == "music.163.com") request.Headers.Referrer = new("https://music.163.com/");
        using var response = await Client.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        return doc.RootElement.Clone();
    }
    static string Norm(string s) => Regex.Replace(s.Normalize(System.Text.NormalizationForm.FormKC).ToLowerInvariant(),
        @"[^\p{L}\p{Nd}]", "");
    static int Rank(Track t, Candidate c)
    {
        if (Norm(t.Title) != Norm(c.Title)) return -1;
        var a = Norm(t.Artist);
        var b = Norm(c.Artist);
        int score = 0;
        if (a.Length > 0)
        {
            if (a == b) score += 50;
            else if (b.Length > 0 && (b.Contains(a) || a.Contains(b))) score += 30;
            else return -1;
        }
        if (t.Duration > 0 && c.Duration > 0)
        {
            int delta = Math.Abs(t.Duration - c.Duration);
            if (delta > 6000) return -1;
            score += 25 - delta / 300;
        }
        if (t.Album.Length > 0 && Norm(c.Album) == Norm(t.Album)) score += 25;
        return score;
    }
    public static async Task<Candidate[]> Search(string query, CancellationToken token)
    {
        var json = await Json($"https://music.163.com/api/search/get/web?s={Uri.EscapeDataString(query)}&type=1&limit=25&offset=0", token);
        var songs = json.Prop("result").Prop("songs");
        if (songs.ValueKind != JsonValueKind.Array) return [];
        return songs.EnumerateArray().Select(s => new Candidate(s.Prop("id").GetInt64(), s.Field("name"),
            string.Join(" / ", s.Prop("artists").EnumerateArray().Select(a => a.Field("name"))),
            s.Prop("album").Field("name"), s.Prop("duration").GetInt32(), s.Prop("album").Field("picUrl"))).ToArray();
    }
    public static async Task<Entry?> Download(Candidate song, CancellationToken token)
    {
        var json = await Json($"https://music.163.com/api/song/lyric/v1?id={song.Id}&lv=-1&kv=-1&tv=-1&rv=-1&yv=-1&ytv=-1&yrv=-1", token);
        var sheet = FromNetEase(json);
        return sheet == null ? null : new(sheet, song.Cover, song.Duration);
    }
    internal static Sheet? FromNetEase(JsonElement json)
    {
        var yrc = json.Prop("yrc").Field("lyric");
        var lrc = json.Prop("lrc").Field("lyric");
        var words = Sheet.Parse(yrc, "网易云 · 逐字");
        var lines = Sheet.Parse(lrc, "网易云 · 逐行");
        bool preferWords = words.Lines.Any(l => l.Parts.Length > 0) || lines.Lines.Length == 0 ||
                           words.Timed && !lines.Timed;
        var sheet = preferWords ? words : lines;
        // Credits may exist only in the other stream. Don't mix two full lyric timelines.
        var other = preferWords ? lrc : yrc;
        if (other.Length > 0 && sheet.Lines.Length > 0)
        {
            var credits = Sheet.Parse(string.Join("\n", other.Split('\n', StringSplitOptions.TrimEntries)
                .Where(s => s.StartsWith('{'))), "").Lines;
            var missing = credits.Where(c => !sheet.Lines.Any(l => l.Text.Contains(c.Text, StringComparison.Ordinal))).ToArray();
            if (missing.Length > 0)
            {
                sheet = Sheet.FromRows(sheet.Origin, missing.Concat(sheet.Lines).ToList());
            }
        }
        return Classify(sheet, json.Prop("nolyric").ValueKind == JsonValueKind.True ||
            json.Prop("noLyric").ValueKind == JsonValueKind.True);
    }
    internal static Sheet? Classify(Sheet sheet, bool instrumental)
    {
        if (sheet.Lines.Length == 0)
            return instrumental ? new("纯音乐 · 静态", [new Line(0, "纯音乐，请欣赏")], true, true) : null;
        string source = sheet.Origin.Split(" · ")[0];
        string mode = !sheet.Timed ? "静态" : sheet.Lines.Any(l => l.Parts.Length > 0) ? "逐字" : "逐行";
        return sheet with { Origin = $"{source} · {mode}", Instrumental = instrumental || sheet.Instrumental };
    }
    public static async Task<byte[]?> Art(string uri, CancellationToken token)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var url) || !url.Host.EndsWith(".music.126.net", StringComparison.OrdinalIgnoreCase)) return null;
        return await Client.GetByteArrayAsync($"https://{url.Host}{url.AbsolutePath}?param=180y180", token);
    }
    public static string Cache(Track track) => Path.Combine("lyrics", track.Key + ".json");
    static string ClientCache(Track track) => Path.Combine("lyrics", "client", track.Key + ".json");
    public static string Cache(Track track, Entry entry) => entry.ClientId > 0 && !entry.Manual
        ? ClientCache(track) : Cache(track);
    static Entry? Cached(string file) => Preferences.Read<Entry>(file) is { Lyrics.Lines.Length: > 0 } e ? e : null;

    // The legacy cache did not distinguish a hand-picked result from a search hit.
    // Keep it intact and store verified client results separately.
    internal static async Task Resolve(Track track, CancellationToken token, Func<Entry?, Task> present,
        string? root = null)
    {
        root ??= ClientLyrics.Root;
        var cached = Cached(Cache(track));
        if (!track.Cloud || cached != null && (cached.Manual || cached.Lyrics.Origin.StartsWith("本地歌词", StringComparison.Ordinal)))
        {
            await present(cached ?? await FindOnline(track, token));
            return;
        }
        var verified = Cached(ClientCache(track));
        cached = verified ?? cached;
        if (!File.Exists(ClientLyrics.Database(root)) || string.IsNullOrWhiteSpace(track.Artist))
        {
            await present(cached ?? await FindOnline(track, token));
            return;
        }

        using var search = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<Entry?>? fallback = null;
        Entry? shown = null;
        try
        {
            foreach (int delay in new[] { 0, 180, 350, 750, 1500, 2500 })
            {
                var wait = Task.Delay(delay, token);
                if (shown == null && fallback != null && await Task.WhenAny(wait, fallback) == fallback &&
                    fallback.IsCompletedSuccessfully && fallback.Result is { } provisional)
                {
                    await present(provisional);
                    shown = provisional;
                }
                await wait;
                token.ThrowIfCancellationRequested();
                if (ClientLyrics.Identify(root, track, checkQueue: delay == 0) is { } song)
                {
                    search.Cancel();
                    Entry? exact;
                    try { exact = await Exact(root, song, verified, token); }
                    catch (Exception) when (!token.IsCancellationRequested && cached?.ClientId == 0)
                    {
                        // Allow offline use of old entries if their ID is unknown.
                        exact = cached;
                    }
                    if (exact == null || !ReferenceEquals(exact, shown)) await present(exact);
                    return;
                }
                if (delay > 0 && shown == null && cached != null)
                {
                    await present(cached);
                    shown = cached;
                }
                if (delay > 0 && shown == null) fallback ??= FindOnline(track, search.Token);
            }
            if (shown == null && fallback != null) await present(await fallback);
        }
        finally
        {
            search.Cancel();
            if (fallback != null) await ((Task)fallback).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    static async Task<Entry?> Exact(string root, Candidate song, Entry? verified, CancellationToken token)
    {
        foreach (int delay in new[] { 0, 150, 350 })
        {
            await Task.Delay(delay, token);
            if (ClientLyrics.ReadFile(root, song) is { } local) return local;
            if (verified?.ClientId == song.Id) return verified;
        }
        Entry? result;
        try { result = await Download(song, token); }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            if (ClientLyrics.ReadFile(root, song) is { } late) return late;
            throw;
        }
        if (ClientLyrics.ReadFile(root, song) is { } completed) return completed;
        if (result == null) return null;
        var mode = result.Lyrics.Origin.Split(" · ")[^1];
        return result with { ClientId = song.Id, Lyrics = result.Lyrics with { Origin = "网易云 ID · " + mode } };
    }
    public static async Task<int> LookupDuration(Track track, CancellationToken token)
    {
        var songs = await Search($"{track.Title} {track.Artist}", token);
        return songs.Where(c => c.Duration > 0 && Rank(track, c) > 0)
            .OrderByDescending(c => Rank(track, c)).FirstOrDefault()?.Duration ?? 0;
    }
    static async Task<Entry?> FindOnline(Track track, CancellationToken token)
    {
        bool failed = false;
        try
        {
            var songs = await Search($"{track.Title} {track.Artist}", token);
            var song = songs.Where(c => Rank(track, c) > 0).OrderByDescending(c => Rank(track, c)).FirstOrDefault();
            if (song != null && await Download(song, token) is { } result) return result;
        }
        catch (Exception) when (!token.IsCancellationRequested) { failed = true; }
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(track.Artist))
        {
            if (failed) throw new HttpRequestException();
            return null;
        }
        var url = $"https://lrclib.net/api/search?track_name={Uri.EscapeDataString(track.Title)}&artist_name={Uri.EscapeDataString(track.Artist)}";
        var json = await Json(url, token);
        Entry? best = null;
        int score = 0;
        foreach (var row in json.EnumerateArray())
        {
            var c = new Candidate(0, row.Field("trackName"), row.Field("artistName"), row.Field("albumName"),
                row.Prop("duration").ValueKind == JsonValueKind.Number ? (int)(row.Prop("duration").GetDouble() * 1000) : 0, "");
            var rank = Rank(track, c);
            if (rank <= score) continue;
            var lyrics = Sheet.Parse(row.Field("syncedLyrics"), "LRCLIB");
            if (lyrics.Lines.Length == 0) lyrics = Sheet.Parse(row.Field("plainLyrics"), "LRCLIB");
            var classified = Classify(lyrics, row.Prop("instrumental").ValueKind == JsonValueKind.True);
            if (classified != null) { best = new(classified, "", c.Duration); score = rank; }
        }
        if (best == null && failed) throw new HttpRequestException();
        return best;
    }
}
