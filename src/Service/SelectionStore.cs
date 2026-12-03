using System.Text.Json;
using NetSwitch.Shared;

namespace NetSwitch.Service;

internal sealed record Selection(Guid Ethernet, string EthernetName, Guid Phone, string PhoneName, bool UsePhone, bool Pending)
{
    internal static Selection Empty => new(Guid.Empty, "", Guid.Empty, "", false, false);
    public Dictionary<Guid, GuardMode> Guards { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore]
    public Guid Active => UsePhone ? Phone : Ethernet;
}

internal static class SelectionStore
{
    private static string FileName => System.IO.Path.Combine(StateDirectory.Path, "selection.json");

    internal static Selection? Load()
    {
        if (!File.Exists(FileName)) return null;
        return Parse(File.ReadAllBytes(FileName));
    }

    internal static Selection Parse(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes);
        var saved = document.RootElement.Deserialize<Selection>();
        if (saved is null || saved.Guards is null ||
            saved.Guards.Any(item => item.Key == Guid.Empty || !Enum.IsDefined(item.Value) || item.Value == GuardMode.Off) ||
            ((saved.Ethernet == Guid.Empty) != (saved.Phone == Guid.Empty)) ||
            (saved.Ethernet != Guid.Empty && saved.Phone == saved.Ethernet) ||
            (saved.Ethernet == Guid.Empty && saved.UsePhone))
            throw new InvalidDataException("NetSwitch could not verify the saved adapter configuration.");

        // Legacy versions implicitly guarded the second slot and their recovery marker always fell back to the first.
        if (!document.RootElement.TryGetProperty(nameof(Selection.Guards), out _) && saved.Phone != Guid.Empty)
        {
            saved.Guards[saved.Phone] = GuardMode.InternetOnly;
            if (saved.Pending) saved = saved with { UsePhone = false };
        }
        return saved;
    }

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
