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
    readonly RadioButton clipsNav, generalNav; Func<UIElement> current; internal Action? OnTick;
    readonly CheckBox power; readonly Button update;
    string search = "", gameFilter = ""; bool favOnly; int loadId;
    readonly Dictionary<string, int> opened = new(); ScrollViewer? clipsView; double scrollTo, returnTo; // how many clips "Show more" brought up per section, and where to return to

    public MainWindow()
    {
        Title = "Encore"; Width = 1180; Height = 780; MinWidth = 860; MinHeight = 560; WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Ux.Brush("Bg"); Foreground = Ux.Brush("Text"); FontFamily = Ux.Res<FontFamily>("Body"); FontSize = 14; UseLayoutRounding = true;
        Icon = BitmapFrame.Create(new Uri("pack://application:,,,/encore.ico"));
        SourceInitialized += (_, _) => { int on = 1; DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref on, 4); StayBack.Attach(this); };

        var icons = BitmapDecoder.Create(new Uri("pack://application:,,,/encore.ico"), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames;
        var logo = new Image { Source = icons.OrderBy(f => f.PixelWidth).First(f => f.PixelWidth >= 64), Width = 28, Height = 28 }; RenderOptions.SetBitmapScalingMode(logo, BitmapScalingMode.HighQuality);
        var nav = new StackPanel();
        nav.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 4, 0, 22), Children = {
            logo,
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
        Nav("Hotkeys", "\uE765", pages.Hotkeys); Nav("Storage", "\uEDA2", pages.Storage); generalNav = Nav("General", "\uE713", pages.General);

        // The switch everything else also flips: hotkey, tray and voice.
        power = Ux.Switch(S.BufferOn, on => app.SetClipping(on, false)); power.HorizontalAlignment = HorizontalAlignment.Right; power.VerticalAlignment = VerticalAlignment.Center; power.ToolTip = "Turn clipping on or off"; AutomationProperties.SetName(power, "Clipping");
        var top = new Grid { Children = { new TextBlock { Text = "Clipping", FontFamily = Ux.Res<FontFamily>("Head"), FontSize = 17, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center }, power } };
        var card = new Border { Background = Ux.Brush("Panel"), CornerRadius = new CornerRadius(9), Padding = new Thickness(13, 11, 13, 13), Child = new StackPanel { Children = {
            top, new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 9, 0, 0), Children = { dot, state.M(9, 0, 0, 0) } }, detail.M(0, 4, 0, 0), voiceLine.M(0, 7, 0, 0) } } };
        detail.FontSize = voiceLine.FontSize = 12;
        update = Ux.Btn("Update", ShowUpdate, "Primary", "\uE896"); update.Margin = new Thickness(0, 0, 0, 10); ShowUpdateButton();
        var side = new DockPanel { Margin = new Thickness(12, 18, 12, 12) }; DockPanel.SetDock(card, Dock.Bottom); DockPanel.SetDock(update, Dock.Bottom); side.Children.Add(card); side.Children.Add(update); side.Children.Add(nav);
        var root = new Grid { ColumnDefinitions = { new() { Width = new GridLength(224) }, new() } };
        root.Children.Add(new Border { Background = Ux.Brush("Side"), Child = side }); root.Children.Add(page.At(0, 1)); Content = root;

        clipsNav.IsChecked = true;
        timer.Tick += (_, _) => { Status(); OnTick?.Invoke(); }; timer.Start(); Status();
        app.ClipsChanged += Reload; Closed += (_, _) => { timer.Stop(); app.ClipsChanged -= Reload; Leave(); page.Content = null; };
    }

    void Leave() { OnTick = null; E.TestVoice = false; E.VoiceHeard = null; (page.Content as PlayerPage)?.Close(); }
    void Go(Func<UIElement> make) { Leave(); current = make; page.Content = make(); }
    /// Someone is using the window, or watching a clip in it.
    internal bool InUse => IsActive || page.Content is PlayerPage { Playing: true };
    internal void RefreshPage() { if (page.Content is not PlayerPage) Go(current); }

    internal void ShowUpdateButton() { var u = app.Updates.Found; update.Visibility = u == null ? Visibility.Collapsed : Visibility.Visible; if (u != null) ((TextBlock)((StackPanel)update.Content).Children[1]).Text = $"Update to {u.Version}"; }
    internal void ShowUpdate() { if (generalNav.IsChecked == true) RefreshPage(); else generalNav.IsChecked = true; }
    void Reload() { if (current == ClipsPage && page.Content is not PlayerPage) { scrollTo = clipsView?.VerticalOffset ?? 0; Go(ClipsPage); } }

    void Status()
    {
        var r = E.Recorder; string c, s, d, game = E.Games.Current?.Name ?? "";
        if (!S.BufferOn) (c, s, d) = ("Muted", "Off", "Nothing is being recorded.");
        else if (E.Paused) (c, s, d) = ("Muted", "Paused", "The PC is locked or asleep.");
        else if (E.WaitingForGame) (c, s, d) = ("Muted", "Waiting for a game", "Starts by itself when you play.");
        else if (r.State == RecState.Running)
        {
            int have = (int)Math.Min(r.Buffer.Usage.seconds, S.ClipSeconds);
            (c, s, d) = ("Good", game != "" ? game : "Screen", have < S.ClipSeconds ? $"Getting ready, {have} of {S.ClipSeconds} s" : $"The last {Len(S.ClipSeconds)} can be clipped.");
        }
        else if (r.State == RecState.Error) (c, s, d) = ("Bad", "Capture problem", r.Error);
        else (c, s, d) = ("Accent", "Starting", r.Error);
        if (E.Pending > 0) s = "Saving clip...";
        dot.Fill = Ux.Brush(c); state.Text = s; detail.Text = d; if (power.IsChecked != S.BufferOn) power.IsChecked = S.BufferOn;
        string? bad = S.Voice ? E.Voice?.Error is { Length: > 0 } ve ? ve : E.MicError != "" ? E.MicError : null : null;
        voiceLine.Text = bad ?? HowTo(); voiceLine.Foreground = Ux.Brush(bad != null ? "Bad" : "Accent");
    }

    /// The one thing to say or press right now.
    string HowTo()
    {
        if (!S.BufferOn) return S.Voice && S.VoiceSwitch ? $"Say \"Hey {S.WakeName}, {Settings.First(S.StartCommand)}\"" : app.Key("toggle") is { Length: > 0 } t ? $"{t} turns it on" : "";
        string key = app.Key("clip"); if (!S.Voice) return key == "" ? "" : $"{key} to clip";
        return E.Voice?.Ready != true ? "Loading voice..." : $"Say \"Hey {S.WakeName}, {S.Command}\"" + (key == "" ? "" : $" or press {key}");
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

        var sections = new StackPanel { Margin = new Thickness(20, 0, 12, 20) };
        var empty = new StackPanel { Margin = new Thickness(28, 60, 28, 0), MaxWidth = 460, HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed };
        var body = new DockPanel(); DockPanel.SetDock(head, Dock.Top); body.Children.Add(head);
        if (app.JustUpdated) { var news = News(body); DockPanel.SetDock(news, Dock.Top); body.Children.Add(news); }
        var view = clipsView = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = new StackPanel { Children = { sections, empty } } }; body.Children.Add(view);

        List<Clip> all = new(); int id = ++loadId;
        void Section(string game, List<Clip> clips, int first)
        {
            if (game != "")
            {
                var title = Ux.Text(game, "H2").M(8, sections.Children.Count == 0 ? 0 : 26, 8, 4);
                title.Inlines.Add(new System.Windows.Documents.Run(clips.Count == 1 ? "    1 clip" : $"    {clips.Count} clips") { FontFamily = Ux.Res<FontFamily>("Body"), FontSize = 13, FontWeight = FontWeights.Normal, Foreground = Ux.Brush("Muted") });
                sections.Children.Add(title);
            }
            var wrap = new WrapPanel(); sections.Children.Add(wrap); Button more = null!;
            void Add(int n)
            {
                foreach (var c in clips.Skip(wrap.Children.Count).Take(n)) wrap.Children.Add(Card(c, game != ""));
                int left = clips.Count - wrap.Children.Count; more.Visibility = left > 0 ? Visibility.Visible : Visibility.Collapsed; more.Content = $"Show {Math.Min(left, 48)} more";
            }
            more = Ux.Btn(game == "" ? "Show more" : $"Show more of {game}", () => { Add(48); opened[game] = wrap.Children.Count; }); more.Margin = new Thickness(8, 4, 0, 8); more.HorizontalAlignment = HorizontalAlignment.Left; sections.Children.Add(more);
            Add(Math.Max(first, opened.GetValueOrDefault(game)));
        }
        void Fill()
        {
            sections.Children.Clear();
            var list = all.Where(c => (gameFilter == "" || c.Game.Equals(gameFilter, StringComparison.OrdinalIgnoreCase)) && (!favOnly || IsFav(c)) && (search == "" || c.Name.Contains(search, StringComparison.OrdinalIgnoreCase) || c.Game.Contains(search, StringComparison.OrdinalIgnoreCase))).ToList();
            if (!S.SeparateByGame) Section("", list, 48);
            else { var by = Library.ByGame(list); foreach (var (game, clips) in by) Section(game, clips, by.Count == 1 ? 48 : Math.Clamp(48 / by.Count, 4, 12)); }
            empty.Children.Clear(); empty.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (list.Count > 0) return;
            if (all.Count > 0) { empty.Children.Add(Ux.Text("No clips match", "H2")); empty.Children.Add(Ux.Text("Try another search or game.", "Sub")); return; }
            empty.Children.Add(Ux.Text("No clips yet", "H2"));
            var keys = app.Key("clip") == "" ? "" : $" or press {app.Key("clip")}";
            empty.Children.Add(Ux.Text(S.Voice ? $"Play something, then say \"Hey {S.WakeName}, {S.Command}\"{keys}. Encore saves the {Len(S.ClipSeconds)} that just happened." : $"Play something, then {(keys == "" ? "use Clip now" : keys[4..])}. Encore saves the {Len(S.ClipSeconds)} that just happened.", "Sub"));
        }
        var wait = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) }; wait.Tick += (_, _) => { wait.Stop(); Fill(); };
        find.TextChanged += (_, _) => { search = find.Text; wait.Stop(); wait.Start(); };

        _ = LoadAsync();
        async Task LoadAsync()
        {
            var folder = S.Folder; all = await Task.Run(() => { try { return Library.Scan(folder); } catch (Exception e) { Log.Write("scan: " + e.Message); return new(); } });
            if (id != loadId) return;
            var names = all.Select(c => c.Game).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList(); if (!names.Contains(gameFilter)) gameFilter = "";
            games.Items.Add(new ComboBoxItem { Content = "All games", Tag = "" }); foreach (var n in names) games.Items.Add(new ComboBoxItem { Content = n, Tag = n });
            games.SelectedIndex = gameFilter == "" ? 0 : names.IndexOf(gameFilter) + 1;
            games.SelectionChanged += (_, _) => { gameFilter = (string)((ComboBoxItem)games.SelectedItem).Tag; Fill(); };
            Fill(); if (scrollTo > 0) { view.UpdateLayout(); view.ScrollToVerticalOffset(scrollTo); scrollTo = 0; }
            _ = Task.Run(() => Library.PruneCache(all));
        }
        return body;
    }

    /// Shown once after an update.
    Border News(DockPanel page)
    {
        var list = new StackPanel(); var box = new Border { Background = Ux.Brush("Panel"), CornerRadius = new CornerRadius(10), Padding = new Thickness(20, 16, 20, 18), Margin = new Thickness(28, 0, 28, 18), MaxWidth = 860, HorizontalAlignment = HorizontalAlignment.Left, Child = list };
        list.Children.Add(Ux.Text($"New in Encore {App.Version}", "H2").M(0, 0, 0, 8)); list.Children.Add(Bullets(App.Notes));
        var ok = Ux.Btn("Got it", () => { S.LastVersion = App.Version.ToString(); S.Save(); page.Children.Remove(box); }).M(0, 14, 0, 0); ok.HorizontalAlignment = HorizontalAlignment.Left; list.Children.Add(ok); return box;
    }
    internal static UIElement Bullets(IEnumerable<string> lines)
    {
        var p = new StackPanel();
        foreach (var l in lines) { var g = new Grid { ColumnDefinitions = { new() { Width = new GridLength(18) }, new() }, Margin = new Thickness(0, 3, 0, 3) }; var d = new Ellipse { Width = 5, Height = 5, Fill = Ux.Brush("Accent"), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(1, 7, 0, 0) }; g.Children.Add(d); var x = Ux.Text(l, "Sub"); x.Foreground = Ux.Brush("Text"); g.Children.Add(x.At(0, 1)); p.Children.Add(g); }
        return p;
    }

    internal bool IsFav(Clip c) => S.Favorites.Contains(c.Path, StringComparer.OrdinalIgnoreCase);
    static readonly SemaphoreSlim enrich = new(2);

    UIElement Card(Clip c, bool underItsGame)
    {
        var img = new Image { Stretch = Stretch.UniformToFill }; var len = new TextBlock { FontSize = 12, FontWeight = FontWeights.SemiBold };
        var chip = new Border { Background = new SolidColorBrush(Color.FromArgb(210, 12, 13, 15)), CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 2, 6, 3), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(8), Child = len, Visibility = Visibility.Collapsed };
        string when = Ux.Ago(c.Date), title = Library.Title(c, when, underItsGame);
        var pic = new Grid { Height = 146, Background = Ux.Brush("Panel2"), Children = { img, chip } };
        if (IsFav(c)) { var st = Ux.Icon("\uE735", 15); st.Foreground = Ux.Brush("Accent"); st.HorizontalAlignment = HorizontalAlignment.Left; st.VerticalAlignment = VerticalAlignment.Top; pic.Children.Add(st.M(9, 8, 0, 0)); }
        var b = new Button { Style = Ux.Res<Style>("Card"), Width = 260, Margin = new Thickness(8), ToolTip = c.Name, Content = new StackPanel { Children = { pic,
            new StackPanel { Margin = new Thickness(12, 10, 12, 12), Children = { new TextBlock { Text = title, FontWeight = FontWeights.SemiBold }, Ux.Text(title.StartsWith(when) ? Ux.Size(c.Size) : $"{when}   {Ux.Size(c.Size)}", "Sub").M(0, 3, 0, 0) } } } } };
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

    internal void Open(Clip c) { returnTo = clipsView?.VerticalOffset ?? 0; Leave(); loadId++; page.Content = new PlayerPage(this, c); }
    internal void Back() { scrollTo = returnTo; Go(ClipsPage); }
}
