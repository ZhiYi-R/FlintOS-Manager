using System.Text.Json;

namespace FlintOS.Manager.App.Services;

public enum AppThemeMode
{
    Light = 0,
    Dark = 1,
    System = 2,
}

public sealed record UserSettings(AppThemeMode ThemeMode = AppThemeMode.Light, bool IsChinese = true);

public interface IUserSettingsService
{
    UserSettings Load();
    void Save(UserSettings settings);
}

public sealed class JsonUserSettingsService : IUserSettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    private readonly string _settingsPath;

    public JsonUserSettingsService()
    {
        string baseDir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = Path.GetTempPath();
        }
        _settingsPath = Path.Combine(baseDir, "FlintOS-Manager", "settings.json");
    }

    public UserSettings Load()
    {
        try
        {
            if (!File.Exists(_settingsPath))
            {
                return new UserSettings();
            }
            string json = File.ReadAllText(_settingsPath);
            return JsonSerializer.Deserialize<UserSettings>(json, JsonOptions) ?? new UserSettings();
        }
        catch
        {
            return new UserSettings();
        }
    }

    public void Save(UserSettings settings)
    {
        try
        {
            string? dir = Path.GetDirectoryName(_settingsPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            File.WriteAllText(_settingsPath, JsonSerializer.Serialize(settings, JsonOptions));
        }
        catch
        {
            // Ignore IO errors when running in sandboxed or read-only environments.
        }
    }
}

public sealed class InMemoryUserSettingsService : IUserSettingsService
{
    private UserSettings _current = new();
    public UserSettings Load() => _current;
    public void Save(UserSettings settings) => _current = settings;
}
