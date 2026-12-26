#if DEBUG
using System.Windows.Media.Imaging;
using System.Windows.Interop;
using System.Runtime.InteropServices;
namespace Luma;

static class Verify
{
    [DllImport("user32.dll")] static extern nint WindowFromPoint(System.Drawing.Point point);
    public static int Run(Application app, string folder)
    {
        Preferences.Root = Path.GetFullPath(folder);
        Directory.CreateDirectory(Preferences.Root);
        using var log = new StreamWriter(Path.Combine(Preferences.Root, "test.log")) { AutoFlush = true };
        void Check(bool ok, string name) { if (!ok) throw new Exception(name); log.WriteLine("PASS " + name); }
        void Capture(Window w, string name)
        {
            var bitmap = new RenderTargetBitmap((int)w.ActualWidth, (int)w.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(w);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(Path.Combine(Preferences.Root, name + ".png")); png.Save(stream);
        }
        app.Startup += async (_, _) =>
        {
            try
            {
                if (folder.EndsWith("-search"))
                {
                    foreach (var provider in Enum.GetValues<LyricProvider>())
                    {
                        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                        var rows = await WordSources.SearchManual(provider, "平凡之路 朴树", limit.Token);
                        Check(rows.Any(row => row.Title.Contains("平凡之路") && row.Artist.Contains("朴树") &&
                            row.Duration > 0), $"{provider} search returned {rows.Length} song choices");
                    }
                    log.WriteLine("DONE");
                    app.Shutdown(0);
                    return;
                }
                if (folder.EndsWith("-words"))
                {
                    await CheckLiveWords(log);
                    app.Shutdown(0);
                    return;
                }
                if (folder.EndsWith("-clock"))
                {
                    using var probe = new Player();
                    int valid = 0;
                    bool fallback = false, restored = false;
                    for (int i = 0; i < 12; i++)
                    {
                        probe.DirectEnabled = i != 9;
                        var snapshot = await Task.Run(probe.Poll);
                        if (snapshot == null) { log.WriteLine("no session"); break; }
                        log.WriteLine($"{snapshot.Method} playing={snapshot.Playing} at={snapshot.At:F1} duration={snapshot.Song.Duration}");
                        if (!probe.DirectEnabled && snapshot.Method != Player.DirectMethod) fallback = true;
                        if (snapshot.Method == Player.DirectMethod)
                        {
                            if (fallback && snapshot.At.HasValue) restored = true;
                            Check(probe.DirectEnabled && snapshot.Song.Cloud, "direct source enabled");
                            valid++;
                            if (valid == 1)
                            {
                                var match = await Task.Run(() => ClientLyrics.Identify(ClientLyrics.Root, snapshot.Song));
                                log.WriteLine($"local match={match != null}");
                                if (match != null) probe.SetDuration(snapshot.Song.Key, match.Duration, match.Id);
                            }
                        }
                        await Task.Delay(233);
                    }
                    Check(valid >= 2, "live CloudMusic clock");
                    Check(fallback && restored, "live fallback and reattach");
                    log.WriteLine("DONE");
                    app.Shutdown(0);
                    return;
                }
                if (folder.EndsWith("-fps"))
                {
                    await CheckCadence(log);
                    app.Shutdown(0);
                    return;
                }
                if (folder.EndsWith("bench"))
                {
                    await Benchmark(log);
                    app.Shutdown(0);
                    return;
                }
                var test = Sheet.Parse("[00:03.1][00:01.23]a\n[00:03.555]b\n[offset:100]", "LRC");
                Check(test.Lines.Length == 3 && test.Index(1129) == -1 && test.Index(1130) == 0 && test.Index(3455) == 2, "LRC");
                var yrc = Sheet.Parse("[1200,300](1200,200,0)月(1400,100,0)光", "YRC");
                Check(yrc.Lines[0].Parts.Length == 2 && yrc.Lines[0].Text == "月光", "YRC");
                Sheet? NetEase(string lrc, string yrc = "", bool instrumental = true)
                    => Catalog.FromNetEase(System.Text.Json.JsonSerializer.SerializeToElement(
                        new { nolyric = instrumental, lrc = new { lyric = lrc }, yrc = new { lyric = yrc } }));
                const string credit = "{\"t\":0,\"c\":[{\"tx\":\"制作人：\"},{\"tx\":\"测试\"}]}";
                var timed = NetEase(credit + "\n[00:03.000]作曲：测试\n[00:05.000]纯音乐，请欣赏")!;
                Check(timed.Timed && timed.Lines.Length == 3 && timed.Lines[0].Text == "制作人：测试" &&
                    timed.Index(4900) == 1 && timed.Index(5000) == 2, "credits and instrumental note keep timestamps");
                var plain = NetEase("制作人：测试\n编曲：测试\n纯音乐，请欣赏")!;
                Check(!plain.Timed && plain.Lines.Length == 3, "plain credits");
                Check(NetEase("[00:00.00]纯音乐，请欣赏", instrumental:false) is { Timed:false, Lines.Length:1 }, "one static instrumental line");
                Check(NetEase("[00:00.00]作曲：测试\n[00:00.00]纯音乐，请欣赏") is { Timed:false, Lines.Length:2 }, "shared timestamp");
                Check(NetEase("", instrumental:false) == null && NetEase("") is { Timed:false, Instrumental:true }, "absent versus instrumental");
                Check(NetEase("[00:01.00]前奏\n[00:08.00]纯音乐，请欣赏", credit) is { Timed:true, Lines.Length:3 }, "metadata-only YRC does not mask LRC");
                Check(NetEase(credit, "[1200,300](1200,200,0)月(1400,100,0)光", false) is { Timed:true, Lines.Length:2 } merged &&
                    merged.Lines[1].Parts.Length == 2, "word sync with separate credits");
                Check(NetEase("这段纯音乐很美", instrumental:false) is { Instrumental:false, Lines.Length:1 }, "preserve normal text");
                var together = NetEase("[00:00.00]作曲：测试\n[00:10.00]纯音乐，请欣赏", credit)!;
                Check(together.Lines.Length == 2 && together.Lines[0].Text.Contains("制作人") &&
                    together.Lines[0].Text.Contains("作曲"), "simultaneous credits in different streams");
                var overlap = NetEase(credit, "[0,350](0,350,0)光", false)!.Lines[0];
                Check(overlap.Text.Contains("制作人") && overlap.Text[overlap.Parts[0].Index] == '光', "word offsets with simultaneous credit");
                var clock = new PlayClock(); clock.Set(1200, true, 1, 1000); clock.Set(null, false, 1, 2000);
                var textOnly = new Line(1000, "月光落在安静的街道上");
                var wave = Reveal.Sequence(textOnly, 5000);
                Check(wave.Length == 10 && wave[0].Start == 1000 && wave[^1].Finish == 4000, "uniform first three quarters");
                Check(wave.Zip(wave.Skip(1), (a,b) => b.Start - a.Start).All(d => Math.Abs(d - (wave[1].Start-wave[0].Start)) < .001), "even spacing");
                Check(Reveal.Sequence(textOnly, 9000)[^1].Finish == 7000 &&
                    Reveal.Sequence(textOnly, 70000)[^1].Finish == 7000, "six second cap from line start");
                Check(Reveal.Sequence(new Line(500, "月"), 1500)[0].Finish == 1250 &&
                    Reveal.Sequence(textOnly, 1000).All(c => c.BeatStart == c.BeatEnd && c.Progress(1000) == 1), "short and zero length lines");
                double Scale(Cue[] seq, double ms, int i) => Reveal.Magnification(seq, ms).Scale(i);
                bool Resting(Cue[] seq, double ms) => Reveal.Magnification(seq, ms).Amount == 0;
                Check(Enumerable.Range(0, 10).All(i => Scale(wave, 1150 + 300 * i, i) == 1.22), "LRC magnification follows estimated beats");
                Check(Resting(wave, double.NegativeInfinity) && Resting(wave, double.PositiveInfinity) &&
                    Resting(wave, 4000), "preview, outgoing and settled glyphs at original size");
                int Moving(Cue[] sequence, double ms) => sequence.Count(c => c.Progress(ms) is > 0 and < 1);
                Check(Moving(wave, 1920) == 3, "three concurrent LRC fades");
                Check(Math.Abs(Reveal.Next(wave, 1920, 1) * 90 - 1000) < .001, "90 Hz active lyric cadence");
                var run = Reveal.Sequence(Sheet.Parse("[0,1600](0,300,0)风(300,300,0)吹(600,300,0)过(900,300,0)窗(1200,300,0)台", "test").Lines[0], 1600);
                Check(Moving(run, 750) == 3 && run[1].Progress(750) > run[2].Progress(750)
                    && run[2].Progress(750) > run[3].Progress(750), "three consecutive YRC characters in order");
                Check(Enumerable.Range(0, 1600).All(t => Moving(run, t) <= 3), "no cascading overlap");
                bool Trail(Cue[] line)
                {
                    double peak = line[2].Light.Peak;
                    var level = line.Select(c => c.Light.Strength(peak)).ToArray();
                    return level[0] > 0 && level[0] < level[1] && level[1] < level[2] && level[2] == 1
                        && level[3] > 0 && level[3] < level[1] && level.Skip(4).All(v => v == 0)
                        && line[0].Light.Strength(peak + 10) < level[0]
                        && line[1].Light.Strength(peak + 10) < level[1]
                        && line[3].Light.Strength(peak + 10) > level[3];
                }
                Check(Trail(run) && run[2].Light.Peak == 750, "YRC light follows unblended syllable timing");
                var crest = Reveal.Magnification(run, 750);
                bool Solo(Cue[] seq, double ms, int index) =>
                    seq.Select((c,i) => c.Lift(ms) == (i == index ? 1 : 0)).All(x => x);
                Check(Solo(run, 750, 2) && run[2].Lift(650) is > 0 and < 1 &&
                    run[2].Lift(650) == run[2].Lift(850), "single lift retains its original easing");
                Check(Enumerable.Range(0, 10).All(i => Solo(wave, 1150 + 300 * i, i)) &&
                    Solo(wave, double.NegativeInfinity, -1) && Solo(wave, double.PositiveInfinity, -1),
                    "single lift follows line estimates and excludes preview and outgoing lines");
                Check(crest.Scale(2) == 1.22 && crest.Scale(1) is > 1.14 and < 1.15 &&
                    crest.Scale(0) is > 1.02 and < 1.03 && crest.Scale(1) == crest.Scale(3) &&
                    crest.Scale(0) == crest.Scale(4), "five-glyph peak and symmetric shoulders");
                Check(Enumerable.Range(0, 2).All(i => Scale(run, 720, i) > Scale(run, 780, i) &&
                    Scale(run, 720, 4-i) < Scale(run, 780, 4-i)), "previous two shrink while next two grow");
                Check(Enumerable.Range(0, 5).All(i => Math.Abs(Scale(run, 899.999, i) - Scale(run, 900, i)) < .00001) &&
                    Scale(run, 900, 2) == Scale(run, 900, 3), "continuous handoff between two beats");
                Check(Enumerable.Range(1800, 1200).All(t =>
                    Math.Abs(Enumerable.Range(0, 10).Sum(i => Scale(wave, t, i)-1) - .55) < .00001 &&
                    Enumerable.Range(0, 10).Count(i => Scale(wave, t, i) > 1) <= 5), "bounded wave keeps equal-width lines steady");
                var simultaneous = Reveal.Sequence(Sheet.Parse("[0,1200](0,900,0)风(300,900,0)吹", "test").Lines[0], 1200);
                Check(Enumerable.Range(0, 1201).All(t => simultaneous.Count(c => c.Lift(t) > 0) <= 1),
                    "lift remains exclusive across overlapping syllables");
                var shortRest = Reveal.Sequence(Sheet.Parse("[0,640](0,300,0)风(340,300,0)吹", "test").Lines[0], 640);
                Check(Solo(shortRest, 320, -1) && Scale(shortRest, 320, 0) > 1, "only scaling bridges a short rest");
                Check(Scale(simultaneous, 150, 0) == 1.22 && Scale(simultaneous, 750, 1) == 1.22 &&
                    Scale(simultaneous, 300, 0) == Scale(simultaneous, 300, 1), "overlapping stamps yield a single moving peak");
                Check(Trail(wave) && wave.All(c => c.Light.Strength(4000) == 0), "LRC trail ends with last fade");
                var multi = Reveal.Sequence(Sheet.Parse("[0,2000](0,1200,0)轻轻的风", "test").Lines[0], 2000);
                Check(Moving(multi, 450) == 3 && multi[^1].Finish == 1200, "multi-character word overlap");
                Check(Trail(multi) && Scale(multi, 450, 1) == 1.22, "scale and light follow glyphs inside one timed word");
                var held = Reveal.Sequence(Sheet.Parse("[0,10000](0,9500,0)风", "test").Lines[0], 10000);
                Check(held[0].Finish == 9500 && Scale(held, 8000, 0) == 1.22, "sustained word holds its peak");
                var actual = Reveal.Sequence(Sheet.Parse("[500,4000](500,800,0)星光(2500,400,0)来(3100,300,0)临", "test").Lines[0], 4500);
                Check(actual[0].Start == 500 && actual[1].Finish == 1300 && actual[2].Start == 2500 && actual[3].Start == 3100, "respect real word boundaries");
                Check(Reveal.Next(actual, 1500, 1) == 1000 && Reveal.Next(actual, 1500, 2) == 500, "sleep during gaps");
                Check(actual.All(c => c.Light.Strength(1500) == 0) && Resting(actual, 1500) &&
                    Scale(actual, 1100, 2) == 1 && Scale(actual, 2700, 1) == 1, "no light or scale crosses a rest");
                Check(Reveal.Sequence(new Line(0, "a\u0301 🎶字"), 2000).Length == 3, "graphemes and spaces");
                Check(double.IsPositiveInfinity(Reveal.Next(wave, 4000, 1)) && wave.All(g => g.Progress(4000) == 1), "clear and idle final quarter");
                var area = new System.Drawing.Rectangle(-1920, 0, 1920, 1040);
                var left = Overlay.Fit(area, -2360, -80, 880, 112);
                var right = Overlay.Fit(area, -440, 996, 880, 112);
                Check(left.x == -1920 && left.dx == -440 && left.y == 0 && left.dy == -56, "top left overhang");
                Check(right.x == -880 && right.dx == 439 && right.y == 928 && right.dy == 55, "bottom right overhang");
                foreach (var width in new[] { 80, 324, 822 })
                {
                    var ink = new Rect(2, 0, width - 4, 40);
                    double start = Subtitle.Align(880, left.dx, width, ink);
                    double end = Subtitle.Align(880, right.dx, width, ink);
                    Check(start + ink.Left == 5 && end + ink.Right == 875, $"ink edge {width}");
                }
                Check(clock.Position(3000) == 2200, "pause");
                clock.Set(7000, true, 1.5, 3000); Check(clock.Position(4000) == 8500, "seek and rate");
                var bar = new BarClock();
                double? SampleBar(double fraction, long tick, bool running = true)
                    => bar.Correct(new(fraction, 1500, null, tick), 200000, running, 1, tick);
                Check(SampleBar(.25, 0) == 50000, "bar attaches mid-song");
                Check(SampleBar(.256, 1000) == null, "bar ignores pixel jitter");
                Check(SampleBar(.80, 2000) == 160000 && SampleBar(.15, 3000) == 30000, "bar seek both ways");
                Check(SampleBar(.155, 4000, false) == null && SampleBar(.4, 6000, false) == 80000, "bar paused seek");
                Check(SampleBar(.4, 8000) == null && SampleBar(0, 9000) == 0, "bar restart");
                Check(SampleBar(0, 12000) == null, "frozen bar does not rewind playback");
                Check(bar.Correct(new(.5, 900, null, 0), 200000, true, 1, 10000) == null, "ignore stale bar read");
                CheckDirectClock(Check);
                await CheckWordUpgrade(Check);
                Check(System.Text.Json.JsonSerializer.Deserialize<Entry>("{\"Lyrics\":null,\"Cover\":\"\"}")?.Duration == 0,
                    "cache without duration");
                await CheckClient(Check);
                if (folder.EndsWith("logic")) { log.WriteLine("DONE"); app.Shutdown(0); return; }
                CheckLight(Check);
                Check(Backdrop.Coverage(0) == 0 && Backdrop.Coverage(100) == 1 &&
                    Math.Abs(Backdrop.Coverage(86) - .9804) < .0001 &&
                    Enumerable.Range(0, 100).All(i => Backdrop.Coverage(i) < Backdrop.Coverage(i+1)),
                    "reduce sharp background bleed while retaining opacity control");
                foreach (bool light in new[] { true, false })
                {
                    var m = Filter.Matrix(light);
                    float Channel(int i, float r, float g, float b) => m[i] * r + m[i+4] * g + m[i+8] * b + m[i+16];
                    Check(Enumerable.Range(0, 3).All(i => Math.Abs(Channel(i, 1, 1, 1) - 1) < .0001f),
                        $"white backdrop stays white, light text={light}");
                    Check(Enumerable.Range(0, 256).All(v =>
                    {
                        float gray = v / 255f;
                        float expected = light ? gray : gray * .86f + .14f;
                        return Enumerable.Range(0, 3).All(i => Math.Abs(Channel(i, gray, gray, gray) - expected) < .0001f);
                    }), $"backdrop grayscale ramp, light text={light}");
                    Check(Channel(0, .7f, .5f, .3f) - Channel(2, .7f, .5f, .3f) > .4f,
                        $"backdrop preserves color separation, light text={light}");
                }
                // The UI tests persist offsets and styles. Start each run with the same
                // settings in the isolated output directory, including on repeat runs.
                if (!folder.EndsWith("probe")) Preferences.Write("settings.json", new Preferences());
                if (!folder.EndsWith("probe")) using (var c = new Controller())
                {
                    c.Open(); await Task.Delay(550);
                    void ToggleDirect(bool value)
                    {
                        c.panel.DirectBox.IsChecked = value;
                        c.panel.DirectBox.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    }
                    Check(c.panel.DirectBox.IsChecked == true, "direct sync enabled by default");
                    ToggleDirect(false);
                    await Task.Delay(450);
                    Check(!Preferences.Load().DirectClock, "direct sync opt-out saved");
                    ToggleDirect(true);
                    var win = c.overlay;
                    var h = new WindowInteropHelper(win).Handle;
                    var pos = win.PointToScreen(new Point(win.ActualWidth / 2, win.ActualHeight / 2));
                    nint Hit() => WindowFromPoint(new((int)pos.X, (int)pos.Y));
                    Check(win.Editing && !win.PassThrough && win.IsVisible && c.panel.ShowInTaskbar && !win.ShowInTaskbar, "edit mode");
                    Check(Hit() == h, "editor accepts clicks");
                    Capture(c.panel, "controls"); Capture(win, "overlay");
                    var canvas = (Subtitle)win.Content;
                    bool expectFog = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) && !SystemParameters.HighContrast;
                    void CheckMix(string stage)
                    {
                        if (folder.EndsWith("-mix-ui"))
                            Check(win.BackdropMixed && win.BackdropColorAdjusted, "single mixed backdrop: " + stage);
                    }
                    Check((win.BackdropHandle != 0) == expectFog, "backdrop window follows supported settings");
                    CheckMix("initial");
                    if (expectFog) log.WriteLine($"Compositor color matrix enabled: {win.BackdropColorAdjusted}");
                    async Task ToggleFog(bool enabled)
                    {
                        c.panel.BackdropBox.IsChecked = enabled;
                        c.panel.BackdropBox.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                        await Task.Delay(110);
                    }
                    await ToggleFog(false);
                    Check(win.BackdropHandle == 0 && canvas.RenderedFog == default, "disable backdrop");
                    await ToggleFog(true);
                    Check((win.BackdropHandle != 0) == expectFog, "restore backdrop");
                    var beforeResize = win.BackdropHandle;
                    win.Width -= 120; await Task.Delay(100);
                    Check(win.BackdropHandle == beforeResize && canvas.RenderedFog.Current.Bounds.Width > 0, "reuse backdrop on resize");
                    CheckMix("toggle and resize");
                    win.Width += 120; await Task.Delay(100);
                    canvas.SetBias(-440, -56); await Task.Delay(75); Capture(win, "left");
                    canvas.SetBias(439, 55); await Task.Delay(75); Capture(win, "right");
                    canvas.SetBias(0, 0);
                    c.panel.WindowState = WindowState.Minimized; await Task.Delay(100);
                    Check(!win.Editing && win.PassThrough && c.panel.IsVisible, "minimize");
                    c.Open(); await Task.Delay(100);
                    Check(!win.PassThrough && win.Editing, "restore");
                    var song = new Track("Demo", "Test", "", 10000, "cloudmusic.exe");
                    Preferences.Write(Catalog.Cache(song), new Entry(yrc, ""));
                    Check(Preferences.Read<Entry>(Catalog.Cache(song))?.Lyrics.Lines[0].Parts.Length == 2, "cache");
                    c.Update(new(song, true, 1, 1200, "测试", null));
                    await Task.Delay(450);
                    c.OffsetBy(100);
                    c.panel.Close(); await Task.Delay(100);
                    Check(!c.panel.IsVisible && win.IsVisible && win.PassThrough && Hit() != h, "close and passthrough");
                    Check(!expectFog || (win.BackdropHandle != 0 && Hit() != win.BackdropHandle), "blur is click through");
                    Check(Preferences.Load().Offsets[song.Key] == c.Offset, "settings");
                    c.Open(); await Task.Delay(100);
                    Check(win.Editing && c.panel.IsVisible, "reopen");
                    var second = new Track("月光落在安静的街道上", "Luma", "", 200000, "cloudmusic.exe");
                    // Pin the fixture so a previous run's simulated client cache cannot replace it.
                    Preferences.Write(Catalog.Cache(second), new Entry(test, "", Manual: true));
                    c.Update(new(song, false, 1, 3000, "测试", null));
                    c.Update(new(second, true, 1, 1600, "系统同步", null, new(true, true, true, 200000)));
                    await Task.Delay(450);
                    Check(c.panel.Song.Text == second.Title && c.panel.LinePicker.Items.Count == 3, "switch and cache hit");
                    c.panel.LinePicker.SelectedIndex = 1;
                    Check(c.panel.Detail.Text.Contains("校准"), "align by line");
                    c.Update(new(second, true, 1, 1650, Player.DirectMethod, null, new(true, true, true, 200000), PlayClock.Milliseconds));
                    Check(c.panel.Info.Text.Contains(Player.DirectMethod), "direct status in panel");
                    Check(c.panel.Detail.Text.Contains("恢复自动"), "direct clears obsolete alignment hint");
                    c.panel.Timing.IsChecked = true; await Task.Delay(100); Capture(c.panel, "timing");
                    c.Update(new(second, true, 1, 2250, "界面同步", null));
                    Check(c.panel.Info.Text.Contains("界面同步"), "fallback status in panel");
                    void ToggleWords(bool enabled)
                    {
                        c.panel.WordsBox.IsChecked = enabled;
                        c.panel.WordsBox.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    }
                    Check(c.panel.WordsBox.IsChecked == true, "word supplement enabled by default");
                    ToggleWords(false);
                    var original = new Entry(Sheet.Parse("[00:01]月光\n[00:05]星辰", "网易云客户端 · 逐行"), "", 200000, 232);
                    var parts = Sheet.Parse("[1100,400](1100,200,0)月(1300,200,0)光\n[5000,500](5000,200,0)星(5200,300,0)辰", "QQ 音乐 · 逐字");
                    c.Apply(second, original, false);
                    await WordUpgrade.Find(second, original, default, (_,_) => Task.FromResult<Sheet?>(parts), (_,_) => Task.FromResult<Sheet?>(null));
                    ToggleWords(true);
                    await Task.Delay(400);
                    Check(c.panel.Info.Text.Contains("QQ 音乐 · 逐字") && c.panel.LinePicker.Items.Count == 2 &&
                        c.panel.Detail.Text.Contains("补全 2 行"), "toggle applies cached word source and reports coverage");
                    Capture(c.panel, "word-source");
                    ToggleWords(false);
                    await Task.Delay(450);
                    Check(c.panel.Info.Text.Contains("网易云客户端 · 逐行") && !Preferences.Load().SupplementWords,
                        "disable supplement restores native and persists");
                    Check(Preferences.Read<Entry>(Catalog.Cache(second, original))?.Lyrics.Lines.All(l => l.Parts.Length == 0) == true,
                        "source cache never overwritten by upgrade");
                    ToggleWords(true);
                    c.Apply(second, new Entry(test, ""));
                    await Task.Delay(100);
                    Check(!c.panel.Info.Text.Contains("QQ 音乐"), "manual choice cancels late word upgrade");
                    c.panel.Other.IsChecked = true; await Task.Delay(100); Capture(c.panel, "general");
                    var fixedWord = Sheet.Parse("[0,5000](0,800,0)微(800,800,0)光(1600,800,0)歌(2400,800,0)词", "test");
                    var phrase = fixedWord.Lines[0];
                    c.Apply(second, new Entry(fixedWord, ""));
                    c.Update(new(second, false, 1, 1200, "测试", null));
                    await Task.Delay(520);
                    var paused = canvas.Frame(phrase, null, 1200, 5000, 0);
                    await Task.Delay(70);
                    Capture(win, "highlight");
                    Check(double.IsPositiveInfinity(paused), "no paused timer");
                    Check(canvas.Frame(phrase, null, 1300, 5000, 1) == Reveal.FrameMs, "word rate");
                    Check(double.IsPositiveInfinity(canvas.Frame(phrase, null, 4200, 5000, 1)), "no timer after last word");
                    async Task<byte[]> SamplePixels(int ms)
                    {
                        // Sample only the lyric layer. Moving the mouse across the
                        // editor changes the border independently of lyric time.
                        canvas.Edit = false;
                        canvas.InvalidateVisual();
                        c.Update(new(second, false, 1, ms, "测试", null));
                        await Task.Delay(65);
                        var bmp = new RenderTargetBitmap((int)win.ActualWidth, (int)win.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                        bmp.Render(win);
                        var bytes = new byte[bmp.PixelWidth * bmp.PixelHeight * 4];
                        bmp.CopyPixels(bytes, bmp.PixelWidth * 4, 0);
                        return bytes;
                    }
                    var fading = await SamplePixels(2700);
                    var near = await SamplePixels(3175);
                    var finalTick = await SamplePixels(3199);
                    var settled = await SamplePixels(3200);
                    Check(!fading.SequenceEqual(settled), "transition changes pixels");
                    Check(finalTick.SequenceEqual(settled), "no endpoint swap at last millisecond");
                    var maxDelta = near.Zip(settled, (a, b) => Math.Abs(a - b)).Max();
                    log.WriteLine($"Last 25 ms max channel delta: {maxDelta}/255");
                    Check(maxDelta <= 5, "no final pixel snap");
                    c.panel.Look.IsChecked = true;
                    var flowPixels = await SamplePixels(1200);
                    Check(c.panel.MotionRow.IsVisible && c.panel.FlowMotion.IsChecked == true,
                        "mist defaults to flowing scale");
                    c.panel.LiftMotion.IsChecked = true;
                    await Task.Delay(450);
                    Capture(c.panel, "lift-choice");
                    Capture(win, "lift-paused");
                    Check(Preferences.Load().SingleLift && !(await SamplePixels(1200)).SequenceEqual(flowPixels),
                        "switching to lift changes paused pixels and persists");
                    Check((await SamplePixels(3200)).SequenceEqual(settled), "lift and scale settle to identical text");
                    c.panel.WordStyle.SelectedIndex = 1;
                    Check(c.panel.MotionRow.Visibility == Visibility.Collapsed, "classic hides mist motion choices");
                    c.panel.WordStyle.SelectedIndex = 2;
                    Check(c.panel.MotionRow.Visibility == Visibility.Collapsed, "plain hides mist motion choices");
                    c.panel.WordStyle.SelectedIndex = 0;
                    Check(c.panel.LiftMotion.IsChecked == true, "returning to mist keeps the motion choice");
                    c.panel.FlowMotion.IsChecked = true;
                    await Task.Delay(450);
                    Check(!Preferences.Load().SingleLift && (await SamplePixels(1200)).SequenceEqual(flowPixels),
                        "switching back restores flowing scale exactly and persists");
                    canvas.Edit = win.Editing;
                    var preview = new Line(5000, "晚风吹过了窗台");
                    c.Apply(second, new Entry(new Sheet("逐行", [textOnly, preview]), ""));
                    c.Update(new(second, false, 1, 1940, "测试", null));
                    await Task.Delay(460);
                    Capture(win, "mist-early");
                    var earlyFog = canvas.RenderedFog;
                    CheckMix("double line");
                    Check(earlyFog.Preview.Alpha > 0 && earlyFog.Current.Bounds.Width > earlyFog.Preview.Bounds.Width,
                        "two distinct lyric mask widths");
                    var ink = canvas.RenderedStrip(textOnly)!.Ink;
                    Check(earlyFog.Current.Bounds.Width >= ink.Width + 3.6 * c.panel.SizeBar.Value &&
                        earlyFog.Current.Bounds.Height >= ink.Height + 2.6 * c.panel.SizeBar.Value, "wide blur on all four sides");
                    Check(Backdrop.BlurSigma(16) == 12 && Backdrop.BlurSigma(60) > 32 &&
                        Backdrop.BlurSigma(160) == 64, "stronger backdrop blur with bounded DPI scaling");
                    var bands = Backdrop.Bands;
                    Check(bands.Length == 3 && bands[^1].Radius == 1 && bands[0].Padding == 1 &&
                        bands.All(b => b.Radius > 0 && b.Padding > 0 && b.Feather > 0) &&
                        bands.Zip(bands.Skip(1)).All(pair => pair.First.Radius < pair.Second.Radius &&
                            pair.First.Padding > pair.Second.Padding && pair.First.Feather >= pair.Second.Feather),
                        "progressive blur strengthens toward the ink");
                    foreach (var region in new[] { earlyFog.Current, earlyFog.Preview, earlyFog.Focus })
                    {
                        var outer = bands[0].Bounds(region);
                        var middle = bands[1].Bounds(region);
                        var inner = bands[2].Bounds(region);
                        Check(region.Em > 0 && outer == region.Bounds && outer.Contains(middle) &&
                            middle.Contains(inner) && inner.Width > 0 && inner.Height > 0 &&
                            Math.Abs(inner.Left + inner.Right - outer.Left - outer.Right) < .001 &&
                            Math.Abs(inner.Top + inner.Bottom - outer.Top - outer.Bottom) < .001,
                            $"nested and centered blur masks at {region.Em:F1} DIP, width {outer.Width:F1}");
                    }
                    c.Update(new(second, false, 1, 4200, "测试", null));
                    await Task.Delay(70);
                    Capture(win, "mist-full");
                    Check(canvas.RenderedFog.Focus.Bounds.Width > earlyFog.Focus.Bounds.Width, "blur expands as glyphs appear");
                    CheckMix("expanded focus");
                    Check(canvas.Frame(textOnly, preview, 4200, 5000, 1) == 800, "wake at next sentence");
                    c.Update(new(second, false, 1, 1940, "测试", null));
                    await Task.Delay(80);
                    Capture(win, "mist-seek");
                    Check(earlyFog == canvas.RenderedFog, "seek restores exact backdrop");
                    CheckMix("seek");
                    Check(File.ReadAllBytes(Path.Combine(Preferences.Root,"mist-early.png")).SequenceEqual(
                        File.ReadAllBytes(Path.Combine(Preferences.Root,"mist-seek.png"))), "seek restores identical image");
                    var waiting = canvas.RenderedStrip(preview);
                    Check(waiting != null, "second line starts in soft focus");
                    c.Update(new(second, false, 1, 5000, "测试", null));
                    await Task.Delay(115);
                    Check(ReferenceEquals(waiting, canvas.RenderedStrip(preview)), "promotion reuses soft glyphs");
                    Capture(win, "mist-rise");
                    CheckMix("line transition");
                    await Task.Delay(350);
                    Capture(win, "mist-start");
                    Check(!c.AnimationPending, "no animation loop for paused preview");
                    c.Update(new(second, false, 1, 1940, "测试", null));
                    await Task.Delay(415);
                    c.panel.WordStyle.SelectedIndex = 1;
                    await Task.Delay(90);
                    Check(canvas.RenderedStrip(preview) == null, "classic preview remains sharp");
                    Capture(win, "classic");
                    c.panel.WordStyle.SelectedIndex = 2;
                    Check(!c.AnimationPending, "plain style");
                    c.panel.WordStyle.SelectedIndex = 0;
                    c.panel.SizeBar.Value = 18;
                    await Task.Delay(110);
                    Capture(win, "small");
                    CheckMix("font size rebuild");
                    c.panel.SizeBar.Value = 36;
                    c.Update(new(second, true, 1, 123000, "测试", null));
                    c.Apply(second, new Entry(plain, ""));
                    c.panel.Timing.IsChecked = true;
                    await Task.Delay(480);
                    Check(c.panel.StaticText.Items.Count == 3 && !c.panel.SyncTools.IsVisible &&
                        c.panel.Info.Text.Contains("静态") && win.IsVisible, "static panel and overlay");
                    Check(canvas.RenderedStrip(plain.Lines[^1]) == null, "static preview remains sharp");
                    Capture(c.panel, "credits"); Capture(win, "instrumental");
                    c.panel.StaticText.SelectedIndex = 1;
                    c.panel.Close();
                    await Task.Delay(420);
                    Check(win.IsVisible && win.PassThrough && !c.AnimationPending, "no idle frames for static lyrics");
                    Check(Preferences.Read<Entry>(Catalog.Cache(second))?.Lyrics is { Timed:false, Lines.Length:3 }, "static cache");
                    c.Apply(second, new Entry(timed, ""));
                    Check(c.panel.LinePicker.Items.Count == 3 && c.panel.LinePicker.IsEnabled, "restore timed controls");
                    c.Open();
                    await CheckPicker(c, second, Check, Capture);
                }
                if (folder.EndsWith("-ui")) { log.WriteLine("DONE"); app.Shutdown(0); return; }
                using var player = new Player();
                for (int i = 0; i < (folder.EndsWith("probe") ? 100 : 6); i++)
                {
                    var s = await Task.Run(player.Poll);
                    if (i == 0 && s?.Session is { } live)
                    {
                        var t = live.GetTimelineProperties();
                        if (s.Song.Cloud)
                        {
                            var timer = System.Diagnostics.Stopwatch.StartNew();
                            var match = await Task.Run(() => ClientLyrics.Identify(ClientLyrics.Root, s.Song));
                            var lyrics = match == null ? null : ClientLyrics.ReadFile(ClientLyrics.Root, match);
                            log.WriteLine($"client ID matched={match != null} local lyrics={lyrics != null} lookup={timer.ElapsedMilliseconds}ms");
                        }
                        log.WriteLine($"maxSeek={t.MaxSeekTime.TotalSeconds} previous={s.Actions?.Previous} toggle={s.Actions?.Toggle} next={s.Actions?.Next} seek={s.Actions?.SeekLimit}");
                    }
                    log.WriteLine(s == null ? "no session" : $"cloud={s.Song.Cloud} artist={s.Song.Artist.Length > 0} playing={s.Playing} method={s.Method} pos={s.At} duration={s.Song.Duration}");
                    await Task.Delay(600);
                }
                var results = await Catalog.Search("平凡之路 朴树", default);
                Check(results.Length > 0, "live search");
                var entry = await Catalog.Download(new Candidate(186003, "", "", "", 0, ""), default);
                Check(entry?.Lyrics.Lines.Any(l => l.Parts.Length > 0) == true, "real YRC");
                var normal = await Catalog.Download(new Candidate(186016, "", "", "", 0, ""), default);
                Check(normal?.Lyrics.Lines.Length > 0, "real LRC");
                log.WriteLine("DONE");
                app.Shutdown(0);
            }
            catch (Exception e) { log.WriteLine(e); app.Shutdown(1); }
        };
        return app.Run();
    }
    static async Task CheckPicker(Controller c, Track song, Action<bool, string> check, Action<Window, string> capture)
    {
        var qq = WordSources.Parse("[1000,500]甲(1000,250)乙(1250,250)", false, true)!;
        var kg = WordSources.Parse("[1000,500]<0,250,0>甲<250,250,0>乙", true, true)!;
        check(qq.Origin == "QQ 音乐 · 逐字" && kg.Origin == "酷狗 · 逐字" &&
            qq.Lines[0].Parts[1].At == 1250 && kg.Lines[0].Parts[1].At == 1250, "manual QRC and KRC timing");
        check(WordSources.Parse("[00:01]甲\n[00:04]乙", false, true) is { Origin: "QQ 音乐 · 逐行", Lines.Length: 2 }
            && WordSources.Parse("", true, true) == null, "manual line fallback and empty lyrics");
        TaskCompletionSource<SongChoice[]> delayedSearch = new();
        TaskCompletionSource<Entry?> delayedPick = new();
        int calls = 0;
        string last = "";
        Task<SongChoice[]> Fake(LyricProvider source, string query, CancellationToken token)
        {
            last = query;
            if (++calls == 1) return delayedSearch.Task;
            if (query == "无结果") return Task.FromResult<SongChoice[]>([]);
            if (query == "失败") throw new IOException();
            var entry = new Entry(source == LyricProvider.QQMusic ? qq : kg, "", song.Duration);
            return Task.FromResult<SongChoice[]>([
                new("月光落在安静的街道上", "Luma", "晚风", 200000, _ => Task.FromResult<Entry?>(entry)),
                new("月光落在安静的街道上 (Live)", "Luma / 星河", "夏夜音乐会", 224000, _ => delayedPick.Task),
                new("月光落在安静的街道上 (伴奏)", "Luma", "晚风", 200000, _ => Task.FromResult<Entry?>(null))
            ]);
        }
        void Click(System.Windows.Controls.Button button) =>
            button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        var picker = new PickSong(c.panel, c, song, Fake);
        picker.Show(); await Task.Delay(80);
        check(picker.NetEase.IsChecked == true && calls == 1 && !picker.Use.IsEnabled, "picker starts on NetEase only");
        picker.QQMusic.IsChecked = true;
        delayedSearch.SetResult([]);
        await Task.Delay(80);
        check(calls == 2 && picker.Results.Items.Count == 3 && last == $"{song.Title} {song.Artist}",
            "late search cannot replace QQ results");
        picker.Results.SelectedIndex = 1;
        await Task.Delay(80);
        capture(picker, "manual-search");
        Click(picker.Use);
        picker.Kugou.IsChecked = true;
        delayedPick.SetResult(new(qq, ""));
        await Task.Delay(50);
        check(picker.IsVisible && !picker.Use.IsEnabled && picker.Results.Items.Count == 3 && calls == 3,
            "switching to Kugou cancels pending selection");
        picker.QQMusic.IsChecked = true;
        check(calls == 3 && picker.Results.Items.Count == 3, "reuse same-query results by provider");
        picker.Query.Text = "无结果"; Click(picker.Search);
        check(picker.Results.Items.Count == 0 && picker.Status.Text.Contains("未找到"), "empty manual search");
        picker.Query.Text = "失败"; Click(picker.Search);
        check(picker.Search.IsEnabled && picker.Status.Text.Contains("失败"), "manual search can retry after errors");
        picker.Query.Text = "  月光  "; picker.Kugou.IsChecked = true;
        check(calls == 6 && last == "月光", "edited query resets all provider results");
        picker.Results.SelectedIndex = 2; Click(picker.Use);
        check(picker.IsVisible && picker.Status.Text.Contains("没有歌词"), "empty pick keeps picker open");
        picker.Results.SelectedIndex = 0; Click(picker.Use);
        check(!picker.IsVisible && Preferences.Read<Entry>(Catalog.Cache(song)) is
            { Manual: true, Lyrics.Origin: "酷狗 · 逐字" }, "Kugou pick saved as manual");
        picker = new PickSong(c.panel, c, song, Fake);
        picker.Show(); await Task.Delay(50);
        picker.QQMusic.IsChecked = true;
        picker.Results.SelectedIndex = 0; Click(picker.Use);
        check(!picker.IsVisible && Preferences.Read<Entry>(Catalog.Cache(song)) is
            { Manual: true, Lyrics.Origin: "QQ 音乐 · 逐字" }, "QQ pick replaces previous manual selection");
        delayedPick = new();
        picker = new PickSong(c.panel, c, song, Fake);
        picker.Show(); await Task.Delay(50);
        picker.Kugou.IsChecked = true;
        picker.Results.SelectedIndex = 1; Click(picker.Use);
        var next = new Track("下一首", "Luma", "", 200000, "test");
        Preferences.Write(Catalog.Cache(next), new Entry(qq, "", Manual: true));
        c.Update(new(next, false, 1, 0, "测试", null));
        delayedPick.SetResult(new(kg, ""));
        await Task.Delay(100);
        check(picker.Status.Text.Contains("已切换") && !picker.Use.IsEnabled &&
            Preferences.Read<Entry>(Catalog.Cache(next))?.Lyrics.Origin == qq.Origin &&
            Preferences.Read<Entry>(Catalog.Cache(song))?.Lyrics.Origin == qq.Origin, "track change rejects pending pick");
        picker.Close();
        delayedPick = new();
        picker = new PickSong(c.panel, c, next, Fake);
        picker.Show(); await Task.Delay(50);
        picker.Results.SelectedIndex = 1; Click(picker.Use);
        picker.Close();
        delayedPick.SetResult(new(kg, ""));
        await Task.Delay(50);
        check(Preferences.Read<Entry>(Catalog.Cache(next))?.Lyrics.Origin == qq.Origin, "closing picker discards late lyrics");
    }

    static async Task CheckWordUpgrade(Action<bool, string> check)
    {
        var song = new Track("词源测试", "甲", "", 180000, "cloudmusic.exe");
        var native = new Entry(Sheet.Parse("[00:00]作曲：甲\n[00:01]月光，落下\n[00:05]星辰", "网易云客户端 · 逐行"),
            "", song.Duration, 987);
        var qq = WordSources.Parse("[1200,500]月(1200,250)光(1450,250)\n[2100,300]落(2100,150)下(2250,150)\n[5200,400]星(5200,110)辰(5310,290)", false)!;
        var kg = WordSources.Parse("[1200,500]<0,250,0>月<250,250,0>光\n[2100,300]<0,150,0>落<150,150,0>下\n[5200,400]<0,110,0>星<110,290,0>辰", true)!;
        check(qq.Lines[2].Parts[1].At == 5310 && kg.Lines[2].Parts[1].At == 5310, "QRC absolute and KRC relative timing");
        check(WordSources.Matches(song, song.Title, "甲 / 乙", 181000) &&
            !WordSources.Matches(song, song.Title, "甲乙", 181000) &&
            !WordSources.Matches(song, song.Title + " (Live)", "甲", 180000) &&
            !WordSources.Matches(song, song.Title, "甲", 182100), "supplement verifies artist, version and duration");
        check(!WordUpgrade.Eligible(song, native with { Manual = true }) &&
            !WordUpgrade.Eligible(song, native with { Lyrics = qq with { Origin = "网易云 · 逐字" } }) &&
            !WordUpgrade.Eligible(song, native with { Lyrics = native.Lyrics with { Origin = "本地歌词" } }) &&
            !WordUpgrade.Eligible(song, native with { Lyrics = native.Lyrics with { Instrumental = true } }) &&
            !WordUpgrade.Eligible(song, native with { Lyrics = native.Lyrics with { Static = true } }) &&
            !WordUpgrade.Eligible(song with { Source = "other" }, native), "supplement eligibility exclusions");
        Sheet? Merge(Sheet source) => WordUpgrade.Merge(song, native.Lyrics, source);
        var result = Merge(qq)!;
        check(result.Lines.Select(l => l.Text).SequenceEqual(native.Lyrics.Lines.Select(l => l.Text)) &&
            result.Lines[0].Parts.Length == 0 && result.Lines[1].Parts[2].Index == 3 &&
            result.Lines[1].Parts[2].At == 2100 && result.Lines[2].At == 5200, "different segmentation preserves native credits, punctuation and syllables");
        check(Merge(qq with { Lines = [qq.Lines[0], qq.Lines[1], qq.Lines[2] with { Text = "星光" }] }) == null &&
            Merge(qq with { Lines = qq.Lines[..2] }) == null, "reject altered or truncated text");
        check(Merge(qq with { Lines = [qq.Lines[0], qq.Lines[1], new(7800, "星辰", [new(7800,200,0,1), new(8000,200,1,1)])] }) == null,
            "reject mismatched vocal anchors");
        check(Merge(qq with { Lines = [qq.Lines[0], qq.Lines[1], new(5200, "星辰", [new(5200,100,0,1), new(5100,100,1,1)])] }) == null,
            "reject reversed word times");
        check(WordSources.Matches(song, song.Title, "乙、甲、丙", song.Duration) &&
            WordSources.Matches(song with { Artist = "甲 / 乙" }, song.Title, "乙&甲", song.Duration) &&
            !WordSources.Matches(song with { Artist = "甲 / 乙" }, song.Title, "甲 / 丙", song.Duration) &&
            !WordSources.Matches(song, song.Title, "乙 / 甲乙", song.Duration), "collaboration order and whole artist credits");
        var rows = new[] { "风穿过树梢", "灯映在桥下", "水面有微光", "云飘过远山", "窗外下小雨", "风穿过树梢" };
        var plain = new Sheet(native.Lyrics.Origin, rows.Select((s, i) => new Line(4000 * i + 2000, s)).ToArray());
        Line TimedRow(int at, string text) => new(at, text,
            text.Select((_, i) => new Syllable(at + i * 300, 300, i, 1)).ToArray());
        var complete = new Sheet(kg.Origin, plain.Lines.Select(l => TimedRow(l.At + 100, l.Text)).ToArray());
        var patchy = complete with { Origin = qq.Origin, Lines = [
            TimedRow(200, "制谱 Music Copyist：甲"), TimedRow(2100, "風穿過樹梢"), complete.Lines[1],
            TimedRow(10100, "水面有星光"), .. complete.Lines[3..]] };
        var partial = WordUpgrade.Merge(song, plain, patchy)!;
        check(partial.Lines.Select(l => l.Text).SequenceEqual(rows) &&
            partial.Lines[0].At == 2100 && partial.Lines[5].At == 22100 &&
            ReferenceEquals(partial.Lines[2], plain.Lines[2]) && partial.Lines.Count(l => l.Parts.Length > 1) == 5,
            "different credit, script and one changed line preserve original text and chorus positions");
        var gap = WordUpgrade.Merge(song, plain, complete with { Lines = [..complete.Lines[..2], ..complete.Lines[3..]] });
        check(gap?.Lines[2].Parts.Length == 0 && gap.Lines[3].At == 14100, "resume alignment after omitted line");
        var clipped = WordUpgrade.Merge(song, plain, complete with { Lines = [
            TimedRow(2100, rows[0]) with { Parts = [new(2100,300,0,3), new(6100,300,3,2)] },
            ..complete.Lines[1..]] });
        check(clipped?.Lines[0].Parts.Length == 0 && clipped.Lines[1].At == 6100, "do not map a phrase across the next line");
        check(WordUpgrade.Merge(song, plain, complete with { Lines = complete.Lines[..3] }) == null &&
            WordUpgrade.Merge(song, plain, complete with { Lines = plain.Lines.Select(l => TimedRow(l.At+3000, l.Text)).ToArray() }) == null,
            "reject sparse coverage and wrong performance times");
        var credits = new Sheet(qq.Origin, [..qq.Lines, TimedRow(8000, "编曲 Arranger：甲"), TimedRow(16000, "乐队 Orchestra：乙")]);
        check(Merge(credits) != null, "exclude bilingual production credits on short tracks");
        var longer = native with { Lyrics = plain, ClientId = 923 };
        var ranked = await WordUpgrade.Find(song, longer, default,
            (_,_) => Task.FromResult<Sheet?>(patchy), (_,_) => Task.FromResult<Sheet?>(complete));
        check(ranked?.Origin == kg.Origin, "prefer more verified word lines over provider order");
        var tie = await WordUpgrade.Find(song, longer with { ClientId = 924 }, default,
            (_,_) => Task.FromResult<Sheet?>(complete with { Origin = qq.Origin }), (_,_) => Task.FromResult<Sheet?>(complete));
        check(tie?.Origin == qq.Origin, "prefer QQ at equal coverage");
        var partialEntry = longer with { ClientId = 925 };
        await WordUpgrade.Find(song, partialEntry, default, (_,_) => Task.FromResult<Sheet?>(patchy), (_,_) => Task.FromResult<Sheet?>(null));
        int retries = 0;
        Task<Sheet?> Offline(Track _, CancellationToken ct) { retries++; return Task.FromResult<Sheet?>(null); }
        var replay = await WordUpgrade.Find(song, partialEntry, default, Offline, Offline);
        check(retries == 0 && replay?.Lines[2].Parts.Length == 0 && replay.Lines[3].Parts.Length == 5,
            "partial cache replay preserves fallback rows without network");
        int calls = 0;
        Task<Sheet?> Miss(Track _, CancellationToken ct) { calls++; return Task.FromResult<Sheet?>(null); }
        Task<Sheet?> Fetch(Track _, CancellationToken ct) { calls++; return Task.FromResult<Sheet?>(kg); }
        Task<Sheet?> Fail(Track _, CancellationToken ct) => Task.FromException<Sheet?>(new IOException());
        Preferences.Write(WordUpgrade.Cache(song), new { ClientId = -1 });
        check(await WordUpgrade.Find(song, native, default, Fail, Miss) == null, "source errors retain line lyrics");
        check((await WordUpgrade.Find(song, native, default, Fail, Fetch))?.Origin == kg.Origin, "Kugou upgrade after QQ failure");
        calls = 0;
        check((await WordUpgrade.Find(song, native, default, Miss, Miss))?.Origin == kg.Origin && calls == 0,
            "offline upgrade cache avoids requests");
        check(await WordUpgrade.Find(song, native with { ClientId = 989 }, default, Miss, Miss) == null && calls == 2,
            "cache bound to verified client ID");
        check(await WordUpgrade.Find(song, native with { Lyrics = Sheet.Parse("[00:01]歌词已变\n[00:05]星辰", native.Lyrics.Origin) },
            default, Miss, Miss) == null, "recheck text on cache hit");
        using var stop = new CancellationTokenSource();
        var gate = new TaskCompletionSource<Sheet?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = WordUpgrade.Find(song, native with { ClientId = 991 }, stop.Token, (_,_) => gate.Task, Fetch);
        stop.Cancel();
        try { await late; check(false, "cancellation"); }
        catch (OperationCanceledException) { check(true, "superseded song cannot publish or cache"); }
        gate.SetResult(qq);
    }
    static async Task CheckLiveWords(TextWriter log)
    {
        var song = new Track("小胡同", "郑润泽", "", 276588, "cloudmusic.exe");
        using var limit = new CancellationTokenSource(15000);
        var native = await Catalog.Download(new Candidate(1926623288, song.Title, song.Artist, "", song.Duration, ""), limit.Token);
        if (native == null || !WordUpgrade.Eligible(song, native))
            throw new Exception("Expected line-only original fixture");
        void Report(string name, Sheet? sheet)
        {
            log.WriteLine($"{name}: {sheet?.Lines.Length} lines, {sheet?.Lines.Sum(l => l.Parts.Length)} words");
            if (sheet != null && name != "native")
            {
                var merged = WordUpgrade.Merge(song, native.Lyrics, sheet);
                log.WriteLine($"{name} upgraded lines={merged?.Lines.Count(l => l.Parts.Length > 0)}");
            }
        }
        Report("native", native.Lyrics);
        async Task<Sheet?> Test(string name, WordUpgrade.Source fetch, CancellationToken ct)
        {
            try
            {
                var raw = await fetch(song, ct);
                Report(name, raw);
                return raw;
            }
            catch (Exception e) { log.WriteLine(name + " " + e.GetType().Name); return null; }
        }
        Preferences.Write(WordUpgrade.Cache(song), new { ClientId = -1 });
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var result = await WordUpgrade.Find(song, native, limit.Token,
            (_, ct) => Test("qq", (t, c) => WordSources.FromQQ(t, c), ct),
            (_, ct) => Test("kg", (t, c) => WordSources.FromKugou(t, c), ct));
        if (result == null || !result.Lines.Select(l => l.Text).SequenceEqual(native.Lyrics.Lines.Select(l => l.Text)) ||
            result.Lines.Count(l => l.Parts.Length > 0) < 40) throw new Exception("No verified lyric upgrade");
        log.WriteLine($"PASS {result.Origin} lines={result.Lines.Count(l => l.Parts.Length > 0)} elapsed={timer.ElapsedMilliseconds}ms");
        Task<Sheet?> Offline(Track _, CancellationToken ct) => Task.FromResult<Sheet?>(null);
        var cached = await WordUpgrade.Find(song, native, limit.Token, Offline, Offline);
        if (cached?.Origin != result.Origin) throw new Exception("No offline match");
        log.WriteLine("PASS offline replay");
        log.WriteLine("DONE");
    }
    static void CheckDirectClock(Action<bool, string> check)
    {
        var old = CloudClock.Layout.ForVersion("3.1.45.205680");
        var current = CloudClock.Layout.ForVersion("3.1.46.205697");
        check(old is { Size: 0x2714000, Audio: 0x22032f0, Position: 0x2196268 } &&
            current is { Size: 0x2726000, Audio: 0x2213590, Position: 0x21a6288 } &&
            old.Hash != current.Hash, "direct clock uses separate verified builds");
        check(CloudClock.Layout.ForVersion(null) == null && CloudClock.Layout.ForVersion("3.1.46.205698") == null &&
            CloudClock.Layout.ForVersion("3.1.46") == null, "direct clock refuses unknown builds");
        var song = new Track("A", "B", "", 200000, "cloudmusic.exe");
        var live = new CloudSample(123, 20000, 200000, true, 1000);
        var guard = new CloudTimeline();
        bool Valid(CloudSample s, long id = 0) => guard.Accept(s, song, id, s.Tick, out _);
        check(!guard.Accept(live, song with { Source = "other" }, 0, 1000, out _), "direct NetEase only");
        check(!Valid(live with { At = double.NaN }) && !Valid(live with { Duration = double.PositiveInfinity })
            && !Valid(live with { At = -1 }) && !Valid(live with { At = 200001 })
            && !Valid(live with { Duration = 0 }), "direct invalid times rejected");
        check(!Valid(live, 456) && !Valid(live with { Id = 0 }) && !Valid(live with { Duration = 203000 }),
            "direct reject ID or duration mismatch");
        check(!guard.Accept(live, song, 123, 1550, out _), "direct reject late sample");
        check(Valid(live, 123), "direct mid-song");
        check(guard.Accept(live with { Tick = 1240 }, song, 123, 1240, out var duplicate) && duplicate,
            "direct duplicate does not rewind");
        check(!Valid(live with { Tick = 2100 }), "direct frozen while playing falls back");
        check(Valid(live with { Tick = 2300, Playing = false }) &&
            Valid(live with { Tick = 4400, Playing = false }), "direct paused clock remains valid");
        check(!Valid(live with { Id = 234 }), "direct ignore new ID with stale metadata");
        var next = new Track("C", "B", "", 0, "cloudmusic.exe");
        check(!guard.Accept(live, next, 0, 1000, out _) &&
            guard.Accept(live with { Id = 234, At = 0 }, next, 0, 1000, out _), "direct reject previous song after switch");
        var clock = new PlayClock();
        clock.Follow(20000, true, 1, 1000, false);
        check(clock.Position(1080) == 20080, "direct compensate delivery delay");
        clock.Follow(20220, true, 1, 1233, true);
        check(clock.Position(1300) == 20300, "direct suppress minor jitter");
        clock.Follow(20600, true, 1.5, 1400, true);
        check(clock.Position(1600) == 20900, "direct sub-second correction and rate");
        clock.Follow(90100, false, 1, 1800, true);
        check(clock.Position(3300) == 90100, "direct paused seek");
        clock.Follow(8000, true, 1, 3400, true);
        check(clock.Position(3500) == 8100, "direct backward seek and resume");
        clock.AlignDirect(9500, 3500);
        clock.Follow(8350, true, 1, 3750, true);
        check(clock.ManuallyAligned && clock.Position(3750) == 9750, "direct manual alignment survives polling");
        clock.Follow(35000, true, 1, 4000, true);
        check(!clock.ManuallyAligned && clock.Position(4100) == 35100, "direct seek clears manual correction");
        clock.Set(null, true, 1, 4200);
        check(clock.Position(4400) == 35400, "direct to local fallback preserves clock");
        clock.Follow(44500, true, 1, 4500, false);
        check(clock.Position(4500) == 44500, "direct reattach corrects fallback");
    }
    static void CheckLight(Action<bool, string> check)
    {
        // A blank foreground lets us measure just the light layer in isolation.
        const int em = 48, side = 160;
        var face = new Typeface("Microsoft YaHei UI");
        FormattedText Format(string s) => new(s, System.Globalization.CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight, face, em, Brushes.White, 1);
        var text = Format("田");
        Cue[] cues = Reveal.Sequence(new Line(0, "田"), 2000);
        var strip = new MistStrip("田", text, Format, cues, em, 1, Brushes.Red, (_, _) => { });
        var ink = strip.Ink;
        (int extent, int peak, int core) Measure(double time)
        {
            var v = new DrawingVisual();
            using (var dc = v.RenderOpen())
                strip.Paint(dc, cues, time, side / 2 - ink.Left - ink.Width / 2, 40, 1, 1);
            var image = new RenderTargetBitmap(side, side, 96, 96, PixelFormats.Pbgra32);
            image.Render(v);
            var pixels = new byte[side * side * 4];
            image.CopyPixels(pixels, side * 4, 0);
            int extent = 0, peak = 0, core = 0;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                int red = pixels[i + 2], distance = Math.Abs((i / 4) % side - side / 2);
                // Gaussian blur and premultiplied blending each round to 8-bit channels.
                if (Math.Abs(pixels[i] - red * .3) > 3 || Math.Abs(pixels[i + 1] - red * .3) > 3)
                    throw new Exception("halo and wave should mix red with 30% white");
                if (red > 2) extent = Math.Max(extent, distance);
                if (distance > em * .7) peak = Math.Max(peak, red);
                core = Math.Max(core, red);
            }
            return (extent, peak, core);
        }
        var early = Measure(675);
        var late = Measure(1080);
        check(late.extent > early.extent + 4 && late.peak is > 0 and <= 24, "soft wave expands beyond glyph");
        check(Measure(750).core is > 100 and < 205 && late.core > late.peak, "pale halo peaks above wave");
        check(Measure(0).core == 0 && Measure(1500).core == 0 && Measure(double.NegativeInfinity).core == 0,
            "no light on preview or settled glyphs");
    }
    static async Task CheckClient(Action<bool, string> check)
    {
        const string row = """
            {"id":123,"name":"月光 (Live)","artists":[{"name":"甲"},{"name":"乙"}],"album":{"name":"现场"},"duration":210000}
            """;
        var track = new Track("月光 (Live)", "甲", "", 0, "cloudmusic.exe");
        var song = ClientLyrics.Match(track, 123, row)!;
        check(song is { Id: 123, Duration: 210000 }, "client ID with first artist only");
        check(ClientLyrics.Match(track with { Artist = "甲 / 乙" }, 123, row) != null, "client artist list");
        check(ClientLyrics.Match(track with { Title = "月光" }, 123, row) == null, "reject studio vs live");
        check(ClientLyrics.Match(track with { Artist = "乙" }, 123, row) == null, "reject different singer");
        check(ClientLyrics.Match(track with { Album = "其他" }, 123, row) == null, "reject different album");
        check(ClientLyrics.Match(track with { Duration = 193000 }, 123, row) == null, "reject different duration");
        check(ClientLyrics.Match(track, 321, row) == null, "reject inconsistent ID");
        check(ClientLyrics.Match(track with { Source = "other" }, 123, row) == null, "client only for NetEase");
        var root = Path.Combine(Preferences.Root, "fixture");
        var queueDir = Directory.CreateDirectory(Path.Combine(root, "webdata", "file"));
        var queue = Path.Combine(queueDir.FullName, "playingList");
        File.WriteAllText(queue, "{\"list\":[{\"track\":" + row + "}]}");
        check(ClientLyrics.FromQueue(root, track)?.Id == 123, "unique track in playback queue");
        File.WriteAllText(queue, "{\"list\":[{\"track\":" + row + "},{\"track\":" + row.Replace("123", "456") + "}]}");
        check(ClientLyrics.FromQueue(root, track) == null, "ambiguous queue versions rejected");
        Directory.CreateDirectory(Path.Combine(root, "Temp"));
        string path = Path.Combine(root, "Temp", "202cb962ac59075b964b07152d234b70");
        File.WriteAllText(path, "{\"code\":200,");
        check(ClientLyrics.ReadFile(root, song) == null, "partial client write");
        File.WriteAllText(path, """{"code":200,"noLyric":true}""");
        check(ClientLyrics.ReadFile(root, song)?.Lyrics.Instrumental == true, "client instrumental flag");
        File.WriteAllText(path, """{"code":200,"lrc":{"lyric":"[00:02]月光"},"yrc":{"lyric":"[2000,300](2000,200,0)月(2200,100,0)光"}}""");
        var local = ClientLyrics.ReadFile(root, song)!;
        check(local is { ClientId: 123, Lyrics.Origin: "网易云客户端 · 逐字" } &&
            local.Lyrics.Lines[0].Parts.Length == 2, "client filename and YRC");
        check(ClientLyrics.ReadFile(root, song with { Id = 124 }) == null, "never take newest unrelated file");
        var manual = new Entry(Sheet.Parse("手选", "网易云 · 静态"), "", Manual: true);
        Preferences.Write(Catalog.Cache(track, local), local);
        Preferences.Write(Catalog.Cache(track, manual), manual);
        Entry? result = null;
        Task Accept(Entry? e) { result = e; return Task.CompletedTask; }
        await Catalog.Resolve(track, default, Accept, root);
        check(result?.Manual == true, "manual match wins over client cache");
        Preferences.Write(Catalog.Cache(track), new Entry(Sheet.Parse("导入", "本地歌词 · 静态"), ""));
        await Catalog.Resolve(track, default, Accept, root);
        check(result?.Lyrics.Lines[0].Text == "导入", "legacy local import wins");
        Preferences.Write(Catalog.Cache(track), manual with { Manual = false });
        await Catalog.Resolve(track, default, Accept, root);
        check(result?.ClientId == 123 && Preferences.Read<Entry>(Catalog.Cache(track))?.ClientId == 0,
            "offline client cache and legacy file coexist");
    }
    static async Task CheckCadence(TextWriter log)
    {
        Preferences.Write("settings.json", new Preferences { Size = 29, Tint = "#D3BEFF", Opacity = 86 });
        using var c = new Controller();
        var song = new Track("Luma", "Cadence", "", 30000, "test");
        const string text = "月光落在安静的街道上";
        var line = new Line(0, text, Enumerable.Range(0, text.Length)
            .Select(i => new Syllable(i * 1000, 1000, i, 1)).ToArray());
        var entry = new Entry(new Sheet("逐字", [line, new Line(10000, "晚风吹过了窗台")]), "");
        Preferences.Write(Catalog.Cache(song), entry);
        c.Update(new(song, true, 1, 0, "测试", null));
        await Task.Delay(1200);
        var times = new List<double>(600);
        var canvas = (Subtitle)c.overlay.Content;
        void Paint(FogFrame _) => times.Add(PlayClock.Milliseconds);
        canvas.FogChanged += Paint;
        await Task.Delay(6000);
        canvas.FogChanged -= Paint;
        if (times.Count < 2 || c.overlay.BackdropHandle == 0) throw new Exception("Missing lyric frames or backdrop");
        log.WriteLine($"Single mixed backdrop: {c.overlay.BackdropMixed}");
        var intervals = times.Zip(times.Skip(1), (a,b) => b-a).Order().ToArray();
        log.WriteLine($"WPF active YRC paints={times.Count} fps={1000 / intervals.Average():F2} " +
            $"p50={intervals[intervals.Length / 2]:F2}ms p95={intervals[(int)(intervals.Length * .95)]:F2}ms");
        c.Update(new(song, false, 1, 7500, "测试", null));
        await Task.Delay(200);
        times.Clear();
        canvas.FogChanged += Paint;
        await Task.Delay(400);
        canvas.FogChanged -= Paint;
        log.WriteLine($"Paused paints={times.Count}");
    }
    static async Task Benchmark(TextWriter log)
    {
        using var proc = System.Diagnostics.Process.GetCurrentProcess();
        using var c = new Controller();
        var song = new Track("Luma", "Demo", "", 90000, "cloudmusic.exe");
        string[] text = ["月光落在安静的街道上", "晚风吹过了窗台", "看星光轻轻洒落在窗外", "一盏灯还亮着"];
        var lines = Enumerable.Range(0, 24).Select(i => {
            var line = text[i % 4];
            return new Line(i * 3800, line, Enumerable.Range(0, line.Length)
                .Select(j => new Syllable(i * 3800 + j * 300, 285, j, 1)).ToArray());
        }).ToArray();
        Preferences.Write(Catalog.Cache(song), new Entry(new Sheet("逐字", lines), ""));
        c.Update(new(song, true, 1, 0, "测试", null));
        await Task.Delay(1800);
        async Task Sample(string label, int duration)
        {
            proc.Refresh();
            var cpu = proc.TotalProcessorTime;
            var start = System.Diagnostics.Stopwatch.StartNew();
            long allocations = GC.GetTotalAllocatedBytes();
            await Task.Delay(duration);
            proc.Refresh();
            var busy = (proc.TotalProcessorTime - cpu).TotalSeconds / start.Elapsed.TotalSeconds;
            log.WriteLine($"{label} {start.Elapsed.TotalSeconds:F1}s CPU={100 * busy / Environment.ProcessorCount:F3}% cores={Environment.ProcessorCount} allocated={(GC.GetTotalAllocatedBytes()-allocations)/1048576d:F2}MiB private={proc.PrivateMemorySize64/1048576d:F2}MiB working={proc.WorkingSet64/1048576d:F2}MiB");
        }
        await Sample("YRC", 30000);
        c.Update(new(song, false, 1, 32000, "测试", null));
        await Sample("paused", 6000);
        await Sample("hidden", 4000);
    }
}
#endif


