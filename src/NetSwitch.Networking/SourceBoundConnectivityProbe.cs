using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using NetSwitch.Core;

namespace NetSwitch.Networking;

public interface IAdapterDnsServerProvider
{
    Task<IReadOnlyList<IPAddress>> GetServersAsync(Guid adapterId, IpFamily family, CancellationToken cancellationToken);
}
public sealed class ManagedAdapterDnsServerProvider : IAdapterDnsServerProvider
{
    public Task<IReadOnlyList<IPAddress>> GetServersAsync(Guid adapterId, IpFamily family, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var adapter = NetworkInterface.GetAllNetworkInterfaces().SingleOrDefault(a => Guid.TryParse(a.Id, out var id) && id == adapterId);
        var addressFamily = family == IpFamily.IPv4 ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6;
        return Task.FromResult<IReadOnlyList<IPAddress>>(adapter?.GetIPProperties().DnsAddresses
            .Where(a => a.AddressFamily == addressFamily).ToArray() ?? []);
    }
}
public interface IBoundProbeTransport
{
    Task<double?> ConnectTcpAsync(IPAddress source, int interfaceIndex, IPEndPoint target, TimeSpan timeout, CancellationToken cancellationToken);
    Task<bool> QueryDnsAsync(IPAddress source, int interfaceIndex, IPAddress server, IpFamily family, TimeSpan timeout, CancellationToken cancellationToken);
}
public sealed record ProbeEndpointOptions(IReadOnlyList<IPEndPoint> IPv4TcpEndpoints,
    IReadOnlyList<IPEndPoint> IPv6TcpEndpoints, TimeSpan Timeout)
{
    public static ProbeEndpointOptions Default { get; } = new(
        [new(IPAddress.Parse("1.1.1.1"), 443), new(IPAddress.Parse("8.8.8.8"), 443)],
        [new(IPAddress.Parse("2606:4700:4700::1111"), 443), new(IPAddress.Parse("2001:4860:4860::8888"), 443)],
        TimeSpan.FromMilliseconds(1500));
}

