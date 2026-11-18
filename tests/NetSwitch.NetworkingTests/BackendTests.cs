using System.Text.Json;
using NetSwitch.Core;
using NetSwitch.Networking;
using Xunit;

namespace NetSwitch.NetworkingTests;

public sealed class BackendTests
{
    private static readonly Guid First = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Second = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly IpConfiguration Unchanged = new(AddressMode.Unchanged, [], []);

    [Fact]
    public async Task Capture_rejects_unknown_default_route_origins_before_transaction_can_mutate()
    {
        var state = new NativeAdapterState(First, [new("IPv4", "Disabled", "Disabled", "Disabled", 25, false,
            ["192.0.2.53"], [new("192.0.2.8", 24, "Manual", false)], [new("192.0.2.1", 10, "Other")])]);
        var runner = new RecordingRunner { Response = JsonSerializer.Serialize(new[] { state }, WindowsNetworkBackend.JsonOptions) };
        var backend = new WindowsNetworkBackend(true, _ => true, runner);
        await Assert.ThrowsAsync<ArgumentException>(() => backend.CaptureAsync([First], default));
        Assert.Equal(WindowsOperation.Capture, Assert.Single(runner.Calls).Operation);
    }

    [Fact]
    public async Task Restore_attempts_later_adapters_after_failure_and_reports_aggregate_for_journal_retention()
    {
        var runner = new RecordingRunner { FailFirst = true };
        var backend = new WindowsNetworkBackend(true, _ => true, runner);
        NativeAdapterState State(Guid id) => new(id, [new("IPv4", "Enabled", "Disabled", "Enabled", 25, true, [], [], [])]);
        var snapshots = new[] { First, Second }.Select(id => new AdapterSnapshot(id,
            JsonSerializer.Serialize(State(id), WindowsNetworkBackend.JsonOptions))).ToArray();
        var exception = await Assert.ThrowsAsync<AggregateException>(() => backend.RestoreAsync(snapshots, default));
        Assert.Single(exception.InnerExceptions);
        Assert.Equal(2, runner.Calls.Count);
        using var secondPayload = JsonDocument.Parse(runner.Calls[1].Json);
        Assert.Equal(Second.ToString(), secondPayload.RootElement.GetProperty("adapterId").GetString());
    }

    [Fact]
    public async Task Live_opt_in_and_enrollment_are_both_required_before_any_mutation()
    {
        var runner = new RecordingRunner();
        var disabled = new WindowsNetworkBackend(false, _ => true, runner);
        await Assert.ThrowsAsync<InvalidOperationException>(() => disabled.ApplyConfigurationAsync(new(First, Unchanged, Unchanged), default));
        var unenrolled = new WindowsNetworkBackend(true, _ => false, runner);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => unenrolled.SetPreferredRoutesAsync(IpFamily.IPv4, First, [First], default));
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task Failover_emits_only_typed_route_preference_operation_with_exact_managed_ids()
    {
        var runner = new RecordingRunner();
        var backend = new WindowsNetworkBackend(true, id => id == First || id == Second, runner);
        await backend.SetPreferredRoutesAsync(IpFamily.IPv6, Second, [First, Second], default);
        var call = Assert.Single(runner.Calls);
        Assert.Equal(WindowsOperation.PreferRoutes, call.Operation);
        using var body = JsonDocument.Parse(call.Json);
        Assert.Equal("IPv6", body.RootElement.GetProperty("family").GetString());
        Assert.Equal(Second.ToString(), body.RootElement.GetProperty("preferredAdapterId").GetString());
        Assert.Equal(2, body.RootElement.GetProperty("managedAdapterIds").GetArrayLength());
        Assert.False(body.RootElement.TryGetProperty("dnsServers", out _));
    }

