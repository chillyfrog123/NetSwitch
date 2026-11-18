using NetSwitch.Core;
using Xunit;

namespace NetSwitch.UnitTests;

public sealed class TransactionTests
{
    [Fact]
    public async Task PartialMutationFailureRestoresEveryAffectedAdapter()
    {
        var fixture = new Fixture(); fixture.Backend.FailAfterApply = 2;
        var error = await Assert.ThrowsAsync<ProfileApplicationException>(() => fixture.Applier.ApplyAsync(fixture.Profile, fixture.Ids, default));
        Assert.True(error.RollbackSucceeded);
        Assert.Null(error.RollbackError);
        Assert.All(fixture.Backend.State.Values, state => Assert.Equal("original", state));
        Assert.Null(fixture.Journal.Pending);
        Assert.Equal(["capture", "journal", "apply", "apply", "restore", "clear"], fixture.Events);
    }

    [Fact]
    public async Task CancellationAfterMutationUsesIndependentRollbackToken()
    {
        using var cancellation = new CancellationTokenSource();
        var fixture = new Fixture(); fixture.Backend.CancelAfterApply = cancellation;
        var error = await Assert.ThrowsAsync<ProfileApplicationException>(() => fixture.Applier.ApplyAsync(fixture.Profile, fixture.Ids, cancellation.Token));
        Assert.IsAssignableFrom<OperationCanceledException>(error.ApplicationError);
        Assert.True(error.RollbackSucceeded);
        Assert.All(fixture.Backend.State.Values, state => Assert.Equal("original", state));
        Assert.Null(fixture.Journal.Pending);
    }

