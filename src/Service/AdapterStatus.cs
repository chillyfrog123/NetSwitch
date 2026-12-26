using System.Collections;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using NetSwitch.Shared;

namespace NetSwitch.Service;

internal static class AdapterStatus
{
    internal static bool IsCandidate(NetworkInterfaceType type, bool hidden, bool ipv4, bool ipv6) =>
        !hidden && type != NetworkInterfaceType.Loopback && (ipv4 || ipv6);

    internal static AdapterInfo[] Read(Selection? selection, bool verifyPreference = false)
    {
        // WMI's networking providers expose the active policy store and Windows' passive NLM/NCSI status.
        object services = Marshal.BindToMoniker(@"winmgmts:\\.\root\StandardCimv2");
        try
        {
            var internet = new HashSet<int>();
            Query(services, "SELECT InterfaceIndex,IPv4Connectivity,IPv6Connectivity FROM MSFT_NetConnectionProfile", row =>
            {
                if (Convert.ToUInt32(Property(row, "IPv4Connectivity")) == 4 ||
                    Convert.ToUInt32(Property(row, "IPv6Connectivity")) == 4)
                    internet.Add(Convert.ToInt32(Property(row, "InterfaceIndex")));
            });
            var interfaces = new Dictionary<(int Index, int Family), long>();
            Query(services, "SELECT InterfaceIndex,AddressFamily,InterfaceMetric FROM MSFT_NetIPInterface WHERE ConnectionState=1",
                row => interfaces[(Convert.ToInt32(Property(row, "InterfaceIndex")), Convert.ToInt32(Property(row, "AddressFamily")))]
                    = Convert.ToInt64(Property(row, "InterfaceMetric")));
            var routes = new List<(int Family, int Index, long Cost)>();
            Query(services, "SELECT InterfaceIndex,RouteMetric,DestinationPrefix,State FROM MSFT_NetRoute " +
                "WHERE DestinationPrefix='0.0.0.0/0' OR DestinationPrefix='::/0'", row =>
            {
                int family = (string?)Property(row, "DestinationPrefix") == "::/0" ? 23 : 2;
                int index = Convert.ToInt32(Property(row, "InterfaceIndex"));
                if (Convert.ToInt32(Property(row, "State")) != 1 && interfaces.TryGetValue((index, family), out long cost))
                    routes.Add((family, index, cost + Convert.ToInt64(Property(row, "RouteMetric"))));
            });
            var hidden = new HashSet<Guid>();
            var metadata = new Dictionary<Guid, (string Name, bool Physical)>();
            Query(services, "SELECT InterfaceGuid,Name,InterfaceDescription,HardwareInterface,Hidden FROM MSFT_NetAdapter",
                row =>
                {
                    if (!Guid.TryParse((string?)Property(row, "InterfaceGuid"), out Guid id)) return;
                    if (Property(row, "Hidden") is true)
                    {
                        hidden.Add(id);
                        return;
                    }
                    string? name = (string?)Property(row, "Name");
                    metadata[id] = (name ?? (string?)Property(row, "InterfaceDescription") ?? id.ToString(),
                        Property(row, "HardwareInterface") is true);
                });
            var result = new List<AdapterInfo>();
            var v4 = Best(2, routes, ResolveTie);
            var v6 = Best(23, routes, ResolveTie);
            var indexById = new Dictionary<Guid, (int V4, int V6)>();
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (!Guid.TryParse(adapter.Id, out var id) || !IsCandidate(adapter.NetworkInterfaceType,
                    hidden.Contains(id), adapter.Supports(NetworkInterfaceComponent.IPv4),
                    adapter.Supports(NetworkInterfaceComponent.IPv6))) continue;
                var properties = adapter.GetIPProperties();
                int ipv4 = adapter.Supports(NetworkInterfaceComponent.IPv4) ? properties.GetIPv4Properties()?.Index ?? -1 : -1;
                int ipv6 = adapter.Supports(NetworkInterfaceComponent.IPv6) ? properties.GetIPv6Properties()?.Index ?? -1 : -1;
                indexById[id] = (ipv4, ipv6);
                bool connected = adapter.OperationalStatus == OperationalStatus.Up;
                var guard = selection?.Guards.GetValueOrDefault(id) ?? GuardMode.Off;
                bool guarded = guard == GuardMode.AllTraffic || (guard == GuardMode.InternetOnly && selection?.Active != id);
                bool permitted = connected && !guarded;
                result.Add(new(id, adapter.Name, connected && guard != GuardMode.AllTraffic, permitted && ipv4 == v4,
                    permitted && ipv6 == v6, permitted && (internet.Contains(ipv4) || internet.Contains(ipv6)))
                    { IsPhysical = metadata.GetValueOrDefault(id).Physical, Guard = guard });
            }
            // An administratively disabled adapter can disappear from IP Helper but remains in the adapter provider.
            foreach (var (id, info) in metadata)
                if (result.All(adapter => adapter.Id != id))
                    AddMissing(id, info.Name, true, info.Physical);
            if (selection is not null)
            {
                AddMissing(selection.Ethernet, selection.EthernetName);
                AddMissing(selection.Phone, selection.PhoneName);
                foreach (var id in selection.Guards.Keys)
                    AddMissing(id, id.ToString());
                if (verifyPreference)
                {
                    if (!indexById.TryGetValue(selection.Active, out var selected))
                        throw new IOException("The selected adapter is not connected.");
                    bool hasV4 = routes.Any(r => r.Family == 2 && r.Index == selected.V4);
                    bool hasV6 = routes.Any(r => r.Family == 23 && r.Index == selected.V6);
                    if (!hasV4 && !hasV6) throw new IOException("The selected adapter has no active default route.");
                    if ((hasV4 && selected.V4 != v4) || (hasV6 && selected.V6 != v6))
                        throw new IOException("Windows did not prefer the selected adapter for every supported IP family.");
                }
            }
            return result.ToArray();

            void AddMissing(Guid id, string name, bool known = false, bool physical = false)
            {
                if (id != Guid.Empty && result.All(item => item.Id != id))
                    result.Add(new(id, name, false, false, false, false)
                    {
                        CanPair = known,
                        IsPhysical = physical,
                        Guard = selection?.Guards.GetValueOrDefault(id) ?? GuardMode.Off
                    });
            }
        }
        finally { Marshal.ReleaseComObject(services); }
    }

    internal static int Best(int family, IEnumerable<(int Family, int Index, long Cost)> routes, Func<int, int> resolveTie)
    {
        var ordered = routes.Where(route => route.Family == family)
            .GroupBy(route => route.Index).Select(group => (Index: group.Key, Cost: group.Min(route => route.Cost)))
            .OrderBy(route => route.Cost).ToArray();
        if (ordered.Length == 0) return 0;
        if (ordered.Length == 1 || ordered[0].Cost < ordered[1].Cost) return ordered[0].Index;
        int best = resolveTie(family);
        return ordered.Any(route => route.Cost == ordered[0].Cost && route.Index == best) ? best : 0;
    }

    private static int ResolveTie(int family)
    {
        // IP Helper looks up a route to a representative address without sending traffic.
        byte[] address = new byte[28];
        address[0] = (byte)family;
        var remote = System.Net.IPAddress.Parse(family == 2 ? "1.1.1.1" : "2606:4700:4700::1111");
        remote.GetAddressBytes().CopyTo(address, family == 2 ? 4 : 8);
        return GetBestInterfaceEx(address, out int best) == 0 ? best : 0;
    }

    // SWbemObject's direct dynamic property dispatch can return E_FAIL on valid rows.
    // Read the named property via the documented SWbemPropertySet instead.
    private static object? Property(object row, string name)
    {
        object properties = ((dynamic)row).Properties_;
        try
        {
            object property = ((dynamic)properties).Item(name, 0);
            try { return ((dynamic)property).Value; }
            finally { Marshal.ReleaseComObject(property); }
        }
        finally { Marshal.ReleaseComObject(properties); }
    }

    private static void Query(object service, string sql, Action<object> read)
    {
        dynamic records = ((dynamic)service).ExecQuery(sql);
        try
        {
            foreach (object row in (IEnumerable)records)
            {
                try { read(row); }
                finally { Marshal.ReleaseComObject(row); }
            }
        }
        finally { Marshal.ReleaseComObject(records); }
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetBestInterfaceEx(byte[] address, out int index);
}

