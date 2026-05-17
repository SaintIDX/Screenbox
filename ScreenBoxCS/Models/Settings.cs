using System.Text.Json;
using System.Text.Json.Serialization;

namespace ScreenBox.Models;

public class Settings
{
    public int MaxImages { get; set; } = 100;
    public int MaxMb { get; set; } = 50;
    public string BufferFull { get; set; } = "warn";       // warn | ring | stop
    public int IntervalSecs { get; set; } = 5;
    public string IntervalFull { get; set; } = "stop";     // stop | ring
    public bool TimestampOverlay { get; set; } = false;
    public bool AutoSnap { get; set; } = false;
    public bool NoHistory { get; set; } = false;
    public bool Lock { get; set; } = false;
    public int AutoClearMinutes { get; set; } = 0;         // 0 = disabled
    public string ExportDir { get; set; } = "";
    public string ExportFormat { get; set; } = "png";      // png | jpeg | pdf
    public int Quality { get; set; } = 85;
    public double WindowX { get; set; } = 100;
    public double WindowY { get; set; } = 100;
    public double WindowW { get; set; } = 420;
    public double WindowH { get; set; } = 340;
    public PresetData? PresetA { get; set; }
    public PresetData? PresetB { get; set; }

    private static readonly JsonSerializerOptions _opts = new() { WriteIndented = true };

    private static string SettingsPath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ScreenBox", "settings.json");

    public static Settings Load()
    {
        try
        {
            var path = SettingsPath;
            if (!File.Exists(path)) return new Settings();
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<Settings>(json, _opts) ?? new Settings();
        }
        catch { return new Settings(); }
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
