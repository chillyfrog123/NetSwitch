using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using NetSwitch.Core;
using NetSwitch.Networking;
using Xunit;

namespace NetSwitch.NetworkingTests;

public sealed class ConnectivityProbeTests
{
    [Fact]
    public async Task Socket_transport_connects_to_loopback_with_explicit_source_and_interface_binding()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var accept = listener.AcceptTcpClientAsync(deadline.Token);
        var latency = await new SocketBoundProbeTransport().ConnectTcpAsync(IPAddress.Loopback,
            NetworkInterface.LoopbackInterfaceIndex, (IPEndPoint)listener.LocalEndpoint,
            TimeSpan.FromSeconds(2), deadline.Token);
        Assert.NotNull(latency);
        using var client = await accept;
        Assert.Equal(IPAddress.Loopback, ((IPEndPoint)client.Client.RemoteEndPoint!).Address);
    }

    [Fact]
    public async Task IPv6_checks_remain_independent_and_apply_adapter_scope_to_link_local_sources_and_dns()
    {
        var adapter = new AdapterInfo(Guid.NewGuid(), "test", "test", true, ["192.0.2.8", "fe80::8%9"], [], 0, 0, 42, 43);
        var transport = new BoundTransport(tcp: false, dns: true);
        var sample = await new SourceBoundConnectivityProbe(new DnsProvider(), transport).ProbeAsync(adapter, IpFamily.IPv6, default);
        Assert.False(sample.Reachable);
        Assert.True(sample.DnsHealthy);
        Assert.All(transport.Sources, source => { Assert.Equal("fe80::8%43", source.Address.ToString()); Assert.Equal(43, source.Index); });
        Assert.All(transport.Resolvers, resolver => Assert.Equal("2001:db8::53", resolver.ToString()));
    }

    [Fact]
    public async Task Dns_failure_stays_independent_of_tcp_success_and_uses_only_adapter_sources_and_resolvers()
    {
        var adapter = new AdapterInfo(Guid.NewGuid(), "test", "test", true, ["192.0.2.8", "2001:db8::8"], [], 0, 0, 42, 43);
        var transport = new BoundTransport(tcp: true, dns: false);
        var probe = new SourceBoundConnectivityProbe(new DnsProvider(), transport);
        var sample = await probe.ProbeAsync(adapter, IpFamily.IPv4, default);
        Assert.True(sample.Reachable);
        Assert.False(sample.DnsHealthy);
        Assert.All(transport.Sources, source => { Assert.Equal("192.0.2.8", source.Address.ToString()); Assert.Equal(42, source.Index); });
        Assert.All(transport.Resolvers, resolver => Assert.Equal("192.0.2.53", resolver.ToString()));
        Assert.Contains("source=192.0.2.8", sample.Error);
    }

    [Fact]
    public async Task Missing_family_source_does_not_fall_back_to_unspecified_source_or_other_family()
    {
        var adapter = new AdapterInfo(Guid.NewGuid(), "test", "test", true, ["192.0.2.8"], [], 0, 0, 42, 43);
        var transport = new BoundTransport(true, true);
        var sample = await new SourceBoundConnectivityProbe(new DnsProvider(), transport).ProbeAsync(adapter, IpFamily.IPv6, default);
        Assert.False(sample.Reachable);
        Assert.False(sample.DnsHealthy);
        Assert.Empty(transport.Sources);
    }

    [Fact]
    public void Dns_parser_rejects_unsolicited_truncated_wrong_question_and_empty_answers()
    {
        var query = DnsWire.CreateQuery(0x1234, "example.com", IpFamily.IPv4);
        var response = query.Concat(new byte[] { 0xc0, 0x0c, 0, 1, 0, 1, 0, 0, 0, 30, 0, 4, 93, 184, 216, 34 }).ToArray();
        response[2] = 0x81; response[3] = 0x80; response[7] = 1;
        Assert.True(DnsWire.IsValidAnswer(query, response));
        var wrongId = response.ToArray(); wrongId[0] = 0;
        Assert.False(DnsWire.IsValidAnswer(query, wrongId));
        var truncated = response.ToArray(); truncated[2] = 0x83;
        Assert.False(DnsWire.IsValidAnswer(query, truncated));
        var wrongQuestion = response.ToArray(); wrongQuestion[13] = (byte)'z';
        Assert.False(DnsWire.IsValidAnswer(query, wrongQuestion));
        Assert.False(DnsWire.IsValidAnswer(query, response.AsSpan(0, query.Length)));
    }

    [Fact]
    public async Task Local_only_profile_verifies_native_configuration_without_internet_probe()
    {
        var backend = new SimulatedNetworkBackend();
        var id = SimulatedNetworkBackend.EthernetId;
        var config = new AdapterConfiguration(id, new(AddressMode.Static, [new("10.20.30.4", 24)], ["10.20.30.53"], Metric: 3500), new(AddressMode.Unchanged, [], []));
        await backend.ApplyConfigurationAsync(config, default);
        var profile = new NetworkProfile(Guid.NewGuid(), "Local lab", false, id, [config], RequireInternet: false);
        await backend.SetPreferredRoutesAsync(IpFamily.IPv4, id, [id], default);
        var snapshot = Assert.Single(await backend.CaptureAsync([id], default));
        using var state = System.Text.Json.JsonDocument.Parse(snapshot.Payload);
        Assert.Equal(3500, state.RootElement.GetProperty("families")[0].GetProperty("interfaceMetric").GetInt32());
        await new NativeProfileVerifier(backend, new ThrowingProbe()).VerifyAsync(profile, default);
    }

    private sealed class DnsProvider : IAdapterDnsServerProvider
    {
        public Task<IReadOnlyList<IPAddress>> GetServersAsync(Guid adapterId, IpFamily family, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<IPAddress>>([IPAddress.Parse(family == IpFamily.IPv4 ? "192.0.2.53" : "2001:db8::53")]);
    }
    private sealed class ThrowingProbe : IConnectivityProbe
    {
        public Task<HealthSample> ProbeAsync(AdapterInfo adapter, IpFamily family, CancellationToken cancellationToken) => throw new InvalidOperationException("Local-only verification leaked to an internet check.");
    }
    private sealed class BoundTransport(bool tcp, bool dns) : IBoundProbeTransport
    {
        public List<(IPAddress Address, int Index)> Sources { get; } = [];
        public List<IPAddress> Resolvers { get; } = [];
        public Task<double?> ConnectTcpAsync(IPAddress source, int interfaceIndex, IPEndPoint target, TimeSpan timeout, CancellationToken cancellationToken)
        {
            lock (Sources) Sources.Add((source, interfaceIndex));
            return Task.FromResult<double?>(tcp ? 12 : null);
        }
        public Task<bool> QueryDnsAsync(IPAddress source, int interfaceIndex, IPAddress server, IpFamily family, TimeSpan timeout, CancellationToken cancellationToken)
        {
            lock (Sources) Sources.Add((source, interfaceIndex));
            lock (Resolvers) Resolvers.Add(server);
            return Task.FromResult(dns);
        }
    }
}
