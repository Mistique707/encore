using System.Diagnostics;
using System.Globalization;
namespace Encore;

enum RecState { Off, Starting, Running, Error }

/// Keeps one ffmpeg process capturing the display into the VideoBuffer, choosing a hardware encoder that
/// works on this PC and restarting quickly when a game changes display mode.
sealed class Recorder
{
    sealed record Candidate(string Name, string Encoder, string Filter, string[] Opts, EncoderChoice Kind);

    public readonly VideoBuffer Buffer = new();
    public RecState State { get; private set; } = RecState.Off;
    public string Encoder { get; private set; } = "";
    public string Error { get; private set; } = "";
    public DisplayInfo? Display { get; private set; }
    public (int w, int h) Size { get; private set; }
    public int Restarts { get; private set; }
    public bool OnDisk => Buffer.ToDisk;
    /// Private memory of the capture process in MB (0 when it is not running).
    public string Memory { get { try { if (proc is not { } p) return "off"; p.Refresh(); return $"{Ram.InUse(p.Handle)} MB in RAM, {p.PrivateMemorySize64 >> 20} reserved"; } catch { return "off"; } } }
    public event Action? Changed;

    /// How evenly pictures are taken, for the log.
    public string Pace => beat?.Report() ?? "no beat"; public Stumble? TakeStumble() => beat?.TakeStumble();

    Thread? thread; volatile Process? proc; volatile Beat? beat; Settings s = new(); IntPtr monitor;
    CancellationTokenSource run = new(); // every run has its own, so one that is slow to end can never carry on beside the next
    readonly ManualResetEventSlim wake = new();
    string goodKey = "", goodName = ""; static bool warm;

    void Set(RecState st, string err = "") { if (State == st && Error == err) return; State = st; Error = err; Changed?.Invoke(); }
    void Show(RecState st, string err, CancellationToken stop) { if (!stop.IsCancellationRequested) Set(st, err); } // a run that was stopped has no say any more

    public void Start(Settings settings, IntPtr monitorHint)
    {
        Stop();
        s = settings.Copy(); monitor = monitorHint; wake.Reset(); run = new(); var stop = run.Token;
        Buffer.KeepSeconds = s.ClipSeconds + s.ExtraSeconds + 6;
        thread = new Thread(() => Loop(stop)) { IsBackground = true, Name = "recorder", Priority = ThreadPriority.AboveNormal };
        thread.Start();
    }

    public void Stop()
    {
        run.Cancel(); wake.Set(); Kill(proc); thread?.Join(5000); thread = null;
        Buffer.Clear(); Set(RecState.Off);
    }

    static void Kill(Process? p) { try { p?.Kill(); } catch { } }

    /// The display setup changed: try again now instead of waiting out the current pause.
    public void Nudge() { if (State is RecState.Starting or RecState.Error) wake.Set(); }

    /// Returns early (and true) after Nudge or Stop.
    bool Pause(int ms, CancellationToken stop) { bool woken = wake.Wait(ms); if (woken && !stop.IsCancellationRequested) wake.Reset(); return woken; }

    /// A buffer that would need more memory than Encore allows itself goes to disk, whatever the setting says.
    public static bool UsesDisk(Settings s, int bitrate)
    {
        double need = (s.ClipSeconds + s.ExtraSeconds + 6) * (bitrate / 8.0);
        return s.Storage == BufferStorage.Disk || s.Storage == BufferStorage.Auto && need > 400e6 || need * 1.2 > VideoBuffer.RamLimit;
    }

    /// "1080p" limits the shorter side; never upscales.
    public static (int w, int h) OutputSize(int height, int dw, int dh)
    {
        int shorter = Math.Min(dw, dh);
        double k = height == 0 || height >= shorter ? 1 : height / (double)shorter;
        return ((int)Math.Round(dw * k / 2) * 2, (int)Math.Round(dh * k / 2) * 2);
    }

