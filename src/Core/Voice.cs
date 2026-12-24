using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;
using Vosk;
namespace Encore;

enum VoiceCommand { Clip, Stop, Start }

/// Offline wake-phrase detector. A cheap level gate runs all the time; the speech model only runs while
/// someone is actually talking. Nothing is stored or sent anywhere.
sealed class VoiceListener : IDisposable
{
    // Sound-alikes the recogniser may pick instead, so near misses are not forced into a real phrase.
    const string Decoys = "echo uncle keep flipped flip corey nova anchor and corner core on";
    const int Rate = 16000, Step = Rate / 10;

    readonly BlockingCollection<short[]> queue = new(200);
    readonly Thread thread; readonly List<(VoiceCommand cmd, string text, string[] words)> phrases = new(); readonly string wake; readonly string[] wakeWords; readonly Sensitivity sens;
    volatile bool stop;

    /// (what was said, phrase duration in seconds)
    public event Action<VoiceCommand, double>? Triggered;
    public event Action<string>? Status;
    public bool Ready { get; private set; }
    public string Error { get; private set; } = "";
    public bool Hearing { get; private set; }

    static readonly object ModelLock = new(); static Model? model; static int users;

    public VoiceListener(string wakeName, IEnumerable<(VoiceCommand cmd, string text)> commands, Sensitivity s)
    {
        wake = "hey " + Normalize(wakeName); wakeWords = wake.Split(' ');
        foreach (var (cmd, text) in commands) { string t = Normalize(text); if (t != "" && !phrases.Any(p => p.text == t)) phrases.Add((cmd, t, t.Split(' '))); }
        sens = s; thread = new Thread(Loop) { IsBackground = true, Name = "voice" };
        thread.Start();
    }

    public static string Normalize(string s) =>
        string.Join(' ', new string(s.ToLowerInvariant().Select(c => char.IsLetter(c) || c == '\'' ? c : ' ').ToArray()).Split(' ', StringSplitOptions.RemoveEmptyEntries));

    static Model Acquire()
    {
        lock (ModelLock)
        {
            // Relative path: the native library cannot open paths with non-English characters.
            // The maths library otherwise reserves tens of MB for every CPU thread (over 1 GB on a 32-thread PC).
            if (model == null) { Environment.SetEnvironmentVariable("OPENBLAS_NUM_THREADS", "1"); Vosk.Vosk.SetLogLevel(-1); Directory.SetCurrentDirectory(Paths.Root); if (!File.Exists("voice/am/final.mdl")) throw new FileNotFoundException("The voice folder is missing. Extract the whole zip again."); LoadWithOneThread(); model = new Model("voice"); }
            users++; return model;
        }
    }
    /// The speech library loads its model with 8 threads, and the maths library reserves 128 MB, for good, for each of them that happens to calculate
    /// at the same time as another. By chance, that was 550 MB to over 1 GB in all. With one thread it is always 280 MB, and loading takes no longer.
    static void LoadWithOneThread()
    {
        if (NativeLibrary.TryLoad("libvosk", typeof(Model).Assembly, null, out var lib) && NativeLibrary.TryGetExport(lib, "_ZN5kaldi13g_num_threadsE", out var n) && Marshal.ReadInt32(n) == 8) Marshal.WriteInt32(n, 1);
    }
    static void ReleaseModel() { lock (ModelLock) if (--users == 0) { model!.Dispose(); model = null; } }

    /// Words the speech model does not know (it could never hear them). Empty means the phrase is usable.
    public static List<string> UnknownWords(string text)
    {
        var words = Normalize(text).Split(' ', StringSplitOptions.RemoveEmptyEntries); var m = Acquire();
        try { return words.Where(w => m.FindWord(w) < 0).ToList(); } finally { ReleaseModel(); }
    }

    // 3:1 decimation from the 48 kHz microphone stream with a windowed-sinc low-pass filter.
    static readonly float[] Fir = MakeFir();
    static float[] MakeFir()
    {
        const int n = 48; var h = new float[n]; double sum = 0;
        for (int i = 0; i < n; i++)
        {
            double x = i - (n - 1) / 2.0, v = Math.Sin(2 * Math.PI * 7000 / 48000 * x) / (Math.PI * x) * (0.54 - 0.46 * Math.Cos(2 * Math.PI * i / (n - 1)));
            h[i] = (float)v; sum += v;
        }
        for (int i = 0; i < n; i++) h[i] /= (float)sum;
        return h;
    }
    readonly float[] hist = new float[48]; int histPos, phase, outCount; short[] outBuf = new short[Step];

    /// Feed 48 kHz mono PCM. Never blocks the audio thread.
    public void Feed(ReadOnlySpan<short> pcm)
    {
        if (!Ready) return;
        foreach (var s in pcm)
        {
            hist[histPos] = s; histPos = (histPos + 1) % 48;
            if (++phase < 3) continue;
            phase = 0; float a = 0; for (int i = 0, k = histPos; i < 48; i++) { a += hist[k] * Fir[i]; if (++k == 48) k = 0; }
            outBuf[outCount++] = (short)Math.Clamp(a, -32768, 32767);
            if (outCount == Step) { queue.TryAdd(outBuf); outBuf = new short[Step]; outCount = 0; }
        }
    }

