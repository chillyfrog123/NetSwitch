[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackagePath,
    [Parameter(Mandatory)][string]$Version,
    [string]$PreviousPackagePath
)
$ErrorActionPreference = 'Stop'
$installer = New-Object -ComObject WindowsInstaller.Installer
$database = $installer.OpenDatabase((Resolve-Path -LiteralPath $PackagePath).Path, 0)

function Read-Column([string]$Query, $Source = $database) {
    $view = $Source.OpenView($Query)
    try {
        [void]$view.Execute()
        while ($record = $view.Fetch()) {
            try { $record.StringData(1) }
            finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($record) }
        }
    } finally {
        [void]$view.Close()
        [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($view)
    }
}

function Assert-Value([string]$Query, [string]$Expected) {
    $values = @(Read-Column $Query)
    if ($values -notcontains $Expected) { throw "Expected '$Expected' in [$Query], found [$values]." }
}

try {
    $summary = $database.SummaryInformation(0)
    try {
        if (($summary.Property(7) -split ';')[0] -ne 'x64') { throw 'Expected an x64 MSI.' }
    } finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($summary) }
    Assert-Value "SELECT Value FROM Property WHERE Property='ProductVersion'" $Version
    Assert-Value "SELECT Value FROM Property WHERE Property='ALLUSERS'" '1'
    Assert-Value "SELECT UpgradeCode FROM Upgrade WHERE ActionProperty='WIX_UPGRADE_DETECTED'" '{81050C52-7CE0-4A34-AE61-1D04B0EA6DA3}'
    $upgrade = "FROM Upgrade WHERE ActionProperty='WIX_UPGRADE_DETECTED'"
    Assert-Value "SELECT VersionMax $upgrade" $Version
    Assert-Value "SELECT VersionMin $upgrade" ''
    Assert-Value "SELECT Attributes $upgrade" '1'
    Assert-Value "SELECT Language $upgrade" ''
    $downgrade = "FROM Upgrade WHERE ActionProperty='NETSWITCH_NEWER'"
    Assert-Value "SELECT UpgradeCode $downgrade" '{81050C52-7CE0-4A34-AE61-1D04B0EA6DA3}'
    Assert-Value "SELECT VersionMin $downgrade" $Version
    Assert-Value "SELECT VersionMax $downgrade" ''
    Assert-Value "SELECT Attributes $downgrade" '1'
    Assert-Value "SELECT Condition FROM InstallExecuteSequence WHERE Action='RequireDowngradeConsent'" 'NOT Installed AND NETSWITCH_NEWER AND (UILevel <> 5 OR NETSWITCH_ALLOW_DOWNGRADE <> 1)'
    if (@(Read-Column 'SELECT Condition FROM LaunchCondition') -contains 'NOT WIX_DOWNGRADE_DETECTED') { throw 'Downgrade remains hard-blocked before the warning.' }
    Assert-Value "SELECT Text FROM Control WHERE Dialog_='ManualWelcome' AND Control='Downgrade'" 'Install older'
    Assert-Value "SELECT Condition FROM ControlCondition WHERE Dialog_='ManualWelcome' AND Control_='Downgrade' AND Action='Show'" 'NETSWITCH_NEWER'
    Assert-Value "SELECT Argument FROM ControlEvent WHERE Dialog_='ManualWelcome' AND Control_='Downgrade' AND Event='[NETSWITCH_ALLOW_DOWNGRADE]'" '1'
    $secure = (Read-Column "SELECT Value FROM Property WHERE Property='SecureCustomProperties'") -split ';'
    foreach ($property in @('WIX_UPGRADE_DETECTED','NETSWITCH_NEWER','NETSWITCH_ALLOW_DOWNGRADE')) {
        if ($property -notin $secure) { throw "Missing secure installer property: $property" }
    }
    $previous = 0
    foreach ($action in @('FindRelatedProducts','RequireDowngradeConsent','InstallInitialize','RemoveExistingProducts')) {
        $order = [int](Read-Column "SELECT Sequence FROM InstallExecuteSequence WHERE Action='$action'")
        if ($order -le $previous) { throw "Incorrect downgrade action ordering at $action." }
        $previous = $order
    }
    Assert-Value "SELECT Condition FROM ControlCondition WHERE Dialog_='ManualWelcome' AND Control_='Cancel' AND Action='Default'" 'NETSWITCH_NEWER'
    if ($PreviousPackagePath) {
        $prior = $installer.OpenDatabase((Resolve-Path -LiteralPath $PreviousPackagePath).Path, 0)
        try {
            $priorFamily = Read-Column "SELECT Value FROM Property WHERE Property='UpgradeCode'" $prior
            $priorVersion = Read-Column "SELECT Value FROM Property WHERE Property='ProductVersion'" $prior
            $priorProduct = Read-Column "SELECT Value FROM Property WHERE Property='ProductCode'" $prior
            Assert-Value "SELECT UpgradeCode $upgrade" $priorFamily
            $currentProduct = Read-Column "SELECT Value FROM Property WHERE Property='ProductCode'"
            if ([version]$priorVersion -ge [version]$Version -or $priorProduct -eq $currentProduct) {
                throw "MSI $priorVersion does not qualify for the $Version major upgrade."
            }
            Write-Output "Previous MSI $priorVersion matches the upgrade table."
        } finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($prior) }
    }
    Assert-Value "SELECT Text FROM Control WHERE Dialog_='ManualWelcome' AND Control='Update'" 'Update'
    Assert-Value "SELECT Condition FROM ControlCondition WHERE Dialog_='ManualWelcome' AND Control_='Update' AND Action='Show'" 'WIX_UPGRADE_DETECTED AND NOT NETSWITCH_NEWER'
    Assert-Value "SELECT StartType FROM ServiceInstall WHERE Name='NetSwitch.Manual'" '2'
    Assert-Value "SELECT Event FROM ServiceControl WHERE Name='NetSwitch.Manual'" '163'
    Assert-Value "SELECT Target FROM CustomAction WHERE Action='RestoreNetwork'" '--cleanup'
    Assert-Value "SELECT Type FROM CustomAction WHERE Action='RestoreNetwork'" '3090'
    Assert-Value "SELECT Condition FROM InstallExecuteSequence WHERE Action='RestoreNetwork'" 'REMOVE~="ALL" AND NOT UPGRADINGPRODUCTCODE'
    Assert-Value "SELECT Value FROM Registry WHERE Name='OwnerSid'" '[EffectiveOwner]'
    Assert-Value "SELECT Value FROM Registry WHERE Name='NetSwitch'" '"[#TrayExe]" --autostart'
    foreach ($id in @('ServiceExe', 'TrayExe')) {
        Assert-Value "SELECT Version FROM File WHERE File='$id'" "$Version.0"
    }
    $actions = @('StopServices', 'RestoreNetwork', 'RemoveFiles')
    $previous = 0
    foreach ($action in $actions) {
        $order = [int](Read-Column "SELECT Sequence FROM InstallExecuteSequence WHERE Action='$action'")
        if ($order -le $previous) { throw "Incorrect cleanup action ordering at $action." }
        $previous = $order
    }
    $names = @(Read-Column 'SELECT FileName FROM File' | ForEach-Object { ($_ -split '\|')[-1] })
    foreach ($name in @('NetSwitch.Tray.exe', 'NetSwitch.Service.exe', 'coreclr.dll', 'PresentationFramework.dll')) {
        if ($names -notcontains $name) { throw "Missing installed file $name." }
    }
    $streams = @(Read-Column 'SELECT Name FROM _Streams')
    foreach ($cabinet in (Read-Column 'SELECT Cabinet FROM Media')) {
        if (-not $cabinet.StartsWith('#') -or $streams -notcontains $cabinet.Substring(1)) {
            throw "Missing embedded cabinet $cabinet."
        }
    }
    Write-Output "Verified MSI $Version with $($names.Count) files."
} finally {
    [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($database)
    [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($installer)
}
