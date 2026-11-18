namespace NetSwitch.App.Updates;

public sealed record UpdateOutcome(UpdateStatus Status, StableRelease? Release = null, bool ShouldPrompt = false);

public sealed class UpdateCoordinator(IReleaseSource source, UserSettings settings, Action save, string currentVersion,
    TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _sync = new();
    private bool _running;
    private CancellationTokenSource? _automaticRequest;

    public void SetAutomaticChecks(bool enabled)
    {
        lock (_sync)
        {
            settings.AutomaticUpdateChecks = enabled;
            if (!enabled) _automaticRequest?.Cancel();
            save();
        }
    }

    public async Task<UpdateOutcome> CheckAsync(bool manual, CancellationToken cancellationToken = default)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_sync)
        {
            if (!manual && !settings.AutomaticUpdateChecks) return new(UpdateStatus.Disabled);
            if (_running) return new(UpdateStatus.Busy);
            var now = _clock.GetUtcNow();
            if (!manual && settings.LastUpdateCheckUtc is DateTimeOffset checkedAt)
            {
                var elapsed = now - checkedAt;
                if (elapsed >= TimeSpan.Zero && elapsed < TimeSpan.FromHours(24)) return new(UpdateStatus.Throttled);
            }
            settings.LastUpdateCheckUtc = now;
            save();
            _running = true;
            if (!manual) _automaticRequest = request;
        }
        try
        {
            var result = await source.FetchAsync(request.Token).ConfigureAwait(false);
            request.Token.ThrowIfCancellationRequested();
            if (result.Release is null || result.Status != UpdateStatus.Available) return new(result.Status);
            if (!StableVersion.TryParse(currentVersion, out var installed)) return new(UpdateStatus.InvalidResponse);
            if (result.Release.Version.CompareTo(installed) <= 0) return new(UpdateStatus.UpToDate);
            bool prompt;
            lock (_sync)
            {
                request.Token.ThrowIfCancellationRequested();
                prompt = settings.LastPromptedUpdateVersion != result.Release.Version.ToString();
                if (prompt)
                {
                    settings.LastPromptedUpdateVersion = result.Release.Version.ToString();
                    save();
                }
            }
            return new(UpdateStatus.Available, result.Release, prompt);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { return new(UpdateStatus.Cancelled); }
        finally
        {
            lock (_sync)
            {
                _running = false;
                if (ReferenceEquals(_automaticRequest, request)) _automaticRequest = null;
            }
        }
    }
}
