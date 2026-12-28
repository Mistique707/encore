using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using Encore;

// Usage: EncoreTests units|games|memory|ram <clip folder>|voice|say|words|discord|discord-real|update|pause|lost|hiccup|beats <minutes>|damaged|slow|handles|stress|soak|pace|capture [args]
// Standing in for ffmpeg on a slow PC (see "slow" below). The plan has lines like "ddagrab 14000": wait that many ms once, or every
// time with "always" behind it, when the word is in the arguments. Then it runs the real ffmpeg.
if (Environment.GetEnvironmentVariable("ENCORE_SLOW") is { Length: > 0 } script)
{
    var lines = File.ReadAllLines(script).ToList(); int hit = lines.FindIndex(l => args.Any(a => a.Contains(l.Split(' ')[0])));
    if (hit >= 0) { var l = lines[hit].Split(' '); if (l.Length < 3) { lines.RemoveAt(hit); File.WriteAllLines(script, lines); } Thread.Sleep(int.Parse(l[1])); }
    using var real = Ffmpeg.Start(args, false, true, true); _ = real.StandardError.BaseStream.CopyToAsync(Console.OpenStandardError());
    try { real.StandardOutput.BaseStream.CopyTo(Console.OpenStandardOutput()); } catch (IOException) { } real.WaitForExit(); return real.ExitCode;
}

