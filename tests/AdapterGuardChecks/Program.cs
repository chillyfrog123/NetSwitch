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
Ok(Pair(b, d).Error is not null && disk is { Pending: false } && disk.Active == a && disk.Phone == b &&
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
Ok(Set(a, GuardMode.AllTraffic).Error is null && fake.Effective(a) == GuardMode.AllTraffic, "explicit full block of selected adapter");
Ok(Toggle().Error is null && fake.Effective(a) == GuardMode.AllTraffic, "switch away without undoing full block");
Ok(Set(c, (GuardMode)100).Error is not null && disk!.Guards[c] == GuardMode.AllTraffic, "reject unrecognized mode");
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
