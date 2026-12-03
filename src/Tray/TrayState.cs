using NetSwitch.Shared;

namespace NetSwitch.Tray;

internal sealed record AdapterCard(string Role, string Name, string State, string Badge);
internal enum AdapterFilter { Physical, Virtual, All }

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

    internal static AdapterInfo[] Filter(Snapshot? state, AdapterFilter filter) =>
        (state?.Adapters ?? []).Where(a => (a.CanPair || a.Guard != GuardMode.Off) &&
            (filter == AdapterFilter.All || a.IsPhysical == (filter == AdapterFilter.Physical)))
        .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(a => a.Id).ToArray();

    internal static Guid Selected(Snapshot? state) =>
        state is null ? Guid.Empty : state.UsePhone ? state.Phone : state.Ethernet;

    internal static bool CanToggle(Snapshot? state)
    {
        var id = state is null ? Guid.Empty : state.UsePhone ? state.Ethernet : state.Phone;
        return id != Guid.Empty && Available(state, id);
    }

    internal static bool CanPair(Snapshot? state, Guid primary, Guid alternate) =>
        primary != alternate && Available(state, primary) &&
        state?.Adapters.Any(a => a.Id == alternate && a.CanPair) == true;

    private static bool Available(Snapshot? state, Guid id) =>
        state?.Adapters.Any(a => a.Id == id && a.CanPair && a.Connected && a.Guard != GuardMode.AllTraffic) == true;

    internal static AdapterCard[] Cards(Snapshot? state) => [Card(state, false), Card(state, true)];

    private static AdapterCard Card(Snapshot? state, bool alternate)
    {
        var role = alternate ? "Adapter 2" : "Adapter 1";
        var id = alternate ? state?.Phone : state?.Ethernet;
        var adapter = state?.Adapters.FirstOrDefault(a => a.Id == id);
        var selected = id.HasValue && id.Value != Guid.Empty && Selected(state) == id;
        string status;
        if (state is null || (state.Error != null && state.Adapters.Length == 0)) status = "Status unavailable";
        else if (id == Guid.Empty) status = "Choose an adapter in settings";
        else if (adapter?.Guard == GuardMode.AllTraffic) status = "All traffic blocked";
        else if (adapter?.Connected != true) status = "Disconnected";
        else if (adapter.Guard == GuardMode.InternetOnly && !selected) status = "Internet blocked · LAN allowed";
        else status = adapter.HasInternet ? "Connected · Internet" : "Connected · No internet";
        if (selected) status += " · Selected";
        var badge = adapter is { UsingV4: true } or { UsingV6: true } ? "IN USE" : "";
        return new(role, adapter?.Name ?? (id == Guid.Empty ? "Not selected" : "Unavailable"), status, badge);
    }
}
