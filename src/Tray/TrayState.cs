using NetSwitch.Shared;

namespace NetSwitch.Tray;

internal sealed record AdapterCard(string Role, string Name, string State, string Badge);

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

    internal static AdapterCard[] Cards(Snapshot? state)
    {
        return [Card(state, false), Card(state, true)];
    }

    private static AdapterCard Card(Snapshot? state, bool phone)
    {
        var role = phone ? "USB tethering" : "Ethernet";
        var id = phone ? state?.Phone : state?.Ethernet;
        var adapter = state?.Adapters.FirstOrDefault(a => a.Id == id);
        var selected = id.HasValue && id.Value != Guid.Empty && state?.UsePhone == phone;
        string status;
        if (state is null || (state.Error != null && state.Adapters.Length == 0)) status = "Status unavailable";
        else if (id == Guid.Empty) status = "Pair an adapter in settings";
        else if (adapter?.Connected != true) status = "Disconnected";
        else status = adapter.HasInternet ? "Connected  Internet" : "Connected  No internet";
        if (selected) status += "  Selected";
        var badge = adapter is { UsingV4: true } or { UsingV6: true } ? "? USING" : "";
        return new(role, adapter?.Name ?? (id == Guid.Empty ? "Unpaired" : "Unavailable"), status, badge);
    }
}
