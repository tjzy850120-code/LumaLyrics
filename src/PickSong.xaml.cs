using System.Windows.Controls;
using System.Windows.Input;

namespace Luma;

partial class PickSong : Window
{
    readonly Controller app;
    readonly Track song;
    readonly Func<LyricProvider, string, CancellationToken, Task<SongChoice[]>> search;
    readonly Dictionary<LyricProvider, SongChoice[]> cache = [];
    CancellationTokenSource? pending;
    LyricProvider provider;

    internal PickSong(PanelWindow owner, Controller app, Track song,
        Func<LyricProvider, string, CancellationToken, Task<SongChoice[]>>? search = null)
    {
        this.app = app;
        this.song = song;
        this.search = search ?? WordSources.SearchManual;
        InitializeComponent();
        Owner = owner;
        MaxHeight = SystemParameters.WorkArea.Height - 12;
        foreach (string key in new[] { "Bg", "Ink", "Card", "Purple" }) Resources[key] = owner.Resources[key];
        foreach (RadioButton tab in Providers.Children)
        {
            tab.Style = (Style)owner.Resources["Tab"];
            tab.Checked += async (_, _) =>
            {
                provider = (LyricProvider)tab.Tag;
                await Find();
            };
        }
        Query.Text = $"{song.Title} {song.Artist}".Trim();
        Query.TextChanged += (_, _) =>
        {
            Reset();
            cache.Clear();
            Status.Text = "输入歌名或歌手，按回车搜索。";
        };
        Loaded += async (_, _) => await Find();
        Closed += (_, _) => Reset();
        Search.Click += async (_, _) => await Find(refresh: true);
        Results.SelectionChanged += (_, _) => Use.IsEnabled = Results.SelectedItem != null && pending == null;
        Use.Click += async (_, _) => await Choose();
        Results.MouseDoubleClick += async (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Left && e.OriginalSource is DependencyObject element &&
                ItemsControl.ContainerFromElement(Results, element) is ListBoxItem { IsSelected: true }) await Choose();
        };
        Results.PreviewKeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            await Choose();
        };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }

    void Reset()
    {
        var old = pending;
        pending = null;
        old?.Cancel();
        Results.ItemsSource = null;
        Results.IsEnabled = true;
        Search.IsEnabled = true;
    }

    async Task Find(bool refresh = false)
    {
        Reset();
        string query = Query.Text.Trim();
        if (query.Length == 0) { Status.Text = "请输入歌名或歌手。"; return; }
        if (refresh) cache.Remove(provider);
        if (!cache.TryGetValue(provider, out var rows))
        {
            Status.Text = "正在搜索…";
            var source = provider;
            if (await Request(ct => search(source, query, ct), "搜索失败，请重试或切换来源。") is not { } found) return;
            rows = found;
            if (rows.Length > 0) cache[source] = rows;
        }
        Results.ItemsSource = rows;
        if (rows.Length > 0) Results.ScrollIntoView(rows[0]);
        Status.Text = rows.Length == 0 ? "未找到结果，请简化歌名或切换来源。" : $"找到 {rows.Length} 个版本，双击即可使用。";
    }

    async Task Choose()
    {
        if (!Use.IsEnabled || Results.SelectedItem is not SongChoice row) return;
        if (app.Track?.Key != song.Key) { ChangedSong(); return; }
        Status.Text = "正在获取歌词…";
        if (await Request(row.Download, "获取歌词失败，请重试或切换来源。") is not { } result) return;
        if (app.Track?.Key != song.Key) { ChangedSong(); return; }
        app.Apply(song, result);
        Close();
    }

    void ChangedSong()
    {
        Reset();
        Providers.IsEnabled = Query.IsEnabled = Search.IsEnabled = false;
        Status.Text = "歌曲已切换，请重新打开匹配窗口。";
    }

    // Changing tabs, editing the query or closing the window supersedes both
    // searches and downloads, even when a provider ignores cancellation.
    async Task<T?> Request<T>(Func<CancellationToken, Task<T>> run, string error) where T : class?
    {
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        pending = request;
        Use.IsEnabled = Results.IsEnabled = Search.IsEnabled = false;
        try
        {
            var result = await run(request.Token);
            if (pending != request) return null;
            request.Token.ThrowIfCancellationRequested();
            if (result == null) Status.Text = "此版本没有歌词，请选择其他版本。";
            return result;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (pending == request) Status.Text = request.IsCancellationRequested ? "请求超时，请重试或切换来源。" : error;
            return null;
        }
        finally
        {
            if (pending == request)
            {
                pending = null;
                Results.IsEnabled = Search.IsEnabled = true;
                Use.IsEnabled = Results.SelectedItem != null;
            }
        }
    }
}
