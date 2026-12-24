using System.Text.Json;
using System.Text.Json.Serialization;
namespace Encore;

enum Quality { Low, Medium, High, Ultra, Custom }
enum Codec { H264, HEVC }
enum EncoderChoice { Auto, Nvidia, Amd, Intel, Cpu }
enum RecordWhen { Always, InGames }
enum BufferStorage { Auto, Memory, Disk }
enum Sensitivity { Relaxed, Balanced, Strict }
enum Corner { TopLeft, TopRight, BottomLeft, BottomRight }

sealed class Settings
{
    // Recording
    public bool BufferOn { get; set; } = true;
    public RecordWhen When { get; set; } = RecordWhen.Always;
    public int ClipSeconds { get; set; } = 30;
    public int ExtraSeconds { get; set; } = 0;
    public int Height { get; set; } = 1080;         // 0 = native
    public int Fps { get; set; } = 60;
    public Quality Quality { get; set; } = Quality.High;
    public int CustomMbps { get; set; } = 25;
    public Codec Codec { get; set; } = Codec.H264;
    public EncoderChoice Encoder { get; set; } = EncoderChoice.Auto;
    public string Display { get; set; } = "";       // "" = follow the game
    public bool ShowCursor { get; set; } = true;
    public BufferStorage Storage { get; set; } = BufferStorage.Auto;
    public List<string> ExtraGames { get; set; } = new();
    public List<string> IgnoredApps { get; set; } = new();
    // Audio
    public bool PcAudio { get; set; } = true;
    public string OutputDevice { get; set; } = "";  // "" = Windows default
    public int PcVolume { get; set; } = 100;
    public bool MicAudio { get; set; } = true;
    public string MicDevice { get; set; } = "";
    public int MicVolume { get; set; } = 100;
    public bool SeparateTracks { get; set; } = false;
    // Voice
    public bool Voice { get; set; } = true;
    public string WakeName { get; set; } = "Encore";
    public string Command { get; set; } = "clip that";
    public Sensitivity Sensitivity { get; set; } = Sensitivity.Balanced;
    public bool CutCommand { get; set; } = false;
    public bool VoiceSwitch { get; set; } = true;   // turn clipping on and off by voice
    public string StopCommand { get; set; } = DefaultStop;   // several ways to say it, separated by commas
    public string StartCommand { get; set; } = DefaultStart;
    // Hotkeys
    public string ClipHotkey { get; set; } = "F8";
    public string ToggleHotkey { get; set; } = "Ctrl+F8";
    // Storage
    public string ClipFolder { get; set; } = "";
    public int MaxGb { get; set; } = 0;             // 0 = unlimited
    public bool SeparateByGame { get; set; } = true; // a folder and a section on the Clips page for every game
    // App
    public bool StartMinimized { get; set; } = false;
    public bool CloseToTray { get; set; } = true;
    public bool Overlay { get; set; } = true;
    public Corner OverlayCorner { get; set; } = Corner.TopRight;
    public bool Sound { get; set; } = true;
    public int SoundVolume { get; set; } = 50;
    public bool Discord { get; set; } = true;
    public bool CheckUpdates { get; set; } = true;
    public string LastVersion { get; set; } = "";   // to show what is new once after an update
    public bool TrayHintShown { get; set; } = false;
    public List<string> Favorites { get; set; } = new();

    [JsonIgnore]
    public string Folder => !string.IsNullOrWhiteSpace(ClipFolder) ? ClipFolder :
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos) is { Length: > 0 } v ? v : Paths.Root, "Encore");

    public const string DefaultStop = "stop clipping, pause clipping, disable clipping", DefaultStart = "start clipping, resume clipping, enable clipping";
    public static string[] Ways(string command) => command.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    public static string First(string command) => Ways(command).FirstOrDefault() ?? "";

    /// Everything the voice engine listens for after "Hey" and the name.
    public List<(VoiceCommand, string)> Phrases()
    {
        var l = new List<(VoiceCommand, string)> { (VoiceCommand.Clip, Command) };
        if (VoiceSwitch) { l.AddRange(Ways(StopCommand).Select(x => (VoiceCommand.Stop, x))); l.AddRange(Ways(StartCommand).Select(x => (VoiceCommand.Start, x))); }
        return l;
    }

    static readonly JsonSerializerOptions J = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    static string FilePath => Path.Combine(Paths.Data, "settings.json");

    [JsonIgnore] public bool IsNew = true;          // no settings file yet: a first start

    public static Settings Load()
    {
        try { if (File.Exists(FilePath)) return (JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), J) ?? new()).Clean().Known(); }
        catch (Exception e)
        {
            Log.Write("settings unreadable, using defaults: " + e.Message);
            try { File.Copy(FilePath, FilePath + ".bad", true); } catch { }
        }
        return new();
    }

    Settings Known() { IsNew = false; return this; }

    public Settings Clean()
    {
        ClipSeconds = Math.Clamp(ClipSeconds, 5, 600);
        ExtraSeconds = Math.Clamp(ExtraSeconds, 0, 30);
        if (Height != 0) Height = Math.Clamp(Height, 360, 4320);
        Fps = Math.Clamp(Fps, 15, 240);
        CustomMbps = Math.Clamp(CustomMbps, 1, 200);
        PcVolume = Math.Clamp(PcVolume, 0, 200); MicVolume = Math.Clamp(MicVolume, 0, 300);
        SoundVolume = Math.Clamp(SoundVolume, 0, 100); MaxGb = Math.Max(0, MaxGb);
        if (string.IsNullOrWhiteSpace(WakeName)) WakeName = "Encore";
        if (string.IsNullOrWhiteSpace(Command)) Command = "clip that";
        if (string.IsNullOrWhiteSpace(StopCommand)) StopCommand = DefaultStop;
        if (string.IsNullOrWhiteSpace(StartCommand)) StartCommand = DefaultStart;
        Display ??= ""; OutputDevice ??= ""; MicDevice ??= ""; ClipFolder ??= ""; ClipHotkey ??= ""; ToggleHotkey ??= ""; LastVersion ??= "";
        ExtraGames ??= new(); IgnoredApps ??= new(); Favorites ??= new();
        return this;
    }

    public void Save()
    {
        try
        {
            var tmp = FilePath + ".tmp";
            using (var f = new FileStream(tmp, FileMode.Create)) { f.Write(JsonSerializer.SerializeToUtf8Bytes(this, J)); f.Flush(true); } // on the disk before it replaces the old file, in case the power fails
            File.Move(tmp, FilePath, true);
        }
        catch (Exception e) { Log.Write("settings save failed: " + e.Message); }
    }

    public Settings Copy() => JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(this, J), J)!;

    /// Target bitrate in bits per second for a given output size.
    public int Bitrate(int w, int h)
    {
        if (Quality == Quality.Custom) return CustomMbps * 1_000_000;
        double bpp = Quality switch { Quality.Low => 0.06, Quality.Medium => 0.10, Quality.Ultra => 0.25, _ => 0.15 };
        if (Codec == Codec.HEVC) bpp *= 0.65;
        double rate = w * (double)h * Math.Min(Fps, 60) * bpp;
        if (Fps > 60) rate *= 1 + (Fps - 60) / 120.0; // frames get more similar, so less than linear
        return (int)Math.Clamp(rate, 2_000_000, 150_000_000);
    }
}
