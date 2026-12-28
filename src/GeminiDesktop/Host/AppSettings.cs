using System.IO;
using System.Text.Json;

namespace GeminiDesktop.Host;

public sealed class AppSettings
{
    public int TargetMonitorIndex { get; set; } = 0; // 0 = auto primary
    public bool TurboMode { get; set; } = false;
    public bool ShowCustomCursor { get; set; } = true;
    public bool RestrictToFramedMonitor { get; set; } = true;
    public bool SmoothCursorGlide { get; set; } = true;
    public bool RequireManualResumeAfterEsc { get; set; } = false;
    public bool ReadOnlyObserverMode { get; set; } = false;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true
    };

    public static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GeminiDesktop",
        "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                string json = File.ReadAllText(SettingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOpts);
                if (loaded != null) return loaded;
            }
        }
        catch { }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            string? dir = Path.GetDirectoryName(SettingsPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = SettingsPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOpts));
            File.Move(tmp, SettingsPath, overwrite: true);
        }
        catch { }
    }
}