    [Fact]
    public async Task Restore_validates_every_snapshot_before_restoring_any_and_preserves_native_state()
    {
        var runner = new RecordingRunner();
        var backend = new WindowsNetworkBackend(true, id => id == First, runner);
        var state = new NativeAdapterState(First, [new("IPv4", "Enabled", "Disabled", "Enabled", 5400, true,
            ["192.0.2.53"], [new("192.0.2.30", 24, "Dhcp", true)], [new("192.0.2.1", 9000, "Dhcp")])]);
        var snapshot = new AdapterSnapshot(First, JsonSerializer.Serialize(state, WindowsNetworkBackend.JsonOptions));
        await backend.RestoreAsync([snapshot], default);
        var call = Assert.Single(runner.Calls);
        Assert.Equal(WindowsOperation.Restore, call.Operation);
        var restored = JsonSerializer.Deserialize<NativeAdapterState>(call.Json, WindowsNetworkBackend.JsonOptions)!;
        Assert.True(restored.Families[0].DnsAutomatic);
        Assert.Equal("Enabled", restored.Families[0].Dhcp);
        Assert.Equal(9000, restored.Families[0].DefaultRoutes[0].RouteMetric);
        runner.Calls.Clear();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => backend.RestoreAsync([snapshot, new(Second, "{}")], default));
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task Invalid_addresses_and_mismatched_snapshot_ids_never_reach_native_runner()
    {
        var runner = new RecordingRunner();
        var backend = new WindowsNetworkBackend(true, _ => true, runner);
        var injection = new IpConfiguration(AddressMode.Static, [new("1.2.3.4'; Stop-Computer #", 24)], []);
        await Assert.ThrowsAsync<ArgumentException>(() => backend.ApplyConfigurationAsync(new(First, injection, Unchanged), default));
        var mismatched = JsonSerializer.Serialize(new NativeAdapterState(Second, []), WindowsNetworkBackend.JsonOptions);
        await Assert.ThrowsAsync<ArgumentException>(() => backend.RestoreAsync([new(First, mismatched)], default));
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task Simulation_failover_keeps_backup_addresses_dns_and_other_family_preference()
    {
        var backend = new SimulatedNetworkBackend();
        var adapters = await backend.DiscoverAsync(default);
        Assert.Equal(2, adapters.Count);
        var before = await backend.CaptureAsync(adapters.Select(a => a.Id).ToArray(), default);
        await backend.SetPreferredRoutesAsync(IpFamily.IPv4, adapters[1].Id, adapters.Select(a => a.Id).ToArray(), default);
        Assert.Equal(adapters[1].Id, backend.GetPreferredAdapter(IpFamily.IPv4));
        Assert.Equal(adapters[0].Id, backend.GetPreferredAdapter(IpFamily.IPv6));
        var after = await backend.CaptureAsync(adapters.Select(a => a.Id).ToArray(), default);
        for (var i = 0; i < before.Count; i++)
        {
            var oldState = JsonSerializer.Deserialize<NativeAdapterState>(before[i].Payload, WindowsNetworkBackend.JsonOptions)!;
            var newState = JsonSerializer.Deserialize<NativeAdapterState>(after[i].Payload, WindowsNetworkBackend.JsonOptions)!;
            Assert.Equal(oldState.Families[0].Addresses, newState.Families[0].Addresses);
            Assert.Equal(oldState.Families[0].DnsServers, newState.Families[0].DnsServers);
        }
        await backend.RestoreAsync(before, default);
        Assert.Equal(before.Select(s => s.Payload), (await backend.CaptureAsync(adapters.Select(a => a.Id).ToArray(), default)).Select(s => s.Payload));
    }

    private sealed class RecordingRunner : IWindowsCommandRunner
    {
        public List<(WindowsOperation Operation, string Json)> Calls { get; } = [];
        public bool FailFirst { get; init; }
        public string Response { get; init; } = "[]";
        public Task<string> ExecuteAsync(WindowsOperation operation, string json, CancellationToken cancellationToken)
        {
            Calls.Add((operation, json));
            if (FailFirst && Calls.Count == 1) throw new IOException("Injected native failure.");
            return Task.FromResult(Response);
        }
    }
}
