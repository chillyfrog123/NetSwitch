using System.Net;
using System.Text;
using NetSwitch.App;
using NetSwitch.App.Updates;
using Xunit;

namespace NetSwitch.AppTests;

public sealed class UpdateTests
{
    private static string Release(string tag = "v0.2.0", bool prerelease = false, bool draft = false, string? url = null) =>
        System.Text.Json.JsonSerializer.Serialize(new { tag_name = tag, prerelease, draft, html_url = url ?? "https://github.com/chillyfrog123/NetSwitch/releases/tag/" + tag });
    private static GitHubReleaseSource Source(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> action) => new(new HttpClient(new FakeHandler(action)));
    private static GitHubReleaseSource Source(string body, HttpStatusCode status = HttpStatusCode.OK) => Source((_, _) => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) }));

    [Theory]
    [InlineData("v0.2.0", UpdateStatus.Available)]
    [InlineData("v0.1.1", UpdateStatus.UpToDate)]
    [InlineData("v0.1.0", UpdateStatus.UpToDate)]
    public async Task Stable_versions_are_compared_numerically(string tag, UpdateStatus expected)
    {
        var coordinator = new UpdateCoordinator(Source(Release(tag)), new(), () => { }, "0.1.1+commit");
        Assert.Equal(expected, (await coordinator.CheckAsync(manual: true)).Status);
    }

    [Theory]
    [InlineData("v0.2.0-beta")]
    [InlineData("v0.02.0")]
    [InlineData("v0.2.0/../../evil")]
    [InlineData("https://evil.example")]
    public async Task Invalid_or_unstable_tags_never_produce_release_actions(string tag)
    {
        Assert.Equal(UpdateStatus.InvalidResponse, (await Source(Release(tag)).FetchAsync()).Status);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Prerelease_and_draft_are_ignored(bool prerelease, bool draft) =>
        Assert.Equal(UpdateStatus.NoStableRelease, (await Source(Release(prerelease: prerelease, draft: draft)).FetchAsync()).Status);

    [Theory]
    [InlineData("https://evil.example/releases/tag/v0.2.0")]
    [InlineData("http://github.com/chillyfrog123/NetSwitch/releases/tag/v0.2.0")]
    [InlineData("https://github.com/chillyfrog123/NetSwitch/releases/download/v0.2.0/setup.msi")]
    [InlineData("https://github.com/chillyfrog123/NetSwitch/releases/tag/v0.2.0?next=evil")]
    public async Task Untrusted_release_urls_are_rejected(string url) =>
        Assert.Equal(UpdateStatus.InvalidResponse, (await Source(Release(url: url)).FetchAsync()).Status);

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"draft\":\"false\"}")]
    public async Task Malformed_responses_are_reported(string payload) =>
        Assert.Equal(UpdateStatus.InvalidResponse, (await Source(payload).FetchAsync()).Status);

    [Theory]
    [InlineData(HttpStatusCode.NotFound, UpdateStatus.PrivateOrUnavailable)]
    [InlineData(HttpStatusCode.Forbidden, UpdateStatus.RateLimited)]
    [InlineData(HttpStatusCode.TooManyRequests, UpdateStatus.RateLimited)]
    [InlineData(HttpStatusCode.InternalServerError, UpdateStatus.NetworkError)]
    public async Task Anonymous_api_failures_have_explicit_status(HttpStatusCode code, UpdateStatus expected) =>
        Assert.Equal(expected, (await Source("{}", code).FetchAsync()).Status);

    [Fact]
    public async Task Network_errors_and_body_limit_are_contained()
    {
        var broken = Source((_, _) => throw new HttpRequestException("offline"));
        Assert.Equal(UpdateStatus.NetworkError, (await broken.FetchAsync()).Status);
        string validOversizeJson = Release() + new string(' ', 65537);
        Assert.Equal(UpdateStatus.InvalidResponse, (await Source(validOversizeJson).FetchAsync()).Status);
        var streaming = Source((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new UnknownLengthContent(Encoding.UTF8.GetBytes(validOversizeJson)) }));
        Assert.Equal(UpdateStatus.InvalidResponse, (await streaming.FetchAsync()).Status);
    }

    [Fact]
    public async Task Request_is_anonymous_and_uses_only_fixed_github_endpoint()
    {
        var source = Source((request, _) =>
        {
            Assert.Equal("https://api.github.com/repos/chillyfrog123/NetSwitch/releases/latest", request.RequestUri!.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            Assert.NotEmpty(request.Headers.UserAgent);
            Assert.Contains(request.Headers.Accept, h => h.MediaType == "application/vnd.github+json");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Release()) });
        });
        var result = await source.FetchAsync();
        Assert.Equal("https://github.com/chillyfrog123/NetSwitch/releases/tag/v0.2.0", result.Release!.Page.AbsoluteUri);
    }

    [Fact]
    public async Task Off_and_throttle_skip_network_but_manual_bypasses_both()
    {
        int calls = 0;
        var source = Source((_, _) => { calls++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)); });
        var settings = new UserSettings { AutomaticUpdateChecks = false };
        var coordinator = new UpdateCoordinator(source, settings, () => { }, "0.1.1");
        Assert.Equal(UpdateStatus.Disabled, (await coordinator.CheckAsync(false)).Status);
        Assert.Equal(0, calls);
        await coordinator.CheckAsync(true);
        Assert.Equal(1, calls);
        coordinator.SetAutomaticChecks(true);
        Assert.Equal(UpdateStatus.Throttled, (await coordinator.CheckAsync(false)).Status);
        await coordinator.CheckAsync(true);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task New_release_prompts_once_and_deduplication_survives_restart()
    {
        var settings = new UserSettings();
        var first = new UpdateCoordinator(Source(Release()), settings, () => { }, "0.1.1");
        Assert.True((await first.CheckAsync(true)).ShouldPrompt);
        Assert.False((await first.CheckAsync(true)).ShouldPrompt);
        var restart = new UpdateCoordinator(Source(Release()), settings, () => { }, "0.1.1");
        var result = await restart.CheckAsync(true);
        Assert.Equal(UpdateStatus.Available, result.Status);
        Assert.False(result.ShouldPrompt);
    }

    [Fact]
    public async Task Disabling_automatic_checks_cancels_inflight_request_and_suppresses_prompt()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = Source(async (_, token) => { started.SetResult(); await Task.Delay(Timeout.Infinite, token); return new(HttpStatusCode.OK); });
        var coordinator = new UpdateCoordinator(source, new(), () => { }, "0.1.1");
        Task<UpdateOutcome> running = coordinator.CheckAsync(false);
        await started.Task;
        coordinator.SetAutomaticChecks(false);
        Assert.Equal(UpdateStatus.Cancelled, (await running).Status);
    }

    [Fact]
    public async Task Cancellation_is_propagated_by_http_source()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Source(Release()).FetchAsync(cancellation.Token));
    }

    [Fact]
    public async Task Inflight_caller_cancellation_propagates_and_does_not_create_a_release()
    {
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = Source(async (_, token) => { started.SetResult(); await Task.Delay(Timeout.Infinite, token); return new(HttpStatusCode.OK); });
        Task<ReleaseResult> running = source.FetchAsync(cancellation.Token);
        await started.Task;
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    [Fact]
    public async Task Automatic_check_becomes_due_after_twenty_four_hours()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-11-18T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        int calls = 0;
        var source = Source((_, _) => { calls++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)); });
        var settings = new UserSettings();
        var coordinator = new UpdateCoordinator(source, settings, () => { }, "0.1.1", clock);
        await coordinator.CheckAsync(false);
        clock.Now = clock.Now.AddHours(23);
        Assert.Equal(UpdateStatus.Throttled, (await coordinator.CheckAsync(false)).Status);
        Assert.Equal(1, calls);
        clock.Now = clock.Now.AddHours(1);
        await coordinator.CheckAsync(false);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Future_cached_check_times_do_not_crash_or_stall_automatic_checks(bool maximum)
    {
        var now = DateTimeOffset.Parse("2026-11-18T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        int calls = 0;
        var source = Source((_, _) => { calls++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)); });
        var settings = new UserSettings { LastUpdateCheckUtc = maximum ? DateTimeOffset.MaxValue : now.AddMonths(6) };
        var coordinator = new UpdateCoordinator(source, settings, () => { }, "0.1.1", new MutableClock(now));
        Assert.Equal(UpdateStatus.PrivateOrUnavailable, (await coordinator.CheckAsync(false)).Status);
        Assert.Equal(1, calls);
        Assert.Equal(now, settings.LastUpdateCheckUtc);
    }

    [Theory]
    [InlineData("https://github.com/chillyfrog123/NetSwitch/releases/latest", true)]
    [InlineData("https://github.com/chillyfrog123/NetSwitch/releases/tag/v0.1.1", true)]
    [InlineData("https://github.com/chillyfrog123/NetSwitch/releases/tag/v1.10.12", true)]
    [InlineData("https://github.com/chillyfrog123/NetSwitch/releases/tag/v0.1.1-rc", false)]
    [InlineData("https://github.com.evil.example/chillyfrog123/NetSwitch/releases/latest", false)]
    [InlineData("https://evil@github.com/chillyfrog123/NetSwitch/releases/latest", false)]
    [InlineData("https://github.com:444/chillyfrog123/NetSwitch/releases/latest", false)]
    [InlineData("https://github.com/chillyfrog123/NetSwitch/releases/latest#fragment", false)]
    [InlineData("file:///C:/setup.msi", false)]
    public void Browser_actions_accept_only_the_exact_release_pages(string url, bool trusted) =>
        Assert.Equal(trusted, GitHubReleaseSource.IsTrustedReleasePage(new Uri(url)));

    [Fact]
    public void Language_migration_and_save_preserve_update_preferences()
    {
        string folder = Path.Combine(Path.GetTempPath(), "NetSwitch.UpdateTests." + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(folder, "settings.json");
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllText(path, "{\"Language\":\"pl\"}");
            var store = new SettingsStore(path);
            var settings = store.Load();
            Assert.Equal("pl", settings.Language);
            Assert.True(settings.AutomaticUpdateChecks);
            settings.AutomaticUpdateChecks = false;
            settings.LastUpdateCheckUtc = DateTimeOffset.UtcNow;
            settings.LastPromptedUpdateVersion = "0.2.0";
            settings.Language = "en";
            store.Save(settings);
            var loaded = store.Load();
            Assert.False(loaded.AutomaticUpdateChecks);
            Assert.Equal(settings.LastUpdateCheckUtc, loaded.LastUpdateCheckUtc);
            Assert.Equal("0.2.0", loaded.LastPromptedUpdateVersion);
            Assert.Equal("en", loaded.Language);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> action) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => action(request, cancellationToken);
    }

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class UnknownLengthContent(byte[] payload) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(payload).AsTask();
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }
}
