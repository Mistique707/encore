using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Encore;

/// What happens to the pace of a recording when something holds it up, and whether the log names the cause.
static class HiccupTest
{
    [DllImport("kernel32.dll")] static extern int GetCurrentThreadId();
    [DllImport("kernel32.dll")] static extern IntPtr OpenThread(uint access, bool inherit, int id);
    [DllImport("kernel32.dll")] static extern int SuspendThread(IntPtr t);
    [DllImport("kernel32.dll")] static extern int ResumeThread(IntPtr t);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("ntdll.dll")] static extern int NtSuspendProcess(IntPtr p);
    [DllImport("ntdll.dll")] static extern int NtResumeProcess(IntPtr p);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll")] static extern bool SetThreadPriority(IntPtr t, int p);
    [DllImport("kernel32.dll")] static extern IntPtr CreateWaitableTimerExW(IntPtr a, IntPtr name, uint flags, uint access);
    [DllImport("kernel32.dll")] static extern bool SetWaitableTimer(IntPtr h, in long due, int period, IntPtr f, IntPtr a, bool resume);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr h, uint ms);

    /// Stops a whole program for a moment, as Windows or the PC's firmware may do.
    public static void Freeze(int pid, int ms) { using var p = Process.GetProcessById(pid); NtSuspendProcess(p.Handle); try { Thread.Sleep(ms); } finally { NtResumeProcess(p.Handle); } }

    /// A pipe like the one ffmpeg gets, and a thread that reads the beats from it like ffmpeg does. It calls "on" with the number of each one.
    internal static Stream Reader(Action<long> on)
    {
        var to = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.None, 1); var from = new AnonymousPipeClientStream(PipeDirection.In, to.ClientSafePipeHandle);
        new Thread(() => { using (from) { var buf = new byte[32768]; long i = 0; for (int n; (n = from.Read(buf)) > 0;) for (; n > 0; n -= 256) on(i++); } }) { IsBackground = true, Priority = ThreadPriority.Highest }.Start();
        return to;
    }

    /// Runs a recording's pace for a few seconds, with everything that watches it in the app, and does something to it halfway.
    static (string log, Beat beat, double worst, int senders) Pace(int fps, double secs, Action<int> halfway, Func<double>? slow = null)
    {
        var beat = new Beat(fps); var watch = new Hiccup(); using var stop = new CancellationTokenSource(); int sender = 0; double worst = 0, begin = Clock.Now, last = 0; var who = new HashSet<int>(); string log = "";
        using var ffmpeg = Reader(i =>
        {
            double now = Clock.Now; if (last > 0) worst = Math.Max(worst, now - last - 1.0 / fps); last = now;
            if (slow?.Invoke() is { } s and > 0) Thread.Sleep((int)(s * 1000)); beat.Label((beat.First + i) / (double)fps);
        });
        var pipe = new Sink(b => { sender = GetCurrentThreadId(); lock (who) who.Add(sender); ffmpeg.Write(b); });
        var run = new Thread(() => beat.Run(pipe, stop.Token)); run.Start();
        var sound = new Thread(() => { while (!stop.IsCancellationRequested) { double from = Clock.Now; Thread.Sleep(15); Hiccup.Slept(from); } }); sound.Start(); bool done = false; double until = begin + secs;
        while (Clock.Now < until)
        {
            watch.Count(); if (beat.TakeStumble() is { } s) log += watch.Describe(s) + "\n";
            Thread.Sleep(1000); if (!done && Clock.Now > begin + secs / 2 - 0.6) { done = true; halfway(sender); until = Math.Max(until, Clock.Now + 2.2); } // a slow PC needs longer for what is done to it
        }
        stop.Cancel(); run.Join(); sound.Join(); return (log.TrimEnd(), beat, worst, who.Count);
    }
    static int Number(string log, string before, string after) { int a = log.IndexOf(before); if (a < 0) return -1; a += before.Length; int b = log.IndexOf(after, a); return b > a && int.TryParse(log[a..b], out int n) ? n : -1; }

    public static void Run(Action<bool, string> check)
    {
        var (log, beat, worst, senders) = Pace(60, 5, _ => { });
        check(log == "" && beat.Skipped == 0 && worst < 0.04, $"nothing in the way: no frame left out, longest gap {worst * 1000:F1} ms extra, nothing in the log {log}");

        // The thread that sends the beats is stopped for 0.3 s, like one whose processor is taken. The other one has to step in.
        (log, beat, worst, senders) = Pace(60, 5, id => { var h = OpenThread(2, false, id); SuspendThread(h); Thread.Sleep(300); ResumeThread(h); CloseHandle(h); });
        check(beat.Skipped == 0 && worst < 0.02 && senders == 2 && log == "", $"one of the two threads stopped for 300 ms: no frame left out, longest gap {worst * 1000:F1} ms extra {log}");

        // The same for the thread that reads the microphone. Windows has to keep the sound for it meanwhile.
        if (AudioSource.List(false).Count > 0)
        {
            int reader = 0; double first = -1, end = 0, gap = 0, stopped = 0;
            using (var mic = new AudioSource(false, "", 1, (t, d) => { reader = GetCurrentThreadId(); if (first < 0) first = t; else gap = Math.Max(gap, t - end); end = t + d.Length / (double)AudioTrack.Rate; }))
            {
                for (int k = 0; k < 60 && first < 0; k++) Thread.Sleep(50); Thread.Sleep(700);
                var h = OpenThread(2, false, reader); double at = Clock.Now; SuspendThread(h); Thread.Sleep(600); ResumeThread(h); CloseHandle(h); stopped = Clock.Now - at; Thread.Sleep(700);
            }
            check(first >= 0 && end - first > 1.5 && gap < 0.012, $"microphone thread stopped for {stopped * 1000:F0} ms: {end - first:F1} s of sound, longest gap {gap * 1000:F1} ms");
        }

        // ffmpeg does not read for 0.3 s.
        bool block = false; (log, beat, worst, _) = Pace(60, 5, _ => block = true, () => { if (!block) return 0; block = false; return 0.3; });
        check(Number(log, "ffmpeg took ", " ms") is > 270 and < 400 && Number(log, "behind, ", " frames") is > 12 and < 22, "ffmpeg busy for 300 ms: " + log);

        // The same after ffmpeg took a while to start. The frames that passed until then do not belong to the hiccup.
        int calls = 0; block = false; (log, beat, worst, _) = Pace(60, 7, _ => block = true, () => { if (calls++ == 0) return 2.5; if (!block) return 0; block = false; return 0.3; });
        check(beat.Skipped is > 12 and < 22 && Number(log, "behind, ", " frames") == beat.Skipped && !log.Contains('\n'), "the same after a slow start: " + log);

        // Everything in Encore stands still while .NET cleans up a lot of memory.
        object?[]? keep = null; void Fill() { keep = new object[24]; Parallel.For(0, keep.Length, k => { object?[] chain = Array.Empty<object>(); for (int n = 0; n < 100_000; n++) chain = new object?[] { chain, new byte[8] }; keep[k] = chain; }); }
        double paused = 0; Fill(); (log, beat, worst, _) = Pace(60, 5, _ => { double t = GC.GetTotalPauseDuration().TotalSeconds; GC.Collect(2, GCCollectionMode.Forced, true, true); paused = GC.GetTotalPauseDuration().TotalSeconds - t; }); GC.KeepAlive(keep); keep = null; GC.Collect();
        check(Math.Abs(Number(log, "memory cleanup ", " ms") - paused * 1000) < 60 && Number(log, "ffmpeg took ", " ms") < 40, $"a memory cleanup of {paused * 1000:F0} ms: " + log);

        // The whole program is stopped for 0.4 s.
        (log, beat, worst, _) = Pace(60, 7, _ => { using var p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"freeze {Environment.ProcessId} 400") { UseShellExecute = false })!; p.WaitForExit(); });
        check(Number(log, "sound threads ", " ms") > 300 && Number(log, "beat ", " ms") > 300 && Number(log, "memory cleanup ", " ms") < 40, "Encore stopped for 400 ms: " + log);
    }

    /// Many recordings' beats at once, half of them with one thread like in version 1.2.0, half with two. Counts how often a beat was more than 40 ms late.
    public static void Compare(double minutes, int each)
    {
        const int fps = 30; using var stop = new CancellationTokenSource(); var late = new List<(double at, bool two, int which, double by)>(); double begin = Clock.Now; var all = new List<Thread>();
        for (int k = 0; k < each; k++)
        {
            int me = k; long i = 0; var beat = new Beat(fps);
            var pipe = new Sink(_ => { double by = Clock.Now - (beat.First + i++) / (double)fps - beat.Skipped / (double)fps; if (by > 0.04 && Clock.Now > begin + 2) lock (late) late.Add((Clock.Now, true, me, by)); });
            var a = new Thread(() => beat.Run(pipe, stop.Token), 256 * 1024); a.Start(); all.Add(a);
            var b = new Thread(() =>
            {
                SetThreadPriority(GetCurrentThread(), 15); var h = CreateWaitableTimerExW(IntPtr.Zero, IntPtr.Zero, 2, 0x1F0003); long n = (long)Math.Ceiling(Clock.Now * fps);
                for (; !stop.IsCancellationRequested; n++)
                {
                    double left = n / (double)fps - Clock.Now; if (left > 0 && SetWaitableTimer(h, -(long)(left * 1e7), 0, IntPtr.Zero, IntPtr.Zero, false)) WaitForSingleObject(h, uint.MaxValue);
                    double by = Clock.Now - n / (double)fps; if (by > 0.04 && Clock.Now > begin + 2) { lock (late) late.Add((Clock.Now, false, me, by)); n = (long)(Clock.Now * fps); }
                }
                CloseHandle(h);
            }, 256 * 1024); b.Start(); all.Add(b);
        }
        int told = 0; while (Clock.Now < begin + minutes * 60)
        {
            Thread.Sleep(1000); lock (late) for (; told < late.Count; told++) { var x = late[told]; Console.WriteLine($"{DateTime.Now.AddSeconds(x.at - Clock.Now):HH:mm:ss.fff}  {(x.two ? "two threads" : "one thread ")} {x.which,2}: {x.by * 1000,5:F0} ms late"); }
        }
        stop.Cancel(); foreach (var t in all) t.Join();
        foreach (bool two in new[] { false, true }) { var l = late.Where(x => x.two == two).ToArray(); Console.WriteLine($"{(two ? "two threads" : "one thread")}: {l.Length} late beats in {each * minutes / 60:F1} hours of recording, worst {(l.Length > 0 ? l.Max(x => x.by) * 1000 : 0):F0} ms"); }
    }
}
