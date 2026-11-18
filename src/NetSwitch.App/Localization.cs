using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;

namespace NetSwitch.App;

public sealed record LanguageChoice(string Code, string Name);
public sealed class UserSettings { public string Language { get; set; } = "auto"; }

public sealed class Localization
{
    private readonly Dictionary<string, Dictionary<string, string>> _catalogs = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _active = [];
    public UserSettings Settings { get; }
    public static string UserFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NetSwitch");
    public string this[string key] => _active.GetValueOrDefault(key) ?? _catalogs.GetValueOrDefault("en")?.GetValueOrDefault(key) ?? key;

    public Localization()
    {
        LoadFolder(Path.Combine(AppContext.BaseDirectory, "Translations"));
        LoadFolder(Path.Combine(UserFolder, "Translations"));
        try { Settings = JsonSerializer.Deserialize<UserSettings>(File.ReadAllText(Path.Combine(UserFolder, "settings.json"))) ?? new(); }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { Settings = new(); }
    }

    private void LoadFolder(string folder)
    {
        if (!Directory.Exists(folder)) return;
        foreach (var file in Directory.EnumerateFiles(folder, "*.json"))
        {
            try
            {
                string culture = Path.GetFileNameWithoutExtension(file);
                _ = CultureInfo.GetCultureInfo(culture);
                if (new FileInfo(file).Length > 256 * 1024) continue;
                var catalog = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(file));
                if (catalog is not null)
                {
                    if (!_catalogs.TryGetValue(culture, out var combined)) _catalogs[culture] = combined = [];
                    foreach (var item in catalog) combined[item.Key] = item.Value;
                }
            }
            catch (Exception error) when (error is IOException or JsonException or CultureNotFoundException or UnauthorizedAccessException) { }
        }
    }

    public IReadOnlyList<LanguageChoice> Languages => new[] { new LanguageChoice("auto", this["LanguageAuto"]) }
        .Concat(_catalogs.OrderBy(x => x.Key).Select(x => new LanguageChoice(x.Key, x.Value.GetValueOrDefault("_name") ?? x.Key))).ToArray();

    public void Apply(string language)
    {
        _active = _catalogs.TryGetValue("en", out var fallback) ? new(fallback) : [];
        string code = language == "auto" ? CultureInfo.CurrentUICulture.Name : language;
        try
        {
            var chain = new Stack<CultureInfo>();
            for (var culture = CultureInfo.GetCultureInfo(code); culture != CultureInfo.InvariantCulture; culture = culture.Parent) chain.Push(culture);
            foreach (var culture in chain)
                if (_catalogs.TryGetValue(culture.Name, out var catalog))
                    foreach (var item in catalog) _active[item.Key] = item.Value;
        }
        catch (CultureNotFoundException) { }
        if (_catalogs.TryGetValue("en", out var english))
            foreach (var key in english.Keys) Application.Current.Resources[key] = this[key];
        Settings.Language = language;
    }

    public void Save()
    {
        Directory.CreateDirectory(UserFolder);
        File.WriteAllText(Path.Combine(UserFolder, "settings.json"), JsonSerializer.Serialize(Settings));
    }
}
