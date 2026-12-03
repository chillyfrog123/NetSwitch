using NetSwitch.Shared;
using NetSwitch.Tray;

internal static class TrayStateChecks
{
    internal static void Run()
    {
        const string physicalName = "Intel Ethernet Controller I225-V #123";
        const string virtualName = "Hyper-V Virtual Ethernet Adapter Extended Name";
        var physical = new AdapterInfo(Guid.NewGuid(), physicalName, true, true, true, true) { IsPhysical = true };
        var virtualNic = new AdapterInfo(Guid.NewGuid(), virtualName, false, false, false, false) { Guard = GuardMode.AllTraffic };
        var unlisted = new AdapterInfo(Guid.NewGuid(), "Unlisted", false, false, false, false) { CanPair = false };
        var guardedUnavailable = unlisted with { Id = Guid.NewGuid(), Name = "Unavailable", Guard = GuardMode.InternetOnly };
        var state = new Snapshot(physical.Id, virtualNic.Id, false, [physical, virtualNic, unlisted, guardedUnavailable], null);

        Check(TrayState.Filter(state, default).SequenceEqual([physical]), "Physical filter is the default.");
        Check(TrayState.Filter(state, AdapterFilter.Virtual).SequenceEqual([virtualNic, guardedUnavailable]),
            "Virtual filter keeps disconnected guarded adapters editable.");
        Check(TrayState.Filter(state, AdapterFilter.All).Length == 3, "All filter excludes unsupported unguarded entries.");
        Check(TrayState.Cards(state)[1].Name == virtualName && TrayState.Cards(state)[1].State.Contains("All traffic blocked"),
            "Full name and confirmed full guard are shown even when adapter is disconnected.");
        Check(TrayState.CanPair(state, physical.Id, virtualNic.Id) && !TrayState.CanPair(state, virtualNic.Id, physical.Id),
            "An unavailable adapter is valid as a fallback, not as the primary.");
        Check(!TrayState.CanPair(state, physical.Id, physical.Id), "The same adapter cannot fill both slots.");
        Check(!TrayState.CanToggle(state), "Quick switch cannot activate a fully blocked adapter.");

        var availableVirtual = virtualNic with { Connected = true, Guard = GuardMode.InternetOnly };
        var switchable = state with { Adapters = [physical, availableVirtual] };
        Check(TrayState.CanToggle(switchable), "A standby internet-only guard does not prevent quick switch.");
        Check(TrayState.Cards(switchable)[1].State == "Internet blocked · LAN allowed",
            "A confirmed internet-only guard is distinguishable from a full block.");
        Check(!TrayState.Cards(switchable with { UsePhone = true })[1].State.Contains("Internet blocked"),
            "Internet-only guard is shown as paused on the selected adapter.");

        var blockedActive = state with { Adapters = [physical with { Guard = GuardMode.AllTraffic, Connected = false }, availableVirtual] };
        Check(TrayState.Selected(blockedActive) == physical.Id && TrayState.CanToggle(blockedActive),
            "A fully blocked adapter stays selected but the user can switch away.");
        Check(TrayState.Filter(null, AdapterFilter.All).Length == 0 && !TrayState.CanToggle(null),
            "Service unavailability cannot present stale switches.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
