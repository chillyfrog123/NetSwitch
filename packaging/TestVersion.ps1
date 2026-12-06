$ErrorActionPreference = 'Stop'
$check = Join-Path $PSScriptRoot 'CheckVersion.ps1'
if (!(Test-Path -LiteralPath $check)) { throw 'Release version guard is missing.' }
function Assert-Rejected([string]$Version, [string]$Tag, [string]$Pattern) {
    $message = ''
    try { & $check -Version $Version -ReleaseTag $Tag }
    catch { $message = $_.Exception.Message }
    if ($message -notmatch $Pattern) { throw "Expected $Version and $Tag to be rejected: $message" }
}
& $check -Version '0.5.1' -ReleaseTag 'v0.5.1'
& $check -Version '255.255.65535' -ReleaseTag 'v255.255.65535'
& $check -Version '0.5.2'
Assert-Rejected '0.5.1' 'v0.5.0' 'does not match'
Assert-Rejected '0.5.1' '0.5.1' 'does not match'
Assert-Rejected '0.5.1-preview.2' '' 'three-part'
Assert-Rejected '0.5.1.2' '' 'three-part'
Assert-Rejected '0.05.1' '' 'three-part'
Assert-Rejected '256.0.0' '' 'limits'
Assert-Rejected '0.256.0' '' 'limits'
Assert-Rejected '0.0.65536' '' 'limits'
Write-Output 'Release version checks passed.'
