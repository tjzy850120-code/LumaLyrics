using System.ComponentModel;
using System.Windows.Controls;
using System.Windows.Interop;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace Luma;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
#if DEBUG
        if (args.Length == 2 && args[0] == "--verify") return Verify.Run(app, args[1]);
#endif
        using var gate = new Mutex(true, @"Local\LumaLyrics.Single.v1", out var first);
        using var wake = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\LumaLyrics.Show.v1");
        if (!first) { if (!args.Contains("--background")) wake.Set(); return 0; }
        var controller = new Controller();
        var wait = ThreadPool.RegisterWaitForSingleObject(wake, (_, _) => app.Dispatcher.InvokeAsync(controller.Open), null, -1, false);
        app.Exit += (_, _) => { wait.Unregister(null); controller.Dispose(); };
        controller.Start(args.Contains("--background"));
        return app.Run();
    }
}

sealed class Controller : IDisposable
{
    readonly Preferences p = Preferences.Load();
    internal readonly Overlay overlay;
    internal readonly PanelWindow panel;
    readonly PlayClock clock = new();
    readonly Player player = new();
    readonly DispatcherTimer save = new() { Interval = TimeSpan.FromMilliseconds(320) };
    readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromMilliseconds(1000) };
    readonly FrameScheduler frame;
#if DEBUG
    internal bool AnimationPending => frame.IsEnabled;
