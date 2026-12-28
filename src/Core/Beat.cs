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
    [DllImport("kernel32.dll")] static extern ulong SetThreadAffinityMask(IntPtr t, ulong mask);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] static extern bool GetProcessAffinityMask(IntPtr p, out ulong process, out ulong system);

    /// The frame of the first beat.
    public readonly long First;
    readonly int fps; readonly Queue<(long from, long skipped)> jumps = new();
    long sent, shift, left, before, timed, told; double late, worst, held; Stumble? stumble; int stumbles;

    public Beat(int fps) { this.fps = fps; First = (long)Math.Ceiling(Clock.Now * fps); }

    /// Frames left out because the PC could not keep up.
    public long Skipped { get; private set; }

    /// How punctual the beats were since this was last asked.
    public string Report()
    {
        lock (jumps) { string r = $"beat {(timed == 0 ? 0 : late / timed * 1000):F1} ms late (worst {worst * 1000:F0}), {stumbles} hiccups, {Skipped} frames left out"; timed = stumbles = 0; late = worst = 0; return r; }
    }

    /// Where the recording fell behind since this was last asked, as soon as it is over.
    public Stumble? TakeStumble()
    {
        lock (jumps)
        {
            if (stumble is not { } s || Clock.Now - s.At < 0.5) return null;
            s = s with { Frames = Skipped - told }; stumble = null; told = Skipped; stumbles++; return s;
        }
    }
    void Stumbled(double at, double by) => stumble = stumble is { } s ? s with { Late = Math.Max(s.Late, by), Held = Math.Max(s.Held, held) } : new(at, by, held, 0);

    /// What ffmpeg's fsync filter reads for beat i: "let picture number a through as frame b". It always fetches one picture in advance, which is
    /// old by the time the next beat comes. So every beat skips that one and uses the next: pictures 1, 3, 5... It reads 256 bytes at a time.
    internal ReadOnlySpan<byte> Line(long i) { line.AsSpan().Fill((byte)'\n'); Utf8.TryWrite(line, $"{2 * i + 1} {First + i} 1/{fps}", out _); return line; }
    readonly byte[] line = new byte[256];

    /// Runs until the pipe breaks. Two threads on different processors wait for every beat, and the first one there sends it. Now and then one processor
    /// is taken for 0.1 to 0.7 s, by a driver for example, and a thread that is due to run there has to wait, however urgent it is.
    public void Run(Stream pipe, CancellationToken stop)
    {
        next = First; strict = First + fps; var spare = new Thread(() => Send(pipe, stop, 1)) { IsBackground = true, Name = "beat 2" };
        spare.Start(); Send(pipe, stop, 0); spare.Join();
    }

    void Send(Stream pipe, CancellationToken stop, int which)
    {
        SetThreadPriority(GetCurrentThread(), 15); // it only ever works for microseconds
        const ulong half = 0x3333333333333333; // every other core for each of them, if there are enough
        if (GetProcessAffinityMask(GetCurrentProcess(), out var all, out _) && (all & half) != 0 && (all & ~half) != 0) SetThreadAffinityMask(GetCurrentThread(), all & (which == 0 ? half : ~half));
        using var timer = new FineTimer();
        while (!stop.IsCancellationRequested && !over)
        {
            long n = Volatile.Read(ref next); timer.Until(n / (double)fps + which * 0.003);
            lock (turn)
            {
                if (over) return; if (n != next) continue; // the other one was here first
                try { One(pipe, n); } catch (Exception e) { over = true; if (e is not (IOException or ObjectDisposedException)) throw; }
            }
        }
    }
    readonly object turn = new(); long next, strict; double began; volatile bool over;

    void One(Stream pipe, long n)
    {
        // The pipe holds nothing (see Ffmpeg.StartCapture). So this takes until ffmpeg reads the beat, which it does right before it takes the picture.
        double at = Clock.Now, by = at - n / (double)fps; pipe.Write(Line(sent)); pipe.Flush();
        double done = Clock.Now; long now = (long)(done * fps); if (began == 0) began = done;
        // A picture that was taken later than planned is for a later frame, and those in between are left out. So sound and picture stay together on a PC
        // that cannot keep up. Only a short delay now and then is made up for. ffmpeg still counts on without a gap, so that the encoder does not get
        // extra work. Label puts that right.
        if (now - n > (n < strict ? 0 : fps / 30)) { n = now; strict = n + fps; }
        lock (jumps)
        {
            bool settled = at > began + 1, gap = n - First - sent != left; held = done - at;
            if (gap) jumps.Enqueue((sent, left = n - First - sent));
            if (!settled) before = left; // what passed while ffmpeg started
            else { Skipped = left - before; timed++; late += by; worst = Math.Max(worst, by); if (gap || by > 0.05 || held > 0.05) Stumbled(done, by); }
            Volatile.Write(ref sent, sent + 1);
        }
        next = n + 1;
    }

    /// The time a frame really belongs to, given the time ffmpeg counted.
    public double Label(double time)
    {
        long i = (long)Math.Round(time * fps) - First;
        for (int k = 0; k < 50 && i == Volatile.Read(ref sent); k++) Thread.Sleep(1); // a frame can be back before One has noted when its beat was read
        lock (jumps) while (jumps.TryPeek(out var j) && j.from <= i) { shift = j.skipped; jumps.Dequeue(); }
        return shift == 0 ? time : time + shift / (double)fps;
    }
}
