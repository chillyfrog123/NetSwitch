using System.Text.Json;
using NetSwitch.Shared;

namespace NetSwitch.Service;

internal sealed record SavedAdapter(Guid Id, string Name);

internal sealed record Selection(SavedAdapter[] SelectedAdapters, Guid Active, bool Pending)
{
    internal static Selection Empty => new([], Guid.Empty, false);
    public Dictionary<Guid, GuardMode> Guards { get; init; } = [];
    public Dictionary<Guid, string> GuardNames { get; init; } = [];
    public HashSet<Guid> PendingGuardOff { get; init; } = [];
}

internal static class SelectionStore
{
    private sealed record LegacySelection(Guid Ethernet, string EthernetName, Guid Phone, string PhoneName, bool UsePhone, bool Pending)
    {
        public Dictionary<Guid, GuardMode> Guards { get; init; } = [];
    }

    private static string FileName => System.IO.Path.Combine(StateDirectory.Path, "selection.json");

    internal static Selection? Load()
    {
        if (!File.Exists(FileName)) return null;
        return Parse(File.ReadAllBytes(FileName));
    }

    internal static Selection Parse(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        var saved = root.TryGetProperty(nameof(Selection.SelectedAdapters), out _)
            ? root.Deserialize<Selection>()
            : Migrate(root);
        if (saved is null || saved.SelectedAdapters is null ||
            saved.SelectedAdapters.Any(a => a is null || a.Id == Guid.Empty || a.Name is null) ||
            saved.SelectedAdapters.Select(a => a.Id).Distinct().Count() != saved.SelectedAdapters.Length ||
            (saved.Active != Guid.Empty && !saved.SelectedAdapters.Any(a => a.Id == saved.Active)) ||
            saved.Guards is null || saved.Guards.Any(item => item.Key == Guid.Empty || !Enum.IsDefined(item.Value) || item.Value == GuardMode.Off) ||
            saved.PendingGuardOff is null || saved.PendingGuardOff.Any(id => id == Guid.Empty || saved.Guards.ContainsKey(id)) ||
            saved.GuardNames is null ||
            saved.GuardNames.Any(item => item.Value is null || (!saved.Guards.ContainsKey(item.Key) && !saved.PendingGuardOff.Contains(item.Key))))
            throw InvalidConfiguration();
        return saved;
    }

    private static Selection Migrate(JsonElement root)
    {
        var old = root.Deserialize<LegacySelection>();
        if (old is null || !root.TryGetProperty(nameof(old.Ethernet), out _) || !root.TryGetProperty(nameof(old.Phone), out _) ||
            (old.Ethernet == Guid.Empty) != (old.Phone == Guid.Empty) ||
            (old.Ethernet == Guid.Empty ? old.UsePhone : old.Phone == old.Ethernet) || old.Guards is null)
            throw InvalidConfiguration();

        SavedAdapter[] selected = old.Ethernet == Guid.Empty ? [] : [new(old.Ethernet, old.EthernetName), new(old.Phone, old.PhoneName)];
        var active = old.UsePhone ? old.Phone : old.Ethernet;
        // Versions before per-adapter guard modes always protected the second slot.
        if (!root.TryGetProperty(nameof(old.Guards), out _) && old.Phone != Guid.Empty)
        {
            old.Guards[old.Phone] = GuardMode.InternetOnly;
            if (old.Pending) active = old.Ethernet;
        }
        return new(selected, active, old.Pending) { Guards = old.Guards };
    }

    private static InvalidDataException InvalidConfiguration() => new("NetSwitch could not verify the saved adapter configuration.");

    internal static void Save(Selection selection)
    {
        var temporary = FileName + ".new";
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(file, selection);
            file.Flush(true);
        }
        File.Move(temporary, FileName, overwrite: true);
    }

    internal static void Clear()
    {
        File.Delete(FileName);
        File.Delete(FileName + ".new");
    }
}
