using Microsoft.Win32;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Text.RegularExpressions;
using Forms = System.Windows.Forms;

namespace Luma;

partial class PanelWindow : Window
{
    readonly Preferences p;
    readonly Controller app;
    bool updating;
    const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Startup = "LumaLyrics";
    internal PanelWindow(Controller controller, Preferences settings)
    {
        app = controller; p = settings;
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height - 12;
        Theme();
        Look.Checked += Page; Timing.Checked += Page; Other.Checked += Page;
        FontsList.ItemsSource = new Dictionary<string, string> { { p.Font, p.Font == "Microsoft YaHei UI" ? "微软雅黑 UI" : p.Font } };
        FontsList.SelectedValue = p.Font;
        FontsList.DropDownOpened += LoadFonts;
        FontsList.SelectionChanged += (_, _) => { if (FontsList.SelectedValue is string name) { p.Font = name; app.Style(); } };
        UpdateSize();
        OpacityBar.Value = p.Opacity;
        OpacityLabel.Text = p.Opacity + "%";
        SizeBar.ValueChanged += (_, _) => { if (!updating) { p.Size = (int)SizeBar.Value; SizeLabel.Text = p.Size.ToString(); app.Style(); } };
        OpacityBar.ValueChanged += (_, _) => { p.Opacity = (int)OpacityBar.Value; OpacityLabel.Text = p.Opacity + "%"; app.Style(); };
        Swatches();
        void Bind(CheckBox box, bool current, Action<bool> update)
        {
            box.IsChecked = current;
            box.Click += (_, _) => { update(box.IsChecked == true); app.Style(); };
        }
        Bind(EnabledBox, p.Enabled, v => p.Enabled = v);
        WordStyle.SelectedIndex = !p.Words ? 2 : p.Mist ? 0 : 1;
        WordStyle.SelectionChanged += (_, _) =>
        {
            p.Words = WordStyle.SelectedIndex != 2;
            p.Mist = WordStyle.SelectedIndex == 0;
            app.Style();
        };
        Bind(NextBox, p.Next, v => p.Next = v);
        Bind(AnimateBox, p.Animate, v => p.Animate = v);
        Bind(OutlineBox, p.Outline, v => p.Outline = v);
        Bind(ShadowBox, p.Shadow, v => p.Shadow = v);
        Bind(BackdropBox, p.Backdrop, v => p.Backdrop = v);
        Bind(DirectBox, p.DirectClock, app.SetDirectClock);
        Bind(WordsBox, p.SupplementWords, app.SetSupplementWords);
        try { StartupBox.IsChecked = Registry.CurrentUser.OpenSubKey(RunPath)?.GetValue(Startup) != null; } catch { StartupBox.IsEnabled = false; }
        StartupBox.Click += (_, _) =>
        {
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(RunPath);
                if (StartupBox.IsChecked == true) key.SetValue(Startup, $"\"{Environment.ProcessPath}\" --background");
                else key.DeleteValue(Startup, false);
            }
            catch { StartupBox.IsChecked = StartupBox.IsChecked != true; Hint.Text = "未能更改开机启动设置"; }
        };
        Reset.Click += (_, _) => app.Reset();
        Previous.Click += (_, _) => app.Control(-1);
        Toggle.Click += (_, _) => app.Control(0);
        Skip.Click += (_, _) => app.Control(1);
        Scrub.AddHandler(MouseLeftButtonUpEvent, new MouseButtonEventHandler((_, _) => app.Control(2, (int)Scrub.Value)), true);
        Plus.Click += (_, _) => app.OffsetBy(100);
        Minus.Click += (_, _) => app.OffsetBy(-100);
        StaticText.SelectionChanged += (_, _) => { if (StaticText.SelectedIndex >= 0) app.SelectStatic(StaticText.SelectedIndex); };
        LinePicker.SelectionChanged += (_, _) =>
        {
            if (LinePicker.SelectedIndex is int i && i >= 0)
            {
                app.AlignLine(i);
                LinePicker.SelectedIndex = -1;
            }
        };
        Calibrate.Click += (_, _) =>
        {
            if (Regex.Match(Seek.Text.Trim(), @"^(\d{1,3}):([0-5]\d)$") is { Success: true } m)
            {
                app.Align((int.Parse(m.Groups[1].Value) * 60 + int.Parse(m.Groups[2].Value)) * 1000);
                Keyboard.ClearFocus();
            }
            else Detail.Text = "请以 分:秒 输入播放进度，例如 01:23。";
        };
        Match.Click += (_, _) => { if (app.Track != null) new PickSong(this, app, app.Track).ShowDialog(); };
        Import.Click += (_, _) =>
        {
            var song = app.Track;
            if (song == null) return;
            var dialog = new OpenFileDialog { Filter = "歌词和文本|*.lrc;*.yrc;*.txt|所有文件|*.*" };
            if (dialog.ShowDialog(this) != true || app.Track?.Key != song.Key) return;
            try
            {
                if (new FileInfo(dialog.FileName).Length > 2_000_000) throw new InvalidDataException();
                var sheet = Catalog.Classify(Sheet.Parse(File.ReadAllText(dialog.FileName, new System.Text.UTF8Encoding(false, true)), "本地歌词"), false)
                    ?? throw new InvalidDataException();
                app.Apply(song, new(sheet, ""));
            }
            catch { Detail.Text = "未读到有效内容，请选择 UTF-8 格式的 LRC、YRC 或 TXT 文件。"; }
        };
        SongChanged(null);
    }
    async void LoadFonts(object? sender, EventArgs args)
    {
        FontsList.DropDownOpened -= LoadFonts;
        var lang = XmlLanguage.GetLanguage("zh-CN");
        try
        {
            var fonts = await Task.Run(() => Fonts.SystemFontFamilies.GroupBy(f => f.Source)
                .ToDictionary(g => g.Key, g => g.First().FamilyNames.TryGetValue(lang, out var label) ? label : g.Key));
            fonts.TryAdd(p.Font, p.Font);
            FontsList.ItemsSource = fonts.OrderBy(k => k.Value);
            FontsList.SelectedValue = p.Font;
        }
        catch
        {
            FontsList.DropDownOpened += LoadFonts;
            Hint.Text = "未能读取系统字体，请重新打开字体列表。";
        }
    }
    public void Theme()
    {
        bool dark = false;
        try { dark = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0; } catch { }
        void Set(string key, string light, string night) => Resources[key] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? night : light));
        Set("Bg", "#F3F3F9", "#1B1B22"); Set("Card", "#FFFFFF", "#282830");
        Set("Ink", "#252332", "#F3F1FF"); Set("Purple", "#6641C0", "#BFA9FF");
    }
    void Page(object sender, RoutedEventArgs args)
    {
        Appearance.Visibility = Look.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        Sync.Visibility = Timing.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        General.Visibility = Other.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }
    void Swatches()
    {
        ColorsRow.Children.Clear();
        string[] palette = ["#FFFDF7", "#FFE6A3", "#FFBBD0", "#B4EDDC", "#B9DDFF", "#D3BEFF"];
        foreach (var hex in palette.Append("+"))
        {
            bool custom = hex == "+";
            bool selected = custom ? !palette.Contains(p.Tint) : p.Tint == hex;
            var dot = new Border
            {
                Width = 26,
                Height = 26,
                CornerRadius = new(13),
                Margin = new(2, 0, 2, 0),
                Padding = new(2),
                BorderThickness = new(1.6),
                Cursor = Cursors.Hand,
                BorderBrush = selected ? Brushes.MediumPurple : Brushes.Transparent,
                ToolTip = custom ? "自定义颜色" : hex
            };
            dot.Child = custom ? new TextBlock { Text = "+", TextAlignment = TextAlignment.Center, FontSize = 14 } :
                new Ellipse { Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)), Stroke = new SolidColorBrush(Color.FromArgb(70, 100, 100, 100)) };
            dot.MouseLeftButtonUp += (_, _) =>
            {
                if (custom)
                {
                    using var dlg = new Forms.ColorDialog { FullOpen = true, Color = System.Drawing.ColorTranslator.FromHtml(p.Tint) };
                    if (dlg.ShowDialog() != Forms.DialogResult.OK) return;
                    p.Tint = $"#{dlg.Color.R:X2}{dlg.Color.G:X2}{dlg.Color.B:X2}";
                }
                else p.Tint = hex;
                Swatches(); app.Style();
            };
            ColorsRow.Children.Add(dot);
        }
    }
    public void UpdateSize()
    {
        updating = true; SizeBar.Value = p.Size; SizeLabel.Text = p.Size.ToString(); updating = false;
    }
    internal void SongChanged(Track? t)
    {
        Song.Text = t?.Title ?? "等待播放"; Artist.Text = t?.Artist ?? "打开网易云音乐，播放一首歌";
        Song.ToolTip = t?.Title; Artist.ToolTip = t?.Artist;
        Transport.Visibility = Scrub.Visibility = Visibility.Collapsed;
        LinePicker.ItemsSource = null; LinePicker.IsEnabled = false;
        StaticText.ItemsSource = null; StaticText.Visibility = Visibility.Collapsed;
        SyncTools.Visibility = Visibility.Visible;
        Artwork.ImageSource = null;
        Match.IsEnabled = Import.IsEnabled = Plus.IsEnabled = Minus.IsEnabled = Seek.IsEnabled = Calibrate.IsEnabled = t != null;
        Detail.Text = t == null ? "播放歌曲后可重新匹配或导入歌词。" : "正在获取歌词…";
        Info.Text = t == null ? "●  正在预览示例歌词" : "●  正在连接播放器";
        Offset.Text = app.Offset + " ms";
    }
    public void UpdateArt(byte[] data)
    {
        using var ms = new MemoryStream(data);
        var bitmap = new BitmapImage(); bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.DecodePixelWidth = 180; bitmap.StreamSource = ms; bitmap.EndInit(); bitmap.Freeze();
        Artwork.ImageSource = bitmap;
    }
}

