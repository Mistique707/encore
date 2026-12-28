using System.Collections.Specialized;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
namespace Encore;

/// Scrubber with two trim handles.
sealed class Timeline : FrameworkElement
{
    public double Length = 1, From, To = 1, Position; int drag;
    public event Action<double>? Seek; public event Action? RangeChanged;
    public Timeline() { Height = 46; Cursor = Cursors.Hand; Focusable = true; FocusVisualStyle = Ux.Res<Style>("Focus"); AutomationProperties.SetName(this, "Timeline. Left and right arrows seek, I and O set the start and end."); }
    double X(double t) => 9 + t / Length * Math.Max(1, ActualWidth - 18);
    double T(double x) => Math.Clamp((x - 9) / Math.Max(1, ActualWidth - 18) * Length, 0, Length);

    protected override void OnRender(DrawingContext d)
    {
        d.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize)); double a = X(From), b = X(To), p = X(Position);
        d.DrawRoundedRectangle(Ux.Brush("Panel2"), null, new Rect(9, 10, Math.Max(0, ActualWidth - 18), 26), 5, 5);
        d.DrawRectangle(new SolidColorBrush(Color.FromArgb(70, 255, 176, 32)), null, new Rect(a, 10, Math.Max(0, b - a), 26));
        d.DrawRoundedRectangle(Ux.Brush("Accent"), null, new Rect(a - 8, 8, 8, 30), 3, 3); d.DrawRoundedRectangle(Ux.Brush("Accent"), null, new Rect(b, 8, 8, 30), 3, 3);
        d.DrawRectangle(Ux.Brush("Text"), null, new Rect(p - 1, 4, 2, 38));
    }
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus(); double x = e.GetPosition(this).X; drag = Math.Abs(x - X(From) + 4) < 9 ? 1 : Math.Abs(x - X(To) - 4) < 9 ? 2 : 3; CaptureMouse(); Drag(x);
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        double x = e.GetPosition(this).X; Cursor = Math.Abs(x - X(From) + 4) < 9 || Math.Abs(x - X(To) - 4) < 9 ? Cursors.SizeWE : Cursors.Hand; if (drag != 0) Drag(x);
    }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) { drag = 0; ReleaseMouseCapture(); }
    void Drag(double x)
    {
        double t = T(x), min = Math.Min(0.5, Length);
        if (drag == 1) { From = Math.Min(t, To - min); if (From < 0) From = 0; t = From; } else if (drag == 2) { To = Math.Max(t, From + min); if (To > Length) To = Length; t = To; }
        if (drag < 3) RangeChanged?.Invoke();
        Position = t; Seek?.Invoke(t); InvalidateVisual();
    }
    public void SetEdge(bool start) { double min = Math.Min(0.5, Length); if (start) From = Math.Max(0, Math.Min(Position, To - min)); else To = Math.Min(Length, Math.Max(Position, From + min)); RangeChanged?.Invoke(); InvalidateVisual(); }
}

