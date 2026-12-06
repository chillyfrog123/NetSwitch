[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Version,
    [string]$ReleaseTag
)
$ErrorActionPreference = 'Stop'
if ($Version -cnotmatch '\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z') {
    throw 'NetSwitch MSI versions must use a plain three-part version without leading zeros or suffixes.'
}
$parsed = $null
if (![version]::TryParse($Version, [ref]$parsed) -or $parsed.Major -gt 255 -or
    $parsed.Minor -gt 255 -or $parsed.Build -gt 65535) {
    throw 'NetSwitch MSI version exceeds Windows Installer limits: 255.255.65535.'
}
if ($ReleaseTag -and $ReleaseTag -cne "v$Version") {
    throw "Release tag '$ReleaseTag' does not match product version '$Version'; expected 'v$Version'."
}
