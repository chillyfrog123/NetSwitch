using NetSwitch.Shared;

namespace NetSwitch.Tray;

internal sealed record AdapterCard(Guid Id, string Name, string State, string Badge, bool CanActivate);
internal enum AdapterFilter { All, Physical, Virtual }

internal static class TrayState
{
    internal static string RouteText(Snapshot state)
    {
        var v4 = state.Adapters.FirstOrDefault(a => a.UsingV4);
        var v6 = state.Adapters.FirstOrDefault(a => a.UsingV6);
        if (v4 is null && v6 is null) return "No active internet adapter";
        if (v4 is not null && v6 is not null && v4.Id != v6.Id)
            return $"IPv4: {v4.Name}\nIPv6: {v6.Name}";
        return $"Using {(v4 ?? v6)!.Name}";
    }

    internal static AdapterInfo[] Candidates(Snapshot? state, AdapterFilter filter)
    {
        if (state is null) return [];
        var selected = state.SelectedAdapters.ToHashSet();
        return Sorted(state.Adapters.Where(a => a.CanPair && !selected.Contains(a.Id) && Matches(a, filter)));
    }

    internal static AdapterInfo[] GuardAdapters(Snapshot? state, AdapterFilter filter) =>
        state is null ? [] : Sorted(state.Adapters.Where(a => a.Guard != GuardMode.Off || a.GuardRecoveryPending ||
            (a.CanPair && Matches(a, filter))));

    private static AdapterInfo[] Sorted(IEnumerable<AdapterInfo> adapters) =>
        adapters.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(a => a.Id).ToArray();

    private static bool Matches(AdapterInfo adapter, AdapterFilter filter) =>
        filter == AdapterFilter.All || adapter.IsPhysical == (filter == AdapterFilter.Physical);

    internal static bool CanToggle(Snapshot? state)
    {
        if (state is null) return false;
        var selected = state.SelectedAdapters.ToHashSet();
        return state.Adapters.Any(a => selected.Contains(a.Id) && CanActivate(a, state.ActiveAdapter));
    }

    private static bool CanActivate(AdapterInfo? adapter, Guid active) =>
        adapter is { CanPair: true, Connected: true, GuardRecoveryPending: false } &&
        adapter.Id != active && adapter.Guard != GuardMode.AllTraffic;

    internal static AdapterCard[] Cards(Snapshot? state)
    {
        if (state is null) return [];
        var adapters = state.Adapters.ToDictionary(a => a.Id);
        return state.SelectedAdapters.Select(id =>
        {
            var adapter = adapters.GetValueOrDefault(id);
            bool active = state.ActiveAdapter == id;
            string status;
            if (adapter?.GuardRecoveryPending == true) status = "Restoring adapter";
            else if (adapter?.Guard == GuardMode.AllTraffic) status = "All traffic blocked";
            else if (adapter is null || !adapter.CanPair) status = "Unavailable";
            else if (!adapter.Connected) status = "Disconnected";
            else if (adapter.Guard == GuardMode.InternetOnly && !active) status = "Internet blocked · LAN allowed";
            else status = adapter.HasInternet ? "Connected · Internet" : "Connected · No internet";
            if (active) status += " · Active";
            var badge = adapter is { UsingV4: true } or { UsingV6: true } ? "IN USE" : "";
            return new AdapterCard(id, adapter?.Name ?? id.ToString(), status, badge, CanActivate(adapter, state.ActiveAdapter));
        }).ToArray();
    }
}
