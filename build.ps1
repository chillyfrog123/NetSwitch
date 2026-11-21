[CmdletBinding()]
param(
    [string]$DotNet = 'dotnet',
    [string]$RuntimeVersion = '10.0.15',
    [string]$PreviousPackagePath
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($PreviousPackagePath) { $PreviousPackagePath = (Resolve-Path -LiteralPath $PreviousPackagePath).Path }
$scratchRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'artifacts\manual-build'))
$payload = Join-Path $scratchRoot ([guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $payload -Force | Out-Null

function Invoke-DotNet([string[]]$Arguments) {
    & $DotNet @Arguments
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($Arguments[0]) exited with $LASTEXITCODE." }
}

Push-Location $PSScriptRoot
try {
    foreach ($project in @('Tray', 'Service')) {
        $target = Join-Path $payload $project
        Invoke-DotNet @('publish', "src/$project/$project.csproj", '-c', 'Release', '-r', 'win-x64',
            '--self-contained', 'true', "-p:RuntimeFrameworkVersion=$RuntimeVersion",
            '-p:DebugType=None', '-p:DebugSymbols=false', '-o', $target)
    }
    Copy-Item -LiteralPath 'LICENSE' -Destination "$payload/Tray"
    $packageRoot = & $DotNet msbuild 'src/Tray/Tray.csproj' '-getProperty:NuGetPackageRoot'
    if ($LASTEXITCODE -ne 0 -or -not $packageRoot) { throw 'Could not locate runtime licenses.' }
    $licenseDir = New-Item -ItemType Directory -Path "$payload/Tray/licenses"
    $runtimePack = Join-Path $packageRoot.Trim() "microsoft.netcore.app.runtime.win-x64/$RuntimeVersion"
    $desktopPack = Join-Path $packageRoot.Trim() "microsoft.windowsdesktop.app.runtime.win-x64/$RuntimeVersion"
    Copy-Item -LiteralPath "$runtimePack/LICENSE.TXT", "$runtimePack/THIRD-PARTY-NOTICES.TXT" -Destination $licenseDir
    Copy-Item -LiteralPath "$desktopPack/LICENSE" -Destination "$licenseDir/WindowsDesktop-LICENSE.txt"

    $installerOutput = Join-Path $payload 'installer'
    Invoke-DotNet @('build', 'packaging/Manual.wixproj', '-c', 'Release', '-t:Rebuild',
        "-p:Payload=$payload", '-o', $installerOutput)
    $package = @(Get-ChildItem -LiteralPath $installerOutput -Recurse -File -Filter '*.msi')
    if ($package.Count -ne 1) { throw 'Expected exactly one MSI from the installer build.' }
    $version = & $DotNet msbuild 'src/Tray/Tray.csproj' '-getProperty:Version'
    if ($LASTEXITCODE -ne 0) { throw 'Could not read the release version.' }
    & "$PSScriptRoot/packaging/Inspect.ps1" -PackagePath $package[0].FullName -Version $version.Trim() -PreviousPackagePath $PreviousPackagePath
    New-Item -ItemType Directory -Force -Path 'outputs' | Out-Null
    Copy-Item -LiteralPath $package[0].FullName -Destination 'outputs' -Force
    Write-Output (Join-Path (Resolve-Path outputs).Path $package[0].Name)
} finally {
    Pop-Location
    $resolvedPayload = (Resolve-Path -LiteralPath $payload).Path
    if ([IO.Path]::GetDirectoryName($resolvedPayload) -eq $scratchRoot) {
        Remove-Item -LiteralPath $resolvedPayload -Recurse -Force
    }
}
