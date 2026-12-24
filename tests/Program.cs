using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using Encore;

// Usage: EncoreTests capture|voice|units|sizes [args]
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
    foreach (var x in Displays.List()) Console.WriteLine($"      {x.Adapter}/{x.Output} {x.Label} on {x.Gpu}");
    Check(Displays.List().Count(x => x.Primary) == 1, "displays found");
}
else if (mode == "memory")
{
    var me = Process.GetCurrentProcess(); long Mb() { me.Refresh(); return me.PrivateMemorySize64 / 1_000_000; }
    Console.WriteLine($"start {Mb()} MB"); var v = new VoiceListener("Encore", "clip that", Sensitivity.Balanced); while (!v.Ready && v.Error == "") Thread.Sleep(50); Console.WriteLine($"voice model loaded {Mb()} MB");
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
    string st = "Ready to clip"; bool on = true; var sv = Server(2);
    using (var d = new DiscordPresence(() => (on, "123", "Encore", st), mine))
    {
        await Task.Delay(3000); st = "3 clips"; await sv.WaitAsync(TimeSpan.FromSeconds(12)); foreach (var g in got) Console.WriteLine("      " + g);
        Check(got[0].Contains("\"client_id\":\"123\"") && got[1].Contains("SET_ACTIVITY") && got[1].Contains("Ready to clip") && got[2].Contains("(4, ping)") && got[3].Contains("3 clips"), "handshake, activity, ping and update");
        var again = Server(1); int n = got.Count; await again.WaitAsync(TimeSpan.FromSeconds(100)); Check(got.Count > n + 1, "reconnects after Discord restarts");
        on = false; await Task.Delay(1500); Check(d.Status == "", "turning it off disconnects");
    }
    using var real = new DiscordPresence(() => (true, "1", "Encore", "test")); await Task.Delay(4000); Console.WriteLine("      real Discord app with a made-up ID says: " + real.Status);
}
else if (mode == "voice")
{
    // Feeds real 48 kHz audio through the same gate, filter and recogniser the app uses. args: wavdir, gain, sensitivity
    double gain = args.Length > 2 ? double.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture) : 1; var sens = args.Length > 3 ? Enum.Parse<Sensitivity>(args[3]) : Sensitivity.Balanced;
    var files = Directory.GetFiles(args[1], "*.wav"); int tp = 0, p = 0, fp = 0, n = 0; var notes = new System.Collections.Concurrent.ConcurrentBag<string>(); var lat = new System.Collections.Concurrent.ConcurrentBag<double>();
    Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = 12 }, f =>
    {
        int hits = 0; double firedAt = 0; var sw = Stopwatch.StartNew();
        using var v = new VoiceListener("Encore", "clip that", sens); v.Triggered += _ => { hits++; firedAt = sw.Elapsed.TotalSeconds; };
        while (!v.Ready && v.Error == "") Thread.Sleep(5);
        if (v.Error != "") throw new Exception(v.Error);
        var b = File.ReadAllBytes(f)[44..]; int m = b.Length / 2; var up = new short[(m + 24000) * 3]; var rng = new Random(f.Length);
        for (int i = 0; i < up.Length; i++) { double x = i / 3.0 - 8000; int k = (int)Math.Floor(x); double val = k >= 0 && k + 1 < m ? BitConverter.ToInt16(b, k * 2) * (1 - x + k) + BitConverter.ToInt16(b, k * 2 + 2) * (x - k) : 0; up[i] = (short)Math.Clamp(val * gain + rng.Next(-12, 13), -32768, 32767); }
        // 4x real time keeps the queue from overflowing while staying quick.
        sw.Restart(); for (int i = 0; i < up.Length; i += 4800) { v.Feed(up.AsSpan(i, Math.Min(4800, up.Length - i))); Thread.Sleep(25); }
        Thread.Sleep(400);
        bool pos = Path.GetFileName(f)[0] == 'p';
        if (pos) { Interlocked.Increment(ref p); if (hits == 1) Interlocked.Increment(ref tp); else notes.Add($"{Path.GetFileNameWithoutExtension(f)}={hits}"); }
        else { Interlocked.Increment(ref n); if (hits > 0) { Interlocked.Increment(ref fp); notes.Add(Path.GetFileNameWithoutExtension(f)); } }
    });
    Console.WriteLine($"gain {gain} {sens}: triggered {tp}/{p}, false {fp}/{n}  {string.Join(" ", notes.Take(8))}");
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
    e.Start(); var t0 = Clock.Now;
    while (e.Recorder.State != RecState.Running && Clock.Now - t0 < 15) Thread.Sleep(20);
    Check(e.Recorder.State == RecState.Running, $"recording after {Clock.Now - t0:F2}s with {e.Recorder.Encoder} at {e.Recorder.Size}");
    var ff = Process.GetProcessesByName("ffmpeg").OrderByDescending(x => x.StartTime).First(); var me = Process.GetCurrentProcess();
    var c0 = ff.TotalProcessorTime; var m0 = me.TotalProcessorTime; var fr0 = e.Recorder.Buffer.Frames; var w0 = Clock.Now; int gc0 = GC.CollectionCount(2);
    if (args.Contains("kill")) { Thread.Sleep(secs * 500); ff.Kill(); Console.WriteLine("      killed the capture process mid-buffer"); Thread.Sleep(secs * 500); ff = Process.GetProcessesByName("ffmpeg").OrderByDescending(x => x.StartTime).First(); c0 = ff.TotalProcessorTime; }
    else Thread.Sleep((secs + 2) * 1000);
    ff.Refresh(); me.Refresh(); double el = Clock.Now - w0;
    Console.WriteLine($"      fps {(e.Recorder.Buffer.Frames - fr0) / el:F1}, capture CPU {(ff.TotalProcessorTime - c0).TotalSeconds / el * 100:F1}% of one core, engine CPU {(me.TotalProcessorTime - m0).TotalSeconds / el * 100:F1}% of one core, ffmpeg RAM {ff.WorkingSet64 / 1e6:F0} MB, buffer {e.Recorder.Buffer.Usage.ramBytes / 1e6:F0} MB / {e.Recorder.Buffer.Usage.seconds:F1}s, gen2 GCs {GC.CollectionCount(2) - gc0}");
    double req = Clock.Now; e.Trigger(req); done.Task.Wait(30000); Console.WriteLine($"      save took {Clock.Now - req:F2}s, restarts {e.Recorder.Restarts}, pc '{e.PcError}' mic '{e.MicError}'");
    Check(done.Task.IsCompletedSuccessfully && done.Task.Result != "", "clip saved");
    double made = await Library.Duration(done.Task.Result), want = secs + s.ExtraSeconds; Check(made >= want - 0.1 && made < want + 1.2, $"clip length {made:F2} s (asked for {want})");
    Console.WriteLine("      on disk: " + Directory.GetFiles(Paths.Temp, "*.ts").Length + " chunks");
    if (args.Contains("export"))
    {
        var src = done.Task.Result; double full = await Library.Duration(src); var tr = await Library.Trim(src, 1.25, 3.75); double td = await Library.Duration(tr);
        Check(Math.Abs(td - 2.5) < 0.06, $"trim is frame accurate ({td:F2} s, wanted 2.50)");
        foreach (var mb in new[] { 1.0, 3.0 }) { var sw = Stopwatch.StartNew(); var sm = await Library.Shrink(src, 0, full, mb); Check(new FileInfo(sm).Length <= mb * 1e6 && new FileInfo(sm).Length > mb * 5e5, $"shrink to {mb} MB gave {new FileInfo(sm).Length / 1e6:F2} MB in {sw.Elapsed.TotalSeconds:F1}s"); }
        var c = Library.Scan(s.Folder).First(); await Library.Enrich(c); Check(c.Thumb != "" && c.Seconds > 1, "thumbnail and duration");
        try { await Library.Shrink(src, 0, full, 0.05); Check(false, "impossible size is refused"); } catch (InvalidOperationException) { Check(true, "impossible size is refused"); }
    }
}
Console.WriteLine(bad == 0 ? "ALL OK" : $"{bad} FAILED"); return bad;
