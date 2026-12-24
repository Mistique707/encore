using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Encore;

/// Updates a make-believe Encore folder from a web server on this PC that can be told to misbehave.
static class UpdateTests
{
    enum Fault { None, NoRange, Drop, Missing, Garbage, Stall }

    sealed class Server : IDisposable
    {
        readonly HttpListener l = new(); public readonly string Home; public byte[] Zip = Array.Empty<byte>(); public string Json = ""; public Fault Fault; public int Requests, Drops; public List<string> Seen = new();
        public Server(int port) { l.Prefixes.Add($"http://localhost:{port}/"); l.Start(); Home = $"http://localhost:{port}/releases/latest/download/"; _ = Loop(); }
        async Task Loop() { while (l.IsListening) { HttpListenerContext c; try { c = await l.GetContextAsync(); } catch { return; } _ = Task.Run(() => { try { Serve(c); } catch { try { c.Response.Abort(); } catch { } } }); } }
        void Serve(HttpListenerContext c)
        {
            var path = c.Request.Url!.AbsolutePath; lock (Seen) Seen.Add(path + " " + c.Request.Headers["Range"]); Interlocked.Increment(ref Requests); var r = c.Response;
            if (path.EndsWith("update.json"))
            {
                if (Fault == Fault.Missing) { r.StatusCode = 404; r.Close(); return; }
                var j = Encoding.UTF8.GetBytes(Fault == Fault.Garbage ? "<html>oops" : Json); r.ContentLength64 = j.Length;
                if (Fault == Fault.Stall) { r.OutputStream.Write(j, 0, j.Length / 2); r.OutputStream.Flush(); Thread.Sleep(6000); r.Abort(); return; }
                r.OutputStream.Write(j); r.Close(); return;
            }
            // Like GitHub: the public address only points to where the file really is.
            if (path.StartsWith("/releases/")) { r.StatusCode = 302; r.RedirectLocation = "/files" + path; r.Close(); return; }
            int from = 0, to = Zip.Length - 1;
            if (c.Request.Headers["Range"] is { } h && Fault != Fault.NoRange) { var m = h.Replace("bytes=", "").Split('-'); from = int.Parse(m[0]); to = Math.Min(to, int.Parse(m[1])); r.StatusCode = 206; r.AddHeader("Content-Range", $"bytes {from}-{to}/{Zip.Length}"); }
            r.ContentLength64 = to - from + 1;
            if (Fault == Fault.Drop && Interlocked.Increment(ref Drops) % 3 != 0) { r.OutputStream.Write(Zip, from, (to - from + 1) / 2); r.OutputStream.Flush(); r.Abort(); return; } // two of three connections break half-way
            r.OutputStream.Write(Zip, from, to - from + 1); r.Close();
        }
        public void Dispose() { try { l.Stop(); l.Close(); } catch { } }
    }

