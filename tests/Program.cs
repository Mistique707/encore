using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using Encore;

// Usage: EncoreTests units|games|memory|voice|say|words|discord|discord-real|update|pause|slow|handles|stress|soak|capture [args]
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
    Console.WriteLine($"start {Mb()} MB"); var v = new VoiceListener("Encore", says, Sensitivity.Balanced); while (!v.Ready && v.Error == "") Thread.Sleep(50); Console.WriteLine($"voice model loaded {Mb()} MB");
    var rng = new Random(1); var b = new short[4800]; for (int k = 0; k < 2; k++) { for (int i = 0; i < 600; i++) { for (int j = 0; j < b.Length; j++) b[j] = (short)rng.Next(-6000, 6000); v.Feed(b); Thread.Sleep(9); } Console.WriteLine($"after {(k + 1) * 60}s of constant noise {Mb()} MB, managed {GC.GetTotalMemory(false) / 1_000_000} MB"); }
    v.Dispose(); Console.WriteLine($"voice disposed {Mb()} MB");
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
        var beep = new short[48000 / 10 * 2]; for (int i = 0; i < beep.Length / 2; i++) beep[i * 2] = beep[i * 2 + 1] = (short)(Math.Sin(i * 2 * Math.PI * 1000 / 48000) * 9000);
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
