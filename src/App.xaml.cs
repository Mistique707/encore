using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;
namespace Encore;

static class Program
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int MessageBoxW(IntPtr h, string t, string c, uint f);
    internal static string[] Args = Array.Empty<string>(); internal static string Suffix = "";
    static Mutex? instance; internal static EventWaitHandle? Show;
    internal static bool Has(string arg) => Args.Contains(arg);

    [STAThread]
    static void Main(string[] args)
    {
        Args = args; Suffix = Has("--test-instance") ? ".Test" : ""; // a test copy runs off-screen and muted beside the normal one
        if (!File.Exists(Paths.Ffmpeg) || !File.Exists(Path.Combine(Paths.Root, "voice", "am", "final.mdl")))
        {
            MessageBoxW(IntPtr.Zero, "Some of Encore's files are missing.\n\nRight-click the zip, choose \"Extract All\", then run Encore.exe from the extracted folder.", "Encore", 0x30);
            return;
        }
        // While an update is being installed, only the updater may start Encore.
        if (!Has("--updated") && Mutex.TryOpenExisting(@"Local\Encore.Updating" + Suffix, out var updating)) { updating.Dispose(); return; }
        instance = new Mutex(true, @"Local\Encore.App" + Suffix, out bool first);
        Show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Encore.Show" + Suffix);
        if (!first) { Show.Set(); return; }
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write("CRASH " + e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) => { Log.Write("task: " + e.Exception); e.SetObserved(); };
        var app = new App(); app.InitializeComponent(); app.Run(); Release();
    }

    /// Lets another copy become the running one.
    internal static void Release() { instance?.Dispose(); Show?.Dispose(); instance = null; Show = null; }
}

