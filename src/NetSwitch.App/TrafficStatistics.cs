using System.Diagnostics;
using NetSwitch.Core;

namespace NetSwitch.App;

public sealed record TrafficPoint(double Seconds, double ReceivedBytesPerSecond, double SentBytesPerSecond);
public sealed record TrafficReading(double? ReceivedBytesPerSecond, double? SentBytesPerSecond, IReadOnlyList<TrafficPoint> Points);

/// <summary>Computes rates only from monotonic time. Counter resets establish a new baseline.</summary>
public sealed class TrafficTracker(long frequency = 0)
{
    private sealed class Baseline(long received, long sent, long ticks)
    {
        public long Received = received;
        public long Sent = sent;
        public long Ticks = ticks;
        public TrafficReading Reading = new(null, null, []);
        public readonly List<TrafficPoint> Points = [];
    }
    private readonly long _frequency = frequency > 0 ? frequency : Stopwatch.Frequency;
    private readonly Dictionary<Guid, Baseline> _baselines = [];

    public void Observe(IReadOnlyList<AdapterInfo> adapters, long monotonicTicks)
    {
        foreach (var adapter in adapters)
        {
            if (!_baselines.TryGetValue(adapter.Id, out var previous))
            {
                _baselines[adapter.Id] = new(adapter.ReceivedBytes, adapter.SentBytes, monotonicTicks);
                continue;
            }
            double elapsed = (monotonicTicks - previous.Ticks) / (double)_frequency;
            bool reset = adapter.ReceivedBytes < previous.Received || adapter.SentBytes < previous.Sent ||
                         adapter.ReceivedBytes < 0 || adapter.SentBytes < 0;
            if (elapsed < 1 && !reset) continue;
            if (reset || elapsed <= 0 || elapsed > 60)
            {
                previous.Points.Clear();
                previous.Reading = new(null, null, []);
            }
            else
            {
                double received = (adapter.ReceivedBytes - previous.Received) / elapsed;
                double sent = (adapter.SentBytes - previous.Sent) / elapsed;
                previous.Points.Add(new(monotonicTicks / (double)_frequency, received, sent));
                if (previous.Points.Count > 120) previous.Points.RemoveAt(0);
                previous.Reading = new(received, sent, previous.Points.ToArray());
            }
            previous.Received = adapter.ReceivedBytes;
            previous.Sent = adapter.SentBytes;
            previous.Ticks = monotonicTicks;
        }
        foreach (var absent in _baselines.Keys.Where(id => adapters.All(a => a.Id != id)).ToArray()) _baselines.Remove(absent);
    }

    public TrafficReading Read(Guid adapterId) => _baselines.TryGetValue(adapterId, out var value) ? value.Reading : new(null, null, []);

    public static (int Healthy, int Total) ObservedUptime(IEnumerable<HistoryPoint> history, Guid adapter, IpFamily family)
    {
        var samples = history.Where(h => h.AdapterId == adapter).ToArray();
        return (samples.Count(h => family == IpFamily.IPv4 ? h.IPv4Healthy : h.IPv6Healthy), samples.Length);
    }
}
