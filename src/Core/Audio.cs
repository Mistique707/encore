using NAudio.CoreAudioApi;
using NAudio.Wave;
using System.Runtime.InteropServices;
namespace Encore;

/// Ring buffer of 48 kHz PCM addressed by absolute time, so silence, device changes and clock drift can never
/// shift audio against video.
sealed class AudioTrack
{
    public const int Rate = 48000;
    public readonly int Channels;
    readonly object L = new(); short[] ring; long cursor = -1, first = -1; int frames;

    public AudioTrack(int channels, double seconds) { Channels = channels; frames = (int)(seconds * Rate); ring = new short[frames * channels]; }

    public void Write(double time, ReadOnlySpan<short> pcm)
    {
        lock (L)
        {
            long at = (long)Math.Round(time * Rate); int n = pcm.Length / Channels;
            if (n == 0) return;
            if (cursor < 0) { cursor = first = at; }
            long diff = at - cursor;
            if (diff > Rate / 20) { Silence(Math.Min(diff, frames)); cursor = at; }     // real gap
            else if (diff < -Rate / 20)                                                  // overlap after a device restart
            {
                if (-diff >= n) return;
                pcm = pcm[(int)(-diff * Channels)..]; n = pcm.Length / Channels;
            }
            else if (diff > 48) Put(pcm[..Channels]);                                     // drift: nudge one sample, inaudible
            else if (diff < -48 && n > 1) { pcm = pcm[Channels..]; }
            Put(pcm);
        }
    }

    void Silence(long n)
    {
        for (long i = 0; i < n; i++) { int o = (int)((cursor + i) % frames) * Channels; for (int c = 0; c < Channels; c++) ring[o + c] = 0; }
        if (n == frames) first = Math.Max(first, cursor);
    }

    void Put(ReadOnlySpan<short> pcm)
    {
        while (pcm.Length > 0)
        {
            int o = (int)(cursor % frames), n = Math.Min(pcm.Length / Channels, frames - o);
            pcm[..(n * Channels)].CopyTo(ring.AsSpan(o * Channels)); pcm = pcm[(n * Channels)..]; cursor += n;
        }
    }

    public short[] Read(double start, double seconds)
    {
        var res = new short[(int)Math.Round(seconds * Rate) * Channels]; Copy((long)Math.Round(start * Rate), res); return res;
    }

    /// Fills `res` with the samples from position `s` on. Anything the ring does not have stays silent.
    void Copy(long s, Span<short> res)
    {
        res.Clear();
        lock (L)
        {
            if (cursor < 0) return;
            long lo = Math.Max(first, cursor - frames), count = res.Length / Channels;
            for (long i = Math.Max(0, lo - s); i < count && s + i < cursor;)
            {
                int o = (int)((s + i) % frames); int n = (int)Math.Min(Math.Min(count - i, cursor - s - i), frames - o);
                ring.AsSpan(o * Channels, n * Channels).CopyTo(res[(int)(i * Channels)..]); i += n;
            }
        }
    }

    /// Streams a stretch of the ring straight into a WAV file, so long clips need no large temporary arrays.
    public void Save(string path, double start, double seconds)
    {
        long from = (long)Math.Round(start * Rate); int total = (int)Math.Round(seconds * Rate); var part = new short[Rate / 2 * Channels];
        using var w = new BinaryWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16));
        Wav.Header(w, total * Channels * 2, Channels, Rate);
        for (int done = 0; done < total;) { int n = Math.Min(Rate / 2, total - done); var s = part.AsSpan(0, n * Channels); Copy(from + done, s); w.Write(MemoryMarshal.AsBytes(s)); done += n; }
    }
}

sealed record AudioDevice(string Id, string Name);

