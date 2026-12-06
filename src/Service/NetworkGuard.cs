using System.Buffers.Binary;
using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace NetSwitch.Service;

// The packet filter remains in the Base Filtering Engine while the service is down.
// Boot filters cover the interval before BFE replaces boot policy with persistent policy.
internal sealed unsafe class NetworkGuard : IDisposable
{
    private static readonly Guid Sublayer = new("b00186be-4a64-48e7-83b2-b3808f317603");
    private static readonly Guid LocalInterface = new("4cd62a49-59c3-4969-b7f3-bda5d32890a4");
    private static readonly Guid ForwardInterface = new("1076b8a5-6323-4c5e-9810-e8d3fc9e6136");
    private static readonly Guid LocalAddress = new("d9ee00de-c1ef-4617-bfe3-ffd8f5a08957");
    private static readonly Guid RemoteAddress = new("b235ae9a-1d64-49b8-a44c-5ff3d9095045");
    private static readonly Guid[] Layers = [
        new("1e5c9fae-8a84-4135-a331-950b54229ecd"), new("a3b3ab6b-3564-488c-9117-f34e82142763"),
        new("a82acc24-4ee1-4ee1-b465-fd1d25cb10a4"), new("7b964818-19c7-493a-b71f-832c3684d28c")
    ];
    private const uint Persistent = 1, Boot = 2, Block = 0x1001, Permit = 0x1002;
    private const uint FilterMissing = 0x80320003, SublayerMissing = 0x80320007, AlreadyExists = 0x80320009;
    private nint permits;
    private readonly Dictionary<ulong, string> permitSignatures = [];
    private readonly Dictionary<ulong, List<Guid>> permitKeys = [];

    // Native objects with these keys are owned exclusively by NetSwitch.
    private static Guid Key(int layer, uint flags) => new(0x61766874, 0x536f, 0x4d17, 0xb8, 0x19, 0xe7, 0xfe, 0x00, 0x66, (byte)layer, (byte)flags);

    private static Guid AdapterKey(Guid adapter, int layer, uint flags)
    {
        Span<byte> data = stackalloc byte[34];
        Sublayer.TryWriteBytes(data[..16]);
        adapter.TryWriteBytes(data[16..32]);
        data[32] = (byte)layer;
        data[33] = (byte)flags;
        return new Guid(SHA256.HashData(data).AsSpan(0, 16));
    }

    // Add replacements and remove obsolete rules inside one BFE transaction. All keys
    // are derived from adapter GUIDs recorded in the undo journal before reaching here.
    internal void SetBlocks(Dictionary<Guid, ulong> targets, IEnumerable<Guid> tracked, bool retireLegacy = true)
    {
        Session session = new() { TransactionTimeout = 8000 };
        Check(FwpmEngineOpen0(null, 10, 0, &session, out var engine));
        try
        {
            Transaction(engine, () =>
            {
                if (targets.Count != 0) EnsureSublayer(engine);
                foreach (Guid adapter in tracked.Union(targets.Keys))
                {
                    ulong? luid = targets.TryGetValue(adapter, out var value) ? value : null;
                    for (int layer = 0; layer < Layers.Length; layer++)
                        foreach (var flag in new[] { Persistent, Boot })
                            SetFilter(engine, AdapterKey(adapter, layer, flag), layer, flag, luid);
                }
                if (retireLegacy)
                    for (int layer = 0; layer < Layers.Length; layer++)
                        foreach (var flag in new[] { Persistent, Boot })
                            SetFilter(engine, Key(layer, flag), layer, flag, null);
            });
        }
        finally { FwpmEngineClose0(engine); }
    }

    private static void SetFilter(nint engine, Guid key, int layer, uint flags, ulong? target)
    {
        var result = FwpmFilterGetByKey0(engine, in key, out var existing);
        if (result == 0)
        {
            try
            {
                var current = (Filter*)existing;
                if (current->Sublayer != Sublayer) throw new IOException("A NetSwitch filter key is already in use.");
                if (target.HasValue && current->Layer == Layers[layer] && current->Action.Type == Block &&
                    (current->Flags & (Persistent | Boot | 0x20)) == flags && current->Count == 1 &&
                    current->Conditions->Key == InterfaceField(layer) && current->Conditions->Match == 0 &&
                    current->Conditions->Value.Type == 4 && *(ulong*)current->Conditions->Value.Data == target.Value) return;
            }
            finally { FwpmFreeMemory0(ref existing); }
            Check(FwpmFilterDeleteByKey0(engine, in key));
        }
        else if (result != FilterMissing) Check(result);

        if (target is ulong value)
        {
            var condition = InterfaceCondition(layer, &value);
            Add(engine, key, layer, flags, Block, 0, &condition, 1);
        }
    }

