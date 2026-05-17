using System.Text.Json;
using System.Text.Json.Serialization;

namespace ScreenBox.Models;

public class Settings
{
    // ── Schema version ───────────────────────────────────────────────────────
    public int Version { get; set; } = 0;

    // ── Buffer ───────────────────────────────────────────────────────────────
    public int MaxImages { get; set; } = 100;
    public int MaxMb { get; set; } = 50;
    public string BufferFull { get; set; } = "warn";       // warn | ring | stop

    // ── Auto-capture ─────────────────────────────────────────────────────────
    public int IntervalSecs { get; set; } = 5;
    public string IntervalFull { get; set; } = "stop";     // stop | ring
    public int AutoClearMinutes { get; set; } = 0;         // 0 = disabled

    // ── Image ────────────────────────────────────────────────────────────────
    public bool TimestampOverlay { get; set; } = false;
    public bool NoHistory { get; set; } = false;
    public bool UseWgcCapture { get; set; } = true;        // WGC vs GDI

    // ── UX toggles ───────────────────────────────────────────────────────────
    public bool ClipboardImport { get; set; } = true;      // Ctrl+V from clipboard
    public bool AllowImageNaming { get; set; } = false;    // F2 rename
    public bool ShowThumbnailStrip { get; set; } = false;  // filmstrip row

    // ── Export ───────────────────────────────────────────────────────────────
    public string ExportDir { get; set; } = "";
    public string ExportFormat { get; set; } = "png";      // png | jpeg | pdf
    public int Quality { get; set; } = 85;

    // ── Auto-export ──────────────────────────────────────────────────────────
    public bool AutoExport { get; set; } = false;
    public string AutoExportDir { get; set; } = "";

    // ── System ───────────────────────────────────────────────────────────────
    public bool GlobalHotkey { get; set; } = false;        // Ctrl+Shift+X
    public bool StartWithWindows { get; set; } = false;

    // ── Runtime / window ─────────────────────────────────────────────────────
    public bool AutoSnap { get; set; } = false;
    public bool Lock { get; set; } = false;
    public double WindowX { get; set; } = 100;
    public double WindowY { get; set; } = 100;
    public double WindowW { get; set; } = 420;
    public double WindowH { get; set; } = 340;
    public PresetData? PresetA { get; set; }
    public PresetData? PresetB { get; set; }

    // ── Serialization ────────────────────────────────────────────────────────
    private static readonly JsonSerializerOptions _opts = new() { WriteIndented = true };
    private const int CurrentVersion = 1;

    private static string SettingsPath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ScreenBox", "settings.json");

    public static Settings Load()
    {
        try
        {
            var path = SettingsPath;
            if (!File.Exists(path)) return new Settings { Version = CurrentVersion };
            var json = File.ReadAllText(path);
            var s = JsonSerializer.Deserialize<Settings>(json, _opts) ?? new Settings();
            return Migrate(s);
        }
        catch { return new Settings { Version = CurrentVersion }; }
    }

    private static Settings Migrate(Settings s)
    {
        if (s.Version >= CurrentVersion) return s;
        // v0 → v1: ClipboardImport was implicit, default it on
        if (s.Version == 0) s.ClipboardImport = true;
        s.Version = CurrentVersion;
        return s;
    }

    public void Save()
    {
        try
        {
            var path = SettingsPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(this, _opts));
        }
        catch { }
    }
}

public class PresetData
{
    public double X { get; set; }
    public double Y { get; set; }
    public double W { get; set; }
    public double H { get; set; }
}
