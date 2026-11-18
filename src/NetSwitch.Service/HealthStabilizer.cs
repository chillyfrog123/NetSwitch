using NetSwitch.Core;

namespace NetSwitch.Service;

/// <summary>Three failures to leave a route; two successes to recover it. Each family and DNS are independent.</summary>
public sealed class HealthStabilizer
{
    private sealed class Signal
    {
        public int Good;
        public int Bad;
        public bool Healthy;
        public bool Observe(bool good)
        {
            Good = good ? Math.Min(Good + 1, 2) : 0;
            Bad = good ? 0 : Math.Min(Bad + 1, 3);
            if (Good >= 2) Healthy = true;
            if (Bad >= 3) Healthy = false;
            return Healthy;
        }
    }
    private readonly Dictionary<(Guid, IpFamily), (Signal Reachable, Signal Dns)> _signals = [];
    public HealthSample Observe(HealthSample sample)
    {
        var key = (sample.AdapterId, sample.Family);
        if (!_signals.TryGetValue(key, out var state)) _signals[key] = state = (new(), new());
        return sample with { Reachable = state.Reachable.Observe(sample.Reachable), DnsHealthy = state.Dns.Observe(sample.DnsHealthy) };
    }
    public void Reset() => _signals.Clear();
}
