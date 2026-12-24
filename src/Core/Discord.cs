using System.IO.Pipes;
using System.Text;
using System.Text.Json;
namespace Encore;

/// Shows "Encore" on the user's Discord profile by talking to the Discord app on this PC over its local pipe.
/// It needs the public ID of a Discord application; Discord shows that application's name and icon.
sealed class DiscordPresence : IDisposable
{
    /// Public (not secret) application ID from https://discord.com/developers/applications
    public const string DefaultAppId = "";

    readonly Func<(bool on, string appId, string details, string state)> get; readonly string pipeName;
    readonly CancellationTokenSource stop = new(); readonly Task loop; readonly long started = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    public string Status { get; private set; } = "";

    public DiscordPresence(Func<(bool, string, string, string)> state, string pipe = "discord-ipc-") { get = state; pipeName = pipe; loop = Task.Run(Loop); }

    async Task Loop()
    {
        NamedPipeClientStream? p = null; string shown = "", connectedId = ""; double lastSend = -99, retryAt = 0;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var (on, id, details, state) = get(); bool want = on && id != "";
                if (p != null && (!want || id != connectedId)) { p.Dispose(); p = null; shown = ""; } // closing the pipe clears the presence
                if (!want) Status = on ? "Needs a Discord application ID" : "";
                else if (p == null && Clock.Now >= retryAt)
                {
                    retryAt = Clock.Now + 15; p = await Connect(id);
                    if (p != null) { connectedId = id; Status = "Connected"; lastSend = -99; }
                }
                string now = details + "\n" + state;
                if (p != null && (now != shown || Clock.Now - lastSend > 60) && Clock.Now - lastSend > 5) // also a heartbeat that notices Discord closing
                {
                    var msg = JsonSerializer.Serialize(new
                    {
                        cmd = "SET_ACTIVITY", nonce = Guid.NewGuid().ToString(),
                        args = new { pid = Environment.ProcessId, activity = new { details, state, timestamps = new { start = started }, assets = new { large_image = "encore", large_text = "Encore" } } }
                    });
                    await Send(p, 1, msg); var (op, reply) = await Receive(p);
                    if (op == 2) throw new IOException("closed by Discord: " + reply);
                    if (reply.Contains("\"evt\":\"ERROR\"")) Log.Write("discord: " + reply);
                    shown = now; lastSend = Clock.Now;
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception e) { if (p != null) Log.Write("discord: " + e.Message); p?.Dispose(); p = null; shown = ""; Status = "Discord is not running"; }
            try { await Task.Delay(1000, stop.Token); } catch (OperationCanceledException) { }
        }
        p?.Dispose();
    }

    async Task<NamedPipeClientStream?> Connect(string id)
    {
        // List the pipes; testing one with File.Exists would open and drop a connection.
        foreach (var name in Directory.GetFiles(@"\\.\pipe\").Select(x => Path.GetFileName(x)).Where(x => x.StartsWith(pipeName)).Order())
        {
            var p = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await p.ConnectAsync(500, stop.Token);
                await Send(p, 0, JsonSerializer.Serialize(new { v = 1, client_id = id })); var (op, reply) = await Receive(p);
                if (op == 1 && reply.Contains("\"READY\"")) return p;
                Status = reply.Contains("4000") ? "Discord does not know that application ID" : "Discord refused the connection"; Log.Write("discord: " + reply); p.Dispose(); return null;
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
