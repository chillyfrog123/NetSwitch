using System.Text.Json;
using NetSwitch.Shared;

namespace NetSwitch.Service;

internal interface INetworkOperations : IDisposable
{
    ulong? Lookup(Guid adapter);
    bool? IsEnabled(Guid adapter);
    void SetEnabled(Guid adapter, bool enabled, Action? beforeChange = null, bool allowMissing = false);
    InterfaceSettings? Read(Guid adapter, ushort family);
    void Write(Guid adapter, ushort family, InterfaceSettings target);
    void SetBlocks(Dictionary<Guid, ulong> targets, IEnumerable<Guid> tracked);
    void ClearAdapterBlocks(Guid adapter);
    void AllowLocal(Dictionary<Guid, ulong> adapters);
    void RemoveFilters(IEnumerable<Guid> tracked);
}

internal sealed class WindowsNetworkOperations : INetworkOperations
{
    private readonly NetworkGuard guard = new();

    public ulong? Lookup(Guid adapter) => NetworkInterfaces.Lookup(adapter) ?? AdapterAdministration.LookupLuid(adapter);
    public bool? IsEnabled(Guid adapter) => AdapterAdministration.IsEnabled(adapter);
    public void SetEnabled(Guid adapter, bool enabled, Action? beforeChange = null, bool allowMissing = false) =>
        AdapterAdministration.SetEnabled(adapter, enabled, beforeChange, allowMissing);
    public InterfaceSettings? Read(Guid adapter, ushort family) => NetworkInterfaces.Read(adapter, family);
    public void Write(Guid adapter, ushort family, InterfaceSettings target) => NetworkInterfaces.Write(adapter, family, target);
    public void SetBlocks(Dictionary<Guid, ulong> targets, IEnumerable<Guid> tracked) => guard.SetBlocks(targets, tracked);
    public void ClearAdapterBlocks(Guid adapter) => guard.SetBlocks([], [adapter], retireLegacy: false);
    public void AllowLocal(Dictionary<Guid, ulong> adapters) => guard.AllowLocal(adapters);
    public void RemoveFilters(IEnumerable<Guid> tracked) => guard.Remove(tracked);
    public void Dispose() => guard.Dispose();
}

internal sealed class NetworkPolicy(string journalFile, INetworkOperations network) : ISwitchPolicy
{
    internal NetworkPolicy() : this(Path.Combine(StateDirectory.Path, "network.json"), new WindowsNetworkOperations()) { }

    public IReadOnlyCollection<Guid> DisabledAdapters { get; private set; } = [];

    private sealed record Entry(Guid Adapter, ushort Family, InterfaceSettings Original, InterfaceSettings Last, InterfaceSettings? Pending);
    private sealed record Journal(Dictionary<Guid, ulong> PhoneLuids, List<Entry> Entries)
    {
        // PhoneLuids remains readable for upgrades, but stale LUIDs are never reused.
        public HashSet<Guid> FilterAdapters { get; init; } = [];
        public HashSet<Guid> InternetBlocks { get; set; } = [];
        public HashSet<Guid> FullBlocks { get; set; } = [];
        public HashSet<Guid> DisabledAdapters { get; init; } = [];
    }

