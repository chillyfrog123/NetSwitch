# NetSwitch

Open-source Windows 10/11 x64 network profile manager. WPF dashboard and tray, a LocalSystem
service, authenticated named pipes, SQLite, English/Polish translations, and a WiX installer.
MIT © 2026 NetSwitch contributors.

**Status: functional 0.1.2 development preview.** Automated tests and the running dashboard use
isolated simulation. Native configuration code is implemented but has not been executed against
real adapters. MSI installation/uninstallation, reboot behavior and actual DHCP/IPv6 rollback
require [disposable-VM acceptance](docs/vm-acceptance.md) before a stable release. No host network
configuration was changed during development. See [verification](docs/verification.md).

## Build and test

On Windows x64, install the .NET 10 SDK. No Visual Studio workload is needed for command-line builds.

```powershell
dotnet build NetSwitch.sln -c Release
dotnet test NetSwitch.sln -c Release
./scripts/build.ps1 -Package
```

Packaging publishes self-contained x64 dashboard/service applications and builds
`artifacts/installer/NetSwitch-0.1.2-win-x64.msi`; it does not install anything. WiX is restored as
an SDK package. Published runtimes and SQLite dependencies are pinned; update them regularly.
CI builds/tests/packages on Windows, and version tags create a **draft** release for review.
Source and releases belong to [chillyfrog123/NetSwitch](https://github.com/chillyfrog123/NetSwitch).
The repository is currently private; access requires an authorized signed-in GitHub account.

## Updates and upgrading

Version 0.1.2 fixes the installed dashboard's connection to the LocalSystem service. Version 0.1.1
omitted a Windows-required pipe access flag, so the service could be running while the dashboard
reported access denied. Install 0.1.2 over 0.1.1 to replace both components; rebooting 0.1.1 does not
repair its permissions. The normal upgrade stops/restarts the service and preserves saved data.

The Settings tab offers optional automatic checks, Check now and Open GitHub releases. A newer
stable release prompts once per version; the download action opens its GitHub page in your browser.
There is no automatic MSI download or execution. Disabling automatic checks prevents their requests.
Language and update preferences are saved together under `%LOCALAPPDATA%\NetSwitch`.

**Private repository limitation:** anonymous GitHub API requests cannot see private releases.
Automatic checks stay quiet when release access is unavailable. Manual checks explain the issue,
and Open GitHub releases opens the browser where you can sign in. No personal GitHub token is
included in the application. Public anonymous update detection will work if the repository later
becomes public.

Run a newer MSI to update an existing installation. It detects the same product family and offers
Update while retaining ProgramData SQLite profiles, history, enrollment, controllers, last selection,
pending recovery state, service configuration and per-user settings/translations. Same-version
installation offers maintenance; older versions cannot replace newer ones. Binary replacement
stops/restarts the service; full native upgrade lifecycle acceptance remains a VM test.

## Try the safe preview

After building, use two terminals, from this directory:

```powershell
dotnet run --project src/NetSwitch.Service -c Release -- --simulation --seed-demo
dotnet run --project src/NetSwitch.App -c Release -- --simulation
```

The demo enrolls two **fictional** adapters and creates two favorite profiles. Its SQLite state is
under `%LOCALAPPDATA%\NetSwitch\Simulation`, separate from installed service data. Explicitly supplied
`--data-dir` and `--pipe` values support isolated tests. Both client and server must use the same
pipe. Closing the dashboard hides it to the tray; use Quit to exit. Stop the console service with
Ctrl+C. If you built the self-contained package, `scripts/preview.ps1` starts both applications.

Tray left-click cycles favorites only; right-click lists every named profile. The dashboard supports
profile name/favorite/preferred-adapter editing, JSON configuration import/export, live traffic
rates/usage, a graph, independent IPv4/IPv6 internet/DNS diagnostics, retained history, and observed
availability. Address/DNS settings are currently edited through validated JSON. The graph covers
recent dashboard samples, and historical availability describes observations rather than guaranteed
continuous uptime. Simulation counters are fixed, so traffic rates settle at zero.

## Live mode and enrollment

Do this **only inside a disposable VM until native acceptance passes**:

1. Install the MSI as administrator. Service starts automatically in simulation; no real adapter
   is enrolled or changed. Dashboard runs without elevation.
2. An administrator may create `%PROGRAMDATA%\NetSwitch\service-settings.json` containing
   `{"enableNetworkChanges":true}`, then restart the NetSwitch service. This deliberate opt-in is
   separate from adapter enrollment. The live service runs only as LocalSystem using its protected
   data directory. Untrusted pre-existing state is rejected, not silently adopted.
3. Run the dashboard elevated, enroll only the intended adapter GUIDs in Access, and authorize
   the normal user's Windows SID as a controller. Restart the normal dashboard. Standard local
   users can inspect status, but only controllers/admins may edit or select profiles. Enrollment
   and controller changes always require elevation.
4. Create a profile from enrolled adapters. Choose a preferred adapter, save, then select it.
   The last successful selection is restored when the service starts, after pending rollback
   recovery. Missing adapters at boot are deferred; available backups can still be monitored.

Never delete a pending transaction row to dismiss a failure. Correct the reported OS/adapter
problem and restart so recovery can finish. Unenrollment requires first removing references from
saved profiles. The active profile cannot be deleted. Storage retains up to 32 profiles/128 KiB
total (32 KiB/profile) to preserve the bounded IPC response.

## Routing and safety

Only enrolled adapters included in a profile may be changed. All other adapters stay enabled for
LAN; NetSwitch never disables adapters. Profiles choose Automatic, Static, or Unchanged separately
for IPv4/IPv6. Unchanged preserves IP/DNS; internet candidates still participate in route preference.
Set `internetCandidate:false` for managed LAN-only adapters. Static DNS overrides are optional;
empty DNS lists reset to automatic DNS. `requireInternet:false` permits intentional local-only setups.

Reachability and DNS use adapter-bound probes, independently for IPv4 and IPv6. Three failures
confirm an outage, two successes confirm recovery. Prefer the selected adapter; otherwise choose
the healthy managed backup with lowest measured latency. Failover/failback changes routing metrics
only, preserving backup IP/DNS. If all fail, retain manual preference and keep monitoring. A physically
absent adapter cannot have a Windows route; its preference remains saved for reconnection.
Route preference is reconciled every 60 seconds to repair DHCP/metric drift. Sampling adapts from
2 seconds during failure through 5 seconds after changes to 30 seconds when stable.

Snapshots are persisted before mutation. Application/readback failure or cancellation triggers a
bounded independent rollback; unsuccessful rollback retains its journal and blocks further changes.
DHCP/SLAAC restore policy and reacquire dynamically, so the exact lease/address is not guaranteed.
Native changes use the ActiveStore for addressing/routes and are reapplied at service startup;
DNS changes persist in Windows. More-specific/VPN routes remain authoritative. The dashboard
shows managed default preference, not packet-by-packet proof of the OS-selected route.

Historical observations are stored every 30 seconds, with 30-day/200,000-row retention. Adapter
counters are cumulative OS counters and may reset across reconnects/reboots. History records
capture those observations; the dashboard guards rate calculations against counter resets/gaps.

## Source and release notes

- [Architecture and design](docs/design.md), [implementation phases](docs/implementation-plan.md)
- [Windows backend and native limits](docs/windows-backend.md)
- [Localization/community translations](docs/localization.md)
- [Security boundary](SECURITY.md), [contributing](CONTRIBUTING.md), [MIT license](LICENSE)
- [VM acceptance matrix](docs/vm-acceptance.md), [actual verification](docs/verification.md)

Remaining release work: native VM matrix, MSI lifecycle and reboot tests, signed release artifacts,
external security review, richer form-based IPv4/IPv6 editing, and accessibility/DPI visual polish.
Service error details and OS diagnostics currently retain English text inside the localized shell.
