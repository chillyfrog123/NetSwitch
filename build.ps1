[CmdletBinding()]
param(
    [string]$DotNet = 'dotnet',
    [string]$RuntimeVersion = '10.0.15',
    [string]$PreviousPackagePath,
    [string]$ReleaseTag,
    [string]$OutputDirectory = 'outputs'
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
    $projectVersion = & $DotNet msbuild 'src/Tray/Tray.csproj' '-getProperty:Version'
    if ($LASTEXITCODE -ne 0 -or -not $projectVersion) { throw 'Could not read the release version.' }
    $version = $projectVersion.Trim()
    & "$PSScriptRoot/packaging/CheckVersion.ps1" -Version $version -ReleaseTag $ReleaseTag
    if ($env:GITHUB_REF_TYPE -eq 'tag') {
        if (!$env:GITHUB_REF_NAME) { throw 'GitHub did not provide the release tag.' }
        & "$PSScriptRoot/packaging/CheckVersion.ps1" -Version $version -ReleaseTag $env:GITHUB_REF_NAME
    }
    $releaseBuild = $ReleaseTag -or ($env:GITHUB_REF_TYPE -eq 'tag')
    if ($releaseBuild) {
        $revision = git rev-parse --verify HEAD
        if ($LASTEXITCODE -ne 0 -or $revision -cnotmatch '\A[0-9a-f]{40}\z') { throw 'Could not identify the release source commit.' }
        $tracked = @(git status --porcelain --untracked-files=no)
        if ($LASTEXITCODE -ne 0) { throw 'Could not inspect tracked release sources.' }
        $untracked = @(git ls-files --others --exclude-standard -- src packaging)
        if ($LASTEXITCODE -ne 0) { throw 'Could not inspect untracked release sources.' }
        if ($tracked.Count -or $untracked.Count) { throw 'Release builds require committed source files. Commit the release changes before building.' }
        $tagRef = "refs/tags/v$version"
        git show-ref --verify --quiet $tagRef
        if ($LASTEXITCODE -eq 0) {
            $tagCommit = git rev-parse --verify "$tagRef^{commit}"
            if ($LASTEXITCODE -ne 0 -or $tagCommit -cne $revision) { throw "The existing tag v$version does not point to the checkout commit." }
        }
        elseif ($env:GITHUB_REF_TYPE -eq 'tag') { throw 'The GitHub release tag is missing from the checkout.' }
    }
    foreach ($project in @('Tray', 'Service')) {
        $target = Join-Path $payload $project
        Invoke-DotNet @('publish', "src/$project/$project.csproj", '-c', 'Release', '-r', 'win-x64',
            '--self-contained', 'true', "-p:RuntimeFrameworkVersion=$RuntimeVersion",
            '-p:DebugType=None', '-p:DebugSymbols=false', '-o', $target)
        if ($releaseBuild) {
            $exe = Get-Item -LiteralPath (Join-Path $target "NetSwitch.$project.exe")
            $expected = "$version+$revision"
            if ($exe.VersionInfo.ProductVersion -cne $expected) {
                throw "$project embeds '$($exe.VersionInfo.ProductVersion)' instead of '$expected'."
            }
            Write-Output "Verified $project provenance: $expected"
        }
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
    & "$PSScriptRoot/packaging/Inspect.ps1" -PackagePath $package[0].FullName -Version $version -PreviousPackagePath $PreviousPackagePath
    New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
    Copy-Item -LiteralPath $package[0].FullName -Destination $OutputDirectory -Force
    Write-Output (Join-Path (Resolve-Path -LiteralPath $OutputDirectory).Path $package[0].Name)
} finally {
    Pop-Location
    $resolvedPayload = (Resolve-Path -LiteralPath $payload).Path
    if ([IO.Path]::GetDirectoryName($resolvedPayload) -eq $scratchRoot) {
        Remove-Item -LiteralPath $resolvedPayload -Recurse -Force
    }
}