    static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b));
    static string Tree(string dir) => string.Join("\n", Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Where(f => !f.Contains(@"\data\update\")).Order().Select(f => f[dir.Length..] + " " + Sha(File.ReadAllBytes(f))));

    public static async Task Run(Action<bool, string> check, string[] args)
    {
        string dir = Path.Combine(Paths.Temp, "update-test"); if (Directory.Exists(dir)) Directory.Delete(dir, true);
        string root = Path.Combine(dir, "Encoré ゲー") + "\\", work = Path.Combine(root, "data", "update"); var rng = new Random(5); byte[] Rnd(int n) { var b = new byte[n]; rng.NextBytes(b); return b; }

        // version 1: what is installed. version 2: one file changed, one new, one 12 MB file unchanged.
        var v1 = new Dictionary<string, byte[]> { ["Encore.exe"] = Rnd(150_000), ["app/Encore.dll"] = Rnd(300_000), ["app/other.dll"] = Rnd(90_000), ["engine/big.dll"] = Rnd(12_000_000), ["voice/am/final.mdl"] = Rnd(3_000_000), ["README.txt"] = Encoding.UTF8.GetBytes("one") };
        var v2 = new Dictionary<string, byte[]>(v1) { ["app/Encore.dll"] = Rnd(320_000), ["app/extra/new.dll"] = Rnd(70_000), ["README.txt"] = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("two ", 5000))) };
        void Put(Dictionary<string, byte[]> files) { foreach (var (p, b) in files) { var f = Path.Combine(root, p.Replace('/', '\\')); Directory.CreateDirectory(Path.GetDirectoryName(f)!); File.WriteAllBytes(f, b); } }
        Put(v1); File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(root, "data")).FullName, "settings.json"), "{\"mine\":1}"); File.WriteAllText(Path.Combine(root, "my note.txt"), "keep me");
        var ms = new MemoryStream(); using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true)) foreach (var (p, b) in v2) { using var s = z.CreateEntry("Encore/" + p, CompressionLevel.Optimal).Open(); s.Write(b); }
        string Json(string version, Dictionary<string, byte[]> files) => JsonSerializer.Serialize(new { version, notes = new[] { "First.", "Second." }, zipSize = ms.Length, files = files.ToDictionary(f => f.Key, f => new { size = f.Value.Length, sha256 = Sha(f.Value).ToLowerInvariant() }) });
        using var web = new Server(48123) { Zip = ms.ToArray(), Json = Json("1.2.0", v2) }; string original = Tree(root);
        Updater Make(string version = "1.1.0", string? home = null) => new(root, work, Version.Parse(version), home ?? web.Home);
        double last = 0; bool rising = true; void Progress(double p) { rising &= p >= last && p <= 1.0001; last = p; }
        long Get(Updater u, List<string> f) { last = 0; return u.Download(u.Found!, f, Progress, CancellationToken.None); }

        var a = Make(); check(await a.Check() && a.Found!.Version == "1.2.0" && a.Found.Notes.Length == 2, "finds the newer version and its notes");
        check(!await Make("1.2.0").Check() && !await Make("1.10.0").Check(), "stays quiet when this version is the same or newer");
        check(a.CanInstall, "knows that this folder can be updated");
        var changed = a.Changed(a.Found!); check(changed.ToHashSet().SetEquals(new[] { "README.txt", "app/Encore.dll", "app/extra/new.dll" }), "picks only the files that differ: " + string.Join(", ", changed));
        long got = Get(a, changed); check(got < 900_000 && rising && last > 0.999, $"downloads {got / 1000} KB of a {ms.Length / 1000} KB release");
        check(web.Seen.Any(x => x.StartsWith("/releases/download/v1.2.0/Encore-portable.zip")) && web.Seen.Where(x => x.Contains(".zip")).All(x => !x.Contains("latest")), "asks for that exact version, not for \"latest\"");
        check(Tree(root) == original, "nothing changes before everything is verified");
        a.Swap(changed); check(a.Unfinished && v2.All(f => File.ReadAllBytes(Path.Combine(root, f.Key)).SequenceEqual(f.Value)), "swaps the new files in");
        check(File.ReadAllText(Path.Combine(root, "data", "settings.json")) == "{\"mine\":1}" && File.ReadAllText(Path.Combine(root, "my note.txt")) == "keep me", "settings and other files stay");
        a.Undo(); check(!a.Unfinished && Tree(root) == original, "undo brings back every old file exactly");
        long again = Get(a, changed); check(again < 200_000, $"a second attempt reuses the finished downloads ({again / 1000} KB)");

        // A swap that stops half-way, at every possible point.
        bool all = true;
        foreach (bool stale in new[] { false, true }) for (int cut = 0; cut <= changed.Count * 2; cut++)
        {
            Get(a, changed); string old = Path.Combine(work, "old"); if (Directory.Exists(old)) Directory.Delete(old, true); File.WriteAllText(Path.Combine(work, "unfinished.txt"), string.Join('\n', changed)); int step = 0;
            foreach (var p in changed)
            {
                string at = Path.Combine(root, p.Replace('/', '\\')), nw = Path.Combine(work, "new", p.Replace('/', '\\')), od = Path.Combine(old, p.Replace('/', '\\')); Directory.CreateDirectory(Path.GetDirectoryName(od)!); Directory.CreateDirectory(Path.GetDirectoryName(at)!);
                if (step++ < cut && File.Exists(at)) File.Move(at, od); if (step++ < cut) File.Move(nw, at);
                if (stale && File.Exists(od) && !File.Exists(nw)) File.WriteAllBytes(nw, Rnd(500)); // left over from an earlier attempt
            }
            var b = Make(); all &= b.Unfinished; b.Undo(); all &= Tree(root) == original && !b.Unfinished; b.Undo_IfAny();
        }
        check(all, "a swap cut short at any point is undone completely");

        using (File.Open(Path.Combine(root, "README.txt"), FileMode.Open, FileAccess.Read, FileShare.Read)) // no sharing for delete: it cannot be renamed
        {
            Get(a, changed); bool threw = false; try { a.Swap(changed); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { threw = true; }
            check(threw && !a.Unfinished && Tree(root) == original, "a locked file stops the update and leaves everything as it was");
        }

        web.Fault = Fault.Drop; Directory.Delete(work, true); web.Drops = 0; Get(a, changed); a.Swap(changed); a.Finish(); check(web.Drops > 3 && !Directory.Exists(work) && v2.All(f => File.ReadAllBytes(Path.Combine(root, f.Key)).SequenceEqual(f.Value)), $"survives dropped connections ({web.Drops} connections, 2 of 3 broken) and cleans up");
        web.Fault = Fault.None; check(a.Changed(a.Found!).Count == 0, "afterwards nothing differs from the release"); Put(v1); File.Delete(Path.Combine(root, "app", "extra", "new.dll"));

        web.Fault = Fault.NoRange; string msg = ""; try { Get(a, changed); } catch (Exception e) { msg = e.Message; } check(msg.Contains("partial"), "a network without partial downloads gives a clear message: " + msg);
        web.Fault = Fault.None; var bad = new Dictionary<string, byte[]>(v2) { ["app/Encore.dll"] = Rnd(320_000) }; web.Json = Json("1.2.0", bad); if (Directory.Exists(work)) Directory.Delete(work, true); await a.Check(); msg = ""; try { Get(a, a.Changed(a.Found!)); } catch (Exception e) { msg = e.Message; }
        check(msg.Contains("did not arrive intact") && !a.Unfinished, "a damaged download is refused: " + msg);
        web.Fault = Fault.Missing; var c = Make(); check(!await c.Check() && c.Problem == "", "a release without update.json is ignored quietly");
        web.Fault = Fault.Garbage; check(!await c.Check() && c.Problem.Contains("damaged"), "a damaged update file is reported");
        var off = Make(home: "http://localhost:48999/releases/latest/download/"); check(!await off.Check() && off.Problem.Contains("reach"), "being offline is no drama: " + off.Problem);
        using (var stop = new CancellationTokenSource(1)) { web.Fault = Fault.None; web.Json = Json("1.2.0", v2); await a.Check(); if (Directory.Exists(work)) Directory.Delete(work, true); bool cancelled = false; try { a.Download(a.Found!, changed, _ => stop.Cancel(), stop.Token); } catch (OperationCanceledException) { cancelled = true; } check(cancelled, "a download can be cancelled"); }

        web.Fault = Fault.Stall; Updater.Patience = TimeSpan.FromSeconds(2); var w = System.Diagnostics.Stopwatch.StartNew(); bool any = await Make().Check(); check(!any && w.Elapsed.TotalSeconds < 4, $"a connection that falls silent half-way ends the check ({w.Elapsed.TotalSeconds:F1} s)");
        Updater.Patience = TimeSpan.FromSeconds(20); web.Fault = Fault.None; check(await Make().Check(), "and the next check works again");

        // 192.0.2.x is reserved for examples: nothing ever answers there. Some providers block one of GitHub's addresses just like that.
        var ear = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); ear.Start(); int port = ((IPEndPoint)ear.LocalEndpoint).Port;
        async Task<string> Dial(int port, params IPAddress[] to)
        {
            w.Restart(); using var limit = new CancellationTokenSource(3000);
            try { using var c = await Updater.Connect(to, port, limit.Token); return ((IPEndPoint)c.RemoteEndPoint!).Address.ToString(); } catch (Exception e) { return e is OperationCanceledException ? "gave up" : e.GetType().Name; }
        }
        IPAddress Ip(string a) => IPAddress.Parse(a); string to;
        to = await Dial(port, Ip("127.0.0.1"), Ip("192.0.2.1")); check(to == "127.0.0.1" && w.Elapsed.TotalSeconds < 0.2, $"an address that works is used at once ({w.ElapsedMilliseconds} ms)");
        to = await Dial(port, Ip("192.0.2.1"), Ip("192.0.2.2"), Ip("127.0.0.1")); check(to == "127.0.0.1" && w.Elapsed.TotalSeconds < 1, $"two dead addresses in front of it cost {w.ElapsedMilliseconds} ms");
        to = await Dial(port, Ip("::1"), Ip("2001:db8::1"), Ip("2001:db8::2"), Ip("127.0.0.1")); check(to == "127.0.0.1" && w.Elapsed.TotalSeconds < 0.6, $"broken IPv6 costs {w.ElapsedMilliseconds} ms");
        to = await Dial(port, Ip("192.0.2.1"), Ip("192.0.2.2")); check(to == "gave up" && w.Elapsed.TotalSeconds < 3.5, $"only dead addresses: {to} after {w.Elapsed.TotalSeconds:F1} s"); check(await Dial(port) == "SocketException", "no address at all is an ordinary error"); ear.Stop();

        if (args.Contains("github"))
        {
            // The real server through Encore's own connection, seen by a version 1.0.0.
            foreach (var h in new[] { "github.com", "release-assets.githubusercontent.com" })
                foreach (var a1 in await Dns.GetHostAddressesAsync(h))
                {
                    string alone = await Dial(443, a1); var others = (await Dns.GetHostAddressesAsync(h)).Where(x => !x.Equals(a1)); to = await Dial(443, others.Prepend(a1).ToArray());
                    check(IPAddress.TryParse(to, out _) && w.Elapsed.TotalSeconds < 1.5, $"{h}: {a1} {(alone == "gave up" ? "does not answer from here" : "answers")}, connected to {to} in {w.ElapsedMilliseconds} ms");
                }
            var real = new Updater(root, work, new Version(1, 0, 0), Updater.Home); w.Restart(); bool found = await real.Check(); check(found && w.Elapsed.TotalSeconds < 10, $"GitHub: found {real.Found?.Version} in {w.Elapsed.TotalSeconds:F1} s {real.Problem}");
            if (Directory.Exists(work)) Directory.Delete(work, true); w.Restart(); long bytes = found ? real.Download(real.Found!, new() { "README.txt", "app/Encore.dll" }, _ => { }, CancellationToken.None) : 0;
            check(bytes is > 0 and < 3_000_000 && w.Elapsed.TotalSeconds < 15, $"GitHub: two files out of the real {real.Found?.ZipSize / 1_000_000} MB zip, verified, with {bytes / 1000} KB of traffic in {w.Elapsed.TotalSeconds:F1} s");
        }
        Directory.Delete(dir, true);
    }

    static void Undo_IfAny(this Updater u) { if (u.Unfinished) u.Undo(); }
}
