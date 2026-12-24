namespace Encore;

/// One GOP (about a second) of MPEG-TS. Always starts on a keyframe, so any run of chunks is a valid stream.
sealed class Chunk
{
    public List<byte[]>? Blocks = new();
    public int Length, Refs = 1, Readers;
    public double Start, End;
    public string Signature = "";
    public string? File;
}

/// A run of chunks pinned in place while a clip is being written.
sealed class Snapshot : IDisposable
{
    readonly VideoBuffer owner; readonly List<(Chunk c, int len)> parts; int disposed;
    public readonly double Start, End;
    public string Signature => parts[^1].c.Signature;
    internal Snapshot(VideoBuffer o, List<(Chunk, int)> p) { owner = o; parts = p; Start = p[0].Item1.Start; End = p[^1].Item1.End; }

    public void CopyTo(Stream dst)
    {
        foreach (var (c, len) in parts)
        {
            List<byte[]>? blocks; string? file;
            lock (owner.Sync) { blocks = c.Blocks; file = c.File; }
            if (blocks == null)
            {
                using var f = new FileStream(file!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 18, FileOptions.SequentialScan);
                f.CopyTo(dst); continue;
            }
            for (int i = 0, left = len; left > 0; i++)
            {
                byte[] b; lock (owner.Sync) b = blocks[i];
                int n = Math.Min(left, VideoBuffer.BlockSize); dst.Write(b, 0, n); left -= n;
            }
        }
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lock (owner.Sync) foreach (var (c, _) in parts) { if (--c.Readers == 0 && c.File != null) owner.FreeBlocks(c); owner.Drop(c); }
    }
}

/// Rolling buffer of encoded video. Memory blocks are pooled, so steady-state recording allocates nothing
/// and never causes garbage-collection pauses. Long buffers spill finished chunks to disk. Memory use has a hard
/// ceiling: if anything goes wrong (a stuck disk, a runaway encoder), the oldest video goes, never the PC.
sealed class VideoBuffer
{
    public const int BlockSize = 188 * 1394;
    const double Wrap = 8589934592.0 / 90000; // 33-bit PTS
    public readonly object Sync = new();
    readonly LinkedList<Chunk> chunks = new();
    readonly Stack<byte[]> pool = new();
    readonly byte[] packet = new byte[188], pat = new byte[188], pmt = new byte[188];
    int fill, pmtPid = -1, blocksOut;
    bool havePat, havePmt, waitingKey = true;
    string signature = ""; Func<double, double>? label;

    public double KeepSeconds = 40;
    public bool ToDisk;
    /// An eighth of the PC's memory, between 0.5 and 2 GB.
    public static readonly long RamLimit = Math.Clamp(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 8, 500_000_000, 2_000_000_000);
    public long MaxRam = RamLimit;
    public double LastPts { get; private set; } = double.NegativeInfinity;
    public long Frames { get; private set; }

    public VideoBuffer()
    {
        foreach (var f in Directory.GetFiles(Paths.Temp)) try { File.Delete(f); } catch { } // leftovers from a crash
        new Thread(SpillLoop) { IsBackground = true, Name = "buffer spill", Priority = ThreadPriority.BelowNormal }.Start();
    }

    public (double seconds, long ramBytes) Usage
    {
        get { lock (Sync) return (chunks.Count == 0 ? 0 : Math.Max(0, chunks.Last!.Value.End - chunks.First!.Value.Start), (long)blocksOut * BlockSize); }
    }

    /// Called when a new ffmpeg process starts feeding us. `realTime` turns the time a frame says into the time it belongs to.
    public void BeginSession(string sig, Func<double, double>? realTime = null) { lock (Sync) { signature = sig; label = realTime; fill = 0; havePat = havePmt = false; pmtPid = -1; waitingKey = true; } }

    public void Clear() { lock (Sync) { while (chunks.First != null) Evict(); pool.Clear(); waitingKey = true; LastPts = double.NegativeInfinity; } }

    public void Write(byte[] data, int count)
    {
        lock (Sync)
        {
            int i = 0;
            while (i < count)
            {
                if (fill == 0 && data[i] != 0x47) { i++; continue; }
                int n = Math.Min(188 - fill, count - i);
                Buffer.BlockCopy(data, i, packet, fill, n); fill += n; i += n;
                if (fill == 188) { fill = 0; Packet(); }
            }
        }
    }

