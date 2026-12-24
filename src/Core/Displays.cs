using System.Runtime.InteropServices;
namespace Encore;

sealed record DisplayInfo(int Adapter, int Output, string Device, string Gpu, uint Vendor, int X, int Y, int W, int H, IntPtr Monitor, bool Primary)
{
    public string Label => $"Display {Device.Replace(@"\\.\DISPLAY", "")} ({W} x {H}{(Primary ? ", main" : "")})";
}

/// Adapter/output numbering must match DXGI's, because that is what ffmpeg's ddagrab expects.
static unsafe class Displays
{
    [DllImport("dxgi.dll")] static extern int CreateDXGIFactory1(in Guid iid, out IntPtr factory);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct AdapterDesc { [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Name; public uint Vendor, Device, SubSys, Rev; public nuint A, B, C; public long Luid; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct OutputDesc { [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name; public int L, T, R, B; public int Attached; public int Rotation; public IntPtr Monitor; }

    static IntPtr Fn(IntPtr o, int slot) => Marshal.ReadIntPtr(Marshal.ReadIntPtr(o), slot * IntPtr.Size);

    /// Vtable slot 7 is EnumAdapters on a factory and EnumOutputs on an adapter.
    static int Child(IntPtr o, uint i, out IntPtr child)
    {
        IntPtr c; int hr = ((delegate* unmanaged<IntPtr, uint, IntPtr*, int>)Fn(o, 7))(o, i, &c); child = c; return hr;
    }
    static T Desc<T>(IntPtr o, int slot) where T : struct
    {
        var p = Marshal.AllocHGlobal(Marshal.SizeOf<T>() + 64);
        try { ((delegate* unmanaged<IntPtr, IntPtr, int>)Fn(o, slot))(o, p); return Marshal.PtrToStructure<T>(p); }
        finally { Marshal.FreeHGlobal(p); }
    }

    public static List<DisplayInfo> List()
    {
        var res = new List<DisplayInfo>();
        if (CreateDXGIFactory1(new Guid("770aae78-f26f-4dba-a829-253c83d1b387"), out var f) < 0) return res;
        try
        {
            for (uint a = 0; Child(f, a, out var ad) >= 0; a++)
            {
                try
                {
                    var d = Desc<AdapterDesc>(ad, 8);
                    for (uint o = 0; Child(ad, o, out var op) >= 0; o++)
                    {
                        try
                        {
                            var x = Desc<OutputDesc>(op, 7);
                            if (x.Attached != 0) res.Add(new((int)a, (int)o, x.Name, d.Name, d.Vendor, x.L, x.T, x.R - x.L, x.B - x.T, x.Monitor, x.L == 0 && x.T == 0));
                        }
                        finally { Marshal.Release(op); }
                    }
                }
                finally { Marshal.Release(ad); }
            }
        }
        finally { Marshal.Release(f); }
        return res;
    }

    /// Chosen display, else the hinted monitor (the game's), else the main one.
    public static DisplayInfo? Pick(string wanted, IntPtr hint)
    {
        var all = List();
        return (wanted != "" ? all.FirstOrDefault(d => d.Device == wanted) : null)
            ?? (hint != IntPtr.Zero ? all.FirstOrDefault(d => d.Monitor == hint) : null)
            ?? all.FirstOrDefault(d => d.Primary) ?? all.FirstOrDefault();
    }
}