    [Fact]
    public async Task RollbackFailureRetainsDurableJournalAndBlocksNextTransaction()
    {
        var fixture = new Fixture(); fixture.Backend.FailAfterApply = 1; fixture.Backend.FailRestore = true;
        var error = await Assert.ThrowsAsync<ProfileApplicationException>(() => fixture.Applier.ApplyAsync(fixture.Profile, fixture.Ids, default));
        Assert.False(error.RollbackSucceeded);
        Assert.NotNull(error.RollbackError);
        Assert.NotNull(fixture.Journal.Pending);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Applier.ApplyAsync(fixture.Profile, fixture.Ids, default));
        Assert.Single(fixture.Events, e => e == "capture");
    }

    [Fact]
    public async Task VerifierFailureRollsBackAndSuccessClearsJournal()
    {
        var fixture = new Fixture(); fixture.Verifier.Fail = true;
        await Assert.ThrowsAsync<ProfileApplicationException>(() => fixture.Applier.ApplyAsync(fixture.Profile, fixture.Ids, default));
        Assert.All(fixture.Backend.State.Values, state => Assert.Equal("original", state));
        fixture.Verifier.Fail = false;
        await fixture.Applier.ApplyAsync(fixture.Profile, fixture.Ids, default);
        Assert.Null(fixture.Journal.Pending);
        Assert.Equal("verify", fixture.Events[^2]);
        Assert.Equal("clear", fixture.Events[^1]);
    }

    [Fact]
    public async Task CommitFailureRollsBackBeforeJournalClear()
    {
        var fixture = new Fixture();
        await Assert.ThrowsAsync<ProfileApplicationException>(() => fixture.Applier.ApplyAsync(fixture.Profile, fixture.Ids,
            _ => throw new IOException("selection store failed"), default));
        Assert.All(fixture.Backend.State.Values, state => Assert.Equal("original", state));
        Assert.Null(fixture.Journal.Pending);
    }

    [Fact]
    public async Task RoutingOnlyNeverAppliesAddressOrDnsConfiguration()
    {
        var fixture = new Fixture();
        await fixture.Applier.ChangeRoutesAsync(fixture.Profile, fixture.Ids,
            [new(IpFamily.IPv4, fixture.Ids[1], "backup"), new(IpFamily.IPv6, fixture.Ids[0], "preferred")], default);
        Assert.DoesNotContain("apply", fixture.Events);
        Assert.All(fixture.Backend.State.Values, state => Assert.Equal("original", state));
        Assert.Equal(["capture", "journal", "route:IPv4", "route:IPv6", "verify", "clear"], fixture.Events);
    }

    [Fact]
    public async Task RouteMutationFailureRestoresRoutes()
    {
        var fixture = new Fixture(); fixture.Backend.FailRoutes = true;
        var error = await Assert.ThrowsAsync<ProfileApplicationException>(() => fixture.Applier.ChangeRoutesAsync(fixture.Profile, fixture.Ids,
            [new(IpFamily.IPv4, fixture.Ids[1], "backup")], default));
        Assert.True(error.RollbackSucceeded);
        Assert.Empty(fixture.Backend.Routes);
    }

    [Fact]
    public async Task AllCandidatesDownCanStillRestoreManualRoutePreference()
    {
        var fixture = new Fixture(); fixture.Verifier.FailWhenRequireInternet = true;
        await fixture.Applier.ChangeRoutesAsync(fixture.Profile with { RequireInternet = true }, fixture.Ids,
            [new(IpFamily.IPv4, fixture.Ids[0], "all down; manual preference")], default);
        Assert.Equal(fixture.Ids[0], fixture.Backend.Routes[IpFamily.IPv4]);
        Assert.Contains("verify", fixture.Events);
        Assert.Null(fixture.Journal.Pending);
    }

    [Fact]
    public async Task IncompleteSnapshotAbortsBeforeJournalOrMutation()
    {
        var fixture = new Fixture(); fixture.Backend.OmitSnapshot = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Applier.ApplyAsync(fixture.Profile, fixture.Ids, default));
        Assert.Equal(["capture"], fixture.Events);
        Assert.Null(fixture.Journal.Pending);
    }

    [Fact]
    public async Task InvalidRouteSelectionAbortsBeforeMutation()
    {
        var fixture = new Fixture();
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Applier.ChangeRoutesAsync(fixture.Profile, fixture.Ids,
            [new(IpFamily.IPv4, Guid.NewGuid(), "forged")], default));
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Applier.ChangeRoutesAsync(fixture.Profile, fixture.Ids,
            [new(IpFamily.IPv4, fixture.Ids[0], "a"), new(IpFamily.IPv4, fixture.Ids[1], "b")], default));
        Assert.Empty(fixture.Events);
    }

    [Fact]
    public async Task PendingRecoveryRestoresAndClearsOnlyOnSuccess()
    {
        var fixture = new Fixture();
        fixture.Journal.Pending = new(Guid.NewGuid(), fixture.Profile.Id, DateTimeOffset.UtcNow,
            fixture.Ids.Select(id => new AdapterSnapshot(id, "original")).ToArray());
        fixture.Backend.State[fixture.Ids[0]] = "interrupted"; fixture.Backend.FailRestore = true;
        await Assert.ThrowsAnyAsync<Exception>(() => fixture.Applier.RecoverPendingAsync(default));
        Assert.NotNull(fixture.Journal.Pending);
        fixture.Backend.FailRestore = false;
        await fixture.Applier.RecoverPendingAsync(default);
        Assert.Null(fixture.Journal.Pending);
        Assert.All(fixture.Backend.State.Values, state => Assert.Equal("original", state));
    }

    [Fact]
    public async Task ConcurrentApplicationsAreSerialized()
    {
        var fixture = new Fixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Verifier.Pause = async () => { entered.TrySetResult(); await release.Task; };
        var first = fixture.Applier.ApplyAsync(fixture.Profile, fixture.Ids, default);
        await entered.Task;
        var second = fixture.Applier.ApplyAsync(fixture.Profile, fixture.Ids, default);
        Assert.Single(fixture.Events, e => e == "capture");
        release.SetResult();
        await Task.WhenAll(first, second);
        Assert.Equal(2, fixture.Events.Count(e => e == "capture"));
        Assert.Null(fixture.Journal.Pending);
    }

    private sealed class Fixture
    {
        public List<string> Events { get; } = [];
        public Guid[] Ids { get; } = [Guid.NewGuid(), Guid.NewGuid()];
        public NetworkProfile Profile { get; }
        public Backend Backend { get; }
        public Journal Journal { get; }
        public Verifier Verifier { get; }
        public ProfileApplier Applier { get; }
        public Fixture()
        {
            Profile = new(Guid.NewGuid(), "Office", false, Ids[0], Ids.Select(PolicyTests.Adapter).ToArray());
            Backend = new(Events, Ids); Journal = new(Events); Verifier = new(Events);
            Applier = new(Backend, Journal, Verifier);
        }
    }

    private sealed class Backend(List<string> events, IReadOnlyCollection<Guid> ids) : INetworkBackend
    {
        public Dictionary<Guid, string> State { get; } = ids.ToDictionary(id => id, _ => "original");
        public Dictionary<IpFamily, Guid> Routes { get; } = [];
        public int FailAfterApply { get; set; }
        public bool FailRestore { get; set; }
        public bool FailRoutes { get; set; }
        public bool OmitSnapshot { get; set; }
        public CancellationTokenSource? CancelAfterApply { get; set; }
        private int applyCount;
        public Task<IReadOnlyList<AdapterInfo>> DiscoverAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<AdapterSnapshot>> CaptureAsync(IReadOnlyCollection<Guid> adapterIds, CancellationToken cancellationToken)
        {
            events.Add("capture");
            return Task.FromResult<IReadOnlyList<AdapterSnapshot>>(adapterIds.Take(OmitSnapshot ? 1 : adapterIds.Count).Select(id => new AdapterSnapshot(id, State[id])).ToArray());
        }
        public Task ApplyConfigurationAsync(AdapterConfiguration configuration, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested(); events.Add("apply"); State[configuration.AdapterId] = "changed";
            CancelAfterApply?.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            if (++applyCount == FailAfterApply) throw new IOException("partial application");
            return Task.CompletedTask;
        }
        public Task SetPreferredRoutesAsync(IpFamily family, Guid preferredAdapterId, IReadOnlyCollection<Guid> managedAdapterIds, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested(); events.Add("route:" + family); Routes[family] = preferredAdapterId;
            if (FailRoutes) throw new IOException("route failed after mutation");
            return Task.CompletedTask;
        }
        public Task RestoreAsync(IReadOnlyList<AdapterSnapshot> snapshots, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested(); events.Add("restore");
            if (FailRestore) throw new IOException("restore failed");
            foreach (var snapshot in snapshots) State[snapshot.AdapterId] = snapshot.Payload;
            Routes.Clear(); return Task.CompletedTask;
        }
    }

    private sealed class Journal(List<string> events) : ITransactionJournal
    {
        public PendingTransaction? Pending { get; set; }
        public Task<PendingTransaction?> ReadPendingAsync(CancellationToken cancellationToken) { cancellationToken.ThrowIfCancellationRequested(); return Task.FromResult(Pending); }
        public Task WritePendingAsync(PendingTransaction transaction, CancellationToken cancellationToken) { cancellationToken.ThrowIfCancellationRequested(); events.Add("journal"); Pending = transaction; return Task.CompletedTask; }
        public Task ClearPendingAsync(CancellationToken cancellationToken) { cancellationToken.ThrowIfCancellationRequested(); events.Add("clear"); Pending = null; return Task.CompletedTask; }
    }

    private sealed class Verifier(List<string> events) : IProfileVerifier
    {
        public bool Fail { get; set; }
        public bool FailWhenRequireInternet { get; set; }
        public Func<Task>? Pause { get; set; }
        public async Task VerifyAsync(NetworkProfile profile, CancellationToken cancellationToken)
        {
            events.Add("verify"); cancellationToken.ThrowIfCancellationRequested();
            if (Fail || (FailWhenRequireInternet && profile.RequireInternet)) throw new IOException("verification failed");
            if (Pause is not null) await Pause();
        }
    }
}
