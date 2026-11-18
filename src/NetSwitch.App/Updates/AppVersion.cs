using System.Reflection;
using System.Text.RegularExpressions;

namespace NetSwitch.App.Updates;

public static class AppVersion
{
    public static string Current => typeof(AppVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(AppVersion).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
}

public readonly partial record struct StableVersion(int Major, int Minor, int Patch) : IComparable<StableVersion>
{
    [GeneratedRegex(@"^v?(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$", RegexOptions.CultureInvariant)]
    private static partial Regex StablePattern();

    public static bool TryParse(string? text, out StableVersion version)
    {
        version = default;
        if (text is null || text.Length > 160) return false;
        var match = StablePattern().Match(text);
        if (!match.Success) return false;
        version = new(int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture),
            int.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture),
            int.Parse(match.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture));
        return true;
    }
    public int CompareTo(StableVersion other)
    {
        int major = Major.CompareTo(other.Major);
        if (major != 0) return major;
        int minor = Minor.CompareTo(other.Minor);
        return minor != 0 ? minor : Patch.CompareTo(other.Patch);
    }
    public override string ToString() => $"{Major}.{Minor}.{Patch}";
}
