using System.Text.Json;
using NetSwitch.Core;
using NetSwitch.IPC;
using NetSwitch.Networking;
using NetSwitch.Service;
using NetSwitch.Storage;
using Xunit;

namespace NetSwitch.IntegrationTests;

public sealed class MissingAdapterTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "NetSwitchMissingAdapterTests", Guid.NewGuid().ToString("N"));
    private readonly PresenceBackend _backend = new();
    private readonly SimulatedConnectivityProbe _probe = new();
    private static readonly ClientIdentity Admin = new("S-1-5-21-1-2-3-1001", true, true);
    private static readonly IpConfiguration Unchanged = new(AddressMode.Unchanged, [], []);
    private SqliteStore Store => new(Path.Combine(_directory, "state.db"));
    private ServiceEngine Engine() => new(_backend, _probe, new NativeProfileVerifier(_backend, _probe), Store, false);

    [Fact]
    public async Task Removing_preferred_adapter_fails_over_without_touching_backup_ip_dns_and_fails_back_after_return()
    {
        var engine = Engine();
        var profile = await PrepareAsync(engine);
        await SampleAsync(engine, 2);
        var backupBefore = await StateAsync(SimulatedNetworkBackend.WifiId);
        _backend.Applied.Clear();

        _backend.Absent.Add(SimulatedNetworkBackend.EthernetId);
        await SampleAsync(engine, 3);

        AssertPreferred(SimulatedNetworkBackend.WifiId);
        Assert.Empty(_backend.Applied);
        AssertAddressingEqual(backupBefore, await StateAsync(SimulatedNetworkBackend.WifiId));
        Assert.Null(await Store.ReadPendingAsync(default));

        _backend.Absent.Remove(SimulatedNetworkBackend.EthernetId);
        await SampleAsync(engine, 2);

        AssertPreferred(SimulatedNetworkBackend.EthernetId);
        AssertAddressingEqual(backupBefore, await StateAsync(SimulatedNetworkBackend.WifiId));
        Assert.Equal(profile.PreferredAdapterId, Assert.Single(await Store.GetProfilesAsync(default)).PreferredAdapterId);
        Assert.Equal(profile.Id, await Store.GetSelectedProfileAsync(default));
        Assert.Null(await Store.ReadPendingAsync(default));
    }

    [Fact]
    public async Task Boot_without_preferred_adapter_uses_backup_then_restores_only_returning_preferred_configuration()
    {
        var engine = Engine();
        var profile = await PrepareAsync(engine);
        var preferredExpected = await StateAsync(SimulatedNetworkBackend.EthernetId);
        var backupBefore = await StateAsync(SimulatedNetworkBackend.WifiId);
        _backend.Absent.Add(SimulatedNetworkBackend.EthernetId);
        // Simulate loss of this removed adapter's active configuration while the service is stopped.
        await _backend.Inner.ApplyConfigurationAsync(new(SimulatedNetworkBackend.EthernetId,
            new(AddressMode.Automatic, [], []), new(AddressMode.Automatic, [], [])), default);
        _backend.Applied.Clear();

        var restarted = Engine();
        await restarted.InitializeAsync(default);
        await SampleAsync(restarted, 2);

        AssertPreferred(SimulatedNetworkBackend.WifiId);
        Assert.DoesNotContain(SimulatedNetworkBackend.EthernetId, _backend.Applied);
        AssertAddressingEqual(backupBefore, await StateAsync(SimulatedNetworkBackend.WifiId));
        Assert.Equal(profile.Id, await Store.GetSelectedProfileAsync(default));
        Assert.Equal(SimulatedNetworkBackend.EthernetId, Assert.Single(await Store.GetProfilesAsync(default)).PreferredAdapterId);
        Assert.Null(await Store.ReadPendingAsync(default));

        _backend.Applied.Clear();
        _backend.Absent.Remove(SimulatedNetworkBackend.EthernetId);
        await SampleAsync(restarted, 2);

        Assert.Equal(new[] { SimulatedNetworkBackend.EthernetId }, _backend.Applied);
        AssertPreferred(SimulatedNetworkBackend.EthernetId);
        AssertAddressingEqual(preferredExpected, await StateAsync(SimulatedNetworkBackend.EthernetId));
        AssertAddressingEqual(backupBefore, await StateAsync(SimulatedNetworkBackend.WifiId));
        Assert.Equal(profile.Id, await Store.GetSelectedProfileAsync(default));
        Assert.Null(await Store.ReadPendingAsync(default));
    }

    [Fact]
    public async Task Absent_lan_only_adapter_does_not_block_available_internet_candidate_routing()
    {
        var engine = Engine();
        await engine.InitializeAsync(default);
        await EnrollAsync(engine);
        var profile = new NetworkProfile(Guid.NewGuid(), "LAN may be removed", true, SimulatedNetworkBackend.WifiId,
            [new(SimulatedNetworkBackend.EthernetId, Unchanged, Unchanged, false),
             new(SimulatedNetworkBackend.WifiId, Unchanged, Unchanged)]);
        Assert.True((await engine.HandleAsync(new("save-profile", Profile: profile), Admin, default)).Success);
        Assert.True((await engine.HandleAsync(new("select-profile", Id: profile.Id), Admin, default)).Success);
        _backend.Absent.Add(SimulatedNetworkBackend.EthernetId);

        await SampleAsync(engine, 2);

        AssertPreferred(SimulatedNetworkBackend.WifiId);
        Assert.Null(await Store.ReadPendingAsync(default));
        var status = await engine.HandleAsync(new("status"), Admin, default);
        Assert.True(status.Success, status.Error);
        Assert.Null(status.Status!.Warning);
    }

    [Fact]
    public async Task Boot_restores_present_lan_configuration_even_when_every_internet_candidate_is_absent()
    {
        var engine = Engine();
        await PrepareLanProfileAsync(engine);
        var expected = await StateAsync(SimulatedNetworkBackend.EthernetId);
        await _backend.Inner.ApplyConfigurationAsync(new(SimulatedNetworkBackend.EthernetId,
            new(AddressMode.Automatic, [], []), new(AddressMode.Automatic, [], [])), default);
        _backend.Absent.Add(SimulatedNetworkBackend.WifiId);

        var restarted = Engine();
        await restarted.InitializeAsync(default);

        AssertAddressingEqual(expected, await StateAsync(SimulatedNetworkBackend.EthernetId));
        Assert.Null(await Store.ReadPendingAsync(default));
    }

    [Fact]
    public async Task Returning_lan_only_adapter_keeps_configured_metrics_instead_of_receiving_internet_preference()
    {
        var engine = Engine();
        await PrepareLanProfileAsync(engine);
        await SampleAsync(engine, 2);
        var expected = await StateAsync(SimulatedNetworkBackend.EthernetId);
        _backend.Absent.Add(SimulatedNetworkBackend.EthernetId);

        var restarted = Engine();
        await restarted.InitializeAsync(default);
        await SampleAsync(restarted, 2);
        _backend.Absent.Remove(SimulatedNetworkBackend.EthernetId);
        await SampleAsync(restarted, 2);

        var actual = await StateAsync(SimulatedNetworkBackend.EthernetId);
        AssertAddressingEqual(expected, actual);
        foreach (var original in expected.Families)
        {
            var current = Assert.Single(actual.Families, f => f.Family == original.Family);
            Assert.Equal(original.InterfaceMetric, current.InterfaceMetric);
            Assert.Equal(original.DefaultRoutes, current.DefaultRoutes);
        }
        AssertPreferred(SimulatedNetworkBackend.WifiId);
        Assert.Null(await Store.ReadPendingAsync(default));
    }

    private async Task<NetworkProfile> PrepareAsync(ServiceEngine engine)
    {
        await engine.InitializeAsync(default);
        await EnrollAsync(engine);
        var profile = new NetworkProfile(Guid.NewGuid(), "Removable preferred", true, SimulatedNetworkBackend.EthernetId,
            [new(SimulatedNetworkBackend.EthernetId,
                new(AddressMode.Static, [new("192.0.10.70", 24)], ["192.0.10.54"], "192.0.10.1"),
                new(AddressMode.Static, [new("2001:db8:10::70", 64)], ["2001:db8:10::54"], "2001:db8:10::1")),
             new(SimulatedNetworkBackend.WifiId, Unchanged, Unchanged)]);
        var saved = await engine.HandleAsync(new("save-profile", Profile: profile), Admin, default);
        Assert.True(saved.Success, saved.Error);
        var selected = await engine.HandleAsync(new("select-profile", Id: profile.Id), Admin, default);
        Assert.True(selected.Success, selected.Error);
        return profile;
    }

    private async Task EnrollAsync(ServiceEngine engine)
    {
        foreach (var adapter in await _backend.DiscoverAsync(default))
            Assert.True((await engine.HandleAsync(new("enroll-adapter", Id: adapter.Id, Enabled: true), Admin, default)).Success);
    }

    private async Task PrepareLanProfileAsync(ServiceEngine engine)
    {
        await engine.InitializeAsync(default);
        await EnrollAsync(engine);
        var profile = new NetworkProfile(Guid.NewGuid(), "Static LAN and removable internet", true, SimulatedNetworkBackend.WifiId,
            [new(SimulatedNetworkBackend.EthernetId,
                new(AddressMode.Static, [new("192.0.10.70", 24)], ["192.0.10.54"], "192.0.10.1", 37),
                new(AddressMode.Static, [new("2001:db8:10::70", 64)], ["2001:db8:10::54"], "2001:db8:10::1", 37), false),
             new(SimulatedNetworkBackend.WifiId, Unchanged, Unchanged)]);
        var saved = await engine.HandleAsync(new("save-profile", Profile: profile), Admin, default);
        Assert.True(saved.Success, saved.Error);
        var selected = await engine.HandleAsync(new("select-profile", Id: profile.Id), Admin, default);
        Assert.True(selected.Success, selected.Error);
    }

    private static async Task SampleAsync(ServiceEngine engine, int count)
    {
        for (int i = 0; i < count; i++) await engine.MonitorOnceAsync(default);
    }

    private void AssertPreferred(Guid expected)
    {
        foreach (var family in Enum.GetValues<IpFamily>()) Assert.Equal(expected, _backend.Inner.GetPreferredAdapter(family));
    }

    private async Task<NativeAdapterState> StateAsync(Guid id) => JsonSerializer.Deserialize<NativeAdapterState>(
        (await _backend.Inner.CaptureAsync([id], default))[0].Payload, WindowsNetworkBackend.JsonOptions)!;

    private static void AssertAddressingEqual(NativeAdapterState expected, NativeAdapterState actual)
    {
        foreach (var original in expected.Families)
        {
            var current = Assert.Single(actual.Families, f => f.Family == original.Family);
            Assert.Equal(original.Addresses, current.Addresses);
            Assert.Equal(original.DnsServers, current.DnsServers);
            Assert.Equal(original.DnsAutomatic, current.DnsAutomatic);
            Assert.Equal(original.Dhcp, current.Dhcp);
            Assert.Equal(original.RouterDiscovery, current.RouterDiscovery);
        }
    }

    private sealed class PresenceBackend : INetworkBackend
    {
        public SimulatedNetworkBackend Inner { get; } = new();
        public HashSet<Guid> Absent { get; } = [];
        public List<Guid> Applied { get; } = [];

        public async Task<IReadOnlyList<AdapterInfo>> DiscoverAsync(CancellationToken ct) =>
            (await Inner.DiscoverAsync(ct)).Where(a => !Absent.Contains(a.Id)).ToArray();

        public Task<IReadOnlyList<AdapterSnapshot>> CaptureAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
        {
            RequirePresent(ids);
            return Inner.CaptureAsync(ids, ct);
        }

        public Task ApplyConfigurationAsync(AdapterConfiguration configuration, CancellationToken ct)
        {
            RequirePresent([configuration.AdapterId]);
            Applied.Add(configuration.AdapterId);
            return Inner.ApplyConfigurationAsync(configuration, ct);
        }

        public Task SetPreferredRoutesAsync(IpFamily family, Guid preferred, IReadOnlyCollection<Guid> ids, CancellationToken ct)
        {
            RequirePresent(ids);
            return Inner.SetPreferredRoutesAsync(family, preferred, ids, ct);
        }

        public Task RestoreAsync(IReadOnlyList<AdapterSnapshot> snapshots, CancellationToken ct)
        {
            RequirePresent(snapshots.Select(s => s.AdapterId));
            return Inner.RestoreAsync(snapshots, ct);
        }

        private void RequirePresent(IEnumerable<Guid> ids)
        {
            if (ids.Any(Absent.Contains)) throw new InvalidOperationException("Adapter identity is absent or ambiguous.");
        }
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
