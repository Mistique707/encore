using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
namespace Encore;

sealed class SettingsPages(MainWindow w)
{
    readonly App app = App.Current; Settings S => app.S; Engine E => app.Engine;

    // ---- building blocks
    static (ScrollViewer view, StackPanel list) Page(string title, string intro)
    {
        var p = new StackPanel { Margin = new Thickness(28, 22, 28, 40) };
        p.Children.Add(Ux.Text(title, "H1")); p.Children.Add(Ux.Text(intro, "Sub").M(0, 6, 0, 10));
        var g = new Grid { ColumnDefinitions = { new() { MaxWidth = 816 } }, Children = { p } }; // left-aligned, capped width
        return (new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = g, Focusable = false }, p);
    }
    static void Row(Panel p, string label, string help, FrameworkElement control, double width = 230)
    {
        var g = new Grid { ColumnDefinitions = { new(), new() { Width = GridLength.Auto } }, Margin = new Thickness(0, 11, 0, 11) };
        var t = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 28, 0) }; t.Children.Add(Ux.Text(label)); if (help != "") t.Children.Add(Ux.Text(help, "Sub").M(0, 3, 0, 0));
        if (width > 0 && control is not CheckBox && double.IsNaN(control.Width)) control.Width = width; control.VerticalAlignment = VerticalAlignment.Center; control.HorizontalAlignment = HorizontalAlignment.Right;
        AutomationProperties.SetName(control, label); AutomationProperties.SetHelpText(control, help);
        g.Children.Add(t); g.Children.Add(control.At(0, 1)); p.Children.Add(g); p.Children.Add(new Border { Height = 1, Background = Ux.Brush("Line") });
    }
    static void Head(Panel p, string t) => p.Children.Add(Ux.Text(t, "H2"));
    CheckBox Toggle(bool v, Action<bool> set, bool redraw = false)
    {
        var c = new CheckBox { IsChecked = v }; c.Click += (_, _) => { set(c.IsChecked == true); app.SettingsChanged(); if (redraw) w.RefreshPage(); }; return c;
    }
    ComboBox Pick<T>(T v, Action<T> set, params (string text, T value)[] items) => Pick(v, set, false, items);
    ComboBox Pick<T>(T v, Action<T> set, bool redraw, params (string text, T value)[] items)
    {
        var c = new ComboBox(); var list = items.ToList(); int i = list.FindIndex(x => EqualityComparer<T>.Default.Equals(x.value, v));
        if (i < 0) { list.Add(($"{v}", v)); i = list.Count - 1; } // hand-edited value
        foreach (var x in list) c.Items.Add(new ComboBoxItem { Content = x.text }); c.SelectedIndex = i;
        c.SelectionChanged += (_, _) => { set(list[c.SelectedIndex].value); app.SettingsChanged(); if (redraw) w.Dispatcher.BeginInvoke(w.RefreshPage); }; return c;
    }
    FrameworkElement Slide(int v, int min, int max, string unit, Action<int> set, Action? done = null)
    {
        var t = new TextBlock { Text = v + unit, Width = 62, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        var s = new Slider { Minimum = min, Maximum = max, Value = v, Width = 168, IsSnapToTickEnabled = true, TickFrequency = 1, SmallChange = 1, LargeChange = Math.Max(1, (max - min) / 10) };
        s.ValueChanged += (_, _) => { set((int)s.Value); t.Text = (int)s.Value + unit; app.SettingsChanged(); done?.Invoke(); };
        s.Loaded += (_, _) => AutomationProperties.SetName(s, AutomationProperties.GetName((DependencyObject)s.Parent));
        return new StackPanel { Orientation = Orientation.Horizontal, Children = { s, t } };
    }
    TextBox Input(string v, string hint, Action<string> set)
    {
        var t = new TextBox { Text = v, Tag = hint }; void Commit() { if (t.Text != v) { v = t.Text; set(v); app.SettingsChanged(); } }
        t.LostKeyboardFocus += (_, _) => Commit(); t.KeyDown += (_, e) => { if (e.Key == Key.Enter) Commit(); }; return t;
    }
    static List<string> Split(string s) => s.Split(new[] { ',', ';', '\n' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();

    // ---- pages
    public UIElement Recording()
    {
        var (view, p) = Page("Recording", "Encore keeps only the last few moments. Nothing is saved until you clip.");
        var est = Ux.Text("", "Sub");
        void Estimate()
        {
            var d = E.Recorder.Display ?? Displays.Pick(S.Display, IntPtr.Zero); var (ow, oh) = Recorder.OutputSize(S.Height, d?.W ?? 1920, d?.H ?? 1080); double mbps = S.Bitrate(ow, oh) / 1e6, mb = mbps / 8 * S.ClipSeconds;
            bool disk = S.Storage == BufferStorage.Disk || S.Storage == BufferStorage.Auto && mbps / 8 * (S.ClipSeconds + S.ExtraSeconds) > 400;
            est.Text = $"{ow} x {oh}, up to {mbps:0} Mbps. Each clip is about {mb:0} MB. The buffer is kept {(disk ? "on disk" : "in memory, so your SSD is not worn")}.";
        }
        Row(p, "Clip buffer", "Turn off to stop all recording.", Toggle(S.BufferOn, v => S.BufferOn = v));
        Row(p, "When to record", "", Pick(S.When, v => S.When = v, ("Always", RecordWhen.Always), ("Only while a game is running", RecordWhen.InGames)));
        Row(p, "Clip length", "How far back each clip goes.", Pick(S.ClipSeconds, v => { S.ClipSeconds = v; Estimate(); }, new[] { 15, 30, 45, 60, 90, 120, 180, 300, 600 }.Select(x => (x < 60 ? $"{x} seconds" : x == 90 ? "1.5 minutes" : x == 60 ? "1 minute" : $"{x / 60} minutes", x)).ToArray()));
        Row(p, "Keep recording after", "Adds a little of what happens after you clip.", Pick(S.ExtraSeconds, v => S.ExtraSeconds = v, ("Off", 0), ("3 seconds", 3), ("5 seconds", 5), ("10 seconds", 10), ("15 seconds", 15)));
        Head(p, "Quality");
        Row(p, "Resolution", "Never higher than your display.", Pick(S.Height, v => { S.Height = v; Estimate(); }, ("Same as display", 0), ("2160p (4K)", 2160), ("1440p", 1440), ("1080p", 1080), ("720p", 720), ("480p", 480)));
        Row(p, "Frame rate", "", Pick(S.Fps, v => { S.Fps = v; Estimate(); }, ("30 fps", 30), ("60 fps", 60), ("90 fps", 90), ("120 fps", 120), ("144 fps", 144)));
        Row(p, "Quality", "Higher looks better in fast scenes and makes bigger files.", Pick(S.Quality, v => { S.Quality = v; Estimate(); }, true, ("Low", Quality.Low), ("Medium", Quality.Medium), ("High", Quality.High), ("Ultra", Quality.Ultra), ("Custom bitrate", Quality.Custom)));
        if (S.Quality == Quality.Custom) Row(p, "Bitrate", "", Slide(S.CustomMbps, 2, 120, " Mbps", v => S.CustomMbps = v, Estimate));
        p.Children.Add(est.M(0, 10, 0, 0)); Estimate();
        Head(p, "Source");
        var disp = new List<(string, string)> { ("Follow the game", "") }; disp.AddRange(Displays.List().Select(d => (d.Label, d.Device)));
        Row(p, "Display", "", Pick(S.Display, v => S.Display = v, disp.ToArray()));
        Row(p, "Show mouse pointer", "", Toggle(S.ShowCursor, v => S.ShowCursor = v));
        Head(p, "Performance");
        Row(p, "Encoder", "Automatic uses the video chip on your graphics card, which barely touches game performance.", Pick(S.Encoder, v => S.Encoder = v, ("Automatic", EncoderChoice.Auto), ("NVIDIA NVENC", EncoderChoice.Nvidia), ("AMD AMF", EncoderChoice.Amd), ("Intel Quick Sync", EncoderChoice.Intel), ("CPU (slow PCs: avoid)", EncoderChoice.Cpu)));
        Row(p, "Video format", "H.264 plays everywhere. HEVC files are smaller, but some apps cannot play them.", Pick(S.Codec, v => { S.Codec = v; Estimate(); }, ("H.264", Codec.H264), ("HEVC (H.265)", Codec.HEVC)));
        Row(p, "Keep buffer in", "Automatic uses memory, and disk only for very long clips.", Pick(S.Storage, v => { S.Storage = v; Estimate(); }, ("Automatic", BufferStorage.Auto), ("Memory", BufferStorage.Memory), ("Disk", BufferStorage.Disk)));
        Head(p, "Game detection");
        Row(p, "Also treat as games", "Program names, separated by commas.", Input(string.Join(", ", S.ExtraGames), "mygame.exe", v => S.ExtraGames = Split(v)));
        Row(p, "Never treat as games", "", Input(string.Join(", ", S.IgnoredApps), "player.exe", v => S.IgnoredApps = Split(v)));
        return view;
    }

    static (FrameworkElement el, Action<double> set) Meter()
    {
        var fill = new Border { Background = Ux.Brush("Good"), CornerRadius = new CornerRadius(3), HorizontalAlignment = HorizontalAlignment.Left, Width = 0 }; double shown = 0;
        var box = new Border { Background = Ux.Brush("Panel2"), CornerRadius = new CornerRadius(3), Height = 8, Width = 230, Child = fill };
        return (box, v => { double db = v <= 0 ? 0 : Math.Clamp((20 * Math.Log10(v) + 60) / 60, 0, 1); shown = Math.Max(db, shown - 0.12); fill.Width = 230 * shown; fill.Background = Ux.Brush(shown > 0.97 ? "Bad" : "Good"); });
    }

    static (string, string)[] Devices(bool output) => new[] { ("Windows default", "") }.Concat(AudioSource.List(output).Select(d => (d.Name, d.Id))).ToArray();

    public UIElement Audio()
    {
        var (view, p) = Page("Audio", "Clips have your PC sound and your microphone mixed together.");
        var (pm, pset) = Meter(); var (mm, mset) = Meter(); var warn = Ux.Text("", "Sub"); warn.Foreground = Ux.Brush("Bad");
        Head(p, "PC sound");
        Row(p, "Record PC sound", "Game, voice chat and music.", Toggle(S.PcAudio, v => S.PcAudio = v));
        Row(p, "Output device", "Pick the headset or speakers you play on.", Pick(S.OutputDevice, v => S.OutputDevice = v, Devices(true)), 280);
        Row(p, "PC volume in clips", "", Slide(S.PcVolume, 0, 200, " %", v => S.PcVolume = v)); Row(p, "Level", "Active while the buffer is running.", pm);
        Head(p, "Microphone");
        Row(p, "Record my microphone", "Voice clipping works even when this is off.", Toggle(S.MicAudio, v => S.MicAudio = v));
        Row(p, "Microphone", "With Bluetooth headsets, using the headset mic lowers game sound quality. A USB or laptop mic avoids that.", Pick(S.MicDevice, v => S.MicDevice = v, Devices(false)), 280);
        Row(p, "Microphone volume in clips", "", Slide(S.MicVolume, 0, 300, " %", v => S.MicVolume = v)); Row(p, "Level", "Talk to check it moves.", mm); p.Children.Add(warn.M(0, 10, 0, 0));
        Head(p, "Editing");
        Row(p, "Separate audio tracks", "Adds PC sound and microphone as extra tracks for video editors. Players use the mixed track.", Toggle(S.SeparateTracks, v => S.SeparateTracks = v));
        w.OnTick = () => { var (a, b) = E.Levels(); pset(a); mset(b); warn.Text = string.Join("\n", new[] { E.PcError, E.MicError }.Where(x => x != "")); };
        return view;
    }

    public UIElement Voice()
    {
        var (view, p) = Page("Voice", "Speech is recognized on this PC. No audio is uploaded, and it works offline.");
        Row(p, "Voice clipping", "", Toggle(S.Voice, v => S.Voice = v, true));
        if (!S.Voice) return view;
        // Test panel
        var big = new TextBlock { FontFamily = Ux.Res<FontFamily>("Head"), FontSize = 20, TextWrapping = TextWrapping.Wrap }; var sub = Ux.Text("", "Sub"); var (meter, set) = Meter(); double heard = -99; int count = 0;
        var test = new Border { Background = Ux.Brush("Panel"), CornerRadius = new CornerRadius(10), Padding = new Thickness(20, 17, 20, 18), Margin = new Thickness(0, 18, 0, 6), Child = new StackPanel { Children = { big, sub.M(0, 5, 0, 12), meter } } }; meter.HorizontalAlignment = HorizontalAlignment.Left; p.Children.Add(test);
        E.TestVoice = true; void Heard() => w.Dispatcher.BeginInvoke(() => { heard = Clock.Now; count++; Sounds.Play(true, S.SoundVolume); }); E.VoiceHeard = Heard;
        w.OnTick = () =>
        {
            set(E.Levels().mic); string? err = E.Voice?.Error is { Length: > 0 } a ? a : E.MicError != "" ? E.MicError : null;
            big.Text = err != null ? "Voice is not working" : Clock.Now - heard < 3 ? "Heard you" : $"Say \"Hey {S.WakeName}, {S.Command}\""; big.Foreground = Ux.Brush(err != null ? "Bad" : Clock.Now - heard < 3 ? "Good" : "Text");
            sub.Text = err ?? (E.Voice?.Ready != true ? "Loading the speech engine..." : $"Try it now. While this page is open it only tests, it does not save clips.{(count > 0 ? $" Heard {count} time{(count == 1 ? "" : "s")}." : "")}\nMicrophone: {E.MicName}");
        };
        w.OnTick();
        Head(p, "Your phrase"); var msg = Ux.Text("", "Sub");
        TextBox Word(string v, Action<string> apply) { var t = new TextBox { Text = v }; void Go() { if (t.Text.Trim() == v) return; _ = Check(t.Text.Trim(), x => { v = x; t.Text = x; apply(x); }); } t.LostKeyboardFocus += (_, _) => Go(); t.KeyDown += (_, e) => { if (e.Key == Key.Enter) Go(); }; return t; }
        async Task Check(string text, Action<string> ok)
        {
            msg.Foreground = Ux.Brush("Bad"); string n = VoiceListener.Normalize(text);
            if (n.Length < 3) { msg.Text = "Use at least three letters."; return; }
            try
            {
                var bad = await Task.Run(() => VoiceListener.UnknownWords(text));
                if (bad.Count > 0) { msg.Text = $"The speech engine does not know \"{bad[0]}\". Use a normal English word or a common name."; return; }
                ok(text); app.SettingsChanged(); msg.Foreground = Ux.Brush("Good"); msg.Text = $"Now say \"Hey {S.WakeName}, {S.Command}\".";
            }
            catch (Exception e) { msg.Text = e.Message; }
        }
        Row(p, "Name", "The word after \"Hey\". Longer, unusual words trigger by accident less often.", Word(S.WakeName, v => S.WakeName = v)); Row(p, "Command", "What you say after the name.", Word(S.Command, v => S.Command = v)); p.Children.Add(msg.M(0, 8, 0, 0));
        Head(p, "Behavior");
        Row(p, "Sensitivity", "Relaxed if it misses you. Strict if it clips by accident.", Pick(S.Sensitivity, v => S.Sensitivity = v, ("Relaxed", Sensitivity.Relaxed), ("Balanced", Sensitivity.Balanced), ("Strict", Sensitivity.Strict)));
        Row(p, "Leave my command out of the clip", "Ends voice clips just before you started speaking.", Toggle(S.CutCommand, v => S.CutCommand = v));
        return view;
    }

    public UIElement Hotkeys()
    {
        var (view, p) = Page("Hotkeys", "Shortcuts work inside games. Click one, then press the keys you want.");
        void Key_(string label, string help, string name, Func<string> get, Action<string> set)
        {
            var b = new Button(); var err = Ux.Text("", "Sub"); err.Foreground = Ux.Brush("Bad"); bool listening = false;
            void Show() { b.Content = listening ? "Press keys..." : get() == "" ? "Not set" : get(); err.Text = app.Keys.Errors.GetValueOrDefault(name, ""); err.Visibility = err.Text == "" ? Visibility.Collapsed : Visibility.Visible; }
            void End() { listening = false; app.BindKeys(); Show(); }
            b.Click += (_, _) => { if (!listening) { listening = true; app.Keys.Clear(); Show(); } };
            b.LostKeyboardFocus += (_, _) => { if (listening) End(); };
            b.PreviewKeyDown += (_, e) =>
            {
                if (!listening) return; e.Handled = true; var k = e.Key == Key.System ? e.SystemKey : e.Key;
                if (k is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.ImeProcessed or Key.DeadCharProcessed) return;
                if (k == Key.Escape) { End(); return; }
                if (k is Key.Back or Key.Delete && Keyboard.Modifiers == ModifierKeys.None) { set(""); app.SettingsChanged(); End(); return; }
                bool safe = k is >= Key.F1 and <= Key.F24 or Key.Pause or Key.Scroll or Key.Insert or Key.Home or Key.End or Key.PageUp or Key.PageDown or (>= Key.NumPad0 and <= Key.Divide) || (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0;
                if (!safe) { err.Text = "Add Ctrl or Alt, otherwise you could not type that key anywhere else."; err.Visibility = Visibility.Visible; return; }
                set(Encore.Hotkeys.Format(Keyboard.Modifiers, k)); app.SettingsChanged(); End();
            };
            Show(); Row(p, label, help, b, 180); p.Children.Add(err.M(0, 6, 0, 6));
        }
        Key_("Save a clip", "", "clip", () => S.ClipHotkey, v => S.ClipHotkey = v); Key_("Turn the buffer on or off", "", "toggle", () => S.ToggleHotkey, v => S.ToggleHotkey = v);
        p.Children.Add(Ux.Text("Esc cancels. Backspace clears the shortcut.", "Sub").M(0, 8, 0, 0)); return view;
    }

    public UIElement Storage()
    {
        var (view, p) = Page("Storage", "Clips are normal MP4 files, sorted into a folder per game."); var path = Ux.Text(S.Folder, "Sub"); var used = Ux.Text("Counting...", "Sub");
        async void Count() { var f = S.Folder; try { var c = await Task.Run(() => Library.Scan(f)); var root = Path.GetPathRoot(Path.GetFullPath(f)); string free = root != null && new DriveInfo(root) is { IsReady: true } d ? $" {Ux.Size(d.AvailableFreeSpace)} free on {d.Name}" : ""; used.Text = $"{c.Count} clips, {Ux.Size(c.Sum(x => x.Size))}.{free}"; } catch (Exception e) { used.Text = e.Message; } }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Children = { Ux.Btn("Change", () => { var d = new Microsoft.Win32.OpenFolderDialog { InitialDirectory = Directory.Exists(S.Folder) ? S.Folder : "", Title = "Where should clips go?" }; if (d.ShowDialog(w) != true) return; try { var probe = Path.Combine(d.FolderName, ".encore"); File.WriteAllText(probe, ""); File.Delete(probe); S.ClipFolder = d.FolderName; app.SettingsChanged(); path.Text = S.Folder; Count(); } catch { used.Text = "Encore cannot write to that folder. Pick another."; } }), Ux.Btn("Open", () => App.OpenFolder(S.Folder)).M(8, 0, 0, 0) } };
        Row(p, "Clips folder", "", buttons, 0); p.Children.Add(path.M(0, 10, 0, 0)); p.Children.Add(used.M(0, 4, 0, 10)); Count();
        Row(p, "Storage limit", "Over the limit, the oldest clips go to the Recycle Bin. Favorites are always kept.", Pick(S.MaxGb, v => S.MaxGb = v, ("No limit", 0), ("5 GB", 5), ("10 GB", 10), ("25 GB", 25), ("50 GB", 50), ("100 GB", 100), ("250 GB", 250)));
        return view;
    }

    public UIElement General()
    {
        var (view, p) = Page("General", $"Encore {typeof(App).Assembly.GetName().Version!.ToString(3)}");
        bool auto = false; try { auto = App.Autostart; } catch { }
        Row(p, "Start with Windows", "Starts quietly in the tray.", Toggle(auto, v => { try { App.Autostart = v; } catch (Exception e) { Log.Write("autostart: " + e.Message); } }));
        Row(p, "Start minimized", "", Toggle(S.StartMinimized, v => S.StartMinimized = v)); Row(p, "Keep running when closed", "The X button hides Encore in the tray.", Toggle(S.CloseToTray, v => S.CloseToTray = v));
        Head(p, "When you clip");
        Row(p, "Show a notification", "Appears over borderless games and never shows up in clips.", Toggle(S.Overlay, v => S.Overlay = v));
        Row(p, "Notification position", "", Pick(S.OverlayCorner, v => S.OverlayCorner = v, ("Top left", Corner.TopLeft), ("Top right", Corner.TopRight), ("Bottom left", Corner.BottomLeft), ("Bottom right", Corner.BottomRight)));
        Row(p, "Play a sound", "", Toggle(S.Sound, v => S.Sound = v)); Row(p, "Sound volume", "", Slide(S.SoundVolume, 0, 100, " %", v => S.SoundVolume = v)); p.Children.Add(Ux.Btn("Play test sound", () => Sounds.Play(true, S.SoundVolume)).M(0, 12, 0, 0)); ((FrameworkElement)p.Children[^1]).HorizontalAlignment = HorizontalAlignment.Left;
        Head(p, "Discord");
        var ds = Ux.Text("", "Sub"); Row(p, "Show Encore on my Discord profile", "Shows that Encore is running and how many clips you saved. Never what you are recording.", Toggle(S.Discord, v => S.Discord = v));
        if (DiscordPresence.DefaultAppId == "") Row(p, "Discord application ID", "From discord.com/developers/applications.", Input(S.DiscordAppId, "123456789012345678", v => S.DiscordAppId = new string(v.Where(char.IsDigit).ToArray())));
        p.Children.Add(ds.M(0, 8, 0, 0)); w.OnTick = () => ds.Text = S.Discord ? app.Discord.Status : "";
        Head(p, "Help");
        var help = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) }; help.Children.Add(Ux.Btn("Open log", () => { try { System.Diagnostics.Process.Start("notepad.exe", Log.FilePath); } catch { } }));
        help.Children.Add(Ux.Btn("Reset all settings", () =>
        {
            if (MessageBox.Show(w, "Put every setting back to its default? Your clips and favorites are kept.", "Reset settings", MessageBoxButton.OKCancel, MessageBoxImage.None, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
            app.S = new Settings { Favorites = S.Favorites, ClipFolder = S.ClipFolder, TrayHintShown = true }; app.BindKeys(); app.SettingsChanged(); w.RefreshPage();
        }).M(8, 0, 0, 0)); help.Children.Add(Ux.Btn("Quit Encore", () => app.Quit()).M(8, 0, 0, 0)); p.Children.Add(help);
        p.Children.Add(Ux.Text("Uses FFmpeg (GPL), Vosk (Apache 2.0) and NAudio (MIT). See LICENSES.txt.", "Sub").M(0, 22, 0, 0));
        return view;
    }
}
