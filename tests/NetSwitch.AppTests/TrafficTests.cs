using NetSwitch.App;
using NetSwitch.Core;
using Xunit;

namespace NetSwitch.AppTests;

public sealed class TrafficTests
{
    private static readonly Guid AdapterId = Guid.NewGuid();
    private static AdapterInfo Adapter(long received, long sent) => new(AdapterId, "Test", "Test", true, [], [], received, sent);

    [Fact]
    public void Rates_use_counter_deltas_and_monotonic_elapsed_seconds()
    {
        var tracker = new TrafficTracker(frequency: 1000);
        tracker.Observe([Adapter(1000, 500)], 10000);
        Assert.Null(tracker.Read(AdapterId).ReceivedBytesPerSecond);
        tracker.Observe([Adapter(11000, 5500)], 15000);
        Assert.Equal(2000, tracker.Read(AdapterId).ReceivedBytesPerSecond);
        Assert.Equal(1000, tracker.Read(AdapterId).SentBytesPerSecond);
    }

    [Fact]
    public void Reset_never_produces_negative_rates_and_resumes_from_new_baseline()
    {
        var tracker = new TrafficTracker(frequency: 1000);
        tracker.Observe([Adapter(10000, 5000)], 0);
        tracker.Observe([Adapter(12000, 6000)], 5000);
        tracker.Observe([Adapter(0, 0)], 10000);
        Assert.Null(tracker.Read(AdapterId).ReceivedBytesPerSecond);
        Assert.Empty(tracker.Read(AdapterId).Points);
        tracker.Observe([Adapter(5000, 1000)], 15000);
        Assert.Equal(1000, tracker.Read(AdapterId).ReceivedBytesPerSecond);
        Assert.Equal(200, tracker.Read(AdapterId).SentBytesPerSecond);
    }

    [Fact]
    public void A_disappearing_adapter_or_long_gap_starts_a_fresh_baseline()
    {
        var tracker = new TrafficTracker(frequency: 1000);
        tracker.Observe([Adapter(1000, 1000)], 0);
        tracker.Observe([Adapter(2000, 2000)], 5000);
        tracker.Observe([Adapter(3000, 3000)], 70000);
        Assert.Null(tracker.Read(AdapterId).ReceivedBytesPerSecond);
        tracker.Observe([], 75000);
        tracker.Observe([Adapter(4000, 4000)], 80000);
        Assert.Null(tracker.Read(AdapterId).ReceivedBytesPerSecond);
    }

    [Fact]
    public void Observed_uptime_filters_by_adapter_and_keeps_families_independent()
    {
        var now = DateTimeOffset.UtcNow;
        HistoryPoint[] points = [
            new(now, AdapterId, 0, 0, null, true, false),
            new(now.AddSeconds(5), AdapterId, 0, 0, null, true, true),
            new(now, Guid.NewGuid(), 0, 0, null, false, false)
        ];
        Assert.Equal((2, 2), TrafficTracker.ObservedUptime(points, AdapterId, IpFamily.IPv4));
        Assert.Equal((1, 2), TrafficTracker.ObservedUptime(points, AdapterId, IpFamily.IPv6));
        Assert.Equal((0, 0), TrafficTracker.ObservedUptime([], AdapterId, IpFamily.IPv4));
    }
}
