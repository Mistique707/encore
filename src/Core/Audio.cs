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
        var res = new short[(int)Math.Round(seconds * Rate) * Channels];
        lock (L)
        {
            if (cursor < 0) return res;
            long s = (long)Math.Round(start * Rate), lo = Math.Max(first, cursor - frames), count = res.Length / Channels;
            for (long i = Math.Max(0, lo - s); i < count && s + i < cursor;)
            {
                int o = (int)((s + i) % frames); int n = (int)Math.Min(Math.Min(count - i, cursor - s - i), frames - o);
                Array.Copy(ring, o * Channels, res, i * Channels, n * Channels); i += n;
            }
        }
        return res;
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
        string lastErr = "";
        while (!stop)
        {
            try { Capture(); Error = lastErr = ""; }
            catch (Exception e)
            {
                bool denied = e is UnauthorizedAccessException || e.HResult == unchecked((int)0x80070005);
                Error = denied ? "Windows is blocking microphone access. Allow desktop apps under Settings > Privacy > Microphone."
                    : loopback ? "No sound output device" : "No microphone found";
                if (e.Message != lastErr) { lastErr = e.Message; Log.Write($"{thread.Name}: {e.Message}"); }
                for (int i = 0; i < 10 && !stop; i++) Thread.Sleep(100);
            }
        }
    }

    string? DefaultId(MMDeviceEnumerator e)
    {
        var flow = loopback ? DataFlow.Render : DataFlow.Capture;
        if (!e.HasDefaultAudioEndpoint(flow, Role.Console)) return null;
        using var d = e.GetDefaultAudioEndpoint(flow, Role.Console); return d.ID;
    }

    void Capture()
    {
        using var en = new MMDeviceEnumerator();
        MMDevice? dev = null;
        if (deviceId != "") try { dev = en.GetDevice(deviceId); if (dev.State != DeviceState.Active) { dev.Dispose(); dev = null; } } catch { dev = null; }
        bool followDefault = dev == null; // chosen device is missing: use the default until it returns
        dev ??= en.GetDefaultAudioEndpoint(loopback ? DataFlow.Render : DataFlow.Capture, Role.Console);
        using var _ = dev; string id = dev.ID; DeviceName = dev.FriendlyName;

        using var client = dev.AudioClient;
        var fmt = new WaveFormat(AudioTrack.Rate, 16, channels);
        const uint autoConvert = 0x80000000, goodResampler = 0x08000000;
        var flags = unchecked((AudioClientStreamFlags)(autoConvert | goodResampler | (loopback ? 0x00020000u : 0u)));
        client.Initialize(AudioClientShareMode.Shared, flags, 2_000_000, 0, fmt, Guid.Empty);
        var cap = client.AudioCaptureClient; client.Start(); Error = "";
        Log.Write($"{thread.Name}: {DeviceName}");
        short[] zeros = Array.Empty<short>(); double nextCheck = Clock.Now + 2;
        try
        {
            while (!stop)
            {
                Thread.Sleep(15);
                while (cap.GetNextPacketSize() > 0)
                {
                    var p = cap.GetBuffer(out int n, out var bf, out long _, out long qpc);
                    double t = Clock.FromQpc100ns(qpc), now = Clock.Now, len = n / (double)AudioTrack.Rate;
                    if (qpc == 0 || (bf & AudioClientBufferFlags.TimestampError) != 0 || Math.Abs(now - t) > 1) t = now - len;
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
                if (Clock.Now > nextCheck)
                {
                    nextCheck = Clock.Now + 2;
                    if (followDefault)
                    {
                        if (DefaultId(en) != id) return;
                        if (deviceId != "") try { using var d = en.GetDevice(deviceId); if (d.State == DeviceState.Active) return; } catch { }
                    }
                }
            }
        }
        finally { try { client.Stop(); } catch { } }
    }

    public void Dispose() { stop = true; if (Thread.CurrentThread != thread) thread.Join(2000); }
}

static class Wav
{
    public static void Write(string path, short[] pcm, int channels, int rate)
    {
        using var w = new BinaryWriter(File.Create(path)); Write(w, pcm, channels, rate);
    }
    public static void Write(BinaryWriter w, short[] pcm, int channels, int rate)
    {
        int bytes = pcm.Length * 2;
        w.Write("RIFF"u8); w.Write(36 + bytes); w.Write("WAVEfmt "u8); w.Write(16); w.Write((short)1); w.Write((short)channels);
        w.Write(rate); w.Write(rate * channels * 2); w.Write((short)(channels * 2)); w.Write((short)16); w.Write("data"u8); w.Write(bytes);
        w.Write(MemoryMarshal.AsBytes(pcm.AsSpan()));
    }
}
