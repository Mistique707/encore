using System.Collections.Concurrent;
using System.Text.Json;
using Vosk;
namespace Encore;

/// Offline wake-phrase detector. A cheap level gate runs all the time; the speech model only runs while
/// someone is actually talking. Nothing is stored or sent anywhere.
sealed class VoiceListener : IDisposable
{
    // Sound-alikes the recogniser may pick instead, so near misses are not forced into the real phrase.
    const string Decoys = "echo uncle keep flipped flip corey nova anchor and corner core on";
    const int Rate = 16000, Step = Rate / 10;

    readonly BlockingCollection<short[]> queue = new(200);
    readonly Thread thread; readonly string name, command, phrase; readonly Sensitivity sens;
    volatile bool stop;

    /// (phrase duration in seconds)
    public event Action<double>? Triggered;
    public event Action<string>? Status;
    public bool Ready { get; private set; }
    public string Error { get; private set; } = "";
    public bool Hearing { get; private set; }

    static readonly object ModelLock = new(); static Model? model; static int users;

    public VoiceListener(string wakeName, string cmd, Sensitivity s)
    {
        name = Normalize(wakeName); command = Normalize(cmd); phrase = $"hey {name} {command}"; sens = s;
        thread = new Thread(Loop) { IsBackground = true, Name = "voice" };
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
            if (model == null) { Environment.SetEnvironmentVariable("OPENBLAS_NUM_THREADS", "1"); Vosk.Vosk.SetLogLevel(-1); Directory.SetCurrentDirectory(Paths.App); if (!File.Exists("voice/am/final.mdl")) throw new FileNotFoundException("The voice folder is missing. Extract the whole zip again."); model = new Model("voice"); }
            users++; return model;
        }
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
        var g = new List<string> { phrase, "[unk]" };
        if (sens != Sensitivity.Relaxed) { var used = phrase.Split(' '); g.AddRange(Decoys.Split(' ').Where(d => !used.Contains(d))); }
        return JsonSerializer.Serialize(g, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    void Loop()
    {
        Model m;
        try { m = Acquire(); }
        catch (Exception e) { Error = e is FileNotFoundException ? e.Message : "Speech engine failed to load"; Log.Write("voice: " + e); Status?.Invoke(Error); return; }
        try
        {
            var bad = phrase.Split(' ').Where(w => m.FindWord(w) < 0).ToList();
            if (bad.Count > 0) { Error = $"The voice engine does not know the word \"{bad[0]}\". Pick another name."; Status?.Invoke(Error); return; }
            using var rec = new VoskRecognizer(m, Rate, Grammar()); rec.SetWords(true);
            Ready = true; Status?.Invoke("");
            var pre = new Queue<short[]>(); double floor = 80; int quiet = 0, hits = 0; bool open = false;
            while (!stop)
            {
                if (!queue.TryTake(out var b, 250)) { if (open) { open = Hearing = false; rec.Reset(); } continue; }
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
                    while (pre.Count > 0 && !fired) fired = Step1(rec, pre.Dequeue(), ref hits);
                    pre.Clear(); continue;
                }
                Step1(rec, b, ref hits);
                quiet = speech ? 0 : quiet + 1;
                if (quiet >= 9) { Evaluate(rec.FinalResult()); rec.Reset(); open = Hearing = false; hits = 0; }
            }
            Ready = false;
        }
        catch (Exception e) { Error = "Voice stopped: " + e.Message; Log.Write("voice: " + e); Status?.Invoke(Error); }
        finally { Ready = false; ReleaseModel(); }
    }

    /// Returns true if the phrase fired.
    bool Step1(VoskRecognizer rec, short[] b, ref int hits)
    {
        if (rec.AcceptWaveform(b, b.Length)) { hits = 0; return Evaluate(rec.Result()); }
        // React while the phrase is still in the air instead of waiting for the end-of-sentence pause.
        hits = rec.PartialResult().Contains(phrase) ? hits + 1 : 0;
        if (hits < 2) return false;
        hits = 0; bool ok = Evaluate(rec.FinalResult()); rec.Reset(); return ok;
    }

    bool Evaluate(string json)
    {
        using var d = JsonDocument.Parse(json);
        if (!d.RootElement.TryGetProperty("result", out var arr)) return false;
        var words = arr.EnumerateArray().Select(e => (w: e.GetProperty("word").GetString()!, c: e.GetProperty("conf").GetDouble(), s: e.GetProperty("start").GetDouble(), e: e.GetProperty("end").GetDouble())).ToList();
        var want = phrase.Split(' ');
        for (int i = 0; i + want.Length <= words.Count; i++)
        {
            var part = words.GetRange(i, want.Length);
            if (!part.Select(p => p.w).SequenceEqual(want)) continue;
            double conf = part.Skip(1).Min(p => p.c), need = sens switch { Sensitivity.Relaxed => 0.3, Sensitivity.Strict => 0.9, _ => 0.5 };
            double len = part[^1].e - part[0].s;
            bool ok = conf >= need && len is > 0.45 and < 4;
            Log.Write($"voice: heard phrase, confidence {conf:F2}, {len:F1}s, {(ok ? "accepted" : "rejected")}");
            if (ok) Triggered?.Invoke(len); else Status?.Invoke("Heard something close, but not clearly enough");
            return ok;
        }
        return false;
    }

    public void Dispose() { stop = true; if (Thread.CurrentThread != thread) thread.Join(3000); }
}
