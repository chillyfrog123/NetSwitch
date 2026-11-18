using System.Net;
using System.Text.Json;
using NetSwitch.Core;

namespace NetSwitch.Networking;

/// <summary>Readback verification always runs. Internet reachability is required only by the profile.</summary>
public sealed class NativeProfileVerifier(INetworkBackend backend, IConnectivityProbe? probe = null) : IProfileVerifier
{
    public async Task VerifyAsync(NetworkProfile profile, CancellationToken cancellationToken)
    {
        Exception? last = null;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            try
            {
                await VerifyOnceAsync(profile, cancellationToken);
                return;
            }
            catch (InvalidOperationException exception)
            {
                last = exception;
                if (attempt < 7) await Task.Delay(TimeSpan.FromMilliseconds(750), cancellationToken);
            }
        }
        throw new InvalidOperationException("Profile native configuration did not verify.", last);
    }

    private async Task VerifyOnceAsync(NetworkProfile profile, CancellationToken cancellationToken)
    {
        var snapshots = await backend.CaptureAsync(profile.Adapters.Select(a => a.AdapterId).ToArray(), cancellationToken);
        foreach (var configuration in profile.Adapters)
        {
            var snapshot = snapshots.SingleOrDefault(s => s.AdapterId == configuration.AdapterId) ?? throw new InvalidOperationException("Adapter readback is missing.");
            var native = JsonSerializer.Deserialize<NativeAdapterState>(snapshot.Payload, WindowsNetworkBackend.JsonOptions) ?? throw new InvalidOperationException("Adapter readback is malformed.");
            Check(configuration.IPv4, native, IpFamily.IPv4);
            Check(configuration.IPv6, native, IpFamily.IPv6);
        }
        if (!profile.RequireInternet) return;
        if (probe is null) throw new InvalidOperationException("This profile requires an internet probe.");
        var adapters = await backend.DiscoverAsync(cancellationToken);
        var families = Enum.GetValues<IpFamily>().Where(f => profile.Adapters.Any(a =>
            a.InternetCandidate && (f == IpFamily.IPv4 ? a.IPv4.Mode : a.IPv6.Mode) != AddressMode.Unchanged)).ToArray();
        if (families.Length == 0) families = Enum.GetValues<IpFamily>();
        foreach (var family in families)
        {
            var success = false;
            foreach (var configured in profile.Adapters.Where(a => a.InternetCandidate))
            {
                var adapter = adapters.SingleOrDefault(a => a.Id == configured.AdapterId);
                if (adapter is null) continue;
                var sample = await probe.ProbeAsync(adapter, family, cancellationToken);
                if (sample.Reachable && sample.DnsHealthy) { success = true; break; }
            }
            if (!success) throw new InvalidOperationException($"No managed adapter passes {family} reachability and DNS checks.");
        }
    }
    private static void Check(IpConfiguration requested, NativeAdapterState adapter, IpFamily family)
    {
        if (requested.Mode == AddressMode.Unchanged) return;
        var state = adapter.Families.SingleOrDefault(f => f.Family == family.ToString()) ?? throw new InvalidOperationException($"{family} is unavailable.");
        if (requested.Mode == AddressMode.Automatic && state.Dhcp != "Enabled") throw new InvalidOperationException("Automatic addressing was not enabled.");
        if (requested.Mode == AddressMode.Static)
        {
            if (state.Dhcp != "Disabled") throw new InvalidOperationException("Static addressing did not disable DHCP.");
            foreach (var address in requested.Addresses)
                if (!state.Addresses.Any(a => SameIp(a.Address, address.Address) && a.PrefixLength == address.PrefixLength))
                    throw new InvalidOperationException("A static address failed readback.");
        }
        if (requested.Gateway is not null && !state.DefaultRoutes.Any(r => SameIp(r.NextHop, requested.Gateway)))
            throw new InvalidOperationException("The default gateway failed readback.");
        // The routing policy subsequently normalizes metrics; the requested configuration metric
        // cannot remain authoritative after failover/failback. Native route mutation checks its own readback.
        if (state.AutomaticMetric != "Disabled") throw new InvalidOperationException("Automatic metric was not disabled.");
        if (requested.DnsServers.Count > 0 && (state.DnsAutomatic || !requested.DnsServers.SequenceEqual(state.DnsServers, IpAddressComparer.Instance)))
            throw new InvalidOperationException("The configured DNS list failed readback.");
        if (requested.DnsServers.Count == 0 && !state.DnsAutomatic) throw new InvalidOperationException("Automatic DNS failed readback.");
    }
    private static bool SameIp(string left, string right) => IPAddress.TryParse(left, out var a) && IPAddress.TryParse(right, out var b) && a.Equals(b);
    private sealed class IpAddressComparer : IEqualityComparer<string>
    {
        public static IpAddressComparer Instance { get; } = new();
        public bool Equals(string? x, string? y) => x is not null && y is not null && SameIp(x, y);
        public int GetHashCode(string obj) => IPAddress.Parse(obj).GetHashCode();
    }
}