    private static Guid InterfaceField(int layer) => layer < 2 ? LocalInterface : ForwardInterface;
    private static Condition InterfaceCondition(int layer, ulong* luid) =>
        new() { Key = InterfaceField(layer), Value = new Value { Type = 4, Data = (nint)luid } };

    private static void EnsureSublayer(nint engine)
    {
        fixed (char* name = "NetSwitch adapter protection")
        {
            SubLayer definition = new() { Key = Sublayer, Display = new Display { Name = name }, Flags = Persistent, Weight = 0x8000 };
            var result = FwpmSubLayerAdd0(engine, &definition, 0);
            if (result != AlreadyExists) Check(result);
        }
    }

    // These soft permits exist only while this process holds the dynamic session.
    // WFP still evaluates firewall, IPsec and other providers' sublayers.
    internal void AllowLocal(Dictionary<Guid, ulong> adapters)
    {
        if (adapters.Count == 0) { ClosePermits(); return; }
        var locals = new Dictionary<ulong, (IPAddress Source, IPNetwork Network)[]>();
        var signatures = new Dictionary<ulong, string>();
        try
        {
            var nics = NetworkInterface.GetAllNetworkInterfaces();
            foreach (var (adapter, luid) in adapters)
            {
                var nic = nics.FirstOrDefault(n => Guid.TryParse(n.Id, out var id) && id == adapter);
                var addresses = nic?.GetIPProperties().UnicastAddresses
                    .Where(a => a.DuplicateAddressDetectionState is DuplicateAddressDetectionState.Preferred or DuplicateAddressDetectionState.Deprecated)
                    .Select(a => a.Address).ToArray() ?? [];
                var local = LocalNetworks(addresses, NetworkInterfaces.Routes(luid));
                locals.Add(luid, local);
                signatures.Add(luid, adapter.ToString() + ":" + string.Join(",", local));
            }
        }
        catch { ClosePermits(); throw; }
        if (permits == 0)
        {
            Session session = new() { Flags = 1, TransactionTimeout = 8000 };
            Check(FwpmEngineOpen0(null, 10, 0, &session, out permits));
        }

        var stale = permitSignatures.Where(pair => signatures.GetValueOrDefault(pair.Key) != pair.Value)
            .Select(pair => pair.Key).ToArray();
        var changed = signatures.Where(pair => permitSignatures.GetValueOrDefault(pair.Key) != pair.Value)
            .Select(pair => pair.Key).ToArray();
        if (stale.Length == 0 && changed.Length == 0) return;
        var added = new Dictionary<ulong, List<Guid>>();
        try
        {
            Transaction(permits, () =>
            {
                foreach (var luid in stale)
                    foreach (var key in permitKeys[luid])
                    {
                        var result = FwpmFilterDeleteByKey0(permits, in key);
                        if (result != FilterMissing) Check(result);
                    }
                foreach (var luid in changed)
                {
                    var keys = new List<Guid>();
                    // Link-scoped control traffic for DHCP and IPv6 neighbor discovery.
                    foreach (var (ip, prefix) in new[] { ("255.255.255.255", 32), ("224.0.0.0", 24), ("169.254.0.0", 16), ("ff02::", 16), ("fe80::", 10) })
                        keys.Add(LocalPermit(luid, null, IPAddress.Parse(ip), prefix));
                    foreach (var (address, network) in locals[luid])
                        keys.Add(LocalPermit(luid, address, network.BaseAddress, network.PrefixLength));
                    added.Add(luid, keys);
                }
            });
            foreach (var luid in stale)
            {
                permitSignatures.Remove(luid);
                permitKeys.Remove(luid);
            }
            foreach (var (luid, keys) in added)
            {
                permitSignatures[luid] = signatures[luid];
                permitKeys[luid] = keys;
            }
        }
        catch { ClosePermits(); throw; }
    }

    internal static (IPAddress Source, IPNetwork Network)[] LocalNetworks(
        IPAddress[] sources, List<NetworkInterfaces.Route> routes)
    {
        // An IPv6 address can be assigned from a prefix that the router does not
        // advertise as on-link. A more specific gateway route can also override a LAN.
        var throughGateway = routes.Where(r => !r.OnLink).Select(r => r.Destination).ToArray();
        return (from route in routes
                where route.OnLink && route.Destination.PrefixLength > 0 &&
                    !throughGateway.Any(other => other.PrefixLength >= route.Destination.PrefixLength &&
                        route.Destination.Contains(other.BaseAddress))
                from address in sources
                where route.Destination.Contains(address)
                select (address, route.Destination))
            .Distinct().OrderBy(pair => pair.address.ToString(), StringComparer.Ordinal)
            .ThenBy(pair => pair.Destination.ToString(), StringComparer.Ordinal).ToArray();
    }

