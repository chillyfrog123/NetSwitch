using System.Text.Json;
using NetSwitch.Core;

namespace NetSwitch.Networking;

/// <summary>Deterministic, process-local demonstration network. Never calls native networking APIs.</summary>
public sealed class SimulatedNetworkBackend : INetworkBackend
{
    public static readonly Guid EthernetId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    public static readonly Guid WifiId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private readonly object _sync = new();
    private readonly Dictionary<Guid, NativeAdapterState> _states;
    private readonly Dictionary<IpFamily, Guid> _preferred = new() { [IpFamily.IPv4] = EthernetId, [IpFamily.IPv6] = EthernetId };

    public SimulatedNetworkBackend()
    {
        _states = new[] { Initial(EthernetId, 10), Initial(WifiId, 20) }.ToDictionary(s => s.AdapterId);
    }
    public Guid GetPreferredAdapter(IpFamily family) { lock (_sync) return _preferred[family]; }
    public Task<IReadOnlyList<AdapterInfo>> DiscoverAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            return Task.FromResult<IReadOnlyList<AdapterInfo>>(_states.Values.OrderBy(s => s.AdapterId).Select((s, i) => new AdapterInfo(
                s.AdapterId, i == 0 ? "Simulated Ethernet" : "Simulated Wi-Fi", "NetSwitch isolated simulation", true,
                s.Families.SelectMany(f => f.Addresses.Select(a => a.Address)).ToArray(),
                s.Families.SelectMany(f => f.DefaultRoutes.Select(r => r.NextHop)).ToArray(),
                1_000_000 + i * 100_000, 250_000 + i * 50_000, 101 + i, 101 + i)).ToArray());
        }
    }
    public Task<IReadOnlyList<AdapterSnapshot>> CaptureAsync(IReadOnlyCollection<Guid> adapterIds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync) return Task.FromResult<IReadOnlyList<AdapterSnapshot>>(adapterIds.Select(id => new AdapterSnapshot(id,
            JsonSerializer.Serialize(GetState(id), WindowsNetworkBackend.JsonOptions))).ToArray());
    }
    public Task ApplyConfigurationAsync(AdapterConfiguration configuration, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        WindowsNetworkBackend.ValidateConfiguration(configuration.IPv4, IpFamily.IPv4);
        WindowsNetworkBackend.ValidateConfiguration(configuration.IPv6, IpFamily.IPv6);
        lock (_sync)
        {
            var state = GetState(configuration.AdapterId);
            _states[configuration.AdapterId] = state with { Families = state.Families.Select(f =>
                Apply(f, f.Family == "IPv4" ? configuration.IPv4 : configuration.IPv6, configuration.AdapterId)).ToArray() };
        }
        return Task.CompletedTask;
    }
    public Task SetPreferredRoutesAsync(IpFamily family, Guid preferredAdapterId, IReadOnlyCollection<Guid> managedAdapterIds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!managedAdapterIds.Contains(preferredAdapterId)) throw new ArgumentException("Preferred adapter must be managed.");
        lock (_sync)
        {
            foreach (var id in managedAdapterIds) _ = GetState(id);
            foreach (var id in managedAdapterIds)
            {
                var preferred = id == preferredAdapterId;
                var state = GetState(id);
                _states[id] = state with { Families = state.Families.Select(f => f.Family != family.ToString() || f.DefaultRoutes.Length == 0 ? f : f with
                {
                    AutomaticMetric = "Disabled", InterfaceMetric = preferred ? 5 : 50,
                    DefaultRoutes = f.DefaultRoutes.Select(r => r with { RouteMetric = preferred ? 0 : 100 }).ToArray()
                }).ToArray() };
            }
            _preferred[family] = preferredAdapterId;
        }
        return Task.CompletedTask;
    }
    public Task RestoreAsync(IReadOnlyList<AdapterSnapshot> snapshots, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var parsed = snapshots.Select(snapshot =>
        {
            var state = JsonSerializer.Deserialize<NativeAdapterState>(snapshot.Payload, WindowsNetworkBackend.JsonOptions) ?? throw new ArgumentException("Invalid snapshot.");
            if (state.AdapterId != snapshot.AdapterId) throw new ArgumentException("Snapshot identity mismatch.");
            WindowsNetworkBackend.ValidateState(state);
            return state;
        }).ToArray();
        lock (_sync)
        {
            foreach (var state in parsed) _ = GetState(state.AdapterId);
            foreach (var state in parsed) _states[state.AdapterId] = state;
            foreach (var family in Enum.GetValues<IpFamily>())
                _preferred[family] = _states.Values.OrderBy(s => s.Families.Single(f => f.Family == family.ToString()).InterfaceMetric).First().AdapterId;
        }
        return Task.CompletedTask;
    }
    private NativeAdapterState GetState(Guid id) => _states.TryGetValue(id, out var state) ? state : throw new ArgumentException("Unknown simulated adapter.");
    private static NativeAdapterState Initial(Guid id, int subnet) => new(id,
    [
        new("IPv4", "Enabled", "Disabled", "Enabled", subnet, true, [$"192.0.{subnet}.53"],
            [new($"192.0.{subnet}.20", 24, "Dhcp", false)], [new($"192.0.{subnet}.1", 256, "Dhcp")]),
        new("IPv6", "Enabled", "Enabled", "Enabled", subnet, true, [$"2001:db8:{subnet}::53"],
            [new($"2001:db8:{subnet}::20", 64, "RouterAdvertisement", false)], [new($"2001:db8:{subnet}::1", 256, "Icmp")])
    ]);
    private static NativeFamilyState Apply(NativeFamilyState previous, IpConfiguration configuration, Guid id)
    {
        if (configuration.Mode == AddressMode.Unchanged) return previous;
        var automatic = configuration.Mode == AddressMode.Automatic;
        var automaticDefaults = Initial(id, id == EthernetId ? 10 : 20).Families.Single(f => f.Family == previous.Family);
        return previous with
        {
            Dhcp = automatic ? "Enabled" : "Disabled",
            RouterDiscovery = previous.Family == "IPv6" && automatic ? "Enabled" : "Disabled",
            AutomaticMetric = "Disabled", InterfaceMetric = configuration.Metric,
            DnsAutomatic = configuration.DnsServers.Count == 0,
            DnsServers = configuration.DnsServers.Count == 0 ? automaticDefaults.DnsServers : configuration.DnsServers.ToArray(),
            Addresses = automatic ? automaticDefaults.Addresses : configuration.Addresses.Select(a => new NativeAddress(a.Address, a.PrefixLength, "Manual", false)).ToArray(),
            DefaultRoutes = automatic ? automaticDefaults.DefaultRoutes : configuration.Gateway is null ? [] : [new(configuration.Gateway, 0, "NetMgmt")]
        };
    }
}

public sealed class SimulatedConnectivityProbe : IConnectivityProbe
{
    private readonly object _sync = new();
    private readonly Dictionary<(Guid, IpFamily), (bool Reachable, bool DnsHealthy, double LatencyMs)> _health = [];
    public void SetHealth(Guid adapterId, IpFamily family, bool reachable, bool dnsHealthy, double latencyMs = 15)
    {
        lock (_sync) _health[(adapterId, family)] = (reachable, dnsHealthy, latencyMs);
    }
    public Task<HealthSample> ProbeAsync(AdapterInfo adapter, IpFamily family, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            var health = _health.GetValueOrDefault((adapter.Id, family), (Reachable: true, DnsHealthy: true, LatencyMs: adapter.Id == SimulatedNetworkBackend.EthernetId ? 8d : 22d));
            return Task.FromResult(new HealthSample(adapter.Id, family, health.Reachable, health.DnsHealthy,
                health.Reachable ? health.LatencyMs : null, DateTimeOffset.UtcNow,
                $"SIMULATION; source={adapter.Addresses.FirstOrDefault(a => a.Contains(':') == (family == IpFamily.IPv6)) ?? "none"}"));
        }
    }
}
