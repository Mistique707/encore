using System.Diagnostics;
using System.IO.Pipes;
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
    [DllImport("kernel32.dll")] static extern uint SetErrorMode(uint mode);
    [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int which);
    [DllImport("kernel32.dll")] static extern bool SetStdHandle(int which, IntPtr h);
    // Children inherit this: if ffmpeg cannot start, Encore says so, instead of Windows showing an error box over the game.
    static Ffmpeg() => SetErrorMode(SetErrorMode(1) | 1);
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

    static readonly object starting = new(); // a program that starts inherits what is open for another one

    /// Starts a recording. The pipe for its beats holds nothing, so that writing one takes until ffmpeg reads it (see Beat). The pipes .NET makes hold
    /// 4 KB. So this one is made here, and ffmpeg gets it the way it would get Encore's own input.
    public static Process StartCapture(IEnumerable<string> args, out Stream beats)
    {
        lock (starting)
        {
            var pipe = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable, 1); IntPtr own = GetStdHandle(-10);
            try { SetStdHandle(-10, pipe.ClientSafePipeHandle.DangerousGetHandle()); beats = pipe; return Start(args, false, true, true); }
            catch { pipe.Dispose(); throw; }
            finally { SetStdHandle(-10, own); pipe.DisposeLocalCopyOfClientHandle(); }
        }
    }

    public static Process Start(IEnumerable<string> args, bool stdin, bool stdout, bool realtime)
    {
        var si = new ProcessStartInfo(Paths.Ffmpeg)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
            RedirectStandardInput = stdin, RedirectStandardOutput = stdout,
            StandardErrorEncoding = System.Text.Encoding.UTF8, WorkingDirectory = Paths.Root
        };
        foreach (var a in args) si.ArgumentList.Add(a);
        Process p;
        try { lock (starting) p = Process.Start(si)!; }
        catch (System.ComponentModel.Win32Exception e) { Log.Write("ffmpeg does not start: " + e.Message); throw new IOException(e.NativeErrorCode is (>= 4550 and <= 4559) or (>= 4580 and <= 4583) or 1260 or 577 ? Blocked : e.NativeErrorCode is 2 or 3 or 193 ? Broken : "ffmpeg does not start. " + e.Message, e); }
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

    const string Blocked = "Windows blocks a part of Encore (Smart App Control)", Broken = "A file in Encore's engine folder is missing or damaged. Download Encore again.";
    /// Says why Windows did not let ffmpeg run, if that is what the exit code means.
    public static string? Refused(int code) => (uint)code switch
    {
        >= 0xC0E90001 and <= 0xC0E9FFFF or 0xC0000428 => Blocked,
        0xC0000135 or 0xC0000138 or 0xC0000139 or 0xC000007B or (>= 0xC000012F and <= 0xC0000131) or 0xC0000221 or 0xC0000022 => Broken, // not there, wrong version, not a program, bad checksum, no access
        _ => null
    };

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
