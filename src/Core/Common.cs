using System.Diagnostics;
namespace Encore;

/// One monotonic timeline (seconds since launch) shared by video, audio and voice.
static class Clock
{
    static readonly long T0 = Stopwatch.GetTimestamp();
    public static double Now => (Stopwatch.GetTimestamp() - T0) / (double)Stopwatch.Frequency;
    /// WASAPI reports QPC time in 100 ns units.
    public static double FromQpc100ns(long q) => q / 1e7 - T0 / (double)Stopwatch.Frequency;
    /// Wall-clock microseconds that correspond to Now == 0. ffmpeg's RTCTIME minus this is our timeline.
    public static long EpochUs() => (DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks) / 10 - (long)(Now * 1e6);
}

static class Paths
{
    public static readonly string App = AppContext.BaseDirectory;
    public static readonly string Data = PickData();
    public static readonly string Temp = Make(Path.Combine(Data, "temp"));
    public static readonly string Thumbs = Make(Path.Combine(Data, "thumbs"));
    public static string Ffmpeg => Path.Combine(App, "engine", "ffmpeg.exe");

    static string Make(string p) { Directory.CreateDirectory(p); return p; }

    /// Portable: everything lives next to the exe, unless that folder is read-only.
    static string PickData()
    {
        try
        {
            var d = Make(Path.Combine(App, "data"));
            var probe = Path.Combine(d, ".write");
            File.WriteAllText(probe, ""); File.Delete(probe);
            return d;
        }
        catch { return Make(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Encore")); }
    }
}

static class Log
{
    static readonly object L = new();
    public static string FilePath => Path.Combine(Paths.Data, "encore.log");
    public static void Write(string msg)
    {
        lock (L)
        {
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
