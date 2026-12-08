using NetSwitch.Shared;
using NetSwitch.Tray;

internal static class TrayStateChecks
{
    internal static void Run()
    {
        var wifi = new AdapterInfo(Guid.NewGuid(), "Wi-Fi", true, true, true, true) { IsPhysical = true };
        var wired = new AdapterInfo(Guid.NewGuid(), "Intel Ethernet I225-V #123", true, false, false, true) { IsPhysical = true };
        var tunnel = new AdapterInfo(Guid.NewGuid(), "Hyper-V Virtual Ethernet Adapter Extended Name", false, false, false, false)
            { Guard = GuardMode.AllTraffic };
        var absent = tunnel with { Id = Guid.NewGuid(), Name = "Disconnected VPN", CanPair = false, Guard = GuardMode.InternetOnly };
        var restoring = absent with { Id = Guid.NewGuid(), Name = "USB", Guard = GuardMode.Off, GuardRecoveryPending = true };
        var unsupported = absent with { Id = Guid.NewGuid(), Name = "Unavailable", Guard = GuardMode.Off };
        var state = new Snapshot(default, default, false, [wifi, wired, tunnel, absent, restoring, unsupported], null)
            { SelectedAdapters = [wifi.Id, tunnel.Id, wired.Id, absent.Id], ActiveAdapter = wifi.Id };

        var cards = TrayState.Cards(state);
        Check(cards.Select(card => card.Id).SequenceEqual(state.SelectedAdapters), "Cards preserve the saved order for all selected adapters.");
        Check(cards[1].Name == tunnel.Name && cards[1].State.Contains("All traffic blocked") && !cards[1].CanActivate,
            "A disabled virtual adapter keeps its full name and guard state.");
        Check(cards[2].CanActivate && !cards[0].CanActivate && !cards[3].CanActivate && TrayState.CanToggle(state),
            "Quick switch can skip a blocked adapter and activate the third adapter.");
        Check(TrayState.GuardAdapters(state, AdapterFilter.Physical).ToHashSet().SetEquals([wifi, wired, tunnel, absent, restoring]),
            "Guarded and restoring adapters remain editable even outside the physical filter.");
        Check(TrayState.GuardAdapters(state, AdapterFilter.Virtual).ToHashSet().SetEquals([tunnel, absent, restoring]),
            "Unsupported unguarded adapters do not appear in the guard editor.");

        var empty = state with { SelectedAdapters = [], ActiveAdapter = Guid.Empty };
        Check(TrayState.Cards(empty).Length == 0 && !TrayState.CanToggle(empty), "An empty selection has no quick switch target.");
        Check(TrayState.Candidates(empty, default).ToHashSet().SetEquals([wifi, wired, tunnel]),
            "The default Add menu offers every supported adapter type.");
        var one = state with { SelectedAdapters = [wifi.Id] };
        Check(TrayState.Candidates(one, AdapterFilter.Physical).SequenceEqual([wired]) &&
            TrayState.Candidates(one, AdapterFilter.Virtual).SequenceEqual([tunnel]), "Add offers only unselected adapters of the chosen type.");
        Check(TrayState.Cards(one).Length == 1 && !TrayState.CanToggle(one), "A single active adapter has no alternate target.");
        Check(TrayState.CanToggle(one with { ActiveAdapter = Guid.Empty }), "A selected adapter that reconnected can be activated.");

        var standby = tunnel with { Connected = true, Guard = GuardMode.InternetOnly };
        var standalone = state with { Adapters = [wifi, standby], SelectedAdapters = [wifi.Id, standby.Id] };
        Check(TrayState.Cards(standalone)[1] is { State: "Internet blocked · LAN allowed", CanActivate: true },
            "A connected internet-only standby adapter can be activated.");
        Check(!TrayState.Cards(standalone with { ActiveAdapter = standby.Id })[1].State.Contains("Internet blocked"),
            "The active adapter's internet-only guard is paused.");
        Check(!TrayState.CanToggle(standalone with { Adapters = [wifi, tunnel] }),
            "The quick switch cannot activate a fully blocked adapter.");
        var blockedActive = standalone with { Adapters = [wifi with { Connected = false, Guard = GuardMode.AllTraffic }, standby] };
        Check(TrayState.CanToggle(blockedActive), "The quick switch can leave a fully blocked active adapter.");
        Check(TrayState.Cards(null).Length == 0 && TrayState.GuardAdapters(null, default).Length == 0 && !TrayState.CanToggle(null),
            "A missing service snapshot cannot present stale switches.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
