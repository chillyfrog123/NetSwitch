using NetSwitch.Core;
using NetSwitch.IPC;
using NetSwitch.Networking;
using NetSwitch.Service;
using NetSwitch.Storage;
using Xunit;

namespace NetSwitch.IntegrationTests;

public sealed class ServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "NetSwitchTests", Guid.NewGuid().ToString("N"));
    private static readonly ClientIdentity Admin = new("S-1-5-21-1-2-3-1001", true, true);
    private static readonly ClientIdentity Reader = new("S-1-5-21-1-2-3-1002", false, false);
    private readonly SimulatedNetworkBackend _backend = new();
    private readonly SimulatedConnectivityProbe _probe = new();
    private SqliteStore Store => new(Path.Combine(_directory, "state.db"));
    private ServiceEngine NewEngine() => new(_backend, _probe, new NativeProfileVerifier(_backend, _probe), Store, false);

    private async Task<NetworkProfile> PrepareAsync(ServiceEngine engine)
    {
        await engine.InitializeAsync(default);
        foreach (var adapter in await _backend.DiscoverAsync(default))
            Assert.True((await engine.HandleAsync(new("enroll-adapter", Id: adapter.Id, Enabled: true), Admin, default)).Success);
        var profile = new NetworkProfile(Guid.NewGuid(), "Test dual stack", true, SimulatedNetworkBackend.EthernetId,
            (await _backend.DiscoverAsync(default)).Select(a => new AdapterConfiguration(a.Id,
                new(AddressMode.Automatic, [], []), new(AddressMode.Automatic, [], []))).ToArray());
        Assert.True((await engine.HandleAsync(new("save-profile", Profile: profile), Admin, default)).Success);
        var selected = await engine.HandleAsync(new("select-profile", Id: profile.Id), Admin, default);
        Assert.True(selected.Success, selected.Error);
        return profile;
    }

    [Fact]
    public async Task Reader_can_inspect_but_never_enroll_save_or_select_and_remote_admin_is_denied()
    {
        var engine = NewEngine(); await engine.InitializeAsync(default);
        Assert.True((await engine.HandleAsync(new("status"), Reader, default)).Success);
        Assert.False((await engine.HandleAsync(new("enroll-adapter", Id: SimulatedNetworkBackend.EthernetId, Enabled: true), Reader, default)).Success);
        Assert.False((await engine.HandleAsync(new("select-profile", Id: Guid.NewGuid()), Reader, default)).Success);
        Assert.False((await engine.HandleAsync(new("save-profile"), Reader, default)).Success);
        Assert.False((await engine.HandleAsync(new("status"), Admin with { IsLocal = false }, default)).Success);
        Assert.Empty(await Store.GetEnrolledAsync(default));
    }

    [Fact]
    public async Task Controller_cannot_change_enrollment_but_can_select_within_allowlist_and_revocation_is_immediate()
    {
        var engine = NewEngine(); var profile = await PrepareAsync(engine);
        Assert.True((await engine.HandleAsync(new("authorize-controller", Text: Reader.Sid, Enabled: true), Admin, default)).Success);
        Assert.True((await engine.HandleAsync(new("select-profile", Id: profile.Id), Reader, default)).Success);
        Assert.False((await engine.HandleAsync(new("enroll-adapter", Id: SimulatedNetworkBackend.EthernetId, Enabled: false), Reader, default)).Success);
        Assert.True((await engine.HandleAsync(new("authorize-controller", Text: Reader.Sid, Enabled: false), Admin, default)).Success);
        Assert.False((await engine.HandleAsync(new("select-profile", Id: profile.Id), Reader with { IsController = true }, default)).Success);
    }

    [Fact]
    public async Task Failover_is_per_family_preserves_backup_ip_dns_fails_back_and_retains_preferred_when_all_down()
    {
        var engine = NewEngine(); await PrepareAsync(engine);
        await engine.MonitorOnceAsync(default); await engine.MonitorOnceAsync(default);
        var before = await _backend.CaptureAsync([SimulatedNetworkBackend.WifiId], default);
        _probe.SetHealth(SimulatedNetworkBackend.EthernetId, IpFamily.IPv4, false, false);
        for (int i = 0; i < 3; i++) await engine.MonitorOnceAsync(default);
        Assert.Equal(SimulatedNetworkBackend.WifiId, _backend.GetPreferredAdapter(IpFamily.IPv4));
        Assert.Equal(SimulatedNetworkBackend.EthernetId, _backend.GetPreferredAdapter(IpFamily.IPv6));
        var after = await _backend.CaptureAsync([SimulatedNetworkBackend.WifiId], default);
        using var a = System.Text.Json.JsonDocument.Parse(before[0].Payload);
        using var b = System.Text.Json.JsonDocument.Parse(after[0].Payload);
        foreach (var property in new[] { "addresses", "dnsServers", "dnsAutomatic", "dhcp", "routerDiscovery" })
            Assert.Equal(a.RootElement.GetProperty("families")[0].GetProperty(property).GetRawText(),
                b.RootElement.GetProperty("families")[0].GetProperty(property).GetRawText());
        _probe.SetHealth(SimulatedNetworkBackend.EthernetId, IpFamily.IPv4, true, true);
        await engine.MonitorOnceAsync(default); await engine.MonitorOnceAsync(default);
        Assert.Equal(SimulatedNetworkBackend.EthernetId, _backend.GetPreferredAdapter(IpFamily.IPv4));
        _probe.SetHealth(SimulatedNetworkBackend.EthernetId, IpFamily.IPv4, true, false);
        for (int i = 0; i < 3; i++) await engine.MonitorOnceAsync(default);
        Assert.Equal(SimulatedNetworkBackend.WifiId, _backend.GetPreferredAdapter(IpFamily.IPv4));
        _probe.SetHealth(SimulatedNetworkBackend.WifiId, IpFamily.IPv4, false, false);
        for (int i = 0; i < 3; i++) await engine.MonitorOnceAsync(default);
        Assert.Equal(SimulatedNetworkBackend.EthernetId, _backend.GetPreferredAdapter(IpFamily.IPv4));
    }

    [Fact]
    public async Task Last_selection_is_restored_and_history_is_persisted_after_service_restart()
    {
        var engine = NewEngine(); var profile = await PrepareAsync(engine);
        await engine.MonitorOnceAsync(default);
        var restarted = NewEngine(); await restarted.InitializeAsync(default);
        var status = (await restarted.HandleAsync(new("status"), Reader, default)).Status!;
        Assert.Equal(profile.Id, status.LastSelectedProfileId);
        Assert.Equal(2, status.History.Count);
        Assert.Null(status.Warning);
    }

    [Fact]
    public async Task Unenrolled_profile_is_rejected_without_native_mutation()
    {
        var engine = NewEngine(); await engine.InitializeAsync(default);
        var id = SimulatedNetworkBackend.EthernetId;
        var before = await _backend.CaptureAsync([id], default);
        var profile = new NetworkProfile(Guid.NewGuid(), "Unenrolled", true, id,
            [new(id, new(AddressMode.Automatic, [], []), new(AddressMode.Automatic, [], []))]);
        Assert.False((await engine.HandleAsync(new("save-profile", Profile: profile), Admin, default)).Success);
        Assert.Equal(before[0].Payload, (await _backend.CaptureAsync([id], default))[0].Payload);
        Assert.Empty(await Store.GetProfilesAsync(default));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