#endif
    readonly Line sample = new(0, "月光落在安静的街道上"), sampleNext = new(3000, "晚风吹过了窗台");
    Forms.NotifyIcon? tray;
    CancellationTokenSource pending = new();
    Sheet? sheet;
    Entry? original;
    int staticIndex;
    Line? title;
    bool playing, disposed, polling, pollAgain;
    int refreshQueued;
    string sync = "", source = "";
    long pausedAt, changedAt;
    int misses;
    Snapshot? latest;
    bool sending;
    double speed = 1;
    public Track? Track { get; private set; }
    public int Offset => Track == null ? 0 : p.Offsets.GetValueOrDefault(Track.Key);
    public Controller()
    {
        player.DirectEnabled = p.DirectClock;
        panel = new(this, p);
        overlay = new(p, () => { panel.UpdateSize(); Dirty(); });
        panel.Closing += CloseToTray;
        panel.StateChanged += (_, _) => State();
        panel.IsVisibleChanged += (_, _) => State();
        save.Tick += (_, _) => Save();
        poll.Tick += async (_, _) => await Poll();
        frame = new FrameScheduler(Draw);
    }
    public void Start(bool hidden)
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("打开控制窗口", null, (_, _) => Open());
        menu.Items.Add("退出 Luma Lyrics", null, (_, _) => { Dispose(); Application.Current.Shutdown(); });
        using var iconStream = Application.GetResourceStream(new Uri("pack://application:,,,/luma.ico")).Stream;
        tray = new Forms.NotifyIcon { Text = "Luma Lyrics · 双击打开", Icon = new System.Drawing.Icon(iconStream, 32, 32), ContextMenuStrip = menu, Visible = true };
        tray.DoubleClick += (_, _) => Open();
        SystemEvents.DisplaySettingsChanged += DisplayChanged;
        SystemEvents.UserPreferenceChanged += PreferencesChanged;
        player.Changed += OnPlayerChanged;
        if (!hidden) Open();
        poll.Start(); _ = Poll();
    }
    void DisplayChanged(object? sender, EventArgs e) => panel.Dispatcher.InvokeAsync(() => overlay.Place(false));
    void PreferencesChanged(object sender, UserPreferenceChangedEventArgs e) => panel.Dispatcher.InvokeAsync(panel.Theme);
    public void Open()
    {
        if (disposed) return;
        if (!panel.IsVisible) panel.Show();
        panel.WindowState = WindowState.Normal; panel.Activate(); State();
    }
    void CloseToTray(object? sender, CancelEventArgs e)
    {
        if (disposed) return;
        e.Cancel = true; panel.Hide(); State(); Save();
    }
    void State()
    {
        if (disposed) return;
        overlay.SetEdit(panel.IsVisible && panel.WindowState != WindowState.Minimized && p.Enabled);
        Redraw();
    }
    public void Style() { overlay.RefreshStyle(); State(); Dirty(); }
    public void SetDirectClock(bool enabled)
    {
        player.DirectEnabled = p.DirectClock = enabled;
        if (poll.IsEnabled) OnPlayerChanged();
    }
    public void SetSupplementWords(bool enabled)
    {
        p.SupplementWords = enabled;
        if (Track is not { Cloud: true } song || original is not { } value) return;
        if (enabled)
        {
            if (WordUpgrade.Eligible(song, value)) _ = Supplement(song, value, pending.Token);
        }
        else
        {
            CancelSupplement();
            if (sheet != value.Lyrics) Apply(song, value, false);
        }
    }
    public void Reset() { overlay.Place(true); Dirty(); }
    void Dirty() { save.Stop(); save.Start(); }
    void Save()
    {
        save.Stop();
        if (!Preferences.Write("settings.json", p)) panel.Hint.Text = "设置保存失败，请检查本地目录权限。";
    }
    public void OffsetBy(int delta)
    {
        if (Track == null) return;
        p.Offsets[Track.Key] = Math.Clamp(Offset + delta, -60000, 60000);
        panel.Offset.Text = Offset + " ms"; Dirty(); Redraw();
    }
    public void Align(int ms)
    {
        bool direct = latest?.Method == Player.DirectMethod;
        if (direct) clock.AlignDirect(ms);
        else clock.Set(ms, playing, speed);
        sync = "手动对齐";
        panel.Detail.Text = direct ? "已校准歌词时钟。大幅跳转、切歌或切换同步方式后恢复自动对齐。" :
            "已校准歌词时钟。播放器报告新进度时会自动同步。";
        ShowStatus();
        Redraw();
    }
    public void AlignLine(int index)
    {
        if (sheet == null || index >= sheet.Lines.Length) return;
        Align(Math.Max(0, sheet.Lines[index].At - Offset));
    }
    public async void Control(int action, int ms = 0)
    {
        if (sending || latest is not { Session: { } session, Actions: { } caps } s) return;
        sending = true;
        try
        {
            bool ok = action switch
            {
                -1 when caps.Previous => await session.TrySkipPreviousAsync(),
                1 when caps.Next => await session.TrySkipNextAsync(),
                2 when caps.SeekLimit > 0 => await session.TryChangePlaybackPositionAsync(TimeSpan.FromMilliseconds(Math.Clamp(ms, 0, caps.SeekLimit)).Ticks),
                0 when caps.Toggle => session.GetPlaybackInfo().Controls.IsPlayPauseToggleEnabled ?
                    await session.TryTogglePlayPauseAsync() : s.Playing ? await session.TryPauseAsync() : await session.TryPlayAsync(),
                _ => false
            };
            if (!ok) panel.Info.Text = "播放器没有接受这次操作";
            else await Poll();
        }
        catch { panel.Info.Text = "播放器暂时无法控制"; }
        finally { sending = false; }
    }
    void OnPlayerChanged()
    {
        if (Interlocked.Exchange(ref refreshQueued, 1) != 0) return;
        panel.Dispatcher.InvokeAsync(async () =>
        {
            await Task.Delay(65);
            Interlocked.Exchange(ref refreshQueued, 0);
            if (polling) pollAgain = true;
            else await Poll();
        }, DispatcherPriority.Background);
    }
    async Task Poll()
    {
        if (polling || disposed) return;
        polling = true;
        try
        {
            var snapshot = await Task.Run(player.Poll);
            if (!disposed && (player.DirectEnabled || snapshot?.Method != Player.DirectMethod)) Update(snapshot);
        }
        catch { if (!disposed) Update(null); }
        finally
        {
            polling = false;
            if (pollAgain && !disposed) { pollAgain = false; OnPlayerChanged(); }
        }
    }
    internal void Update(Snapshot? s)
    {
        if (s == null && Track != null && ++misses < 3) return;
        if (s != null) misses = 0;
        bool wasDirect = latest?.Method == Player.DirectMethod;
        latest = s;
        poll.Interval = TimeSpan.FromMilliseconds(s switch
        {
            null => 2200,
            { Method: Player.DirectMethod } => s.Playing ? 233 : 1000,
            { Session: null } or { Method: "界面同步" } => 900,
            { Song.Cloud: true, Method: "本地估时" } => 1200,
            { Playing: true } when panel.IsVisible && panel.Timing.IsChecked == true && panel.WindowState != WindowState.Minimized => 1000,
            { Playing: true } => 3000,
            _ => 5500
        });
        bool changed = s?.Song.Key != Track?.Key;
        if (changed)
        {
            Track = s?.Song;
            changedAt = pausedAt = Environment.TickCount64;
            pending.Cancel(); pending.Dispose(); pending = new();
            CancelSupplement();
            original = null; sheet = null; sync = ""; source = "";
            title = Track == null ? null : new Line(0, Track.Title);
            panel.SongChanged(Track);
            if (s != null)
            {
                var token = pending.Token;
                _ = Load(s.Song, token);
                if (s.Session != null) _ = LoadCover(() => Player.Cover(s.Session), token);
            }
        }
        if (s == null)
        {
            playing = false;
            if (changed) Redraw();
            return;
        }
        bool acquiredDuration = Track?.Duration <= 0 && s.Song.Duration > 0;
        Track = s.Song;
        if (acquiredDuration && original is { Duration: <= 0 } entry && sheet == entry.Lyrics)
            UseDuration(Track, entry, Track.Duration);
        bool aligned = sync == "手动对齐";
        if (playing && !s.Playing) pausedAt = Environment.TickCount64;
        playing = s.Playing; speed = s.Rate;
        if (s.SampleTime is double stamp && s.Method == Player.DirectMethod)
        {
            clock.Follow(s.At, playing, speed, stamp, wasDirect && !changed);
            sync = clock.ManuallyAligned ? "手动对齐" : s.Method;
        }
        else
        {
            clock.Set(s.At ?? (changed ? 0d : null), playing, speed);
            if (wasDirect || sync != "手动对齐" || s.At != null) sync = s.Method;
        }
        if (aligned && sync != "手动对齐" && panel.Detail.Text.StartsWith("已校准歌词时钟"))
            panel.Detail.Text = "已恢复自动对齐。";
        ShowStatus();
        if (s.Actions is { } caps)
        {
            panel.Transport.Visibility = Visibility.Visible;
            panel.Previous.IsEnabled = caps.Previous;
            panel.Skip.IsEnabled = caps.Next;
            panel.Toggle.IsEnabled = caps.Toggle;
            panel.Toggle.Content = playing ? "\uE769" : "\uE768";
            panel.Scrub.Visibility = caps.SeekLimit > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (!panel.Scrub.IsMouseCaptureWithin)
            {
                panel.Scrub.Maximum = caps.SeekLimit;
                panel.Scrub.Value = clock.Now;
            }
        }
        else panel.Transport.Visibility = panel.Scrub.Visibility = Visibility.Collapsed;
        if (!panel.Seek.IsKeyboardFocusWithin)
        {
            int seconds = (int)(clock.Now / 1000);
            panel.Seek.Text = $"{seconds / 60:00}:{seconds % 60:00}";
        }
        Draw();
    }
    void ShowStatus()
    {
        if (Track == null) return;
        var app = Track.Cloud ? "网易云音乐" : Track.Source.Split('!')[0];
        string state = !playing ? (sync == Player.DirectMethod ? "已暂停 · " + sync : "已暂停")
            : sheet is { Timed: false } ? "播放中" : sync;
        panel.Info.Text = $"●  {app} · {state}{source}";
        panel.Info.ToolTip = $"进度来源 · {latest?.Method}{source}";
    }
    public void SelectStatic(int index)
    {
        if (sheet is not { Timed: false } || index < 0 || index >= sheet.Lines.Length) return;
        staticIndex = index;
        Draw();
    }
    async Task LoadCover(Func<Task<byte[]?>> get, CancellationToken token)
    {
        try
        {
            var bytes = await get();
            if (!token.IsCancellationRequested && bytes != null && panel.Artwork.ImageSource == null) panel.UpdateArt(bytes);
        }
        catch { }
    }
    async Task Load(Track song, CancellationToken token)
    {
        try
        {
            await Task.Run(() => Catalog.Resolve(song, token, value => panel.Dispatcher.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested || Track?.Key != song.Key) return;
                if (value != null)
                {
                    Apply(Track, value, false);
                    TrySupplement(Track, value);
                }
                else MissingLyrics("未找到歌词，可重新匹配或导入本地文件。");
            }).Task), token);
        }
        catch
        {
            if (!token.IsCancellationRequested) MissingLyrics("歌词服务暂时不可用，请检查网络或导入本地文件。");
        }
    }
    void TrySupplement(Track song, Entry value)
    {
        if (poll.IsEnabled && p.SupplementWords && WordUpgrade.Eligible(song, value))
            _ = Supplement(song, value, pending.Token);
    }
    CancellationTokenSource? supplement;
    void CancelSupplement()
    {
        supplement?.Cancel();
        supplement = null;
    }
    async Task Supplement(Track song, Entry value, CancellationToken token)
    {
        CancelSupplement();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
        supplement = request;
        var ct = request.Token;
        try
        {
            var words = await Task.Run(() => WordUpgrade.Find(song, value, ct), ct);
            if (words == null || ct.IsCancellationRequested || disposed || !p.SupplementWords ||
                Track?.Key != song.Key || !ReferenceEquals(original, value)) return;
            Apply(song, value with { Lyrics = words }, false, true);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { /* The original lyrics remain usable. */ }
        finally { if (supplement == request) supplement = null; }
    }
    void MissingLyrics(string message)
    {
        CancelSupplement();
        original = null;
        // An exact match can invalidate a provisional result after it was displayed.
        if (sheet != null)
        {
            sheet = null; source = "";
            panel.LinePicker.ItemsSource = null; panel.LinePicker.IsEnabled = false;
            panel.StaticText.ItemsSource = null; panel.StaticText.Visibility = Visibility.Collapsed;
            panel.SyncTools.Visibility = Visibility.Visible;
            ShowStatus(); Redraw();
        }
        panel.Detail.Text = message;
    }
    public void Apply(Track song, Entry value, bool manual = true, bool supplemented = false)
    {
        if (Track?.Key != song.Key) return;
        if (manual) { pending.Cancel(); pending.Dispose(); pending = new(); value = value with { Manual = true }; }
        if (!supplemented) { CancelSupplement(); original = value; }
        sheet = value.Lyrics; source = " · " + (song.Cloud ? sheet.Origin.Replace("网易云 · ", "") : sheet.Origin);
        staticIndex = 0;
        ShowStatus();
        bool saved = supplemented || Preferences.Write(Catalog.Cache(song, value), value);
        if (song.Cloud)
        {
            player.SetDuration(song.Key, value.Duration > 0 ? value.Duration : song.Duration, value.Manual ? 0 : value.ClientId);
            if (song.Duration <= 0 && value.Duration <= 0 && sheet.Timed) _ = FillDuration(song, value, pending.Token);
        }
        panel.SyncTools.Visibility = sheet.Timed ? Visibility.Visible : Visibility.Collapsed;
        panel.StaticText.Visibility = sheet.Timed ? Visibility.Collapsed : Visibility.Visible;
        panel.StaticText.ItemsSource = sheet.Timed ? null : sheet.Lines.Select(l => l.Text).ToArray();
        if (!sheet.Timed && sheet.Lines.Length > 0) panel.StaticText.SelectedIndex = 0;
        panel.LinePicker.ItemsSource = sheet.Timed ? sheet.Lines.Select(l => $"{Math.Max(0, l.At) / 60000:00}:{Math.Max(0, l.At) / 1000 % 60:00}  {l.Text}").ToArray() : null;
        panel.LinePicker.IsEnabled = sheet.Timed;
        panel.Detail.Text = supplemented ? $"已用{sheet.Origin.Split(" · ")[0]}补全 {WordUpgrade.Count(sheet)} 行逐字时间，其余行保留原时间。" :
            sheet.Origin + (saved ? "" : " · 未能写入缓存") +
            (sheet.Timed ? "。可选择正在唱的那句对齐，仅影响歌词时钟。" :
             sheet.Lines.Length > 1 ? "。选中一行即可在桌面显示。" : "。没有可滚动的时间轴。");
        if (!string.IsNullOrEmpty(value.Cover) && panel.Artwork.ImageSource == null)
            _ = LoadCover(() => Catalog.Art(value.Cover, pending.Token), pending.Token);
        Redraw();
    }
    async Task FillDuration(Track song, Entry value, CancellationToken token)
    {
        // Keep older cached lyrics usable immediately, even offline.
        try
        {
            int duration = await Catalog.LookupDuration(song, token);
            if (duration <= 0 || token.IsCancellationRequested || Track?.Key != song.Key ||
                !ReferenceEquals(original, value) || sheet != value.Lyrics) return;
            UseDuration(Track, value, duration);
        }
        catch { /* Continue estimating locally if the duration is unavailable. */ }
    }
    void UseDuration(Track song, Entry value, int duration)
    {
        original = value with { Duration = duration };
        Preferences.Write(Catalog.Cache(song, value), original);
        player.SetDuration(song.Key, duration, value.Manual ? 0 : value.ClientId);
        TrySupplement(song, original);
    }
    void Redraw() => Draw();
    void Draw()
    {
        long now = Environment.TickCount64;
        double ms = clock.Now + Offset;
        bool show = overlay.Editing || (Track != null && (playing || now - pausedAt < 5000));
        Line? line = null, after = null;
        double end = ms + 5000;
        if (sheet is { Timed: false, Lines.Length: > 0 })
        {
            line = sheet.Lines[staticIndex];
            after = sheet.Lines.Skip(staticIndex + 1).FirstOrDefault(l => Sheet.IsNote(l.Text))
                ?? sheet.Lines.ElementAtOrDefault(staticIndex + 1);
            ms = 0;
            end = 0;
        }
        else if (sheet?.Lines.Length > 0)
        {
            int i = sheet.Index(ms);
            line = i < 0 ? title : sheet.Lines[i];
            if (i + 1 < sheet.Lines.Length) { after = sheet.Lines[i + 1]; end = after.At; }
            else end = Track?.Duration > line!.At ? Track.Duration : line.At + 6000;
        }
        else if (overlay.Editing && (Track == null || !playing || sheet?.Instrumental == true))
        {
            line = sample; after = sampleNext;
        }
        else if (overlay.Editing)
        {
            line = title; after = new Line(0, Track!.Artist);
        }
        else if (Track != null && now - changedAt < 4000 && sheet?.Instrumental != true) line = title;
        else show = false;
        bool timed = sheet?.Timed == true && line != null && !ReferenceEquals(line, title);
        double delay = overlay.Display(line, after, ms, end, show, playing && sheet?.Timed == true ? speed : 0,
            timed, sheet?.Timed == true || ReferenceEquals(after, sampleNext));
        if (show && p.Enabled && !overlay.Editing)
        {
            if (!playing) delay = Math.Min(delay, pausedAt + 5000 - now);
            if (sheet?.Lines.Length is null or 0) delay = Math.Min(delay, changedAt + 4000 - now);
        }
        frame.Schedule(delay);
    }
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        SystemEvents.DisplaySettingsChanged -= DisplayChanged;
        SystemEvents.UserPreferenceChanged -= PreferencesChanged;
        pending.Cancel(); pending.Dispose();
        CancelSupplement();
        player.Dispose(); poll.Stop(); frame.Dispose(); Save();
        if (tray != null) { tray.Visible = false; tray.Icon?.Dispose(); tray.ContextMenuStrip?.Dispose(); tray.Dispose(); }
        overlay.Close(); panel.Close();
    }
}

