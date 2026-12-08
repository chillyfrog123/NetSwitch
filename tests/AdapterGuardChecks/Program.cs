using NetSwitch.Service;
using NetSwitch.Shared;

TrayStateChecks.Run();
ServiceStartupChecks.Run();

var a = Guid.NewGuid();
var b = Guid.NewGuid();
var c = Guid.NewGuid();
var d = Guid.NewGuid();
var fake = new MockPolicy();
var failCommit = false;
var failVerification = false;
Selection? disk = null;
Selection? beforePrepare = null;
void Save(Selection state)
{
    if (failCommit && !state.Pending) { failCommit = false; throw new IOException("disk error"); }
    disk = state;
}
AdapterInfo[] Read(Selection? state, bool verify)
{
    if (verify)
    {
        if (fake.Preparing && disk?.Pending == true) beforePrepare = disk;
        if (failVerification) throw new InvalidOperationException("route did not converge");
    }
    return [new(a, "Wi-Fi", true, true, true, true) { IsPhysical = true },
        new(b, "VPN tunnel", true, false, false, true), new(c, "Ethernet", true, false, false, true) { IsPhysical = true },
        new(d, "Offline virtual", false, false, false, false)];
}
using var controller = new SwitchController(null, fake, Read, Save);
Snapshot Set(Guid id, GuardMode mode) => controller.Execute(new("guard", default, default) { Adapter = id, Guard = mode });
Snapshot Pair(Guid first, Guid second) => controller.Execute(new("pair", first, second));
Snapshot Toggle() => controller.Execute(new("toggle", default, default));
void Ok(bool result, string test) { if (!result) throw new Exception(test); }

using (var onlyEthernet = new SwitchController(null, new MockPolicy(),
    (_, _) => [new(a, "Only Ethernet", true, true, false, true)], _ => throw new Exception("Unsafe guard saved")))
{
    var blocked = onlyEthernet.Execute(new("guard", default, default) { Adapter = a, Guard = GuardMode.InternetOnly });
    Ok(blocked.Error?.Contains("only known internet") == true,
        "avoid guarding the preferred internet adapter with no known fallback and no active pairing");
}
Ok(Set(c, GuardMode.AllTraffic).Error is null && disk!.Guards[c] == GuardMode.AllTraffic, "guard before pairing");
Ok(Pair(a, d).Error is null && Toggle().Error is not null, "known disconnected fallback allowed; cannot activate");
Ok(Pair(a, b).Error is null && disk!.Active == a, "physical/virtual pair, no USB assumption");
Ok(Set(b, GuardMode.InternetOnly).Error is null && fake.Effective(b) == GuardMode.InternetOnly, "guard applied independently");
Ok(Toggle().Error is null && beforePrepare!.Active == a && fake.Effective(b) == GuardMode.Off, "guard held through verification and suspended after commit");
Ok(Toggle().Error is null && fake.Effective(b) == GuardMode.InternetOnly && fake.Effective(c) == GuardMode.AllTraffic, "independent guard resumes");
Ok(Set(b, GuardMode.AllTraffic).Error is null && Toggle().Error is not null && fake.Effective(b) == GuardMode.AllTraffic, "no automatic bypass of full guard");
Ok(Set(b, GuardMode.InternetOnly).Error is null, "manual unblock");
failVerification = true;
Ok(Pair(b, d).Error is not null && disk is { Pending: false } && disk.Active == a && disk.SelectedAdapters.Select(item => item.Id).SequenceEqual([a, b]) &&
    fake.Effective(b) == GuardMode.InternetOnly, "failed re-pair preserves former pair and protection");
