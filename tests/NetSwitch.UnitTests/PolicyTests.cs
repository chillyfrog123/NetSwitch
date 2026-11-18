using NetSwitch.Core;
using Xunit;

namespace NetSwitch.UnitTests;

public sealed class PolicyTests
{
    private static readonly Guid First = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Second = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Third = Guid.Parse("33333333-3333-3333-3333-333333333333");

    [Fact]
    public void ValidationAcceptsDualStackProfile()
    {
        var profile = Profile() with { Adapters = [new(First,
            new(AddressMode.Static, [new("192.168.20.10", 24)], ["1.1.1.1"], "192.168.20.1"),
            new(AddressMode.Static, [new("2001:db8:1::10", 64)], ["2606:4700:4700::1111"], "fe80::1"))] };
        ProfileValidator.Validate(profile, [First]);
    }

    [Fact]
    public void ValidationRejectsUnenrolledAndDuplicateAdapters()
    {
        Assert.Throws<ArgumentException>(() => ProfileValidator.Validate(Profile(), [Second]));
        var profile = Profile();
        Assert.Throws<ArgumentException>(() => ProfileValidator.Validate(profile with { Adapters = [profile.Adapters[0], profile.Adapters[0]] }, [First]));
    }

    [Fact]
    public void ValidationRequiresPreferredCandidateInsideProfile()
    {
        Assert.Throws<ArgumentException>(() => ProfileValidator.Validate(Profile() with { PreferredAdapterId = Second }, [First, Second]));
        Assert.Throws<ArgumentException>(() => ProfileValidator.Validate(Profile() with { Adapters = [Adapter(First) with { InternetCandidate = false }] }, [First]));
    }

    [Theory]
    [InlineData("10.0.0.5", 33, "10.0.0.1")]
    [InlineData("2001:db8::5", 24, null)]
    [InlineData("10.0.0.0", 24, "10.0.0.1")]
    [InlineData("10.0.0.255", 24, "10.0.0.1")]
    [InlineData("10.0.0.5", 24, "10.1.0.1")]
    [InlineData("10.0.0.5", 24, "2001:db8::1")]
    [InlineData("127.0.0.1", 8, null)]
    [InlineData("224.0.0.1", 24, null)]
    [InlineData("0.0.0.0", 0, null)]
    [InlineData("010.0.0.5", 24, null)]
    public void ValidationRejectsInvalidStaticAddressOrGateway(string address, int prefix, string? gateway)
    {
        var profile = Profile() with { Adapters = [Adapter(First) with { IPv4 = new(AddressMode.Static, [new(address, prefix)], [], gateway) }] };
        Assert.Throws<ArgumentException>(() => ProfileValidator.Validate(profile, [First]));
    }

    [Fact]
    public void ValidationRejectsMalformedNameDnsMetricAndUnchangedSettings()
    {
        Assert.Throws<ArgumentException>(() => ProfileValidator.Validate(Profile() with { Name = "bad\nname" }, [First]));
        foreach (var config in new[] {
            new IpConfiguration(AddressMode.Automatic, [], ["resolver.example"]),
            new IpConfiguration(AddressMode.Automatic, [], ["::1"]),
            new IpConfiguration(AddressMode.Automatic, [], [], Metric: 0),
            new IpConfiguration(AddressMode.Static, [], []),
            new IpConfiguration(AddressMode.Unchanged, [], ["1.1.1.1"]),
            new IpConfiguration(AddressMode.Automatic, [new("10.0.0.2", 24)], []) })
            Assert.Throws<ArgumentException>(() => ProfileValidator.Validate(Profile() with { Adapters = [Adapter(First) with { IPv4 = config }] }, [First]));
    }

    [Fact]
    public void CyclerWrapsAndHandlesMissingSelectionAndEmptyList()
    {
        var first = Profile() with { IsFavorite = true }; var second = Profile() with { Id = Guid.NewGuid(), IsFavorite = true };
        Assert.Same(second, ProfileCycler.Next([first, second], first.Id));
        Assert.Same(first, ProfileCycler.Next([first, second], second.Id));
        Assert.Same(first, ProfileCycler.Next([first, second], Guid.NewGuid()));
        Assert.Null(ProfileCycler.Next([], first.Id));
    }

    [Fact]
    public void HealthyPreferredWinsEvenWhenBackupFaster()
    {
        var result = RouteSelector.Select(First, [First, Second], [Sample(First, 50), Sample(Second, 1)], IpFamily.IPv4);
        Assert.Equal(First, result.AdapterId);
    }

    [Fact]
    public void FailedDnsTriggersLowestLatencyHealthyBackup()
    {
        var result = RouteSelector.Select(First, [First, Second, Third],
            [Sample(First, 1) with { DnsHealthy = false }, Sample(Second, 30), Sample(Third, 5)], IpFamily.IPv4);
        Assert.Equal(Third, result.AdapterId);
    }

    [Fact]
    public void FamiliesRemainIndependentAndAllFailedReturnsPreferred()
    {
        var samples = new[] { Sample(First, 1) with { Reachable = false }, Sample(Second, 2) with { Family = IpFamily.IPv6 } };
        Assert.Equal(First, RouteSelector.Select(First, [First, Second], samples, IpFamily.IPv4).AdapterId);
        Assert.Equal(Second, RouteSelector.Select(First, [First, Second], samples, IpFamily.IPv6).AdapterId);
    }

    [Fact]
    public void NewestFailureOverridesOlderSuccessAndStaleSuccessIsIgnored()
    {
        var result = RouteSelector.Select(First, [First, Second, Third],
            [Sample(First, 1) with { Timestamp = DateTimeOffset.UtcNow.AddSeconds(-10) }, Sample(First, 1) with { Reachable = false },
                Sample(Second, 2) with { Timestamp = DateTimeOffset.UtcNow.AddMinutes(-5) }, Sample(Third, 9)], IpFamily.IPv4);
        Assert.Equal(Third, result.AdapterId);
    }

    [Fact]
    public void RouteSelectionRejectsPreferredOutsideCandidates()
        => Assert.Throws<ArgumentException>(() => RouteSelector.Select(First, [Second], [], IpFamily.IPv4));

    [Theory]
    [InlineData(0, false, 5)]
    [InlineData(1, false, 5)]
    [InlineData(6, false, 30)]
    [InlineData(100, false, 30)]
    [InlineData(100, true, 2)]
    public void CadenceRespondsToFailuresAndSettlesAfterStability(int stable, bool failure, int seconds)
        => Assert.Equal(TimeSpan.FromSeconds(seconds), AdaptiveMonitor.GetDelay(stable, failure));

    internal static AdapterConfiguration Adapter(Guid id) => new(id, new(AddressMode.Automatic, [], []), new(AddressMode.Unchanged, [], []));
    internal static NetworkProfile Profile() => new(Guid.NewGuid(), "Home", false, First, [Adapter(First)]);
    private static HealthSample Sample(Guid id, double latency) => new(id, IpFamily.IPv4, true, true, latency, DateTimeOffset.UtcNow);
}