    // The controller serializes every use of this service-owned journal. During
    // preparation the old blocks and the candidate's guard stay in place even
    // though its routes are installed for verification.
    public void Apply(Selection? selection, bool preparing = false, bool switching = false)
    {
        if (selection is null && !File.Exists(journalFile))
        {
            DisabledAdapters = [];
            return;
        }
        var journal = Load();
        var guards = selection?.Guards ?? [];
        var active = selection?.Active ?? Guid.Empty;
        var full = guards.Where(kv => kv.Value == GuardMode.AllTraffic).Select(kv => kv.Key).ToHashSet();
        var internet = guards.Where(kv => kv.Value == GuardMode.InternetOnly && kv.Key != active)
            .Select(kv => kv.Key).ToHashSet();
        var controlled = internet.ToHashSet();
        if (selection is not null && active != Guid.Empty)
            controlled.UnionWith(selection.SelectedAdapters.Select(adapter => adapter.Id));

        // Off must work even when another adapter cannot be resolved or enforced.
        // Include journal-only IDs for interrupted changes and upgrades from older versions.
        if (!preparing)
        {
            var releasing = journal.DisabledAdapters.Union(journal.FilterAdapters)
                .Union(journal.InternetBlocks).Union(journal.FullBlocks)
                .Union(selection?.PendingGuardOff ?? []).Except(guards.Keys).ToArray();
            ReleaseGuards(journal, releasing, controlled, active);
        }

        // Tracked IDs are cleanup candidates, not a reason to recreate a block.
        // Only a switch in preparation preserves the old committed protection.
        var stage = internet.Union(full).ToHashSet();
        if (preparing) stage.UnionWith(journal.InternetBlocks.Union(journal.FullBlocks));
        if (preparing && switching && guards.GetValueOrDefault(active) == GuardMode.InternetOnly)
            stage.Add(active);

        // A disabled adapter being converted to internet-only must be protected
        // before it is re-enabled. If its identity cannot currently be resolved,
        // refuse that transition rather than allowing unintended traffic.
        var stageLuids = Resolve(stage);
        if (!preparing)
            foreach (var adapter in journal.DisabledAdapters.Where(id => internet.Contains(id) && !stageLuids.ContainsKey(id)))
                if (network.IsEnabled(adapter).HasValue)
                    throw new IOException("Windows could not identify the disabled adapter for internet-only protection. Keep it blocked or turn protection off first.");

        var known = journal.FilterAdapters.Count;
        journal.FilterAdapters.UnionWith(stage);
        if (journal.FilterAdapters.Count != known) Save(journal);
        network.SetBlocks(stageLuids, journal.FilterAdapters);
        // LAN exceptions are dynamic and must be identity-checked each time.
        // Old LAN permits survive preparation. Full block never creates permits.
        var allowLan = internet.ToHashSet();
        if (preparing) allowLan.UnionWith(journal.InternetBlocks);
        if (preparing && switching && guards.GetValueOrDefault(active) == GuardMode.InternetOnly)
            allowLan.Add(active);
        network.AllowLocal(stageLuids.Where(kv => allowLan.Contains(kv.Key) && !full.Contains(kv.Key)).ToDictionary());

        foreach (var adapter in full)
            EnforceDisabled(journal, adapter);
        if (!preparing)
            foreach (var adapter in journal.DisabledAdapters.Where(id => guards.GetValueOrDefault(id) == GuardMode.InternetOnly).ToArray())
                RestoreDisabled(journal, adapter);

        foreach (var entry in journal.Entries.ToArray())
            if (!controlled.Contains(entry.Adapter))
                RestoreEntry(journal, entry);

        foreach (var adapter in controlled)
        {
            if (full.Contains(adapter)) continue;
            foreach (var family in new[] { NetworkInterfaces.IPv4, NetworkInterfaces.IPv6 })
                ApplyInterface(journal, adapter, family, selected: adapter == active, blockDefault: internet.Contains(adapter));
        }

        if (preparing) return;
        var final = internet.Union(full).ToHashSet();
        var finalLuids = Resolve(final);
        network.AllowLocal(finalLuids.Where(kv => internet.Contains(kv.Key)).ToDictionary());
        network.SetBlocks(finalLuids, journal.FilterAdapters);
        if (!journal.InternetBlocks.SetEquals(internet) || !journal.FullBlocks.SetEquals(full) ||
            !journal.FilterAdapters.SetEquals(final) || journal.PhoneLuids.Count != 0)
        {
            journal.InternetBlocks = internet;
            journal.FullBlocks = full;
            journal.FilterAdapters.IntersectWith(final);
            journal.PhoneLuids.Clear();
            Save(journal);
        }
    }