failVerification = false;
fake.FailOnce = true;
Ok(Toggle().Error is not null && disk!.Active == a && fake.Effective(b) == GuardMode.InternetOnly, "partial policy failure rolls back");
failCommit = true;
Ok(Toggle().Error is not null && disk!.Active == a && fake.Effective(b) == GuardMode.InternetOnly, "commit failure rolls back OS policy");
var pending = disk! with { Pending = true };
using (var reopened = new SwitchController(pending, fake, Read, Save))
{
    reopened.Reconcile();
    Ok(disk is { Pending: false } && disk.Active == a && fake.Effective(b) == GuardMode.InternetOnly, "restart restores confirmed selection");
}
using (var reopened = new SwitchController(pending, fake, Read, Save))
{
    fake.FailOnce = true;
    var off = reopened.Execute(new("guard", default, default) { Adapter = b, Guard = GuardMode.Off });
    Ok(off.Error is not null && disk is { Pending: true } && !disk.Guards.ContainsKey(b),
        "Off remains the desired state even when recovery fails");
    reopened.Reconcile();
    Ok(disk is { Pending: false } && !disk.Guards.ContainsKey(b) && fake.Effective(b) == GuardMode.Off,
        "retry releases the guard without reapplying the old block");
}
Ok(Set(a, GuardMode.AllTraffic).Error is not null && fake.Effective(a) == GuardMode.Off,
    "last working adapter stays available when both other connected adapters are guarded");
Ok(Set(c, GuardMode.Off).Error is null, "release an alternative first");
Ok(Set(a, GuardMode.AllTraffic).Error is null && fake.Effective(a) == GuardMode.AllTraffic, "explicit full block with a working alternative");
Ok(Toggle().Error is null && fake.Effective(a) == GuardMode.AllTraffic, "switch away without undoing full block");
Ok(Set(c, (GuardMode)100).Error is not null && !disk!.Guards.ContainsKey(c), "reject unrecognized mode");
Ok(Set(a, GuardMode.Off).Error is null, "unblock selected and non-selected toggles");
var parallel = Enumerable.Range(0, 10).Select(_ => Task.Run(Toggle)).ToArray();
Ok((await Task.WhenAll(parallel)).All(result => result.Error is null) && disk!.Active == b,
    "simultaneous toggle requests are serialized");
var legacy = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
{
    Ethernet = a, EthernetName = "Wi-Fi", Phone = b, PhoneName = "Legacy secondary", UsePhone = true, Pending = true
});
var migrated = SelectionStore.Parse(legacy);
Ok(migrated.Active == a && migrated.Guards[b] == GuardMode.InternetOnly, "migrate legacy pending policy");
Ok(SelectionStore.Parse(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(Selection.Empty)).Active == Guid.Empty,
    "unpaired policy can be persisted and reloaded");
var saved25 = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
{
    Ethernet = a, EthernetName = "Wi-Fi", Phone = b, PhoneName = "VPN", UsePhone = true, Pending = false,
    Guards = new Dictionary<Guid, GuardMode> { [c] = GuardMode.AllTraffic }
});
var upgraded = SelectionStore.Parse(saved25);
Ok(upgraded.SelectedAdapters.Select(adapter => adapter.Id).SequenceEqual([a, b]) && upgraded.Active == b &&
    upgraded.Guards.Count == 1 && upgraded.Guards[c] == GuardMode.AllTraffic, "0.2.5 preserves names, order, active adapter and guards");
var failScan = false;
var missing = Guid.Empty;
Selection? listDisk = null;
var listPolicy = new MockPolicy();
using var many = new SwitchController(upgraded, listPolicy, (s, verify) =>
    failScan ? throw new IOException("provider offline") : Read(s, verify).Where(item => item.Id != missing).ToArray(),
    state => listDisk = state);
Snapshot Select(params Guid[] ids) => many.Execute(new("select", default, default) { SelectedAdapters = ids });
Snapshot Activate(Guid id) => many.Execute(new("activate", default, default) { Adapter = id });
Snapshot Guard(Guid id, GuardMode mode) => many.Execute(new("guard", default, default) { Adapter = id, Guard = mode });
var added = Select(b, c, d, a);
Ok(added.Error is null && added.SelectedAdapters.SequenceEqual([b, c, d, a]) && added.ActiveAdapter == b,
    "ordered four-adapter selection preserves the active adapter");
Ok(Select(a, a).Error != null && Select(Guid.Empty).Error != null && Select(Guid.NewGuid()).Error != null &&
    listDisk!.SelectedAdapters.Length == 4, "reject duplicate, empty and unknown identities without changing selection");
