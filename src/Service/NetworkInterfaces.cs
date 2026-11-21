using System.ComponentModel;
using System.Net;
using System.Runtime.InteropServices;

namespace NetSwitch.Service;

internal sealed record InterfaceSettings(bool Automatic, uint Metric, bool IgnoreDefault)
{
    internal bool SameMetric(InterfaceSettings other) => Automatic == other.Automatic && (Automatic || Metric == other.Metric);
    internal bool Agrees(InterfaceSettings other) => SameMetric(other) && IgnoreDefault == other.IgnoreDefault;
}

internal static unsafe class NetworkInterfaces
{
    internal const ushort IPv4 = 2, IPv6 = 23;
    private const uint NotFound = 1168, FileNotFound = 2, NotSupported = 50, InvalidParameter = 87;

    internal static ulong? Lookup(Guid adapter)
    {
        var result = ConvertInterfaceGuidToLuid(in adapter, out var luid);
        // Windows can return ERROR_INVALID_PARAMETER for a well-formed GUID
        // whose interface is no longer registered, as when USB is unplugged.
        if (result is NotFound or FileNotFound or InvalidParameter) return null;
        Check(result);
        return luid;
    }

    internal static InterfaceSettings? Read(Guid adapter, ushort family)
    {
        var row = Find(adapter, family);
        return row.HasValue ? Settings(row.Value) : null;
    }

    internal sealed record Route(IPNetwork Destination, bool OnLink);

    internal static List<Route> Routes(ulong luid)
    {
        Check(GetIpForwardTable2(0, out var table));
        try
        {
            var routes = new List<Route>();
            for (int i = 0; i < table->Count; i++)
            {
                var row = (&table->First)[i];
                if (row.Luid != luid || row.ValidLifetime == 0 || row.Destination.Length == 0) continue;
                var nextHop = row.NextHop.Address();
                routes.Add(new(new IPNetwork(row.Destination.Prefix.Address(), row.Destination.Length),
                    nextHop.Equals(IPAddress.Any) || nextHop.Equals(IPAddress.IPv6Any)));
            }
            return routes;
        }
        finally { FreeMibTable(table); }
    }

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct AddressPrefix
    {
        [FieldOffset(0)] internal SocketAddress Prefix;
        [FieldOffset(28)] internal byte Length;
    }

    // SOCKADDR_INET, MIB_IPFORWARD_ROW2 and MIB_IPFORWARD_TABLE2 from netioapi.h.
    [StructLayout(LayoutKind.Explicit, Size = 28)]
    private struct SocketAddress
    {
        [FieldOffset(0)] internal ushort Family;
        [FieldOffset(4)] private fixed byte v4[4];
        [FieldOffset(8)] private fixed byte v6[16];

        internal IPAddress Address()
        {
            if (Family == IPv4) { fixed (byte* bytes = v4) return new IPAddress(new ReadOnlySpan<byte>(bytes, 4)); }
            if (Family == IPv6) { fixed (byte* bytes = v6) return new IPAddress(new ReadOnlySpan<byte>(bytes, 16)); }
            throw new InvalidDataException("Windows returned an unexpected route address family.");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RouteRow
    {
        internal ulong Luid;
        internal uint Index;
        internal AddressPrefix Destination;
        internal SocketAddress NextHop;
        internal byte SitePrefixLength;
        internal uint ValidLifetime, PreferredLifetime, Metric, Protocol;
        internal byte Loopback, Autoconfigure, Publish, Immortal;
        internal uint Age, Origin;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RouteTable { internal uint Count; internal RouteRow First; }

    internal static void Write(Guid adapter, ushort family, InterfaceSettings target)
    {
        var row = Find(adapter, family) ?? throw new IOException("The network adapter disconnected during the switch.");
        if (Settings(row).Agrees(target)) return;
        row.Automatic = (byte)(target.Automatic ? 1 : 0);
        row.Metric = target.Metric;
        row.DisableDefaultRoutes = (byte)(target.IgnoreDefault ? 1 : 0);
        // SetIpInterfaceEntry requires SitePrefixLength zero for IPv4.
        if (family == IPv4) row.SitePrefixLength = 0;
        Check(SetIpInterfaceEntry(ref row));
        if (Read(adapter, family)?.Agrees(target) != true)
            throw new IOException("Windows did not confirm the requested interface settings.");
    }

    private static InterfaceSettings Settings(Row row) => new(row.Automatic != 0, row.Metric, row.DisableDefaultRoutes != 0);

    private static Row? Find(Guid adapter, ushort family)
    {
        var luid = Lookup(adapter);
        if (luid is null) return null;
        var row = new Row { Luid = luid.Value, Family = family };
        var result = GetIpInterfaceEntry(ref row);
        if (result is NotFound or FileNotFound or NotSupported) return null;
        Check(result);
        return row;
    }

    private static void Check(uint code)
    {
        if (code != 0) throw new Win32Exception(unchecked((int)code));
    }

    // MIB_IPINTERFACE_ROW from netioapi.h. BOOLEAN fields occupy individual bytes.
    [StructLayout(LayoutKind.Sequential)]
    private struct Row
    {
        internal ushort Family;
        internal ulong Luid;
        internal uint Index, MaxReassemblySize;
        internal ulong Identifier;
        internal uint MinRa, MaxRa;
        internal byte Advertising, Forwarding, WeakSend, WeakReceive, Automatic, Nud, Managed, Stateful, AdvertiseDefault;
        internal int RouterDiscovery;
        internal uint DadTransmits, BaseReachableTime, RetransmitTime, PathMtuTimeout;
        internal int LinkLocalBehavior;
        internal uint LinkLocalTimeout;
        internal fixed uint Zones[16];
        internal uint SitePrefixLength, Metric, Mtu;
        internal byte Connected, Wake, NeighborDiscovery, SupportsRouterDiscovery;
        internal uint ReachableTime;
        internal byte TransmitOffload, ReceiveOffload, DisableDefaultRoutes;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint ConvertInterfaceGuidToLuid(in Guid guid, out ulong luid);
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetIpInterfaceEntry(ref Row row);
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint SetIpInterfaceEntry(ref Row row);
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetIpForwardTable2(ushort family, out RouteTable* table);
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern void FreeMibTable(void* table);
}