/// <summary>Every packet is bound to a source address AND interface. No system DNS or unspecified-source fallback.</summary>
public sealed class SourceBoundConnectivityProbe(IAdapterDnsServerProvider? dnsServers = null,
    IBoundProbeTransport? transport = null, ProbeEndpointOptions? options = null) : IConnectivityProbe
{
    private readonly IAdapterDnsServerProvider _dns = dnsServers ?? new ManagedAdapterDnsServerProvider();
    private readonly IBoundProbeTransport _transport = transport ?? new SocketBoundProbeTransport();
    private readonly ProbeEndpointOptions _options = ValidateOptions(options ?? ProbeEndpointOptions.Default);

    public async Task<HealthSample> ProbeAsync(AdapterInfo adapter, IpFamily family, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var addressFamily = family == IpFamily.IPv4 ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6;
        var interfaceIndex = family == IpFamily.IPv4 ? adapter.IPv4Index : adapter.IPv6Index;
        var sources = adapter.Addresses.Select(a => IPAddress.TryParse(a, out var address) ? address : null)
            .Where(a => a is not null && a.AddressFamily == addressFamily && !a.Equals(IPAddress.Any) && !a.Equals(IPAddress.IPv6Any))
            .Cast<IPAddress>().OrderBy(a => a.IsIPv6LinkLocal).Take(4).Select(a => WithScope(a, interfaceIndex)).ToArray();
        if (!adapter.IsUp || interfaceIndex <= 0 || sources.Length == 0)
            return new(adapter.Id, family, false, false, null, DateTimeOffset.UtcNow, "No usable adapter-specific source address/interface.");
        IReadOnlyList<IPAddress> servers;
        try { servers = await _dns.GetServersAsync(adapter.Id, family, cancellationToken); }
        catch (NetworkInformationException exception)
        {
            return new(adapter.Id, family, false, false, null, DateTimeOffset.UtcNow, $"DNS configuration unavailable: {exception.Message}");
        }
        var endpoints = family == IpFamily.IPv4 ? _options.IPv4TcpEndpoints : _options.IPv6TcpEndpoints;
        var tcpTasks = sources.SelectMany(source => endpoints.Select(endpoint =>
            _transport.ConnectTcpAsync(source, interfaceIndex, endpoint, _options.Timeout, cancellationToken))).ToArray();
        var dnsTasks = sources.SelectMany(source => servers.Where(s => s.AddressFamily == addressFamily).Distinct().Take(4).Select(server =>
            _transport.QueryDnsAsync(source, interfaceIndex, WithScope(server, interfaceIndex), family, _options.Timeout, cancellationToken))).ToArray();
        await Task.WhenAll(tcpTasks.Cast<Task>().Concat(dnsTasks));
        var latencies = tcpTasks.Select(t => t.Result).Where(l => l.HasValue).Select(l => l!.Value).ToArray();
        var reachable = latencies.Length > 0;
        var dnsHealthy = dnsTasks.Any(t => t.Result);
        var diagnostic = $"source={string.Join(',', sources.Select(s => s.ToString()))}; interface={interfaceIndex}; tcp={tcpTasks.Length}; dns={dnsTasks.Length}; "
            + (reachable ? "TCP passed" : "TCP failed") + "; " + (dnsHealthy ? "DNS passed" : "DNS failed (no global fallback)");
        return new(adapter.Id, family, reachable, dnsHealthy, reachable ? latencies.Min() : null, DateTimeOffset.UtcNow, diagnostic);
    }
    private static IPAddress WithScope(IPAddress address, int index) => address.AddressFamily == AddressFamily.InterNetworkV6 && address.IsIPv6LinkLocal
        ? new IPAddress(address.GetAddressBytes(), index) : address;
    private static ProbeEndpointOptions ValidateOptions(ProbeEndpointOptions value)
    {
        if (value.Timeout < TimeSpan.FromMilliseconds(50) || value.Timeout > TimeSpan.FromSeconds(10)
            || value.IPv4TcpEndpoints.Count is < 1 or > 4 || value.IPv6TcpEndpoints.Count is < 1 or > 4
            || value.IPv4TcpEndpoints.Any(e => e.AddressFamily != AddressFamily.InterNetwork)
            || value.IPv6TcpEndpoints.Any(e => e.AddressFamily != AddressFamily.InterNetworkV6))
            throw new ArgumentException("Provide bounded numeric endpoints for both IP families and a finite timeout.");
        return value;
    }
}

public sealed class SocketBoundProbeTransport : IBoundProbeTransport
{
    public async Task<double?> ConnectTcpAsync(IPAddress source, int interfaceIndex, IPEndPoint target, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            using var socket = CreateBoundSocket(source, interfaceIndex, SocketType.Stream, ProtocolType.Tcp);
            var start = Stopwatch.GetTimestamp();
            await socket.ConnectAsync(target, deadline.Token);
            return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
        catch (SocketException) { return null; }
    }
    public async Task<bool> QueryDnsAsync(IPAddress source, int interfaceIndex, IPAddress server, IpFamily family, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            using var socket = CreateBoundSocket(source, interfaceIndex, SocketType.Dgram, ProtocolType.Udp);
            // Connected UDP accepts responses only from this numeric resolver and port.
            await socket.ConnectAsync(new IPEndPoint(server, 53), deadline.Token);
            var query = DnsWire.CreateQuery((ushort)RandomNumberGenerator.GetInt32(ushort.MaxValue + 1), "example.com", family);
            await socket.SendAsync(query.AsMemory(), SocketFlags.None, deadline.Token);
            var response = new byte[4096];
            var count = await socket.ReceiveAsync(response.AsMemory(), SocketFlags.None, deadline.Token);
            return DnsWire.IsValidAnswer(query, response.AsSpan(0, count));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return false; }
        catch (SocketException) { return false; }
    }
    private static Socket CreateBoundSocket(IPAddress source, int interfaceIndex, SocketType type, ProtocolType protocol)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Interface-bound live probes currently require Windows.");
        if (interfaceIndex <= 0) throw new ArgumentOutOfRangeException(nameof(interfaceIndex));
        var socket = new Socket(source.AddressFamily, type, protocol);
        try
        {
            var level = source.AddressFamily == AddressFamily.InterNetwork ? SocketOptionLevel.IP : SocketOptionLevel.IPv6;
            var optionValue = source.AddressFamily == AddressFamily.InterNetwork ? IPAddress.HostToNetworkOrder(interfaceIndex) : interfaceIndex;
            // Windows IP_UNICAST_IF/IPV6_UNICAST_IF share option number 31; .NET has no named member.
            socket.SetSocketOption(level, (SocketOptionName)31, optionValue);
            socket.Bind(new IPEndPoint(source, 0));
            return socket;
        }
        catch { socket.Dispose(); throw; }
    }
}