sealed class PickSong : Window
{
    public PickSong(PanelWindow owner, Controller app, Track song)
    {
        Title = "匹配网易云歌词"; Owner = owner; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = 410; Height = 390; ResizeMode = ResizeMode.NoResize;
#pragma warning disable WPF0001
        ThemeMode = ThemeMode.System;
#pragma warning restore WPF0001
        Background = owner.Background; Foreground = owner.Foreground;
        var layout = new DockPanel { Margin = new(16) };
        var top = new DockPanel();
        var query = new TextBox { Text = song.Title + " " + song.Artist };
        var search = new Button { Content = "搜索", IsDefault = true, Margin = new(8, 0, 0, 0) };
        var status = new TextBlock { Margin = new(0, 8, 0, 8), Text = "双击选择正确的歌曲版本" };
        var use = new Button { Content = "使用所选歌词", Margin = new(0, 8, 0, 0) };
        var list = new ListBox();
        void DockIt(DockPanel container, UIElement element, Dock dock) { DockPanel.SetDock(element, dock); container.Children.Add(element); }
        DockIt(top, search, Dock.Right); top.Children.Add(query);
        DockIt(layout, top, Dock.Top); DockIt(layout, status, Dock.Top); DockIt(layout, use, Dock.Bottom);
        layout.Children.Add(list); Content = layout;
        var cts = new CancellationTokenSource();
        Closed += (_, _) => cts.Cancel();
        async Task Search()
        {
            if (!search.IsEnabled) return;
            list.ItemsSource = null; status.Text = "正在搜索…"; search.IsEnabled = false;
            try
            {
                var items = await Catalog.Search(query.Text, cts.Token);
                list.ItemsSource = items; status.Text = items.Length == 0 ? "未找到结果，试试简化歌名。" : "双击选择正确的歌曲版本";
            }
            catch { status.Text = "搜索失败，请检查网络。"; }
            finally { search.IsEnabled = true; }
        }
        async Task Choose()
        {
            if (!use.IsEnabled || list.SelectedItem is not Candidate c) return;
            use.IsEnabled = search.IsEnabled = false;
            try
            {
                var result = await Catalog.Download(c, cts.Token);
                if (cts.IsCancellationRequested) return;
                if (app.Track?.Key != song.Key) { status.Text = "歌曲已切换，请重新打开匹配窗口。"; return; }
                if (result == null) { status.Text = "此版本没有歌词内容，请换一个版本。"; return; }
                app.Apply(song, result); Close();
            }
            catch { status.Text = "获取歌词失败，请重试。"; }
            finally { use.IsEnabled = search.IsEnabled = true; }
        }
        search.Click += async (_, _) => await Search();
        Loaded += async (_, _) => await Search();
        use.Click += async (_, _) => await Choose();
        list.MouseDoubleClick += async (_, _) => await Choose();
    }
}