public partial class App : Application
{
    internal static new App Current => (App)Application.Current;
    internal static readonly Version Version = Version.Parse(typeof(App).Assembly.GetName().Version!.ToString(3));
    internal readonly bool TestInstance = Program.Has("--test-instance");
    internal Settings S = null!; internal Engine Engine = null!; internal Hotkeys Keys = null!; internal DiscordPresence Discord = null!; internal Updater Updates = null!;
    Overlay overlay = null!; Forms.NotifyIcon tray = null!; MainWindow? window; DispatcherTimer apply = null!; readonly DateTime started = DateTime.Now;
    Forms.ToolStripMenuItem bufferItem = null!, updateItem = null!; Drawing.Icon iconOn = null!, iconOff = null!; Action? balloonClick; RegisteredWaitHandle? showWait; bool quitting; Task afterStart = Task.CompletedTask;
    internal event Action? ClipsChanged;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, x) => { Log.Write("UI: " + x.Exception); x.Handled = true; };
        string url = Updater.Home; if (TestInstance) { int i = Array.IndexOf(Program.Args, "--update-url"); if (i >= 0) url = Program.Args[i + 1]; }
        Updates = new Updater(Paths.Root, Path.Combine(Paths.Data, "update"), Version, url);
        if (Updates.Unfinished && !Program.Has("--updated")) { Repair(); return; }

        S = Settings.Load(); if (S.IsNew) S.LastVersion = Version.ToString();
        Log.Write($"Encore {Version} started on {Environment.OSVersion.Version}, {Environment.ProcessorCount} threads");
        apply = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) }; apply.Tick += (_, _) => { apply.Stop(); S.Save(); Task.Run(() => Engine.Apply(S)); };

        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly; // until the window opens, see ShowWindow
        overlay = new Overlay(); Keys = new Hotkeys(); Engine = new Engine(S);
        Engine.Clipping += extra => Ui(() => { Say(extra > 0 ? $"Clipping, {extra:0} s to go" : "Clipping...", extra + 8); if (extra == 0) Chime(true); });
        Engine.Saved += c => Ui(() =>
        {
            Say($"Clip saved  ({Math.Round(c.Seconds)} s)", 2.5); if (S.ExtraSeconds > 0) Chime(true);
            Task.Run(() => { Library.Enforce(S); Ui(() => ClipsChanged?.Invoke()); });
        });
        Engine.Failed += m => Ui(() => { Say(m, 4, true); Chime(false); });
        Engine.SwitchAsked += on => Ui(() => SetClipping(on));
        Discord = new DiscordPresence(() => S.Discord ? Presence.For(Engine.Games.Current, Engine.Buffering, started) : null, TestInstance ? "encore-test-" : "discord-ipc-");
        BindKeys(); BuildTray(); if (!TestInstance) FixAutostart();
        var ready = Task.Run(Engine.Start);

        showWait = ThreadPool.RegisterWaitForSingleObject(Program.Show!, (_, _) => Ui(ShowWindow), null, -1, false);
        SessionEnding += (_, _) => Quit(); WatchPower();
        if (Program.Has("--show") || !Program.Has("--background") && !S.StartMinimized) ShowWindow();
        afterStart = AfterStart(ready); _ = LookForUpdates();
    }

    void Ui(Action a) => Dispatcher.BeginInvoke(a);
    void Chime(bool ok) { if (S.Sound && !TestInstance) Sounds.Play(ok, S.SoundVolume); }
    void Say(string text, double seconds, bool error = false) { if (S.Overlay || error) overlay.Say(text, error, S.OverlayCorner, Engine.Games.Current?.Monitor ?? IntPtr.Zero, seconds); }

    /// Save and apply shortly after the last change, so dragging a slider does not restart capture repeatedly.
    internal void SettingsChanged() { apply.Stop(); apply.Start(); }

    internal void BindKeys()
    {
        Keys.Clear();
        Keys.Set("clip", S.ClipHotkey, () => Engine.Trigger(Clock.Now));
        Keys.Set("toggle", S.ToggleHotkey, () => SetClipping(!S.BufferOn));
    }

    /// The shortcut for an action, or "" when it has none or another program owns it.
    internal string Key(string name) => Keys.Errors.ContainsKey(name) ? "" : name == "clip" ? S.ClipHotkey : S.ToggleHotkey;

    /// The one switch behind the voice commands, the hotkey, the tray and the window.
    internal void SetClipping(bool on, bool say = true)
    {
        bool same = S.BufferOn == on; S.BufferOn = on;
        if (!same) { S.Save(); Task.Run(() => Engine.Apply(S)); Log.Write(on ? "clipping on" : "clipping off"); }
        if (say)
        {
            string back = S.Voice && S.VoiceSwitch ? $".  Say \"Hey {S.WakeName}, {Settings.First(S.StartCommand)}\" to resume" : Key("toggle") != "" ? $".  {Key("toggle")} turns it back on" : "";
            Say($"Clipping {(same ? "is already " : "")}{(on ? "on" : "off" + back)}", on ? 2.5 : 5); Chime(on);
        }
        ShowState();
    }

    // ---------------------------------------------------------------- lock and sleep

    void WatchPower()
    {
        // Encore stops touching the screen and sound drivers while nobody is there, and gives them time after waking up.
        SystemEvents.SessionSwitch += OnSession; SystemEvents.PowerModeChanged += OnPower; SystemEvents.DisplaySettingsChanged += OnDisplays;
    }
    void OnSession(object s, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.ConsoleDisconnect) Engine.Pause("locked", true);
        else if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect) Engine.Pause("locked", false);
    }
    void OnPower(object s, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend) Engine.Pause("asleep", true); else if (e.Mode == PowerModes.Resume) Task.Delay(5000).ContinueWith(_ => Engine.Pause("asleep", false));
    }
    void OnDisplays(object? s, EventArgs e) => Engine.Recorder.Nudge();

    // ---------------------------------------------------------------- tray

    void BuildTray()
    {
        using (var ico = GetResourceStream(new Uri("pack://application:,,,/encore.ico")).Stream) iconOn = new Drawing.Icon(ico, Forms.SystemInformation.SmallIconSize);
        using (var b = iconOn.ToBitmap())
        {
            for (int x = 0; x < b.Width; x++) for (int y = 0; y < b.Height; y++) { var c = b.GetPixel(x, y); int g = (c.R * 3 + c.G * 6 + c.B) / 10; b.SetPixel(x, y, Drawing.Color.FromArgb(c.A, g, g, g)); }
            iconOff = Drawing.Icon.FromHandle(b.GetHicon());
        }
        var menu = new Forms.ContextMenuStrip();
        updateItem = new Forms.ToolStripMenuItem("Update", null, (_, _) => { ShowWindow(); window!.ShowUpdate(); }) { Visible = false }; menu.Items.Add(updateItem);
        menu.Items.Add("Open Encore", null, (_, _) => ShowWindow());
        menu.Items.Add("Clip now", null, (_, _) => Engine.Trigger(Clock.Now));
        bufferItem = new Forms.ToolStripMenuItem("Clipping", null, (_, _) => SetClipping(!S.BufferOn)); menu.Items.Add(bufferItem);
        menu.Items.Add("Open clips folder", null, (_, _) => OpenFolder(S.Folder));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => Quit());
        tray = new Forms.NotifyIcon { Visible = true, ContextMenuStrip = menu }; ShowState();
        tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) ShowWindow(); };
        tray.BalloonTipClicked += (_, _) => balloonClick?.Invoke();
    }

    /// Grey icon while clipping is off, so nobody finds out after the play of the year.
    void ShowState() { tray.Icon = S.BufferOn ? iconOn : iconOff; tray.Text = S.BufferOn ? "Encore" : "Encore: clipping is off"; bufferItem.Checked = S.BufferOn; }

    void Balloon(string title, string text, Action? click = null) { if (TestInstance) return; balloonClick = click ?? ShowWindow; tray.ShowBalloonTip(6000, title, text, Forms.ToolTipIcon.None); }

    internal static void Open(string target) { try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true }); } catch (Exception e) { Log.Write("open: " + e.Message); } }
    internal static void OpenFolder(string path) { try { Directory.CreateDirectory(path); } catch { } Open(path); }

    internal void ShowWindow()
    {
        if (window == null)
        {
            // The graphics card draws the window, but its driver brings along dozens of threads and a lot of memory. So it is only there
            // while the window is. The message over games is always drawn without it.
            RenderOptions.ProcessRenderMode = RenderMode.Default;
            window = new MainWindow(); window.Closing += (_, e) => { if (!quitting && !S.CloseToTray) Quit(); };
            window.Activated += (_, _) => leaving++; window.Deactivated += (_, _) => Rest(15);
            window.Closed += (_, _) =>
            {
                window = null; leaving++; if (quitting) return;
                RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly; _ = GiveBack();
                if (!S.TrayHintShown) { S.TrayHintShown = true; S.Save(); Balloon("Encore is still running", "It keeps your last moments ready to clip. Right-click this icon to quit."); }
            };
        }
        if (TestInstance) { window.ShowActivated = false; window.ShowInTaskbar = false; window.WindowStartupLocation = WindowStartupLocation.Manual; window.Left = -8000; window.Top = 0; window.Show(); return; }
        window.Show(); if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal; window.Activate();
    }

    int giving, leaving;
    /// Hands back the memory of a page or window that was just closed. Players only let go of their pictures when .NET finalizes them, so once is not enough.
    internal async Task GiveBack()
    {
        int turn = ++giving; // a newer call takes over
        for (int i = 0; i < 3; i++)
        {
            await Task.Delay(600); if (turn != giving) return;
            await Task.Run(() => { GC.Collect(2, GCCollectionMode.Aggressive, true, true); GC.WaitForPendingFinalizers(); });
        }
        if (window is not { InUse: true }) await Task.Run(Ram.Release);
    }

    /// The same once Encore has only been running in the background for a while, unless someone comes back to its window.
    async void Rest(int seconds)
    {
        int turn = ++leaving; await Task.Delay(seconds * 1000);
        while (turn == leaving && Engine.Voice is { Ready: false, Error: "" }) await Task.Delay(1000); // the speech model is still loading
        if (turn == leaving && !quitting && window is not { InUse: true }) await GiveBack();
    }

    // ---------------------------------------------------------------- updates

    /// What changed in this version, one line each. The release notes and update.json are made from the same file.
    internal static string[] Notes
    {
        get { using var r = new StreamReader(typeof(App).Assembly.GetManifestResourceStream("Encore.whatsnew.txt")!); return r.ReadToEnd().Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries); }
    }
    internal bool JustUpdated => S.LastVersion != Version.ToString();

    async Task AfterStart(Task engineStarted)
    {
        Rest(15); await engineStarted; await Task.Delay(2000);
        if (Program.Has("--updated"))
        {
            // Tell the old version, which is still watching, that this one works.
            if (EventWaitHandle.TryOpenExisting(@"Local\Encore.Updated" + Program.Suffix, out var up)) { up.Set(); up.Dispose(); }
            Log.Write($"updated to {Version}"); Say($"Encore was updated to {Version}", 5); await Task.Run(Updates.Finish);
        }
        else if (Program.Has("--update-failed")) Say("The update did not work. Encore put the old version back.", 7, true);
        // Files only older versions need. 1.0.0 kept most of them next to Encore.exe, now they are in the app folder.
        if (Paths.Root != AppContext.BaseDirectory)
            foreach (var f in new[] { @"engine\encore_timer.dll", "D3DCompiler_47_cor3.dll", "PenImc_cor3.dll", "PresentationNative_cor3.dll", "vcruntime140_cor3.dll", "wpfgfx_cor3.dll", "libgcc_s_seh-1.dll", "libstdc++-6.dll", "libvosk.dll", "libwinpthread-1.dll" })
                try { File.Delete(Path.Combine(Paths.Root, f)); } catch { }
    }

    async Task LookForUpdates()
    {
        string told = "";
        await Task.Delay(TestInstance ? 500 : 15_000);
        while (!quitting)
        {
            if (S.CheckUpdates && await Task.Run(Updates.Check) && told != Updates.Found!.Version)
            {
                told = Updates.Found.Version; UpdateFound();
                while (!quitting && Engine.Games.Current != null) await Task.Delay(20_000); // never over a game
                if (!quitting && Updates.Found != null) Balloon($"Encore {told} is ready", "Click to see what is new and install it. Your settings stay.", () => { ShowWindow(); window!.ShowUpdate(); });
            }
            await Task.Delay(Updates.Problem != "" ? TimeSpan.FromMinutes(20) : TimeSpan.FromHours(6));
        }
    }
    internal void UpdateFound() { updateItem.Text = $"Update to {Updates.Found?.Version}"; updateItem.Visible = Updates.Found != null; window?.ShowUpdateButton(); }

    Task? installing; string step = ""; Action<string> tell = _ => { };
    internal bool Installing => installing != null;

    /// There is only ever one update at a time, because two would get in each other's way. Whoever asks again meanwhile joins the running one.
    internal async Task InstallUpdate(Action<string> progress)
    {
        tell = progress; if (installing != null) { progress(step); await installing; return; }
        try { await (installing = Install(t => tell(step = t))); } catch (Exception e) { Log.Write("update: " + e); throw; } finally { installing = null; }
    }

    /// Downloads the update, then hands over to the new version. If that one does not start, the old one comes back.
    async Task Install(Action<string> progress)
    {
        var info = Updates.Found!; List<string> files;
        progress("Checking your files..."); await Task.WhenAny(afterStart); // the previous update may still be tidying up the same folder
        files = await Task.Run(() => Updates.Changed(info)); long size = 0;
        if (files.Count > 0) await Task.Run(() => size = Updates.Download(info, files, p => Ui(() => progress($"Downloading, {p * 100:0} %")), CancellationToken.None));
        Log.Write($"update to {info.Version}: {files.Count} files, {size / 1024} KB downloaded");
        if (Engine.Pending > 0 || Library.Busy) throw new InvalidOperationException("Encore is still saving a clip. Try again when it is done.");
        progress("Restarting Encore..."); await Task.Delay(300);

        bool visible = window != null; string exe = Environment.ProcessPath!;
        var args = Program.Args.Where(a => a is not ("--updated" or "--update-failed" or "--show" or "--background")).Append(visible ? "--show" : "--background").ToList();
        using var updating = new Mutex(true, @"Local\Encore.Updating" + Program.Suffix);
        StopEverything(); showWait?.Unregister(null); bool ok = false;
        try { await Task.Run(() => Updates.Swap(files)); Program.Release(); ok = await Task.Run(() => Updater.Handover(exe, args.Prepend("--updated"), @"Local\Encore.Updated" + Program.Suffix, 60)); }
        catch (Exception e) { Log.Write("update failed: " + e); }
        if (!ok)
        {
            Program.Release(); try { if (Updates.Unfinished) Updates.Undo(); } catch (Exception e) { Log.Write("undo: " + e); }
            updating.Dispose(); Log.Write("went back to " + Version);
            try { System.Diagnostics.Process.Start(exe, args.Prepend("--update-failed")); } catch (Exception e) { Log.Write("restart: " + e); }
        }
        Shutdown();
    }

    /// The last update was interrupted. Put the old files back and start again.
    void Repair()
    {
        Log.Write("an update was interrupted, going back"); quitting = true;
        try { Updates.Undo(); Program.Release(); System.Diagnostics.Process.Start(Environment.ProcessPath!, Program.Args); }
        catch (Exception e)
        {
            Log.Write("undo: " + e);
            MessageBox.Show("An update was interrupted, and Encore could not put its files back. Start Encore again. If that does not help, extract Encore-portable.zip over this folder. Your settings and clips stay.", "Encore");
        }
        Shutdown();
    }

    // ---------------------------------------------------------------- the end

    void StopEverything()
    {
        quitting = true; S.Save(); tray.Visible = false; tray.Dispose(); Keys.Clear(); window?.Close();
        SystemEvents.SessionSwitch -= OnSession; SystemEvents.PowerModeChanged -= OnPower; SystemEvents.DisplaySettingsChanged -= OnDisplays;
        var limit = DateTime.UtcNow.AddSeconds(20); // let a clip that is being written finish
        while (Engine.Pending > 0 && DateTime.UtcNow < limit) Thread.Sleep(50);
        Discord.Dispose(); Engine.Dispose();
    }

    internal void Quit() { if (quitting) return; StopEverything(); Log.Write("quit"); Shutdown(); }

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    static string RunValue => $"\"{Environment.ProcessPath}\" --background";
    internal static bool Autostart
    {
        get { using var k = Registry.CurrentUser.OpenSubKey(RunKey); return k?.GetValue("Encore") != null; }
        set { using var k = Registry.CurrentUser.CreateSubKey(RunKey); if (value) k.SetValue("Encore", RunValue); else k.DeleteValue("Encore", false); }
    }
    static void FixAutostart() { try { if (Autostart) Autostart = true; } catch { } } // the portable folder may have moved
}
