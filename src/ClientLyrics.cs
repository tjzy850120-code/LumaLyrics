using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Luma;

// Observed on CloudMusic 3.1.45. Treat the database and Temp files as optional,
// changing inputs. No persistent connection, writes or waiting for database locks.
static class ClientLyrics
{
    internal static readonly string Root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NetEase", "CloudMusic");
    internal static string Database(string root) => Path.Combine(root, "Library", "webdb.dat");
    internal static string FileName(long id) => Convert.ToHexStringLower(
        MD5.HashData(Encoding.ASCII.GetBytes(id.ToString(CultureInfo.InvariantCulture))));

    static string Normalize(string s) => Regex.Replace(s.Normalize(NormalizationForm.FormKC), @"\s+", " ").Trim();
    static bool Same(string a, string b) => Normalize(a).Equals(Normalize(b), StringComparison.OrdinalIgnoreCase);

    internal static Candidate? Match(Track track, long id, string json)
    {
        using var doc = JsonDocument.Parse(json);
        return Match(track, id, doc.RootElement);
    }

    static Candidate? Match(Track track, long id, JsonElement row)
    {
        if (!track.Cloud || id <= 0 || string.IsNullOrWhiteSpace(track.Artist)) return null;
        if (row.GetProperty("id").ToString() != id.ToString(CultureInfo.InvariantCulture)) return null;
        var title = row.GetProperty("name").GetString() ?? "";
        if (title.Length == 0 || !Same(track.Title, title)) return null;
        var artists = row.GetProperty("artists").EnumerateArray()
            .Select(a => a.GetProperty("name").GetString() ?? "").ToArray();
        // SMTC often publishes just the first artist and no album.
        if (artists.Length == 0 || artists.Any(string.IsNullOrWhiteSpace) ||
            !(Same(track.Artist, artists[0]) || new[] { "/", " / ", ", ", "、", " & " }
                .Any(sep => Same(track.Artist, string.Join(sep, artists))))) return null;
        var album = row.GetProperty("album");
        var name = album.GetProperty("name").GetString() ?? "";
        if (track.Album.Length > 0 && !Same(track.Album, name)) return null;
        int duration = row.GetProperty("duration").GetInt32();
        if (duration <= 0 || track.Duration > 0 && Math.Abs(duration - track.Duration) > 2000) return null;
        return new(id, title, string.Join(" / ", artists), name, duration,
            album.TryGetProperty("picUrl", out var pic) ? pic.ToString() : "");
    }

    internal static Entry? ReadFile(string root, Candidate song)
    {
        try
        {
            string path = Path.Combine(root, "Temp", FileName(song.Id));
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length is <= 0 or > 5_000_000) return null;
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            using var doc = JsonDocument.Parse(bytes);
            var data = doc.RootElement;
            if (data.GetProperty("code").GetInt32() != 200) return null;
            var sheet = Catalog.FromNetEase(data);
            if (sheet == null) return null;
            var mode = sheet.Origin.Split(" · ")[^1];
            return new(sheet with { Origin = "网易云客户端 · " + mode }, song.Cover, song.Duration, song.Id);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    // A repeat play can also lack an audio sidecar. Check the queue once per
    // track change, never on the playback timer. Only inspect the matching titles.
    internal static Candidate? FromQueue(string root, Track track)
    {
        string path = Path.Combine(root, "webdata", "file", "playingList");
        if (!File.Exists(path)) return null;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (file.Length is <= 0 or > 16_000_000) return null;
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        using var doc = JsonDocument.Parse(bytes);
        Candidate? found = null;
        foreach (var item in doc.RootElement.GetProperty("list").EnumerateArray())
        {
            if (!item.TryGetProperty("track", out var row) || row.ValueKind != JsonValueKind.Object ||
                !row.TryGetProperty("name", out var name) || !name.ValueEquals(track.Title) ||
                !row.TryGetProperty("id", out var key) || !long.TryParse(key.ToString(), out var id)) continue;
            var candidate = Match(track, id, row);
            if (candidate == null) continue;
            if (found != null && found.Id != id) return null;
            found = candidate;
        }
        return found;
    }

    internal static Candidate? Identify(string root, Track track, bool checkQueue = true)
    {
        if (!track.Cloud || string.IsNullOrWhiteSpace(track.Artist)) return null;
        nint db = 0;
        try
        {
            if (sqlite3_open_v2(Database(root), out db, 1 /* SQLITE_OPEN_READONLY */, 0) != 0) return null;
            var found = Query(db, "SELECT id,jsonStr FROM historyTracks ORDER BY playtime DESC LIMIT 1", track);
            // Replays sometimes leave history unchanged. Check metadata for IDs in
            // the audio cache, without opening any audio or sidecar files.
            var folder = Path.Combine(root, "Cache", "Cache");
            var files = Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*.info").Take(513).ToArray() : [];
            if (files.Length > 512) files = [];
            var ids = new HashSet<long>();
            if (found != null) ids.Add(found.Id);
            foreach (var info in files)
            {
                if (!long.TryParse(Path.GetFileName(info).Split('-')[0], NumberStyles.None,
                    CultureInfo.InvariantCulture, out var id) || id <= 0 || !ids.Add(id)) continue;
                var candidate = Query(db, FormattableString.Invariant($"SELECT id,jsonStr FROM dbTrack WHERE id='{id}'"), track);
                if (candidate == null) continue;
                if (found != null) return null;
                found = candidate;
            }
            return found ?? (checkQueue ? FromQueue(root, track) : null);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
        finally { if (db != 0) sqlite3_close(db); }
    }

    static Candidate? Query(nint db, string sql, Track track)
    {
        if (sqlite3_prepare_v2(db, sql, -1, out var statement, 0) != 0) return null;
        try
        {
            if (sqlite3_step(statement) != 100 /* SQLITE_ROW */ || sqlite3_column_bytes(statement, 1) is <= 0 or > 256_000)
                return null;
            var json = Marshal.PtrToStringUTF8(sqlite3_column_text(statement, 1));
            return json == null ? null : Match(track, sqlite3_column_int64(statement, 0), json);
        }
        finally { sqlite3_finalize(statement); }
    }

    const string Sqlite = "winsqlite3.dll";
    [DllImport(Sqlite)] static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string file,
        out nint db, int flags, nint vfs);
    [DllImport(Sqlite)] static extern int sqlite3_prepare_v2(nint db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql,
        int length, out nint statement, nint tail);
    [DllImport(Sqlite)] static extern int sqlite3_step(nint statement);
    [DllImport(Sqlite)] static extern long sqlite3_column_int64(nint statement, int col);
    [DllImport(Sqlite)] static extern int sqlite3_column_bytes(nint statement, int col);
    [DllImport(Sqlite)] static extern nint sqlite3_column_text(nint statement, int col);
    [DllImport(Sqlite)] static extern int sqlite3_finalize(nint statement);
    [DllImport(Sqlite)] static extern int sqlite3_close(nint db);
}
