using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using NetSwitch.Core;

namespace NetSwitch.Networking;

public enum WindowsOperation { Capture, Apply, PreferRoutes, Restore }
public interface IWindowsCommandRunner
{
    Task<string> ExecuteAsync(WindowsOperation operation, string json, CancellationToken cancellationToken);
}
public sealed record NativeAddress(string Address, int PrefixLength, string PrefixOrigin, bool SkipAsSource);
public sealed record NativeRoute(string NextHop, int RouteMetric, string Protocol);
public sealed record NativeFamilyState(string Family, string Dhcp, string RouterDiscovery,
    string AutomaticMetric, int InterfaceMetric, bool DnsAutomatic, string[] DnsServers,
    NativeAddress[] Addresses, NativeRoute[] DefaultRoutes);
public sealed record NativeAdapterState(Guid AdapterId, NativeFamilyState[] Families);

/// <summary>Live changes require both administrator opt-in and the service's current enrollment guard.</summary>
public sealed class WindowsNetworkBackend(bool allowLiveChanges, Func<Guid, bool> isEnrolled,
    IWindowsCommandRunner? runner = null) : INetworkBackend
{
    public static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web);
    private readonly IWindowsCommandRunner _runner = runner ?? new PowerShellWindowsCommandRunner();

    public Task<IReadOnlyList<AdapterInfo>> DiscoverAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = new List<AdapterInfo>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (!Guid.TryParse(adapter.Id, out var id)) continue;
            var properties = adapter.GetIPProperties();
            var statistics = adapter.GetIPStatistics();
            result.Add(new(id, adapter.Name, adapter.Description, adapter.OperationalStatus == OperationalStatus.Up,
                properties.UnicastAddresses.Select(a => a.Address.ToString()).ToArray(),
                properties.GatewayAddresses.Select(a => a.Address.ToString()).ToArray(),
                statistics.BytesReceived, statistics.BytesSent,
                adapter.Supports(NetworkInterfaceComponent.IPv4) ? properties.GetIPv4Properties()?.Index ?? 0 : 0,
                adapter.Supports(NetworkInterfaceComponent.IPv6) ? properties.GetIPv6Properties()?.Index ?? 0 : 0));
        }
        return Task.FromResult<IReadOnlyList<AdapterInfo>>(result);
    }

    public async Task<IReadOnlyList<AdapterSnapshot>> CaptureAsync(IReadOnlyCollection<Guid> adapterIds, CancellationToken cancellationToken)
    {
        ValidateIds(adapterIds);
        var json = await _runner.ExecuteAsync(WindowsOperation.Capture, Serialize(new { adapterIds }), cancellationToken);
        var states = JsonSerializer.Deserialize<NativeAdapterState[]>(json, JsonOptions)
            ?? throw new InvalidDataException("Windows returned no adapter snapshot.");
        if (states.Length != adapterIds.Distinct().Count() || states.Any(s => !adapterIds.Contains(s.AdapterId))
            || states.Select(s => s.AdapterId).Distinct().Count() != states.Length)
            throw new InvalidDataException("Snapshot does not match the requested adapters.");
        foreach (var state in states) ValidateState(state);
        return states.Select(s => new AdapterSnapshot(s.AdapterId, Serialize(s))).ToArray();
    }

    public async Task ApplyConfigurationAsync(AdapterConfiguration configuration, CancellationToken cancellationToken)
    {
        Guard([configuration.AdapterId]);
        ValidateConfiguration(configuration.IPv4, IpFamily.IPv4);
        ValidateConfiguration(configuration.IPv6, IpFamily.IPv6);
        await _runner.ExecuteAsync(WindowsOperation.Apply, Serialize(new
        {
            configuration.AdapterId,
            families = new[] { ToNative(configuration.IPv4, IpFamily.IPv4), ToNative(configuration.IPv6, IpFamily.IPv6) }
        }), cancellationToken);
    }

    public async Task SetPreferredRoutesAsync(IpFamily family, Guid preferredAdapterId,
        IReadOnlyCollection<Guid> managedAdapterIds, CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(family)) throw new ArgumentOutOfRangeException(nameof(family));
        Guard(managedAdapterIds);
        if (!managedAdapterIds.Contains(preferredAdapterId)) throw new ArgumentException("Preferred adapter must be managed.");
        await _runner.ExecuteAsync(WindowsOperation.PreferRoutes,
            Serialize(new { family = family.ToString(), preferredAdapterId, managedAdapterIds }), cancellationToken);
    }

    public async Task RestoreAsync(IReadOnlyList<AdapterSnapshot> snapshots, CancellationToken cancellationToken)
    {
        Guard(snapshots.Select(s => s.AdapterId).ToArray());
        var states = snapshots.Select(s =>
        {
            var state = JsonSerializer.Deserialize<NativeAdapterState>(s.Payload, JsonOptions)
                ?? throw new ArgumentException("Invalid snapshot.");
            if (state.AdapterId != s.AdapterId) throw new ArgumentException("Snapshot adapter identity mismatch.");
            ValidateState(state);
            return state;
        }).ToArray();
        // Best effort across every adapter; a failure is surfaced so the durable journal is retained.
        var failures = new List<Exception>();
        foreach (var state in states)
        {
            try { await _runner.ExecuteAsync(WindowsOperation.Restore, Serialize(state), cancellationToken); }
            catch (Exception exception) { failures.Add(exception); }
        }
        if (failures.Count != 0) throw new AggregateException("One or more adapters could not be restored.", failures);
    }

    private void Guard(IReadOnlyCollection<Guid> ids)
    {
        if (!allowLiveChanges) throw new InvalidOperationException("Live networking is disabled. An administrator must explicitly enable it.");
        ValidateIds(ids);
        foreach (var id in ids) if (!isEnrolled(id)) throw new UnauthorizedAccessException($"Adapter {id} is not enrolled.");
    }
    private static void ValidateIds(IReadOnlyCollection<Guid> ids)
    {
        if (ids.Count == 0 || ids.Count > 128 || ids.Any(id => id == Guid.Empty) || ids.Distinct().Count() != ids.Count)
            throw new ArgumentException("Provide between 1 and 128 unique adapter GUIDs.");
    }
    private static object ToNative(IpConfiguration c, IpFamily family) => new
    {
        family = family.ToString(), mode = c.Mode.ToString(), c.Addresses, c.DnsServers, c.Gateway, c.Metric
    };
    internal static void ValidateConfiguration(IpConfiguration configuration, IpFamily family)
    {
        if (!Enum.IsDefined(configuration.Mode)) throw new ArgumentException("Invalid address mode.");
        if (configuration.Mode == AddressMode.Unchanged) return;
        if (configuration.Metric is < 1 or > 9999 || configuration.Addresses.Count > 32 || configuration.DnsServers.Count > 16)
            throw new ArgumentException("Invalid metric or excessive addresses.");
        if (configuration.Mode == AddressMode.Static && configuration.Addresses.Count == 0)
            throw new ArgumentException("Static addressing requires an address.");
        if (configuration.Mode == AddressMode.Automatic && (configuration.Addresses.Count != 0 || configuration.Gateway is not null))
            throw new ArgumentException("Automatic addressing cannot contain static addresses or gateways.");
        foreach (var address in configuration.Addresses)
        {
            ValidateAddress(address.Address, family);
            if (address.PrefixLength < 0 || address.PrefixLength > (family == IpFamily.IPv4 ? 32 : 128))
                throw new ArgumentException("Invalid network prefix.");
        }
        foreach (var dns in configuration.DnsServers) ValidateAddress(dns, family);
        if (configuration.Gateway is not null) ValidateAddress(configuration.Gateway, family);
    }
    internal static void ValidateState(NativeAdapterState state)
    {
        if (state.AdapterId == Guid.Empty || state.Families is null || state.Families.Length is < 1 or > 2
            || state.Families.Select(f => f.Family).Distinct().Count() != state.Families.Length)
            throw new ArgumentException("Invalid adapter state.");
        foreach (var f in state.Families)
        {
            if (!Enum.TryParse<IpFamily>(f.Family, out var family) || !Enum.IsDefined(family)
                || f.Dhcp is not ("Enabled" or "Disabled") || f.RouterDiscovery is not ("Enabled" or "Disabled" or "ControlledByDHCP")
                || f.AutomaticMetric is not ("Enabled" or "Disabled") || f.InterfaceMetric is < 0 or > 9999
                || f.Addresses is null || f.DnsServers is null || f.DefaultRoutes is null
                || f.Addresses.Length > 64 || f.DnsServers.Length > 32 || f.DefaultRoutes.Length > 64)
                throw new ArgumentException("Invalid family snapshot.");
            foreach (var a in f.Addresses)
            {
                ValidateAddress(a.Address, family);
                if (a.PrefixLength < 0 || a.PrefixLength > (family == IpFamily.IPv4 ? 32 : 128)
                    || a.PrefixOrigin is not ("Manual" or "Dhcp" or "RouterAdvertisement" or "WellKnown" or "Other"))
                    throw new ArgumentException("Invalid address snapshot.");
            }
            foreach (var dns in f.DnsServers) ValidateAddress(dns, family);
            foreach (var route in f.DefaultRoutes)
            {
                ValidateAddress(route.NextHop, family);
                if (route.RouteMetric is < 0 or > ushort.MaxValue || route.Protocol is not ("NetMgmt" or "Dhcp" or "Icmp"))
                    throw new ArgumentException("Invalid default route snapshot.");
            }
        }
    }
    private static void ValidateAddress(string address, IpFamily family)
    {
        var expected = family == IpFamily.IPv4 ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6;
        if (!IPAddress.TryParse(address, out var parsed) || parsed.AddressFamily != expected)
            throw new ArgumentException("An IP address is invalid or belongs to the other address family.");
    }
    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, JsonOptions);
}

