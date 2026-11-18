[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackagePath,
    [string]$PreviousPackagePath,
    [switch]$LegacyReproductionOnly,
    [string]$ExpectedVersion = '0.1.1'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# This test never runs INSTALL, an install sequence, or a custom action. Only these
# read-only standard actions are allowed. Opening a session does not install a product.
$allowedActions = @('AppSearch', 'FindRelatedProducts', 'LaunchConditions')
$installer = New-Object -ComObject WindowsInstaller.Installer
$installer.UILevel = 2
function Invoke-ReadOnlyAction($session, [string]$action) {
    if ($action -notin $allowedActions) { throw "Non-read-only MSI action rejected: $action" }
    return $session.DoAction($action)
}
function Read-Rows($database, [string]$query) {
    $view = $database.OpenView($query)
    try {
        [void]$view.Execute()
        while ($record = $view.Fetch()) {
            $values = @()
            $fieldCount = $record.GetType().InvokeMember('FieldCount', [Reflection.BindingFlags]::GetProperty, $null, $record, $null)
            for ($i=1; $i -le $fieldCount; $i++) { $values += [string]$record.StringData($i) }
            ,$values
            [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($record)
        }
    } finally { [void]$view.Close(); [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($view) }
}
function Set-SessionProperty($session, [string]$name, [string]$value) {
    [void]$session.GetType().InvokeMember('Property', [Reflection.BindingFlags]::SetProperty, $null, $session, @($name,$value))
}
function Assert-True([bool]$condition, [string]$message) { if (-not $condition) { throw $message } }
function Find-OsCondition($database) {
    $rows = @(Read-Rows $database 'SELECT `Condition`, `Description` FROM `LaunchCondition`')
    $os = @($rows | Where-Object { $_[1] -like '*Windows 10/11*' })
    Assert-True ($os.Count -eq 1) 'Expected one identifiable Windows launch condition.'
    return [string]$os[0][0]
}
function Inspect-Legacy([string]$path) {
    $resolved = (Resolve-Path -LiteralPath $path).Path
    $session = $installer.OpenPackage($resolved, 1)
    $database = $installer.OpenDatabase($resolved, 0)
    try {
        $condition = Find-OsCondition $database
        $actual = [ordered]@{ Check='Previous package: actual COM host'; WindowsBuild=[string]$session.Property('WindowsBuild'); VersionNT=[string]$session.Property('VersionNT'); Condition=$condition; Evaluated=$session.EvaluateCondition($condition) }
        $actual | ConvertTo-Json -Compress
        # This is an explicit session-only compatibility fixture, not an assertion
        # that the currently manifested PowerShell host returns these properties.
        Set-SessionProperty $session 'Installed' ''
        Set-SessionProperty $session 'VersionNT' '603'
        Set-SessionProperty $session 'VersionNT64' '603'
        Set-SessionProperty $session 'WindowsBuild' '9600'
        Assert-True ($session.EvaluateCondition($condition) -eq 0) 'Previous MSI must reject the 603/9600 compatibility fixture.'
        Assert-True ((Invoke-ReadOnlyAction $session 'LaunchConditions') -eq 3) 'Previous MSI launch action must report fixture rejection.'
        Write-Output 'Previous package compatibility fixture: VersionNT=603, WindowsBuild=9600, condition=false, LaunchConditions=3.'
    } finally {
        [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($database)
        [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($session)
    }
}
function Inspect-Package([string]$path) {
    $resolved = (Resolve-Path -LiteralPath $path).Path
    $session = $installer.OpenPackage($resolved, 1)
    $database = $installer.OpenDatabase($resolved, 0)
    try {
        $condition = Find-OsCondition $database
        foreach ($action in @('AppSearch','FindRelatedProducts')) {
            if ((Invoke-ReadOnlyAction $session $action) -ne 1) { throw "$action failed." }
        }
        $evaluated = $session.EvaluateCondition($condition)
        $launchResult = Invoke-ReadOnlyAction $session 'LaunchConditions'
        $report = [ordered]@{
            Package=$resolved; WindowsBuild=[string]$session.Property('WindowsBuild');
            VersionNT=[string]$session.Property('VersionNT'); VersionNT64=[string]$session.Property('VersionNT64');
            RealMajor=[string]$session.Property('NETSWITCH_OS_MAJOR'); RealMinor=[string]$session.Property('NETSWITCH_OS_MINOR');
            RealBuild=[string]$session.Property('NETSWITCH_OS_BUILD'); RealArchitecture=[string]$session.Property('NETSWITCH_OS_ARCH');
            Condition=$condition; Evaluated=$evaluated; LaunchConditionsResult=$launchResult
        }
        $report | ConvertTo-Json -Compress
        $nativeOs = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry64)
        $currentVersion = $nativeOs.OpenSubKey('SOFTWARE\Microsoft\Windows NT\CurrentVersion')
        $nativeEnvironment = $nativeOs.OpenSubKey('SYSTEM\CurrentControlSet\Control\Session Manager\Environment')
        try {
            $hostEligible = $currentVersion.GetValue('CurrentMajorVersionNumber') -eq 10 -and $currentVersion.GetValue('CurrentMinorVersionNumber') -eq 0 -and
                [int]$currentVersion.GetValue('CurrentBuildNumber',0) -ge 10240 -and $currentVersion.GetValue('InstallationType') -eq 'Client' -and
                $nativeEnvironment.GetValue('PROCESSOR_ARCHITECTURE') -eq 'AMD64'
        } finally { $nativeEnvironment.Dispose(); $currentVersion.Dispose(); $nativeOs.Dispose() }
        $expectedEvaluation = if ($hostEligible) { 1 } else { 0 }
        $expectedLaunch = if ($hostEligible) { 1 } else { 3 }
        Assert-True ($evaluated -eq $expectedEvaluation -and $launchResult -eq $expectedLaunch) 'Actual launch result must agree with native OS eligibility (Windows Server CI is intentionally ineligible).'

        $properties = @{}
        foreach ($row in @(Read-Rows $database 'SELECT `Property`, `Value` FROM `Property`')) { $properties[$row[0]]=$row[1] }
        Assert-True ($properties.ProductVersion -eq $ExpectedVersion) 'MSI version does not match the requested build version.'
        Assert-True ($properties.UpgradeCode -eq '{81050C52-7CE0-4A34-AE61-1D04B0EA6DA3}') 'UpgradeCode changed; existing installations would not update.'
        $summary = $database.SummaryInformation(0)
        try { $template=[string]$summary.Property(7); Assert-True ($template -like 'x64;*') 'MSI SummaryInformation must identify x64.' }
        finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($summary) }
        Write-Output "MSI metadata: version=$($properties.ProductVersion); template=$template; stable UpgradeCode."

        $applicationFiles = @{}
        foreach ($row in @(Read-Rows $database 'SELECT `FileName`, `Version` FROM `File`')) {
            $name = ($row[0] -split '\|')[-1]
            if ($name -match '^NetSwitch\..+\.(dll|exe)$') {
                Assert-True ($row[1] -eq "$ExpectedVersion.0") "Stale application payload: $name is $($row[1]), expected $ExpectedVersion.0. Rebuild the installer after publishing."
                $applicationFiles[$name] = $true
            }
        }
        foreach ($name in @('NetSwitch.App.exe','NetSwitch.App.dll','NetSwitch.Service.exe','NetSwitch.Service.dll')) {
            Assert-True ($applicationFiles.ContainsKey($name)) "Missing application payload: $name."
        }
        Write-Output "Application payload: all NetSwitch executable/library versions match $ExpectedVersion.0."

        $locators = @(Read-Rows $database 'SELECT `Signature_`, `Type` FROM `RegLocator`')
        Assert-True ($locators.Count -ge 5) 'Native OS searches are missing.'
        foreach ($row in $locators) { Assert-True (([int]$row[1] -band 16) -ne 0) 'An OS registry search did not use the 64-bit view.' }

        $baseline = @{
            Installed=''; VersionNT='603'; VersionNT64='603'; WindowsBuild='9600'; MsiNTProductType='1';
            NETSWITCH_OS_MAJOR='#10'; NETSWITCH_OS_MINOR='#0'; NETSWITCH_OS_BUILD='26200';
            NETSWITCH_OS_TYPE='Client'; NETSWITCH_OS_ARCH='AMD64'; WIX_DOWNGRADE_DETECTED=''; WIX_UPGRADE_DETECTED=''
        }
        $cases = @(
            @{Name='Windows 11 with legacy MSI properties';Overrides=@{};Pass=$true},
            @{Name='Windows 10 original supported floor';Overrides=@{NETSWITCH_OS_BUILD='10240'};Pass=$true},
            @{Name='Missing major';Overrides=@{NETSWITCH_OS_MAJOR=''};Pass=$false},
            @{Name='Missing minor';Overrides=@{NETSWITCH_OS_MINOR=''};Pass=$false},
            @{Name='Missing build';Overrides=@{NETSWITCH_OS_BUILD=''};Pass=$false},
            @{Name='Nonnumeric build';Overrides=@{NETSWITCH_OS_BUILD='unknown'};Pass=$false},
            @{Name='Windows 8.1';Overrides=@{NETSWITCH_OS_MAJOR='#6';NETSWITCH_OS_MINOR='#3';NETSWITCH_OS_BUILD='9600'};Pass=$false},
            @{Name='ARM64';Overrides=@{NETSWITCH_OS_ARCH='ARM64'};Pass=$false},
            @{Name='x86';Overrides=@{VersionNT64='';NETSWITCH_OS_ARCH='x86'};Pass=$false},
            @{Name='Missing architecture';Overrides=@{NETSWITCH_OS_ARCH=''};Pass=$false},
            @{Name='Server';Overrides=@{MsiNTProductType='3';NETSWITCH_OS_TYPE='Server'};Pass=$false},
            @{Name='Installed repair/uninstall bypass';Overrides=@{Installed='1';VersionNT64='';NETSWITCH_OS_MAJOR='';NETSWITCH_OS_MINOR='';NETSWITCH_OS_BUILD='';NETSWITCH_OS_TYPE='';NETSWITCH_OS_ARCH=''};Pass=$true}
        )
        foreach ($case in $cases) {
            foreach ($key in $baseline.Keys) { Set-SessionProperty $session $key $baseline[$key] }
            foreach ($key in $case.Overrides.Keys) { Set-SessionProperty $session $key $case.Overrides[$key] }
            $expected = if ($case.Pass) { 1 } else { 0 }
            Assert-True ($session.EvaluateCondition($condition) -eq $expected) "OS condition failed fixture: $($case.Name)"
        }

        foreach ($key in $baseline.Keys) { Set-SessionProperty $session $key $baseline[$key] }
        Assert-True ((Invoke-ReadOnlyAction $session 'LaunchConditions') -eq 1) 'Rebuilt MSI must pass LaunchConditions with 603/9600 and real registry fixtures.'
        $controlConditions = @(Read-Rows $database 'SELECT `Control_`, `Action`, `Condition` FROM `ControlCondition` WHERE `Dialog_` = ''NetSwitchWelcomeDlg''')
        foreach ($upgrade in @($false,$true)) {
            Set-SessionProperty $session 'WIX_UPGRADE_DETECTED' $(if ($upgrade) { '{11111111-1111-1111-1111-111111111111}' } else { '' })
            foreach ($button in @('Install','Update')) {
                $show = @($controlConditions | Where-Object { $_[0] -eq $button -and $_[1] -eq 'Show' })
                Assert-True ($show.Count -eq 1) "Missing compiled show condition for $button."
                $expected = if (($button -eq 'Update') -eq $upgrade) { 1 } else { 0 }
                Assert-True ($session.EvaluateCondition($show[0][2]) -eq $expected) "Wrong native button for upgrade=$upgrade, button=$button."
            }
        }
        $controls = @(Read-Rows $database 'SELECT `Control`, `Text` FROM `Control` WHERE `Dialog_` = ''NetSwitchWelcomeDlg''')
        $installText = @($controls | Where-Object { $_[0] -eq 'Install' })[0][1]
        $updateText = @($controls | Where-Object { $_[0] -eq 'Update' })[0][1]
        Assert-True ($installText -ne $updateText) 'Install and Update must have distinct localized labels.'
        Assert-True ((@($controls | Where-Object { $_[0] -eq 'Preservation' -and $_[1].Length -ge 80 })).Count -eq 1) 'Data-preservation text is missing from the native dialog.'
        $dialogRoutes = @{}
        foreach ($row in @(Read-Rows $database 'SELECT `Action`, `Condition` FROM `InstallUISequence`')) { $dialogRoutes[$row[0]]=$row[1] }
        foreach ($installed in @($false,$true)) {
            Set-SessionProperty $session 'Installed' $(if ($installed) { '1' } else { '' })
            Set-SessionProperty $session 'RESUME' ''
            Set-SessionProperty $session 'Preselected' ''
            $maintenanceExpected = if ($installed) { 1 } else { 0 }
            $welcomeExpected = if ($installed) { 0 } else { 1 }
            Assert-True ($session.EvaluateCondition($dialogRoutes.NetSwitchMaintenanceDlg) -eq $maintenanceExpected) 'Same-version maintenance dialog routing is incorrect.'
            Assert-True ($session.EvaluateCondition($dialogRoutes.NetSwitchWelcomeDlg) -eq $welcomeExpected) 'First-install/upgrade welcome routing is incorrect.'
        }
        Set-SessionProperty $session 'Installed' ''
        $maintenanceEvents = @(Read-Rows $database 'SELECT `Control_`, `Event`, `Argument` FROM `ControlEvent` WHERE `Dialog_` = ''NetSwitchMaintenanceDlg''')
        Assert-True ((@($maintenanceEvents | Where-Object { $_[0] -eq 'Repair' -and $_[1] -eq 'Reinstall' -and $_[2] -eq 'All' })).Count -eq 1) 'Repair must request native MSI reinstall.'
        Assert-True ((@($maintenanceEvents | Where-Object { $_[0] -eq 'Remove' -and $_[1] -eq 'Remove' -and $_[2] -eq 'All' })).Count -eq 1) 'Remove must request native MSI removal.'

        $upgrades = @(Read-Rows $database 'SELECT `UpgradeCode`, `VersionMin`, `VersionMax`, `Attributes`, `ActionProperty`, `Language` FROM `Upgrade`')
        foreach ($row in $upgrades) { Assert-True ([string]::IsNullOrEmpty($row[5])) 'Upgrades must detect both English and Polish installed packages.' }
        $older = @($upgrades | Where-Object { $_[4] -eq 'WIX_UPGRADE_DETECTED' })
        $newer = @($upgrades | Where-Object { $_[4] -eq 'WIX_DOWNGRADE_DETECTED' })
        Assert-True ($older.Count -eq 1 -and $older[0][2] -eq $ExpectedVersion -and (([int]$older[0][3] -band 512) -eq 0)) 'Upgrade detection must target older versions and exclude this same version.'
        Assert-True ($newer.Count -eq 1 -and $newer[0][1] -eq $ExpectedVersion -and (([int]$newer[0][3] -band 2) -ne 0) -and (([int]$newer[0][3] -band 256) -eq 0)) 'Newer-product detection must block downgrades while excluding same-version maintenance.'
        Set-SessionProperty $session 'WIX_DOWNGRADE_DETECTED' '{11111111-1111-1111-1111-111111111111}'
        Assert-True ((Invoke-ReadOnlyAction $session 'LaunchConditions') -eq 3) 'A detected newer version must block downgrade.'
        Set-SessionProperty $session 'WIX_DOWNGRADE_DETECTED' ''

        $sequences = @{}
        foreach ($row in @(Read-Rows $database 'SELECT `Action`, `Sequence` FROM `InstallExecuteSequence`')) { $sequences[$row[0]]=[int]$row[1] }
        Assert-True ($sequences.InstallInitialize -lt $sequences.RemoveExistingProducts -and $sequences.RemoveExistingProducts -lt $sequences.ProcessComponents) 'Major upgrade must remove the old product transactionally after InstallInitialize.'
        $service = @(Read-Rows $database 'SELECT `Name`, `Event`, `Wait` FROM `ServiceControl`')
        Assert-True ($service.Count -eq 1 -and $service[0][0] -eq 'NetSwitch' -and (([int]$service[0][1] -band 35) -eq 35) -and $service[0][2] -eq '1') 'Service control must start on install, stop on install/uninstall, and wait.'
        $data = @(Read-Rows $database 'SELECT `Directory_`, `Attributes` FROM `Component` WHERE `Component` = ''ProtectedData''')
        Assert-True ($data.Count -eq 1 -and $data[0][0] -eq 'DataFolder' -and (([int]$data[0][1] -band 16) -ne 0)) 'ProgramData component must be permanent.'
        foreach ($row in @(Read-Rows $database 'SELECT `FileName`, `DirProperty` FROM `RemoveFile`')) {
            Assert-True ([string]::IsNullOrEmpty($row[0]) -and $row[1] -eq 'NetSwitchStartMenu') 'Removal table must not delete any application data.'
        }
        $userFiles = @(Read-Rows $database 'SELECT `File`.`File` FROM `File`, `Component` WHERE `File`.`Component_` = `Component`.`Component` AND `Component`.`Directory_` = ''DataFolder''')
        Assert-True ($userFiles.Count -eq 0) 'MSI must not own or replace saved ProgramData files.'
        $localData = @(Read-Rows $database 'SELECT `Directory` FROM `Directory` WHERE `Directory` = ''LocalAppDataFolder''')
        Assert-True ($localData.Count -eq 0) 'MSI must not own LocalAppData settings or translations.'
        Write-Output "Passed: $($cases.Count) OS fixtures; actual AppSearch/launch; native Install/Update controls; maintenance/data-preservation; downgrade ranges; transactional service upgrade."
    } finally {
        [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($database)
        [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($session)
    }
}
try {
    if ($PreviousPackagePath) { Inspect-Legacy $PreviousPackagePath }
    if ($LegacyReproductionOnly) { Inspect-Legacy $PackagePath; return }
    Inspect-Package $PackagePath
    Write-Output 'Read-only launch-condition checks passed; no installation actions were run.'
} finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($installer) }
