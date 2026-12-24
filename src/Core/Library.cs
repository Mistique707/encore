using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
namespace Encore;

sealed class Clip
{
    public string Path = ""; public DateTime Date; public long Size; public double Seconds; public string Thumb = "";
    public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);
    public string Game = "";
}

static partial class Library
{
    [GeneratedRegex(@"Duration: (\d+):(\d+):(\d+\.\d+)")] private static partial Regex DurRx();
    /// How Encore names its files: "VALORANT 2026-12-24 19-14-54", sometimes followed by "trim", "10MB" or "(2)".
    [GeneratedRegex(@"^(\S.*?) \d{4}-\d\d-\d\d \d\d-\d\d-\d\d")] private static partial Regex OwnName();
    static string N(double d) => d.ToString("F3", CultureInfo.InvariantCulture);

    public static List<Clip> Scan(string folder)
    {
        var res = new List<Clip>();
        if (!Directory.Exists(folder)) return res;
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)); var opt = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true };
        foreach (var f in new DirectoryInfo(folder).EnumerateFiles("*.mp4", opt))
        {
            bool top = Path.TrimEndingDirectorySeparator(f.Directory!.FullName).Equals(folder, StringComparison.OrdinalIgnoreCase); // not in the folder of a game
            res.Add(new Clip { Path = f.FullName, Date = f.LastWriteTime, Size = f.Length, Game = !top ? f.Directory.Name : OwnName().Match(f.Name) is { Success: true } m ? m.Groups[1].Value : GameIn(f.FullName, f.Length) is { Length: > 0 } g ? g : "Other" });
        }
        return res.OrderByDescending(c => c.Date).ToList();
    }

    /// What a clip is called on its card: its own name once it was renamed, else the game, or the time where the game is already given.
    public static string Title(Clip c, string time, bool underItsGame)
    {
        var m = OwnName().Match(c.Name); if (!m.Success || !m.Groups[1].Value.Equals(c.Game, StringComparison.OrdinalIgnoreCase)) return c.Name;
        string rest = c.Name[m.Length..].Trim(); return (underItsGame ? time : c.Game) + (rest == "" ? "" : $" ({rest.Trim('(', ')')})");
    }

    /// The newest clips first, game by game. What is not from a game comes last.
    public static List<(string game, List<Clip> clips)> ByGame(IEnumerable<Clip> newestFirst) =>
        newestFirst.GroupBy(c => c.Game, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key == "Other" ? 2 : g.Key == "Desktop" ? 1 : 0).Select(g => (g.Key, g.ToList())).ToList();

    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> made = new();
    /// The game Encore wrote into a clip, or "" for a file from another program.
    static string GameIn(string path, long size) => made.GetOrAdd($"{path}|{size}", _ =>
    {
        try
        {
            using var f = File.OpenRead(path); var h = new byte[16];
            for (long at = 0; at + 16 <= f.Length;)
            {
                f.Position = at; f.ReadExactly(h); long n = BinaryPrimitives.ReadUInt32BigEndian(h); if (n == 1) n = BinaryPrimitives.ReadInt64BigEndian(h.AsSpan(8)); if (n < 8) return "";
                if (!h.AsSpan(4, 4).SequenceEqual("moov"u8)) { at += n; continue; }
                if (n > 50_000_000) return ""; var b = new byte[n]; f.Position = at; f.ReadExactly(b); return Tag(b, "cmt") == "Encore" ? ClipWriter.SafeName(Tag(b, "nam")) : "";
            }
        }
        catch { }
        return "";
    });
    static string Tag(byte[] b, string name)
    {
        int i = b.AsSpan().LastIndexOf(new byte[] { 0xA9, (byte)name[0], (byte)name[1], (byte)name[2] }); if (i < 0 || i + 20 > b.Length) return "";
        int n = BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(i + 4)) - 16; return n > 0 && i + 20 + n <= b.Length ? Encoding.UTF8.GetString(b, i + 20, n) : "";
    }

    /// True for clips Encore made and named itself. Other recorders may use the same folder, even with similar names.
    public static bool Own(Clip c)
    {
        var m = OwnName().Match(c.Name);
        return m.Success && (Path.GetFileName(Path.GetDirectoryName(c.Path)) == m.Groups[1].Value || GameIn(c.Path, c.Size) != "");
    }

    static string Key(Clip c) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes($"{c.Path.ToLowerInvariant()}|{c.Size}")))[..20];

    public static async Task<double> Duration(string path)
    {
        var (_, err) = await Ffmpeg.Run(new[] { "-i", path });
        var m = DurRx().Match(err);
        return m.Success ? int.Parse(m.Groups[1].Value) * 3600 + int.Parse(m.Groups[2].Value) * 60 + double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) : 0;
    }

    /// Fills in duration and thumbnail, cached on disk.
    public static async Task Enrich(Clip c)
    {
        string key = Key(c), jpg = Path.Combine(Paths.Thumbs, key + ".jpg"), txt = Path.Combine(Paths.Thumbs, key + ".txt");
        try
        {
            if (File.Exists(txt) && double.TryParse(File.ReadAllText(txt), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) c.Seconds = d;
            else { c.Seconds = await Duration(c.Path); if (c.Seconds > 0) File.WriteAllText(txt, N(c.Seconds)); }
            if (!File.Exists(jpg)) await Ffmpeg.Run(new[] { "-loglevel", "error", "-ss", N(c.Seconds * 0.6), "-i", c.Path, "-frames:v", "1", "-vf", "scale=480:270:force_original_aspect_ratio=increase,crop=480:270", "-q:v", "4", "-y", jpg });
            if (File.Exists(jpg)) c.Thumb = jpg;
        }
        catch (Exception e) { Log.Write("thumbnail: " + e.Message); }
    }

    /// Remove cached thumbnails whose clips are gone.
    public static void PruneCache(IEnumerable<Clip> clips)
    {
        var keep = clips.Select(Key).ToHashSet();
        foreach (var f in Directory.GetFiles(Paths.Thumbs)) if (!keep.Contains(Path.GetFileNameWithoutExtension(f))) try { File.Delete(f); } catch { }
    }

    /// Oldest non-favourite clips go to the Recycle Bin until the library fits the limit.
    public static int Enforce(Settings s)
    {
        if (s.MaxGb <= 0) return 0;
        var clips = Scan(s.Folder); long total = clips.Sum(c => c.Size), max = s.MaxGb * 1_000_000_000L; int removed = 0;
        foreach (var c in clips.AsEnumerable().Reverse().Take(Math.Max(0, clips.Count - 1)))
        {
            if (total <= max) break;
            if (s.Favorites.Contains(c.Path, StringComparer.OrdinalIgnoreCase)) continue;
            if (!Own(c)) continue;
            if (Recycle(c.Path)) { total -= c.Size; removed++; Log.Write("storage limit: recycled " + c.Path); }
        }
        return removed;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    struct SHFILEOP { public IntPtr hwnd; public int func; public string from; public string? to; public ushort flags; public int aborted; public IntPtr map; public string? title; }
    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] static extern int SHFileOperationW(ref SHFILEOP op);
    public static bool Recycle(string path)
    {
        var op = new SHFILEOP { func = 3, from = path + "\0\0", flags = 0x40 | 0x10 | 0x400 | 0x4 }; // allow undo, no prompts
        return SHFileOperationW(ref op) == 0 && !File.Exists(path);
    }

    /// Frame-accurate cut, visually lossless.
    public static async Task<string> Trim(string src, double from, double to, CancellationToken ct = default)
    {
        string dst = ClipWriter.Unique(Path.Combine(Path.GetDirectoryName(src)!, Path.GetFileNameWithoutExtension(src) + " trim.mp4"));
        await Encode(new() { "-ss", N(from), "-i", src, "-t", N(to - from), "-map", "0:v:0", "-map", "0:a?", "-c:v", "libx264", "-preset", "veryfast", "-crf", "17", "-vf", "scale=out_range=tv", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "192k" }, dst, ct);
        return dst;
    }

    /// Re-encodes a range so the file lands just under `megabytes` (Discord and similar upload limits).
    public static async Task<string> Shrink(string src, double from, double to, double megabytes, CancellationToken ct = default)
    {
        double dur = to - from, limit = megabytes * 1_000_000; string log = Path.Combine(Paths.Temp, Guid.NewGuid().ToString("N"));
        string dst = ClipWriter.Unique(Path.Combine(Path.GetDirectoryName(src)!, $"{Path.GetFileNameWithoutExtension(src)} {megabytes:0}MB.mp4"));
        double audio = dur > 90 ? 64_000 : 128_000, video = limit * 8 * 0.95 / dur - audio;
        if (video < 100_000) throw new InvalidOperationException($"This clip is too long to fit in {megabytes:0} MB. Trim it first.");
        try
        {
            for (int attempt = 0; attempt < 3; attempt++, video *= 0.88)
            {
                int h = video > 6e6 ? 1080 : video > 2.2e6 ? 720 : video > 0.9e6 ? 480 : 360; int fps = video > 1.6e6 ? 60 : 30;
                string vf = $"scale=-2:'min({h},ih)':flags=bicubic:out_range=tv,fps={fps}";
                string rate = ((long)video).ToString(CultureInfo.InvariantCulture), buf = ((long)video * 2).ToString(CultureInfo.InvariantCulture);
                string[] common = { "-ss", N(from), "-i", src, "-t", N(dur), "-map", "0:v:0", "-vf", vf, "-c:v", "libx264", "-preset", "medium", "-b:v", rate, "-maxrate", buf, "-bufsize", buf, "-pix_fmt", "yuv420p", "-passlogfile", log };
                var (code, err) = await Ffmpeg.Run(new[] { "-loglevel", "error" }.Concat(common).Concat(new[] { "-pass", "1", "-an", "-f", "null", "-" }), null, ct);
                if (code != 0) throw new IOException(err.Trim());
                await Encode(common.Concat(new[] { "-pass", "2", "-map", "0:a:0?", "-c:a", "aac", "-b:a", $"{audio:0}" }).ToList(), dst, ct);
                if (new FileInfo(dst).Length <= limit) return dst;
            }
            File.Delete(dst); throw new IOException($"Could not get this clip under {megabytes:0} MB.");
        }
        finally { foreach (var f in Directory.GetFiles(Paths.Temp, Path.GetFileName(log) + "*")) try { File.Delete(f); } catch { } }
    }

    static int busy; public static bool Busy => Volatile.Read(ref busy) > 0; // an export is running

    static async Task Encode(List<string> args, string dst, CancellationToken ct)
    {
        string part = dst + ".part"; Interlocked.Increment(ref busy);
        try
        {
            var (code, err) = await Ffmpeg.Run(new[] { "-loglevel", "error" }.Concat(args).Concat(new[] { "-movflags", "+faststart", "-f", "mp4", "-y", part }), null, ct);
            if (code != 0) throw new IOException(err.Trim());
            File.Move(part, dst, true);
        }
        finally { Interlocked.Decrement(ref busy); try { File.Delete(part); } catch { } }
    }
}