int bad = 0;
void Check(bool ok, string what) { Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {what}"); if (!ok) bad++; }
string mode = args.Length > 0 ? args[0] : "units";

if (mode == "units")
{
    var t = new AudioTrack(1, 2); short[] ones = Enumerable.Repeat((short)1000, 480).ToArray();
    for (int i = 0; i < 300; i++) t.Write(10 + i * 0.01, ones);
    var r = t.Read(12, 1.5); Check(r.Take(47000).All(v => v == 1000) && r.Skip(48100).All(v => v == 0), "audio ring: data in place, silence after the end");
    t.Write(14, ones); r = t.Read(12.5, 1.51); Check(r[(int)(0.7 * 48000)] == 0 && r[(int)(1.505 * 48000)] == 1000, "audio ring: gap filled with silence");
    var d = new AudioTrack(1, 30); double at = 0; for (int i = 0; i < 2000; i++) { d.Write(at, ones); at += 0.01 * 1.0002; }
    var tail = d.Read(at - 0.02, 0.02); Check(tail.Take(700).All(v => v == 1000), "audio ring: 200 ppm clock drift corrected without gaps");
    Check(Recorder.OutputSize(1080, 2560, 1600) == (1728, 1080) && Recorder.OutputSize(1080, 1280, 720) == (1280, 720) && Recorder.OutputSize(1080, 1440, 2560) == (1080, 1920), "output size keeps aspect and never upscales");
    Check(Ffmpeg.Refused(unchecked((int)0xC0E90002))!.Contains("Smart App Control") && Ffmpeg.Refused(unchecked((int)0xC000012F))!.Contains("damaged") && new[] { 0, 1, -1, unchecked((int)0xC0000005) }.All(x => Ffmpeg.Refused(x) == null), "tells blocked and damaged files from other faults");
    Check(ClipWriter.SafeName("CON") == "_CON" && ClipWriter.SafeName("Tom Clancy's: R6®  ") == "Tom Clancy's R6" && ClipWriter.SafeName("??") == "Desktop", "safe file names");
    var s = new Settings { ClipSeconds = 99999, Fps = 1, WakeName = "" }.Clean(); Check(s.ClipSeconds == 600 && s.Fps == 15 && s.WakeName == "Encore", "settings are clamped");
    var c = new Settings { WakeName = "Nova", Codec = Codec.HEVC, ExtraGames = { "a.exe" } }.Copy(); Check(c.WakeName == "Nova" && c.Codec == Codec.HEVC && c.ExtraGames.Count == 1, "settings round-trip");
    // ---- sound goes to disk in pieces, and must be exactly what the ring holds
    var st = new AudioTrack(2, 40); short[] ramp = new short[960]; double wt = 100; int sample = 0;
    for (int i = 0; i < 4500; i++) { for (int k = 0; k < 960; k++) ramp[k] = (short)(sample++ % 30011); st.Write(wt, ramp); wt += 0.01; }
    string wav = Path.Combine(Paths.Temp, "unit.wav"); st.Save(wav, 110.123, 30.456); var bytes = File.ReadAllBytes(wav); var same = st.Read(110.123, 30.456);
    Check(bytes.Length == 44 + same.Length * 2 && BitConverter.ToInt32(bytes, 40) == same.Length * 2 && System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(bytes.AsSpan(44)).SequenceEqual(same), "saved sound equals the buffer, sample for sample");
    st.Save(wav, 90, 5); Check(new FileInfo(wav).Length == 44 + 5 * 48000 * 4 && File.ReadAllBytes(wav).Skip(44).All(v => v == 0), "sound from before the buffer is silence, not garbage"); File.Delete(wav);
    long al0 = GC.GetAllocatedBytesForCurrentThread(); st.Save(wav, 101, 39); Check(GC.GetAllocatedBytesForCurrentThread() - al0 < 1_000_000, "saving a long sound track needs no big arrays"); File.Delete(wav);

    // ---- video buffer: limits
    var vb = new VideoBuffer { KeepSeconds = 1000, MaxRam = 60_000_000 }; Ts ts = new();
    vb.BeginSession("a"); double tt = Clock.Now; long peak = 0;
    for (int i = 0; i < 300; i++) { var g = ts.Gop(tt + i, 1_000_000); vb.Write(g, g.Length); peak = Math.Max(peak, vb.Usage.ramBytes); }
    Check(peak < 62_500_000 && vb.Usage.seconds > 45, $"300 MB of video never uses more than its 60 MB limit (peak {peak / 1e6:F1} MB, {vb.Usage.seconds:F0} s kept)");
    using (var sn = vb.Take(tt + 280.5, tt + 290)!) { var ms = new MemoryStream(); sn.CopyTo(ms); Check(sn.Start <= tt + 280.51 && ms.Length > 9_000_000 && ms.Length % 188 == 0 && ms.GetBuffer()[0] == 0x47, "a clip can be taken from a full buffer"); }
    peak = 0; for (int i = 0; i < 400; i++) { var g = ts.Gop(tt + 300 + i, 1_000_000, key: false); vb.Write(g, g.Length); peak = Math.Max(peak, vb.Usage.ramBytes); }
    Check(peak < 165_000_000, $"an encoder that never sends a keyframe cannot fill the memory (peak {peak / 1e6:F0} MB)");
    vb.Clear(); Check(vb.Usage.ramBytes == 0, "clearing gives everything back");
    var junk = new byte[5_000_000]; new Random(3).NextBytes(junk); vb.BeginSession("b"); vb.Write(junk, junk.Length); var ok1 = ts.Gop(tt + 900, 400_000); vb.Write(ok1, ok1.Length); vb.Write(ok1, ok1.Length); Check(vb.Usage.ramBytes < 30_000_000, "garbage from a crashed encoder does no harm"); vb.Clear();

    // ---- video buffer on disk. Every chunk starts with its own copy of the table packets, so compare the video packets only.
    static byte[] Video(byte[] b) { var o = new MemoryStream(); for (int i = 0; i < b.Length; i += 188) if (((b[i + 1] & 0x1f) << 8 | b[i + 2]) == 0x100) o.Write(b, i, 188); return o.ToArray(); }
    vb.ToDisk = true; vb.MaxRam = 2_000_000_000; vb.KeepSeconds = 60; vb.BeginSession("c"); var all = new MemoryStream();
    for (int i = 0; i < 40; i++) { var g = ts.Gop(tt + 1000 + i, 1_000_000); vb.Write(g, g.Length); if (i is >= 10 and <= 20) all.Write(g); Thread.Sleep(15); }
    for (int i = 0; i < 100 && vb.Usage.ramBytes > 3_000_000; i++) Thread.Sleep(50);
    Check(vb.Usage.ramBytes < 3_000_000 && Directory.GetFiles(Paths.Temp, "*.ts").Length >= 38, $"disk buffer keeps only the newest second in memory ({vb.Usage.ramBytes / 1e6:F1} MB)");
    using (var sn = vb.Take(tt + 1010.2, tt + 1020.5)!) { var ms = new MemoryStream(); sn.CopyTo(ms); Check(Video(ms.ToArray()).AsSpan().SequenceEqual(Video(all.ToArray())), "a clip from disk is byte for byte the video that came in"); }
    var held = vb.Take(tt + 1000, tt + 1040)!; vb.Clear(); Check(Directory.GetFiles(Paths.Temp, "*.ts").Length > 0, "files of a clip that is being saved survive"); held.Dispose(); Check(Directory.GetFiles(Paths.Temp, "*.ts").Length == 0 && vb.Usage.ramBytes == 0, "disk buffer cleans up after itself");
    Check(VideoBuffer.RamLimit is >= 500_000_000 and <= 2_000_000_000, $"memory limit on this PC: {VideoBuffer.RamLimit / 1e6:F0} MB");
    Check(!Recorder.UsesDisk(new Settings(), 20_000_000) && Recorder.UsesDisk(new Settings { ClipSeconds = 600, Storage = BufferStorage.Memory }, 60_000_000) && Recorder.UsesDisk(new Settings { Storage = BufferStorage.Disk }, 1), "long, high-bitrate clips go to disk even if set to memory");

    // ---- the beat that paces a recording
    {
        var b = new Beat(120); string l = System.Text.Encoding.ASCII.GetString(b.Line(7)); Check(l.Length == 256 && l.TrimEnd('\n') == $"15 {b.First + 7} 1/120", "beat: line for ffmpeg");
        // A recording that keeps up: every beat is on time, and nothing is left out.
        var came = new List<double>(); using var stop = new CancellationTokenSource(); var th = new Thread(() => b.Run(new Sink(_ => came.Add(Clock.Now)), stop.Token)); th.Start(); Thread.Sleep(2000); stop.Cancel(); th.Join();
        var off = came.Select((x, n) => (x - b.Label((b.First + n) / 120.0)) * 1000).Order().ToArray(); Check(came.Count is > 230 and < 245 && b.Skipped == 0 && off[0] > -0.01 && off[off.Length / 2] < 1.5, $"beat: {came.Count} in 2 s at 120 fps, {b.Skipped} left out, late by {off[off.Length / 2]:F2} ms (median), {off[(int)(off.Length * .99)]:F2} ms (99 %)");
        // One that needs 1.5 s to start, can only do 40 of 60 frames a second, and hands them out 5 frames later. Every frame has to carry the time at which its beat was read.
        var slow = new Beat(60); var err = new List<double>(); var inside = new Queue<(long i, double read)>(); using var stop2 = new CancellationTokenSource();
        using var pipe = HiccupTest.Reader(i => { if (i == 0) Thread.Sleep(1500); inside.Enqueue((i, Clock.Now)); Thread.Sleep(25); if (inside.Count > 5) { var o = inside.Dequeue(); double e = o.read - slow.Label((slow.First + o.i) / 60.0); if (o.i > 0) lock (err) err.Add(e); } });
        var th2 = new Thread(() => slow.Run(pipe, stop2.Token)); th2.Start(); Thread.Sleep(6000); stop2.Cancel(); th2.Join();
        lock (err) Check(slow.Skipped > 60 && err.Max() < 0.025 && err.Min() > -0.005 && err.Count > 120, $"beat: a PC that is too slow leaves out {slow.Skipped} frames and does {err.Count}, and every label is right to {Math.Max(err.Max(), -err.Min()) * 1000:F0} ms");
    }
    {
        var b2 = new VideoBuffer { KeepSeconds = 100 }; var ts2 = new Ts(); double t0 = Math.Ceiling(Clock.Now) + 20; b2.BeginSession("x", x => x < t0 + 1.5 ? x : x + 0.25); var src = new MemoryStream();
        for (int i = 0; i < 4; i++) { var g = ts2.Gop(t0 + i, 100_000); src.Write(g); b2.Write(g, g.Length); }
        using var sn = b2.Take(t0, t0 + 10)!; var o = new MemoryStream(); sn.CopyTo(o); byte[] A = Video(src.ToArray()), B = Video(o.ToArray());
        double[] Times(byte[] v) => Enumerable.Range(0, v.Length / 188).Where(i => (v[i * 188 + 1] & 0x40) != 0).Select(i => { int q = i * 188 + 15; return ((long)(v[q] >> 1 & 7) << 30 | (long)v[q + 1] << 22 | (long)(v[q + 2] >> 1) << 15 | (long)v[q + 3] << 7 | (long)v[q + 4] >> 1) / 90000.0 - t0; }).ToArray();
        int differ = Enumerable.Range(0, A.Length).Count(i => A[i] != B[i]); var tm = Times(B); Check(A.Length == B.Length && differ is > 0 and <= 10 && tm.Zip(new[] { 0, 1, 2.25, 3.25 }).All(x => Math.Abs(x.First - x.Second) < 1e-4) && Math.Abs(b2.LastPts - t0 - 3.25) < 1e-4, $"video buffer: corrected times ({string.Join(", ", tm.Select(x => x.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)))} s) and nothing else changed"); b2.Clear();
    }

    // ---- separate folders and sections per game
    {
        string root = Path.Combine(Paths.Temp, "lib"); if (Directory.Exists(root)) Directory.Delete(root, true); var one = new Settings { ClipFolder = root, SeparateByGame = false }; var per = new Settings { ClipFolder = root };
        Check(per.SeparateByGame && ClipWriter.Dir(per, "Tom Clancy's: R6®") == Path.Combine(root, "Tom Clancy's R6") && ClipWriter.Dir(one, "VALORANT") == root, "a folder per game, or one folder for all");
        void F(string p, int minutesAgo) { p = Path.Combine(root, p); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, "x"); File.SetLastWriteTime(p, DateTime.Now.AddMinutes(-minutesAgo)); }
        F(@"VALORANT\VALORANT 2026-12-24 19-14-54.mp4", 50); F(@"VALORANT\my ace.mp4", 40); F("VALORANT 2026-12-24 20-00-00.mp4", 5); F("Hollow Knight 2 2026-12-24 20-01-00 trim.mp4", 4); F(@"Desktop\Desktop 2026-12-24 20-02-00 (2).mp4", 3); F("2026-12-24 20-03-00.mp4", 2); F("holiday.mp4", 1);
        var got = Library.Scan(root); var by = Library.ByGame(got); Check(string.Join(" | ", by.Select(g => $"{g.game}: {g.clips.Count}")) == "Hollow Knight 2: 1 | VALORANT: 3 | Desktop: 1 | Other: 2", "clips find their game with and without folders: " + string.Join(" | ", by.Select(g => $"{g.game}: {g.clips.Count}")));
        string T(string n, bool under) => Library.Title(got.Single(c => c.Name == n), "today 20:00", under);
        Check(T("VALORANT 2026-12-24 20-00-00", true) == "today 20:00" && T("VALORANT 2026-12-24 20-00-00", false) == "VALORANT" && T("my ace", true) == "my ace" && T("my ace", false) == "my ace" && T("Hollow Knight 2 2026-12-24 20-01-00 trim", true) == "today 20:00 (trim)" && T("Desktop 2026-12-24 20-02-00 (2)", false) == "Desktop (2)" && T("holiday", true) == "holiday", "names on the cards");
        Check(Library.Own(got.Single(c => c.Name == "VALORANT 2026-12-24 19-14-54")) && got.Where(c => c.Name is "my ace" or "holiday" or "2026-12-24 20-03-00" or "VALORANT 2026-12-24 20-00-00").All(c => !Library.Own(c)), "the storage limit only ever touches clips Encore made"); Directory.Delete(root, true);
    }

    // ---- settings from version 1.0.0
    string sf = Path.Combine(Paths.Data, "settings.json"); File.WriteAllText(sf, "{ \"WakeName\": \"Nova\", \"Fps\": 30, \"DiscordAppId\": \"123\", \"Favorites\": [\"a.mp4\"], \"SomethingNewer\": 5 }"); var u = Settings.Load();
    Check(!u.IsNew && u.WakeName == "Nova" && u.Fps == 30 && u.Favorites.Count == 1 && u.VoiceSwitch && Settings.First(u.StopCommand) == "stop clipping" && u.Phrases().Count == 7 && u.CheckUpdates && u.LastVersion == "", "settings of version 1.0.0 are kept, new ones get defaults");
    File.WriteAllText(sf, "{ broken"); u = Settings.Load(); Check(u.WakeName == "Encore" && File.Exists(sf + ".bad"), "damaged settings fall back to defaults and are kept as .bad"); File.Delete(sf); File.Delete(sf + ".bad"); Check(Settings.Load().IsNew, "no settings file means a first start");

    // ---- log
    long before = File.Exists(Log.FilePath) ? File.ReadAllLines(Log.FilePath).Length : 0; for (int i = 0; i < 5000; i++) Log.Write("unit test: same fault"); Log.Write("unit test: other"); Check(File.ReadAllLines(Log.FilePath).Length - before == 5, "a fault that repeats 5000 times makes 4 log lines");

    // ---- what Discord gets
    var since = new DateTime(2026, 1, 1); GameInfo G(string n, bool sure) => new(n, "x.exe", 1, IntPtr.Zero, sure, since);
    Check(Presence.For(G("VALORANT", true), true, since) == new Presence("Clipping VALORANT", "Better than Medal", since) && Presence.For(G("GTA VI", true), true, since).Line1 == "Clipping GTA VI", "Discord: Clipping VALORANT, Better than Medal");
    Check(new[] { Presence.For(null, true, since), Presence.For(G("My private document", false), true, since), Presence.For(G("VALORANT", true), false, since) }.All(x => x == new Presence("Better than Medal", null, since)), "Discord: no name for other programs, or while clipping is off");

    // ---- microphones that only pretend to be one
    Check(new[] { "Microphone (Steam Streaming Microphone)", "Microphone (Oculus Virtual Audio Device)" }.All(AudioSource.IsStreamingStandIn) && !new[] { "Headset Microphone (Razer BlackShark V2 HS USB)", "Microphone Array (Realtek(R) Audio)", "Microphone (NVIDIA Broadcast)", "CABLE Output (VB-Audio Virtual Cable)", "Microphone (Voicemod Virtual Audio Device (WDM))" }.Any(AudioSource.IsStreamingStandIn), "streaming stand-ins are never used as a microphone, real and voice-changer ones are");
    // Games from no store are recognised by the files next to them. Ordinary programs must not be.
    string box = Path.Combine(Paths.Temp, "box");
    string Put(string exe, params string[] beside) { var p = Path.Combine(box, exe); foreach (var f in beside.Select(b => Path.Combine(Path.GetDirectoryName(p)!, b)).Append(p)) { Directory.CreateDirectory(Path.GetDirectoryName(f)!); File.WriteAllText(f, ""); } return p; }
    var games = new[] { Put(@"VODKA\vodka.exe", "SDL3.dll", @"D3D12\D3D12Core.dll"), Put(@"One\Cool Game.exe", "UnityPlayer.dll"), Put(@"Two\Two\Binaries\Win64\Two-Win64-Shipping.exe"), Put(@"Three\three.exe", "three.pck"), Put(@"Four\four.exe", "bink2w64.dll"), Put(@"Five\five.exe", "data.win"), Put(@"Six\six.exe", @"six_Data\level0") };
    var others = new[] { Put(@"Player\player.exe", "libvlc.dll", "avcodec-62.dll", "swscale-9.dll"), Put(@"Chat\chat.exe", "ffmpeg.dll", "d3dcompiler_47.dll", "vk_swiftshader.dll", "libGLESv2.dll", "resources.pak"), Put(@"Office\office.exe", "mso.dll", "msvcp140.dll", "concrt140.dll") };
    Check(games.All(GameDetector.HasGameFiles), "games from no store: " + string.Join(", ", games.Select(GameDetector.NiceName))); Check(!others.Any(GameDetector.HasGameFiles), "players, chat and office programs are not games");
    Check(GameDetector.NiceName(games[0]) == "VODKA" && GameDetector.NiceName(games[2]) == "Two" && GameDetector.NiceName(Put(@"stuff\balatro.exe")) == "Balatro" && GameDetector.NiceName(Put(@"Games\hue\start.exe")) == "Hue" && GameDetector.NiceName(games[1]) == "Cool Game", "names without any label"); Directory.Delete(box, true);
    foreach (var m in AudioSource.List(false)) Console.WriteLine($"      microphone: {m.Name}{(AudioSource.IsStreamingStandIn(m.Name) ? "  (left alone)" : "")}");

    // ---- memory. 100 MB of buffer in blocks as big as the real ones, and 60 MB of something else that is no longer needed
    var blocks = Enumerable.Range(0, 400).Select(_ => { var b = new byte[VideoBuffer.BlockSize]; for (int i = 0; i < b.Length; i += 2048) b[i] = 1; return b; }).ToList(); IntPtr rest = System.Runtime.InteropServices.Marshal.AllocHGlobal(60 << 20);
    for (int i = 0; i < 60 << 20; i += 2048) System.Runtime.InteropServices.Marshal.WriteByte(rest, i, 1); using var self = Process.GetCurrentProcess(); GC.Collect(2, GCCollectionMode.Aggressive, true, true); long inRam = Ram.InUse(self.Handle); Ram.Release(); long left = Ram.InUse(self.Handle), net = GC.GetTotalMemory(false) >> 20;
    Check(inRam - left >= 55 && left >= net - 5 && left < net + 25, $"memory: what is not needed goes back to Windows, the last moments stay ({inRam} -> {left} MB, {net} of it .NET's)"); GC.KeepAlive(blocks); blocks.Clear(); System.Runtime.InteropServices.Marshal.FreeHGlobal(rest);

    // ---- a game changes the resolution, and with it the scaling of a screen that an Encore window is on
    bool front = false, early = true; int wide = 0; var ui = new Thread(() =>
    {
        var w = new System.Windows.Window { ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, Left = -8000, Top = 0, Width = 400, Height = 300 };
        w.SourceInitialized += (_, _) => StayBack.Attach(w); w.Activated += (_, _) => front = true; w.Show();
        var h = new System.Windows.Interop.WindowInteropHelper(w).Handle; wide = Screens.Rescale(h, 192, 800, 600); early = front; w.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background); Screens.SetActiveWindow(h); w.Close();
    });
    ui.SetApartmentState(ApartmentState.STA); ui.Start(); ui.Join(); Check(!early && front && wide == 800, $"windows: a new scaling resizes them ({wide} wide), but does not bring them to the front. Opening them still does");

    // ---- words of the speech model
    var unknown = VoiceListener.UnknownWords("hey encore clip that zqxvyk"); Check(unknown is ["zqxvyk"] && VoiceListener.UnknownWords("hey nova stop clipping start recording save this moment") is [], $"voice: knows its words, and says so when it does not ({string.Join(", ", unknown)})");

    // ---- update file
    string Man(string path, string ver = "1.2.3", string sha = "") => $"{{\"version\":\"{ver}\",\"notes\":[\"x\"],\"zipSize\":10,\"files\":{{\"{path}\":{{\"size\":1,\"sha256\":\"{(sha == "" ? new string('a', 64) : sha)}\"}}}}}}";
    bool Good(string j) { try { Updater.Read(System.Text.Encoding.UTF8.GetBytes(j)); return true; } catch (Exception e) when (e is InvalidDataException or System.Text.Json.JsonException) { return false; } }
    Check(new[] { "Encore.exe", "app/Encore.dll", "app/System.Private.CoreLib.dll", "engine/avcodec-62.dll", "voice/graph/phones/word_boundary.int", "app/libstdc++-6.dll" }.All(x => Good(Man(x))), "update file: normal paths are fine");
    var evil = new[] { "../x.dll", "app/../../x", "/x", "C:/x", "C:x", "a\\\\b", "data/settings.json", "Data/x", "data", "", ".hidden", "app//x", "app/x\\n", "x:stream", "app/x?" }.Where(x => Good(Man(x))).ToList(); Check(evil.Count == 0, "update file: paths outside the folder or into data are refused " + string.Join(" ", evil));
    Check(!Good(Man("a", "abc")) && !Good(Man("a", "1.2.3", "12")) && !Good("{}") && !Good("<html>") && !Good("null") && !Good("[]"), "update file: damaged ones are refused");
    foreach (var x in Displays.List()) Console.WriteLine($"      {x.Adapter}/{x.Output} {x.Label} on {x.Gpu}");
    Check(Displays.List().Count(x => x.Primary) == 1, "displays found");
}
else if (mode == "games")
{
    // The names Encore would show for every program Windows has recognised as a game on this PC.
    using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"System\GameConfigStore\Children")!;
    foreach (var p in k.GetSubKeyNames().Select(n => { using var c = k.OpenSubKey(n); return c?.GetValue("MatchedExeFullPath") as string ?? ""; }).Where(x => x != "").Distinct().Order())
        Console.WriteLine($"{(File.Exists(p) ? " " : "-")} {GameDetector.NiceName(p),-42} {p}");
}
else if (mode == "now")
{
    // Which game does Encore see on this PC at this moment?
    var g = new GameDetector(); for (int i = 0; i < 20; i++) { if (g.Poll(new Settings())) Console.WriteLine($"{DateTime.Now:HH:mm:ss} {(g.Current is { } c ? $"{c.Name}  ({(c.Sure ? "a game, shown on Discord" : "some full-screen program, not shown")})  {c.Exe}" : "no game")}"); Thread.Sleep(500); }
}
else if (mode == "memory")
{
    var me = Process.GetCurrentProcess(); long Mb() { me.Refresh(); return me.PrivateMemorySize64 / 1_000_000; }
    var says = new[] { (VoiceCommand.Clip, "clip that"), (VoiceCommand.Stop, "stop clipping"), (VoiceCommand.Start, "start clipping") };
    Console.WriteLine($"start {Mb()} MB"); double t0 = Clock.Now; var v = new VoiceListener("Encore", says, Sensitivity.Balanced); while (!v.Ready && v.Error == "") Thread.Sleep(10); long loaded = Mb(); Check(loaded < 650, $"voice model loaded in {Clock.Now - t0:F2} s, {loaded} MB");
    var rng = new Random(1); var b = new short[4800]; for (int k = 0; k < 2; k++) { for (int i = 0; i < 600; i++) { for (int j = 0; j < b.Length; j++) b[j] = (short)rng.Next(-6000, 6000); v.Feed(b); Thread.Sleep(9); } Console.WriteLine($"after {(k + 1) * 60}s of constant noise {Mb()} MB, managed {GC.GetTotalMemory(false) / 1_000_000} MB"); }
    v.Dispose(); Console.WriteLine($"voice disposed {Mb()} MB");
}
else if (mode == "ram")
{
    // Handing memory back while recording must not cost a picture. args: clip folder, "all" = everything at once instead of piece by piece, "game" = keep all processors busy, "say=<wav>" = a spoken clip command
    var s = new Settings { ClipSeconds = 20, Fps = 60, ClipFolder = Path.GetFullPath(args[1]) }; foreach (var a in args.Skip(2).Where(a => a.StartsWith("Display="))) s.Display = a[8..];
    using var e = new Engine(s); e.Start(); for (int i = 0; i < 600 && !(e.Recorder.State == RecState.Running && e.Voice?.Ready == true); i++) Thread.Sleep(50); Thread.Sleep(5000);
    var hidden = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance; var beat = (Beat)typeof(Recorder).GetField("beat", hidden)!.GetValue(e.Recorder)!; var ff = (Process)typeof(Recorder).GetField("proc", hidden)!.GetValue(e.Recorder)!;
    using var stop = new CancellationTokenSource(); if (args.Contains("game")) for (int i = 0; i < Environment.ProcessorCount; i++) new Thread(() => { double x = 1; while (!stop.IsCancellationRequested) x = Math.Sqrt(x + 1); }) { IsBackground = true, Priority = ThreadPriority.BelowNormal }.Start();
    var own = Process.GetCurrentProcess(); double slowest = 0; beat.Report();
    for (int k = 0; k < 8; k++)
    {
        var p = k % 2 == 0 ? own : ff; long before = Ram.InUse(p.Handle); double t = Clock.Now; if (p == ff || args.Contains("all")) Ram.Release(p.Handle); else Ram.Release();
        double took = Clock.Now - t; Thread.Sleep(400); string said = beat.Report(); Thread.Sleep(1600); beat.Report(); slowest = Math.Max(slowest, double.Parse(said.Split("worst ")[1].Split(')')[0]));
        Console.WriteLine($"      {(p == own ? "Encore  " : "recorder")} {before,4} -> {Ram.InUse(p.Handle),3} MB after 2 s, took {took * 1000:F0} ms: {said}");
    }
    stop.Cancel(); Check(slowest < 34, $"handing memory back never holds a picture up for more than {slowest:F0} ms");
    // Everything has to come back first, but nobody may notice that.
    string clip = ""; void All() { Ram.Release(); Ram.Release(ff.Handle); Thread.Sleep(300); }
    double Save() { var done = new TaskCompletionSource<string>(); void Ok(ClipSaved c) => done.TrySetResult(c.Path); e.Saved += Ok; double t = Clock.Now; e.Trigger(t); bool ok = done.Task.Wait(20000); e.Saved -= Ok; if (!ok) return 99; clip = done.Task.Result; return Clock.Now - t; }
    double usual = Save(); Thread.Sleep(500); usual = Math.Min(usual, Save()); All(); double first = Save(); Check(first < usual + 0.5, $"a clip takes {usual * 1000:F0} ms to save, the first one after that {first * 1000:F0} ms"); Console.WriteLine("clip " + clip);
    if (args.FirstOrDefault(a => a.StartsWith("say=")) is { } wav)
    {
        ((AudioSource)typeof(Engine).GetField("mic", hidden)!.GetValue(e)!).Dispose(); double heard = 0; e.Voice!.Triggered += (_, _) => heard = Clock.Now;
        var b = File.ReadAllBytes(wav[4..])[44..]; int m = b.Length / 2; var up = new short[(m + 24000) * 3]; var rng = new Random(1); for (int i = 0; i < up.Length; i++) { int j = i / 3 - 8000; up[i] = (short)Math.Clamp((j >= 0 && j < m ? BitConverter.ToInt16(b, j * 2) : 0) + rng.Next(-12, 13), -32768, 32767); }
        double Say() { heard = 0; double t = Clock.Now; for (int i = 0; i < up.Length; i += 4800) { e.Voice!.Feed(up.AsSpan(i, Math.Min(4800, up.Length - i))); double wait = t + (i + 4800) / 48000.0 - Clock.Now; if (wait > 0) Thread.Sleep((int)(wait * 1000)); } Thread.Sleep(800); return heard == 0 ? 99 : heard - t; }
        double then = Say(); Thread.Sleep(2500); All(); double now = Say(); Check(now < then + 0.3, $"\"clip that\" is understood after {then:F2} s of speech, the first time after that {now:F2} s"); Thread.Sleep(3000);
    }
    Console.WriteLine($"      in use at the end: Encore {Ram.InUse(own.Handle)} MB, recorder {Ram.InUse(ff.Handle)} MB\n      {e.Health()}");
}
else if (mode == "again")
{
    // What stays behind when voice control or a sound device starts over: a changed setting or an unplugged headset does that.
    var me = Process.GetCurrentProcess(); string Use() { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); me.Refresh(); return $"{me.PrivateMemorySize64 / 1_000_000} MB, {me.HandleCount} handles, {me.Threads.Count} threads"; }
    var says = new[] { (VoiceCommand.Clip, "clip that"), (VoiceCommand.Stop, "stop clipping"), (VoiceCommand.Start, "start clipping") }; var rng = new Random(1); var b = new short[4800]; Console.WriteLine("start: " + Use());
    for (int k = 0; k < 6; k++)
    {
        var v = new VoiceListener("Encore", says, k % 2 == 0 ? Sensitivity.Balanced : Sensitivity.Relaxed); while (!v.Ready && v.Error == "") Thread.Sleep(10);
        for (int i = 0; i < 80; i++) { for (int j = 0; j < b.Length; j++) b[j] = (short)rng.Next(-6000, 6000); v.Feed(b); Thread.Sleep(20); }
        string on = Use(); v.Dispose(); Thread.Sleep(300); Console.WriteLine($"voice {k + 1}: on {on}; off {Use()}");
    }
    for (int k = 0; k < 6; k++) { using (var a1 = new AudioSource(false, "", 1, (_, _) => { })) using (var a2 = new AudioSource(true, "", 2, (_, _) => { })) Thread.Sleep(900); Thread.Sleep(200); Console.WriteLine($"microphone and speakers {k + 1}: {Use()}"); }
}
else if (mode == "discord")
{
    // A stand-in for the Discord app that checks what Encore sends.
    var got = new List<string>(); string mine = "enc-test-" + Environment.ProcessId + "-";
    async Task Server(int rounds)
    {
        using var srv = new System.IO.Pipes.NamedPipeServerStream(mine + "0", System.IO.Pipes.PipeDirection.InOut, 1, System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous); await srv.WaitForConnectionAsync();
        async Task<(int, string)> Rx() { var h = new byte[8]; await srv.ReadExactlyAsync(h); var b = new byte[BitConverter.ToInt32(h, 4)]; await srv.ReadExactlyAsync(b); return (BitConverter.ToInt32(h), System.Text.Encoding.UTF8.GetString(b)); }
        async Task Tx(int op, string j) { var b = System.Text.Encoding.UTF8.GetBytes(j); await srv.WriteAsync(BitConverter.GetBytes(op).Concat(BitConverter.GetBytes(b.Length)).Concat(b).ToArray()); }
        got.Add((await Rx()).ToString()); await Tx(1, "{\"cmd\":\"DISPATCH\",\"evt\":\"READY\"}");
        for (int i = 0; i < rounds; i++) { var m = await Rx(); got.Add(m.ToString()); await Tx(3, "ping"); var pong = await Rx(); got.Add(pong.ToString()); await Tx(1, "{\"cmd\":\"SET_ACTIVITY\",\"evt\":null}"); }
    }
    var t0 = DateTime.Now; Presence? show = Presence.For(null, true, t0); var sv = Server(2);
    using (var d = new DiscordPresence(() => show, mine))
    {
        await Task.Delay(3000); show = Presence.For(new("VALORANT \"é\"", "x", 1, IntPtr.Zero, true, t0), true, t0); await sv.WaitAsync(TimeSpan.FromSeconds(12)); foreach (var g in got) Console.WriteLine("      " + g);
        Check(got[0].Contains("\"client_id\":\"1585608525202198562\"") && got[1].Contains("SET_ACTIVITY") && got[1].Contains("\"details\":\"Better than Medal\"") && !got[1].Contains("\"state\"") && got[2].Contains("(4, ping)"), "handshake, plain activity, ping");
        Check(got[3].Contains("\"details\":\"Clipping VALORANT \\\"é\\\"\"") && got[3].Contains("\"state\":\"Better than Medal\"") && got[3].Contains("\"status_display_type\":2") && got[3].Contains("large_image"), "game activity");
        Check(!string.Concat(got).Contains("uffer") && !string.Concat(got).Contains(" clips"), "no buffer text, no clip count");
        var again = Server(1); int n = got.Count; await again.WaitAsync(TimeSpan.FromSeconds(100)); Check(got.Count > n + 1, "reconnects after Discord restarts");
        show = null; await Task.Delay(1500); Check(d.Status == "", "turning it off disconnects");
    }
}
else if (mode == "discord-real")
{
    // Shows the honest idle text on the real Discord app for a moment and prints Discord's own answer.
    var t0 = DateTime.Now; string reply = ""; using var d = new DiscordPresence(() => Presence.For(null, false, t0)) { Replied = r => reply = r };
    for (int i = 0; i < 100 && reply == "" && d.Status is "" or "Connected"; i++) await Task.Delay(100);
    Console.WriteLine("      " + d.Status + "  " + reply); Check(reply.Contains("Better than Medal") && !reply.Contains("ERROR"), "the real Discord app accepts it"); await Task.Delay(1000);
}
else if (mode == "voice")
{
    // Feeds real 48 kHz audio through the same gate, filter and recogniser the app uses.
    // args: wavdir, "stop phrases|start phrases" ("-" = the built-in ones), letters of those phrases in the file names, gain, sensitivity
    var pair = args.Length > 2 && args[2].Contains('|') ? args[2].Split('|') : new[] { Settings.DefaultStop, Settings.DefaultStart }; string letters = args.Length > 3 ? args[3] : "ABF";
    double gain = args.Length > 4 ? double.Parse(args[4], System.Globalization.CultureInfo.InvariantCulture) : 1; var sens = args.Length > 5 ? Enum.Parse<Sensitivity>(args[5]) : Sensitivity.Balanced;
    var says = new Settings { StopCommand = pair[0], StartCommand = pair[1] }.Phrases(); var only = args.Length > 6 ? args[6].Split(',') : new[] { "" };
    string? Want(string f) => f.StartsWith("clip") || f[0] == 'p' ? "Clip" : letters.Contains(f[0]) && f.Contains("-stop") ? "Stop" : letters.Contains(f[0]) && f.Contains("-start") ? "Start" : f.StartsWith("neg") || f[0] == 'n' ? "" : null; // null = a phrase of another pair
    var res = new System.Collections.Concurrent.ConcurrentBag<(string file, string? want, string got)>();
    Parallel.ForEach(Directory.GetFiles(args[1], "*.wav").Where(f => only.Any(o => Path.GetFileName(f).StartsWith(o))), new ParallelOptions { MaxDegreeOfParallelism = 12 }, f =>
    {
        var heard = new List<string>();
        using var v = new VoiceListener("Encore", says, sens); v.Triggered += (c, _) => { lock (heard) heard.Add(c.ToString()); };
        while (!v.Ready && v.Error == "") Thread.Sleep(5);
        if (v.Error != "") throw new Exception(v.Error);
        var b = File.ReadAllBytes(f)[44..]; int m = b.Length / 2; var up = new short[(m + 24000) * 3]; var rng = new Random(f.Length);
        for (int i = 0; i < up.Length; i++) { double x = i / 3.0 - 8000; int k = (int)Math.Floor(x); double val = k >= 0 && k + 1 < m ? BitConverter.ToInt16(b, k * 2) * (1 - x + k) + BitConverter.ToInt16(b, k * 2 + 2) * (x - k) : 0; up[i] = (short)Math.Clamp(val * gain + rng.Next(-12, 13), -32768, 32767); }
        // 4x real time keeps the queue from overflowing while staying quick.
        for (int i = 0; i < up.Length; i += 4800) { v.Feed(up.AsSpan(i, Math.Min(4800, up.Length - i))); Thread.Sleep(25); }
        Thread.Sleep(400); var name = Path.GetFileNameWithoutExtension(f); res.Add((name, Want(name), string.Join("+", heard)));
    });
    foreach (var g in res.Where(r => r.want is not (null or "")).GroupBy(r => r.want!).OrderBy(g => g.Key)) Console.WriteLine($"{g.Key,-6} heard {g.Count(r => r.got == r.want)}/{g.Count()}   {string.Join(" ", g.Where(r => r.got != r.want).Select(r => $"{r.file}={(r.got == "" ? "nothing" : r.got)}").Order().Take(9))}");
    var neg = res.Where(r => r.want == "").ToList(); Console.WriteLine($"other speech: {neg.Count(r => r.got != "")}/{neg.Count} false   {string.Join(" ", neg.Where(r => r.got != "").Select(r => $"{r.file}={r.got}"))}");
    var oth = res.Where(r => r.want == null).ToList(); if (oth.Count > 0) Console.WriteLine($"phrases Encore does not listen for: {oth.Count(r => r.got != "")}/{oth.Count} taken for one   {string.Join(" ", oth.Where(r => r.got != "").GroupBy(r => r.file.Split('_')[0] + "=" + r.got).Select(g => $"{g.Key} x{g.Count()}"))}");
}
else if (mode == "say")
{
    // Recorded speech in place of the microphone, through the whole engine. args: clip folder, "clip" wav, "stop" wav, "start" wav
    var s = new Settings { ClipSeconds = 5, MicAudio = false, ClipFolder = Path.GetFullPath(args[1]) }; using var e = new Engine(s); string did = "";
    e.SwitchAsked += on => { did += on ? "on " : "off "; s = s.Copy(); s.BufferOn = on; e.Apply(s); }; e.Saved += c => did += "saved "; e.Failed += m => did += m; // the app does the same
    e.Start(); for (int i = 0; i < 1500 && !(e.Voice?.Ready == true && e.Recorder.Buffer.Usage.seconds > 5); i++) Thread.Sleep(20);
    ((AudioSource)typeof(Engine).GetField("mic", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(e)!).Dispose();
    void Say(string wav, string expect, bool running)
    {
        did = ""; var b = File.ReadAllBytes(wav)[44..]; int m = b.Length / 2; var up = new short[(m + 24000) * 3]; var rng = new Random(1);
        for (int i = 0; i < up.Length; i++) { int k = i / 3 - 8000; up[i] = (short)Math.Clamp((k >= 0 && k < m ? BitConverter.ToInt16(b, k * 2) : 0) + rng.Next(-12, 13), -32768, 32767); }
        for (int i = 0; i < up.Length; i += 4800) { e.Voice!.Feed(up.AsSpan(i, Math.Min(4800, up.Length - i))); Thread.Sleep(100); }
        Thread.Sleep(1200); Check(did.Trim().StartsWith(expect) && e.Buffering == running, $"{Path.GetFileName(wav),-34} -> {did.Trim()}, capture {(e.Buffering ? "running" : "stopped")}");
    }
    Say(args[2], "saved", true); Say(args[3], "off", false); Say(args[2], "Clipping is off. Say", false); Say(args[4], "on", true); Say(args[4], "on", true); Thread.Sleep(3000); Say(args[2], "saved", true);
}
else if (mode == "words")
{
    // Raw recogniser output for 16 kHz files, to see why a phrase was missed.
    Vosk.Vosk.SetLogLevel(-1); Directory.SetCurrentDirectory(Paths.Root); var model = new Vosk.Model("voice"); var li = new VoiceListener("Encore", new Settings().Phrases(), Sensitivity.Balanced);
    var gram = (string)typeof(VoiceListener).GetMethod("Grammar", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(li, null)!;
    foreach (var f in args.Skip(1))
    {
        using var rec = new Vosk.VoskRecognizer(model, 16000, gram); rec.SetWords(true); var b = File.ReadAllBytes(f)[44..]; Console.WriteLine(Path.GetFileName(f)); string lastP = "";
        for (int i = 0; i + 3200 <= b.Length; i += 3200)
        {
            var part = b[i..(i + 3200)]; bool end = rec.AcceptWaveform(part, 3200); string s = end ? "END " + string.Join(" ", System.Text.RegularExpressions.Regex.Matches(rec.Result(), "\"conf\" : ([0-9.]+)[^}]*\"word\" : \"([^\"]+)\"").Select(m => m.Groups[2].Value + ":" + m.Groups[1].Value)) : rec.PartialResult().Replace("\n", "");
            if (s != lastP) Console.WriteLine($"  {i / 32000.0:F1}s {s}"); lastP = s;
        }
        Console.WriteLine("  final " + string.Join(" ", System.Text.RegularExpressions.Regex.Matches(rec.FinalResult(), "\"conf\" : ([0-9.]+)[^}]*\"word\" : \"([^\"]+)\"").Select(m => m.Groups[2].Value + ":" + m.Groups[1].Value)));
    }
}
else if (mode == "update") await UpdateTests.Run(Check, args);
else if (mode == "lost") LostTest.Run(Check, args.Length > 1 ? args[1] : "");
else if (mode == "hiccup") HiccupTest.Run(Check);
else if (mode == "beats") HiccupTest.Compare(double.Parse(args[1]), args.Length > 2 ? int.Parse(args[2]) : 16);
else if (mode == "freeze") HiccupTest.Freeze(int.Parse(args[1]), int.Parse(args[2]));
else if (mode == "soak")
{
    // Where does the memory go over time? args: minutes, then "novoice", "nocapture" to leave parts out
    var s = new Settings { Voice = !args.Contains("novoice"), MicAudio = !args.Contains("nomic"), PcAudio = !args.Contains("nopc"), BufferOn = !args.Contains("nocapture") }; using var e = new Engine(s); e.Start(); var me = Process.GetCurrentProcess();
    for (double end = Clock.Now + double.Parse(args[1]) * 60; Clock.Now < end;)
    {
        Thread.Sleep(20_000); me.Refresh(); var g = GC.GetGCMemoryInfo(GCKind.Any); double M(double b) => b / 1048576.0;
        Console.WriteLine($"{Clock.Now,5:F0} s  private {M(me.PrivateMemorySize64),6:F1}  of that .NET {M(g.TotalCommittedBytes),5:F1} (in use {M(GC.GetTotalMemory(false)),5:F1}, collections {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)})  video {M(e.Recorder.Buffer.Usage.ramBytes),5:F1}  handles {me.HandleCount}  allocated {M(GC.GetTotalAllocatedBytes()),6:F1}  {(e.Voice?.Hearing == true ? "listening" : "")}");
    }
}
else if (mode == "handles")
{
    // Everything that runs every second or two, for a minute. Whatever it opens has to be closed again, not left for later.
    var s = new Settings { BufferOn = args.Contains("capture") }; using var e = new Engine(s); e.Start(); var me = Process.GetCurrentProcess(); int Count() { me.Refresh(); return me.HandleCount; }
    // A busy PC may give the program a few more threads at the start, once. What matters is that the number does not keep climbing.
    int Low() { int n = int.MaxValue; for (int i = 0; i < 20; i++) { n = Math.Min(n, Count()); Thread.Sleep(50); } return n; }
    Thread.Sleep(15_000); var seen = new List<int> { Low() }; for (int i = 0; i < 5; i++) { Thread.Sleep(9_000); seen.Add(Low()); }
    Check(seen[5] - seen[2] < 6, $"open handles stay level ({string.Join(", ", seen)}, one every 10 s)");
}
else if (mode == "stress")
{
    // An evening of clipping in a minute: clips, switching off and on, and quitting right after a clip.
    var s = new Settings { ClipSeconds = 5, Voice = false, ClipFolder = Path.GetFullPath(args.Length > 1 ? args[1] : "clips") }; int saved = 0; string failed = "";
    var e = new Engine(s); e.Saved += _ => Interlocked.Increment(ref saved); e.Failed += m => failed = m; var me = Process.GetCurrentProcess();
    (long mb, int handles) Use() { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); me.Refresh(); return (me.PrivateMemorySize64 >> 20, me.HandleCount); }
    void Wait(Func<bool> f, double sec) { double t = Clock.Now; while (!f() && Clock.Now - t < sec) Thread.Sleep(20); }
    e.Start(); Wait(() => e.Recorder.Buffer.Usage.seconds > 6, 25); int asked = 0; (long mb, int handles) first = default; double begin = Clock.Now;
    while (Clock.Now - begin < 45)
    {
        for (int i = 0; i < 3; i++) { e.Trigger(Clock.Now); asked++; Thread.Sleep(1700); }
        Wait(() => e.Pending == 0, 10); if (asked == 6) { first = Use(); Console.WriteLine($"      after {asked} clips: {first.mb} MB, {first.handles} handles"); }
        s = s.Copy(); s.BufferOn = false; e.Apply(s); Thread.Sleep(200); s = s.Copy(); s.BufferOn = true; e.Apply(s); Wait(() => e.Recorder.Buffer.Usage.seconds > 2, 10);
    }
    var on = Use(); s = s.Copy(); s.BufferOn = false; e.Apply(s); me.Refresh(); Console.WriteLine($"      clipping on: {on.mb} MB, off: {me.PrivateMemorySize64 >> 20} MB"); s = s.Copy(); s.BufferOn = true; e.Apply(s); Wait(() => e.Recorder.Buffer.Usage.seconds > 2, 10);
    var last = Use(); Check(saved == asked, $"{saved} of {asked} clips saved {failed}"); Check(last.mb - first.mb < 40 && last.handles - first.handles < 25, $"nothing piles up: {last.mb} MB, {last.handles} handles");
    // The hotkey arrives on the UI thread. When someone quits right after it, that thread stands still until the clip is saved.
    int n = saved; double waited = 0; var ui = new Thread(() => { SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext()); e.Trigger(Clock.Now); double t = Clock.Now; while (e.Pending > 0 && Clock.Now - t < 20) Thread.Sleep(50); waited = Clock.Now - t; });
    ui.SetApartmentState(ApartmentState.STA); ui.Start(); ui.Join(); e.Dispose(); Check(saved == n + 1 && waited < 15, $"a clip taken just before quitting is saved ({waited:F1} s)");
}
else if (mode == "slow")
{
    // Right after extracting, a slow PC can need half a minute to start ffmpeg, because the virus scanner reads it first.
    string plan = Path.Combine(Paths.Data, "slow.txt"); Environment.SetEnvironmentVariable("ENCORE_SLOW", plan); Paths.Ffmpeg = Environment.ProcessPath!;
    bool Until(Func<bool> f, double sec) { double t = Clock.Now; while (Clock.Now - t < sec) { if (f()) return true; Thread.Sleep(20); } return f(); }
    int Captures() => Process.GetProcessesByName("ffmpeg").Count(p => { try { return p.MainModule!.FileName.StartsWith(Paths.Root, StringComparison.OrdinalIgnoreCase); } catch { return false; } });
    void Case(string what, string slow, Action<Engine, Settings> test)
    {
        // A program that has just been started for the first time.
        const System.Reflection.BindingFlags S = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        typeof(Recorder).GetField("warm", S)!.SetValue(null, false); ((Dictionary<string, string>)typeof(Recorder).GetField("colors", S)!.GetValue(null)!).Clear();
        File.WriteAllText(plan, slow); Console.WriteLine(what); var s = new Settings { ClipSeconds = 15, Voice = false, MicAudio = false, PcAudio = false }; using (var e = new Engine(s)) { e.Start(); test(e, s); } Until(() => Captures() == 0, 5);
    }
    string best = ""; double t0 = Clock.Now;
    Case("nothing slow", "", (e, s) => { Until(() => e.Buffering, 20); best = e.Recorder.Encoder; Check(best != "" && e.Recorder.Restarts == 0, $"      records after {Clock.Now - t0:F1} s with {best}"); });
    if (args.Contains("hang"))
    {
        t0 = Clock.Now; Case("the best encoder hangs for good", (best == "NVENC" ? "_nvenc" : best.StartsWith("AMD") ? "_amf" : "_qsv") + " 100000 always", (e, s) =>
        { Until(() => e.Buffering, 80); Check(e.Buffering && e.Recorder.Encoder != best, $"      records after {Clock.Now - t0:F0} s with {e.Recorder.Encoder} instead"); });
    }
    else
    {
        t0 = Clock.Now; Case("the first start takes 14 s", "nullsrc 14000", (e, s) =>
        {
            Check(Until(() => e.Recorder.Error.Contains("first start"), 5), $"      after {Clock.Now - t0:F0} s it says: {e.Recorder.Error}");
            Check(Until(() => e.Buffering, 25) && e.Recorder.Encoder == best && e.Recorder.Restarts == 0 && e.Recorder.Error == "", $"      records after {Clock.Now - t0:F0} s with {e.Recorder.Encoder}, {e.Recorder.Restarts} restarts");
        });
        t0 = Clock.Now; Case("the PC is so busy that recording itself takes 14 s to start", "ddagrab 14000", (e, s) =>
            Check(Until(() => e.Buffering, 40) && e.Recorder.Encoder == best && e.Recorder.Restarts == 1, $"      records after {Clock.Now - t0:F0} s, still with {e.Recorder.Encoder}, {e.Recorder.Restarts} restart"));
        Case("turned off during a slow first start", "nullsrc 14000", (e, s) =>
        {
            Thread.Sleep(1500); s = s.Copy(); s.BufferOn = false; double t = Clock.Now; e.Apply(s); double took = Clock.Now - t; Thread.Sleep(2500);
            Check(took < 1 && e.Recorder.State == RecState.Off && e.Recorder.Error == "" && Captures() == 0, $"      off at once ({took:F2} s) and stays off");
        });
        Case("a setting changed during a slow first start", "nullsrc 14000", (e, s) =>
        {
            Thread.Sleep(1500); s = s.Copy(); s.Fps = 30; double t = Clock.Now; e.Apply(s); double took = Clock.Now - t; bool up = Until(() => e.Buffering, 15); Thread.Sleep(2500); long f = e.Recorder.Buffer.Frames; Thread.Sleep(2000); double fps = (e.Recorder.Buffer.Frames - f) / 2.0;
            Check(took < 1 && up && Captures() == 1 && fps is > 27 and < 33, $"      one recording, with the new setting ({fps:F0} fps, {Captures()} capture)");
        });
    }
    File.Delete(plan);
}
else if (mode == "pause")
{
    // Locking the PC or sending it to sleep must let go of the screen, the microphone and the memory, and bring them back afterwards.
    var s = new Settings { ClipSeconds = 15, ClipFolder = Path.GetFullPath(args.Length > 1 ? args[1] : "clips") }; string saved = "";
    using var e = new Engine(s); e.Saved += c => saved = c.Path; e.Failed += m => Console.WriteLine("failed: " + m);
    int Captures() => Process.GetProcessesByName("ffmpeg").Count(p => { try { return p.MainModule!.FileName.StartsWith(Paths.Root, StringComparison.OrdinalIgnoreCase); } catch { return false; } });
    bool Until(Func<bool> f, double sec) { double t = Clock.Now; while (Clock.Now - t < sec) { if (f()) return true; Thread.Sleep(20); } return f(); }
    bool Up() => e.Buffering && e.MicName != "" && e.Recorder.Buffer.Usage.seconds > 0.5; bool Down() => !e.Buffering && Captures() == 0 && e.MicName == "" && e.Recorder.Buffer.Usage.ramBytes == 0;
    e.Start(); Check(Until(Up, 20), "recording"); Thread.Sleep(3000);
    foreach (var why in new[] { "locked", "asleep" })
    {
        double t = Clock.Now; e.Pause(why, true); e.Pause(why, true); Check(Down(), $"{why}: capture, microphone and buffer are gone after {Clock.Now - t:F2} s");
        Thread.Sleep(2500); Check(Down(), "      and stay away"); t = Clock.Now; e.Pause(why, false); Check(Until(Up, 10), $"      and are back {Clock.Now - t:F2} s after resuming");
    }
    e.Pause("locked", true); e.Pause("asleep", true); e.Pause("asleep", false); Thread.Sleep(1500); Check(Down(), "waking up to the lock screen does not record it"); e.Pause("locked", false); Check(Until(Up, 10), "unlocking does bring it back");
    s = s.Copy(); s.BufferOn = false; e.Apply(s); e.Pause("locked", true); e.Pause("locked", false); Thread.Sleep(1500); Check(!e.Buffering && Captures() == 0 && e.MicName != "", "clipping that was off stays off after unlocking, and voice control listens again");
    s = s.Copy(); s.BufferOn = true; e.Apply(s); Until(Up, 10); Thread.Sleep(5000); e.Trigger(Clock.Now); Check(Until(() => saved != "", 20), "clips again afterwards: " + Path.GetFileName(saved));
    double t1 = Clock.Now; e.Pause("asleep", true); Check(Until(Up, 80), $"when Windows never reports that it woke up, recording returns by itself after {Clock.Now - t1:F0} s");
}
else if (mode == "pace")
{
    // Does every picture say when it was really on the screen? A silent window flips between black and white, and the flips are looked up in the recording.
    var disp = args.Length > 1 ? args[1] : ""; var s = new Settings { ClipSeconds = 8, Voice = false, MicAudio = false, PcAudio = false, Display = disp };
    foreach (var kv in args.Skip(2).Where(x => x.Contains('='))) { var a = kv.Split('='); var pr = typeof(Settings).GetProperty(a[0])!; pr.SetValue(s, pr.PropertyType.IsEnum ? Enum.Parse(pr.PropertyType, a[1]) : Convert.ChangeType(a[1], pr.PropertyType)); }
    var target = Displays.Pick(disp, IntPtr.Zero)!; var flips = new List<double>();
    var ui = new Thread(() =>
    {
        var f = new Form { FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual, Bounds = new Rectangle(target.X + 60, target.Y + 60, 240, 160), TopMost = true, ShowInTaskbar = false, BackColor = Color.Black };
        f.Shown += (_, _) => new Thread(() =>
        {
            var rng = new Random(5); bool white = false;
            while (true) { Thread.Sleep(rng.Next(80, 200)); white = !white; f.Invoke(() => { f.TopMost = false; f.TopMost = true; f.BackColor = white ? Color.White : Color.Black; f.Refresh(); }); lock (flips) flips.Add(Clock.Now); }
        }) { IsBackground = true, Priority = ThreadPriority.Highest }.Start();
        Application.Run(f);
    }) { IsBackground = true }; ui.SetApartmentState(ApartmentState.STA); ui.Start();
    using var e = new Engine(s); e.Start(); double w0 = Clock.Now; while (!e.Buffering && Clock.Now - w0 < 20) Thread.Sleep(20);
    Thread.Sleep(7000); double end = Clock.Now, start = end - 5; long f0 = e.Recorder.Buffer.Frames; Thread.Sleep(1500); double real = (e.Recorder.Buffer.Frames - f0) / 1.5;
    string own = Path.Combine(Paths.Temp, "pace" + Environment.ProcessId), ts = own + ".ts", raw = own + ".raw", crc = own + ".txt";
    using (var sn = e.Recorder.Buffer.Take(start, end)!) using (var o = File.Create(ts)) sn.CopyTo(o);
    double k = e.Recorder.Size.w / (double)target.W; int P(double v) => (int)(v * k) / 2 * 2;
    var (rc, log) = await Ffmpeg.Run(new[] { "-loglevel", "error", "-copyts", "-i", ts, "-map", "0:v", "-fps_mode", "passthrough", "-vf", $"crop={P(120)}:{P(80)}:{P(120)}:{P(100)},scale=1:1:flags=area,format=gray", "-f", "rawvideo", "-y", raw, "-map", "0:v", "-c", "copy", "-f", "framecrc", "-y", crc });
    var lum = File.ReadAllBytes(raw); var at = File.ReadAllLines(crc).Where(l => l.StartsWith("0,")).Select(l => long.Parse(l.Split(',')[2]) / 90000.0).ToArray(); int m = Math.Min(lum.Length, at.Length);
    var seen = Enumerable.Range(1, Math.Max(0, m - 1)).Where(i => lum[i] > 128 != lum[i - 1] > 128).Select(i => at[i]).ToArray(); double[] shown; lock (flips) shown = flips.Where(x => x > at[0] + 0.1 && x < at[m - 1] - 0.3).ToArray();
    // Flips come every 80 to 200 ms, so a recording that is off by more than that has to be lined up first: which shift makes most of them fit?
    double lag = Enumerable.Range(-500, 1001).Select(i => i * 0.002).MaxBy(l => shown.Count(x => seen.Any(y => Math.Abs(y - x - l) < 0.025)) - Math.Abs(l) / 100);
    var late = shown.Select(x => seen.Length == 0 ? 9999 : (seen.MinBy(y => Math.Abs(y - x - lag)) - x) * 1000).Order().ToArray(); double Q(double q) => late[(int)((late.Length - 1) * q)]; var gaps = at.Take(m).Skip(1).Zip(at, (b, a) => (b - a) * s.Fps).ToArray();
    Console.WriteLine($"{e.Recorder.Encoder} {s.Fps} fps on {target.Gpu}: {real:F1} frames/s, {gaps.Count(g => g > 1.5)} gaps (longest {gaps.Max() / s.Fps * 1000:F0} ms), {shown.Length} flips, {seen.Length} seen; label minus real time: median {Q(0.5):F1} ms, 5-95 % {Q(0.05):F1} to {Q(0.95):F1}, min {late[0]:F1}, max {late[^1]:F1}");
    if (args.Contains("check")) Check(Q(0.05) > -5 && Q(0.95) < 1000.0 / s.Fps + 30 && real > s.Fps * 0.97, "pictures carry the right time"); foreach (var x in new[] { ts, raw, crc }) File.Delete(x);
}
else if (mode == "damaged")
{
    // A file of ffmpeg is damaged, then missing. Windows must not show an error box, which would also keep ffmpeg waiting. Encore has to say what is wrong, and carry on once the file is back.
    string file = Path.Combine(Path.GetDirectoryName(Paths.Ffmpeg)!, "swscale-9.dll"), good = file + ".good"; File.Move(file, good, true); bool Until(Func<bool> f, double secs) { double t = Clock.Now; while (!f() && Clock.Now - t < secs) Thread.Sleep(20); return f(); }
    try
    {
        foreach (var what in new[] { "damaged", "missing" })
        {
            typeof(Recorder).GetField("warm", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.SetValue(null, false);
            if (what == "damaged") { var junk = new byte[300_000]; Random.Shared.NextBytes(junk); File.WriteAllBytes(file, junk); } else File.Delete(file);
            using var e = new Engine(new Settings { Voice = false, MicAudio = false, PcAudio = false }); double t0 = Clock.Now; e.Start();
            Check(Until(() => e.Recorder.Error.Contains("missing or damaged"), 8), $"a {what} file: after {Clock.Now - t0:F1} s it says: {e.Recorder.Error}");
            if (what == "missing") { File.Move(good, file); t0 = Clock.Now; Check(Until(() => e.Buffering, 30), $"the file is back: records after {Clock.Now - t0:F1} s"); }
        }
    }
    finally { if (File.Exists(good)) { File.Delete(file); File.Move(good, file); } }
}
else if (mode == "capture")
{
    // Shows a window that flashes white and beeps at the same instant, clips it, and leaves the clip for A/V sync analysis.
    var disp = args.Length > 1 ? args[1] : ""; var outDir = args.Length > 2 ? args[2] : "clips"; int secs = args.Length > 3 ? int.Parse(args[3]) : 8;
    var s = new Settings { ClipSeconds = secs, Voice = false, MicAudio = true, SeparateTracks = true, ClipFolder = Path.GetFullPath(outDir), Display = disp };
    foreach (var kv in args.Skip(4).Where(x => x.Contains('='))) { var a = kv.Split('='); var pr = typeof(Settings).GetProperty(a[0])!; pr.SetValue(s, pr.PropertyType.IsEnum ? Enum.Parse(pr.PropertyType, a[1]) : Convert.ChangeType(a[1], pr.PropertyType)); }
    var target = Displays.Pick(disp, IntPtr.Zero)!; Console.WriteLine($"target {target.Label} on {target.Gpu}");
    var ui = new Thread(() =>
    {
        var f = new Form { FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual, Bounds = new Rectangle(target.X + 60, target.Y + 60, 420, 300), TopMost = true, ShowInTaskbar = false, BackColor = Color.Black };
        f.Controls.Add(new Panel { BackColor = Color.FromArgb(200, 40, 60), Bounds = new Rectangle(0, 200, 140, 100) }); f.Controls.Add(new Panel { BackColor = Color.FromArgb(40, 180, 90), Bounds = new Rectangle(140, 200, 140, 100) }); f.Controls.Add(new Panel { BackColor = Color.FromArgb(50, 90, 220), Bounds = new Rectangle(280, 200, 140, 100) });
        var beep = new short[48000 / 10 * 2]; for (int i = 0; i < beep.Length / 2; i++) beep[i * 2] = beep[i * 2 + 1] = (short)(Math.Sin(i * 2 * Math.PI * 1000 / 48000) * 4000);
        f.Shown += (_, _) => new Thread(() =>
        {
            using var en = new NAudio.CoreAudioApi.MMDeviceEnumerator(); var dev = en.GetDefaultAudioEndpoint(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.Role.Console);
            using var o = new NAudio.Wave.WasapiOut(dev, NAudio.CoreAudioApi.AudioClientShareMode.Shared, true, 20);
            var bp = new NAudio.Wave.BufferedWaveProvider(new NAudio.Wave.WaveFormat(48000, 16, 2)); o.Init(bp); o.Play();
            var bytes = new byte[beep.Length * 2]; Buffer.BlockCopy(beep, 0, bytes, 0, bytes.Length);
            while (true) { Thread.Sleep(900); bp.AddSamples(bytes, 0, bytes.Length); f.Invoke(() => { f.TopMost = false; f.TopMost = true; f.BackColor = Color.White; f.Refresh(); }); Thread.Sleep(100); f.Invoke(() => { f.BackColor = Color.Black; f.Refresh(); }); }
        }) { IsBackground = true }.Start();
        Application.Run(f);
    }) { IsBackground = true }; ui.SetApartmentState(ApartmentState.STA); if (!args.Contains("quiet")) ui.Start();

    using var e = new Engine(s); var done = new TaskCompletionSource<string>();
    e.Saved += c => { Console.WriteLine($"saved {c.Seconds:F2}s {c.Path}"); done.TrySetResult(c.Path); }; e.Failed += m => { Console.WriteLine("failed: " + m); done.TrySetResult(""); };
    string told = ""; e.Changed += () => { var x = e.Recorder.Error; if (x != "" && x != told) Console.WriteLine("      status: " + (told = x)); };
    e.Start(); var t0 = Clock.Now;
    while (e.Recorder.State != RecState.Running && Clock.Now - t0 < 15) Thread.Sleep(20);
    Check(e.Recorder.State == RecState.Running, $"recording after {Clock.Now - t0:F2}s with {e.Recorder.Encoder} at {e.Recorder.Size} {e.Recorder.Error}");
    // Only ever this test's own capture process: other copies of Encore may be running on this PC.
    Process Own() => Process.GetProcessById(((Process)typeof(Recorder).GetField("proc", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(e.Recorder)!).Id);
    var ff = Own(); var me = Process.GetCurrentProcess();
    TimeSpan Cpu() { try { ff.Refresh(); return ff.TotalProcessorTime; } catch { return default; } } double Ram() { try { return ff.WorkingSet64 / 1e6; } catch { return 0; } }
    var c0 = Cpu(); var m0 = me.TotalProcessorTime; var fr0 = e.Recorder.Buffer.Frames; var w0 = Clock.Now; int gc0 = GC.CollectionCount(2);
    if (args.Contains("kill")) { Thread.Sleep(secs * 500); ff.Kill(); Console.WriteLine("      killed the capture process mid-buffer"); Thread.Sleep(secs * 500); ff = Own(); c0 = Cpu(); }
    else Thread.Sleep((secs + 2) * 1000);
    me.Refresh(); double el = Clock.Now - w0;
    Console.WriteLine($"      fps {(e.Recorder.Buffer.Frames - fr0) / el:F1}, capture CPU {(Cpu() - c0).TotalSeconds / el * 100:F1}% of one core, engine CPU {(me.TotalProcessorTime - m0).TotalSeconds / el * 100:F1}% of one core, ffmpeg RAM {Ram():F0} MB, buffer {e.Recorder.Buffer.Usage.ramBytes / 1e6:F0} MB / {e.Recorder.Buffer.Usage.seconds:F1}s, gen2 GCs {GC.CollectionCount(2) - gc0}");
    double req = Clock.Now; e.Trigger(req); done.Task.Wait(30000); Console.WriteLine($"      save took {Clock.Now - req:F2}s, restarts {e.Recorder.Restarts}, pc '{e.PcError}' mic '{e.MicError}'");
    Check(done.Task.IsCompletedSuccessfully && done.Task.Result != "", "clip saved");
    double made = await Library.Duration(done.Task.Result), want = secs + s.ExtraSeconds; Check(made >= want - 0.1 && made < want + 1.2, $"clip length {made:F2} s (asked for {want})");
    Console.WriteLine("      on disk: " + Directory.GetFiles(Paths.Temp, "*.ts").Length + " chunks");
    if (!s.SeparateByGame)
    {
        // One folder for everything. A clip must still know its game after someone renames it, and so must a trimmed one.
        Clip Get(string p) => Library.Scan(s.Folder).Single(x => x.Path == p); string src = done.Task.Result, ace = Path.Combine(s.Folder, "my ace.mp4"); File.Copy(src, ace, true); var cut = Get(await Library.Trim(src, 0.5, 2)); string cutAce = Path.Combine(s.Folder, "short.mp4"); File.Move(cut.Path, cutAce, true);
        Check(Path.GetDirectoryName(src) == s.Folder.TrimEnd('\\') && Get(src).Game == Get(ace).Game && Get(cutAce).Game == Get(src).Game && Get(src).Game != "Other", $"one folder: clip, renamed clip and trimmed clip all belong to \"{Get(src).Game}\""); Check(Library.Own(Get(src)) && !Library.Own(Get(ace)), "the storage limit knows the clip, and leaves a renamed one alone");
    }
    if (args.Contains("export"))
    {
        var src = done.Task.Result; double full = await Library.Duration(src); var tr = await Library.Trim(src, 1.25, 3.75); double td = await Library.Duration(tr);
        Check(Math.Abs(td - 2.5) < 0.06, $"trim is frame accurate ({td:F2} s, wanted 2.50)");
        // A shrunk clip has to use the space it was given, unless a quiet picture already looks like the original without it (1 = identical).
        async Task<double> Likeness(string small)
        {
            var (_, err) = await Ffmpeg.Run(new[] { "-loglevel", "info", "-i", small, "-i", src, "-lavfi", "[0:v]split[a][b];[1:v][b]scale=rw:rh:flags=bicubic:out_range=tv,format=yuv420p[r];[a][r]ssim", "-an", "-f", "null", "-" });
            var m = System.Text.RegularExpressions.Regex.Match(err, @"SSIM.*All:([\d.]+)"); return m.Success ? double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;
        }
        foreach (var mb in new[] { 1.0, 3.0 })
        {
            var sw = Stopwatch.StartNew(); var sm = await Library.Shrink(src, 0, full, mb); double size = new FileInfo(sm).Length / 1e6, took = sw.Elapsed.TotalSeconds, like = await Likeness(sm);
            Check(size <= mb && (size > mb / 2 || like > 0.99), $"shrink to {mb} MB gave {size:F2} MB in {took:F1}s, likeness {like:F4}");
        }
        var c = Library.Scan(s.Folder).First(); await Library.Enrich(c); Check(c.Thumb != "" && c.Seconds > 1, "thumbnail and duration");
        try { await Library.Shrink(src, 0, full, 0.05); Check(false, "impossible size is refused"); } catch (InvalidOperationException) { Check(true, "impossible size is refused"); }
    }
}
Console.WriteLine(bad == 0 ? "ALL OK" : $"{bad} FAILED"); return bad;

/// Calls `on` for everything written to it.
sealed class Sink(Action<byte[]> on) : Stream
{
    public override void Write(byte[] b, int o, int n) => on(b.AsSpan(o, n).ToArray());
    public override void Write(ReadOnlySpan<byte> b) => on(b.ToArray());
    public override void Flush() { } public override bool CanWrite => true; public override bool CanRead => false; public override bool CanSeek => false; public override long Length => 0; public override long Position { get; set; }
    public override int Read(byte[] b, int o, int n) => 0; public override long Seek(long o, SeekOrigin s) => 0; public override void SetLength(long v) { }
}

/// Makes small but valid MPEG-TS pieces.
sealed class Ts
{
    readonly Random rng = new(7);
    static byte[] Packet(int pid, bool start, byte[] payload, bool key = false)
    {
        var p = new byte[188]; p[0] = 0x47; p[1] = (byte)((start ? 0x40 : 0) | pid >> 8); p[2] = (byte)pid; p[3] = (byte)(key ? 0x30 : 0x10); int o = 4;
        if (key) { p[4] = 1; p[5] = 0x40; o = 6; }
        payload.AsSpan(0, Math.Min(payload.Length, 188 - o)).CopyTo(p.AsSpan(o)); return p;
    }
    /// One second of video: table packets, one frame header, then filler.
    public byte[] Gop(double time, int size, bool key = true)
    {
        var o = new MemoryStream();
        o.Write(Packet(0, true, new byte[] { 0, 0, 0xb0, 13, 0, 1, 0xc1, 0, 0, 0, 1, 0xf0, 0, 0, 0, 0, 0 }.Select((b, i) => i == 11 ? (byte)0xf0 : i == 12 ? (byte)0x00 : b).ToArray()));
        o.Write(Packet(0x1000, true, new byte[] { 0, 2 }));
        long pts = (long)Math.Round(time * 90000) & 0x1FFFFFFFF; var h = new byte[180]; h[2] = 1; h[3] = 0xe0; h[7] = 0x80; h[8] = 5;
        h[9] = (byte)(0x21 | (int)(pts >> 30 & 7) << 1); h[10] = (byte)(pts >> 22); h[11] = (byte)(1 | (int)(pts >> 15 & 0x7f) << 1); h[12] = (byte)(pts >> 7); h[13] = (byte)(1 | (int)(pts & 0x7f) << 1);
        o.Write(Packet(0x100, true, h, key));
        var fill = new byte[184]; while (o.Length < size) { rng.NextBytes(fill); o.Write(Packet(0x100, false, fill)); }
        return o.ToArray();
    }
}

/// Tells one of the test's own windows that its screen now has another scaling, the way Windows does.
static class Screens
{
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr SendMessageW(IntPtr h, int m, IntPtr w, int[] rect);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, int[] rect);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern IntPtr SetActiveWindow(IntPtr h);
    public static int Rescale(IntPtr h, int dpi, int w, int ht) { var r = new int[4]; GetWindowRect(h, r); SendMessageW(h, 0x2E0, dpi | dpi << 16, new[] { r[0], r[1], r[0] + w, r[1] + ht }); GetWindowRect(h, r); return r[2] - r[0]; }
}
