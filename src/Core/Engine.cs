using System.Globalization;
namespace Encore;

sealed record ClipSaved(string Path, double Seconds, string Game);

/// Ties capture, audio, voice and clip saving together. Runs without any UI.
sealed class Engine : IDisposable
{
    public Settings S { get; private set; }
    public readonly Recorder Recorder = new();
    public readonly GameDetector Games = new();
    public VoiceListener? Voice { get; private set; }
    AudioSource? pc, mic; AudioTrack? pcTrack, micTrack;
    readonly System.Threading.Timer tick; readonly SemaphoreSlim saving = new(1); readonly object L = new();
    string recKey = "", audioKey = "", voiceKey = ""; IntPtr recMonitor; double lastTrigger = -10; bool disposed;

    public event Action? Changed;                       // any status change
    public event Action<double>? Clipping;              // trigger accepted
    public event Action<ClipSaved>? Saved;
    public event Action<string>? Failed;
    public event Action<string>? VoiceStatus;
    public volatile bool TestVoice;                     // voice page: react, but do not save
    public Action? VoiceHeard;

    public string PcError => S.PcAudio && pc != null ? pc.Error : "";
    public string MicError => mic != null ? mic.Error : "";
    public string MicName => mic?.DeviceName ?? "";
    public bool Buffering => Recorder.State == RecState.Running;
    public bool WaitingForGame => S.BufferOn && S.When == RecordWhen.InGames && Games.Current == null;
    public int Pending { get; private set; }