/// Low-latency WASAPI capture (microphone, or what the PC is playing) that reconnects by itself
/// when headsets are unplugged or the Windows default changes.
sealed class AudioSource : IDisposable
{
    public delegate void DataHandler(double time, ReadOnlySpan<short> pcm);
    readonly bool loopback; readonly string deviceId; readonly int channels; readonly DataHandler onData; readonly Thread thread;
    volatile bool stop; float peak;
    public string Error { get; private set; } = "";
    public string DeviceName { get; private set; } = "";

    public AudioSource(bool loopback, string deviceId, int channels, DataHandler onData)
    {
        this.loopback = loopback; this.deviceId = deviceId; this.channels = channels; this.onData = onData;
        thread = new Thread(Loop) { IsBackground = true, Name = loopback ? "pc audio" : "microphone", Priority = ThreadPriority.Highest };
        thread.Start();
    }

    /// Peak level (0..1) since the last call.
    public float TakePeak() { var p = peak; peak = 0; return p; }

    public static List<AudioDevice> List(bool output)
    {
        var res = new List<AudioDevice>();
        try
        {
            using var e = new MMDeviceEnumerator();
            foreach (var d in e.EnumerateAudioEndPoints(output ? DataFlow.Render : DataFlow.Capture, DeviceState.Active)) { res.Add(new(d.ID, d.FriendlyName)); d.Dispose(); }
        }
        catch (Exception x) { Log.Write("audio device list: " + x.Message); }
        return res;
    }

    void Loop()
    {
        int fails = 0; bool settled = true;
        while (!stop)
        {
            double began = Clock.Now;
            try
            {
                string? id = settled ? Target() : Settle(); if (stop) return;
                if (id == null) throw new InvalidOperationException(loopback ? "no output device" : "no microphone");
                Capture(id); settled = true; fails = 0;
            }
            catch (Exception e)
            {
                bool denied = e is UnauthorizedAccessException || e.HResult == unchecked((int)0x80070005);
                Error = denied ? "Windows is blocking microphone access. Allow desktop apps under Settings > Privacy > Microphone."
                    : loopback ? "No sound output device" : "No microphone found";
                Log.Write($"{thread.Name}: {(e.HResult == unchecked((int)0x88890004) ? "device disconnected or changed" : e.Message)}");
                if (Clock.Now - began > 30) fails = 0;
                settled = false; Nap(Math.Min(e is InvalidOperationException ? 3 : 15, 1 << Math.Min(fails++, 4)));
            }
        }
    }

    void Nap(double seconds) { for (double until = Clock.Now + seconds; !stop && Clock.Now < until;) Thread.Sleep(50); }

    /// After a headset drops out, Windows reshuffles its devices for a few seconds, and opening streams in the middle of
    /// that can crash weak drivers. Wait until the same device has been the right one for a while.
    string? Settle()
    {
        string? id = null; double since = 0, start = Clock.Now;
        while (!stop)
        {
            string? now = null; try { now = Target(); } catch { }
            if (now != id || now == null) { id = now; since = Clock.Now; }
            if (id != null && Clock.Now - since >= 3) return id;
            if (id == null && Clock.Now - start > 3) return null;
            Nap(0.25);
        }
        return null;
    }

    // Streaming software installs these. They only carry sound during a stream, yet Windows picks one as the default
    // microphone when a headset disconnects. Encore would hear nothing, and their drivers are old, so leave them alone.
    internal static bool IsStreamingStandIn(string name) => new[] { "Steam Streaming", "Oculus Virtual Audio", "Virtual Desktop Audio", "Parsec Virtual", "Sunshine Virtual" }.Any(x => name.Contains(x, StringComparison.OrdinalIgnoreCase));

    // Reading a device's name opens a registry key that is only closed by the next garbage collection, and Target runs every
    // two seconds. So each device's name is read once.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> real = new();
    static bool IsReal(MMDevice d) => real.GetOrAdd(d.ID, _ => !IsStreamingStandIn(d.FriendlyName));

