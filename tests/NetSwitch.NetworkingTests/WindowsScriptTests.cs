using System.Diagnostics;
using System.Text;
using System.Text.Json;
using NetSwitch.Networking;
using Xunit;

namespace NetSwitch.NetworkingTests;

public sealed class WindowsScriptTests
{
    [Fact]
    public async Task Fixed_dispatcher_overcomes_large_metrics_and_changes_no_dns_addresses_specific_or_unmanaged_routes()
    {
        var prelude = """
            $PSModuleAutoLoadingPreference = 'None'
            Import-Module Microsoft.PowerShell.Utility
            $global:testInterfaces = @(
                [pscustomobject]@{ InterfaceIndex=1; AddressFamily='IPv4'; InterfaceMetric=9000; AutomaticMetric='Enabled' },
                [pscustomobject]@{ InterfaceIndex=2; AddressFamily='IPv4'; InterfaceMetric=1; AutomaticMetric='Disabled' },
                [pscustomobject]@{ InterfaceIndex=3; AddressFamily='IPv4'; InterfaceMetric=8; AutomaticMetric='Enabled' },
                [pscustomobject]@{ InterfaceIndex=1; AddressFamily='IPv6'; InterfaceMetric=88; AutomaticMetric='Enabled' })
            $global:testRoutes = @(
                [pscustomobject]@{ InterfaceIndex=1; AddressFamily='IPv4'; DestinationPrefix='0.0.0.0/0'; RouteMetric=9999 },
                [pscustomobject]@{ InterfaceIndex=2; AddressFamily='IPv4'; DestinationPrefix='0.0.0.0/0'; RouteMetric=1 },
                [pscustomobject]@{ InterfaceIndex=3; AddressFamily='IPv4'; DestinationPrefix='0.0.0.0/0'; RouteMetric=123 },
                [pscustomobject]@{ InterfaceIndex=1; AddressFamily='IPv4'; DestinationPrefix='10.0.0.0/8'; RouteMetric=77 },
                [pscustomobject]@{ InterfaceIndex=1; AddressFamily='IPv6'; DestinationPrefix='::/0'; RouteMetric=66 })
            function Get-NetAdapter { param([switch]$IncludeHidden)
                [pscustomobject]@{ InterfaceIndex=1; InterfaceGuid=[guid]'11111111-1111-1111-1111-111111111111' }
                [pscustomobject]@{ InterfaceIndex=2; InterfaceGuid=[guid]'22222222-2222-2222-2222-222222222222' }
                [pscustomobject]@{ InterfaceIndex=3; InterfaceGuid=[guid]'33333333-3333-3333-3333-333333333333' }
            }
            function Get-NetIPInterface { param($InterfaceIndex,$AddressFamily,$PolicyStore)
                $global:testInterfaces | Where-Object { $_.InterfaceIndex -eq $InterfaceIndex -and $_.AddressFamily -eq $AddressFamily }
            }
            function Set-NetIPInterface { param($InterfaceIndex,$AddressFamily,$PolicyStore,$AutomaticMetric,$InterfaceMetric,$ErrorAction)
                $global:testInterfaces | Where-Object { $_.InterfaceIndex -eq $InterfaceIndex -and $_.AddressFamily -eq $AddressFamily } | ForEach-Object { $_.AutomaticMetric=$AutomaticMetric; $_.InterfaceMetric=$InterfaceMetric }
            }
            function Get-NetRoute { param($InterfaceIndex,$AddressFamily,$DestinationPrefix,$PolicyStore,$ErrorAction)
                $global:testRoutes | Where-Object { $_.InterfaceIndex -eq $InterfaceIndex -and $_.AddressFamily -eq $AddressFamily -and $_.DestinationPrefix -eq $DestinationPrefix }
            }
            function Set-NetRoute { [CmdletBinding()] param([Parameter(ValueFromPipeline=$true)]$InputObject,[int]$RouteMetric)
                process { $InputObject.RouteMetric=$RouteMetric }
            }
            function Set-DnsClientServerAddress { throw 'Unexpected DNS mutation.' }
            function Remove-NetIPAddress { throw 'Unexpected address mutation.' }
            function New-NetIPAddress { throw 'Unexpected address mutation.' }
            function New-NetRoute { throw 'Unexpected route creation.' }
            function Remove-NetRoute { throw 'Unexpected route removal.' }
            function Disable-NetAdapter { throw 'Unexpected adapter disable.' }
            """;
        using var result = await RunScriptAsync(prelude,
            """{"operation":"PreferRoutes","payload":{"family":"IPv4","preferredAdapterId":"11111111-1111-1111-1111-111111111111","managedAdapterIds":["11111111-1111-1111-1111-111111111111","22222222-2222-2222-2222-222222222222"]}}""",
            "ConvertTo-Json -InputObject @{interfaces=$global:testInterfaces;routes=$global:testRoutes} -Depth 5 -Compress");
        var interfaces = result.RootElement.GetProperty("interfaces");
        var routes = result.RootElement.GetProperty("routes");
        Assert.Equal(5, interfaces[0].GetProperty("InterfaceMetric").GetInt32());
        Assert.Equal(50, interfaces[1].GetProperty("InterfaceMetric").GetInt32());
        Assert.Equal(8, interfaces[2].GetProperty("InterfaceMetric").GetInt32());
        Assert.Equal(88, interfaces[3].GetProperty("InterfaceMetric").GetInt32());
        Assert.Equal(0, routes[0].GetProperty("RouteMetric").GetInt32());
        Assert.Equal(100, routes[1].GetProperty("RouteMetric").GetInt32());
        Assert.Equal(123, routes[2].GetProperty("RouteMetric").GetInt32());
        Assert.Equal(77, routes[3].GetProperty("RouteMetric").GetInt32());
        Assert.Equal(66, routes[4].GetProperty("RouteMetric").GetInt32());
    }

