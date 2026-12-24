using System.Diagnostics;
using System.Runtime.InteropServices;
namespace Encore;

/// Starts ffmpeg so that it can never outlive the app and is not throttled as a "background" process.
static class Ffmpeg
{
    [DllImport("kernel32.dll")] static extern IntPtr CreateJobObjectW(IntPtr a, IntPtr n);
    [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr j, int c, byte[] i, int l);
    [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr j, IntPtr p);
    [DllImport("kernel32.dll")] static extern bool SetProcessInformation(IntPtr p, int c, int[] i, int l);
    [DllImport("gdi32.dll")] static extern int D3DKMTSetProcessSchedulingPriorityClass(IntPtr p, int cls);
    // Capture normally needs about 300 MB. If a graphics driver leaks, it gets restarted instead of eating the PC's memory.
    static readonly IntPtr capture = MakeJob(2L << 30), work = MakeJob(6L << 30);

    static IntPtr MakeJob(long maxBytes)
    {
        var j = CreateJobObjectW(IntPtr.Zero, IntPtr.Zero);
        var info = new byte[144];                              // JOBOBJECT_EXTENDED_LIMIT_INFORMATION (x64)
        BitConverter.TryWriteBytes(info.AsSpan(16), 0x2100);   // LimitFlags = KILL_ON_JOB_CLOSE | PROCESS_MEMORY
        BitConverter.TryWriteBytes(info.AsSpan(112), maxBytes); // ProcessMemoryLimit
        SetInformationJobObject(j, 9, info, info.Length);
        return j;
    }

    /// Opt out of EcoQoS speed and timer throttling (Windows 11 applies both to windowless processes).
    public static void NoThrottle(IntPtr process) => SetProcessInformation(process, 4, new[] { 1, 5, 0 }, 12);

    public static Process Start(IEnumerable<string> args, bool stdin, bool stdout, bool realtime)
    {
        var si = new ProcessStartInfo(Paths.Ffmpeg)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
            RedirectStandardInput = stdin, RedirectStandardOutput = stdout,
            StandardErrorEncoding = System.Text.Encoding.UTF8, WorkingDirectory = Paths.Root
        };
        si.Environment["FREI0R_PATH"] = Path.Combine(Paths.Root, "engine").Replace('\\', '/');
        foreach (var a in args) si.ArgumentList.Add(a);
        var p = Process.Start(si)!;
        try
        {
            AssignProcessToJobObject(realtime ? capture : work, p.Handle);
            p.PriorityClass = realtime ? ProcessPriorityClass.AboveNormal : ProcessPriorityClass.BelowNormal;
            if (realtime)
            {
                NoThrottle(p.Handle);
                // Keeps capture smooth when a game has the GPU at 100%. HIGH may need privileges, ABOVE_NORMAL does not.
                if (D3DKMTSetProcessSchedulingPriorityClass(p.Handle, 4) != 0) D3DKMTSetProcessSchedulingPriorityClass(p.Handle, 3);
            }
        }
        catch { } // it may already have exited
        return p;
    }

    /// Runs a one-off job at low priority and returns its exit code and stderr.
    public static async Task<(int code, string err)> Run(IEnumerable<string> args, Action<Stream>? feed = null, CancellationToken ct = default)
    {
        var head = new List<string> { "-hide_banner", "-nostats" };
        if (feed == null) head.Add("-nostdin");
        using var p = Start(head.Concat(args), feed != null, false, false);
        using var reg = ct.Register(() => { try { p.Kill(); } catch { } });
        var err = p.StandardError.ReadToEndAsync();
        if (feed != null)
            await Task.Run(() => { try { feed(p.StandardInput.BaseStream); p.StandardInput.Close(); } catch (IOException) { } }); // closes early once it reaches -t
        var text = await err; await p.WaitForExitAsync();
        ct.ThrowIfCancellationRequested();
        return (p.ExitCode, text);
    }
}