    public Engine(Settings s)
    {
        S = s;
        Recorder.Changed += () => Changed?.Invoke();
        Ffmpeg.NoThrottle(System.Diagnostics.Process.GetCurrentProcess().Handle);
        tick = new(_ => Tick(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public void Start() { Apply(S); tick.Change(1000, 1000); }

    int ticking;
    void Tick()
    {
        if (Interlocked.Exchange(ref ticking, 1) == 1) return;
        try
        {
            if (!disposed && Games.Poll(S)) { Log.Write("game: " + (Games.Current?.Name ?? "none")); lock (L) Sync(); Changed?.Invoke(); }
        }
        catch (Exception e) { Log.Write("tick: " + e); }
        finally { ticking = 0; }
    }

    public (float pc, float mic) Levels() => (pc?.TakePeak() ?? 0, mic?.TakePeak() ?? 0);

    /// Applies new settings; only the parts that actually changed are restarted.
    public void Apply(Settings s) { lock (L) { S = s; Sync(); } Changed?.Invoke(); }

    void Sync()
    {
        if (disposed) return;
        bool on = S.BufferOn && (S.When == RecordWhen.Always || Games.Current != null);
        var monitor = S.Display == "" ? Games.Current?.Monitor ?? recMonitor : IntPtr.Zero;
        // Compare by display, not by game, so starting a game on the same screen keeps the buffer.
        string rk = !on ? "" : string.Join('|', S.ClipSeconds, S.ExtraSeconds, S.Height, S.Fps, S.Quality, S.CustomMbps, S.Codec, S.Encoder, Displays.Pick(S.Display, monitor)?.Device, S.ShowCursor, S.Storage);

        double keep = S.ClipSeconds + S.ExtraSeconds + 10;
        bool wantPc = on && S.PcAudio, clipMic = on && S.MicAudio, wantMic = clipMic || S.Voice;
        string ak = string.Join('|', keep, wantPc, S.OutputDevice, clipMic, wantMic, S.MicDevice);
        string vk = S.Voice ? $"{S.WakeName}|{S.Command}|{S.Sensitivity}" : "";

        if (vk != voiceKey)
        {
            voiceKey = vk; var old = Voice; Voice = null; old?.Dispose();
            if (S.Voice)
            {
                var v = new VoiceListener(S.WakeName, S.Command, S.Sensitivity);
                v.Triggered += len => { if (TestVoice) VoiceHeard?.Invoke(); else Trigger(S.CutCommand ? Clock.Now - len - 0.4 : Clock.Now, true); };
                v.Status += m => { VoiceStatus?.Invoke(m); Changed?.Invoke(); };
                Voice = v;
            }
        }
        if (ak != audioKey)
        {
            audioKey = ak; pc?.Dispose(); mic?.Dispose(); pc = mic = null; pcTrack = micTrack = null;
            if (wantPc) { var t = pcTrack = new(2, keep); pc = new(true, S.OutputDevice, 2, (at, d) => t.Write(at, d)); }
            if (wantMic)
            {
                var t = clipMic ? micTrack = new(1, keep) : null;
                mic = new(false, S.MicDevice, 1, (at, d) => { t?.Write(at, d); Voice?.Feed(d); });
            }
        }
        if (rk != recKey)
        {
            recKey = rk; recMonitor = monitor;
            if (on) Recorder.Start(S, monitor); else Recorder.Stop();
        }
    }

    /// Save the last N seconds, ending at `end` on the shared clock.
    public void Trigger(double end, bool voice = false)
    {
        lock (saving)
        {
            if (Clock.Now - lastTrigger < 1.5) return; // key bounce, or voice and hotkey together
            lastTrigger = Clock.Now;
        }
        if (Recorder.State == RecState.Off) { Failed?.Invoke(WaitingForGame ? "Waiting for a game to start" : "Clip buffer is off"); return; }
        _ = SaveAsync(end, voice);
    }

    async Task SaveAsync(double end, bool voice)
    {
        var s = S; Clipping?.Invoke(s.ExtraSeconds); Pending++; Changed?.Invoke();
        try
        {
            double start = end - s.ClipSeconds;
            if (s.ExtraSeconds > 0 && !(voice && s.CutCommand)) end += s.ExtraSeconds;
            // Let the encoder pipeline deliver the last frames and audio packets.
            double limit = end + 2;
            while ((Recorder.Buffer.LastPts < end || Clock.Now < end + 0.15) && Clock.Now < limit) await Task.Delay(20);
            AudioTrack? pt = pcTrack, mt = micTrack; string game = Games.Current?.Name ?? "Desktop";
            using var snap = Recorder.Buffer.Take(start, end);
            if (snap == null || Math.Min(end, snap.End) - snap.Start < 1.5) { Failed?.Invoke("Nothing recorded yet. Try again in a few seconds."); return; }
            double dur = Math.Min(end, snap.End + 1.0 / s.Fps) - snap.Start;
            var pcm = pt?.Read(snap.Start, dur); var mcm = mt?.Read(snap.Start, dur);
            await saving.WaitAsync();
            try
            {
                var path = await ClipWriter.Write(s, snap, dur, pcm, mcm, game);
                Log.Write($"saved {path} ({dur:F1}s)");
                Saved?.Invoke(new(path, dur, game));
            }
            finally { saving.Release(); }
        }
        catch (Exception e) { Log.Write("clip failed: " + e); Failed?.Invoke("Clip could not be saved: " + e.Message); }
        finally { Pending--; Changed?.Invoke(); }
    }

    public void Dispose()
    {
        lock (L) { if (disposed) return; disposed = true; tick.Dispose(); Voice?.Dispose(); pc?.Dispose(); mic?.Dispose(); Recorder.Stop(); }
    }
}

static class ClipWriter
{
    public static string SafeName(string s)
    {
        var bad = Path.GetInvalidFileNameChars();
        s = new string(s.Where(c => !bad.Contains(c) && c is not ('™' or '®' or '©')).ToArray()).Trim().TrimEnd('.');
        if (s.Length > 60) s = s[..60].Trim();
        string stem = s.Split('.')[0].ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" || stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsDigit(stem[3])) s = "_" + s;
        return s == "" ? "Desktop" : s;
    }

    public static string Unique(string path)
    {
        string dir = Path.GetDirectoryName(path)!, name = Path.GetFileNameWithoutExtension(path), ext = Path.GetExtension(path);
        for (int i = 2; File.Exists(path); i++) path = Path.Combine(dir, $"{name} ({i}){ext}");
        return path;
    }

    static string Vol(int percent) => (percent / 100.0).ToString("0.##", CultureInfo.InvariantCulture);

    public static async Task<string> Write(Settings s, Snapshot snap, double dur, short[]? pc, short[]? mic, string game)
    {
        string g = SafeName(game), dir = Path.Combine(s.Folder, g); Directory.CreateDirectory(dir);
        var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dir))!);
        if (drive.IsReady && drive.AvailableFreeSpace < 1_000_000_000) throw new IOException("less than 1 GB free on " + drive.Name);
        string final = Unique(Path.Combine(dir, $"{g} {DateTime.Now:yyyy-MM-dd HH-mm-ss}.mp4")), part = final + ".part";
        string id = Guid.NewGuid().ToString("N"), wp = Path.Combine(Paths.Temp, id + "p.wav"), wm = Path.Combine(Paths.Temp, id + "m.wav");
        try
        {
            var a = new List<string> { "-loglevel", "error", "-f", "mpegts", "-i", "pipe:0" };
            int n = 1, ip = 0, im = 0;
            if (pc != null) { Wav.Write(wp, pc, 2, AudioTrack.Rate); a.AddRange(new[] { "-i", wp }); ip = n++; }
            if (mic != null) { Wav.Write(wm, mic, 1, AudioTrack.Rate); a.AddRange(new[] { "-i", wm }); im = n++; }
            const string lim = "alimiter=limit=0.97:level=0", st = "aformat=channel_layouts=stereo";
            string P = $"[{ip}:a]volume={Vol(s.PcVolume)},{st}", M = $"[{im}:a]volume={Vol(s.MicVolume)},{st}";
            bool both = ip > 0 && im > 0, split = both && s.SeparateTracks;
            string? fc = both
                ? split ? $"{P},asplit[p1][p2];{M},asplit[m1][m2];[p1][m1]amix=inputs=2:normalize=0,{lim}[mix];[p2]{lim}[pc];[m2]{lim}[mic]"
                        : $"{P}[p1];{M}[m1];[p1][m1]amix=inputs=2:normalize=0,{lim}[mix]"
                : ip > 0 ? $"{P},{lim}[mix]" : im > 0 ? $"{M},{lim}[mix]" : null;
            if (fc != null) a.AddRange(new[] { "-filter_complex", fc });
            a.AddRange(new[] { "-map", "0:v:0" });
            if (fc != null) a.AddRange(new[] { "-map", "[mix]" });
            if (split) a.AddRange(new[] { "-map", "[pc]", "-map", "[mic]", "-metadata:s:a:0", "title=Mix", "-metadata:s:a:1", "title=PC audio", "-metadata:s:a:2", "title=Microphone" });
            a.AddRange(new[] { "-c:v", "copy", "-c:a", "aac", "-b:a", "192k", "-t", dur.ToString("F3", CultureInfo.InvariantCulture), "-video_track_timescale", "90000" });
            if (snap.Signature.StartsWith("hevc")) a.AddRange(new[] { "-tag:v", "hvc1" });
            a.AddRange(new[] { "-metadata", "title=" + game, "-movflags", "+faststart", "-f", "mp4", "-y", part });
            var (code, err) = await Ffmpeg.Run(a, snap.CopyTo);
            if (code != 0 || !File.Exists(part) || new FileInfo(part).Length < 1000) throw new IOException("video writer error. " + err.Trim());
            File.Move(part, final);
            return final;
        }
        finally { foreach (var f in new[] { wp, wm, part }) try { File.Delete(f); } catch { } }
    }
}
