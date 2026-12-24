using System.Buffers;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
namespace Encore;

sealed record UpdateFile(long Size, string Sha256);
/// update.json. publish.ps1 writes it, and every release carries it next to the zip.
sealed record UpdateInfo(string Version, string[] Notes, long ZipSize, Dictionary<string, UpdateFile> Files);

/// Keeps Encore current: compares the newest release on GitHub with the files on disk, downloads only the ones that differ
/// (straight out of the release zip), checks them, and swaps them in. The "data" folder is never touched.
sealed partial class Updater(string root, string work, Version current, string home)
{
    public const string Home = "https://github.com/Mistique707/encore/releases/latest/download/", Page = "https://github.com/Mistique707/encore/releases/latest";
    internal static readonly HttpClient http = MakeClient();
    static readonly JsonSerializerOptions J = new() { PropertyNameCaseInsensitive = true };

    public UpdateInfo? Found { get; private set; }
    public DateTime? CheckedAt { get; private set; }
    public string Problem { get; private set; } = "";

    static HttpClient MakeClient()
    {
        var c = new HttpClient(new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(15), PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectCallback = async (to, ct) => new NetworkStream(await Connect(await Dns.GetHostAddressesAsync(to.DnsEndPoint.Host, ct), to.DnsEndPoint.Port, ct), true)
        }) { Timeout = Timeout.InfiniteTimeSpan };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Encore"); return c;
    }

    /// GitHub's download servers have several addresses, and some internet providers block one of them. .NET would wait for that
    /// one until time is up. Like a browser, give each address a quarter of a second before trying the next one as well, and take
    /// whichever answers first.
    internal static async Task<Socket> Connect(IPAddress[] found, int port, CancellationToken ct)
    {
        // IPv6 and IPv4 take turns, because often one of the two does not work at all.
        var all = new Queue<IPAddress>(found.GroupBy(a => a.AddressFamily).SelectMany(g => g.Select((a, i) => (a, i))).OrderBy(x => x.i).Select(x => x.a));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct); var open = new List<Task<Socket>>(); Exception problem = new SocketException((int)SocketError.HostNotFound);
        async Task<Socket> Try(IPAddress a)
        {
            var s = new Socket(a.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try { await s.ConnectAsync(a, port, stop.Token); return s; } catch { s.Dispose(); throw; }
        }
        try
        {
            while (true)
            {
                if (all.TryDequeue(out var next)) open.Add(Try(next));
                if (open.Count == 0) throw problem;
                var turn = Task.Delay(all.Count > 0 ? 250 : Timeout.Infinite, stop.Token);
                var first = await Task.WhenAny(open.Append(turn)); ct.ThrowIfCancellationRequested();
                if (first is not Task<Socket> t) continue; // nobody answered yet: try one more
                open.Remove(t); if (t.IsCompletedSuccessfully) return t.Result;
                problem = t.Exception?.InnerException ?? problem;
            }
        }
        finally
        {
            stop.Cancel();
            foreach (var t in open) _ = t.ContinueWith(x => { if (x.IsCompletedSuccessfully) x.Result.Dispose(); else _ = x.Exception; }, TaskScheduler.Default); // came second
        }
    }

    string At(string file) => Path.Combine(root, file.Replace('/', '\\'));
    string New(string file) => Path.Combine(work, "new", file.Replace('/', '\\'));
    string Old(string file) => Path.Combine(work, "old", file.Replace('/', '\\'));
    string Mark => Path.Combine(work, "unfinished.txt");

    internal static TimeSpan Patience = TimeSpan.FromSeconds(20);

    /// Asks for the newest release. True when it is newer than this one.
    public async Task<bool> Check()
    {
        try
        {
            using var limit = new CancellationTokenSource(Patience);
            using var r = await http.GetAsync(home + "update.json", HttpCompletionOption.ResponseHeadersRead, limit.Token);
            UpdateInfo? info = null;
            if (r.StatusCode != HttpStatusCode.NotFound) // a release without update.json cannot be installed this way
            {
                r.EnsureSuccessStatusCode(); using var body = await r.Content.ReadAsStreamAsync(limit.Token); using var all = new MemoryStream(); var buf = new byte[1 << 14];
                for (int n; (n = await body.ReadAsync(buf, limit.Token)) > 0; all.Write(buf, 0, n)) if (all.Length > 2_000_000) throw new InvalidDataException("update file too large");
                info = Read(all.ToArray());
            }
            Found = info != null && Version.Parse(info.Version) > current ? info : null; CheckedAt = DateTime.Now; Problem = "";
        }
        catch (Exception e) { Problem = e is InvalidDataException or JsonException ? "The update file on GitHub is damaged" : "Could not reach GitHub"; Log.Write("update check: " + e.Message); }
        return Found != null;
    }

    [GeneratedRegex(@"\A[\w][\w .+()-]*(/[\w][\w .+()-]*)*\z")] private static partial Regex SafePath();

    /// Nothing in the file may point outside Encore's folder or into the user's data.
    public static UpdateInfo Read(byte[] json)
    {
        var i = JsonSerializer.Deserialize<UpdateInfo>(json, J) ?? throw new InvalidDataException("empty update file");
        if (!Version.TryParse(i.Version, out _) || i.Files is not { Count: > 0 and < 5000 } || i.ZipSize is <= 0 or > 2_000_000_000) throw new InvalidDataException("bad update file");
        foreach (var (p, f) in i.Files)
            if (!SafePath().IsMatch(p) || p.Contains("..") || p.StartsWith("data", StringComparison.OrdinalIgnoreCase) || f is not { Size: >= 0, Sha256.Length: 64 }) throw new InvalidDataException("bad entry in update file: " + p);
        return i with { Notes = i.Notes ?? Array.Empty<string>() };
    }

    /// False when Encore sits in a folder it may not change, such as Program Files.
    public bool CanInstall
    {
        get
        {
            if (!work.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return false;
            try { foreach (var d in new[] { root, Path.Combine(root, "app") }) if (Directory.Exists(d)) { var f = Path.Combine(d, ".probe"); File.WriteAllText(f, ""); File.Delete(f); } return true; }
            catch { return false; }
        }
    }

    static string Hash(string file) { using var f = File.OpenRead(file); return Convert.ToHexString(SHA256.HashData(f)); }
    static bool Matches(string file, UpdateFile want) { var fi = new FileInfo(file); return fi.Exists && fi.Length == want.Size && Hash(file).Equals(want.Sha256, StringComparison.OrdinalIgnoreCase); }

    /// Files that are missing here or differ from the release.
    public List<string> Changed(UpdateInfo info) => info.Files.Where(f => !Matches(At(f.Key), f.Value)).Select(f => f.Key).ToList();

    /// Fetches `files` into a staging folder and verifies every one. Files from an interrupted attempt are reused.
    public long Download(UpdateInfo info, List<string> files, Action<double> progress, CancellationToken ct)
    {
        long total = Math.Max(1, files.Sum(f => info.Files[f].Size)), done = 0;
        if (new DriveInfo(Path.GetPathRoot(Path.GetFullPath(work))!).AvailableFreeSpace < total + 200_000_000) throw new IOException("not enough free disk space");
        // The address with the version in it, so a release that appears right now cannot mix with this one.
        using var remote = new RemoteFile(http, home.Replace("/latest/download/", $"/download/v{info.Version}/") + "Encore-portable.zip", info.ZipSize, ct);
        using var zip = new ZipArchive(remote, ZipArchiveMode.Read); var buf = new byte[1 << 16];
        foreach (var p in files)
        {
            var want = info.Files[p]; string dst = New(p);
            if (Matches(dst, want)) { done += want.Size; progress(done / (double)total); continue; }
            var e = zip.GetEntry("Encore/" + p) ?? throw new InvalidDataException(p + " is missing from the release");
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!); remote.Expect(e.CompressedLength + 1024);
            using var src = e.Open(); using var f = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None, 1); using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (int n; (n = src.Read(buf)) > 0;)
            {
                ct.ThrowIfCancellationRequested(); if (f.Length + n > want.Size) break;
                f.Write(buf, 0, n); sha.AppendData(buf, 0, n); done += n; progress(done / (double)total);
            }
            f.Flush(true); // really on the disk before anything is swapped, in case the power fails
            if (!Convert.ToHexString(sha.GetHashAndReset()).Equals(want.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException(p + " did not arrive intact");
        }
        return remote.Received;
    }

    // Virus scanners like to hold a new file for a moment.
    static void Move(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        for (int i = 0; ; i++) try { File.Move(from, to, true); return; } catch (Exception e) when (i < 20 && e is (IOException or UnauthorizedAccessException)) { Thread.Sleep(150); }
    }

    /// Windows lets files that are in use be renamed. That is how a running program can replace itself.
    public void Swap(List<string> files)
    {
        if (Directory.Exists(Path.Combine(work, "old"))) Directory.Delete(Path.Combine(work, "old"), true);
        using (var f = new FileStream(Mark, FileMode.Create)) { f.Write(System.Text.Encoding.UTF8.GetBytes(string.Join('\n', files))); f.Flush(true); }
        try { foreach (var p in files) { if (File.Exists(At(p))) Move(At(p), Old(p)); Move(New(p), At(p)); } }
        catch { Undo(); throw; }
    }

    /// An update was cut short (power loss, crash) or the new version did not start.
    public bool Unfinished => File.Exists(Mark);

    /// Puts the previous files back, from any point at which Swap may have stopped.
    public void Undo()
    {
        foreach (var p in File.ReadAllLines(Mark).Reverse())
        {
            // Swapped in, if the old one was put aside or the new one is no longer staged. A running file cannot be overwritten, only renamed.
            if (File.Exists(At(p)) && (File.Exists(Old(p)) || !File.Exists(New(p)))) Move(At(p), New(p));
            if (File.Exists(Old(p))) Move(Old(p), At(p));
        }
        File.Delete(Mark);
    }

    /// The new version runs: forget the old one.
    public void Finish()
    {
        File.Delete(Mark);
        for (int i = 0; i < 40 && Directory.Exists(work); i++) { try { Directory.Delete(work, true); } catch { Thread.Sleep(500); } } // the old program needs a moment to exit
    }

    /// Starts the new version and waits until it reports that it is up.
    public static bool Handover(string exe, IEnumerable<string> args, string signal, int seconds)
    {
        using var up = new EventWaitHandle(false, EventResetMode.ManualReset, signal);
        var si = new ProcessStartInfo(exe) { UseShellExecute = false }; foreach (var a in args) si.ArgumentList.Add(a);
        Process p; try { p = Process.Start(si)!; } catch (Exception e) { Log.Write("new version did not start: " + e.Message); return false; }
        using (p)
        {
            for (int i = 0; i < seconds * 4; i++) { if (up.WaitOne(250)) return true; if (p.HasExited) { Log.Write($"new version quit with code {p.ExitCode}"); return false; } }
            Log.Write("new version did not answer"); try { p.Kill(true); p.WaitForExit(5000); } catch { }
            return false;
        }
    }
}

