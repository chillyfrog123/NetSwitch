$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$request = [Console]::In.ReadToEnd() | ConvertFrom-Json
$p = $request.payload

function AdapterIndex($id) {
    $guid = [guid]$id
    $adapters = @(Get-NetAdapter -IncludeHidden | Where-Object { [guid]$_.InterfaceGuid -eq $guid })
    if ($adapters.Count -ne 1) { throw 'Adapter identity is absent or ambiguous.' }
    return [int]$adapters[0].InterfaceIndex
}
function DefaultPrefix($family) { if ($family -eq 'IPv4') { return '0.0.0.0/0' } else { return '::/0' } }
function DnsObject($idx, $family) { Get-DnsClientServerAddress -InterfaceIndex $idx -AddressFamily $family }
function ManualAddresses($idx, $family) {
    @(Get-NetIPAddress -InterfaceIndex $idx -AddressFamily $family -PolicyStore ActiveStore -ErrorAction SilentlyContinue | Where-Object { $_.PrefixOrigin -eq 'Manual' })
}
function Defaults($idx, $family) {
    @(Get-NetRoute -InterfaceIndex $idx -AddressFamily $family -DestinationPrefix (DefaultPrefix $family) -PolicyStore ActiveStore -ErrorAction SilentlyContinue)
}
function RemoveManual($idx, $family) {
    ManualAddresses $idx $family | Remove-NetIPAddress -Confirm:$false -ErrorAction Stop
    Defaults $idx $family | Where-Object { $_.Protocol -eq 'NetMgmt' } | Remove-NetRoute -Confirm:$false -ErrorAction Stop
}
function SetDns($idx, $family, $automatic, $servers) {
    $objects = @(DnsObject $idx $family)
    if ($objects.Count -eq 0) { throw 'DNS family configuration is unavailable.' }
    if ($automatic) { $objects | Set-DnsClientServerAddress -ResetServerAddresses -ErrorAction Stop }
    else { $objects | Set-DnsClientServerAddress -ServerAddresses @($servers) -ErrorAction Stop }
}
function CaptureFamily($id, $idx, $family) {
    $iface = Get-NetIPInterface -InterfaceIndex $idx -AddressFamily $family -PolicyStore ActiveStore
    $regFamily = if ($family -eq 'IPv4') { 'Tcpip' } else { 'Tcpip6' }
    $regPath = 'HKLM:\SYSTEM\CurrentControlSet\Services\' + $regFamily + '\Parameters\Interfaces\{' + ([guid]$id).ToString() + '}'
    $registry = Get-ItemProperty -LiteralPath $regPath -ErrorAction SilentlyContinue
    $manualDns = if ($registry) { [string]$registry.NameServer } else { '' }
    [ordered]@{
        family=$family; dhcp=[string]$iface.Dhcp; routerDiscovery=[string]$iface.RouterDiscovery;
        automaticMetric=[string]$iface.AutomaticMetric; interfaceMetric=[int]$iface.InterfaceMetric;
        dnsAutomatic=[string]::IsNullOrWhiteSpace($manualDns);
        dnsServers=@((DnsObject $idx $family).ServerAddresses | ForEach-Object { [string]$_ });
        addresses=@(Get-NetIPAddress -InterfaceIndex $idx -AddressFamily $family -PolicyStore ActiveStore | ForEach-Object {
            @{ address=[string]$_.IPAddress; prefixLength=[int]$_.PrefixLength; prefixOrigin=[string]$_.PrefixOrigin; skipAsSource=[bool]$_.SkipAsSource }
        });
        defaultRoutes=@(Defaults $idx $family | ForEach-Object {
            @{ nextHop=[string]$_.NextHop; routeMetric=[int]$_.RouteMetric; protocol=[string]$_.Protocol }
        })
    }
}
function CheckRestored($id, $idx, $f) {
    $s = CaptureFamily $id $idx ([string]$f.family)
    if ($s.dhcp -ne $f.dhcp -or $s.routerDiscovery -ne $f.routerDiscovery -or $s.automaticMetric -ne $f.automaticMetric) { throw 'Restored addressing/metric policy failed readback.' }
    if ($f.automaticMetric -eq 'Disabled' -and $s.interfaceMetric -ne $f.interfaceMetric) { throw 'Restored interface metric failed readback.' }
    if ([bool]$s.dnsAutomatic -ne [bool]$f.dnsAutomatic) { throw 'Restored DNS origin failed readback.' }
    if (-not [bool]$f.dnsAutomatic -and (@($s.dnsServers) -join ',') -ne (@($f.dnsServers) -join ',')) { throw 'Restored DNS list failed readback.' }
    foreach ($a in @($f.addresses)) {
        if ($a.prefixOrigin -eq 'Manual') {
            if (@($s.addresses | Where-Object { $_.address -eq $a.address -and $_.prefixLength -eq $a.prefixLength -and $_.skipAsSource -eq $a.skipAsSource }).Count -eq 0) { throw 'Restored manual address failed readback.' }
        } elseif ($a.prefixOrigin -in @('Dhcp','RouterAdvertisement')) {
            if (@($s.addresses | Where-Object { $_.prefixOrigin -eq $a.prefixOrigin }).Count -eq 0) { throw 'Automatic address has not been reacquired.' }
        }
    }
    foreach ($r in @($f.defaultRoutes)) {
        if (@($s.defaultRoutes | Where-Object { $_.nextHop -eq $r.nextHop -and $_.protocol -eq $r.protocol -and $_.routeMetric -eq $r.routeMetric }).Count -eq 0) { throw 'Restored default route has not been confirmed.' }
    }
}

