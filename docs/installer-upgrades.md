# Installer compatibility and upgrades

The x64 MSI takes its ProductVersion and output name from the shared MSBuild `Version`.
The UpgradeCode remains `81050C52-7CE0-4A34-AE61-1D04B0EA6DA3` so newer packages find
existing installations. The default English package is also copied to the output root as
`NetSwitch-<version>-win-x64.msi`, keeping the release/build entrypoint stable.

## Windows version detection

The 0.1.0 launch condition used `VersionNT64 AND (WindowsBuild >= 10240)`. Windows Installer
compatibility properties can describe an older Windows version in some host/compatibility
contexts; comparing that reported build with a Windows 10 minimum can incorrectly reject a
Windows 11 machine. The reported failure was on Windows 11 Pro 25H2, build 26200.9168.

The current read-only COM session on this computer reports WindowsBuild=26200 and VersionNT=1000,
so this session does **not** independently reproduce the user's original install-time failure.
The regression test explicitly labels its separate session-only compatibility fixture:
VersionNT/VersionNT64=603, WindowsBuild=9600. Under that fixture, the original MSI's condition
evaluates false and its LaunchConditions action returns 3. The replacement condition passes the
same legacy MSI-property fixture when the native registry identifies supported Windows.

The replacement uses 64-bit registry searches for:

| Property | Registry value |
| --- | --- |
| OS major/minor | `HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\CurrentMajorVersionNumber` / `CurrentMinorVersionNumber` |
| Actual build | `CurrentBuildNumber` under the same key |
| Client installation | `InstallationType` under the same key |
| Native architecture | `HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Environment\PROCESSOR_ARCHITECTURE` |

Windows Installer raw DWORD registry searches return `#10` / `#0`, not plain `10` / `0`.
The compiled condition compares those exact DWORD encodings. It requires major 10, minor 0,
build >=10240, Client installation, AMD64 architecture, VersionNT64 and workstation product type.
Missing values fail closed. x86, ARM64, Windows 8.1 and Windows Server are rejected. An existing
product's `Installed` state bypasses the OS gate so repair/removal remains possible even when
the OS registry cannot be read. The original Windows 10 build floor is unchanged; no unsupported
claim that .NET 10 universally requires build 17763 was introduced.

## Native installation flow

- First installation shows **Install**.
- Finding an earlier version with the same UpgradeCode shows **Update**, describes the application
  and service replacement, and states that saved configuration and translations are preserved.
- Rerunning the installed same-version MSI shows **Repair** and **Remove**.
- A newer installed version blocks a downgrade.

English and Polish text is authored in `installer/Package.en-us.wxl` and `Package.pl-pl.wxl`.
`IgnoreLanguage="yes"` deliberately leaves Upgrade.Language empty: an English installation is
also detected by a newer Polish MSI, and vice versa. English is the default output; a separate
Polish build can use `-p:Cultures=pl-pl`. Translations do not introduce feature/path selection or
another license agreement prompt. Installation continues to use the fixed Program Files path.

Major upgrades remove the old product **after InstallInitialize**, before ProcessComponents.
This puts old-product removal inside the Windows Installer transaction so a later installation
failure can roll the old application back. Standard MSI service controls stop NetSwitch during
install/uninstall and wait for it to stop, remove the old service on uninstall, and start the newly
installed service. No installer action changes adapter enrollment or opts into live networking.

## Saved data

The installer replaces installed binaries under Program Files. It does not own the service's
SQLite database or dashboard-created files and never adds wildcard RemoveFile entries for them.
The existing permanent ProgramData component and its GUID remain unchanged.

The following remain outside installer deletion/replacement:

- `%ProgramData%\NetSwitch\netswitch.db` and its SQLite sidecars, including profiles, selection,
  history, enrollment, controllers and pending recovery transactions.
- `%ProgramData%\NetSwitch\service-settings.json` and other service-created configuration.
- `%LocalAppData%\NetSwitch\settings.json`, user translations and simulation data.

Update, repair and removal preserve these locations. Preservation does not mean an older binary
can necessarily read a future database schema; future schema migrations must retain their own
transactional compatibility and backup policy. No data migration or reset is introduced here.

## Non-mutating verification

Run:

```powershell
./scripts/test-installer.ps1 -PackagePath ./artifacts/installer/NetSwitch-0.1.1-win-x64.msi -ExpectedVersion 0.1.1
```

Optionally add `-PreviousPackagePath <0.1.0 MSI>` to include the original condition's compatibility
fixture. `-LegacyReproductionOnly -PackagePath <0.1.0 MSI>` checks only that labeled fixture and
prints the actual COM-host properties separately.

The test opens the MSI database read-only and an isolated Windows Installer session with machine
state ignored. Its hardcoded action allowlist contains **only AppSearch, FindRelatedProducts and
LaunchConditions**. It never calls INSTALL, an install sequence, ExecuteAction, service actions,
custom actions or a UI action. Fixture values are changed only inside that disposable session;
the operating-system registry and product registration are never written.

Checks include actual native AppSearch/launch results; 12 positive/negative OS fixtures; explicit
DWORD prefixes; x64 SummaryInformation; shared version/UpgradeCode; native Install/Update show
conditions; localized labels and preservation text; cross-language upgrade matching; downgrade
protection; transaction scheduling; stop/wait service flags; and permanent/no-removal data rules.
Windows Server CI hosts are expected to fail the actual client OS gate while still passing the
supported-client fixtures. No test assumes that a CI host is a desktop version of Windows.

The English MSI compiled successfully and these non-mutating tests passed locally. This verifies
authoring and compiled MSI behavior; it does not prove a real install/upgrade or service rollback.
Native UI rendering, English↔Polish upgrade, repair/removal, pending-journal retention and rollback
after a deliberately failed upgrade still require a disposable Windows 10/11 x64 VM. An old 0.1.0
package retains its original launch condition; new authoring cannot rewrite a cached old MSI.
Real installation, upgrade and service/network changes were not performed on the user's computer.

## Primary references

- [Windows Installer 64-bit packages and registry searches](https://learn.microsoft.com/en-us/windows/win32/msi/using-64-bit-windows-installer-packages)
- [Windows Installer property reference](https://learn.microsoft.com/en-us/windows/win32/msi/property-reference)
- [WiX RegistrySearch](https://docs.firegiant.com/wix/schema/wxs/registrysearch/)
- [WiX MajorUpgrade and transactional scheduling](https://docs.firegiant.com/wix/schema/wxs/majorupgrade/)
- [Current .NET Windows support](https://learn.microsoft.com/en-us/dotnet/core/install/windows)
