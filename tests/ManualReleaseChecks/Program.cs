using System.Net;
using System.Text.Json;
using NetSwitch.Tray;

string folder = Directory.CreateTempSubdirectory("NetSwitch-release-").FullName;
try
{
    foreach (var (tag, expected) in new[]
    {
        ("v2.10.1", ReleaseKind.Available), ("2.9.0", ReleaseKind.Current),
        ("v2.9", ReleaseKind.Current), ("v2.8.99", ReleaseKind.Current),
        ("v2.9.0-rc.1", ReleaseKind.Failed), ("v3.0/../../evil", ReleaseKind.Failed)
    })
    {
        var handler = new FakeGitHub { Body = Stable(tag) };
        using var http = new HttpClient(handler);
        using var checker = new ReleaseChecker(http, new FakeClock(), new Version(2, 9, 0, 0),
            Path.Combine(folder, Guid.NewGuid().ToString()));
        await checker.CheckIfDueAsync();
        Require(checker.Status.Kind == expected, tag);
        Require(checker.Status.ReleasePage?.AbsoluteUri == (expected == ReleaseKind.Available
            ? $"https://github.com/chillyfrog123/NetSwitch/releases/tag/{tag}" : null), "manual release page");
    }
    using (var scheduledHttp = new HttpClient(new FakeGitHub { Body = Stable("v3.0") }))
    using (var scheduled = new ReleaseChecker(scheduledHttp, new FakeClock(), new Version(2, 0),
        Path.Combine(folder, "scheduled.json")))
    {
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduled.Changed += (_, _) => changed.TrySetResult();
        scheduled.Start();
        scheduled.Start();
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Require(scheduled.Status.Kind == ReleaseKind.Available, "normal tray startup schedules first check");
    }
    var github = new FakeGitHub { Body = Stable("v3.0.0"), Pause = new() };
    using var client = new HttpClient(github);
    var clock = new FakeClock();
    string path = Path.Combine(folder, "release.json");
    ReleaseChecker NewChecker(int major = 2) => new(client, clock, new Version(major, 0), path);
    using (var checker = NewChecker())
    {
        var first = checker.CheckIfDueAsync();
        checker.Resume();
        var concurrent = checker.CheckIfDueAsync();
        Require(ReferenceEquals(first, concurrent) && github.Count == 1, "overlapping startup, timer, resume");
        github.Pause.SetResult();
        await first;
        for (int i = 0; i < 25; i++) _ = checker.Status;
        Require(github.Count == 1, "rendering status is read-only");
    }
    using (var restarted = NewChecker(3))
    {
        Require(restarted.Status.Kind == ReleaseKind.Current, "upgrade recalculates cached version");
        clock.Advance(TimeSpan.FromMinutes(359));
        await restarted.CheckIfDueAsync();
        Require(github.Count == 1, "restart before due");
        github.Offline = true;
        clock.Advance(TimeSpan.FromMinutes(1));
        restarted.Resume();
        await restarted.CheckIfDueAsync();
        Require(github.Count == 2 && restarted.Status.Kind == ReleaseKind.Failed, "offline on resume");
    }
    using (var restarted = NewChecker())
    {
        await restarted.CheckIfDueAsync();
        Require(github.Count == 2 && restarted.Status.Kind == ReleaseKind.Failed, "failure persists with due time");
        github.Offline = false;
        foreach (var invalid in new[] { "{}", "[]", "{", Stable("v4.0", draft: true), Stable("v4.0", prerelease: true) })
        {
            github.Body = invalid;
            clock.Advance(TimeSpan.FromHours(7));
            await restarted.CheckIfDueAsync();
            Require(restarted.Status.Kind == ReleaseKind.Failed, "reject invalid release");
        }
        github.Body = Stable("v4.0");
        clock.Advance(TimeSpan.FromHours(7));
        await restarted.CheckIfDueAsync();
        Require(restarted.Status.Kind == ReleaseKind.Available, "recover on next scheduled check");
    }
    foreach (string invalidCache in new[]
    {
        "{",
        JsonSerializer.Serialize(new { Due = clock.GetUtcNow().AddHours(30), Tag = "v9.0" }),
        JsonSerializer.Serialize(new { Due = clock.GetUtcNow().AddHours(1), Tag = "bad-tag" })
    })
    {
        File.WriteAllText(path, invalidCache);
        int before = github.Count;
        using var recovered = NewChecker();
        await recovered.CheckIfDueAsync();
        Require(github.Count == before + 1 && recovered.Status.Kind == ReleaseKind.Available,
            "corrupt cache or backwards clock permits an immediate fresh check");
    }
    Console.WriteLine("Release checks passed.");
}
finally
{
    Directory.Delete(folder, true);
}

static void Require(bool condition, string label)
{
    if (!condition) throw new Exception(label);
}

static string Stable(string tag, bool draft = false, bool prerelease = false) =>
    JsonSerializer.Serialize(new { tag_name = tag, draft, prerelease, html_url = "https://example.org/untrusted" });

sealed class FakeClock : TimeProvider
{
    private DateTimeOffset now = DateTimeOffset.UnixEpoch;
    public override DateTimeOffset GetUtcNow() => now;
    public void Advance(TimeSpan elapsed) => now += elapsed;
}

sealed class FakeGitHub : HttpMessageHandler
{
    public int Count;
    public string Body = "";
    public bool Offline;
    public TaskCompletionSource? Pause;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.Method != HttpMethod.Get || request.RequestUri?.AbsoluteUri !=
            "https://api.github.com/repos/chillyfrog123/NetSwitch/releases/latest")
            throw new Exception("Unexpected release request.");
        Count++;
        if (Pause is not null) await Pause.Task.WaitAsync(token);
        if (Offline) throw new HttpRequestException("Offline");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Body) };
    }
}