/// <summary>Runs only the embedded, fixed operation dispatcher; JSON never becomes executable text.</summary>
public sealed class PowerShellWindowsCommandRunner : IWindowsCommandRunner
{
    public async Task<string> ExecuteAsync(WindowsOperation operation, string json, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows networking requires Windows.");
        if (!Enum.IsDefined(operation)) throw new ArgumentOutOfRangeException(nameof(operation));
        if (json.Length > 1024 * 1024) throw new ArgumentException("Operation input is too large.");
        using var payload = JsonDocument.Parse(json);
        var assembly = typeof(PowerShellWindowsCommandRunner).Assembly;
        using var scriptStream = assembly.GetManifestResourceStream("NetSwitch.Networking.WindowsBackend.ps1")
            ?? throw new InvalidOperationException("Embedded Windows backend is missing.");
        using var scriptReader = new StreamReader(scriptStream);
        var script = await scriptReader.ReadToEndAsync(cancellationToken);
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
            gzip.Write(Encoding.UTF8.GetBytes(script));
        // Only the trusted assembly resource is encoded here; request JSON remains separate stdin data.
        // Compression keeps the fixed dispatcher below Windows' command-line length limit.
        var trustedScript = Convert.ToBase64String(compressed.ToArray());
        var bootstrap = "$m=[IO.MemoryStream]::new([Convert]::FromBase64String('" + trustedScript + "'));"
            + "$z=[IO.Compression.GZipStream]::new($m,[IO.Compression.CompressionMode]::Decompress);"
            + "$r=[IO.StreamReader]::new($z);& ([ScriptBlock]::Create($r.ReadToEnd()))";
        var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(bootstrap)) })
            start.ArgumentList.Add(arg);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        using var process = Process.Start(start) ?? throw new IOException("Could not start the Windows networking dispatcher.");
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var errors = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            var envelope = JsonSerializer.Serialize(new { operation = operation.ToString(), payload = payload.RootElement }, WindowsNetworkBackend.JsonOptions);
            await process.StandardInput.WriteAsync(envelope.AsMemory(), timeout.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            var stdout = await output;
            var stderr = await errors;
            if (process.ExitCode != 0) throw new IOException($"Windows networking operation {operation} failed: {stderr.Trim()}");
            if (stdout.Length > 4 * 1024 * 1024) throw new IOException("Windows response is too large.");
            return stdout.Trim();
        }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
    }
}
