using System.Text.Json;

namespace NetSwitch.Service;

internal sealed class NetworkPolicy : ISwitchPolicy
{
    private readonly NetworkGuard guard = new();
    private static string JournalFile => Path.Combine(StateDirectory.Path, "network.json");
    private sealed record Entry(Guid Adapter, ushort Family, InterfaceSettings Original, InterfaceSettings Last, InterfaceSettings? Pending);
    private sealed record Journal(Dictionary<Guid, ulong> PhoneLuids, List<Entry> Entries);

    // The service holds the state-directory lock and serializes all calls to this object.
    public void Apply(Guid ethernet, Guid phone, bool usePhone) => ApplyCore(ethernet, phone, usePhone, keepBlock: false);

    public void PreparePhone(Guid ethernet, Guid phone) => ApplyCore(ethernet, phone, usePhone: true, keepBlock: true);

    private void ApplyCore(Guid ethernet, Guid phone, bool usePhone, bool keepBlock)
    {
        if (ethernet == phone || ethernet == Guid.Empty || phone == Guid.Empty)
            throw new ArgumentException("Choose two distinct network adapters.");
        var journal = Load();
        ulong? luid = NetworkInterfaces.Lookup(phone);
        if (!luid.HasValue && journal.PhoneLuids.TryGetValue(phone, out var lastLuid)) luid = lastLuid;
        if (!luid.HasValue) throw new IOException("Connect the paired phone to finish setting its network policy.");

        if (!usePhone || keepBlock) guard.SetBlock(luid);
        if (journal.PhoneLuids.GetValueOrDefault(phone) != luid.Value)
        {
            journal.PhoneLuids[phone] = luid.Value;
            Save(journal);
        }
        if (usePhone) guard.ClosePermits();
        else
        {
            try { guard.AllowLocal(phone, luid.Value); }
            catch
            {
                // If Windows cannot report current addresses/routes, drop any stale LAN exceptions.
                guard.ClosePermits();
                throw;
            }
        }
        foreach (var entry in journal.Entries.ToArray())
            if (entry.Adapter != ethernet && entry.Adapter != phone) RestoreEntry(journal, entry);

        foreach (var family in new[] { NetworkInterfaces.IPv4, NetworkInterfaces.IPv6 })
        {
            ApplyInterface(journal, phone, family, selected: usePhone, blockDefault: !usePhone);
            ApplyInterface(journal, ethernet, family, selected: !usePhone, blockDefault: false);
        }

        if (usePhone && !keepBlock) guard.SetBlock(null);
    }

    private static void ApplyInterface(Journal journal, Guid adapter, ushort family, bool selected, bool blockDefault)
    {
        var actual = NetworkInterfaces.Read(adapter, family);
        if (actual == null) return;
        var entry = journal.Entries.Find(item => item.Adapter == adapter && item.Family == family);
        var original = entry == null ? actual : OriginalWithExternalChanges(entry, actual);
        var desired = new InterfaceSettings(false, selected ? 1u : 60000u, blockDefault || original.IgnoreDefault);
        var updated = new Entry(adapter, family, original, entry?.Last ?? actual, desired);

        if (actual.Agrees(desired) && entry?.Pending == null && entry?.Last == desired && entry.Original == original) return;
        Replace(journal, entry, updated);
        Save(journal); // The undo information must reach disk before changing the OS.
        NetworkInterfaces.Write(adapter, family, desired);
        Replace(journal, updated, updated with { Last = desired, Pending = null });
        Save(journal);
    }

    private static InterfaceSettings OriginalWithExternalChanges(Entry entry, InterfaceSettings actual)
    {
        bool ownedMetric = actual.SameMetric(entry.Last) || (entry.Pending != null && actual.SameMetric(entry.Pending));
        bool ownedDefault = actual.IgnoreDefault == entry.Last.IgnoreDefault || actual.IgnoreDefault == entry.Pending?.IgnoreDefault;
        return new InterfaceSettings(ownedMetric ? entry.Original.Automatic : actual.Automatic,
            ownedMetric ? entry.Original.Metric : actual.Metric, ownedDefault ? entry.Original.IgnoreDefault : actual.IgnoreDefault);
    }

    private static void Replace(Journal journal, Entry? previous, Entry next)
    {
        if (previous != null) journal.Entries.Remove(previous);
        journal.Entries.Add(next);
    }

    private static void RestoreEntry(Journal journal, Entry entry)
    {
        // SetIpInterfaceEntry modifies the live interface only. A deleted live row has
        // no settings to undo. An unplugged interface that still has a row is restored.
        if (NetworkInterfaces.Read(entry.Adapter, entry.Family) is {} actual)
            NetworkInterfaces.Write(entry.Adapter, entry.Family, OriginalWithExternalChanges(entry, actual));
        journal.Entries.Remove(entry);
        Save(journal);
    }

    public void Restore()
    {
        var journal = Load();
        foreach (var entry in journal.Entries.ToArray()) RestoreEntry(journal, entry);
        guard.Remove();
        File.Delete(JournalFile);
        File.Delete(JournalFile + ".new");
    }

    public void Dispose() => guard.Dispose();

    private static Journal Load()
    {
        if (!File.Exists(JournalFile)) return new([], []);
        return JsonSerializer.Deserialize<Journal>(File.ReadAllBytes(JournalFile)) is { PhoneLuids: not null, Entries: not null } state
            ? state : throw new InvalidDataException("The network settings journal could not be read.");
    }

    private static void Save(Journal journal)
    {
        using (var file = new FileStream(JournalFile + ".new", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(file, journal);
            file.Flush(true);
        }
        File.Move(JournalFile + ".new", JournalFile, overwrite: true);
    }
}
