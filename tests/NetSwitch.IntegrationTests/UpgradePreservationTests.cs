using NetSwitch.Core;
using NetSwitch.Storage;
using Xunit;

namespace NetSwitch.IntegrationTests;

public sealed class UpgradePreservationTests
{
    [Fact]
    public async Task Initializing_an_existing_database_keeps_all_profile_and_recovery_data()
    {
        var directory = Path.Combine(Path.GetTempPath(), "NetSwitchTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "netswitch.db");
            var before = new SqliteStore(path);
            await before.InitializeAsync(default);
            var adapter = Guid.NewGuid();
            var profile = new NetworkProfile(Guid.NewGuid(), "Dom — zachowaj konfigurację", true, adapter,
                [new(adapter, new(AddressMode.Automatic, [], []), new(AddressMode.Unchanged, [], []))]);
            var transaction = new PendingTransaction(Guid.NewGuid(), profile.Id, DateTimeOffset.UtcNow,
                [new(adapter, "{\"backup\":\"must-survive-update\"}")]);
            var point = new HistoryPoint(DateTimeOffset.UtcNow, adapter, 123456, 654321, 12.5, true, false);
            const string controller = "S-1-5-21-1-2-3-1001";
            await before.SetEnrollmentAsync(adapter, true, default);
            await before.SetControllerAsync(controller, true, default);
            await before.SaveProfileAsync(profile, default);
            await before.SetSelectedProfileAsync(profile.Id, default);
            await before.AppendHistoryAsync(point, default);
            await before.WritePendingAsync(transaction, default);

            // A newly installed executable opens the existing service data; it must not seed/reset it.
            var after = new SqliteStore(path);
            await after.InitializeAsync(default);
            Assert.Equal(profile.Id, Assert.Single(await after.GetProfilesAsync(default)).Id);
            Assert.Equal(profile.Name, Assert.Single(await after.GetProfilesAsync(default)).Name);
            Assert.Equal(profile.Id, await after.GetSelectedProfileAsync(default));
            Assert.Contains(adapter, await after.GetEnrolledAsync(default));
            Assert.True(await after.IsControllerAsync(controller, default));
            Assert.Equal(transaction.Id, (await after.ReadPendingAsync(default))!.Id);
            Assert.Equal(transaction.Snapshots[0].Payload, (await after.ReadPendingAsync(default))!.Snapshots[0].Payload);
            var history = Assert.Single(await after.GetHistoryAsync(10, default));
            Assert.Equal(point.ReceivedBytes, history.ReceivedBytes);
            Assert.Equal(point.SentBytes, history.SentBytes);
            Assert.Equal(point.IPv6Healthy, history.IPv6Healthy);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }
}
