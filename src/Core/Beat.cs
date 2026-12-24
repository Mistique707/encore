using System.Runtime.InteropServices;
using System.Text.Unicode;
using Microsoft.Win32.SafeHandles;
namespace Encore;

/// Sets the pace of a recording. Left alone, ffmpeg waits for the next frame with Sleep, which Windows rounds to about 15 ms.
/// So Encore sends it one line of text per frame instead, the beat, and ffmpeg grabs the screen the moment one arrives.
/// Every line says which frame it is for. Frame n belongs to the time n / fps on Encore's own clock, the one sound uses too.
sealed class Beat
{
    sealed class FineTimer : WaitHandle
    {
        [DllImport("kernel32.dll")] static extern IntPtr CreateWaitableTimerExW(IntPtr a, IntPtr name, uint flags, uint access);
        [DllImport("kernel32.dll")] static extern bool SetWaitableTimer(SafeWaitHandle h, in long due, int period, IntPtr f, IntPtr a, bool resume);
        public FineTimer()
        {
            var h = CreateWaitableTimerExW(IntPtr.Zero, IntPtr.Zero, 2, 0x1F0003); // high resolution, about 0.5 ms whatever other programs do
            SafeWaitHandle = new(h != IntPtr.Zero ? h : CreateWaitableTimerExW(IntPtr.Zero, IntPtr.Zero, 0, 0x1F0003), true);
        }
        public void Until(double time) { double left = time - Clock.Now; if (left > 0 && SetWaitableTimer(SafeWaitHandle, -(long)(left * 1e7), 0, IntPtr.Zero, IntPtr.Zero, false)) WaitOne(); }
    }
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll")] static extern bool SetThreadPriority(IntPtr t, int p);

    /// The frame of the first beat.
    public readonly long First;
    readonly int fps; readonly Queue<(long from, long skipped)> jumps = new();
    long sent, back, shift, timed; double late, worst;

    public Beat(int fps) { this.fps = fps; First = (long)Math.Ceiling(Clock.Now * fps); }

    /// Frames left out because the PC could not keep up.
    public long Skipped { get; private set; }

    /// How punctual the beats were since this was last asked.
    public string Report()
    {
        lock (jumps) { string r = $"beat {(timed == 0 ? 0 : late / timed * 1000):F1} ms late (worst {worst * 1000:F0}), {Skipped} frames left out"; timed = 0; late = worst = 0; return r; }
    }

    /// What ffmpeg's fsync filter reads for beat i: "let picture number a through as frame b". It always fetches one picture in advance, which is
    /// old by the time the next beat comes. So every beat skips that one and uses the next: pictures 1, 3, 5... It reads 256 bytes at a time.
    internal ReadOnlySpan<byte> Line(long i) { line.AsSpan().Fill((byte)'\n'); Utf8.TryWrite(line, $"{2 * i + 1} {First + i} 1/{fps}", out _); return line; }
    readonly byte[] line = new byte[256];

    /// Runs until the pipe breaks.
    public void Run(Stream pipe, CancellationToken stop)
    {
        SetThreadPriority(GetCurrentThread(), 15); // it only ever works for microseconds
        using var timer = new FineTimer(); long normal = long.MaxValue;
        try
        {
            for (long n = First; !stop.IsCancellationRequested; n++)
            {
                timer.Until(n / (double)fps);
                double by = Clock.Now - n / (double)fps; if (n > First + fps) lock (jumps) { timed++; late += by; worst = Math.Max(worst, by); }
                long now = (long)(Clock.Now * fps), came = Volatile.Read(ref back), away = sent - came;
                if (came > 0) normal = Math.Min(normal, away); // how many frames the encoder always holds
                // A PC that cannot keep up gets fewer beats. Otherwise they would queue, and pictures would be taken later and later.
                // ffmpeg still counts on without a gap, so that the encoder does not get extra work. Label puts that right.
                if (now - n > fps / 10) n = now; else if (came > 0 && away > normal + Math.Max(6, fps / 8)) continue;
                long skipped = n - First - sent;
                if (skipped != Skipped) { Skipped = skipped; lock (jumps) jumps.Enqueue((sent, skipped)); }
                pipe.Write(Line(sent)); pipe.Flush(); sent++;
            }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    /// The time a frame really belongs to, given the time ffmpeg counted.
    public double Label(double time)
    {
        long i = (long)Math.Round(time * fps) - First; Volatile.Write(ref back, i + 1);
        lock (jumps) while (jumps.TryPeek(out var j) && j.from <= i) { shift = j.skipped; jumps.Dequeue(); }
        return shift == 0 ? time : time + shift / (double)fps;
    }
}
