using System.IO;
using System.Text.Json;

namespace NetSwitch.App;

public sealed class UserSettings
{
    public string Language { get; set; } = "auto";
    public bool AutomaticUpdateChecks { get; set; } = true;
    public DateTimeOffset? LastUpdateCheckUtc { get; set; }
    public string? LastPromptedUpdateVersion { get; set; }
}

/// <summary>The dashboard shares one settings object for language and update preferences.</summary>
public sealed class SettingsStore(string path)
{
    public UserSettings Load()
    {
        try
        {
            if (new FileInfo(path).Length > 64 * 1024) return new();
            return JsonSerializer.Deserialize<UserSettings>(File.ReadAllText(path)) ?? new();
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    public void Save(UserSettings settings)
    {
        string fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        string temporary = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(settings));
            File.Move(temporary, fullPath, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
