using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using Microsoft.Win32;

namespace NetSwitch.Tray;

public enum ReleaseKind { Unknown, Current, Available, Failed }
public sealed record ReleaseStatus(ReleaseKind Kind, string? Version = null, Uri? ReleasePage = null);

public sealed class ReleaseChecker : IDisposable
{
    private const string Repository = "chillyfrog123/NetSwitch";
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(20),
        MaxResponseContentBufferSize = 4 * 1024 * 1024
    };

    private readonly object gate = new();
    private readonly HttpClient client;
    private readonly TimeProvider clock;
    private readonly Version installed;
    private readonly string cachePath;
    private readonly CancellationTokenSource shutdown = new();
    private ITimer? timer;
    private Task? pending;
    private bool disposed;
    private DateTimeOffset due;
    private ReleaseStatus status = new(ReleaseKind.Unknown);

    private sealed record Cache(DateTimeOffset Due, string? Tag);
    public event EventHandler? Changed;
    public ReleaseStatus Status { get { lock (gate) return status; } }

    public ReleaseChecker() : this(Client, TimeProvider.System,
        Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NetSwitch", "release-check.json")) { }

    internal ReleaseChecker(HttpClient client, TimeProvider clock, Version installed, string cachePath)
    {
        this.client = client;
        this.clock = clock;
        this.installed = Normalize(installed);
        this.cachePath = cachePath;
        try
        {
            Cache? cache = JsonSerializer.Deserialize<Cache>(File.ReadAllText(cachePath));
            if (cache is not null && cache.Due <= clock.GetUtcNow() + Interval)
            {
                status = Describe(cache.Tag);
                due = cache.Due;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException) { }
    }

    public void Start()
    {
        lock (gate)
        {
            if (disposed || timer is not null) return;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            timer = clock.CreateTimer(state => { _ = CheckIfDueAsync(); }, null, TimeSpan.Zero, TimeSpan.FromMinutes(1));
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs args)
    {
        if (args.Mode == PowerModes.Resume) Resume();
    }

    public void Resume() => _ = CheckIfDueAsync();

    internal Task CheckIfDueAsync()
    {
        TaskCompletionSource finished;
        lock (gate)
        {
            if (disposed) return Task.CompletedTask;
            if (pending is not null) return pending;
            var now = clock.GetUtcNow();
            if (now < due && due <= now + Interval) return Task.CompletedTask;
            finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
            pending = finished.Task;
        }
        _ = CheckAsync(finished);
        return finished.Task;
    }

    private async Task CheckAsync(TaskCompletionSource finished)
    {
        try
        {
            string? tag = null;
            ReleaseStatus result;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repository}/releases/latest");
                request.Headers.UserAgent.ParseAdd($"NetSwitch/{installed}");
                request.Headers.Accept.ParseAdd("application/vnd.github+json");
                using var response = await client.SendAsync(request, shutdown.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(shutdown.Token).ConfigureAwait(false));
                var root = json.RootElement;
                if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean())
                    throw new FormatException("Expected a stable release.");
                tag = root.GetProperty("tag_name").GetString() ?? throw new FormatException("Missing release tag.");
                result = Describe(tag);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or
                JsonException or FormatException or InvalidOperationException or KeyNotFoundException)
            {
                tag = null;
                result = new(ReleaseKind.Failed);
            }
            lock (gate)
            {
                if (disposed) return;
                due = clock.GetUtcNow() + Interval;
                Save(new(due, tag));
                status = result;
            }
            Changed?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            lock (gate)
            {
                pending = null;
                if (disposed) shutdown.Dispose();
            }
            finished.TrySetResult();
        }
    }

    private ReleaseStatus Describe(string? tag)
    {
        if (tag is null) return new(ReleaseKind.Failed);
        string number = tag.StartsWith('v') || tag.StartsWith('V') ? tag[1..] : tag;
        if (number.Length == 0 || number.Any(c => c != '.' && !char.IsAsciiDigit(c))
            || !Version.TryParse(number, out var latest))
            throw new FormatException("Expected a numeric release version.");
        return Normalize(latest) > installed
            ? new(ReleaseKind.Available, number, new Uri($"https://github.com/{Repository}/releases/tag/{tag}"))
            : new(ReleaseKind.Current);
    }

    private static Version Normalize(Version version) =>
        new(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));

    private void Save(Cache cache)
    {
        var temp = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
            File.WriteAllText(temp, JsonSerializer.Serialize(cache));
            File.Move(temp, cachePath, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            if (timer is not null)
            {
                SystemEvents.PowerModeChanged -= OnPowerModeChanged;
                timer.Dispose();
            }
            shutdown.Cancel();
            if (pending is null) shutdown.Dispose();
        }
    }
}
