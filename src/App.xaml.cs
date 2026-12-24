using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;
namespace Encore;

static class Program
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int MessageBoxW(IntPtr h, string t, string c, uint f);

    [STAThread]
    static void Main(string[] args)
    {
        // Before touching WPF: running from inside the zip leaves every other file behind.
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "engine", "ffmpeg.exe")) || !File.Exists(Path.Combine(AppContext.BaseDirectory, "voice", "am", "final.mdl")))
        {
            MessageBoxW(IntPtr.Zero, "Some of Encore's files are missing.\n\nRight-click the zip, choose \"Extract All\", then run Encore.exe from the extracted folder.", "Encore", 0x30);
            return;
        }
        bool test = args.Contains("--test-instance"); string suffix = test ? ".Test" : ""; // off-screen, muted, beside a normal copy
        using var mutex = new Mutex(true, @"Local\Encore.App" + suffix, out bool first);
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Encore.Show" + suffix);
        if (!first) { show.Set(); return; }
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write("CRASH " + e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) => { Log.Write("task: " + e.Exception); e.SetObserved(); };
        var app = new App { Background = args.Contains("--background"), ShowSignal = show, TestInstance = test };
        app.InitializeComponent(); app.Run();
    }
}

public partial class App : Application
{
    internal bool Background, TestInstance; internal EventWaitHandle ShowSignal = null!;
    internal static new App Current => (App)Application.Current;
    internal Settings S = null!; internal Engine Engine = null!; internal Hotkeys Keys = null!; internal DiscordPresence Discord = null!; int clipCount;
    Overlay overlay = null!; Forms.NotifyIcon tray = null!; MainWindow? window; DispatcherTimer apply = null!;
    Forms.ToolStripMenuItem bufferItem = null!; bool quitting;
    internal event Action? ClipsChanged;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, x) => { Log.Write("UI: " + x.Exception); x.Handled = true; };
        S = Settings.Load();
        Log.Write($"Encore {typeof(App).Assembly.GetName().Version} started on {Environment.OSVersion.Version}, {Environment.ProcessorCount} threads");
        apply = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) }; apply.Tick += (_, _) => { apply.Stop(); S.Save(); Task.Run(() => Engine.Apply(S)); };

        overlay = new Overlay(); Keys = new Hotkeys(); Engine = new Engine(S);
        Engine.Clipping += extra => Ui(() => { if (S.Overlay) overlay.Say(extra > 0 ? $"Clipping, {extra:0} s to go" : "Clipping...", false, S.OverlayCorner, Engine.Games.Current?.Monitor ?? IntPtr.Zero, extra + 8); if (extra == 0) Chime(true); });
        Engine.Saved += c => Ui(() =>
        {
            clipCount++;
            if (S.Overlay) overlay.Say($"Clip saved  ({Math.Round(c.Seconds)} s)", false, S.OverlayCorner, Engine.Games.Current?.Monitor ?? IntPtr.Zero, 2.5);
            if (S.ExtraSeconds > 0) Chime(true);
            Task.Run(() => { Library.Enforce(S); Ui(() => ClipsChanged?.Invoke()); });
        });
        Engine.Failed += m => Ui(() => { overlay.Say(m, true, S.OverlayCorner, Engine.Games.Current?.Monitor ?? IntPtr.Zero, 4); Chime(false); });
        Discord = new DiscordPresence(() => (S.Discord, S.DiscordAppId != "" ? S.DiscordAppId : DiscordPresence.DefaultAppId,
            Engine.Buffering ? "Ready to clip" : "Clip buffer paused", clipCount == 0 ? "No clips yet this session" : $"{clipCount} clip{(clipCount == 1 ? "" : "s")} this session"));
        BindKeys(); BuildTray(); FixAutostart();
        Task.Run(Engine.Start);

        ThreadPool.RegisterWaitForSingleObject(ShowSignal, (_, _) => Ui(ShowWindow), null, -1, false);
        SessionEnding += (_, _) => Quit();
        if (!Background && !S.StartMinimized) ShowWindow();
    }

    void Ui(Action a) => Dispatcher.BeginInvoke(a);
    void Chime(bool ok) { if (S.Sound) Sounds.Play(ok, S.SoundVolume); }

    /// Save and apply shortly after the last change, so dragging a slider does not restart capture repeatedly.
    internal void SettingsChanged() { apply.Stop(); apply.Start(); }

    internal void BindKeys()
    {
        Keys.Clear();
        Keys.Set("clip", S.ClipHotkey, () => Engine.Trigger(Clock.Now));
        Keys.Set("toggle", S.ToggleHotkey, ToggleBuffer);
    }

    internal void ToggleBuffer()
    {
        S.BufferOn = !S.BufferOn; S.Save(); Task.Run(() => Engine.Apply(S));
        if (S.Overlay) overlay.Say(S.BufferOn ? "Clip buffer on" : "Clip buffer off", false, S.OverlayCorner, Engine.Games.Current?.Monitor ?? IntPtr.Zero, 2);
        window?.RefreshPage();
    }

    void BuildTray()
    {
        using var ico = GetResourceStream(new Uri("pack://application:,,,/encore.ico")).Stream;
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open Encore", null, (_, _) => ShowWindow());
        menu.Items.Add("Clip now", null, (_, _) => Engine.Trigger(Clock.Now));
        bufferItem = new Forms.ToolStripMenuItem("Clip buffer", null, (_, _) => ToggleBuffer()); menu.Items.Add(bufferItem);
        menu.Items.Add("Open clips folder", null, (_, _) => OpenFolder(S.Folder));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => Quit());
        menu.Opening += (_, _) => bufferItem.Checked = S.BufferOn;
        tray = new Forms.NotifyIcon { Icon = new System.Drawing.Icon(ico), Text = "Encore", Visible = true, ContextMenuStrip = menu };
        tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) ShowWindow(); };
    }

    internal static void OpenFolder(string path)
    {
        try { Directory.CreateDirectory(path); System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception e) { Log.Write("open folder: " + e.Message); }
    }

    internal void ShowWindow()
    {
        if (window == null)
        {
            window = new MainWindow(); window.Closing += (_, e) => { if (!quitting && !S.CloseToTray) Quit(); };
            window.Closed += (_, _) =>
            {
                window = null; if (quitting) return;
                if (!S.TrayHintShown) { S.TrayHintShown = true; S.Save(); tray.ShowBalloonTip(5000, "Encore is still running", "It keeps your last moments ready to clip. Right-click this icon to quit.", Forms.ToolTipIcon.None); }
                // The whole UI is thrown away while you play; give its memory back.
                Dispatcher.BeginInvoke(() => { GC.Collect(2, GCCollectionMode.Aggressive, true, true); }, DispatcherPriority.ApplicationIdle);
            };
        }
        if (TestInstance) { window.ShowActivated = false; window.ShowInTaskbar = false; window.WindowStartupLocation = WindowStartupLocation.Manual; window.Left = -8000; window.Top = 0; window.Show(); return; }
        window.Show(); if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal; window.Activate();
    }

    internal void Quit()
    {
        if (quitting) return; quitting = true;
        S.Save(); tray.Visible = false; tray.Dispose(); Keys.Clear(); window?.Close();
        var limit = DateTime.UtcNow.AddSeconds(20); // let a clip that is being written finish
        while (Engine.Pending > 0 && DateTime.UtcNow < limit) Thread.Sleep(50);
        Discord.Dispose(); Engine.Dispose(); Log.Write("quit"); Shutdown();
    }

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    static string RunValue => $"\"{Environment.ProcessPath}\" --background";
    internal static bool Autostart
    {
        get { using var k = Registry.CurrentUser.OpenSubKey(RunKey); return k?.GetValue("Encore") != null; }
        set { using var k = Registry.CurrentUser.CreateSubKey(RunKey); if (value) k.SetValue("Encore", RunValue); else k.DeleteValue("Encore", false); }
    }
    static void FixAutostart() { try { if (Autostart) Autostart = true; } catch { } } // the portable folder may have moved
}