/// A file on a web server, readable from any position, so only the parts that are needed travel.
sealed class RemoteFile : Stream
{
    readonly HttpClient http; readonly string url; readonly long length; readonly CancellationToken ct;
    long pos, at, end, expect; Stream? body; HttpResponseMessage? reply; Uri? direct; byte[] tail = Array.Empty<byte>(); readonly byte[] skip = new byte[1 << 14];
    public long Received { get; private set; }

    public RemoteFile(HttpClient http, string url, long length, CancellationToken ct)
    {
        this.http = http; this.url = url; this.length = length; this.ct = ct;
        // A zip's table of contents is at its end, and it gets read in tiny steps. Fetch that part once.
        var t = new byte[Math.Min(length, 1 << 17)]; pos = length - t.Length; expect = t.Length; ReadExactly(t); tail = t; pos = 0;
    }

    /// How much will be read from the next position on.
    public void Expect(long bytes) => expect = bytes;

    void Drop() { body?.Dispose(); reply?.Dispose(); body = null; reply = null; }

    void Connect()
    {
        Drop(); long to = Math.Min(length, pos + Math.Max(expect, 1 << 16));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct); limit.CancelAfter(30_000);
        var q = new HttpRequestMessage(HttpMethod.Get, direct ?? new Uri(url)); q.Headers.Range = new RangeHeaderValue(pos, to - 1);
        reply = http.SendAsync(q, HttpCompletionOption.ResponseHeadersRead, limit.Token).GetAwaiter().GetResult(); reply.EnsureSuccessStatusCode();
        if (reply.StatusCode != HttpStatusCode.PartialContent) throw new NotSupportedException("this network does not allow partial downloads");
        if (reply.Content.Headers.ContentRange?.Length is { } size && size != length) throw new InvalidDataException("the release changed, check again");
        direct = reply.RequestMessage!.RequestUri; // skip GitHub's redirect next time
        body = reply.Content.ReadAsStream(ct); at = pos; end = to;
    }

    int Fetch(Span<byte> b)
    {
        var tmp = ArrayPool<byte>.Shared.Rent(Math.Min(b.Length, 1 << 16));
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct); limit.CancelAfter(30_000); // silence this long means a dead connection
            int n = body!.ReadAsync(tmp.AsMemory(0, Math.Min(b.Length, 1 << 16)), limit.Token).AsTask().GetAwaiter().GetResult();
            if (n == 0) throw new IOException("connection closed early");
            tmp.AsSpan(0, n).CopyTo(b); at += n; Received += n; return n;
        }
        finally { ArrayPool<byte>.Shared.Return(tmp); }
    }

    public override int Read(Span<byte> b)
    {
        if (pos >= length || b.IsEmpty) return 0;
        long tailAt = length - tail.Length;
        if (pos >= tailAt) { int k = (int)Math.Min(b.Length, length - pos); tail.AsSpan((int)(pos - tailAt), k).CopyTo(b); pos += k; return k; }
        for (int tries = 0; ; tries++)
            try
            {
                if (body == null || at > pos || pos - at > 1 << 16 || pos >= end) Connect();
                while (at < pos) Fetch(skip.AsSpan(0, (int)Math.Min(skip.Length, pos - at)));
                int n = Fetch(b.Length > end - at ? b[..(int)(end - at)] : b); pos += n; return n;
            }
            catch (Exception e) when (tries < 4 && !ct.IsCancellationRequested && e is not (NotSupportedException or InvalidDataException))
            {
                Drop(); direct = null; ct.WaitHandle.WaitOne(500 << tries);
            }
    }

    public override int Read(byte[] b, int o, int n) => Read(b.AsSpan(o, n));
    public override long Seek(long o, SeekOrigin w) => pos = w == SeekOrigin.Begin ? o : w == SeekOrigin.Current ? pos + o : length + o;
    public override long Position { get => pos; set => pos = value; }
    public override long Length => length;
    public override bool CanRead => true; public override bool CanSeek => true; public override bool CanWrite => false;
    public override void Flush() { }
    public override void SetLength(long v) => throw new NotSupportedException();
    public override void Write(byte[] b, int o, int n) => throw new NotSupportedException();
    protected override void Dispose(bool d) { Drop(); base.Dispose(d); }
}
