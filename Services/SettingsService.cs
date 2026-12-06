using System.IO;
using System.Text.Json;
using SpinDeckCD.Models;

namespace SpinDeckCD.Services;

public sealed class AppSettings
{
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public bool AlwaysOnTop { get; set; } = true;
    public float Volume { get; set; } = 0.85f;
    public bool Muted { get; set; }
    public LcdTheme LcdTheme { get; set; } = LcdTheme.ClassicGreen;
    public bool GlobalHotkeysEnabled { get; set; } = true;
    public string LastDriveLetter { get; set; } = string.Empty;
    public bool ShownTrayBalloon { get; set; }
}

public static class SettingsService
{
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SpinDeckCD",
        "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                string json = File.ReadAllText(SettingsPath);
                return JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
            }
        }
        catch
        {
            // Fallback to defaults
        }
        return new AppSettings();
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            string? dir = Path.GetDirectoryName(SettingsPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, JsonOptions));
        }
        catch
        {
            // Ignore settings write failure
        }
    }
}
