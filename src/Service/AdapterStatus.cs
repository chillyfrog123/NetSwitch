using System.Collections;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using NetSwitch.Shared;

namespace NetSwitch.Service;

internal static class AdapterStatus
{
    internal static AdapterInfo[] Read(Selection? selection, bool verifyPreference = false)
    {
        // WMI's networking providers expose the active policy store and Windows' passive NLM/NCSI status.
        object services = Marshal.BindToMoniker(@"winmgmts:\\.\root\StandardCimv2");
        try
        {
            var internet = new HashSet<int>();
            Query(services, "SELECT InterfaceIndex,IPv4Connectivity,IPv6Connectivity FROM MSFT_NetConnectionProfile", row =>
            {
                if ((int)row.IPv4Connectivity == 4 || (int)row.IPv6Connectivity == 4)
                    internet.Add((int)row.InterfaceIndex);
            });
            var interfaces = new Dictionary<(int Index, int Family), long>();
            Query(services, "SELECT InterfaceIndex,AddressFamily,InterfaceMetric FROM MSFT_NetIPInterface WHERE ConnectionState=1",
                row => interfaces[((int)row.InterfaceIndex, (int)row.AddressFamily)] = (long)row.InterfaceMetric);
            var routes = new List<(int Family, int Index, long Cost)>();
            Query(services, "SELECT InterfaceIndex,RouteMetric,DestinationPrefix,State FROM MSFT_NetRoute " +
                "WHERE DestinationPrefix='0.0.0.0/0' OR DestinationPrefix='::/0'", row =>
            {
                int family = (string)row.DestinationPrefix == "::/0" ? 23 : 2;
                int index = (int)row.InterfaceIndex;
                if ((int)row.State != 1 && interfaces.TryGetValue((index, family), out long cost))
                    routes.Add((family, index, cost + (long)row.RouteMetric));
            });
            var physical = new HashSet<int>();
            Query(services, "SELECT InterfaceIndex FROM MSFT_NetAdapter WHERE HardwareInterface=TRUE",
                row => physical.Add((int)row.InterfaceIndex));
            var result = new List<AdapterInfo>();
            var v4 = Best(2, routes, ResolveTie);
            var v6 = Best(23, routes, ResolveTie);
            var costs = new Dictionary<(Guid Id, int Family), long>();
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (!Guid.TryParse(adapter.Id, out var id) || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var properties = adapter.GetIPProperties();
                int ipv4 = adapter.Supports(NetworkInterfaceComponent.IPv4) ? properties.GetIPv4Properties()?.Index ?? -1 : -1;
                int ipv6 = adapter.Supports(NetworkInterfaceComponent.IPv6) ? properties.GetIPv6Properties()?.Index ?? -1 : -1;
                bool connected = adapter.OperationalStatus == OperationalStatus.Up;
                if (connected)
                {
                    foreach (var route in routes.Where(r => r.Index == (r.Family == 2 ? ipv4 : ipv6)))
                    {
                        var key = (id, route.Family);
                        costs[key] = Math.Min(costs.GetValueOrDefault(key, long.MaxValue), route.Cost);
                    }
                }
                bool permitted = connected && !(selection is { UsePhone: false } && selection.Phone == id);
                var ethernet = adapter.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Ethernet3Megabit
                    or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.GigabitEthernet;
                result.Add(new(id, adapter.Name, connected, permitted && ipv4 == v4, permitted && ipv6 == v6,
                    permitted && (internet.Contains(ipv4) || internet.Contains(ipv6)))
                    { CanPair = ethernet && (physical.Contains(ipv4) || physical.Contains(ipv6)) });
            }
            if (selection is not null)
            {
                AddMissing(selection.Ethernet, selection.EthernetName);
                AddMissing(selection.Phone, selection.PhoneName);
                if (verifyPreference)
                {
                    var selected = selection.UsePhone ? selection.Phone : selection.Ethernet;
                    var alternate = selection.UsePhone ? selection.Ethernet : selection.Phone;
                    var supported = costs.Where(item => item.Key.Id == selected).ToArray();
                    if (supported.Length == 0)
                        throw new IOException("The selected adapter has no active default route.");
                    if (supported.Any(item => costs.TryGetValue((alternate, item.Key.Family), out var other) && other <= item.Value))
                        throw new IOException("Windows did not prefer the selected adapter for every supported IP family.");
                }
            }
            return result.ToArray();

            void AddMissing(Guid id, string name)
            {
                if (result.All(item => item.Id != id))
                    result.Add(new(id, name, false, false, false, false) { CanPair = false });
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

    private static void Query(object service, string sql, Action<dynamic> read)
    {
        dynamic records = ((dynamic)service).ExecQuery(sql);
        try
        {
            foreach (dynamic row in (IEnumerable)records)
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

