# NetSwitch 0.1.1 verification — 18 November 2026

Workspace: `C:/Users/aarik/Documents/ChatGPT/NetSwitch`. This is the maintained source repository;
the initial generated preview folder remains a historical output. .NET SDK 10.0.100 was reused
from the workspace-local installation; published runtimes remain pinned to 10.0.15.

## Local results

| Check | Actual result |
|---|---|
| Release solution build | Passed, zero warnings/errors |
| Core unit tests | 38 passed |
| Network backend/probe tests | 17 passed |
| Storage/service integration tests | 20 passed |
| IPC tests | 10 passed |
| Dashboard/update tests | 45 passed |
| Total automated tests | **130 passed, none failed or skipped** |
| Self-contained x64 dashboard/service publish | Passed |
| WiX x64 installer rebuild with ICE validation | Passed, zero warnings/errors |
| Read-only compiled MSI checks | Passed: 12 OS cases, actual AppSearch/LaunchConditions, x64/version, payload versions, Install/Update/maintenance, cross-language upgrades, downgrade prevention, transactional service control and data retention |
| Published service simulation smoke | Passed: favorites, authenticated pipe status, restart and selected-profile persistence |

The old MSI rejects an explicitly labeled isolated compatibility fixture using VersionNT=603 and
WindowsBuild=9600. The new MSI passes the same fixture by reading native 64-bit registry data.
On this host, COM sessions in both PowerShell versions actually reported VersionNT=1000 and
WindowsBuild=26200; the exact original msiexec context was not reproduced or logged. No installation
sequence was run. See [installer details](installer-upgrades.md) for this distinction and the checks.

A final packaging check caught an incremental-build hazard: the first version-0.1.1 MSI still embedded
0.1.0 binaries from the earlier binder directory. A new payload-version assertion failed against it.
Packaging now performs an installer Rebuild after publish; the rebuilt MSI passes assertions that
all NetSwitch executables/libraries are 0.1.1.0, as well as ProductVersion=0.1.1.

Update tests use fake HTTP responses and cover newer/equal/older versions, stable-release filtering,
malformed/oversized responses, cancellation, unavailable/private releases, trusted browser links,
disabled checks, 24-hour throttle, future/maximum timestamps, prompt deduplication and settings
migration. The repository remains private: anonymous release checks cannot see its releases, and
no credentials or automatic downloads/installations were added.

The running dashboard was visually inspected. The inspection revealed unreadable headers/background
from implicit WPF styling; explicit window styling and header text colors corrected the rendering.
Interactive update-page acceptance was not completed, so the UI has build/unit coverage plus the
documented visual inspection rather than a claimed end-to-end browser-download test.

Independent review found no remaining confirmed blocker after fixing cross-language upgrade
detection. SQLite initialization preserves profiles, selection, enrollment, controller access,
history and pending rollback state. Existing per-user language/update settings share the same path.

## Release and remaining acceptance

The intended release is [v0.1.1](https://github.com/chillyfrog123/NetSwitch/releases/tag/v0.1.1) in the
private repository. Publication and hosted CI are verified separately when the release is prepared;
local checks above do not imply a hosted workflow has passed.

Full real MSI install/update/repair/uninstall, reboot and native network mutation acceptance still
require a disposable Windows VM. Existing cached 0.1.0 packages retain their original condition;
0.1.1 cannot rewrite an older cached MSI. There was no host service installation or network change.
