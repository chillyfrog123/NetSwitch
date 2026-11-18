# Exercises only an explicitly simulated, isolated published service. Never installs a service.
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$service = Join-Path $repo 'artifacts\publish\service\NetSwitch.Service.exe'
if (!(Test-Path -LiteralPath $service)) { throw 'Publish the self-contained service first.' }
$pipeName = 'NetSwitch.Smoke.' + [Guid]::NewGuid().ToString('N')
$data = Join-Path $repo ('artifacts\smoke\' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $data -Force | Out-Null

function Read-Bytes($stream, [int]$count) {
    $buffer = [byte[]]::new($count)
    $offset = 0
    while ($offset -lt $count) {
        $read = $stream.ReadAsync($buffer,$offset,$count-$offset)
        if (!$read.Wait(10000)) { throw 'Pipe read timed out.' }
        if ($read.Result -eq 0) { throw 'Pipe closed before response completed.' }
        $offset += $read.Result
    }
    return ,$buffer
}
function Request([string]$command) {
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', $pipeName, [IO.Pipes.PipeDirection]::InOut, [IO.Pipes.PipeOptions]::Asynchronous)
    try {
        $pipe.Connect(3000)
        $body = [Text.Encoding]::UTF8.GetBytes((@{command=$command} | ConvertTo-Json -Compress))
        $header = [BitConverter]::GetBytes([int]$body.Length)
        $pipe.Write($header,0,4); $pipe.Write($body,0,$body.Length); $pipe.Flush()
        $prefix = Read-Bytes $pipe 4
        $length = [BitConverter]::ToInt32($prefix,0)
        if ($length -le 0 -or $length -gt 1048576) { throw 'Invalid response size.' }
        $response = [Text.Encoding]::UTF8.GetString((Read-Bytes $pipe $length)) | ConvertFrom-Json
        if (!$response.success) { throw $response.error }
        return $response.status
    } finally { $pipe.Dispose() }
}
function Start-Simulation {
    Start-Process -FilePath $service -ArgumentList @('--simulation','--seed-demo','--pipe',$pipeName,'--data-dir',('"'+$data+'"')) -WindowStyle Hidden -PassThru
}
function Await-Status {
    $lastError = $null
    for ($attempt=0; $attempt -lt 5; $attempt++) {
        try { return Request 'status' } catch { $lastError = $_ }
    }
    throw $lastError
}
$process = Start-Simulation
try {
    $status = Await-Status
    if (!$status.simulation -or $status.profiles.Count -ne 2 -or $status.enrolledAdapterIds.Count -ne 2) { throw 'Demo seed/status failed.' }
    $first = $status.lastSelectedProfileId
    $cycled = Request 'cycle-favorites'
    if ($cycled.lastSelectedProfileId -eq $first) { throw 'Favorite selection did not change.' }
    $expected = $cycled.lastSelectedProfileId
    Stop-Process -Id $process.Id
    $process.WaitForExit()
    $process = Start-Simulation
    $restored = Await-Status
    if ($restored.lastSelectedProfileId -ne $expected) { throw 'Last selected profile was not restored after restart.' }
    [pscustomobject]@{Passed=$true;Simulation=$restored.simulation;Profiles=$restored.profiles.Count;SelectionRestored=$true;StateDirectory=$data} | ConvertTo-Json
} finally {
    if (!$process.HasExited) { Stop-Process -Id $process.Id }
    $process.Dispose()
}
