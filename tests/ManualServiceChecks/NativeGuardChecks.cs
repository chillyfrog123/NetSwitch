using System.Net.NetworkInformation;
using NetSwitch.Service;
using NetSwitch.Shared;

internal static class NativeGuardChecks
{
    internal static void Run()
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
            throw new InvalidOperationException("Run only on a disposable GitHub-hosted Windows runner.");

        // Use an intentionally unused interface ID. Verify BFE operations without
        // applying blocks to the runner network that GitHub uses for job control.
        var adapter = Guid.NewGuid();
        var targets = new Dictionary<Guid, ulong> { [adapter] = 0xffeeddccbb00aaaaUL };
        using var guard = new NetworkGuard();
        try
        {
            Console.WriteLine("Installing native NetSwitch filters for synthetic interface.");
            guard.SetBlocks(targets, [adapter]);
            if (NetworkGuard.OwnedFilterCount() != 8)
                throw new InvalidOperationException("Expected 8 persisted and boot-time WFP filters.");

            Console.WriteLine("Removing tracked filters through the Off policy path.");
            guard.SetBlocks([], [adapter]);
            if (NetworkGuard.OwnedFilterCount() != 0)
                throw new InvalidOperationException("Tracked filters remained after switching Off.");

            Console.WriteLine("Testing cleanup with filters missing from the journal.");
            guard.SetBlocks(targets, [adapter]);
            guard.Remove([]);
            if (NetworkGuard.OwnedFilterCount() != 0)
                throw new InvalidOperationException("Journal-less cleanup left NetSwitch filters.");
            guard.Remove([]);
            Console.WriteLine("Native WFP apply, Off, orphan cleanup and idempotent retry passed.");
        }
        finally { guard.Remove([adapter]); }

        CheckFullBlockRecovery();
    }

    private static void CheckFullBlockRecovery()
    {
        if (!Guid.TryParse(Environment.GetEnvironmentVariable("NETSWITCH_TEST_ADAPTER"), out var id))
            throw new InvalidOperationException("No disposable adapter fixture supplied.");
        var device = NetworkInterface.GetAllNetworkInterfaces().Single(nic =>
            Guid.TryParse(nic.Id, out var guid) && guid == id);
        var adapter = AdapterStatus.Read(null).Single(a => a.Id == id);
        if (!device.Description.StartsWith("Microsoft KM-TEST Loopback Adapter", StringComparison.OrdinalIgnoreCase) ||
            adapter.HasInternet || adapter.UsingV4 || adapter.UsingV6 || AdapterAdministration.IsEnabled(id) != true)
            throw new InvalidOperationException("Expected an enabled KM-TEST adapter with no internet routes.");

        var directory = Directory.CreateTempSubdirectory("NetSwitch.NativeGuard.");
        var journal = Path.Combine(directory.FullName, "network.json");
        Selection? saved = null;
        SwitchController OpenController() => new(saved,
            new NetworkPolicy(journal, new WindowsNetworkOperations()), AdapterStatus.Read, next => saved = next);
        Request Guard(GuardMode mode) => new("guard", default, default) { Adapter = id, Guard = mode };
        try
        {
            using (var controller = OpenController())
            {
                var blocked = controller.Execute(Guard(GuardMode.AllTraffic));
                if (blocked.Error != null || blocked.Adapters.Single(a => a.Id == id).Guard != GuardMode.AllTraffic ||
                    AdapterAdministration.IsEnabled(id) != false)
                    throw new InvalidOperationException("All traffic did not disable the test adapter. " + blocked.Error);
            }

            // Reopen the policy and its on-disk undo journal as on a service restart.
            using (var controller = OpenController())
            {
                controller.Reconcile();
                var restored = controller.Execute(Guard(GuardMode.Off));
                if (restored.Error != null || restored.Adapters.Single(a => a.Id == id).Guard != GuardMode.Off ||
                    AdapterAdministration.IsEnabled(id) != true || NetworkGuard.OwnedFilterCount() != 0)
                    throw new InvalidOperationException("Off did not restore the adapter and filters. " + restored.Error);
                if (controller.Execute(Guard(GuardMode.Off)).Error != null)
                    throw new InvalidOperationException("Repeating Off failed.");
            }
            Console.WriteLine("All traffic, service restart and Off restored the disposable adapter.");
        }
        finally
        {
            using var cleanup = new NetworkPolicy(journal, new WindowsNetworkOperations());
            cleanup.Restore();
            directory.Delete(recursive: true);
        }
    }
}