    private void ReleaseGuards(Journal journal, Guid[] adapters, HashSet<Guid> controlled, Guid active)
    {
        List<string> failures = [];
        foreach (var adapter in adapters)
        {
            try
            {
                // Remove only this adapter's keyed rules. Other adapters keep their guards.
                network.ClearAdapterBlocks(adapter);
                if (journal.DisabledAdapters.Contains(adapter))
                    RestoreDisabled(journal, adapter);

                // Internet-only also suppressed default routes. Restore those before
                // touching another adapter that could fail its own reconciliation.
                foreach (var entry in journal.Entries.Where(e => e.Adapter == adapter).ToArray())
                {
                    if (controlled.Contains(adapter))
                        ApplyInterface(journal, adapter, entry.Family, selected: adapter == active, blockDefault: false);
                    else
                        RestoreEntry(journal, entry);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException)
            {
                failures.Add($"{adapter}: {ex.Message}");
            }
        }
        if (failures.Count > 0) throw new IOException("Could not finish turning Data Guard off. " + string.Join(" ", failures));
    }

    private Dictionary<Guid, ulong> Resolve(IEnumerable<Guid> adapters)
    {
        var result = new Dictionary<Guid, ulong>();
        foreach (Guid adapter in adapters)
            if (network.Lookup(adapter) is ulong luid)
                result.Add(adapter, luid);
        if (result.Values.Distinct().Count() != result.Count)
            throw new IOException("Windows returned duplicate interface identities.");
        return result;
    }

    private void EnforceDisabled(Journal journal, Guid adapter)
    {
        network.SetEnabled(adapter, false, beforeChange: () =>
        {
            if (journal.DisabledAdapters.Add(adapter))
                Save(journal); // Undo intent must be durable before invoking Windows.
        }, allowMissing: journal.FullBlocks.Contains(adapter));
    }

    private bool RestoreDisabled(Journal journal, Guid adapter)
    {
        var enabled = network.IsEnabled(adapter);
        if (enabled is null) return false; // Preserve ownership for reconnection.
        if (!enabled.Value) network.SetEnabled(adapter, true);
        journal.DisabledAdapters.Remove(adapter);
        Save(journal);
        return true;
    }

    private void ApplyInterface(Journal journal, Guid adapter, ushort family, bool selected, bool blockDefault)
    {
        var actual = network.Read(adapter, family);
        if (actual == null) return;
        var entry = journal.Entries.Find(item => item.Adapter == adapter && item.Family == family);
        var original = entry == null ? actual : OriginalWithExternalChanges(entry, actual);
        var desired = new InterfaceSettings(false, selected ? 1u : 60000u, blockDefault || original.IgnoreDefault);
        var updated = new Entry(adapter, family, original, entry?.Last ?? actual, desired);

        if (actual.Agrees(desired) && entry?.Pending == null && entry?.Last == desired && entry.Original == original) return;
        Replace(journal, entry, updated);
        Save(journal); // The undo information must reach disk before changing the OS.
        network.Write(adapter, family, desired);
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

    private void RestoreEntry(Journal journal, Entry entry)
    {
        // SetIpInterfaceEntry modifies the live interface only. A deleted live row has
        // no settings to undo. An unplugged interface that still has a row is restored.
        if (network.Read(entry.Adapter, entry.Family) is {} actual)
            network.Write(entry.Adapter, entry.Family, OriginalWithExternalChanges(entry, actual));
        journal.Entries.Remove(entry);
        Save(journal);
    }

    public void Restore()
    {
        var journal = Load();
        foreach (var adapter in journal.DisabledAdapters.ToArray())
            RestoreDisabled(journal, adapter);
        if (journal.DisabledAdapters.Count != 0)
            throw new IOException("Reconnect adapters disabled by NetSwitch before uninstalling so they can be restored.");
        foreach (var entry in journal.Entries.ToArray()) RestoreEntry(journal, entry);
        network.RemoveFilters(journal.FilterAdapters);
        File.Delete(journalFile);
        File.Delete(journalFile + ".new");
    }

    public void Dispose() => network.Dispose();

    private Journal Load()
    {
        var journal = File.Exists(journalFile)
            ? JsonSerializer.Deserialize<Journal>(File.ReadAllBytes(journalFile)) : new Journal([], []);
        if (journal is not { PhoneLuids: not null, Entries: not null, FilterAdapters: not null, InternetBlocks: not null, FullBlocks: not null, DisabledAdapters: not null })
            throw new InvalidDataException("The network settings journal could not be read.");
        DisabledAdapters = journal.DisabledAdapters;
        return journal;
    }

    private void Save(Journal journal)
    {
        using (var file = new FileStream(journalFile + ".new", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(file, journal);
            file.Flush(true);
        }
        File.Move(journalFile + ".new", journalFile, overwrite: true);
    }
}
