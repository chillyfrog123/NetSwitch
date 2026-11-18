$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$service = Join-Path $repo 'artifacts\publish\service\NetSwitch.Service.exe'
$dashboard = Join-Path $repo 'artifacts\publish\app\NetSwitch.App.exe'
if (!(Test-Path -LiteralPath $service) -or !(Test-Path -LiteralPath $dashboard)) { throw 'Run scripts/build.ps1 -Package first.' }
$pipe = 'NetSwitch.Preview.' + [Guid]::NewGuid().ToString('N')
$process = Start-Process -FilePath $service -ArgumentList @('--simulation','--seed-demo','--pipe',$pipe) -WindowStyle Hidden -PassThru
try {
    $app = Start-Process -FilePath $dashboard -ArgumentList @('--simulation','--pipe',$pipe) -PassThru
    $app.WaitForExit()
} finally {
    if (!$process.HasExited) { Stop-Process -Id $process.Id }
}
