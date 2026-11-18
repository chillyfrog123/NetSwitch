using NetSwitch.Core;
using NetSwitch.Service;
using Xunit;

namespace NetSwitch.IntegrationTests;

public sealed class HealthStabilizerTests
{
    [Fact]
    public void Two_successes_recover_three_failures_demote_and_families_are_independent()
    {
        var tracker = new HealthStabilizer();
        var sample = new HealthSample(Guid.NewGuid(), IpFamily.IPv4, true, true, 10, DateTimeOffset.UtcNow);
        Assert.False(tracker.Observe(sample).Reachable);
        Assert.True(tracker.Observe(sample).Reachable);
        Assert.True(tracker.Observe(sample with { Reachable = false }).Reachable);
        Assert.True(tracker.Observe(sample with { Reachable = false }).Reachable);
        Assert.False(tracker.Observe(sample with { Reachable = false }).Reachable);
        Assert.False(tracker.Observe(sample with { Family = IpFamily.IPv6 }).Reachable);
        Assert.True(tracker.Observe(sample).DnsHealthy);
        Assert.True(tracker.Observe(sample).Reachable);
    }

    [Fact]
    public void Dns_only_failure_does_not_mark_transport_failed()
    {
        var tracker = new HealthStabilizer();
        var sample = new HealthSample(Guid.NewGuid(), IpFamily.IPv4, true, true, 10, DateTimeOffset.UtcNow);
        tracker.Observe(sample); tracker.Observe(sample);
        var dnsFailure = sample with { DnsHealthy = false };
        tracker.Observe(dnsFailure); tracker.Observe(dnsFailure);
        var observed = tracker.Observe(dnsFailure);
        Assert.True(observed.Reachable);
        Assert.False(observed.DnsHealthy);
    }
}
