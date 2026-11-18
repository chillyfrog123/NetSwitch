using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using NetSwitch.Core;
using NetSwitch.IPC;
using NetSwitch.Storage;

namespace NetSwitch.Service;

/// <summary>Serializes commands, boot recovery and monitoring so enrollment cannot race a mutation.</summary>
public sealed class ServiceEngine
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly INetworkBackend _backend;
    private readonly IConnectivityProbe _probe;
    private readonly SqliteStore _store;
    private readonly ProfileApplier _applier;
    private readonly HealthStabilizer _stabilizer = new();
    private readonly bool _simulation;
    private HashSet<Guid> _enrolled = [];
    private HashSet<string> _controllers = [];
    private IReadOnlyList<HealthSample> _health = [];
    private IReadOnlyList<RouteSelection> _routes = [];
    private NetworkProfile? _active;
    private string? _warning;
    private bool _blocked;
    private int _stableSamples;
    private DateTimeOffset _lastHistory = DateTimeOffset.MinValue;
    private DateTimeOffset _lastRouteReconcile = DateTimeOffset.MinValue;
    private HashSet<Guid> _deferredAdapters = [];

    public ServiceEngine(INetworkBackend backend, IConnectivityProbe probe, IProfileVerifier verifier,
        SqliteStore store, bool simulation)
    {
        _backend = backend; _probe = probe; _store = store; _simulation = simulation;
        _applier = new(backend, store, verifier);
    }

    public bool IsEnrolled(Guid id) => Volatile.Read(ref _enrolled).Contains(id);
    public bool IsController(string sid) => Volatile.Read(ref _controllers).Contains(sid);

    public async Task InitializeAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await _store.InitializeAsync(ct);
            await RefreshAuthorizationAsync(ct);
            try
            {
                await _applier.RecoverPendingAsync(ct);
                var selected = await _store.GetSelectedProfileAsync(ct);
                var profile = (await _store.GetProfilesAsync(ct)).FirstOrDefault(p => p.Id == selected);
                if (profile is not null)
                {
                    ProfileValidator.Validate(profile, _enrolled);
                    var present = (await _backend.DiscoverAsync(ct)).Select(a => a.Id).ToHashSet();
                    _deferredAdapters = profile.Adapters.Select(a => a.AdapterId).Where(id => !present.Contains(id)).ToHashSet();
                    var available = profile.Adapters.Where(a => present.Contains(a.AdapterId)).ToArray();
                    var preferred = available.FirstOrDefault(a => a.AdapterId == profile.PreferredAdapterId)
                        ?? available.FirstOrDefault(a => a.InternetCandidate);
                    if (preferred is not null)
                        await _applier.ApplyAsync(profile with { Adapters = available, PreferredAdapterId = preferred.AdapterId }, _enrolled, ct);
                    else if (available.Length > 0)
                        await _applier.ApplyConfigurationsOnlyAsync(profile with
                        {
                            Adapters = available.Select((a, index) => index == 0 ? a with { InternetCandidate = true } : a).ToArray(),
                            PreferredAdapterId = available[0].AdapterId,
                            RequireInternet = false
                        }, _enrolled, ct);
                    _active = profile;
                    if (_deferredAdapters.Count > 0) _warning = "Some profile adapters are absent; monitoring available backups and deferring their configuration until reconnection.";
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _blocked = await _store.ReadPendingAsync(ct) is not null;
                _warning = "Startup recovery/profile restore failed: " + ex.Message;
            }
        }
        finally { _gate.Release(); }
    }

    private async Task RefreshAuthorizationAsync(CancellationToken ct)
    {
        Volatile.Write(ref _enrolled, (await _store.GetEnrolledAsync(ct)).ToHashSet());
        Volatile.Write(ref _controllers, (await _store.GetControllersAsync(ct)).ToHashSet(StringComparer.Ordinal));
    }

    public async Task<ServiceResponse> HandleAsync(ServiceRequest request, ClientIdentity identity, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!identity.IsLocal) throw new UnauthorizedAccessException("Remote access is not permitted.");
            bool admin = identity.IsAdministrator;
            bool controller = admin || IsController(identity.Sid) || (_simulation && identity.IsController);
            if (request.Command != "status" && !controller)
                throw new UnauthorizedAccessException("An administrator must authorize this account as a controller.");
            if (request.Command is "enroll-adapter" or "authorize-controller" && !admin)
                throw new UnauthorizedAccessException("This action requires an elevated administrator.");
            if (request.Command != "status" && (_blocked || await _store.ReadPendingAsync(ct) is not null))
                throw new InvalidOperationException("A rollback journal requires recovery. Correct the underlying fault and restart the service.");

            switch (request.Command)
            {
                case "status": break;
                case "save-profile":
                {
                    var profile = request.Profile ?? throw new ArgumentException("A profile is required.");
                    ProfileValidator.Validate(profile, _enrolled);
                    var known = (await _backend.DiscoverAsync(ct)).Select(a => a.Id).ToHashSet();
                    if (profile.Adapters.Any(a => !known.Contains(a.AdapterId)))
                        throw new ArgumentException("A profile adapter is no longer present.");
                    if (_active?.Id == profile.Id)
                    {
                        var previous = _active;
                        try { await _applier.ApplyAsync(profile, _enrolled, token => _store.SaveProfileAsync(profile, token), ct); }
                        catch { await _store.SaveProfileAsync(previous, CancellationToken.None); throw; }
                        _active = profile;
                        ResetMonitoring();
                    }
                    else await _store.SaveProfileAsync(profile, ct);
                    break;
                }
                case "delete-profile":
                    await _store.DeleteProfileAsync(RequiredId(request), ct); break;
                case "select-profile":
                    await SelectAsync(RequiredId(request), ct); break;
                case "cycle-favorites":
                {
                    var next = ProfileCycler.Next(await _store.GetProfilesAsync(ct), await _store.GetSelectedProfileAsync(ct) ?? Guid.Empty);
                    if (next is not null) await SelectAsync(next.Id, ct);
                    break;
                }
                case "enroll-adapter":
                {
                    var id = RequiredId(request);
                    if (!(await _backend.DiscoverAsync(ct)).Any(a => a.Id == id)) throw new ArgumentException("Unknown adapter.");
                    await _store.SetEnrollmentAsync(id, request.Enabled ?? throw new ArgumentException("Enabled is required."), ct);
                    await RefreshAuthorizationAsync(ct); break;
                }
                case "authorize-controller":
                    await _store.SetControllerAsync(request.Text ?? throw new ArgumentException("A Windows SID is required."),
                        request.Enabled ?? throw new ArgumentException("Enabled is required."), ct);
                    await RefreshAuthorizationAsync(ct); break;
                default: throw new ArgumentException("Unknown service command.");
            }
            if (request.Command != "status") _warning = null;
            return new(true, null, await StatusAsync(ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _warning = ex.Message;
            _blocked = await _store.ReadPendingAsync(CancellationToken.None) is not null;
            return new(false, ex.Message, null);
        }
        finally { _gate.Release(); }
    }

    private static Guid RequiredId(ServiceRequest request) => request.Id is { } id && id != Guid.Empty
        ? id : throw new ArgumentException("A valid ID is required.");

    private async Task SelectAsync(Guid id, CancellationToken ct)
    {
        var profile = (await _store.GetProfilesAsync(ct)).FirstOrDefault(p => p.Id == id)
            ?? throw new ArgumentException("Profile was not found.");
        var previous = await _store.GetSelectedProfileAsync(ct);
        try { await _applier.ApplyAsync(profile, _enrolled, token => _store.SetSelectedProfileAsync(id, token), ct); }
        catch { await _store.SetSelectedProfileAsync(previous, CancellationToken.None); throw; }
        _active = profile;
        ResetMonitoring();
    }

    private void ResetMonitoring()
    {
        _stabilizer.Reset(); _health = []; _routes = []; _stableSamples = 0; _deferredAdapters = [];
    }

    private async Task<ServiceStatus> StatusAsync(CancellationToken ct) => new(
        _simulation, await _backend.DiscoverAsync(ct), await _store.GetProfilesAsync(ct),
        _enrolled.Order().ToArray(), await _store.GetSelectedProfileAsync(ct), _health, _routes,
        await _store.GetHistoryAsync(240, ct), _warning);

    public async Task<TimeSpan> MonitorOnceAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var adapters = await _backend.DiscoverAsync(ct);
            var profile = _active;
            if (profile is null || _blocked) return TimeSpan.FromSeconds(5);
            var returning = profile.Adapters.Where(a => _deferredAdapters.Contains(a.AdapterId) && adapters.Any(info => info.Id == a.AdapterId)).ToArray();
            foreach (var adapter in returning)
            {
                // Restore only the previously absent adapter; preserve every working backup's IP/DNS.
                await _applier.ApplyConfigurationsOnlyAsync(profile with
                {
                    Adapters = [adapter with { InternetCandidate = true }],
                    PreferredAdapterId = adapter.AdapterId,
                    RequireInternet = false
                }, _enrolled, ct);
                _deferredAdapters.Remove(adapter.AdapterId);
            }
            var candidates = profile.Adapters.Where(a => a.InternetCandidate && IsEnrolled(a.AdapterId)).Select(a => a.AdapterId).ToHashSet();
            var samples = new ConcurrentBag<HealthSample>();
            var jobs = adapters.Where(a => candidates.Contains(a.Id)).SelectMany(a => Enum.GetValues<IpFamily>().Select(f => (Adapter: a, Family: f)));
            await Parallel.ForEachAsync(jobs, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (job, token) =>
            {
                try { samples.Add(await _probe.ProbeAsync(job.Adapter, job.Family, token)); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                { samples.Add(new(job.Adapter.Id, job.Family, false, false, null, DateTimeOffset.UtcNow, ex.Message)); }
            });
            _health = samples.OrderBy(s => s.AdapterId).ThenBy(s => s.Family).ToArray();
            var confirmed = _health.Select(_stabilizer.Observe).ToList();
            foreach (var missing in candidates.Where(id => !adapters.Any(a => a.Id == id)))
                foreach (var family in Enum.GetValues<IpFamily>())
                    confirmed.Add(_stabilizer.Observe(new(missing, family, false, false, null, DateTimeOffset.UtcNow, "Adapter is missing.")));
            var planned = Enum.GetValues<IpFamily>()
                .Where(f => adapters.Any(a => candidates.Contains(a.Id) && a.Gateways.Any(g => IsFamily(g, f))))
                .Select(f => RouteSelector.Select(profile.PreferredAdapterId, candidates, confirmed, f)).ToArray();
            bool changed = planned.Any(route => !_routes.Any(old => old.Family == route.Family && old.AdapterId == route.AdapterId));
            var presentIds = adapters.Select(a => a.Id).ToHashSet();
            var applicable = planned.Where(r => presentIds.Contains(r.AdapterId)).ToArray();
            if (applicable.Length > 0 && (changed || DateTimeOffset.UtcNow - _lastRouteReconcile >= TimeSpan.FromSeconds(60)))
            {
                // A physically removed preferred or LAN-only adapter must not prevent backup routing.
                // Keep the user's original preference in policy/state; narrow only this transaction.
                var routeProfile = profile with
                {
                    PreferredAdapterId = presentIds.Contains(profile.PreferredAdapterId) ? profile.PreferredAdapterId : applicable[0].AdapterId,
                    Adapters = profile.Adapters.Where(a => presentIds.Contains(a.AdapterId)).ToArray()
                };
                await _applier.ChangeRoutesAsync(routeProfile, _enrolled, applicable, ct);
                _lastRouteReconcile = DateTimeOffset.UtcNow;
                _routes = planned;
                if (changed) _stableSamples = 0;
            }
            else _stableSamples = Math.Min(_stableSamples + 1, 1000);
            _routes = planned;
            var now = DateTimeOffset.UtcNow;
            if (now - _lastHistory >= TimeSpan.FromSeconds(30))
            {
                foreach (var adapter in adapters.Where(a => IsEnrolled(a.Id)))
                {
                    var health = _health.Where(h => h.AdapterId == adapter.Id).ToArray();
                    await _store.AppendHistoryAsync(new(now, adapter.Id, adapter.ReceivedBytes, adapter.SentBytes,
                        health.FirstOrDefault(h => h.LatencyMs is not null)?.LatencyMs,
                        health.Any(h => h.Family == IpFamily.IPv4 && h.Reachable && h.DnsHealthy),
                        health.Any(h => h.Family == IpFamily.IPv6 && h.Reachable && h.DnsHealthy)), ct);
                }
                await _store.PruneHistoryAsync(now.AddDays(-30), 200000, ct);
                _lastHistory = now;
            }
            var relevant = _health.Where(h => planned.Any(r => r.Family == h.Family));
            return AdaptiveMonitor.GetDelay(_stableSamples, relevant.Any(h => !h.Reachable || !h.DnsHealthy));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _warning = "Monitoring/route update failed: " + ex.Message;
            _blocked = await _store.ReadPendingAsync(CancellationToken.None) is not null;
            return TimeSpan.FromSeconds(5);
        }
        finally { _gate.Release(); }
    }

    private static bool IsFamily(string address, IpFamily family) => IPAddress.TryParse(address, out var ip)
        && ip.AddressFamily == (family == IpFamily.IPv4 ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6);
}
