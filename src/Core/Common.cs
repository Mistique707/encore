using System.Diagnostics;
namespace Encore;

/// One monotonic timeline (seconds since launch) shared by video, audio and voice.
static class Clock
{
    static readonly long T0 = Stopwatch.GetTimestamp();
    public static double Now => (Stopwatch.GetTimestamp() - T0) / (double)Stopwatch.Frequency;
    /// WASAPI reports QPC time in 100 ns units.
    public static double FromQpc100ns(long q) => q / 1e7 - T0 / (double)Stopwatch.Frequency;
}

static class Paths
{
    /// The folder with Encore.exe, engine, voice and data. Encore's own libraries are in its "app" subfolder.
    public static readonly string Root = FindRoot();
    public static readonly string Data = PickData();
    public static readonly string Temp = Make(Path.Combine(Data, "temp"));
    public static readonly string Thumbs = Make(Path.Combine(Data, "thumbs"));
    public static string Ffmpeg = Path.Combine(Root, "engine", "ffmpeg.exe"); // the tests put a slow stand-in here

    static string Make(string p) { Directory.CreateDirectory(p); return p; }

    static string FindRoot()
    {
        string b = AppContext.BaseDirectory, up = Path.GetFullPath(Path.Combine(b, ".."));
        return Path.GetFileName(Path.TrimEndingDirectorySeparator(b)).Equals("app", StringComparison.OrdinalIgnoreCase) && File.Exists(Path.Combine(up, "Encore.exe")) ? up : b;
    }

    /// Portable: everything lives next to the exe, unless that folder is read-only.
    static string PickData()
    {
        string own = Path.Combine(Root, "data"), user = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Encore");
        try
        {
            var probe = Path.Combine(Make(own), ".write" + Environment.ProcessId); // two copies may start at the same moment
            File.WriteAllText(probe, ""); File.Delete(probe);
            return Adopt(user, own);
        }
        catch { return Adopt(own, Make(user)); }
    }

    /// Encore was moved, say from Program Files to Documents: the settings come along.
    static string Adopt(string from, string to)
    {
        try { string a = Path.Combine(from, "settings.json"), b = Path.Combine(to, "settings.json"); if (File.Exists(a) && !File.Exists(b)) File.Copy(a, b); } catch { }
        return to;
    }
}

static class Log
{
    static readonly object L = new(); static string last = ""; static int repeats;
    public static string FilePath => Path.Combine(Paths.Data, "encore.log");
    public static void Write(string msg)
    {
        lock (L)
        {
            // A fault that repeats every second must not fill the log (or wear the disk).
            if (msg == last) { if (++repeats is not (10 or 100 or 1000 or 10000)) return; msg += $"  (x{repeats})"; } else { last = msg; repeats = 1; }
            try
            {
                var fi = new FileInfo(FilePath);
                if (fi.Exists && fi.Length > 2_000_000) File.Move(FilePath, FilePath + ".old", true);
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {msg}{Environment.NewLine}");
            }
            catch { }
        }
    }
}