Ok(many.Execute(new("status", default, default) { SelectedAdapters = [] }).Error != null &&
    many.Execute(new("select", default, default) { SelectedAdapters = [a], Guard = GuardMode.AllTraffic }).Error != null,
    "reject unrelated payloads");
Ok(Activate(d).Error != null && Activate(c).Error != null, "disconnected and fully blocked selections cannot be activated");
Ok(many.Execute(new("toggle", default, default)).ActiveAdapter == a &&
    many.Execute(new("toggle", default, default)).ActiveAdapter == b, "quick switching wraps around and skips unavailable adapters");
Ok(Activate(a).ActiveAdapter == a && Select(b, c, d).ActiveAdapter == b, "activate by ID, then remove the active adapter");
missing = d;
Ok(Select(d, c, b).Error == null, "saved adapters may remain in the list while absent");
Ok(Select(c, d).ActiveAdapter == Guid.Empty && listDisk!.SelectedAdapters.Length == 2,
    "selection with only blocked or missing adapters stays editable");
Ok(Select().SelectedAdapters.Length == 0 && listDisk!.Guards[c] == GuardMode.AllTraffic,
    "clearing the list releases preferences and keeps independently configured guards");
Ok(Select(a).ActiveAdapter == a && Activate(b).Error != null, "one selected adapter and explicit membership validation");
var roundTrip = SelectionStore.Parse(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(listDisk));
Ok(roundTrip.SelectedAdapters.Single().Name == "Wi-Fi" && roundTrip.Active == a && roundTrip.Guards[c] == GuardMode.AllTraffic,
    "new selection persists with per-adapter guard modes");
failScan = true;
var fallbackRows = many.Execute(new("status", default, default));
Ok(fallbackRows.Error != null && fallbackRows.Adapters.Any(item => item.Id == a && item.Name == "Wi-Fi") &&
    fallbackRows.Adapters.Any(item => item.Id == c && item.Guard == GuardMode.AllTraffic), "status provider failure keeps recovery rows visible");
listPolicy.FailOnce = true;
var release = Guard(c, GuardMode.Off);
Ok(listDisk!.Pending && !listDisk.Guards.ContainsKey(c) && release.Adapters.Any(item => item.Id == c && item.GuardRecoveryPending),
    "pending Off survives a failed apply and remains reachable without a status provider");
using (var reopened = new SwitchController(SelectionStore.Parse(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(listDisk)),
    listPolicy, (_, _) => throw new IOException("still offline"), state => listDisk = state))
{
    var retry = reopened.Execute(new("guard", default, default) { Adapter = c, Guard = GuardMode.Off });
    Ok(!listDisk.Pending && listDisk.PendingGuardOff.Count == 0 && retry.Adapters.All(item => !item.GuardRecoveryPending) &&
        listPolicy.Effective(c) == GuardMode.Off, "Off retries offline after restart");
}

Console.WriteLine("AdapterGuardChecks: policy, persistence, concurrent switches and recovery checks passed.");

namespace NetSwitch.Service
{
    internal static class StateDirectory { internal static string Path => throw new NotSupportedException(); }
    internal static class AdapterStatus
    {
        internal static AdapterInfo[] Read(Selection? _, bool __) => throw new NotSupportedException();
    }
    internal sealed class NetworkPolicy : ISwitchPolicy
    {
        public void Apply(Selection? _, bool preparing = false, bool switching = false) => throw new NotSupportedException();
        public void Dispose() { }
    }
    internal sealed class MockPolicy : ISwitchPolicy
    {
        private Selection? applied;
        internal bool Preparing;
        internal bool FailOnce;
        public void Apply(Selection? state, bool preparing = false, bool switching = false)
        {
            applied = state;
            Preparing = preparing;
            if (FailOnce && !preparing) { FailOnce = false; throw new IOException("partial failure"); }
        }
        internal GuardMode Effective(Guid id)
        {
            var mode = applied?.Guards.GetValueOrDefault(id) ?? GuardMode.Off;
            return mode == GuardMode.InternetOnly && applied!.Active == id && !Preparing ? GuardMode.Off : mode;
        }
        public void Dispose() { }
    }
}
