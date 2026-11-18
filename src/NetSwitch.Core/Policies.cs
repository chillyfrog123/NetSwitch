namespace NetSwitch.Core;

public static class ProfileCycler
{
    public static NetworkProfile? Next(IReadOnlyList<NetworkProfile> profiles, Guid currentId)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        profiles = profiles.Where(profile => profile.IsFavorite).ToArray();
        for (var index = 0; index < profiles.Count; index++)
            if (profiles[index].Id == currentId) return profiles[(index + 1) % profiles.Count];
        return profiles.Count == 0 ? null : profiles[0];
    }
}
public static class RouteSelector
{
    public static RouteSelection Select(Guid preferred, IReadOnlyCollection<Guid> candidates, IReadOnlyList<HealthSample> health, IpFamily family)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(health);
        if (!Enum.IsDefined(family) || preferred == Guid.Empty || !candidates.Contains(preferred) || candidates.Any(id => id == Guid.Empty))
            throw new ArgumentException("The preferred adapter must be a nonempty candidate and the family must be valid.");
        var now = DateTimeOffset.UtcNow;
        var latest = health.Where(sample => sample is not null && sample.Family == family && candidates.Contains(sample.AdapterId))
            .GroupBy(sample => sample.AdapterId).Select(group => group.OrderByDescending(sample => sample.Timestamp).First());
        var healthy = latest.Where(sample => sample.Reachable && sample.DnsHealthy &&
            sample.Timestamp >= now.AddMinutes(-2) && sample.Timestamp <= now.AddSeconds(5) &&
            (sample.LatencyMs is null || (double.IsFinite(sample.LatencyMs.Value) && sample.LatencyMs.Value >= 0))).ToArray();
        if (healthy.Any(sample => sample.AdapterId == preferred)) return new(family, preferred, "Preferred adapter is healthy");
        var backup = healthy.OrderBy(sample => sample.LatencyMs ?? double.MaxValue).ThenBy(sample => sample.AdapterId).FirstOrDefault();
        return backup is null ? new(family, preferred, "All candidates unavailable; retaining manual preference") :
            new(family, backup.AdapterId, "Lowest latency healthy candidate");
    }
}
public static class AdaptiveMonitor
{
    public static TimeSpan GetDelay(int stableSamples, bool anyFailure)
        => TimeSpan.FromSeconds(anyFailure ? 2 : stableSamples >= 6 ? 30 : 5);
}
