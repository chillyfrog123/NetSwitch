using System.Net;
using NetSwitch.Service;

internal static class NetworkChecks
{
    internal static void Run()
    {
        // A detached phone can disappear from IP Helper before reconciliation runs.
        if (NetworkInterfaces.Lookup(Guid.NewGuid()) != null)
            throw new Exception("Windows resolved an unregistered adapter GUID.");

        Check("192.168.1.123", "192.168.1.0/24", "192.168.2.0/24", true);
        Check("192.168.1.123", "192.168.1.0/24", "192.168.1.128/25", false);
        Check("192.168.1.123", "0.0.0.0/0", "192.168.2.0/24", false);
        Check("2001:db8:1::1", "2001:db8:1::/64", "2001:db8:2::/64", true);
        Check("2001:db8:1::1", "2001:db8:2::/64", "2001:db8:1::/64", false);
        Check("2001:db8:1::1", "2001:db8:1::/64", "2001:db8:1::/80", false);
    }

    private static void Check(string source, string onLink, string viaGateway, bool permitted)
    {
        var exceptions = NetworkGuard.LocalNetworks([IPAddress.Parse(source)],
            [new(IPNetwork.Parse(onLink), true), new(IPNetwork.Parse(viaGateway), false)]);
        if ((exceptions.Length != 0) != permitted)
            throw new Exception($"Unexpected local permit for {source}, on-link {onLink}, gateway route {viaGateway}.");
    }
}
