using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Encore;

/// When a game changes the display mode, Windows ends every screen capture: asking for the next picture returns DXGI_ERROR_ACCESS_LOST. Changing the mode
/// for a test would make the screens flicker, so this makes that function return the error in the test's own ffmpeg process, and nowhere else.
static unsafe class LostTest
{
    [DllImport("dxgi.dll")] static extern int CreateDXGIFactory1(in Guid iid, out IntPtr factory);
    [DllImport("d3d11.dll")] static extern int D3D11CreateDevice(IntPtr adapter, int type, IntPtr software, uint flags, IntPtr levels, uint count, uint sdk, out IntPtr device, IntPtr level, IntPtr context);
    [DllImport("kernel32.dll")] static extern bool VirtualProtectEx(IntPtr p, IntPtr at, nint n, uint protect, out uint old);
    [DllImport("kernel32.dll")] static extern bool WriteProcessMemory(IntPtr p, IntPtr at, byte[] b, nint n, IntPtr done);
    static IntPtr Fn(IntPtr o, int slot) => Marshal.ReadIntPtr(Marshal.ReadIntPtr(o), slot * IntPtr.Size);

    /// Where AcquireNextFrame starts. Windows' own libraries are at the same address in every process.
    static IntPtr AcquireNextFrame(DisplayInfo d)
    {
        var all = new List<IntPtr>(); IntPtr Got(int hr, IntPtr p, string what) { if (hr < 0) throw new Exception($"{what}: {hr:X8}"); all.Add(p); return p; }
        try
        {
            IntPtr p; var f = Got(CreateDXGIFactory1(new Guid("770aae78-f26f-4dba-a829-253c83d1b387"), out p), p, "factory");
            var ad = Got(((delegate* unmanaged<IntPtr, uint, IntPtr*, int>)Fn(f, 7))(f, (uint)d.Adapter, &p), p, "adapter");
            var op = Got(((delegate* unmanaged<IntPtr, uint, IntPtr*, int>)Fn(ad, 7))(ad, (uint)d.Output, &p), p, "output");
            var id = new Guid("00cddea8-939b-4b83-a340-a685226666cc"); var op1 = Got(Marshal.QueryInterface(op, in id, out p), p, "output 1");
            var dev = Got(D3D11CreateDevice(ad, 0, IntPtr.Zero, 0, IntPtr.Zero, 0, 7, out p, IntPtr.Zero, IntPtr.Zero), p, "device");
            var dup = Got(((delegate* unmanaged<IntPtr, IntPtr, IntPtr*, int>)Fn(op1, 22))(op1, dev, &p), p, "duplication");
            return Fn(dup, 8);
        }
        finally { all.Reverse(); foreach (var x in all) if (x != IntPtr.Zero) Marshal.Release(x); }
    }

    public static void Run(Action<bool, string> check, string display)
    {
        var at = AcquireNextFrame(Displays.Pick(display, IntPtr.Zero)!); var field = typeof(Recorder).GetField("proc", BindingFlags.NonPublic | BindingFlags.Instance)!;
        using var e = new Engine(new Settings { ClipSeconds = 15, Voice = false, MicAudio = false, PcAudio = false, Display = display }); e.Start(); var r = e.Recorder;
        for (int i = 1; i <= 3; i++)
        {
            double t0 = Clock.Now; while (!e.Buffering && Clock.Now - t0 < 15) Thread.Sleep(20); Thread.Sleep(6500);
            int before = r.Restarts; double last = r.Buffer.LastPts; var h = ((Process)field.GetValue(r)!).Handle;
            bool set = VirtualProtectEx(h, at, 6, 0x40, out _) && WriteProcessMemory(h, at, new byte[] { 0xB8, 0x26, 0x00, 0x7A, 0x88, 0xC3 }, 6, IntPtr.Zero); // mov eax, 0x887A0026; ret
            t0 = Clock.Now; while (r.Restarts == before && Clock.Now - t0 < 12) { last = Math.Max(last, r.Buffer.LastPts); Thread.Sleep(1); }
            double ended = Clock.Now - t0; while (!(r.Buffer.LastPts > last) && Clock.Now - t0 < 20) Thread.Sleep(1);
            check(set && ended < 1 && r.Buffer.LastPts - last < 2.5, $"display mode change {i}: the capture ended after {ended * 1000:F0} ms, {r.Buffer.LastPts - last:F2} s are missing in the recording, {r.Encoder}");
        }
    }
}