    [Fact]
    public async Task Restore_reenables_original_dhcp_after_manual_alias_creation_and_restores_static_dns()
    {
        var prelude = """
            $PSModuleAutoLoadingPreference = 'None'
            Import-Module Microsoft.PowerShell.Utility
            $global:testIface = [pscustomobject]@{ Dhcp='Disabled'; RouterDiscovery='Disabled'; AutomaticMetric='Disabled'; InterfaceMetric=5 }
            $global:testAddresses = [System.Collections.Generic.List[object]]::new()
            $global:testDns = @('203.0.113.53')
            function Get-NetAdapter { param([switch]$IncludeHidden) [pscustomobject]@{InterfaceGuid=[guid]'11111111-1111-1111-1111-111111111111'; InterfaceIndex=1} }
            function Get-NetIPInterface { param($InterfaceIndex,$AddressFamily,$PolicyStore) $global:testIface }
            function Get-ItemProperty { param($LiteralPath,$ErrorAction) [pscustomobject]@{NameServer=($global:testDns -join ',')} }
            function Get-NetIPAddress { param($InterfaceIndex,$AddressFamily,$PolicyStore,$ErrorAction)
                $global:testAddresses.ToArray()
                if ($global:testIface.Dhcp -eq 'Enabled') { [pscustomobject]@{IPAddress='192.0.2.99';PrefixLength=24;PrefixOrigin='Dhcp';SkipAsSource=$false} }
            }
            function Get-NetRoute { param($InterfaceIndex,$AddressFamily,$DestinationPrefix,$PolicyStore,$ErrorAction) }
            function Remove-NetIPAddress { [CmdletBinding()] param([Parameter(ValueFromPipeline=$true)]$InputObject,[switch]$Confirm) process { $global:testAddresses.Remove($InputObject) | Out-Null } }
            function Remove-NetRoute { [CmdletBinding()] param([Parameter(ValueFromPipeline=$true)]$InputObject,[switch]$Confirm) process { throw 'No static routes should be removed.' } }
            function Set-NetIPInterface { param($InterfaceIndex,$AddressFamily,$PolicyStore,$Dhcp,$RouterDiscovery,$AutomaticMetric,$InterfaceMetric,$ErrorAction)
                foreach ($name in @('Dhcp','RouterDiscovery','AutomaticMetric','InterfaceMetric')) { if ($PSBoundParameters.ContainsKey($name)) { $global:testIface.$name=$PSBoundParameters[$name] } }
            }
            function New-NetIPAddress { param($InterfaceIndex,$AddressFamily,$IPAddress,$PrefixLength,$SkipAsSource,$PolicyStore,$ErrorAction)
                $global:testIface.Dhcp='Disabled'
                $global:testAddresses.Add([pscustomobject]@{IPAddress=$IPAddress;PrefixLength=$PrefixLength;PrefixOrigin='Manual';SkipAsSource=[bool]$SkipAsSource})
            }
            function New-NetRoute { throw 'No static default route should be added.' }
            function Get-DnsClientServerAddress { param($InterfaceIndex,$AddressFamily) [pscustomobject]@{InterfaceIndex=1;AddressFamily='IPv4';ServerAddresses=$global:testDns} }
            function Set-DnsClientServerAddress { [CmdletBinding()] param([Parameter(ValueFromPipeline=$true)]$InputObject,[switch]$ResetServerAddresses,[string[]]$ServerAddresses)
                process { if ($ResetServerAddresses) { $global:testDns=@('192.0.2.53') } else { $global:testDns=$ServerAddresses } }
            }
            function Disable-NetAdapter { throw 'Unexpected adapter disable.' }
            """;
        var payload = """{"operation":"Restore","payload":{"adapterId":"11111111-1111-1111-1111-111111111111","families":[{"family":"IPv4","dhcp":"Enabled","routerDiscovery":"Disabled","automaticMetric":"Enabled","interfaceMetric":6000,"dnsAutomatic":false,"dnsServers":["192.0.2.54","192.0.2.55"],"addresses":[{"address":"192.0.2.33","prefixLength":24,"prefixOrigin":"Manual","skipAsSource":true},{"address":"192.0.2.34","prefixLength":24,"prefixOrigin":"Dhcp","skipAsSource":false}],"defaultRoutes":[]}]}}""";
        using var result = await RunScriptAsync(prelude, payload,
            "ConvertTo-Json -InputObject @{iface=$global:testIface;addresses=$global:testAddresses.ToArray();dns=$global:testDns} -Depth 8 -Compress");
        Assert.Equal("Enabled", result.RootElement.GetProperty("iface").GetProperty("Dhcp").GetString());
        Assert.Equal("Enabled", result.RootElement.GetProperty("iface").GetProperty("AutomaticMetric").GetString());
        Assert.Equal(6000, result.RootElement.GetProperty("iface").GetProperty("InterfaceMetric").GetInt32());
        var addresses = result.RootElement.GetProperty("addresses");
        Assert.Equal(1, addresses.GetArrayLength());
        Assert.Equal("192.0.2.33", addresses[0].GetProperty("IPAddress").GetString());
        Assert.Equal(new[] { "192.0.2.54", "192.0.2.55" }, result.RootElement.GetProperty("dns").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public async Task Restore_reports_missing_dynamic_default_instead_of_silently_clearing_recovery_journal()
    {
        var prelude = """
            $PSModuleAutoLoadingPreference='None'
            Import-Module Microsoft.PowerShell.Utility
            function Get-NetAdapter { param([switch]$IncludeHidden) [pscustomobject]@{InterfaceGuid=[guid]'11111111-1111-1111-1111-111111111111';InterfaceIndex=1} }
            function Get-NetIPInterface { param($InterfaceIndex,$AddressFamily,$PolicyStore) [pscustomobject]@{Dhcp='Enabled';RouterDiscovery='Disabled';AutomaticMetric='Enabled';InterfaceMetric=25} }
            function Get-NetIPAddress { param($InterfaceIndex,$AddressFamily,$PolicyStore,$ErrorAction) }
            function Get-NetRoute { param($InterfaceIndex,$AddressFamily,$DestinationPrefix,$PolicyStore,$ErrorAction) }
            function Get-ItemProperty { param($LiteralPath,$ErrorAction) [pscustomobject]@{NameServer=''} }
            function Get-DnsClientServerAddress { param($InterfaceIndex,$AddressFamily) [pscustomobject]@{ServerAddresses=@('192.0.2.53')} }
            function Set-NetIPInterface { param($InterfaceIndex,$AddressFamily,$PolicyStore,$Dhcp,$RouterDiscovery,$AutomaticMetric,$InterfaceMetric,$ErrorAction) }
            function Remove-NetIPAddress { [CmdletBinding()] param([Parameter(ValueFromPipeline=$true)]$InputObject,[switch]$Confirm) process { throw 'Unexpected address removal.' } }
            function Remove-NetRoute { [CmdletBinding()] param([Parameter(ValueFromPipeline=$true)]$InputObject,[switch]$Confirm) process { throw 'Unexpected route removal.' } }
            function Set-DnsClientServerAddress { [CmdletBinding()] param([Parameter(ValueFromPipeline=$true)]$InputObject,[switch]$ResetServerAddresses,[string[]]$ServerAddresses) process {} }
            function Set-NetRoute { [CmdletBinding()] param([Parameter(ValueFromPipeline=$true)]$InputObject,[uint32]$RouteMetric) process {} }
            function New-NetRoute { throw 'A dynamic lease route must never be pinned as static.' }
            """;
        using var error = await RunScriptAsync(prelude,
            """{"operation":"Restore","payload":{"adapterId":"11111111-1111-1111-1111-111111111111","families":[{"family":"IPv4","dhcp":"Enabled","routerDiscovery":"Disabled","automaticMetric":"Enabled","interfaceMetric":25,"dnsAutomatic":true,"dnsServers":["192.0.2.53"],"addresses":[],"defaultRoutes":[{"nextHop":"192.0.2.1","routeMetric":256,"protocol":"Dhcp"}]}]}}""",
            "'{}'", expectedFailure: true);
        Assert.Contains("Restored default route has not been confirmed", error.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Apply_rejects_unsupported_original_default_before_any_address_or_route_mutation()
    {
        var prelude = """
            $PSModuleAutoLoadingPreference='None'
            Import-Module Microsoft.PowerShell.Utility
            function Get-NetAdapter { param([switch]$IncludeHidden) [pscustomobject]@{InterfaceGuid=[guid]'11111111-1111-1111-1111-111111111111';InterfaceIndex=1} }
            function Get-NetRoute { param($InterfaceIndex,$AddressFamily,$DestinationPrefix,$PolicyStore,$ErrorAction) [pscustomobject]@{Protocol='Other';NextHop='192.0.2.1';RouteMetric=25} }
            function Get-NetIPAddress { throw 'Unexpected address mutation path.' }
            function Remove-NetRoute { throw 'Unexpected route mutation.' }
            function Set-NetIPInterface { throw 'Unexpected interface mutation.' }
            """;
        using var error = await RunScriptAsync(prelude,
            """{"operation":"Apply","payload":{"adapterId":"11111111-1111-1111-1111-111111111111","families":[{"family":"IPv4","mode":"Static","metric":25,"addresses":[{"address":"192.0.2.8","prefixLength":24}],"dnsServers":[],"gateway":"192.0.2.1"},{"family":"IPv6","mode":"Unchanged"}]}}""",
            "'{}'", expectedFailure: true);
        Assert.Contains("Unsupported default-route protocol; no configuration was changed", error.RootElement.GetProperty("error").GetString());
    }

    private static async Task<JsonDocument> RunScriptAsync(string prelude, string envelope, string postlude, bool expectedFailure = false)
    {
        using var resource = typeof(WindowsNetworkBackend).Assembly.GetManifestResourceStream("NetSwitch.Networking.WindowsBackend.ps1")!;
        using var reader = new StreamReader(resource);
        var script = prelude + Environment.NewLine + await reader.ReadToEndAsync() + Environment.NewLine + postlude;
        var scriptPath = Path.Combine(Path.GetTempPath(), $"netswitch-script-test-{Guid.NewGuid():N}.ps1");
        try
        {
            await File.WriteAllTextAsync(scriptPath, script, new UTF8Encoding(false));
            var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
            var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", scriptPath }) start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            await process.StandardInput.WriteAsync(envelope);
            process.StandardInput.Close();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try { await process.WaitForExitAsync(deadline.Token); }
            catch { if (!process.HasExited) process.Kill(entireProcessTree: true); throw; }
            var stderr = await errors;
            if (expectedFailure)
            {
                Assert.NotEqual(0, process.ExitCode);
                return JsonDocument.Parse(JsonSerializer.Serialize(new { error = stderr }));
            }
            Assert.True(process.ExitCode == 0, stderr);
            var lines = (await output).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            return JsonDocument.Parse(lines[^1]);
        }
        finally { File.Delete(scriptPath); }
    }
}