    List<Candidate> Candidates(DisplayInfo d, int w, int h, int bitrate)
    {
        string c = s.Codec == Codec.HEVC ? "hevc" : "h264";
        string gpuNv12 = $"scale_d3d11={w}:{h}:format=nv12";
        string Cpu(string fmt) => $"hwdownload,format=bgra,scale={w}:{h}:flags=fast_bilinear:out_color_matrix=bt709:out_range=tv,format={fmt}";
        string[] rate = { "-b:v", $"{bitrate}", "-maxrate", $"{bitrate / 2 * 3L}", "-bufsize", $"{bitrate * 2L}", "-g", $"{s.Fps}", "-bf", "0" };
        string[] R(params string[] a) => a.Concat(rate).ToArray();
        int threads = Math.Clamp(Environment.ProcessorCount / 3, 2, 8);

        var nv = new Candidate("NVENC", c + "_nvenc", gpuNv12, R("-preset", "p4", "-tune", "hq", "-rc", "vbr", "-spatial-aq", "1", "-forced-idr", "1"), EncoderChoice.Nvidia);
        var amf = new Candidate("AMD AMF", c + "_amf", gpuNv12, R("-usage", "transcoding", "-quality", "balanced", "-rc", "vbr_peak"), EncoderChoice.Amd);
        var amfCopy = new Candidate("AMD AMF (copy)", c + "_amf", Cpu("nv12"), R("-usage", "transcoding", "-quality", "balanced", "-rc", "vbr_peak"), EncoderChoice.Amd);
        var qsv = new Candidate("Intel Quick Sync", c + "_qsv", $"hwmap=derive_device=qsv,format=qsv,vpp_qsv=w={w}:h={h}:format=nv12", R("-preset", "faster", "-async_depth", "4", "-forced_idr", "1"), EncoderChoice.Intel);
        var qsvCopy = new Candidate("Intel Quick Sync (copy)", c + "_qsv", Cpu("nv12"), R("-preset", "faster", "-async_depth", "4", "-forced_idr", "1"), EncoderChoice.Intel);
        var mf = new Candidate("Media Foundation", c + "_mf", Cpu("nv12"), R("-hw_encoding", "1"), EncoderChoice.Auto);
        var x = new Candidate("CPU (x264)", "libx264", Cpu("yuv420p"), R("-preset", "superfast", "-tune", "zerolatency", "-threads", $"{threads}"), EncoderChoice.Cpu);

        var auto = d.Vendor switch
        {
            0x10de => new[] { nv, mf, x },
            0x1002 or 0x1022 => new[] { amf, amfCopy, mf, x },
            0x8086 => new[] { qsv, qsvCopy, mf, x },
            _ => new[] { nv, amf, qsv, mf, x }
        };
        // A manual choice goes first; the automatic list stays as a safety net so recording never silently dies.
        var manual = new[] { nv, amf, amfCopy, qsv, qsvCopy, x }.Where(k => k.Kind == s.Encoder);
        return manual.Concat(auto).Distinct().ToList();
    }

    static readonly Dictionary<string, string> colors = new();

