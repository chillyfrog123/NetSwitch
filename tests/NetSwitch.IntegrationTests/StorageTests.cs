using NetSwitch.Core;
using NetSwitch.Storage;
using Xunit;

namespace NetSwitch.IntegrationTests;

public sealed class StorageTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "NetSwitchTests", Guid.NewGuid().ToString("N"));
    private SqliteStore NewStore() => new(Path.Combine(_directory, "state.db"));

    [Fact]
    public async Task Profiles_enrollment_controllers_and_selection_survive_reopening()
    {
        var store = NewStore();
        await store.InitializeAsync(default);
        var id = Guid.NewGuid();
        var profile = new NetworkProfile(Guid.NewGuid(), "Dom ' ; -- 🏠", true, id,
            [new(id, new(AddressMode.Unchanged, [], []), new(AddressMode.Unchanged, [], []))]);
        await store.SaveProfileAsync(profile, default);
        await store.SetEnrollmentAsync(id, true, default);
        await store.SetControllerAsync("S-1-5-21-1-2-3-1001", true, default);
        await store.SetSelectedProfileAsync(profile.Id, default);
        var reopened = NewStore();
        await reopened.InitializeAsync(default);
        Assert.Equal(profile.Name, Assert.Single(await reopened.GetProfilesAsync(default)).Name);
        Assert.Contains(id, await reopened.GetEnrolledAsync(default));
        Assert.True(await reopened.IsControllerAsync("S-1-5-21-1-2-3-1001", default));
        Assert.Equal(profile.Id, await reopened.GetSelectedProfileAsync(default));
    }

    [Fact]
    public async Task Unresolved_journal_cannot_be_overwritten_and_survives_restart()
    {
        var store = NewStore();
        await store.InitializeAsync(default);
        var pending = new PendingTransaction(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow,
            [new(Guid.NewGuid(), "{\"snapshot\":true}")]);
        await store.WritePendingAsync(pending, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.WritePendingAsync(pending with { Id = Guid.NewGuid() }, default));
        Assert.Equal(pending.Id, (await NewStore().ReadPendingAsync(default))!.Id);
        await store.ClearPendingAsync(default);
        Assert.Null(await store.ReadPendingAsync(default));
    }

    [Fact]
    public async Task Selected_profile_cannot_be_deleted_or_adapter_unenrolled_while_referenced()
    {
        var store = NewStore(); await store.InitializeAsync(default);
        var id = Guid.NewGuid();
        var profile = new NetworkProfile(Guid.NewGuid(), "Office", true, id,
            [new(id, new(AddressMode.Unchanged, [], []), new(AddressMode.Unchanged, [], []))]);
        await store.SetEnrollmentAsync(id, true, default);
        await store.SaveProfileAsync(profile, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SetEnrollmentAsync(id, false, default));
        await store.SetSelectedProfileAsync(profile.Id, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.DeleteProfileAsync(profile.Id, default));
    }

    [Fact]
    public async Task Profile_count_budget_rejects_growth_and_still_allows_edits()
    {
        var store = NewStore(); await store.InitializeAsync(default);
        var profile = new NetworkProfile(Guid.NewGuid(), "Budget", true, Guid.NewGuid(), []);
        for (int i = 0; i < 32; i++) await store.SaveProfileAsync(profile with { Id = Guid.NewGuid() }, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveProfileAsync(profile, default));
        var existing = (await store.GetProfilesAsync(default))[0];
        await store.SaveProfileAsync(existing with { Name = "Edited" }, default);
        Assert.Equal(32, (await store.GetProfilesAsync(default)).Count);
    }

    [Fact]
    public async Task History_is_ordered_bounded_and_expires()
    {
        var store = NewStore(); await store.InitializeAsync(default);
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        await store.AppendHistoryAsync(new(now.AddDays(-31), id, 100, 200, 12, true, false), default);
        await store.AppendHistoryAsync(new(now, id, 300, 400, 20, false, true), default);
        await store.AppendHistoryAsync(new(now.AddSeconds(1), id, 500, 600, null, false, false), default);
        await store.PruneHistoryAsync(now.AddDays(-30), 100, default);
        var history = await store.GetHistoryAsync(1, default);
        Assert.Equal(500, Assert.Single(history).ReceivedBytes);
        Assert.Equal(2, (await store.GetHistoryAsync(100, default)).Count);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