    /// The device to use now: the chosen one, else the Windows default, else (for microphones) any real one.
    string? Target()
    {
        using var en = new MMDeviceEnumerator(); var flow = loopback ? DataFlow.Render : DataFlow.Capture;
        if (deviceId != "") try { using var d = en.GetDevice(deviceId); if (d.State == DeviceState.Active) return d.ID; } catch { }
        foreach (var role in new[] { Role.Console, Role.Communications })
        {
            if (!en.HasDefaultAudioEndpoint(flow, role)) continue;
            using var d = en.GetDefaultAudioEndpoint(flow, role); if (loopback || IsReal(d)) return d.ID;
        }
        string? found = null;
        foreach (var d in en.EnumerateAudioEndPoints(flow, DeviceState.Active)) { if (found == null && IsReal(d)) found = d.ID; d.Dispose(); }
        return found;
    }

    /// Runs until the device goes away or another one becomes the right one.
    void Capture(string id)
    {
        using var en = new MMDeviceEnumerator(); using var dev = en.GetDevice(id); DeviceName = dev.FriendlyName;

        using var client = dev.AudioClient;
        var fmt = new WaveFormat(AudioTrack.Rate, 16, channels);
        const uint autoConvert = 0x80000000, goodResampler = 0x08000000;
        var flags = unchecked((AudioClientStreamFlags)(autoConvert | goodResampler | (loopback ? 0x00020000u : 0u)));
        client.Initialize(AudioClientShareMode.Shared, flags, 10_000_000, 0, fmt, Guid.Empty); // Windows keeps a second of sound for us, should this thread be held up
        var cap = client.AudioCaptureClient; client.Start(); Error = "";
        Log.Write($"{thread.Name}: {DeviceName}");
        short[] zeros = Array.Empty<short>(); double nextCheck = Clock.Now + 2; string? next = null;
        try
        {
            while (!stop)
            {
                double from = Clock.Now; Thread.Sleep(15); Hiccup.Slept(from);
                while (cap.GetNextPacketSize() > 0)
                {
                    var p = cap.GetBuffer(out int n, out var bf, out long _, out long qpc);
                    double t = Clock.FromQpc100ns(qpc), now = Clock.Now, len = n / (double)AudioTrack.Rate;
                    if (qpc == 0 || (bf & AudioClientBufferFlags.TimestampError) != 0 || Math.Abs(now - t) > 2) t = now - len;
                    if ((bf & AudioClientBufferFlags.Silent) != 0)
                    {
                        if (zeros.Length < n * channels) zeros = new short[n * channels];
                        onData(t, zeros.AsSpan(0, n * channels));
                    }
                    else unsafe
                    {
                        var span = new ReadOnlySpan<short>((void*)p, n * channels);
                        int m = 0; foreach (var v in span) { int a = Math.Abs((int)v); if (a > m) m = a; }
                        if (m / 32768f > peak) peak = m / 32768f;
                        onData(t, span);
                    }
                    cap.ReleaseBuffer(n);
                }
                if (Clock.Now < nextCheck) continue;
                nextCheck = Clock.Now + 2; string? want = Target();
                if (want != null && want != id && want == next) return; // the same new device twice in a row: switch to it
                next = want == id ? null : want;
            }
        }
        finally { try { client.Stop(); } catch { } }
    }

    public void Dispose() { stop = true; if (Thread.CurrentThread != thread) thread.Join(2000); }
}

static class Wav
{
    public static void Header(BinaryWriter w, int bytes, int channels, int rate)
    {
        w.Write("RIFF"u8); w.Write(36 + bytes); w.Write("WAVEfmt "u8); w.Write(16); w.Write((short)1); w.Write((short)channels);
        w.Write(rate); w.Write(rate * channels * 2); w.Write((short)(channels * 2)); w.Write((short)16); w.Write("data"u8); w.Write(bytes);
    }
    public static void Write(BinaryWriter w, short[] pcm, int channels, int rate) { Header(w, pcm.Length * 2, channels, rate); w.Write(MemoryMarshal.AsBytes(pcm.AsSpan())); }
}
