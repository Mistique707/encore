using System.Runtime.InteropServices;
namespace Encore;

/// A moment in which a recording fell behind: when it was over, how late the beat came, how long ffmpeg then took to read it, and what it cost.
sealed record Stumble(double At, double Late, double Held, long Frames);

/// Names the cause of a stumble. It is rare and over in a moment, so everything that could be behind it is counted once a second,
/// and only written down when it did happen.
sealed class Hiccup
{
    [StructLayout(LayoutKind.Sequential)] struct PowerStatus { public byte Mains, Battery, Percent, Saver; public int Left, Full; }
    [DllImport("kernel32.dll")] static extern bool GetSystemPowerStatus(out PowerStatus s);
    [DllImport("ntdll.dll")] static extern int NtQuerySystemInformation(int what, [Out] long[] into, int bytes, out int used);

    public static bool OnBattery => GetSystemPowerStatus(out var s) && s.Mains == 0;

    /// What is counted. For every processor Windows gives six numbers: time idle, in the kernel, in programs, in drivers (two kinds), and a count.
    sealed class Sample { public double At = -1, Cleanup; public long PageReads; public readonly long[] Cpu = new long[Environment.ProcessorCount * 6]; }
    readonly Sample[] samples = { new(), new(), new() }; readonly long[] page = new long[128]; int newest; bool broken;

    /// Counts everything. Call it once a second.
    public void Count()
    {
        var s = samples[newest = (newest + 1) % 3]; s.At = Clock.Now; s.Cleanup = GC.GetTotalPauseDuration().TotalSeconds; if (broken) return;
        broken = NtQuerySystemInformation(8, s.Cpu, s.Cpu.Length * 8, out _) != 0 || NtQuerySystemInformation(2, page, page.Length * 8, out _) != 0;
        s.PageReads = (uint)(page[10] >> 32); // how often Windows had to fetch memory from the disk
    }

    // The sound threads sleep 15 ms at a time. When they oversleep together with the beat, more than one thread was held up.
    static readonly object L = new(); static double sleptAt = -9, sleptBy;
    public static void Slept(double from) { double by = Clock.Now - from - 0.015; if (by > 0.04) lock (L) if (by > sleptBy || from - sleptAt > 1) { sleptAt = from; sleptBy = by; } }

    /// One line for the log.
    public string Describe(Stumble s)
    {
        double from = s.At - s.Held - s.Late; var b = samples[newest]; var a = b; // compare with the last count from before it began
        for (int i = 1; i < 3; i++) if (samples[(newest + 3 - i) % 3] is { At: >= 0 } x) { a = x; if (x.At < from) break; }
        double sound; lock (L) sound = sleptAt < s.At && sleptAt + sleptBy > from - 0.05 ? sleptBy : 0;
        double span = Math.Max(0.001, b.At - a.At), idle = 0, busiest = 0; int cpu = 0, n = b.Cpu.Length / 6;
        for (int i = 0; i < n; i++)
        {
            idle += (b.Cpu[i * 6] - a.Cpu[i * 6]) / 1e7; double d = (b.Cpu[i * 6 + 3] - a.Cpu[i * 6 + 3] + b.Cpu[i * 6 + 4] - a.Cpu[i * 6 + 4]) / 1e7;
            if (d > busiest) { busiest = d; cpu = i; }
        }
        string pc = broken ? "" : $", drivers {busiest * 1000:F0} ms on processor {cpu}, {(uint)(b.PageReads - a.PageReads)} page reads, PC {Math.Clamp(1 - idle / span / n, 0, 1):P0} busy";
        return $"hiccup: {(s.Late > 0.05 ? $"beat {s.Late * 1000:F0} ms late" : "ffmpeg fell behind")}, {s.Frames} frames left out. ffmpeg took {s.Held * 1000:F0} ms to read it, sound threads {sound * 1000:F0} ms late. " +
            $"In {span:F1} s: memory cleanup {(b.Cleanup - a.Cleanup) * 1000:F0} ms{pc}{(OnBattery ? ", on battery" : "")}";
    }
}
