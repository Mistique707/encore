using System.Media;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
namespace Encore;

/// System-wide shortcuts through RegisterHotKey: works in full-screen and elevated games without a keyboard hook.
sealed class Hotkeys
{
    [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);
    readonly HwndSource src; readonly Dictionary<int, Action> actions = new(); int next = 1;
    public readonly Dictionary<string, string> Errors = new();

    public Hotkeys()
    {
        src = new HwndSource(new HwndSourceParameters("EncoreKeys") { ParentWindow = new IntPtr(-3), Width = 0, Height = 0, WindowStyle = 0 });
        src.AddHook((IntPtr h, int m, IntPtr w, IntPtr l, ref bool handled) => { if (m == 0x312 && actions.TryGetValue((int)w, out var a)) { handled = true; a(); } return IntPtr.Zero; });
    }

    public static string Format(ModifierKeys m, Key k) =>
        (m.HasFlag(ModifierKeys.Control) ? "Ctrl+" : "") + (m.HasFlag(ModifierKeys.Alt) ? "Alt+" : "") + (m.HasFlag(ModifierKeys.Shift) ? "Shift+" : "") + k;

    static bool Parse(string s, out uint mods, out uint vk)
    {
        mods = 0x4000; vk = 0; // no auto-repeat
        foreach (var p in s.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            switch (p) { case "Ctrl": mods |= 2; break; case "Alt": mods |= 1; break; case "Shift": mods |= 4; break; default: if (Enum.TryParse<Key>(p, true, out var k)) vk = (uint)KeyInterop.VirtualKeyFromKey(k); break; }
        return vk != 0;
    }

    public void Set(string name, string keys, Action a)
    {
        Errors.Remove(name); if (keys == "") return;
        int id = next++;
        if (!Parse(keys, out var m, out var vk)) Errors[name] = "That shortcut is not valid";
        else if (!RegisterHotKey(src.Handle, id, m, vk)) { Errors[name] = $"{keys} is already used by another app (Medal, GeForce Overlay...). Pick another."; Log.Write($"hotkey {keys} is taken"); }
        else actions[id] = a;
    }
    public void Clear() { foreach (var id in actions.Keys) UnregisterHotKey(src.Handle, id); actions.Clear(); Errors.Clear(); }
}

static class Sounds
{
    static SoundPlayer? player; static string key = "";
    /// Two short soft notes, rising for success and falling for a problem.
    public static void Play(bool ok, int volume)
    {
        if (volume <= 0) return;
        try
        {
            string k = $"{ok}{volume}";
            if (player == null || key != k)
            {
                const int rate = 44100; var pcm = new short[(int)(rate * 0.26)]; double[] f = ok ? new[] { 659.3, 987.8 } : new[] { 392.0, 293.7 };
                for (int n = 0; n < 2; n++)
                    for (int i = (int)(n * 0.085 * rate), j = 0; i < pcm.Length; i++, j++)
                    { double t = j / (double)rate; pcm[i] += (short)(Math.Sin(2 * Math.PI * f[n] * t) * Math.Min(1, t / 0.004) * Math.Exp(-t * 20) * 13000 * volume / 100); }
                var ms = new MemoryStream(); var w = new BinaryWriter(ms); Wav.Write(w, pcm, 1, rate); w.Flush(); ms.Position = 0;
                player = new SoundPlayer(ms); player.Load(); key = k;
            }
            player.Play();
        }
        catch (Exception e) { Log.Write("sound: " + e.Message); }
    }
}

/// Click-through notification shown over borderless games. Hidden from screen capture, so it never ends up in clips.
sealed class Overlay : Window
{
    [DllImport("user32.dll")] static extern int GetWindowLongW(IntPtr h, int i);
    [DllImport("user32.dll")] static extern int SetWindowLongW(IntPtr h, int i, int v);
    [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr h, uint a);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hgt, uint f);
    readonly TextBlock text; readonly Border dot; readonly DispatcherTimer hide = new();

