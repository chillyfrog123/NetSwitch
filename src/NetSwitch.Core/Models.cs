namespace NetSwitch.Core;

public enum IpFamily { IPv4, IPv6 }
public enum AddressMode { Unchanged, Automatic, Static }
public sealed record IpAddressSetting(string Address, int PrefixLength);
public sealed record IpConfiguration(
    AddressMode Mode,
    IReadOnlyList<IpAddressSetting> Addresses,
    IReadOnlyList<string> DnsServers,
    string? Gateway = null,
    int Metric = 25);
public sealed record AdapterConfiguration(Guid AdapterId, IpConfiguration IPv4, IpConfiguration IPv6,
    bool InternetCandidate = true);
public sealed record NetworkProfile(Guid Id, string Name, bool IsFavorite, Guid PreferredAdapterId,
    IReadOnlyList<AdapterConfiguration> Adapters, bool RequireInternet = false);
public sealed record AdapterInfo(Guid Id, string Name, string Description, bool IsUp,
    IReadOnlyList<string> Addresses, IReadOnlyList<string> Gateways,
    long ReceivedBytes, long SentBytes, int IPv4Index = 0, int IPv6Index = 0);
public sealed record HealthSample(Guid AdapterId, IpFamily Family, bool Reachable, bool DnsHealthy,
    double? LatencyMs, DateTimeOffset Timestamp, string? Error = null);
public sealed record AdapterSnapshot(Guid AdapterId, string Payload);
public sealed record PendingTransaction(Guid Id, Guid ProfileId, DateTimeOffset CreatedAt,
    IReadOnlyList<AdapterSnapshot> Snapshots);
public sealed record RouteSelection(IpFamily Family, Guid AdapterId, string Reason);
public sealed record HistoryPoint(DateTimeOffset Timestamp, Guid AdapterId, long ReceivedBytes,
    long SentBytes, double? LatencyMs, bool IPv4Healthy, bool IPv6Healthy);

public interface INetworkBackend
{
    Task<IReadOnlyList<AdapterInfo>> DiscoverAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<AdapterSnapshot>> CaptureAsync(IReadOnlyCollection<Guid> adapterIds, CancellationToken cancellationToken);
    Task ApplyConfigurationAsync(AdapterConfiguration configuration, CancellationToken cancellationToken);
    Task SetPreferredRoutesAsync(IpFamily family, Guid preferredAdapterId,
        IReadOnlyCollection<Guid> managedAdapterIds, CancellationToken cancellationToken);
    Task RestoreAsync(IReadOnlyList<AdapterSnapshot> snapshots, CancellationToken cancellationToken);
}
public interface ITransactionJournal
{
    Task<PendingTransaction?> ReadPendingAsync(CancellationToken cancellationToken);
    Task WritePendingAsync(PendingTransaction transaction, CancellationToken cancellationToken);
    Task ClearPendingAsync(CancellationToken cancellationToken);
}
public interface IProfileVerifier
{
    Task VerifyAsync(NetworkProfile profile, CancellationToken cancellationToken);
}
public interface IConnectivityProbe
{
    Task<HealthSample> ProbeAsync(AdapterInfo adapter, IpFamily family, CancellationToken cancellationToken);
}
