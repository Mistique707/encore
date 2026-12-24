using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
namespace Encore;

sealed class MainWindow : Window
{
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int a, ref int v, int s);
    readonly App app = App.Current; Settings S => app.S; Engine E => app.Engine;
    readonly ContentControl page = new() { Focusable = false }; readonly Ellipse dot = new() { Width = 9, Height = 9, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock state = new() { FontWeight = FontWeights.SemiBold, FontSize = 13.5 }, detail = Ux.Text("", "Sub"), voiceLine = Ux.Text("", "Sub");
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    readonly RadioButton clipsNav; Func<UIElement> current; internal Action? OnTick;
    string search = "", gameFilter = ""; int shown = 48; bool favOnly; int loadId;

    public MainWindow()
    {
        Title = "Encore"; Width = 1180; Height = 780; MinWidth = 860; MinHeight = 560; WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Ux.Brush("Bg"); Foreground = Ux.Brush("Text"); FontFamily = Ux.Res<FontFamily>("Body"); FontSize = 14; UseLayoutRounding = true;
        Icon = BitmapFrame.Create(new Uri("pack://application:,,,/encore.ico"));
        SourceInitialized += (_, _) => { int on = 1; DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref on, 4); };

        var nav = new StackPanel();
        nav.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 4, 0, 22), Children = {
            new Image { Source = BitmapFrame.Create(new Uri("pack://application:,,,/encore.ico"), BitmapCreateOptions.None, BitmapCacheOption.OnLoad), Width = 28, Height = 28 },
            new TextBlock { Text = "Encore", FontFamily = Ux.Res<FontFamily>("Head"), FontSize = 21, FontWeight = FontWeights.SemiBold, Margin = new Thickness(11, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center } } });
        var pages = new SettingsPages(this);
        RadioButton Nav(string text, string glyph, Func<UIElement> make)
        {
            var r = new RadioButton { Content = text, Tag = glyph, Style = Ux.Res<Style>("Nav") }; r.Checked += (_, _) => Go(make);
            r.Click += (_, _) => { if (current != make) Go(make); }; nav.Children.Add(r); return r;
        }
        current = ClipsPage;
        clipsNav = Nav("Clips", "\uE714", ClipsPage);
        nav.Children.Add(new Border { Height = 1, Background = Ux.Brush("Line"), Margin = new Thickness(8, 12, 8, 12) });
        Nav("Recording", "\uE7C8", pages.Recording); Nav("Audio", "\uE767", pages.Audio); Nav("Voice", "\uE720", pages.Voice);
        Nav("Hotkeys", "\uE765", pages.Hotkeys); Nav("Storage", "\uEDA2", pages.Storage); Nav("General", "\uE713", pages.General);

        var card = new Border { Background = Ux.Brush("Panel"), CornerRadius = new CornerRadius(9), Padding = new Thickness(13, 11, 13, 12), Child = new StackPanel { Children = {
            new StackPanel { Orientation = Orientation.Horizontal, Children = { dot, state.M(9, 0, 0, 0) } }, detail.M(0, 4, 0, 0), voiceLine.M(0, 7, 0, 0) } } };
        detail.FontSize = voiceLine.FontSize = 12;
        var side = new DockPanel { Margin = new Thickness(12, 18, 12, 12) }; DockPanel.SetDock(card, Dock.Bottom); side.Children.Add(card); side.Children.Add(nav);
        var root = new Grid { ColumnDefinitions = { new() { Width = new GridLength(224) }, new() } };
        root.Children.Add(new Border { Background = Ux.Brush("Side"), Child = side }); root.Children.Add(page.At(0, 1)); Content = root;

        clipsNav.IsChecked = true;
        timer.Tick += (_, _) => { Status(); OnTick?.Invoke(); }; timer.Start(); Status();
        app.ClipsChanged += Reload; Closed += (_, _) => { timer.Stop(); app.ClipsChanged -= Reload; Leave(); page.Content = null; };
    }

    void Leave() { OnTick = null; E.TestVoice = false; (page.Content as PlayerPage)?.Close(); }
    void Go(Func<UIElement> make) { Leave(); current = make; page.Content = make(); }
    internal void RefreshPage() { if (page.Content is not PlayerPage) Go(current); }
    void Reload() { if (current == ClipsPage && page.Content is not PlayerPage) Go(ClipsPage); }

    void Status()
    {
        var r = E.Recorder; string c, s, d;
        if (!S.BufferOn) (c, s, d) = ("Muted", "Buffer off", "Nothing is being recorded");
        else if (E.WaitingForGame) (c, s, d) = ("Muted", "Waiting for a game", "Starts by itself when you play");
        else if (r.State == RecState.Running)
        {
            var u = r.Buffer.Usage; int have = (int)Math.Min(u.seconds, S.ClipSeconds);
            (c, s, d) = ("Good", have < S.ClipSeconds ? $"Filling, {have} of {S.ClipSeconds} s" : $"Last {Len(S.ClipSeconds)} ready", $"{r.Size.w} x {r.Size.h} at {S.Fps} fps\n{r.Encoder}" + (E.Games.Current != null ? $"\n{E.Games.Current.Name}" : ""));
        }
        else if (r.State == RecState.Error) (c, s, d) = ("Bad", "Capture problem", r.Error);
        else (c, s, d) = ("Accent", "Starting", r.Error);
        if (E.Pending > 0) s = "Saving clip...";
        dot.Fill = Ux.Brush(c); state.Text = s; detail.Text = d;
        voiceLine.Text = !S.Voice ? $"{(S.ClipHotkey == "" ? "Voice is off" : S.ClipHotkey + " to clip")}" :
            E.Voice?.Error is { Length: > 0 } ve ? ve : E.MicError != "" ? E.MicError : E.Voice?.Ready == true ? $"Say \"Hey {S.WakeName}, {S.Command}\"" : "Loading voice...";
        voiceLine.Foreground = Ux.Brush(S.Voice && (E.Voice?.Error is { Length: > 0 } || E.MicError != "") ? "Bad" : "Accent");
    }
    internal static string Len(int s) => s < 60 || s % 60 != 0 ? $"{s} seconds" : s == 60 ? "minute" : $"{s / 60} minutes";

    // ---------------------------------------------------------------- clips

    UIElement ClipsPage()
    {
        var head = new Grid { Margin = new Thickness(28, 22, 28, 16), ColumnDefinitions = { new(), new() { Width = GridLength.Auto } } };
        head.Children.Add(Ux.Text("Clips", "H1"));
        var tools = new StackPanel { Orientation = Orientation.Horizontal }; head.Children.Add(tools.At(0, 1));
        var find = new TextBox { Width = 170, Tag = "Search clips", Text = search }; AutomationProperties.SetName(find, "Search clips");
        var games = new ComboBox { Width = 160, Margin = new Thickness(8, 0, 0, 0) }; AutomationProperties.SetName(games, "Filter by game");
        var fav = Ux.Btn(favOnly ? "Showing favorites" : "Favorites", () => { favOnly = !favOnly; Go(ClipsPage); }, null, favOnly ? "\uE735" : "\uE734").M(8, 0, 0, 0); if (favOnly) fav.Foreground = Ux.Brush("Accent");
        var clip = Ux.Btn("Clip now", () => E.Trigger(Clock.Now), "Primary", "\uE7C8").M(8, 0, 0, 0);
        foreach (var x in new UIElement[] { find, games, fav, clip }) tools.Children.Add(x);

        var wrap = new WrapPanel { Margin = new Thickness(20, 0, 12, 20) }; var more = Ux.Btn("Show more", () => { }).M(28, 0, 0, 28); more.HorizontalAlignment = HorizontalAlignment.Left; more.Visibility = Visibility.Collapsed;
        var empty = new StackPanel { Margin = new Thickness(28, 60, 28, 0), MaxWidth = 460, HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed };
        var body = new DockPanel(); DockPanel.SetDock(head, Dock.Top); body.Children.Add(head);
        body.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = new StackPanel { Children = { wrap, more, empty } } });

        List<Clip> all = new(); int id = ++loadId;
        void Fill()
        {
            wrap.Children.Clear();
            var list = all.Where(c => (gameFilter == "" || c.Game == gameFilter) && (!favOnly || IsFav(c)) && (search == "" || c.Name.Contains(search, StringComparison.OrdinalIgnoreCase))).ToList();
            foreach (var c in list.Take(shown)) wrap.Children.Add(Card(c));
            more.Visibility = list.Count > shown ? Visibility.Visible : Visibility.Collapsed;
            empty.Children.Clear(); empty.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (list.Count > 0) return;
            if (all.Count > 0) { empty.Children.Add(Ux.Text("No clips match", "H2")); empty.Children.Add(Ux.Text("Try another search or game.", "Sub")); return; }
            empty.Children.Add(Ux.Text("No clips yet", "H2"));
            var keys = S.ClipHotkey == "" ? "" : $" or press {S.ClipHotkey}";
            empty.Children.Add(Ux.Text(S.Voice ? $"Play something, then say \"Hey {S.WakeName}, {S.Command}\"{keys}. Encore saves the {Len(S.ClipSeconds)} that just happened." : $"Play something, then {(keys == "" ? "use Clip now" : keys[4..])}. Encore saves the {Len(S.ClipSeconds)} that just happened.", "Sub"));
        }
        ((Button)more).Click += (_, _) => { shown += 48; Fill(); };
        var wait = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) }; wait.Tick += (_, _) => { wait.Stop(); Fill(); };
        find.TextChanged += (_, _) => { search = find.Text; wait.Stop(); wait.Start(); };

        _ = LoadAsync();
        async Task LoadAsync()
        {
            var folder = S.Folder; all = await Task.Run(() => { try { return Library.Scan(folder); } catch (Exception e) { Log.Write("scan: " + e.Message); return new(); } });
            if (id != loadId) return;
            var names = all.Select(c => c.Game).Distinct().OrderBy(x => x).ToList(); if (!names.Contains(gameFilter)) gameFilter = "";
            games.Items.Add(new ComboBoxItem { Content = "All games", Tag = "" }); foreach (var n in names) games.Items.Add(new ComboBoxItem { Content = n, Tag = n });
            games.SelectedIndex = gameFilter == "" ? 0 : names.IndexOf(gameFilter) + 1;
            games.SelectionChanged += (_, _) => { gameFilter = (string)((ComboBoxItem)games.SelectedItem).Tag; Fill(); };
            Fill(); _ = Task.Run(() => Library.PruneCache(all));
        }
        return body;
    }

    internal bool IsFav(Clip c) => S.Favorites.Contains(c.Path, StringComparer.OrdinalIgnoreCase);
    static readonly SemaphoreSlim enrich = new(2);

    UIElement Card(Clip c)
    {
        var img = new Image { Stretch = Stretch.UniformToFill }; var len = new TextBlock { FontSize = 12, FontWeight = FontWeights.SemiBold };
        var chip = new Border { Background = new SolidColorBrush(Color.FromArgb(210, 12, 13, 15)), CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 2, 6, 3), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(8), Child = len, Visibility = Visibility.Collapsed };
        var pic = new Grid { Height = 146, Background = Ux.Brush("Panel2"), Children = { img, chip } };
        if (IsFav(c)) { var st = Ux.Icon("\uE735", 15); st.Foreground = Ux.Brush("Accent"); st.HorizontalAlignment = HorizontalAlignment.Left; st.VerticalAlignment = VerticalAlignment.Top; pic.Children.Add(st.M(9, 8, 0, 0)); }
        var b = new Button { Style = Ux.Res<Style>("Card"), Width = 260, Margin = new Thickness(8), ToolTip = c.Name, Content = new StackPanel { Children = { pic,
            new StackPanel { Margin = new Thickness(12, 10, 12, 12), Children = { new TextBlock { Text = c.Name.StartsWith(c.Game + " ") ? c.Game : c.Name, FontWeight = FontWeights.SemiBold }, Ux.Text($"{Ux.Ago(c.Date)}   {Ux.Size(c.Size)}", "Sub").M(0, 3, 0, 0) } } } } };
        AutomationProperties.SetName(b, $"{c.Name}, open clip"); b.Click += (_, _) => Open(c);
        int id = loadId;
        b.Loaded += async (_, _) =>
        {
            if (img.Source != null) return;
            await enrich.WaitAsync();
            try { if (id == loadId) await Task.Run(() => Library.Enrich(c)); } finally { enrich.Release(); }
            if (c.Seconds > 0) { len.Text = Ux.Time(c.Seconds); chip.Visibility = Visibility.Visible; }
            if (c.Thumb == "") return;
            try { var bmp = new BitmapImage(); bmp.BeginInit(); bmp.CacheOption = BitmapCacheOption.OnLoad; bmp.UriSource = new Uri(c.Thumb); bmp.EndInit(); bmp.Freeze(); img.Source = bmp; } catch { }
        };
        return b;
    }

    internal void Open(Clip c) { Leave(); loadId++; page.Content = new PlayerPage(this, c); }
    internal void Back() => Go(ClipsPage);
}