switch ([string]$request.operation) {
    'Capture' {
        $result = @(foreach ($id in @($p.adapterIds)) {
            $idx = AdapterIndex $id
            $families = @(foreach ($family in @('IPv4','IPv6')) {
                $present = @(Get-NetIPInterface -InterfaceIndex $idx -AddressFamily $family -PolicyStore ActiveStore -ErrorAction SilentlyContinue)
                if ($present.Count -gt 0) { CaptureFamily $id $idx $family }
            })
            @{ adapterId=([guid]$id).ToString(); families=$families }
        })
        ConvertTo-Json -InputObject $result -Depth 15 -Compress
    }
    'Apply' {
        $idx = AdapterIndex $p.adapterId
        # Reject every unsupported original default before changing either address family.
        foreach ($f in @($p.families | Where-Object { $_.mode -ne 'Unchanged' })) {
            if (@(Defaults $idx ([string]$f.family) | Where-Object { [string]$_.Protocol -notin @('NetMgmt','Dhcp','Icmp') }).Count -gt 0) { throw 'Unsupported default-route protocol; no configuration was changed.' }
        }
        foreach ($f in @($p.families)) {
            if ($f.mode -eq 'Unchanged') { continue }
            $family = [string]$f.family
            if ($family -notin @('IPv4','IPv6')) { throw 'Invalid address family.' }
            RemoveManual $idx $family
            if ($f.mode -eq 'Automatic') {
                Set-NetIPInterface -InterfaceIndex $idx -AddressFamily $family -PolicyStore ActiveStore -Dhcp Enabled -ErrorAction Stop
                if ($family -eq 'IPv6') { Set-NetIPInterface -InterfaceIndex $idx -AddressFamily $family -PolicyStore ActiveStore -RouterDiscovery Enabled -ErrorAction Stop }
            } elseif ($f.mode -eq 'Static') {
                Set-NetIPInterface -InterfaceIndex $idx -AddressFamily $family -PolicyStore ActiveStore -Dhcp Disabled -ErrorAction Stop
                if ($family -eq 'IPv6') { Set-NetIPInterface -InterfaceIndex $idx -AddressFamily $family -PolicyStore ActiveStore -RouterDiscovery Disabled -ErrorAction Stop }
                # Only this enrolled adapter's family default routes are replaced. More-specific routes survive.
                Defaults $idx $family | Remove-NetRoute -Confirm:$false -ErrorAction Stop
                foreach ($a in @($f.addresses)) {
                    New-NetIPAddress -InterfaceIndex $idx -AddressFamily $family -IPAddress ([string]$a.address) -PrefixLength ([byte]$a.prefixLength) -PolicyStore ActiveStore -ErrorAction Stop | Out-Null
                }
                if ($f.gateway) { New-NetRoute -InterfaceIndex $idx -AddressFamily $family -DestinationPrefix (DefaultPrefix $family) -NextHop ([string]$f.gateway) -RouteMetric 0 -PolicyStore ActiveStore -ErrorAction Stop | Out-Null }
            } else { throw 'Invalid addressing mode.' }
            Set-NetIPInterface -InterfaceIndex $idx -AddressFamily $family -PolicyStore ActiveStore -AutomaticMetric Disabled -InterfaceMetric ([uint32]$f.metric) -ErrorAction Stop
            SetDns $idx $family (@($f.dnsServers).Count -eq 0) @($f.dnsServers)
            $readback = Get-NetIPInterface -InterfaceIndex $idx -AddressFamily $family -PolicyStore ActiveStore
            if ($readback.InterfaceMetric -ne [uint32]$f.metric -or [string]$readback.AutomaticMetric -ne 'Disabled') { throw 'Configured interface metric failed readback.' }
        }
        'null'
    }
    'PreferRoutes' {
        $family = [string]$p.family
        if ($family -notin @('IPv4','IPv6')) { throw 'Invalid address family.' }
        # Normalize BOTH terms of effective default-route cost. Existing 9000+ metrics cannot defeat preference.
        foreach ($id in @($p.managedAdapterIds)) {
            $idx = AdapterIndex $id
            $preferred = ([guid]$id -eq [guid]$p.preferredAdapterId)
            $interfaceMetric = if ($preferred) { 5 } else { 50 }
            $routeMetric = if ($preferred) { 0 } else { 100 }
            $interfaces = @(Get-NetIPInterface -InterfaceIndex $idx -AddressFamily $family -PolicyStore ActiveStore -ErrorAction SilentlyContinue)
            if ($interfaces.Count -eq 0) { continue }
            $defaultRoutes = @(Defaults $idx $family)
            if ($defaultRoutes.Count -eq 0) { continue }
            Set-NetIPInterface -InterfaceIndex $idx -AddressFamily $family -PolicyStore ActiveStore -AutomaticMetric Disabled -InterfaceMetric $interfaceMetric -ErrorAction Stop
            $defaultRoutes | Set-NetRoute -RouteMetric $routeMetric -ErrorAction Stop
            $readback = Get-NetIPInterface -InterfaceIndex $idx -AddressFamily $family -PolicyStore ActiveStore
            if ($readback.InterfaceMetric -ne $interfaceMetric -or [string]$readback.AutomaticMetric -ne 'Disabled') { throw 'Route preference interface metric failed readback.' }
            if (@(Defaults $idx $family | Where-Object { $_.RouteMetric -ne $routeMetric }).Count -gt 0) { throw 'Default-route preference failed readback.' }
        }
        'null'
    }
    'Restore' {
        $idx = AdapterIndex $p.adapterId
        $failures = [System.Collections.Generic.List[string]]::new()
        foreach ($f in @($p.families)) {
            try {
                $family = [string]$f.family
                if ($family -notin @('IPv4','IPv6')) { throw 'Invalid address family.' }
                RemoveManual $idx $family
                Set-NetIPInterface -InterfaceIndex $idx -AddressFamily $family -PolicyStore ActiveStore -Dhcp ([string]$f.dhcp) -RouterDiscovery ([string]$f.routerDiscovery) -AutomaticMetric Disabled -InterfaceMetric ([uint32]$f.interfaceMetric) -ErrorAction Stop
                foreach ($a in @($f.addresses | Where-Object { $_.prefixOrigin -eq 'Manual' })) {
                    New-NetIPAddress -InterfaceIndex $idx -AddressFamily $family -IPAddress ([string]$a.address) -PrefixLength ([byte]$a.prefixLength) -SkipAsSource ([bool]$a.skipAsSource) -PolicyStore ActiveStore -ErrorAction Stop | Out-Null
                }
                # New-NetIPAddress can disable DHCP even for a restored manual alias.
                Set-NetIPInterface -InterfaceIndex $idx -AddressFamily $family -PolicyStore ActiveStore -Dhcp ([string]$f.dhcp) -RouterDiscovery ([string]$f.routerDiscovery) -ErrorAction Stop
                foreach ($r in @($f.defaultRoutes)) {
                    $existing = @(Defaults $idx $family | Where-Object { $_.NextHop -eq [string]$r.nextHop })
                    if ($existing.Count -gt 0) { $existing | Set-NetRoute -RouteMetric ([uint32]$r.routeMetric) -ErrorAction Stop }
                    elseif ($r.protocol -eq 'NetMgmt') { New-NetRoute -InterfaceIndex $idx -AddressFamily $family -DestinationPrefix (DefaultPrefix $family) -NextHop ([string]$r.nextHop) -RouteMetric ([uint32]$r.routeMetric) -PolicyStore ActiveStore -ErrorAction Stop | Out-Null }
                    # DHCP/SLAAC routes and addresses are reacquired by their original protocol, never pinned static.
                }
            } catch { $failures.Add($_.Exception.Message) }
            # Restore policy/DNS even when an earlier address or route failed. The journal remains pending.
            try { Set-NetIPInterface -InterfaceIndex $idx -AddressFamily ([string]$f.family) -PolicyStore ActiveStore -Dhcp ([string]$f.dhcp) -RouterDiscovery ([string]$f.routerDiscovery) -ErrorAction Stop } catch { $failures.Add($_.Exception.Message) }
            try { SetDns $idx ([string]$f.family) ([bool]$f.dnsAutomatic) @($f.dnsServers) } catch { $failures.Add($_.Exception.Message) }
            try { Set-NetIPInterface -InterfaceIndex $idx -AddressFamily ([string]$f.family) -PolicyStore ActiveStore -AutomaticMetric ([string]$f.automaticMetric) -ErrorAction Stop } catch { $failures.Add($_.Exception.Message) }
            # DHCP/RA may reacquire asynchronously. Failure retains the durable recovery journal.
            for ($attempt=0; $attempt -lt 12; $attempt++) {
                try {
                    foreach ($r in @($f.defaultRoutes | Where-Object { $_.protocol -in @('Dhcp','Icmp') })) {
                        Defaults $idx ([string]$f.family) | Where-Object { $_.NextHop -eq [string]$r.nextHop -and [string]$_.Protocol -eq [string]$r.protocol } | Set-NetRoute -RouteMetric ([uint32]$r.routeMetric) -ErrorAction Stop
                    }
                    CheckRestored $p.adapterId $idx $f
                    break
                } catch {
                    if ($attempt -eq 11) { $failures.Add($_.Exception.Message) }
                    else { Start-Sleep -Milliseconds 250 }
                }
            }
        }
        if ($failures.Count -gt 0) { throw ($failures -join '; ') }
        'null'
    }
    default { throw 'Unsupported networking operation.' }
}
