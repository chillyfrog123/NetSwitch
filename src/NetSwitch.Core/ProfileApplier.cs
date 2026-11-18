namespace NetSwitch.Core;

public sealed class ProfileApplicationException : Exception
{
    public Exception ApplicationError { get; }
    public Exception? RollbackError { get; }
    public bool RollbackSucceeded => RollbackError is null;
    public ProfileApplicationException(Exception applicationError, Exception? rollbackError)
        : base(rollbackError is null ? "Network transaction failed; original configuration was restored." :
            "Network transaction failed and rollback did not complete; recovery is required.", applicationError)
    { ApplicationError = applicationError; RollbackError = rollbackError; }
}

public sealed class ProfileApplier
{
    private static readonly TimeSpan RollbackTimeout = TimeSpan.FromSeconds(30);
    private readonly INetworkBackend backend;
    private readonly ITransactionJournal journal;
    private readonly IProfileVerifier verifier;
    private readonly SemaphoreSlim gate = new(1, 1);

    public ProfileApplier(INetworkBackend backend, ITransactionJournal journal, IProfileVerifier verifier)
    {
        this.backend = backend ?? throw new ArgumentNullException(nameof(backend));
        this.journal = journal ?? throw new ArgumentNullException(nameof(journal));
        this.verifier = verifier ?? throw new ArgumentNullException(nameof(verifier));
    }

    public Task ApplyAsync(NetworkProfile profile, IReadOnlyCollection<Guid> enrolled, CancellationToken cancellationToken)
        => ApplyAsync(profile, enrolled, _ => Task.CompletedTask, cancellationToken);