    void Packet()
    {
        var p = packet;
        int pid = (p[1] & 0x1f) << 8 | p[2], afc = p[3] >> 4 & 3, pos = 4;
        bool unitStart = (p[1] & 0x40) != 0, keyframe = false;
        if ((afc & 2) != 0) { int al = p[4]; if (al > 0) keyframe = (p[5] & 0x40) != 0; pos = 5 + al; }

        if (pid == 0)
        {
            if (unitStart && pos + 13 + p[pos] <= 188) { int s = pos + 1 + p[pos]; pmtPid = (p[s + 10] & 0x1f) << 8 | p[s + 11]; }
            Buffer.BlockCopy(p, 0, pat, 0, 188); havePat = true;
        }
        else if (pid == pmtPid) { Buffer.BlockCopy(p, 0, pmt, 0, 188); havePmt = true; }
        else if (pid == 0x100 && unitStart && pos + 14 <= 188 && p[pos] == 0 && p[pos + 1] == 0 && p[pos + 2] == 1 && (p[pos + 7] & 0x80) != 0)
        {
            int q = pos + 9;
            long raw = Stamp(p, q);
            double t = raw / 90000.0; t += Math.Round((Clock.Now - t) / Wrap) * Wrap;
            if (label != null)
            {
                double real = label(t); long by = (long)Math.Round((real - t) * 90000); t = real;
                if (by != 0) { Stamp(p, q, raw + by); if ((p[pos + 7] & 0x40) != 0 && pos + 19 <= 188) Stamp(p, q + 5, Stamp(p, q + 5) + by); }
            }
            Frames++;
            if (keyframe && havePat && havePmt) NewChunk(t);
            else if (!waitingKey && (long)blocksOut * BlockSize > MaxRam + 100_000_000) { Log.Write("buffer over its memory limit, starting over"); Clear(); } // an encoder without keyframes
            if (waitingKey) return;
            LastPts = t; chunks.Last!.Value.End = t;
        }
        if (!waitingKey) Append(p);
    }

    static long Stamp(byte[] p, int q) => (long)(p[q] >> 1 & 7) << 30 | (long)p[q + 1] << 22 | (long)(p[q + 2] >> 1) << 15 | (long)p[q + 3] << 7 | (long)p[q + 4] >> 1;
    static void Stamp(byte[] p, int q, long v)
    {
        p[q] = (byte)(p[q] & 0xF1 | (int)(v >> 30 & 7) << 1); p[q + 1] = (byte)(v >> 22); p[q + 2] = (byte)((int)(v >> 15 & 0x7F) << 1 | 1); p[q + 3] = (byte)(v >> 7); p[q + 4] = (byte)((int)(v & 0x7F) << 1 | 1);
    }

    void NewChunk(double t)
    {
        waitingKey = false;
        chunks.AddLast(new Chunk { Start = t, End = t, Signature = signature });
        Append(pat); Append(pmt);
        while (chunks.Count > 1 && (chunks.First!.Next!.Value.Start < t - KeepSeconds || (long)blocksOut * BlockSize > MaxRam)) Evict();
        if (ToDisk) Monitor.Pulse(Sync);
    }

    void Append(byte[] p)
    {
        var c = chunks.Last!.Value; int off = c.Length % BlockSize;
        if (off == 0) { c.Blocks!.Add(pool.Count > 0 ? pool.Pop() : GC.AllocateUninitializedArray<byte>(BlockSize)); blocksOut++; }
        Buffer.BlockCopy(p, 0, c.Blocks![^1], off, 188); c.Length += 188;
    }

    void Evict() { var c = chunks.First!.Value; chunks.RemoveFirst(); Drop(c); }

    /// Caller holds Sync.
    internal void Drop(Chunk c)
    {
        if (--c.Refs > 0) return;
        FreeBlocks(c);
        if (c.File != null) try { File.Delete(c.File); } catch { }
    }

    internal void FreeBlocks(Chunk c)
    {
        if (c.Blocks == null) return;
        foreach (var b in c.Blocks) { blocksOut--; pool.Push(b); } // always reused, so there are never more blocks than were needed at once
        c.Blocks = null;
    }

    /// Moves finished chunks to disk, oldest first. There is no queue: whatever it cannot keep up with simply stays in
    /// memory until it is evicted.
    void SpillLoop()
    {
        double retryAt = 0;
        while (true)
        {
            Chunk? c = null;
            lock (Sync)
            {
                if (ToDisk && Clock.Now >= retryAt) c = chunks.FirstOrDefault(x => x.File == null && x != chunks.Last!.Value);
                if (c == null) { Monitor.Wait(Sync, ToDisk ? 1000 : Timeout.Infinite); continue; }
                c.Refs++;
            }
            try
            {
                var path = Path.Combine(Paths.Temp, Guid.NewGuid().ToString("N") + ".ts");
                using (var f = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1))
                {
                    int left = c.Length;
                    foreach (var b in c.Blocks!) { int n = Math.Min(left, BlockSize); f.Write(b, 0, n); left -= n; }
                }
                lock (Sync) { c.File = path; if (c.Readers == 0) FreeBlocks(c); }
            }
            catch (Exception e) { retryAt = Clock.Now + 30; Log.Write("buffer to disk failed, using memory: " + e.Message); }
            lock (Sync) Drop(c);
        }
    }

    /// Chunks covering [start, end], beginning on the keyframe at or before `start`.
    public Snapshot? Take(double start, double end)
    {
        lock (Sync)
        {
            var list = new List<(Chunk, int)>(); Chunk? next = null;
            for (var n = chunks.Last; n != null; n = n.Previous)
            {
                var c = n.Value;
                if (c.Start >= end) continue;
                // Never join across a settings/resolution change or a long capture gap.
                if (next != null && (c.Signature != next.Signature || next.Start - c.End > 3)) break;
                list.Add((c, c.Length)); next = c;
                if (c.Start <= start) break;
            }
            if (list.Count == 0) return null;
            list.Reverse();
            foreach (var (c, _) in list) { c.Refs++; c.Readers++; }
            return new Snapshot(this, list);
        }
    }
}
