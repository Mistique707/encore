using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
namespace Encore;

/// Sure = known to be a game. Otherwise it is only some full-screen program: worth following, but never shown to others.
sealed record GameInfo(string Name, string Exe, int Pid, IntPtr Monitor, bool Sure, DateTime Since);

/// Finds the running game by looking at the foreground window only. Nothing is injected or hooked,
/// so anti-cheat systems have nothing to object to.
sealed partial class GameDetector
{
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern int GetWindowLongW(IntPtr h, int i);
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

    // Programs that are never games, even full-screen or inside a games folder.
    static readonly HashSet<string> NotGames = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer","chrome","msedge","firefox","brave","opera","opera_gx","vivaldi","arc","iexplore","vlc","mpv","mpc-hc64","mpc-hc","wmplayer","potplayermini64",
        "video.ui","microsoft.media.player","netflix","spotify","discord","slack","teams","ms-teams","zoom","powerpnt","winword","excel","onenote","outlook","acrobat","acrord32",
        "code","devenv","idea64","pycharm64","studio64","windowsterminal","cmd","powershell","notepad","photos","mspaint","photoshop","afterfx","adobe premiere pro",
        "obs64","obs32","medal","encore","steam","steamwebhelper","battle.net","eadesktop","riot client","riotclientux","riotclientservices","leagueclient","leagueclientux","leagueclientuxrender","galaxyclient",
        "mstsc","anydesk","teamviewer","parsecd","lockapp","logonui","searchhost","startmenuexperiencehost","shellexperiencehost","applicationframehost","textinputhost",
        "snippingtool","screenclippinghost","nvidia share","nvidia overlay","nvidia app","taskmgr","whatsapp","telegram","unity","unity hub","blender","robloxstudiobeta",
        "wallpaper32","wallpaper64","ui32","ui64","losslessscaling","soundpad","aseprite","vrmonitor","vrserver","vrstartup","vrcompositor","steamvr_room_setup","steamtours",
        "unrealeditor","ue4editor","godot","plex","plex htpc","jellyfinmediaplayer","kodi","stremio","moonlight","steamlink","scrcpy","playnite.fullscreenapp","playnite.desktopapp","resolve","krita"
    };
    [GeneratedRegex("launcher|crash(report|handl|pad|dump|send|client|mon)|errorreport|bugreport|updater|^setup|setup$|^install|installer|uninst|redist|webhelper|easyanticheat|battleye", RegexOptions.IgnoreCase)] private static partial Regex Tool();
    static readonly string[] GameFolders = { @"\steamapps\common\", @"\epic games\", @"\riot games\", @"\xboxgames\", @"\ubisoft game launcher\games\", @"\gog galaxy\games\", @"\gog games\", @"\ea games\", @"\origin games\", @"\rockstar games\", @"\roblox\versions\", @"\battlestate games\", @"\hoyoplay\games\" };

    // Short, familiar names for games whose files say something else. Steam and Epic games get theirs from the store's own records.
    static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["valorant"] = "VALORANT", ["league of legends"] = "League of Legends", ["cs2"] = "Counter-Strike 2", ["csgo"] = "CS:GO", ["dota2"] = "Dota 2",
        ["gta5"] = "GTA V", ["gta5_enhanced"] = "GTA V", ["gta6"] = "GTA VI", ["gtavi"] = "GTA VI", ["gtasa"] = "GTA San Andreas", ["rdr2"] = "Red Dead Redemption 2",
        ["fortniteclient"] = "Fortnite", ["rocketleague"] = "Rocket League", ["fallguys_client_game"] = "Fall Guys", ["among us"] = "Among Us", ["r5apex"] = "Apex Legends", ["r5apex_dx12"] = "Apex Legends",
        ["overwatch"] = "Overwatch 2", ["diablo iv"] = "Diablo IV", ["wow"] = "World of Warcraft", ["hearthstone"] = "Hearthstone", ["cod"] = "Call of Duty", ["codhq"] = "Call of Duty", ["bf6"] = "Battlefield 6", ["bf2042"] = "Battlefield 2042",
        ["tslgame"] = "PUBG", ["rainbowsix"] = "Rainbow Six Siege", ["rainbowsix_vulkan"] = "Rainbow Six Siege", ["rainbowsix_dx11"] = "Rainbow Six Siege", ["escapefromtarkov"] = "Escape from Tarkov",
        ["robloxplayerbeta"] = "Roblox", ["windows10universal"] = "Roblox", ["minecraft.windows"] = "Minecraft", ["osu!"] = "osu!", ["genshinimpact"] = "Genshin Impact", ["starrail"] = "Honkai: Star Rail", ["zenlesszonezero"] = "Zenless Zone Zero",
        ["marvel"] = "Marvel Rivals", ["eldenring"] = "Elden Ring", ["sekiro"] = "Sekiro", ["cyberpunk2077"] = "Cyberpunk 2077", ["witcher3"] = "The Witcher 3", ["destiny2"] = "Destiny 2", ["helldivers2"] = "Helldivers 2", ["warframe.x64"] = "Warframe"
    };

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
    static bool Minecraft(string file, IntPtr h) => file.StartsWith("javaw", StringComparison.OrdinalIgnoreCase) && Title(h).StartsWith("Minecraft", StringComparison.OrdinalIgnoreCase);

    // ---- names. Window titles are never used: they can hold file names, chats or frame counters, and the name is shown on Discord.

    [GeneratedRegex(@"[-_ ]?(win64|win32|wingdk)?-shipping$|[-_ ](x64|x86|win64|win32|dx11|dx12|d3d11|d3d12|vulkan|vk)$", RegexOptions.IgnoreCase)] private static partial Regex BuildTag();
    [GeneratedRegex(@"\\steamapps\\common\\([^\\]+)\\|\\(?:epic games|riot games|xboxgames|gog games|ea games|origin games|rockstar games|battlestate games|games)\\([^\\]+)\\", RegexOptions.IgnoreCase)] private static partial Regex GameFolder();
    [GeneratedRegex(@"(?<=[a-z])(?=[A-Z0-9])")] private static partial Regex Joint();

    static string Tidy(string s)
    {
        s = Regex.Replace(s, @"[™®©]|\s*[\[(][^\])]*[\])]\s*$", "").Replace('_', ' ').Trim();
        return s.Length > 60 ? s[..60].Trim() : s;
    }
    static string Capital(string s) => s != "" && !s.Any(char.IsUpper) ? char.ToUpper(s[0]) + s[1..] : s;
    static string Split(string s) => s.Contains(' ') || s.Contains('_') ? s : Joint().Replace(s, " "); // "DeadIsland2" -> "Dead Island 2"

    public static string NiceName(string path)
    {
        string file = BuildTag().Replace(Path.GetFileNameWithoutExtension(path), "");
        if (Names.TryGetValue(file, out var known)) return known;
        if (StoreName(path) is { Length: > 0 } store) return Tidy(store);
        string product = "", about = "";
        try { var v = FileVersionInfo.GetVersionInfo(path); product = (v.ProductName ?? "").Trim(); about = (v.FileDescription ?? "").Trim(); } catch { }
        string[] generic = { "", "unreal engine", "unity player", "bootstrappackagedgame", "game", "client", "openjdk platform binary" };
        var m = GameFolder().Match(path); string folder = m.Success ? (m.Groups[1].Success ? m.Groups[1] : m.Groups[2]).Value : "";
        // A folder name with spaces ("Hollow Knight") was written for people. Otherwise trust the program's own label first.
        foreach (var s in folder.Contains(' ') ? new[] { folder, product, about } : new[] { product.Contains(' ') ? product : "", Split(folder), product, about })
            if (s.Length < 80 && !generic.Contains(s.ToLowerInvariant())) return Capital(Tidy(s));
        // Often the folder has the same name, written properly ("VODKA\vodka.exe").
        string home = Path.GetFileName(Path.GetDirectoryName(path) ?? "");
        return Capital(Tidy(Split(home.Equals(file, StringComparison.OrdinalIgnoreCase) ? home : file)));
    }

    /// The official name from Steam's or Epic's record of the installed game.
    static string StoreName(string path)
    {
        try
        {
            int i = path.IndexOf(@"\steamapps\common\", StringComparison.OrdinalIgnoreCase);
            if (i > 0)
            {
                string dir = path[(i + 18)..].Split('\\')[0];
                foreach (var f in Directory.EnumerateFiles(path[..(i + 10)], "appmanifest_*.acf"))
                {
                    var t = File.ReadAllText(f); var d = Regex.Match(t, "\"installdir\"\\s+\"([^\"]+)\"");
                    if (d.Success && d.Groups[1].Value.Equals(dir, StringComparison.OrdinalIgnoreCase)) return Regex.Match(t, "\"name\"\\s+\"([^\"]+)\"").Groups[1].Value;
                }
            }
            string epic = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Epic\EpicGamesLauncher\Data\Manifests");
            if (Directory.Exists(epic)) foreach (var f in Directory.EnumerateFiles(epic, "*.item"))
            {
                using var j = JsonDocument.Parse(File.ReadAllText(f)); string at = j.RootElement.GetProperty("InstallLocation").GetString()!.Replace('/', '\\').TrimEnd('\\') + "\\";
                if (path.StartsWith(at, StringComparison.OrdinalIgnoreCase)) return j.RootElement.GetProperty("DisplayName").GetString()!;
            }
        }
        catch { }
        return "";
    }

    // ---- detection

    static readonly Dictionary<string, (bool yes, double until)> windowsSays = new(StringComparer.OrdinalIgnoreCase);

    /// Windows keeps a list of programs it has recognised as games (for Game Mode), wherever they are installed.
    static bool WindowsKnows(string path)
    {
        if (windowsSays.TryGetValue(path, out var c) && Clock.Now < c.until) return c.yes;
        bool yes = false;
        try
        {
            using var all = Registry.CurrentUser.OpenSubKey(@"System\GameConfigStore\Children");
            if (all != null) foreach (var n in all.GetSubKeyNames())
            {
                using var k = all.OpenSubKey(n);
                if (k?.GetValue("MatchedExeFullPath") is string p && p.Equals(path, StringComparison.OrdinalIgnoreCase)) { yes = true; break; }
            }
        }
        catch { }
        if (windowsSays.Count > 200) windowsSays.Clear();
        windowsSays[path] = (yes, Clock.Now + (yes ? 3600 : 30)); return yes;
    }

    static readonly Dictionary<string, bool> gameFiles = new(StringComparer.OrdinalIgnoreCase);

    /// Libraries that come with games and hardly anything else: engines, store kits, and video, sound, controller and upscaling libraries.
    [GeneratedRegex(@"^((unityplayer|gameassembly|steam_api(64)?|eossdk-.*|galaxy(64)?|bink2?w(32|64)|fmod.*|physx.*|nvngx_dlss.*|sl\.interposer|libxess.*|amd_fidelityfx.*|ffx_.*|dstorage|xinput.*|sdl[23]|openal32|soft_oal|monogame\.framework|fna|microsoft\.xna\.framework.*)\.dll|data\.win)$", RegexOptions.IgnoreCase)] private static partial Regex GameFile();
    [GeneratedRegex(@"\\binaries\\(win64|win32|wingdk)\\[^\\]+$", RegexOptions.IgnoreCase)] private static partial Regex UnrealFolder();

    /// Tells a game from no store at all by what lies next to it. Only file names are read, once per program.
    public static bool HasGameFiles(string path)
    {
        if (gameFiles.TryGetValue(path, out var c)) return c;
        bool yes = false;
        try
        {
            string dir = Path.GetDirectoryName(path)!, own = Path.Combine(dir, Path.GetFileNameWithoutExtension(path));
            yes = UnrealFolder().IsMatch(path) || File.Exists(own + ".pck") || Directory.Exists(own + "_Data") || File.Exists(Path.Combine(dir, "D3D12", "D3D12Core.dll"))
                || Directory.EnumerateFiles(dir).Any(f => GameFile().IsMatch(Path.GetFileName(f)));
        }
        catch { }
        if (gameFiles.Count > 200) gameFiles.Clear();
        return gameFiles[path] = yes;
    }

    static bool Listed(List<string> list, string file) => list.Any(x => Path.GetFileNameWithoutExtension(x.Trim()).Equals(file, StringComparison.OrdinalIgnoreCase));

    /// true = a game, false = some full-screen program, null = neither.
    static bool? Judge(IntPtr h, IntPtr mon, string path, string file, Settings s)
    {
        if (Listed(s.ExtraGames, file)) return true;
        if (NotGames.Contains(file) || Tool().IsMatch(file)) return null;
        if (Names.ContainsKey(BuildTag().Replace(file, "")) || GameFolders.Any(g => path.Contains(g, StringComparison.OrdinalIgnoreCase)) || Minecraft(file, h)) return true;
        if (!file.StartsWith("java", StringComparison.OrdinalIgnoreCase) && WindowsKnows(path)) return true; // Java runs anything
        var cls = new StringBuilder(128); GetClassNameW(h, cls, 128);
        if (cls.ToString() is "WorkerW" or "Progman" or "Shell_TrayWnd" or "ApplicationFrameWindow" || path.Contains(@"\windows\", StringComparison.OrdinalIgnoreCase)) return null;
        if ((GetWindowLongW(h, -16) & 0x00C00000) == 0x00C00000) return null; // has a title bar: maximized, not full-screen
        var mi = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
        return GetWindowRect(h, out var r) && GetMonitorInfoW(mon, ref mi) && r.L <= mi.Mon.L && r.T <= mi.Mon.T && r.R >= mi.Mon.R && r.B >= mi.Mon.B ? HasGameFiles(path) : null;
    }

    /// Call about once a second. Returns true when the current game changed.
    public bool Poll(Settings s)
    {
        var before = Current;
        if (Current != null && (!Alive(Current) || Listed(s.IgnoredApps, Path.GetFileNameWithoutExtension(Current.Exe)))) Current = null;
        var h = GetForegroundWindow();
        if (h != IntPtr.Zero && GetWindowThreadProcessId(h, out int pid) != 0)
        {
            var mon = MonitorFromWindow(h, 2);
            if (Current?.Pid == pid)
            {
                if (Current.Monitor != mon) Current = Current with { Monitor = mon };
                // Windows needs a moment to recognise a game that is new on this PC, and the list in the settings may have changed.
                if (!Current.Sure && Judge(h, mon, Current.Exe, Path.GetFileNameWithoutExtension(Current.Exe), s) == true) Current = Current with { Sure = true };
            }
            else
            {
                string path = ExePath(pid), file = Path.GetFileNameWithoutExtension(path);
                // A full-screen video in front of a running game does not replace the game.
                if (file != "" && !Listed(s.IgnoredApps, file) && Judge(h, mon, path, file, s) is { } sure && (sure || Current?.Sure != true))
                    Current = new(Minecraft(file, h) ? "Minecraft" : NiceName(path), path, pid, mon, sure, DateTime.Now);
            }
        }
        return before != Current;
    }
}