    string Grammar()
    {
        // The parts on their own are in here too: they are heard for what they are instead of being forced into a whole phrase.
        var g = phrases.Select(p => $"{wake} {p.text}").Concat(phrases.Select(p => p.text)).Append(wake).Append("[unk]").ToList();
        if (sens != Sensitivity.Relaxed) { var used = phrases.SelectMany(p => p.words).Concat(wakeWords).ToHashSet(); g.AddRange(Decoys.Split(' ').Where(d => !used.Contains(d))); }
        return JsonSerializer.Serialize(g, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    void Loop()
    {
        Model m;
        try { m = Acquire(); }
        catch (Exception e) { Error = e is FileNotFoundException ? e.Message : "Speech engine failed to load"; Log.Write("voice: " + e); Status?.Invoke(Error); return; }
        try
        {
            var bad = wakeWords.Concat(phrases.SelectMany(p => p.words)).FirstOrDefault(w => m.FindWord(w) < 0);
            if (bad != null) { Error = $"The voice engine does not know the word \"{bad}\". Pick another one on the Voice page."; Status?.Invoke(Error); return; }
            using var rec = new VoskRecognizer(m, Rate, Grammar()); rec.SetWords(true);
            Ready = true; Status?.Invoke("");
            var pre = new Queue<short[]>(); double floor = 80; int quiet = 0; bool open = false;
            while (!stop)
            {
                if (!queue.TryTake(out var b, 250)) { if (open) { open = Hearing = false; rec.Reset(); } continue; }
                now++;
                // Loudest 20 ms slice decides whether there may be speech in this 100 ms block.
                double loud = 0, soft = double.MaxValue;
                for (int i = 0; i < Step; i += 320) { double e = 0; for (int j = i; j < i + 320; j++) e += b[j] * (double)b[j]; e = Math.Sqrt(e / 320); loud = Math.Max(loud, e); soft = Math.Min(soft, e); }
                floor = soft < floor ? floor * 0.7 + soft * 0.3 : Math.Min(floor * 1.01, 1500);
                bool speech = loud > Math.Max(60, floor * 2.2);
                if (!open)
                {
                    pre.Enqueue(b); if (pre.Count > 7) pre.Dequeue();
                    if (!speech) continue;
                    open = Hearing = true; quiet = hits = 0; bool fired = false;
                    while (pre.Count > 0 && !fired) fired = Recognize(rec, pre.Dequeue());
                    pre.Clear(); continue;
                }
                Recognize(rec, b);
                quiet = speech ? 0 : quiet + 1;
                if (quiet >= 9) { Evaluate(rec.FinalResult()); rec.Reset(); open = Hearing = false; hits = 0; }
            }
        }
        catch (Exception e) { Error = "Voice stopped: " + e.Message; Log.Write("voice: " + e); Status?.Invoke(Error); }
        finally { Ready = false; ReleaseModel(); }
    }

    int hits; string hitText = "";
    int now, wakeAt = -1000; double wakeConf; // in blocks of 100 ms

    /// "Hey Encore ... clip that": with a pause in between, the engine hears two sentences. They still belong together.
    bool Woken => now - wakeAt < 35;

    /// Returns true if a phrase fired.
    bool Recognize(VoskRecognizer rec, short[] b)
    {
        if (rec.AcceptWaveform(b, b.Length)) { hits = 0; return Evaluate(rec.Result()); }
        // React while the phrase is still in the air instead of waiting for the end-of-sentence pause.
        string partial = rec.PartialResult(); var p = phrases.FirstOrDefault(p => partial.Contains($"{wake} {p.text}") || Woken && partial.Contains('"' + p.text));
        if (p.text == null) { hits = 0; return false; }
        hits = p.text == hitText ? hits + 1 : 1; hitText = p.text;
        // The engine guesses a word before it is finished ("clipp-"). Give longer last words the time to end.
        if (hits < 2 + Math.Max(0, (p.words[^1].Length - 3) / 2)) return false;
        hits = 0; bool ok = Evaluate(rec.FinalResult()); rec.Reset(); return ok;
    }

    bool Evaluate(string json)
    {
        using var d = JsonDocument.Parse(json);
        if (!d.RootElement.TryGetProperty("result", out var arr)) return false;
        var words = arr.EnumerateArray().Select(e => (w: e.GetProperty("word").GetString()!, c: e.GetProperty("conf").GetDouble(), s: e.GetProperty("start").GetDouble(), e: e.GetProperty("end").GetDouble())).ToList();
        bool Has(int at, string[] what) => at >= 0 && at + what.Length <= words.Count && words.Skip(at).Take(what.Length).Select(x => x.w).SequenceEqual(what);
        for (int i = Woken ? -wakeWords.Length : 0; i < words.Count; i++)
            foreach (var p in phrases)
            {
                bool split = i == -wakeWords.Length; if (!split && !Has(i, wakeWords) || !Has(i + wakeWords.Length, p.words)) continue;
                var said = words.GetRange(i + wakeWords.Length, p.words.Length); var name = split ? new() : words.GetRange(i + 1, wakeWords.Length - 1);
                double conf = Math.Min(said.Min(x => x.c), split ? wakeConf : name.Min(x => x.c)), need = sens switch { Sensitivity.Relaxed => 0.3, Sensitivity.Strict => 0.9, _ => 0.5 };
                double len = split ? (now - wakeAt) / 10.0 + 1.2 : said[^1].e - words[i].s;
                bool ok = conf >= need && len is > 0.45 and < 5; wakeAt = -1000;
                Log.Write($"voice: heard {p.cmd.ToString().ToLowerInvariant()}, confidence {conf:F2}, {len:F1}s, {(ok ? "accepted" : "rejected")}");
                if (ok) Triggered?.Invoke(p.cmd, len); else Status?.Invoke("Heard something close, but not clearly enough");
                return ok;
            }
        int end = words.Count - wakeWords.Length;
        if (Has(end, wakeWords)) { wakeAt = now; wakeConf = words.Skip(end + 1).Min(x => x.c); }
        return false;
    }

    public void Dispose() { stop = true; if (Thread.CurrentThread != thread) thread.Join(3000); }
}
