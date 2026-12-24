using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
namespace Encore;

sealed record GameInfo(string Name, string Exe, int Pid, IntPtr Monitor);

/// Finds the running game by looking at the foreground window only. Nothing is injected or hooked,
/// so anti-cheat systems have nothing to object to.
sealed class GameDetector
{
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr h, int f);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfoW(IntPtr m, ref MONITORINFO i);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(IntPtr h, StringBuilder s, int n);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(int a, bool i, int pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(IntPtr h, out int code);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageNameW(IntPtr h, int f, StringBuilder s, ref int n);
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] struct MONITORINFO { public int Size; public RECT Mon, Work; public int Flags; }

    // Full-screen programs that are not games.
    static readonly HashSet<string> NotGames = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer","chrome","msedge","firefox","brave","opera","opera_gx","vivaldi","arc","iexplore","vlc","mpv","mpc-hc64","mpc-hc","wmplayer","potplayermini64",
        "video.ui","microsoft.media.player","netflix","spotify","discord","slack","teams","ms-teams","zoom","powerpnt","winword","excel","onenote","outlook","acrobat","acrord32",
        "code","devenv","idea64","pycharm64","studio64","windowsterminal","cmd","powershell","notepad","photos","mspaint","photoshop","afterfx","adobe premiere pro",
        "obs64","obs32","medal","encore","steam","steamwebhelper","epicgameslauncher","battle.net","eadesktop","riotclientux","riotclientservices","leagueclientux","galaxyclient",
        "mstsc","anydesk","teamviewer","parsecd","lockapp","logonui","searchhost","startmenuexperiencehost","shellexperiencehost","applicationframehost","textinputhost",
        "snippingtool","screenclippinghost","nvidia share","nvidia overlay","nvidia app","taskmgr","whatsapp","telegram","unity","unity hub","blender"
    };
    static readonly string[] GameFolders = { @"\steamapps\common\", @"\epic games\", @"\riot games\", @"\xboxgames\", @"\ubisoft game launcher\games\", @"\gog galaxy\games\", @"\gog games\", @"\ea games\", @"\origin games\", @"\rockstar games\", @"\roblox\versions\", @"\battlestate games\", @"\hoyoplay\games\" };
    static readonly HashSet<string> KnownGames = new(StringComparer.OrdinalIgnoreCase) { "robloxplayerbeta", "minecraft.windows", "osu!", "overwatch", "cs2", "valorant-win64-shipping", "fortniteclient-win64-shipping", "league of legends" };

    public GameInfo? Current { get; private set; }

    static string ExePath(int pid)
    {
        var h = OpenProcess(0x1000, false, pid); if (h == IntPtr.Zero) return "";
        try { var sb = new StringBuilder(1024); int n = 1024; return QueryFullProcessImageNameW(h, 0, sb, ref n) ? sb.ToString() : ""; } finally { CloseHandle(h); }
    }

    static bool Alive(GameInfo g)
    {
        var h = OpenProcess(0x1000, false, g.Pid); if (h == IntPtr.Zero) return false;
        try { return GetExitCodeProcess(h, out int c) && c == 259 && ExePath(g.Pid) == g.Exe; } finally { CloseHandle(h); }
    }

    static string Title(IntPtr h) { var sb = new StringBuilder(256); GetWindowTextW(h, sb, 256); return sb.ToString().Trim(); }

    static string NiceName(string path, IntPtr h)
    {
        string file = Path.GetFileNameWithoutExtension(path), title = Title(h);
        if (file.StartsWith("javaw", StringComparison.OrdinalIgnoreCase)) return title.StartsWith("Minecraft") ? "Minecraft" : title;
        if (file.StartsWith("Roblox", StringComparison.OrdinalIgnoreCase)) return "Roblox";
        try
        {
            var v = FileVersionInfo.GetVersionInfo(path); string p = (v.ProductName ?? "").Trim(), d = (v.FileDescription ?? "").Trim();
            string[] generic = { "", "unreal engine", "unity player", "bootstrappackagedgame", "game" };
            if (!generic.Contains(p.ToLowerInvariant()) && p.Length < 60) return p;
            if (!generic.Contains(d.ToLowerInvariant()) && d.Length < 60) return d;
        }
        catch { }
        return title is { Length: > 0 and < 60 } ? title : file;
    }

    static bool Listed(List<string> list, string file) => list.Any(x => Path.GetFileNameWithoutExtension(x.Trim()).Equals(file, StringComparison.OrdinalIgnoreCase));

    /// Call about once a second. Returns true when the current game changed.
    public bool Poll(Settings s)
    {
        var before = Current;
        var h = GetForegroundWindow();
        if (h != IntPtr.Zero && GetWindowThreadProcessId(h, out int pid) != 0)
        {
            var mon = MonitorFromWindow(h, 2);
            if (Current != null && Current.Pid == pid) { if (Current.Monitor != mon) Current = Current with { Monitor = mon }; }
            else
            {
                string path = ExePath(pid), file = Path.GetFileNameWithoutExtension(path);
                if (file != "" && !Listed(s.IgnoredApps, file) && IsGame(h, mon, path, file, s)) Current = new(NiceName(path, h), path, pid, mon);
            }
        }
        if (Current != null && !Alive(Current)) Current = null;
        return before != Current;
    }

    static bool IsGame(IntPtr h, IntPtr mon, string path, string file, Settings s)
    {
        if (Listed(s.ExtraGames, file)) return true;
        if (NotGames.Contains(file)) return false;
        string low = path.ToLowerInvariant();
        if (KnownGames.Contains(file)) return true;
        if (GameFolders.Any(low.Contains) && !low.Contains(@"\launcher\") && !low.Contains("crash")) return true;
        if (file.StartsWith("javaw", StringComparison.OrdinalIgnoreCase) && Title(h).StartsWith("Minecraft")) return true;
        var cls = new StringBuilder(128); GetClassNameW(h, cls, 128);
        if (cls.ToString() is "WorkerW" or "Progman" or "Shell_TrayWnd" or "ApplicationFrameWindow" || low.Contains(@"\windows\")) return false;
        var mi = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
        return GetWindowRect(h, out var r) && GetMonitorInfoW(mon, ref mi) && r.L <= mi.Mon.L && r.T <= mi.Mon.T && r.R >= mi.Mon.R && r.B >= mi.Mon.B;
    }
}