    public async Task ApplyAsync(NetworkProfile profile, IReadOnlyCollection<Guid> enrolled,
        Func<CancellationToken, Task> commit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(commit);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var frozen = Freeze(profile, enrolled);
            await EnsureNoPendingAsync(cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(frozen, async token =>
            {
                foreach (var adapter in frozen.Adapters)
                {
                    token.ThrowIfCancellationRequested();
                    await backend.ApplyConfigurationAsync(adapter, token).ConfigureAwait(false);
                }
                foreach (var family in Enum.GetValues<IpFamily>())
                {
                    var preferred = frozen.Adapters.Single(adapter => adapter.AdapterId == frozen.PreferredAdapterId);
                    if (Family(preferred, family).Mode == AddressMode.Unchanged) continue;
                    var candidates = frozen.Adapters.Where(adapter => adapter.InternetCandidate && Family(adapter, family).Mode != AddressMode.Unchanged)
                        .Select(adapter => adapter.AdapterId).ToArray();
                    token.ThrowIfCancellationRequested();
                    await backend.SetPreferredRoutesAsync(family, frozen.PreferredAdapterId, candidates, token).ConfigureAwait(false);
                }
            }, commit, cancellationToken).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    public async Task ChangeRoutesAsync(NetworkProfile profile, IReadOnlyCollection<Guid> enrolled,
        IReadOnlyList<RouteSelection> selections, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(selections);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var frozen = Freeze(profile, enrolled);
            var routes = selections.ToArray();
            var candidates = frozen.Adapters.Where(adapter => adapter.InternetCandidate).Select(adapter => adapter.AdapterId).ToArray();
            if (routes.Length is < 1 or > 2 || routes.Any(route => route is null || !Enum.IsDefined(route.Family) ||
                    !candidates.Contains(route.AdapterId)) || routes.Select(route => route.Family).Distinct().Count() != routes.Length)
                throw new ArgumentException("Routes must select one enrolled profile candidate per family.", nameof(selections));
            await EnsureNoPendingAsync(cancellationToken).ConfigureAwait(false);
            // Routing policy must remain operable when every internet probe is failing.
            await ExecuteAsync(frozen with { RequireInternet = false }, async token =>
            {
                foreach (var route in routes)
                {
                    token.ThrowIfCancellationRequested();
                    await backend.SetPreferredRoutesAsync(route.Family, route.AdapterId, candidates, token).ConfigureAwait(false);
                }
            }, _ => Task.CompletedTask, cancellationToken).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    public async Task ApplyConfigurationsOnlyAsync(NetworkProfile profile, IReadOnlyCollection<Guid> enrolled,
        CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var frozen = Freeze(profile, enrolled);
            await EnsureNoPendingAsync(cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(frozen, async token =>
            {
                foreach (var adapter in frozen.Adapters)
                    await backend.ApplyConfigurationAsync(adapter, token).ConfigureAwait(false);
            }, _ => Task.CompletedTask, cancellationToken).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    public async Task RecoverPendingAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var pending = await journal.ReadPendingAsync(cancellationToken).ConfigureAwait(false);
            if (pending is null) return;
            if (pending.Snapshots is null || pending.Snapshots.Count is < 1 or > ProfileValidator.MaximumAdapters ||
                pending.Snapshots.Any(snapshot => snapshot is null || snapshot.AdapterId == Guid.Empty || string.IsNullOrEmpty(snapshot.Payload)) ||
                pending.Snapshots.Select(snapshot => snapshot.AdapterId).Distinct().Count() != pending.Snapshots.Count)
                throw new InvalidOperationException("The pending recovery snapshot is invalid; administrative recovery is required.");
            // Once recovery starts, cancellation cannot strand a partially restored snapshot.
            using var recovery = new CancellationTokenSource(RollbackTimeout);
            await backend.RestoreAsync(pending.Snapshots, recovery.Token).ConfigureAwait(false);
            await journal.ClearPendingAsync(recovery.Token).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    private async Task EnsureNoPendingAsync(CancellationToken cancellationToken)
    {
        if (await journal.ReadPendingAsync(cancellationToken).ConfigureAwait(false) is not null)
            throw new InvalidOperationException("A pending transaction must be recovered before another network change.");
    }

    private async Task ExecuteAsync(NetworkProfile profile, Func<CancellationToken, Task> mutate,
        Func<CancellationToken, Task> commit, CancellationToken cancellationToken)
    {
        var affected = profile.Adapters.Select(adapter => adapter.AdapterId).ToArray();
        var captured = await backend.CaptureAsync(affected, cancellationToken).ConfigureAwait(false);
        var snapshots = captured?.ToArray();
        if (snapshots is null || snapshots.Length != affected.Length ||
            snapshots.Any(snapshot => snapshot is null || !affected.Contains(snapshot.AdapterId) || string.IsNullOrEmpty(snapshot.Payload)) ||
            snapshots.Select(snapshot => snapshot.AdapterId).Distinct().Count() != affected.Length)
            throw new InvalidOperationException("A complete, unique snapshot of every affected adapter is required before mutation.");
        cancellationToken.ThrowIfCancellationRequested();
        var pending = new PendingTransaction(Guid.NewGuid(), profile.Id, DateTimeOffset.UtcNow, snapshots);
        await journal.WritePendingAsync(pending, cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await mutate(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            await verifier.VerifyAsync(profile, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            await commit(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            await journal.ClearPendingAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception applicationError)
        {
            Exception? rollbackError = null;
            using var rollback = new CancellationTokenSource(RollbackTimeout);
            try
            {
                await backend.RestoreAsync(snapshots, rollback.Token).ConfigureAwait(false);
                await journal.ClearPendingAsync(rollback.Token).ConfigureAwait(false);
            }
            catch (Exception failure) { rollbackError = failure; }
            throw new ProfileApplicationException(applicationError, rollbackError);
        }
    }

    private static IpConfiguration Family(AdapterConfiguration adapter, IpFamily family)
        => family == IpFamily.IPv4 ? adapter.IPv4 : adapter.IPv6;

    private static NetworkProfile Freeze(NetworkProfile profile, IReadOnlyCollection<Guid> enrolled)
    {
        ProfileValidator.Validate(profile, enrolled);
        var frozen = profile with
        {
            Adapters = profile.Adapters.Select(adapter => adapter with
            {
                IPv4 = adapter.IPv4 with { Addresses = adapter.IPv4.Addresses.ToArray(), DnsServers = adapter.IPv4.DnsServers.ToArray() },
                IPv6 = adapter.IPv6 with { Addresses = adapter.IPv6.Addresses.ToArray(), DnsServers = adapter.IPv6.DnsServers.ToArray() }
            }).ToArray()
        };
        ProfileValidator.Validate(frozen, enrolled.ToArray());
        return frozen;
    }
}
