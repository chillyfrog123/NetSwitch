# The hosted Windows image includes DevCon (WDK) and the signed inbox netloop driver.
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'This check requires a fresh GitHub-hosted Windows runner.'
}

$devcon = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\Tools" -Filter devcon.exe -Recurse |
    Where-Object { $_.Directory.Name -eq 'x64' } | Select-Object -First 1
if (!$devcon) { throw 'The Windows Driver Kit x64 DevCon utility is missing.' }

function Get-TestDevice {
    Get-CimInstance Win32_PnPEntity -Filter "PNPClass='Net'" |
        Where-Object { $_.HardwareID -contains '*MSLOOP' }
}
function Get-DefaultRoutes {
    Get-NetRoute -PolicyStore ActiveStore | Where-Object DestinationPrefix -in '0.0.0.0/0','::/0' |
        ForEach-Object { "$($_.DestinationPrefix) $($_.InterfaceIndex) $($_.NextHop) $($_.RouteMetric)" } |
        Sort-Object
}

if (Get-TestDevice) { throw 'The runner already has a KM-TEST loopback device.' }
$routes = @(Get-DefaultRoutes)
if (!$routes.Count) { throw 'No runner default route to verify.' }

try {
    & $devcon.FullName install "$env:SystemRoot\inf\netloop.inf" '*MSLOOP'
    if ($LASTEXITCODE -ne 0) { throw "Loopback installation failed (DevCon $LASTEXITCODE)." }

    $deadline = (Get-Date).AddSeconds(30)
    do {
        $devices = @(Get-TestDevice)
        if ($devices.Count -gt 1) { throw 'Ambiguous test device identity.' }
        if ($devices.Count -eq 1) {
            $testAdapter = Get-NetAdapter -IncludeHidden | Where-Object PnPDeviceID -eq $devices[0].DeviceID
            if ($testAdapter) { break }
        }
        Start-Sleep -Milliseconds 500
    } while ((Get-Date) -lt $deadline)
    if (!$testAdapter -or $testAdapter.InterfaceDescription -notlike 'Microsoft KM-TEST Loopback Adapter*') {
        throw 'Windows did not enumerate the new loopback network adapter.'
    }
    if (Get-NetRoute -InterfaceIndex $testAdapter.ifIndex -ErrorAction SilentlyContinue |
        Where-Object DestinationPrefix -in '0.0.0.0/0','::/0') {
        throw 'The disposable adapter has a default route.'
    }

    $env:NETSWITCH_TEST_ADAPTER = ([guid]$testAdapter.InterfaceGuid).ToString()
    dotnet run --project "$PSScriptRoot/ManualServiceChecks.csproj" -c Release -- --native-guard-ci
    if ($LASTEXITCODE -ne 0) { throw "Native guard checks failed ($LASTEXITCODE)." }

    $restored = Get-NetAdapter -IncludeHidden | Where-Object InterfaceGuid -eq $testAdapter.InterfaceGuid
    if (!$restored -or [int]$restored.InterfaceAdminStatus -ne 1) { throw 'The loopback adapter is still disabled.' }
    if (Compare-Object $routes @(Get-DefaultRoutes)) { throw 'The runner default routes changed.' }
}
finally {
    Remove-Item Env:NETSWITCH_TEST_ADAPTER -ErrorAction SilentlyContinue
    $owned = @(Get-TestDevice)
    if ($owned.Count -eq 1) {
        & pnputil /remove-device $owned[0].DeviceID
        if ($LASTEXITCODE -ne 0) { throw "Removing the disposable adapter failed ($LASTEXITCODE)." }
    }
}
