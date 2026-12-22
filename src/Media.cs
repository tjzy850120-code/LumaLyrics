using System.Diagnostics;
using System.Text.RegularExpressions;
using Windows.Media.Control;
using Session = Windows.Media.Control.GlobalSystemMediaTransportControlsSession;
using Manager = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager;
using Status = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

namespace Luma;

record MediaActions(bool Previous, bool Toggle, bool Next, int SeekLimit);
record Snapshot(Track Song, bool Playing, double Rate, double? At, string Method, Session? Session, MediaActions? Actions = null,
    double? SampleTime = null);
sealed class Player : IDisposable
{
    Session? attached;
    public event Action? Changed;
    void OnMedia(Session s, MediaPropertiesChangedEventArgs e) => Changed?.Invoke();
    void OnState(Session s, PlaybackInfoChangedEventArgs e) => Changed?.Invoke();
    void OnTime(Session s, TimelinePropertiesChangedEventArgs e) => Changed?.Invoke();
    void Attach(Session? session)
    {
        if (ReferenceEquals(session, attached)) return;
        if (attached != null)
        {
            try
            {
                attached.MediaPropertiesChanged -= OnMedia;
                attached.PlaybackInfoChanged -= OnState;
                attached.TimelinePropertiesChanged -= OnTime;
            }
            catch { /* The source app may already have exited. */ }
        }
        attached = session;
        if (session != null)
        {
            session.MediaPropertiesChanged += OnMedia;
            session.PlaybackInfoChanged += OnState;
            session.TimelinePropertiesChanged += OnTime;
        }
    }
    public void Dispose() { Changed = null; Attach(null); direct.Dispose(); }
    public const string DirectMethod = "网易云直读";
    readonly CloudClock direct = new();
    CloudTimeline? timelineGuard;
    int directDuration;
    bool wasDirect;
    public volatile bool DirectEnabled = true;
    Manager? manager;
    string? key;
    long lastStamp, lastMove, lastUi;
    double? lastPosition;
    bool? wasPlaying;
    readonly PlaybackBar bar = new();
    BarClock barClock = new();
    Task<PlaybackBar.Reading?>? reading;
    volatile TrackDuration? matched;
    record TrackDuration(string Key, int Ms, long Id);
    public void SetDuration(string trackKey, int ms, long id = 0) => matched = new(trackKey, ms, id);
    bool? interfacePlaying;
    long? lastSample;
    nint window;
    long checkedWindow;
    bool cloudOpen;
    long checkedProcess;
    public static async Task<byte[]?> Cover(Session session)
    {
        var thumb = (await session.TryGetMediaPropertiesAsync()).Thumbnail;
        if (thumb == null) return null;
        using var random = await thumb.OpenReadAsync();
        if (random.Size > 8_000_000) return null;
        using var stream = random.AsStreamForRead();
        using var bytes = new MemoryStream();
        await stream.CopyToAsync(bytes);
        return bytes.ToArray();
    }
    static bool Cloud(string id) => id.Contains("cloudmusic", StringComparison.OrdinalIgnoreCase) || id.Contains("网易云");
    static (Track? track, nint handle) FromTitle()
    {
        var processes = Process.GetProcessesByName("cloudmusic");
        try
        {
            foreach (var p in processes)
            {
                var handle = p.MainWindowHandle;
                if (handle == 0) continue;
                var title = Regex.Replace(p.MainWindowTitle, @"\s*[-–—]\s*网易云音乐.*$", "").Trim();
                int pos = title.LastIndexOf(" - ", StringComparison.Ordinal);
                if (pos > 0) return (new(title[..pos], title[(pos + 3)..], "", 0, "cloudmusic.exe"), handle);
                return (null, handle);
            }
            return default;
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }
    public async Task<Snapshot?> Poll()
    {
        Session? session = null;
        MediaActions? actions = null;
        try
        {
            manager ??= await Manager.RequestAsync();
            var list = manager.GetSessions();
            session = list.FirstOrDefault(s => Cloud(s.SourceAppUserModelId));
            if (session == null && Environment.TickCount64 - checkedProcess > 3000)
            {
                checkedProcess = Environment.TickCount64;
                var processes = Process.GetProcessesByName("cloudmusic");
                cloudOpen = processes.Length > 0;
                foreach (var process in processes) process.Dispose();
            }
            if (session == null && !cloudOpen)
                session = list.FirstOrDefault(s => s.GetPlaybackInfo().PlaybackStatus == Status.Playing) ?? manager.GetCurrentSession();
        }
        catch { manager = null; }
        if (Changed != null) Attach(session);
        Track? track = null;
        bool playing = true;
        double speed = 1;
        double? at = null;
        string method = "本地估时";
        long now = Environment.TickCount64;
        if (session != null)
        {
            var status = session.GetPlaybackInfo();
            playing = status.PlaybackStatus == Status.Playing;
            speed = status.PlaybackRate is > 0 and < 10 ? status.PlaybackRate.Value : 1;
            var meta = await session.TryGetMediaPropertiesAsync();
            var timeline = session.GetTimelineProperties();
            int maxSeek = (int)Math.Clamp(timeline?.MaxSeekTime.TotalMilliseconds ?? 0, 0, int.MaxValue);
            int duration = (int)Math.Clamp(timeline?.EndTime.TotalMilliseconds ?? 0, 0, int.MaxValue);
            if (duration <= 0 && maxSeek >= 1000) duration = maxSeek;
            var caps = status.Controls;
            actions = new(caps.IsPreviousEnabled, caps.IsPlayPauseToggleEnabled ||
                (playing ? caps.IsPauseEnabled : caps.IsPlayEnabled), caps.IsNextEnabled,
                maxSeek >= 1000 && caps.IsPlaybackPositionEnabled ? maxSeek : 0);
            if (!string.IsNullOrWhiteSpace(meta.Title))
                track = new(meta.Title.Trim(), (meta.Artist ?? "").Trim(), meta.AlbumTitle ?? "", duration, session.SourceAppUserModelId);
            if (track != null && key != track.Key) Reset(track.Key, now);
            if (timeline != null && track != null)
            {
                var pos = timeline.Position.TotalMilliseconds;
                var stamp = timeline.LastUpdatedTime;
                var age = (DateTimeOffset.UtcNow - stamp).TotalMilliseconds;
                if (pos != lastPosition) lastMove = now;
                // A number of clients report only the start of the track. Do not repeatedly reset to zero.
                if (pos >= 0 && (pos > 0 || (duration > 0 && age >= -1500 && age < duration + 3000))
                    && !(playing && pos == 0 && lastPosition == 0 && now - lastMove > 3500 && age < 2000))
                {
                    method = "系统同步";
                    if (wasDirect || pos != lastPosition || wasPlaying != playing || lastStamp != stamp.Ticks)
                    {
                        if (wasDirect || pos != lastPosition || wasPlaying != playing || !playing)
                            at = pos + (playing && age >= 0 && age < Math.Max(600000, duration) ? age * speed : 0);
                        lastStamp = stamp.Ticks;
                    }
                    lastPosition = pos;
                    wasPlaying = playing;
                }
            }
        }
        nint hwnd = 0;
        if (track == null && (session != null || cloudOpen || manager == null)) (track, hwnd) = FromTitle();
        if (timelineGuard != null && (track is not { Cloud: true } || !DirectEnabled))
        {
            direct.Detach();
            timelineGuard = null;
        }
        if (track == null) { key = null; return null; }
        if (key != track.Key) Reset(track.Key, now);
        wasDirect = false;
        if (track.Cloud && DirectEnabled)
        {
            var match = matched;
            if (match?.Key != track.Key) match = null;
            var candidate = track.Duration <= 0 && match is { Ms: > 0 } ? track with { Duration = match.Ms } : track;
            timelineGuard ??= new();
            if (direct.Read() is { } live && DirectEnabled &&
                timelineGuard.Accept(live, candidate, match?.Id ?? 0, PlayClock.Milliseconds, out var duplicate))
            {
                // Force a fresh anchor from either fallback after losing direct sync.
                wasDirect = true;
                directDuration = (int)Math.Round(live.Duration);
                interfacePlaying = live.Playing;
                if (lastSample != null) { lastSample = null; barClock = new(); lastUi = 0; }
                return new(track with { Duration = directDuration }, live.Playing, speed,
                    duplicate ? null : live.At, DirectMethod, session, actions, live.Tick);
            }
        }
        if (track.Cloud && method == "本地估时")
        {
            if (track.Duration <= 0 && directDuration > 0)
                track = track with { Duration = directDuration };
            if (track.Duration <= 0 && matched is { } known && known.Key == track.Key)
                track = track with { Duration = known.Ms };
            // The accessibility call is isolated from the UI and never overlaps a previous read,
            // even if the player stalls or changes tracks. Ignore late results.
            if ((track.Duration > 0 || session == null) && now - lastUi >= 700 && reading?.IsCompleted != false)
            {
                if (hwnd != 0) window = hwnd;
                else if (window == 0 || now - checkedWindow >= 5000)
                {
                    window = FromTitle().handle;
                    checkedWindow = now;
                }
                lastUi = now;
                if (window != 0)
                {
                    var target = window;
                    var needToggle = session == null;
                    reading = Task.Run(() => bar.Read(target, needToggle));
                    if (await Task.WhenAny(reading, Task.Delay(450)) == reading && reading.IsCompletedSuccessfully &&
                        reading.Result is { } sample)
                    {
                        interfacePlaying = sample.Playing;
                        if (session == null) playing = interfacePlaying ?? true;
                        if (track.Duration > 0)
                        {
                            at = barClock.Correct(sample, track.Duration, playing, speed, Environment.TickCount64);
                            lastSample = sample.Tick;
                        }
                    }
                }
            }
            if (session == null) playing = interfacePlaying ?? true;
            if (lastSample is long stamp && now - stamp < 2600) method = "界面同步";
        }
        else if (lastSample != null)
        {
            lastSample = null;
            barClock = new();
        }
        return new(track, playing, speed, at, method, session, actions);
    }
    void Reset(string id, long now)
    {
        directDuration = 0; wasDirect = false;
        key = id; lastPosition = null; lastStamp = 0; lastMove = now; wasPlaying = null;
        barClock = new(); interfacePlaying = null; lastUi = 0; lastSample = null;
    }
}
