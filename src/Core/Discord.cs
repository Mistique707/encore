using System.IO.Pipes;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
namespace Encore;

/// What friends see on the profile card. While clipping a game, line 1 is also the text in Discord's member list.
sealed record Presence(string Line1, string? Line2, DateTime Since)
{
    /// Names only programs that are certainly games, so a full-screen document or video never shows up on a profile.
    public static Presence For(GameInfo? game, bool clipping, DateTime started) =>
        clipping && game is { Sure: true } ? new("Clipping " + game.Name, Tagline, game.Since) : new(Tagline, null, started);
    public const string Tagline = "Better than Medal";
}

/// Shows "Encore" on the user's Discord profile by talking to the Discord app on this PC over its local pipe.
sealed class DiscordPresence : IDisposable
{
    /// Public (not secret) application ID from https://discord.com/developers/applications. Discord shows its name.
    public const string AppId = "1585608525202198562";
    const string Picture = "https://raw.githubusercontent.com/Mistique707/encore/main/assets/discord.png";

    readonly Func<Presence?> get; readonly string pipeName;
    readonly CancellationTokenSource stop = new(); readonly Task loop;
    static readonly JsonSerializerOptions J = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    public string Status { get; private set; } = "";
    public Action<string>? Replied;     // for tests

    /// `state` returns null while the presence should be off.
    public DiscordPresence(Func<Presence?> state, string pipe = "discord-ipc-") { get = state; pipeName = pipe; loop = Task.Run(Loop); }

    static object Activity(Presence p) => new
    {
        type = 0, details = p.Line1.Length > 128 ? p.Line1[..128] : p.Line1, state = p.Line2, status_display_type = p.Line2 == null ? 0 : 2,
        timestamps = new { start = new DateTimeOffset(p.Since).ToUnixTimeSeconds() }, assets = new { large_image = Picture, large_text = "Encore" }
    };

    async Task Loop()
    {
        NamedPipeClientStream? p = null; Presence? shown = null; double lastSend = -99, retryAt = 0;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var want = get();
                if (want == null) { p?.Dispose(); p = null; shown = null; Status = ""; } // closing the pipe clears the presence
                else if (p == null && Clock.Now >= retryAt) { retryAt = Clock.Now + 15; p = await Connect(); if (p != null) { Status = "Connected"; shown = null; lastSend = -99; } }
                if (p != null && want != null && (want != shown || Clock.Now - lastSend > 60) && Clock.Now - lastSend > 5) // also a heartbeat that notices Discord closing
                {
                    await Send(p, 1, JsonSerializer.Serialize(new { cmd = "SET_ACTIVITY", nonce = Guid.NewGuid().ToString(), args = new { pid = Environment.ProcessId, activity = Activity(want) } }, J));
                    var (op, reply) = await Receive(p); Replied?.Invoke(reply);
                    if (op == 2) throw new IOException("closed by Discord: " + reply);
                    if (reply.Contains("\"evt\":\"ERROR\"")) Log.Write("discord: " + reply);
                    shown = want; lastSend = Clock.Now;
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception e) { if (p != null) Log.Write("discord: " + e.Message); p?.Dispose(); p = null; shown = null; Status = "Discord is not running"; }
            try { await Task.Delay(1000, stop.Token); } catch (OperationCanceledException) { }
        }
        p?.Dispose();
    }

    async Task<NamedPipeClientStream?> Connect()
    {
        // List the pipes; testing one with File.Exists would open and drop a connection.
        foreach (var name in Directory.GetFiles(@"\\.\pipe\").Select(x => Path.GetFileName(x)).Where(x => x.StartsWith(pipeName)).Order())
        {
            var p = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await p.ConnectAsync(500, stop.Token);
                await Send(p, 0, JsonSerializer.Serialize(new { v = 1, client_id = AppId })); var (op, reply) = await Receive(p);
                if (op == 1 && reply.Contains("\"READY\"")) return p;
                Status = "Discord refused the connection"; Log.Write("discord: " + reply); p.Dispose(); return null;
            }
            catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException) { p.Dispose(); }
        }
        Status = "Discord is not running"; return null;
    }

    CancellationTokenSource Limit() { var c = CancellationTokenSource.CreateLinkedTokenSource(stop.Token); c.CancelAfter(5000); return c; }

    async Task Send(Stream p, int op, string json)
    {
        var body = Encoding.UTF8.GetBytes(json); var b = new byte[8 + body.Length];
        BitConverter.TryWriteBytes(b, op); BitConverter.TryWriteBytes(b.AsSpan(4), body.Length); body.CopyTo(b, 8);
        using var c = Limit(); await p.WriteAsync(b, c.Token);
    }

    async Task<(int op, string json)> Receive(Stream p)
    {
        while (true)
        {
            using var c = Limit(); var h = new byte[8]; await p.ReadExactlyAsync(h, c.Token);
            int op = BitConverter.ToInt32(h), n = BitConverter.ToInt32(h, 4); if (n is < 0 or > 1_000_000) throw new IOException("bad reply");
            var b = new byte[n]; await p.ReadExactlyAsync(b, c.Token); var s = Encoding.UTF8.GetString(b);
            if (op != 3) return (op, s);
            await Send(p, 4, s); // ping
        }
    }

    public void Dispose() { stop.Cancel(); try { loop.Wait(1500); } catch { } }
}
