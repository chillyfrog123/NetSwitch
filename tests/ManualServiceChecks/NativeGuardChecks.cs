using NetSwitch.Service;

internal static class NativeGuardChecks
{
    internal static void Run()
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
            Environment.GetEnvironmentVariable("GITHUB_REF") != "refs/heads/test/dataguard-windows-20261206")
            throw new InvalidOperationException("Run only on this disposable GitHub-hosted test branch.");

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
    }
}