    public Overlay()
    {
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent; ShowInTaskbar = false; Topmost = true; ShowActivated = false;
        Focusable = false; IsHitTestVisible = false; SizeToContent = SizeToContent.WidthAndHeight; ResizeMode = ResizeMode.NoResize; Title = "Encore notification";
        text = new TextBlock { FontFamily = Ux.Res<FontFamily>("Head"), FontSize = 17, Foreground = Ux.Brush("Text"), VerticalAlignment = VerticalAlignment.Center };
        dot = new Border { Width = 5, CornerRadius = new CornerRadius(2.5), Margin = new Thickness(0, 0, 12, 0) };
        Content = new Border { Background = new SolidColorBrush(Color.FromArgb(242, 16, 17, 20)), CornerRadius = new CornerRadius(9), Padding = new Thickness(12, 11, 18, 11), Margin = new Thickness(24), Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { dot, text } } };
        hide.Tick += (_, _) => { hide.Stop(); Hide(); };
        SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(this).Handle;
            SetWindowLongW(h, -20, GetWindowLongW(h, -20) | 0x08000000 | 0x20 | 0x80); // no-activate, transparent to input, tool window
            SetWindowDisplayAffinity(h, 0x11);                                           // exclude from capture
            ((HwndSource)PresentationSource.FromVisual(this)).CompositionTarget.RenderMode = RenderMode.SoftwareOnly; // see App.ShowWindow
            StayBack.Attach(this);
        };
    }

    public void Say(string msg, bool error, Corner corner, IntPtr monitor, double seconds)
    {
        text.Text = msg; dot.Background = Ux.Brush(error ? "Bad" : "Accent");
        hide.Stop(); hide.Interval = TimeSpan.FromSeconds(seconds); hide.Start();
        if (!IsVisible) Show();
        UpdateLayout();
        var d = Displays.Pick("", monitor); if (d == null) return;
        var h = new WindowInteropHelper(this).Handle;
        // First move onto the right monitor so WPF picks up its DPI, then align to the corner.
        SetWindowPos(h, new IntPtr(-1), d.X + 10, d.Y + 10, 0, 0, 0x11); UpdateLayout();
        var dpi = VisualTreeHelper.GetDpi(this); int w = (int)(ActualWidth * dpi.DpiScaleX), ht = (int)(ActualHeight * dpi.DpiScaleY);
        int x = corner is Corner.TopLeft or Corner.BottomLeft ? d.X : d.X + d.W - w, y = corner is Corner.TopLeft or Corner.TopRight ? d.Y : d.Y + d.H - ht;
        SetWindowPos(h, new IntPtr(-1), x, y, 0, 0, 0x11);
    }
}

/// Small helpers for building UI in code.
static class Ux
{
    public static T Res<T>(string k) => (T)Application.Current.FindResource(k);
    public static Brush Brush(string k) => Res<Brush>(k);
    public static TextBlock Text(string t, string? style = null) { var b = new TextBlock { Text = t }; if (style != null) b.Style = Res<Style>(style); return b; }
    public static TextBlock Icon(string glyph, double size = 15) => new() { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = size, VerticalAlignment = VerticalAlignment.Center };
    public static Button Btn(string text, Action click, string? style = null, string? glyph = null)
    {
        object content = text;
        if (glyph != null) { var ic = Icon(glyph, 14); ic.Margin = new Thickness(0, 0, 8, 0); content = new StackPanel { Orientation = Orientation.Horizontal, Children = { ic, new TextBlock { Text = text } } }; }
        var b = new Button { Content = content }; if (style != null) b.Style = Res<Style>(style);
        System.Windows.Automation.AutomationProperties.SetName(b, text); b.Click += (_, _) => click(); return b;
    }
    /// Reacts to every way of flipping it: mouse, keyboard and screen readers (those do not click).
    public static CheckBox Switch(bool on, Action<bool> set) { var c = new CheckBox { IsChecked = on }; c.Checked += (_, _) => set(true); c.Unchecked += (_, _) => set(false); return c; }
    public static T At<T>(this T e, int row, int col) where T : UIElement { Grid.SetRow(e, row); Grid.SetColumn(e, col); return e; }
    public static T M<T>(this T e, double l, double t, double r, double b) where T : FrameworkElement { e.Margin = new Thickness(l, t, r, b); return e; }
    public static string Size(long b) => b >= 1e9 ? $"{b / 1e9:0.0} GB" : $"{b / 1e6:0.#} MB";
    public static string Time(double s) => $"{(int)s / 60}:{(int)s % 60:00}";
    public static string Ago(DateTime d)
    {
        var t = DateTime.Now - d;
        return t.TotalMinutes < 1 ? "just now" : t.TotalMinutes < 60 ? $"{(int)t.TotalMinutes} min ago" : d.Date == DateTime.Today ? $"today {d:t}" : d.Date == DateTime.Today.AddDays(-1) ? $"yesterday {d:t}" : d.Year == DateTime.Now.Year ? $"{d:d MMM} {d:t}" : $"{d:d MMM yyyy}";
    }
}