    /// GPU drivers disagree on the colour range/matrix their video scaler outputs and do not report it. Convert one white
    /// and one red patch and look at the result, so clips are tagged correctly on every PC.
    static string GpuColor(DisplayInfo d, CancellationToken stop)
    {
        if (colors.TryGetValue(d.Gpu, out var known)) return known;
        string tmp = Path.Combine(Paths.Temp, Guid.NewGuid().ToString("N") + ".raw"), res = "range=tv:colorspace=bt709";
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop); limit.CancelAfter(30_000); // in case the graphics driver hangs
            var (code, err) = Ffmpeg.Run(new[] { "-loglevel", "error", "-init_hw_device", $"d3d11va=dx:{d.Adapter}", "-filter_hw_device", "dx", "-filter_complex",
                "color=c=white:s=640x360[a];color=c=0xC8283C:s=640x360[b];[a][b]hstack,format=bgra,hwupload,scale_d3d11=640:360:format=nv12,hwdownload,format=nv12[v]",
                "-map", "[v]", "-frames:v", "1", "-f", "rawvideo", "-y", tmp }, null, limit.Token).GetAwaiter().GetResult();
            var b = code == 0 ? File.ReadAllBytes(tmp) : Array.Empty<byte>();
            if (b.Length < 640 * 360) { Log.Write("colour check failed: " + err.Trim()); return res; }
            int white = b[640 * 180 + 160], red = b[640 * 180 + 480]; bool full = white > 245;
            bool hd = full ? red < 83 : red < 87; // BT.709 gives 76 / 81, BT.601 gives 90 / 93
            res = $"range={(full ? "pc" : "tv")}:colorspace={(hd ? "bt709" : "smpte170m")}";
            Log.Write($"colour check on {d.Gpu}: white {white}, red {red} -> {res}");
        }
        catch (Exception e) { if (!stop.IsCancellationRequested) Log.Write("colour check: " + e.Message); return res; } // not remembered, so the next start checks again
        finally { try { File.Delete(tmp); } catch { } }
        return colors[d.Gpu] = res;
    }

    /// Right after extracting or updating, Windows' virus scanner reads all of ffmpeg before letting it run. That can take longer
    /// than a stuck encoder is given, so get it over with before any encoder is judged.
    void WarmUp(CancellationToken stop)
    {
        if (warm) return; double t0 = Clock.Now;
        try
        {
            var job = Ffmpeg.Run(new[] { "-loglevel", "error", "-f", "lavfi", "-i", "nullsrc=s=16x16:d=0.1", "-f", "null", "-" }, null, stop);
            if (Task.WaitAny(new Task[] { job }, 3000) < 0) Show(RecState.Starting, "The first start takes a little longer", stop);
            job.GetAwaiter().GetResult(); warm = true; if (Clock.Now - t0 > 3) Log.Write($"first start of ffmpeg took {Clock.Now - t0:F0} s");
        }
        catch (Exception e) { if (!stop.IsCancellationRequested) Log.Write("first start of ffmpeg: " + e.Message); }
    }

    void Loop(CancellationToken stop)
    {
        int idx = 0, fails = 0, faults = 0, rounds = 0; bool patient = false;
        Show(RecState.Starting, "", stop); WarmUp(stop); Show(RecState.Starting, "", stop);
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var d = Displays.Pick(s.Display, monitor);
                if (d == null) { Show(RecState.Error, "No display found", stop); Pause(5000, stop); continue; }
                Display = d;
                var (w, h) = Size = OutputSize(s.Height, d.W, d.H);
                int rate = s.Bitrate(w, h);
                Buffer.ToDisk = UsesDisk(s, rate);

                var list = Candidates(d, w, h, rate);
                string key = $"{d.Gpu}|{s.Codec}|{s.Encoder}";
                if (goodKey == key && fails < 5) { int k = list.FindIndex(c => c.Name == goodName); if (k >= 0) idx = k; }
                if (idx >= list.Count)
                {
                    // Every encoder failed. Starting programs over and over would only stress a struggling driver, so slow down.
                    idx = 0; fails = 0; goodKey = "";
                    Show(RecState.Error, "Screen capture could not start. Trying again.", stop); if (Pause(Math.Min(60_000, 4000 << Math.Min(rounds++, 4)), stop)) rounds = 0;
                    continue;
                }
                var cand = list[idx];
                var (frames, log, ran, capture, stalled) = RunOnce(d, cand, w, h, rate, patient ? 30 : 11, stop);
                if (stop.IsCancellationRequested) return;
                Restarts++;
                Log.Write($"capture ended after {ran:F1}s, {frames} frames, {cand.Name}: {log}");
                if (frames > 0)
                {
                    goodKey = key; goodName = cand.Name; fails = ran > 5 ? 0 : fails + 1; faults = rounds = 0; patient = false;
                    Pause(fails == 0 ? 100 : fails <= 3 ? 400 * fails : Math.Min(30_000, 400 << Math.Min(fails - 1, 7)), stop);
                }
                else
                {
                    // Neither a picture nor a complaint: more likely a very busy PC than a bad encoder. Give it more time once.
                    if (stalled && !patient) { patient = true; continue; }
                    fails++;
                    // Capture failures (lock screen, UAC prompt, display switch) are temporary; encoder failures are not.
                    if (!capture || fails % 12 == 0) idx++;
                    if (!capture) { Pause(100, stop); continue; }
                    // Windows lets four programs record the screen at a time.
                    Show(RecState.Starting, log.Contains("Too many open duplication") ? "Too many apps are recording the screen. Close one of them." : "Waiting for the display", stop);
                    if (Pause(++faults <= 3 ? 500 : Math.Min(15_000, 500 << Math.Min(faults - 3, 5)), stop)) faults = 0;
                }
            }
            catch (Exception e)
            {
                if (stop.IsCancellationRequested) return; Log.Write("recorder: " + (e is IOException ? e.Message : e));
                Show(RecState.Error, e.Message, stop); if (Pause(Math.Min(60_000, 5000 << Math.Min(rounds++, 4)), stop)) rounds = 0;
            }
        }
    }

    (long frames, string log, double ran, bool captureFault, bool stalled) RunOnce(DisplayInfo d, Candidate c, int w, int h, int rate, double patience, CancellationToken stop)
    {
        // Tag the colours the GPU really produced.
        string tags = c.Filter.StartsWith("scale_d3d11") ? GpuColor(d, stop) : "range=tv:colorspace=bt709";
        if (stop.IsCancellationRequested) return default;
        // ddagrab numbers its pictures, and fsync lets one through whenever a beat arrives (see Beat). At "1000 fps" ddagrab is always late, so
        // it never sleeps and grabs the moment it is asked. The fps filter only tells the encoder the frame rate.
        var beat = this.beat = new Beat(s.Fps);
        string filter = $"ddagrab=output_idx={d.Output}:framerate=1000:draw_mouse={(s.ShowCursor ? 1 : 0)},setpts=N,fsync=file=pipe\\\\:0,fps={s.Fps}," +
            $"{c.Filter},setparams={tags}:color_primaries=bt709:color_trc=bt709[v]";
        var args = new List<string> { "-hide_banner", "-nostats", "-nostdin", "-loglevel", "warning",
            "-init_hw_device", $"d3d11va=dx:{d.Adapter}", "-filter_hw_device", "dx", "-filter_complex", filter, "-map", "[v]",
            "-fps_mode", "passthrough", "-enc_time_base", "1:90000", "-c:v", c.Encoder };
        args.AddRange(c.Opts);
        args.AddRange(new[] { "-muxdelay", "0", "-muxpreload", "0", "-flush_packets", "1", "-f", "mpegts", "pipe:1" });

        double t0 = Clock.Now, last = t0 + patience - 5; long f0 = Buffer.Frames; bool fault = false, stalled = false;
        var err = new Queue<string>();
        using var p = Ffmpeg.StartCapture(args, out var beats);
        proc = p; if (stop.IsCancellationRequested) Kill(p);
        p.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (err)
            {
                if (e.Data.Contains("ddagrab") || e.Data.Contains("DXGI") || e.Data.Contains("uplicat")) fault = true;
                err.Enqueue(e.Data); if (err.Count > 12) err.Dequeue();
            }
        };
        p.BeginErrorReadLine();
        Buffer.BeginSession($"{c.Encoder} {w}x{h} {s.Fps} {rate}", beat.Label);
        var pacer = new Thread(() => beat.Run(beats, stop)) { IsBackground = true, Name = "beat" }; pacer.Start();
        using var dog = new Timer(_ => { if (Clock.Now - Volatile.Read(ref last) > 5) { stalled = true; Log.Write("capture stalled, restarting"); Kill(p); } }, null, 1000, 1000);
        var buf = new byte[188 * 512]; var so = p.StandardOutput.BaseStream; int n; bool announced = false, settled = false;
        try
        {
            while (!stop.IsCancellationRequested && (n = so.Read(buf, 0, buf.Length)) > 0)
            {
                Buffer.Write(buf, n);
                if (announced)
                {
                    Volatile.Write(ref last, Clock.Now);
                    if (!settled && Clock.Now > t0 + 5) { settled = true; try { Ram.Release(p.Handle); } catch (InvalidOperationException) { } } // most of ffmpeg is only needed to start
                    continue;
                }
                if (Buffer.Frames - f0 <= 2) continue;
                announced = true; Volatile.Write(ref last, Clock.Now); Encoder = c.Name;
                Log.Write($"recording {d.Device} on {d.Gpu} at {w}x{h} {s.Fps}fps {rate / 1e6:F1} Mbps, {c.Name}");
                if (State == RecState.Running) Changed?.Invoke(); else Show(RecState.Running, "", stop);
            }
        }
        catch (IOException) { }
        Kill(p); bool gone = p.WaitForExit(3000); if (proc == p) proc = null; if (this.beat == beat) this.beat = null;
        pacer.Join(1000); beats.Dispose();
        if (beat.Skipped > s.Fps) Log.Write($"left out {beat.Skipped} frames to keep up");
        if (gone && Buffer.Frames == f0 && Ffmpeg.Refused(p.ExitCode) is { } why) throw new IOException(why);
        lock (err) return (Buffer.Frames - f0, string.Join(" / ", err), Clock.Now - t0, fault, stalled);
    }
}