public static class DnsWire
{
    public static byte[] CreateQuery(ushort transactionId, string name, IpFamily family)
    {
        var labels = name.Split('.');
        if (name.Length > 253 || labels.Any(l => l.Length is < 1 or > 63 || l.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')))
            throw new ArgumentException("Invalid DNS query name.");
        using var data = new MemoryStream();
        data.Write([(byte)(transactionId >> 8), (byte)transactionId, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0]);
        foreach (var label in labels)
        {
            data.WriteByte((byte)label.Length);
            data.Write(System.Text.Encoding.ASCII.GetBytes(label));
        }
        data.Write([0, 0, family == IpFamily.IPv4 ? (byte)1 : (byte)28, 0, 1]);
        return data.ToArray();
    }
    public static bool IsValidAnswer(ReadOnlySpan<byte> query, ReadOnlySpan<byte> response)
    {
        if (query.Length < 17 || response.Length < query.Length || !query[..2].SequenceEqual(response[..2])
            || (response[2] & 0x80) == 0 || (response[2] & 0x7a) != 0 || (response[3] & 0x0f) != 0
            || response[4] != 0 || response[5] != 1 || !query[12..].SequenceEqual(response.Slice(12, query.Length - 12))) return false;
        var answers = BinaryPrimitives.ReadUInt16BigEndian(response[6..8]);
        if (answers == 0 || answers > 128) return false;
        var offset = query.Length;
        var qtype = BinaryPrimitives.ReadUInt16BigEndian(query[^4..^2]);
        for (var i = 0; i < answers; i++)
        {
            if (!SkipName(response, ref offset) || response.Length - offset < 10) return false;
            var type = BinaryPrimitives.ReadUInt16BigEndian(response.Slice(offset, 2));
            var @class = BinaryPrimitives.ReadUInt16BigEndian(response.Slice(offset + 2, 2));
            var length = BinaryPrimitives.ReadUInt16BigEndian(response.Slice(offset + 8, 2));
            offset += 10;
            if (response.Length - offset < length) return false;
            if (type == qtype && @class == 1 && length == (qtype == 1 ? 4 : 16)) return true;
            offset += length;
        }
        return false;
    }
    private static bool SkipName(ReadOnlySpan<byte> response, ref int offset)
    {
        var labels = 0;
        while (offset < response.Length && labels++ < 128)
        {
            var length = response[offset++];
            if (length == 0) return true;
            if ((length & 0xc0) == 0xc0)
            {
                if (offset >= response.Length) return false;
                var pointer = ((length & 0x3f) << 8) | response[offset++];
                return pointer < response.Length;
            }
            if (length > 63 || response.Length - offset < length) return false;
            offset += length;
        }
        return false;
    }
}