sealed class PlayerPage : DockPanel
{
    readonly MainWindow w; readonly Clip c; readonly App app = App.Current;
    readonly MediaElement media = new() { LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Close, ScrubbingEnabled = true, Stretch = Stretch.Uniform };
    readonly Timeline line = new(); readonly TextBlock time = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 13 }, note = Ux.Text("", "Sub"), range = Ux.Text("", "Sub");
    readonly Button play; readonly TextBlock playIcon = Ux.Icon("\uE769", 16); readonly StackPanel actions = new() { Orientation = Orientation.Horizontal };
    internal bool Playing => playing;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(40) }; bool playing, closed; CancellationTokenSource? job;

    public PlayerPage(MainWindow window, Clip clip)
    {
        w = window; c = clip; Focusable = true; FocusVisualStyle = null;
        var title = new TextBox { Text = c.Name, FontSize = 17, FontWeight = FontWeights.SemiBold, Background = Brushes.Transparent, MinWidth = 260, MaxWidth = 560, HorizontalAlignment = HorizontalAlignment.Left, ToolTip = "Click to rename" }; AutomationProperties.SetName(title, "Clip name");
        title.LostKeyboardFocus += (_, _) => Rename(title); title.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Rename(title); Focus(); e.Handled = true; } };
        Button favB = null!; favB = Ux.Btn("Favorite", () => { if (w.IsFav(c)) app.S.Favorites.RemoveAll(x => x.Equals(c.Path, StringComparison.OrdinalIgnoreCase)); else app.S.Favorites.Add(c.Path); app.S.Save(); Star(favB); }, "Quiet", "\uE734"); Star(favB);
        var top = new DockPanel { Margin = new Thickness(18, 16, 28, 12) }; var back = Ux.Btn("Clips", w.Back, "Quiet", "\uE72B"); SetDock(back, Dock.Left); top.Children.Add(back);
        var right = new StackPanel { Orientation = Orientation.Horizontal, Children = { favB, Ux.Btn("Show in folder", () => System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{c.Path}\""), "Quiet", "\uE838"), Ux.Btn("Delete", Delete, "Quiet", "\uE74D") } };
        SetDock(right, Dock.Right); top.Children.Add(right); top.Children.Add(title.M(8, 0, 8, 0)); SetDock(top, Dock.Top); Children.Add(top);

        play = new Button { Content = playIcon, Width = 44, Height = 40, Padding = new Thickness(0) }; AutomationProperties.SetName(play, "Play or pause"); play.Click += (_, _) => Toggle();
        var vol = new Slider { Width = 90, Maximum = 1, Value = 0.8, VerticalAlignment = VerticalAlignment.Center }; AutomationProperties.SetName(vol, "Playback volume"); vol.ValueChanged += (_, _) => media.Volume = vol.Value; media.Volume = 0.8; media.IsMuted = app.TestInstance;
        var volIcon = Ux.Icon("\uE767"); volIcon.Foreground = Ux.Brush("Muted");
        var ctl = new Grid { ColumnDefinitions = { new() { Width = GridLength.Auto }, new() { Width = GridLength.Auto }, new(), new() { Width = GridLength.Auto }, new() { Width = GridLength.Auto } } };
        ctl.Children.Add(play.At(0, 0)); ctl.Children.Add(time.M(12, 0, 12, 0).At(0, 1)); ctl.Children.Add(line.At(0, 2)); ctl.Children.Add(volIcon.M(12, 0, 6, 0).At(0, 3)); ctl.Children.Add(vol.At(0, 4));

        var size = new ComboBox { Width = 150, Margin = new Thickness(20, 0, 0, 0) }; AutomationProperties.SetName(size, "Upload size limit");
        foreach (var (t, mb) in new[] { ("Discord, 10 MB", 10), ("25 MB", 25), ("Nitro Basic, 50 MB", 50), ("100 MB", 100) }) size.Items.Add(new ComboBoxItem { Content = t, Tag = mb }); size.SelectedIndex = 0;
        actions.Children.Add(Ux.Btn("Save trimmed copy", Trim, "Primary", "\uE8C6")); actions.Children.Add(Ux.Btn("Copy file", Copy, null, "\uE8C8").M(8, 0, 0, 0));
        actions.Children.Add(size); actions.Children.Add(Ux.Btn("Make small copy", () => Shrink((int)((ComboBoxItem)size.SelectedItem).Tag), null, "\uE72D").M(8, 0, 0, 0));
        var bottom = new StackPanel { Margin = new Thickness(28, 12, 28, 22), Children = { ctl, range.M(0, 4, 0, 12), actions, note.M(0, 10, 0, 0) } }; note.MinHeight = 18; SetDock(bottom, Dock.Bottom); Children.Add(bottom);
        Children.Add(new Border { Background = Brushes.Black, CornerRadius = new CornerRadius(8), Margin = new Thickness(28, 0, 28, 0), Child = media });
        media.MouseLeftButtonUp += (_, _) => { Focus(); Toggle(); };

        media.MediaOpened += (_, _) => { if (media.NaturalDuration.HasTimeSpan) { line.Length = Math.Max(0.1, media.NaturalDuration.TimeSpan.TotalSeconds); line.To = line.Length; line.From = 0; ShowRange(); line.InvalidateVisual(); } };
        media.MediaFailed += (_, e) => { Log.Write("player: " + e.ErrorException.Message); note.Text = "Windows cannot play this video here (HEVC clips need Microsoft's HEVC extension)."; if (actions.Children.Count < 5) actions.Children.Add(Ux.Btn("Open in default player", () => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(c.Path) { UseShellExecute = true })).M(8, 0, 0, 0)); };
        media.MediaEnded += (_, _) => { Pause(); };
        line.Seek += t => { Pause(); media.Position = TimeSpan.FromSeconds(t); Clock_(); }; line.RangeChanged += ShowRange;
        timer.Tick += (_, _) => { line.Position = media.Position.TotalSeconds; if (playing && line.Position >= line.To && line.To < line.Length - 0.05) Pause(); line.InvalidateVisual(); Clock_(); };
        PreviewKeyDown += (_, e) =>
        {
            if (Keyboard.FocusedElement is TextBox or ComboBoxItem) return;
            double step = Keyboard.Modifiers == ModifierKeys.Shift ? 1 / 30.0 : 2;
            switch (e.Key)
            {
                case Key.Space when Keyboard.FocusedElement is not Button: Toggle(); break;
                case Key.Left when Keyboard.FocusedElement is not (Slider or ComboBox): Move(-step); break;
                case Key.Right when Keyboard.FocusedElement is not (Slider or ComboBox): Move(step); break;
                case Key.I: line.SetEdge(true); break; case Key.O: line.SetEdge(false); break;
                case Key.Escape: w.Back(); break; default: return;
            }
            e.Handled = true;
        };
        Loaded += (_, _) => { if (closed) return; media.Source = new Uri(c.Path); Play(); Focus(); };
    }

    void Star(Button b) { bool f = w.IsFav(c); b.Foreground = Ux.Brush(f ? "Accent" : "Text"); ((TextBlock)((StackPanel)b.Content).Children[0]).Text = f ? "\uE735" : "\uE734"; }
    void Clock_() => time.Text = $"{Ux.Time(line.Position)} / {Ux.Time(line.Length)}";
    void ShowRange() => range.Text = line.From > 0.01 || line.To < line.Length - 0.01 ? $"Selected {line.To - line.From:0.0} s of {line.Length:0.0} s" : "Drag the yellow handles to trim. I and O set the start and end at the playhead.";
    void Play() { if (media.Position.TotalSeconds >= line.To - 0.05) media.Position = TimeSpan.FromSeconds(line.From); media.Play(); playing = true; playIcon.Text = "\uE769"; timer.Start(); }
    void Pause() { media.Pause(); playing = false; playIcon.Text = "\uE768"; timer.Stop(); }
    void Toggle() { if (playing) Pause(); else Play(); }
    void Move(double d) { Pause(); line.Position = Math.Clamp(media.Position.TotalSeconds + d, 0, line.Length); media.Position = TimeSpan.FromSeconds(line.Position); line.InvalidateVisual(); Clock_(); }

    public void Close() { if (closed) return; closed = true; timer.Stop(); media.Stop(); media.Close(); media.Source = null; job?.Cancel(); _ = app.GiveBack(); }
    async Task Release() { timer.Stop(); media.Stop(); media.Close(); media.Source = null; await Task.Delay(150); } // the file must be closed before it can be moved

    async void Rename(TextBox t)
    {
        string name = ClipWriter.SafeName(t.Text); if (closed || t.Text.Trim() == "" || name == c.Name) { t.Text = c.Name; return; }
        string to = ClipWriter.Unique(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(c.Path)!, name + ".mp4")), from = c.Path; c.Path = to; t.Text = c.Name;
        await Release();
        try { File.Move(from, to); int i = app.S.Favorites.FindIndex(x => x.Equals(from, StringComparison.OrdinalIgnoreCase)); if (i >= 0) { app.S.Favorites[i] = to; app.S.Save(); } note.Text = "Renamed"; }
        catch (Exception e) { c.Path = from; t.Text = c.Name; note.Text = "Could not rename: " + e.Message; }
        if (!closed) { media.Source = new Uri(c.Path); media.Play(); media.Pause(); playing = false; playIcon.Text = "\uE768"; }
    }

    async void Delete()
    {
        Pause();
        if (MessageBox.Show(w, $"Move \"{c.Name}\" to the Recycle Bin?", "Delete clip", MessageBoxButton.OKCancel, MessageBoxImage.None, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        await Release();
        if (Library.Recycle(c.Path)) { app.S.Favorites.RemoveAll(x => x.Equals(c.Path, StringComparison.OrdinalIgnoreCase)); app.S.Save(); w.Back(); }
        else { note.Text = "Could not delete the clip. It may be open in another app."; media.Source = new Uri(c.Path); }
    }

    static void ToClipboard(string path) { var l = new StringCollection { path }; Clipboard.SetFileDropList(l); }
    void Copy() { try { ToClipboard(c.Path); note.Text = "Copied. Paste it into Discord or a folder."; } catch (Exception e) { note.Text = "Could not copy: " + e.Message; } }

    async Task Work(string busy, Func<CancellationToken, Task<string>> run, bool copy)
    {
        Pause(); actions.IsEnabled = false; note.Text = busy; job = new(); var ct = job.Token;
        try
        {
            var path = await Task.Run(() => run(ct)); if (closed) return;
            string extra = ""; if (copy) try { ToClipboard(path); extra = " It is on your clipboard, ready to paste."; } catch { }
            note.Text = $"Saved {System.IO.Path.GetFileName(path)} ({Ux.Size(new FileInfo(path).Length)}).{extra}";
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Log.Write("export: " + e); note.Text = e is InvalidOperationException ? e.Message : "That did not work: " + e.Message; }
        actions.IsEnabled = true;
    }
    async void Trim() { double a = line.From, b = line.To; await Work("Saving the trimmed copy...", ct => Library.Trim(c.Path, a, b, ct), false); }
    async void Shrink(int mb) { double a = line.From, b = line.To; await Work($"Making a copy under {mb} MB. This can take a minute...", ct => Library.Shrink(c.Path, a, b, mb, ct), true); }
}
