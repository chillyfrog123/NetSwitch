using System.Net;
using System.Net.Sockets;

namespace NetSwitch.Core;

public static class ProfileValidator
{
    public const int MaximumAdapters = 64;
    public const int MaximumAddressesPerFamily = 16;
    public const int MaximumDnsServersPerFamily = 8;

    public static void Validate(NetworkProfile profile, IReadOnlyCollection<Guid> enrolled)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(enrolled);
        if (profile.Id == Guid.Empty) throw Invalid("A profile ID is required.");
        if (string.IsNullOrWhiteSpace(profile.Name) || profile.Name.Length > 120 || profile.Name.Any(char.IsControl))
            throw Invalid("A profile name must contain 1–120 printable characters.");
        if (profile.Adapters is null || profile.Adapters.Count is < 1 or > MaximumAdapters)
            throw Invalid($"A profile must contain 1–{MaximumAdapters} adapters.");
        var allowed = enrolled.ToHashSet();
        var seen = new HashSet<Guid>();
        foreach (var adapter in profile.Adapters)
        {
            if (adapter is null || adapter.AdapterId == Guid.Empty || !seen.Add(adapter.AdapterId))
                throw Invalid("Profile adapter IDs must be nonempty and unique.");
            if (!allowed.Contains(adapter.AdapterId)) throw Invalid("Every profile adapter must be enrolled.");
            ValidateFamily(adapter.IPv4, IpFamily.IPv4);
            ValidateFamily(adapter.IPv6, IpFamily.IPv6);
        }
        if (!profile.Adapters.Any(adapter => adapter.AdapterId == profile.PreferredAdapterId && adapter.InternetCandidate))
            throw Invalid("The preferred adapter must be a candidate in this profile.");
    }

    private static void ValidateFamily(IpConfiguration configuration, IpFamily family)
    {
        if (configuration is null || !Enum.IsDefined(configuration.Mode)) throw Invalid("An address mode is required.");
        if (configuration.Metric is < 1 or > 9999) throw Invalid("An interface metric must be between 1 and 9999.");
        if (configuration.Addresses is null || configuration.Addresses.Count > MaximumAddressesPerFamily ||
            configuration.DnsServers is null || configuration.DnsServers.Count > MaximumDnsServersPerFamily)
            throw Invalid("The address or DNS list exceeds the supported limit.");
        if (configuration.Mode == AddressMode.Unchanged && (configuration.Addresses.Count != 0 || configuration.DnsServers.Count != 0 || configuration.Gateway is not null))
            throw Invalid("An unchanged family cannot contain address, DNS or gateway changes.");
        if (configuration.Mode == AddressMode.Automatic && (configuration.Addresses.Count != 0 || configuration.Gateway is not null))
            throw Invalid("Automatic addressing cannot also specify static addresses or a gateway.");
        if (configuration.Mode == AddressMode.Static && configuration.Addresses.Count == 0)
            throw Invalid("Static addressing requires at least one address.");

        var addresses = new List<(IPAddress Address, int Prefix)>();
        foreach (var setting in configuration.Addresses)
        {
            if (setting is null || setting.PrefixLength < 1 || setting.PrefixLength > (family == IpFamily.IPv4 ? 32 : 128))
                throw Invalid("An address prefix is outside the family range.");
            var address = Parse(setting.Address, family, false);
            if (addresses.Any(existing => existing.Address.Equals(address))) throw Invalid("Static addresses must be unique.");
            if (family == IpFamily.IPv4 && !IsHostAddress(address, setting.PrefixLength))
                throw Invalid("A static IPv4 address cannot be its subnet or broadcast address.");
            addresses.Add((address, setting.PrefixLength));
        }

        var dns = new HashSet<IPAddress>();
        foreach (var server in configuration.DnsServers)
            if (!dns.Add(Parse(server, family, true))) throw Invalid("DNS servers must be unique.");

        if (configuration.Gateway is not null)
        {
            var gateway = Parse(configuration.Gateway, family, false);
            if (addresses.Any(address => address.Address.Equals(gateway))) throw Invalid("A gateway cannot be the adapter's own address.");
            if (!(family == IpFamily.IPv6 && gateway.IsIPv6LinkLocal) &&
                !addresses.Any(address => SameSubnet(address.Address, gateway, address.Prefix) &&
                    (family != IpFamily.IPv4 || IsHostAddress(gateway, address.Prefix))))
                throw Invalid("A gateway must be on a configured subnet (or an IPv6 link-local gateway).");
        }
    }

    private static IPAddress Parse(string text, IpFamily family, bool allowLoopback)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 45 || text.Any(char.IsWhiteSpace) || text.Contains('%') ||
            !IPAddress.TryParse(text, out var address) || address.AddressFamily !=
                (family == IpFamily.IPv4 ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6))
            throw Invalid($"An address is not a valid {family} literal.");
        if (family == IpFamily.IPv4 && (text.Split('.').Length != 4 || text.Any(character => character != '.' && !char.IsAsciiDigit(character)) || text != address.ToString()))
            throw Invalid("IPv4 literals must use dotted decimal notation.");
        var bytes = address.GetAddressBytes();
        if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) ||
            (!allowLoopback && IPAddress.IsLoopback(address)) || address.IsIPv6Multicast || address.IsIPv4MappedToIPv6 ||
            (family == IpFamily.IPv4 && (bytes[0] >= 224 || bytes[0] == 0)))
            throw Invalid("Unspecified, multicast, reserved or invalid-scope addresses are not supported.");
        return address;
    }

    private static bool SameSubnet(IPAddress first, IPAddress second, int prefix)
    {
        var firstBytes = first.GetAddressBytes(); var secondBytes = second.GetAddressBytes();
        for (var index = 0; prefix > 0; index++, prefix -= 8)
        {
            var mask = (byte)(0xff << (8 - Math.Min(8, prefix)));
            if ((firstBytes[index] & mask) != (secondBytes[index] & mask)) return false;
        }
        return true;
    }

    private static bool IsHostAddress(IPAddress address, int prefix)
    {
        if (prefix >= 31) return true;
        var bytes = address.GetAddressBytes();
        var value = ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
        var mask = uint.MaxValue >> prefix;
        return (value & mask) != 0 && (value & mask) != mask;
    }

    private static ArgumentException Invalid(string message) => new(message, "profile");
}
