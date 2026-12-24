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
    public long CaptureMb { get { try { var p = proc; if (p == null) return 0; p.Refresh(); return p.PrivateMemorySize64 >> 20; } catch { return 0; } } }
    public event Action? Changed;

    Thread? thread; volatile bool stop; volatile Process? proc; Settings s = new(); IntPtr monitor;
    readonly ManualResetEventSlim wake = new();
    string goodKey = "", goodName = "";

    void Set(RecState st, string err = "") { if (State == st && Error == err) return; State = st; Error = err; Changed?.Invoke(); }

    public void Start(Settings settings, IntPtr monitorHint)
    {
        Stop();
        s = settings.Copy(); monitor = monitorHint; stop = false; wake.Reset();
        Buffer.KeepSeconds = s.ClipSeconds + s.ExtraSeconds + 6;
        thread = new Thread(Loop) { IsBackground = true, Name = "recorder", Priority = ThreadPriority.AboveNormal };
        thread.Start();
    }

    public void Stop()
    {
        stop = true; wake.Set(); Kill(); thread?.Join(5000); thread = null;
        Buffer.Clear(); Set(RecState.Off);
    }

    void Kill() { try { proc?.Kill(); } catch { } }

    /// The display setup changed: try again now instead of waiting out the current pause.
    public void Nudge() { if (State is RecState.Starting or RecState.Error) wake.Set(); }

    /// Returns early (and true) after Nudge or Stop.
    bool Pause(int ms) { bool woken = wake.Wait(ms); if (woken && !stop) wake.Reset(); return woken; }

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
    static string GpuColor(DisplayInfo d)
    {
        if (colors.TryGetValue(d.Gpu, out var known)) return known;
        string tmp = Path.Combine(Paths.Temp, Guid.NewGuid().ToString("N") + ".raw"), res = "range=tv:colorspace=bt709";
        try
        {
            var (code, err) = Ffmpeg.Run(new[] { "-loglevel", "error", "-init_hw_device", $"d3d11va=dx:{d.Adapter}", "-filter_hw_device", "dx", "-filter_complex",
                "color=c=white:s=640x360[a];color=c=0xC8283C:s=640x360[b];[a][b]hstack,format=bgra,hwupload,scale_d3d11=640:360:format=nv12,hwdownload,format=nv12[v]",
                "-map", "[v]", "-frames:v", "1", "-f", "rawvideo", "-y", tmp }).GetAwaiter().GetResult();
            var b = code == 0 ? File.ReadAllBytes(tmp) : Array.Empty<byte>();
            if (b.Length < 640 * 360) { Log.Write("colour check failed: " + err.Trim()); return res; }
            int white = b[640 * 180 + 160], red = b[640 * 180 + 480]; bool full = white > 245;
            bool hd = full ? red < 83 : red < 87; // BT.709 gives 76 / 81, BT.601 gives 90 / 93
            res = $"range={(full ? "pc" : "tv")}:colorspace={(hd ? "bt709" : "smpte170m")}";
            Log.Write($"colour check on {d.Gpu}: white {white}, red {red} -> {res}");
        }
        catch (Exception e) { Log.Write("colour check: " + e.Message); return res; } // not remembered, so the next start checks again
        finally { try { File.Delete(tmp); } catch { } }
        return colors[d.Gpu] = res;
    }

    void Loop()
    {
        int idx = 0, fails = 0, faults = 0, rounds = 0;
        while (!stop)
        {
            try
            {
                var d = Displays.Pick(s.Display, monitor);
                if (d == null) { Set(RecState.Error, "No display found"); Pause(5000); continue; }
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
                    Set(RecState.Error, "Screen capture could not start. Trying again."); if (Pause(Math.Min(60_000, 4000 << Math.Min(rounds++, 4)))) rounds = 0;
                    continue;
                }
                var cand = list[idx];
                if (State is not (RecState.Running or RecState.Error)) Set(RecState.Starting);

                var (frames, log, ran, capture) = RunOnce(d, cand, w, h, rate);
                if (stop) return;
                Restarts++;
                Log.Write($"capture ended after {ran:F1}s, {frames} frames, {cand.Name}: {log}");
                if (frames > 0)
                {
                    goodKey = key; goodName = cand.Name; fails = ran > 5 ? 0 : fails + 1; faults = rounds = 0;
                    Pause(fails == 0 ? 100 : fails <= 3 ? 400 * fails : Math.Min(30_000, 400 << Math.Min(fails - 1, 7)));
                }
                else
                {
                    fails++;
                    // Capture failures (lock screen, UAC prompt, display switch) are temporary; encoder failures are not.
                    if (!capture || fails % 12 == 0) idx++;
                    if (!capture) { Pause(100); continue; }
                    // Windows lets four programs record the screen at a time.
                    Set(RecState.Starting, log.Contains("Too many open duplication") ? "Too many apps are recording the screen. Close one of them." : "Waiting for the display");
                    if (Pause(++faults <= 3 ? 500 : Math.Min(15_000, 500 << Math.Min(faults - 3, 5)))) faults = 0;
                }
            }
            catch (Exception e) { Log.Write("recorder: " + e); Set(RecState.Error, e.Message); Pause(5000); }
        }
    }

    (long frames, string log, double ran, bool captureFault) RunOnce(DisplayInfo d, Candidate c, int w, int h, int rate)
    {
        string epoch = Clock.EpochUs().ToString(CultureInfo.InvariantCulture);
        // 1. Stamp frames with our own clock so audio lines up exactly, whatever the start-up delay was. The offset is a
        //    whole number of frames so that 2. the fps filter gets samples centred on its grid and outputs steady timing.
        // 3. Tag the colours the GPU really produced. 4. Load the 1 ms timer plugin (see native/encore_timer.c).
        string tags = c.Filter.StartsWith("scale_d3d11") ? GpuColor(d) : "range=tv:colorspace=bt709";
        string filter = $"ddagrab=output_idx={d.Output}:framerate={s.Fps}:draw_mouse={(s.ShowCursor ? 1 : 0)}," +
            $"setpts='if(eq(N,0),st(0,round((RTCTIME-{epoch})/1000000*{s.Fps})/{s.Fps}/TB),0)*0+PTS+ld(0)',fps={s.Fps}," +
            $"{c.Filter},setparams={tags}:color_primaries=bt709:color_trc=bt709[v];" +
            "frei0r_src=size=16x16:framerate=1:filter_name=encore_timer:filter_params=0,trim=end_frame=1,nullsink";
        var args = new List<string> { "-hide_banner", "-nostats", "-nostdin", "-loglevel", "warning",
            "-init_hw_device", $"d3d11va=dx:{d.Adapter}", "-filter_hw_device", "dx", "-filter_complex", filter, "-map", "[v]",
            "-fps_mode", "passthrough", "-enc_time_base", "1:90000", "-c:v", c.Encoder };
        args.AddRange(c.Opts);
        args.AddRange(new[] { "-muxdelay", "0", "-muxpreload", "0", "-flush_packets", "1", "-f", "mpegts", "pipe:1" });

        double t0 = Clock.Now, last = t0 + 6; long f0 = Buffer.Frames; bool fault = false;
        var err = new Queue<string>();
        using var p = Ffmpeg.Start(args, false, true, true);
        proc = p; if (stop) Kill();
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
        Buffer.BeginSession($"{c.Encoder} {w}x{h} {s.Fps} {rate}");
        using var dog = new Timer(_ => { if (Clock.Now - Volatile.Read(ref last) > 5) { Log.Write("capture stalled, restarting"); Kill(); } }, null, 1000, 1000);
        var buf = new byte[188 * 512]; var so = p.StandardOutput.BaseStream; int n; bool announced = false;
        try
        {
            while (!stop && (n = so.Read(buf, 0, buf.Length)) > 0)
            {
                Buffer.Write(buf, n);
                if (announced) { Volatile.Write(ref last, Clock.Now); continue; }
                if (Buffer.Frames - f0 <= 2) continue;
                announced = true; Volatile.Write(ref last, Clock.Now); Encoder = c.Name;
                Log.Write($"recording {d.Device} on {d.Gpu} at {w}x{h} {s.Fps}fps {rate / 1e6:F1} Mbps, {c.Name}");
                if (State == RecState.Running) Changed?.Invoke(); else Set(RecState.Running);
            }
        }
        catch (IOException) { }
        Kill(); p.WaitForExit(3000); proc = null;
        lock (err) return (Buffer.Frames - f0, string.Join(" / ", err), Clock.Now - t0, fault);
    }
}
