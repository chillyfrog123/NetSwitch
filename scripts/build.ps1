param([switch]$Package, [string]$DotNet = 'dotnet')
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Push-Location (Split-Path $PSScriptRoot -Parent)
try {
    & $DotNet restore NetSwitch.sln
    if ($LASTEXITCODE -ne 0) { throw 'Restore failed.' }
    & $DotNet build NetSwitch.sln -c Release --no-restore
    if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
    & $DotNet test NetSwitch.sln -c Release --no-build --logger trx --results-directory artifacts/test-results
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed.' }
    if ($Package) {
        foreach ($item in @(@('NetSwitch.App','app'), @('NetSwitch.Service','service'))) {
            & $DotNet publish "src/$($item[0])/$($item[0]).csproj" -c Release -r win-x64 --self-contained true -p:RuntimeFrameworkVersion=10.0.15 -p:DebugType=None -o "artifacts/publish/$($item[1])"
            if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }
            New-Item -ItemType Directory -Path "artifacts/publish/$($item[1])/licenses" -Force | Out-Null
            Copy-Item -Path 'licenses/*' -Destination "artifacts/publish/$($item[1])/licenses" -Recurse -Force
            Copy-Item -LiteralPath LICENSE,THIRD-PARTY-NOTICES.md -Destination "artifacts/publish/$($item[1])" -Force
        }
        # Rebind every published payload; incremental WiX tracking can retain a previous publish directory.
        & $DotNet build installer/NetSwitch.Installer.wixproj -c Release -t:Rebuild -o artifacts/installer
        if ($LASTEXITCODE -ne 0) { throw 'Installer build failed.' }
        $version = & $DotNet msbuild src/NetSwitch.Core/NetSwitch.Core.csproj -getProperty:Version
        if ($LASTEXITCODE -ne 0) { throw 'Could not determine package version.' }
        & "$PSScriptRoot/test-installer.ps1" -PackagePath "artifacts/installer/NetSwitch-$($version.Trim())-win-x64.msi" -ExpectedVersion $version.Trim()
    }
} finally { Pop-Location }
