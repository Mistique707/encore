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
    AudioSource? pc, mic; volatile AudioTrack? pcTrack, micTrack;
    readonly System.Threading.Timer tick; readonly SemaphoreSlim saving = new(1); readonly object L = new();
    string recKey = "", pcKey = "", micKey = "", trackKey = "", voiceKey = ""; IntPtr recMonitor; double lastTrigger = -10, nextHealth = 60; bool disposed;
    readonly HashSet<string> pauses = new(); readonly Hiccup hiccup = new(); int hiccups;

    public event Action? Changed;                       // any status change
    public event Action<double>? Clipping;              // trigger accepted
    public event Action<ClipSaved>? Saved;
    public event Action<string>? Failed;
    public event Action<string>? VoiceStatus;
    public event Action<bool>? SwitchAsked;             // "start clipping" / "stop clipping" was said
    public volatile bool TestVoice;                     // voice page: react, but do nothing
    public Action<VoiceCommand>? VoiceHeard;

    public string PcError => S.PcAudio && pc != null ? pc.Error : "";
    public string MicError => mic != null ? mic.Error : "";
    public string MicName => mic?.DeviceName ?? "";
    public bool Buffering => Recorder.State == RecState.Running;
    public bool WaitingForGame => S.BufferOn && S.When == RecordWhen.InGames && Games.Current == null;
    public bool Paused { get { lock (pauses) return pauses.Count > 0; } }
    int pending; public int Pending => Volatile.Read(ref pending);

    public Engine(Settings s)
    {
        S = s;
        Recorder.Changed += () => Changed?.Invoke();
        Ffmpeg.NoThrottle(System.Diagnostics.Process.GetCurrentProcess().Handle);
        tick = new(_ => Tick(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public void Start() { Apply(S); tick.Change(1000, 1000); }

    int ticking, sleepTicks;
    void Tick()
    {
        if (Interlocked.Exchange(ref ticking, 1) == 1) return;
        try
        {
            if (disposed) return;
            bool asleep; lock (pauses) asleep = pauses.Contains("asleep");
            if (!asleep) sleepTicks = 0; else if (++sleepTicks > 60) Pause("asleep", false); // Windows never said it woke up, yet here we are
            if (!Paused && Games.Poll(S)) { Log.Write("game: " + (Games.Current is { } g ? g.Name + (g.Sure ? "" : " (full-screen app)") : "none")); lock (L) Sync(); Changed?.Invoke(); }
            hiccup.Count(); if (Recorder.TakeStumble() is { Late: < 10, Held: < 10 } s && ++hiccups <= 4) Log.Write(hiccup.Describe(s)); // a PC that cannot keep up must not fill the log, and one that slept is no hiccup
            if (Clock.Now > nextHealth) { nextHealth = Clock.Now + 900; hiccups = 0; Log.Write("health: " + Health()); }
        }
        catch (Exception e) { Log.Write("tick: " + e); }
        finally { ticking = 0; }
    }

    /// One line that shows whether anything is growing. Goes to the log every 15 minutes.
    public string Health()
    {
        using var p = System.Diagnostics.Process.GetCurrentProcess();
        return $"{Ram.InUse(p.Handle)} MB in RAM, {p.PrivateMemorySize64 >> 20} reserved ({GC.GetTotalMemory(false) >> 20} managed), {p.HandleCount} handles, {p.Threads.Count} threads, buffer {Recorder.Buffer.Usage.ramBytes >> 20} MB, recorder {Recorder.Memory}, {Recorder.Restarts} capture restarts, {Recorder.Pace}{(Hiccup.OnBattery ? ", on battery" : "")}";
    }

    /// Stops capture and microphone while the PC is locked or asleep: there is nothing to record, and drivers get to rest.
    public void Pause(string why, bool on)
    {
        lock (pauses) if (!(on ? pauses.Add(why) : pauses.Remove(why))) return;
        Log.Write($"{(on ? "paused" : "resumed")}: {why}"); lock (L) Sync(); Changed?.Invoke();
    }

    public (float pc, float mic) Levels() => (pc?.TakePeak() ?? 0, mic?.TakePeak() ?? 0);

    /// Applies new settings; only the parts that actually changed are restarted.
    public void Apply(Settings s) { lock (L) { S = s; Sync(); } Changed?.Invoke(); }

    void Sync()
    {
        if (disposed) return;
        bool awake = !Paused, on = awake && S.BufferOn && (S.When == RecordWhen.Always || Games.Current != null);
        var monitor = S.Display == "" ? Games.Current?.Monitor ?? recMonitor : IntPtr.Zero;
        // Compare by display, not by game, so starting a game on the same screen keeps the buffer.
        string rk = !on ? "" : string.Join('|', S.ClipSeconds, S.ExtraSeconds, S.Height, S.Fps, S.Quality, S.CustomMbps, S.Codec, S.Encoder, Displays.Pick(S.Display, monitor)?.Device, S.ShowCursor, S.Storage);

        double keep = S.ClipSeconds + S.ExtraSeconds + 10;
        bool wantPc = on && S.PcAudio, clipMic = on && S.MicAudio, wantMic = clipMic || awake && S.Voice;
        string vk = S.Voice ? $"{S.WakeName}|{S.Command}|{(S.VoiceSwitch ? S.StopCommand + "|" + S.StartCommand : "")}|{S.Sensitivity}" : "";

        if (vk != voiceKey)
        {
            voiceKey = vk; var old = Voice; Voice = null; old?.Dispose();
            if (S.Voice)
            {
                var v = new VoiceListener(S.WakeName, S.Phrases(), S.Sensitivity);
                v.Triggered += (cmd, len) =>
                {
                    if (TestVoice) VoiceHeard?.Invoke(cmd);
                    else if (cmd == VoiceCommand.Clip) Trigger(S.CutCommand ? Clock.Now - len - 0.4 : Clock.Now, true);
                    else SwitchAsked?.Invoke(cmd == VoiceCommand.Start);
                };
                v.Status += m => { VoiceStatus?.Invoke(m); Changed?.Invoke(); };
                Voice = v;
            }
        }
        // The streams stay open when only the tracks change, so turning clipping on and off does not reopen the microphone.
        string tk = $"{keep}|{wantPc}|{clipMic}", pk = wantPc ? "on|" + S.OutputDevice : "", mk = wantMic ? "on|" + S.MicDevice : "";
        if (tk != trackKey) { trackKey = tk; pcTrack = wantPc ? new(2, keep) : null; micTrack = clipMic ? new(1, keep) : null; }
        if (pk != pcKey) { pcKey = pk; pc?.Dispose(); pc = wantPc ? new(true, S.OutputDevice, 2, (at, d) => pcTrack?.Write(at, d)) : null; }
        if (mk != micKey) { micKey = mk; mic?.Dispose(); mic = wantMic ? new(false, S.MicDevice, 1, (at, d) => { micTrack?.Write(at, d); Voice?.Feed(d); }) : null; }
        if (rk != recKey)
        {
            recKey = rk; recMonitor = monitor;
            if (on) Recorder.Start(S, monitor);
            else { Recorder.Stop(); GC.Collect(2, GCCollectionMode.Aggressive, true, true); } // hand the video's memory back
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
        if (Recorder.State == RecState.Off) { Failed?.Invoke(WaitingForGame ? "Waiting for a game to start" : S.Voice && S.VoiceSwitch ? $"Clipping is off. Say \"Hey {S.WakeName}, {Settings.First(S.StartCommand)}\"" : "Clipping is off"); return; }
        if (Pending >= 4) { Failed?.Invoke("Still saving your last clips"); return; }
        // Not on the caller's thread: someone who quits right after pressing the key makes the UI thread wait for this very clip.
        Interlocked.Increment(ref pending); Task.Run(() => SaveAsync(end, voice));
    }

    async Task SaveAsync(double end, bool voice)
    {
        var s = S;
        try
        {
            Clipping?.Invoke(s.ExtraSeconds); Changed?.Invoke();
            double start = end - s.ClipSeconds;
            if (s.ExtraSeconds > 0 && !(voice && s.CutCommand)) end += s.ExtraSeconds;
            // Let the encoder pipeline deliver the last frames and audio packets.
            double limit = end + 2;
            while ((Recorder.Buffer.LastPts < end || Clock.Now < end + 0.15) && Clock.Now < limit) await Task.Delay(20);
            AudioTrack? pt = pcTrack, mt = micTrack; string game = Games.Current?.Name ?? "Desktop";
            using var snap = Recorder.Buffer.Take(start, end);
            if (snap == null || Math.Min(end, snap.End) - snap.Start < 1.5) { Failed?.Invoke("Nothing recorded yet. Try again in a few seconds."); return; }
            double dur = Math.Min(end, snap.End + 1.0 / s.Fps) - snap.Start;
            // The sound goes to disk right away: it would be overwritten while waiting for an earlier clip to finish.
            string id = Path.Combine(Paths.Temp, Guid.NewGuid().ToString("N")); string? wp = pt == null ? null : id + "p.wav", wm = mt == null ? null : id + "m.wav";
            try
            {
                await Task.Run(() => { if (wp != null) pt!.Save(wp, snap.Start, dur); if (wm != null) mt!.Save(wm, snap.Start, dur); });
                await saving.WaitAsync();
                string path; try { path = await ClipWriter.Write(s, snap, dur, wp, wm, game); } finally { saving.Release(); }
                Log.Write($"saved {path} ({dur:F1}s)");
                Saved?.Invoke(new(path, dur, game));
            }
            finally { foreach (var f in new[] { wp, wm }) if (f != null) try { File.Delete(f); } catch { } }
        }
        catch (Exception e) { Log.Write("clip failed: " + e); Failed?.Invoke("Clip could not be saved: " + e.Message); }
        finally { Interlocked.Decrement(ref pending); Changed?.Invoke(); }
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

    /// The folder for a new clip. Clips that exist already are never moved.
    public static string Dir(Settings s, string game) => s.SeparateByGame ? Path.Combine(s.Folder, SafeName(game)) : s.Folder;

    static string Vol(int percent) => (percent / 100.0).ToString("0.##", CultureInfo.InvariantCulture);

    public static async Task<string> Write(Settings s, Snapshot snap, double dur, string? pcWav, string? micWav, string game)
    {
        string g = SafeName(game), dir = Dir(s, game); Directory.CreateDirectory(dir);
        var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dir))!);
        if (drive.IsReady && drive.AvailableFreeSpace < 1_000_000_000) throw new IOException("less than 1 GB free on " + drive.Name);
        string final = Unique(Path.Combine(dir, $"{g} {DateTime.Now:yyyy-MM-dd HH-mm-ss}.mp4")), part = final + ".part";
        try
        {
            var a = new List<string> { "-loglevel", "error", "-f", "mpegts", "-i", "pipe:0" };
            int n = 1, ip = 0, im = 0;
            if (pcWav != null) { a.AddRange(new[] { "-i", pcWav }); ip = n++; }
            if (micWav != null) { a.AddRange(new[] { "-i", micWav }); im = n++; }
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
            a.AddRange(new[] { "-metadata", "title=" + game, "-metadata", "comment=Encore", "-movflags", "+faststart", "-f", "mp4", "-y", part });
            var (code, err) = await Ffmpeg.Run(a, snap.CopyTo);
            if (code != 0 || !File.Exists(part) || new FileInfo(part).Length < 1000) throw new IOException("video writer error. " + err.Trim());
            File.Move(part, final);
            return final;
        }
        finally { try { File.Delete(part); } catch { } }
    }
}
