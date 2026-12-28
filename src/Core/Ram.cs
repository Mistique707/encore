using System.Runtime.InteropServices;

namespace Encore;

/// A program keeps everything in RAM that it needed only to get going, until Windows runs short, and that is in the middle of a game. So Encore
/// hands it back while things are quiet. Nothing is lost: what is still in use returns by itself within moments.
static class Ram
{
    [StructLayout(LayoutKind.Sequential)] struct Region { public nint Base, Block; public uint First; public ushort Part; public nint Size; public uint State, Protect, Type; }
    [DllImport("kernel32.dll")] static extern nint VirtualQuery(nint at, out Region r, nint size);
    [DllImport("kernel32.dll")] static extern bool VirtualUnlock(nint at, nint size);
    [DllImport("kernel32.dll")] static extern bool K32EmptyWorkingSet(nint process);
    [DllImport("kernel32.dll")] static extern bool K32GetProcessMemoryInfo(nint process, long[] m, int size);

    /// MB of RAM that belong to a program alone, which is the number Task Manager shows. Older versions of Windows only know the one that includes shared files.
    public static long InUse(nint process) { var m = new long[12]; m[0] = 96; return K32GetProcessMemoryInfo(process, m, 96) ? (m[10] > 0 ? m[10] : m[2]) >> 20 : 0; }

    /// Another program, all at once. It stands still for that long.
    public static void Release(nint process) => K32EmptyWorkingSet(process);

    /// This program, piece by piece, so that the recording's threads never wait long. Unlocking memory that is not locked takes it out of RAM.
    /// .NET's own memory stays, because the last moments are in there. The next clip needs them, and Windows must not move them to the SSD.
    public static void Release()
    {
        const nint piece = 1 << 20; const uint inUse = 0x1000, guard = 0x100, noAccess = 1; int size = Marshal.SizeOf<Region>();
        VirtualQuery(Marshal.UnsafeAddrOfPinnedArrayElement(new byte[1], 0), out var net, size);
        for (nint at = 0; VirtualQuery(at, out var r, size) != 0; at = r.Base + r.Size)
            if (r.State == inUse && r.Block != net.Block && (r.Protect & (guard | noAccess)) == 0) for (nint i = 0; i < r.Size; i += piece) VirtualUnlock(r.Base + i, Math.Min(piece, r.Size - i));
    }
}
