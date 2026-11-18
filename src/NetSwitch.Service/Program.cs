using System.Security.Principal;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting.WindowsServices;
using NetSwitch.Core;
using NetSwitch.IPC;
using NetSwitch.Networking;
using NetSwitch.Storage;

namespace NetSwitch.Service;

internal sealed record ServiceSettings(bool EnableNetworkChanges = false);

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        bool simulationTransport = args.Contains("--simulation", StringComparer.Ordinal);
        bool service = WindowsServiceHelpers.IsWindowsService();
        if (!simulationTransport && !service)
        {
            Console.WriteLine("NetSwitch.Service --simulation [--data-dir PATH] [--pipe NAME] [--seed-demo]\nLive mode is available only to the installed LocalSystem service through protected service-settings.json.");
            return 0;
        }
        try
        {
            bool system = WindowsIdentity.GetCurrent().IsSystem;
            if (service && !system) throw new InvalidOperationException("The installed service must run as LocalSystem.");
            var dataPath = simulationTransport
                ? Option(args, "--data-dir") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NetSwitch", "Simulation")
                : ProtectedDataDirectory.DefaultPath;
            ProtectedDataDirectory.Prepare(dataPath, service);
            using var ownership = new FileStream(Path.Combine(dataPath, "service.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var settingsPath = Path.Combine(dataPath, "service-settings.json");
            var settings = File.Exists(settingsPath) && !simulationTransport
                ? JsonSerializer.Deserialize<ServiceSettings>(await File.ReadAllTextAsync(settingsPath), new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? new()
                : new ServiceSettings();
            bool live = service && settings.EnableNetworkChanges;
            bool simulation = !live;
            var pipeName = simulationTransport ? Option(args, "--pipe") ?? PipeNames.ForCurrentUser() : PipeNames.Default;
            var store = new SqliteStore(Path.Combine(dataPath, "netswitch.db"));
            ServiceEngine? engine = null;
            INetworkBackend backend = live
                ? new WindowsNetworkBackend(true, id => engine?.IsEnrolled(id) == true)
                : new SimulatedNetworkBackend();
            IConnectivityProbe probe = live ? new SourceBoundConnectivityProbe() : new SimulatedConnectivityProbe();
            engine = new(backend, probe, new NativeProfileVerifier(backend, probe), store, simulation);
            var builder = Host.CreateApplicationBuilder(Array.Empty<string>());
            builder.Services.AddWindowsService(options => options.ServiceName = "NetSwitch");
            builder.Services.AddSingleton(engine);
            builder.Services.AddSingleton(new StartupOptions(backend, store,
                simulation && args.Contains("--seed-demo", StringComparer.Ordinal)));
            builder.Services.AddSingleton(new PipeServer(pipeName, simulationTransport, engine.IsController));
            builder.Services.AddHostedService<NetworkWorker>();
            Console.WriteLine($"NetSwitch {(simulation ? "SIMULATION — no host network changes" : "LIVE")} | pipe={pipeName}");
            await builder.Build().RunAsync();
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("NetSwitch startup failed: " + ex.Message);
            return 1;
        }
    }

    private static string? Option(string[] args, string key)
    {
        var index = Array.IndexOf(args, key);
        return index < 0 ? null : index + 1 < args.Length ? args[index + 1] : throw new ArgumentException(key + " needs a value.");
    }

    internal static async Task SeedDemoAsync(ServiceEngine engine, INetworkBackend backend)
    {
        var identity = new ClientIdentity(WindowsIdentity.GetCurrent().User!.Value, true, true);
        var adapters = await backend.DiscoverAsync(default);
        foreach (var adapter in adapters)
            _ = await engine.HandleAsync(new("enroll-adapter", Id: adapter.Id, Enabled: true), identity, default);
        foreach (var preferred in adapters)
        {
            var profile = new NetworkProfile(Guid.NewGuid(), preferred.Name + " preferred", true, preferred.Id,
                adapters.Select(a => new AdapterConfiguration(a.Id,
                    new(AddressMode.Automatic, [], []), new(AddressMode.Automatic, [], []))).ToArray());
            var response = await engine.HandleAsync(new("save-profile", Profile: profile), identity, default);
            if (!response.Success) throw new InvalidOperationException(response.Error);
            if (preferred == adapters[0])
            {
                response = await engine.HandleAsync(new("select-profile", Id: profile.Id), identity, default);
                if (!response.Success) throw new InvalidOperationException(response.Error);
            }
        }
    }
}

internal sealed record StartupOptions(INetworkBackend Backend, SqliteStore Store, bool SeedDemo);

internal sealed class NetworkWorker(ServiceEngine engine, PipeServer server, StartupOptions startup, ILogger<NetworkWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let WindowsServiceLifetime acknowledge SCM startup before potentially slow recovery/DHCP work.
        await engine.InitializeAsync(stoppingToken);
        if (startup.SeedDemo && (await startup.Store.GetProfilesAsync(stoppingToken)).Count == 0)
            await Program.SeedDemoAsync(engine, startup.Backend);
        var pipe = server.RunAsync(engine.HandleAsync, stoppingToken);
        var monitor = MonitorAsync(stoppingToken);
        var completed = await Task.WhenAny(pipe, monitor);
        await completed;
        if (!stoppingToken.IsCancellationRequested) throw new InvalidOperationException("A service worker unexpectedly stopped.");
        await Task.WhenAll(pipe, monitor);
    }

    private async Task MonitorAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var delay = await engine.MonitorOnceAsync(ct);
            logger.LogDebug("Next network sample in {Seconds}s", delay.TotalSeconds);
            await Task.Delay(delay, ct);
        }
    }
}