    private Guid LocalPermit(ulong luid, IPAddress? source, IPAddress destination, int prefix)
    {
        var ipv4 = destination.AddressFamily == AddressFamily.InterNetwork;
        int layer = ipv4 ? 0 : 1;
        Condition* rules = stackalloc Condition[3];
        byte* masks = stackalloc byte[40];
        rules[0] = InterfaceCondition(layer, &luid);
        rules[1] = PrefixCondition(RemoteAddress, destination, prefix, masks);
        if (source != null) rules[2] = PrefixCondition(LocalAddress, source, ipv4 ? 32 : 128, masks + 20);
        var key = Guid.NewGuid();
        Add(permits, key, layer, 0, Permit, 15, rules, source == null ? 2u : 3u);
        return key;
    }

    private static Condition PrefixCondition(Guid field, IPAddress address, int prefix, byte* mask)
    {
        var bytes = address.GetAddressBytes();
        if (bytes.Length == 4)
        {
            uint bits = uint.MaxValue << (32 - prefix);
            ((uint*)mask)[0] = BinaryPrimitives.ReadUInt32BigEndian(bytes) & bits;
            ((uint*)mask)[1] = bits;
        }
        else
        {
            for (int i = 0; i < 16; i++)
                mask[i] = (byte)(bytes[i] & (0xff00 >> Math.Clamp(prefix - i * 8, 0, 8)));
            mask[16] = (byte)prefix;
        }
        return new Condition { Key = field, Value = new Value { Type = bytes.Length == 4 ? 0x100u : 0x101u, Data = (nint)mask } };
    }

    private static void Add(nint engine, Guid key, int layer, uint flags, uint action, byte weight, Condition* conditions, uint count)
    {
        fixed (char* name = "NetSwitch adapter policy")
        {
            Filter filter = new() { Key = key, Display = new Display { Name = name }, Layer = Layers[layer], Sublayer = Sublayer,
                Flags = flags, Action = new ActionType { Type = action }, Weight = new Value { Type = 1, Data = weight },
                Count = count, Conditions = conditions };
            Check(FwpmFilterAdd0(engine, &filter, 0, out _));
        }
    }

    internal void ClosePermits()
    {
        if (permits != 0) Check(FwpmEngineClose0(permits));
        permits = 0;
        permitSignatures.Clear();
        permitKeys.Clear();
    }

    internal void Remove(IEnumerable<Guid> tracked)
    {
        ClosePermits();
        SetBlocks([], tracked);
        Session session = new() { TransactionTimeout = 8000 };
        Check(FwpmEngineOpen0(null, 10, 0, &session, out var engine));
        try
        {
            var key = Sublayer;
            var result = FwpmSubLayerDeleteByKey0(engine, in key);
            if (result == 0x8032000A) // FWP_E_IN_USE: a filter still references the sublayer.
            {
                Transaction(engine, () =>
                {
                    foreach (var filter in OwnedFilters(engine))
                    {
                        var deleted = FwpmFilterDeleteByKey0(engine, in filter);
                        if (deleted != FilterMissing) Check(deleted);
                    }
                });
                result = FwpmSubLayerDeleteByKey0(engine, in key);
            }
            if (result != SublayerMissing) Check(result);
        }
        finally { FwpmEngineClose0(engine); }
    }

    // The local journal can miss stale filters from earlier installs. Restrict
    // recovery to this app's sublayer, policy name, layer set and action types.
    internal static int OwnedFilterCount()
    {
        Session session = new() { TransactionTimeout = 8000 };
        Check(FwpmEngineOpen0(null, 10, 0, &session, out var engine));
        try { return OwnedFilters(engine).Count; }
        finally { FwpmEngineClose0(engine); }
    }

    private static HashSet<Guid> OwnedFilters(nint engine)
    {
        var owned = new HashSet<Guid>();
        foreach (var layer in Layers)
        {
            FilterEnum template = new() { Layer = layer, Flags = 0x18, ActionMask = uint.MaxValue };
            Check(FwpmFilterCreateEnumHandle0(engine, &template, out var enumeration));
            try
            {
                while (true)
                {
                    Check(FwpmFilterEnum0(engine, enumeration, 128, out var entries, out var count));
                    try
                    {
                        for (var i = 0; i < count; i++)
                        {
                            var filter = ((Filter**)entries)[i];
                            if (filter->Sublayer == Sublayer && filter->Provider == 0 &&
                                filter->Action.Type is Block or Permit && filter->Display.Name != null &&
                                new string(filter->Display.Name) == "NetSwitch adapter policy")
                                owned.Add(filter->Key);
                        }
                    }
                    finally { if (entries != 0) FwpmFreeMemory0(ref entries); }
                    if (count < 128) break;
                }
            }
            finally { Check(FwpmFilterDestroyEnumHandle0(engine, enumeration)); }
        }
        return owned;
    }

