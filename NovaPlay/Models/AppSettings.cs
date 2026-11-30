namespace NovaPlay.Models;

public class EmulatorConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string ExePath { get; set; } = "";
    public string RomFolder { get; set; } = "";
    public string Extensions { get; set; } = ".iso,.chd,.nsp,.xci,.cso,.pbp,.bin,.cue,.gba,.nes,.sfc,.z64";
    public string ArgsTemplate { get; set; } = "\"{rom}\"";
}

public class AppSettings
{
    public bool SoundEnabled { get; set; } = true;
    public double SoundVolume { get; set; } = 0.7;
    public bool AmbientHum { get; set; } = false;
    public bool Fullscreen { get; set; } = true;
    public string ControllerStyle { get; set; } = "auto"; // auto, xbox, ps
    public string ThemePreset { get; set; } = "ps5"; // ps5, obsidian, cyber, minimal
    public double UiScale { get; set; } = 1.0; // 0.85, 1.0, 1.15, 1.3
    public bool OnboardingCompleted { get; set; } = false;
    public bool VideoBackgrounds { get; set; } = true;
    public bool NewYearMode { get; set; } = false;
    public bool AutoStartWithWindows { get; set; } = false;
    public bool AutoScanOnStartup { get; set; } = true;
    public List<string> CustomScanFolders { get; set; } = new();
    public List<EmulatorConfig> Emulators { get; set; } = new();
    public string Language { get; set; } = "ru";
}