    public void Dispose() => ClosePermits();

    private static void Transaction(nint engine, Action change)
    {
        Check(FwpmTransactionBegin0(engine, 0));
        try { change(); Check(FwpmTransactionCommit0(engine)); }
        catch { FwpmTransactionAbort0(engine); throw; }
    }

    private static void Check(uint error)
    {
        if (error != 0) throw new Win32Exception(unchecked((int)error), $"Windows Filtering Platform error 0x{error:X8}.");
    }

    [StructLayout(LayoutKind.Sequential)] private struct Display { internal char* Name, Description; }
    [StructLayout(LayoutKind.Sequential)] private struct Blob { internal uint Size; internal nint Data; }
    [StructLayout(LayoutKind.Sequential)] private struct Value { internal uint Type; internal nint Data; }
    [StructLayout(LayoutKind.Sequential)] private struct ActionType { internal uint Type; internal Guid Key; }
    [StructLayout(LayoutKind.Sequential)] private struct Condition { internal Guid Key; internal uint Match; internal Value Value; }
    [StructLayout(LayoutKind.Sequential)] private struct SubLayer
    {
        internal Guid Key; internal Display Display; internal uint Flags; internal nint Provider; internal Blob Data; internal ushort Weight;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Session
    {
        internal Guid Key; internal Display Display; internal uint Flags, TransactionTimeout, Process; internal nint Sid, User; internal int Kernel;
    }
    [StructLayout(LayoutKind.Explicit, Size = 16)] private struct Context { [FieldOffset(0)] internal ulong Raw; }
    [StructLayout(LayoutKind.Sequential)] private struct Filter
    {
        internal Guid Key; internal Display Display; internal uint Flags; internal nint Provider; internal Blob Data;
        internal Guid Layer, Sublayer; internal Value Weight; internal uint Count; internal Condition* Conditions;
        internal ActionType Action; internal Context Context; internal nint Reserved; internal ulong Id; internal Value EffectiveWeight;
    }

    [StructLayout(LayoutKind.Sequential)] private struct FilterEnum
    {
        internal nint Provider; internal Guid Layer; internal uint Type, Flags;
        internal nint ProviderContext; internal uint Count; internal nint Conditions;
        internal uint ActionMask; internal nint Callout;
    }

    [DllImport("fwpuclnt.dll")] private static extern uint FwpmFilterCreateEnumHandle0(nint engine, FilterEnum* template, out nint enumeration);
    [DllImport("fwpuclnt.dll")] private static extern uint FwpmFilterEnum0(nint engine, nint enumeration, uint requested, out nint entries, out uint count);
    [DllImport("fwpuclnt.dll")] private static extern uint FwpmFilterDestroyEnumHandle0(nint engine, nint enumeration);
    [DllImport("fwpuclnt.dll")] private static extern uint FwpmEngineOpen0(char* server, uint auth, nint identity, Session* session, out nint engine);
    [DllImport("fwpuclnt.dll")] private static extern uint FwpmEngineClose0(nint engine);
    [DllImport("fwpuclnt.dll")] private static extern uint FwpmFilterAdd0(nint engine, Filter* filter, nint security, out ulong id);
    [DllImport("fwpuclnt.dll")] private static extern uint FwpmFilterGetByKey0(nint engine, in Guid key, out nint filter);
    [DllImport("fwpuclnt.dll")] private static extern uint FwpmFilterDeleteByKey0(nint engine, in Guid key);
    [DllImport("fwpuclnt.dll")] private static extern uint FwpmSubLayerAdd0(nint engine, SubLayer* layer, nint security);
    [DllImport("fwpuclnt.dll")] private static extern uint FwpmSubLayerDeleteByKey0(nint engine, in Guid key);
    [DllImport("fwpuclnt.dll")] private static extern void FwpmFreeMemory0(ref nint value);
    [DllImport("fwpuclnt.dll")] private static extern uint FwpmTransactionBegin0(nint engine, uint flags);
    [DllImport("fwpuclnt.dll")] private static extern uint FwpmTransactionCommit0(nint engine);
    [DllImport("fwpuclnt.dll")] private static extern uint FwpmTransactionAbort0(nint engine);
}
