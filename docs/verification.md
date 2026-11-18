# Initial 0.1.0 verification — 18 November 2026

This historical report describes the initial preview. See `verification-v0.1.1.md` for the installer
and update-notification follow-up, including its GitHub release status.

Environment: Windows x64 (build 26200), workspace-local .NET SDK 10.0.100. Host .NET 9 was
insufficient for the selected .NET 10 target, so the newer SDK was installed only under the
workspace `work` directory. Published x64 runtimes are pinned to 10.0.15.

## Actual results

| Check | Result |
|---|---|
| Release solution build (11 projects) | Passed, zero warnings/errors |
| Core unit tests | 38 passed |
| Networking tests | 17 passed |
| Storage/service integration tests | 19 passed |
| IPC tests | 10 passed |
| Dashboard calculation tests | 4 passed |
| Total | **88 passed, zero failed or skipped** |
| Self-contained Windows x64 dashboard and service publish | Passed |
| WiX x64 MSI build with ICE validation | Passed, zero warnings/errors |
| Published service: named-pipe status, seeded favorites, cycle, restart and selected-profile persistence | Passed in isolated simulation |
| Running dashboard against simulated service | Accessibility state verified: simulation banner, two profiles, enrolled fictional adapters, per-family internet/DNS health |
| English/Polish translation key parity | Passed |

Tests include full profile rollback, cancelled apply with independent rollback token, failed rollback
retaining the journal, crash recovery, enrollment and controller authorization, rejection of forged
service pipes, bounded/malformed IPC, SQLite durability and history retention, route-only failover,
DNS-only failure, independent IPv4/IPv6, hysteresis, all-down preference, recovery, physical missing-NIC
simulation at runtime/boot and reconnect, and deferred LAN-only configuration. Storage trust tests
reject untrusted owners/writers and hard-link aliases.

Native dispatcher tests replace Windows networking cmdlets with in-memory stubs and execute the
real embedded PowerShell dispatch code. A local loopback TCP test exercises source/interface binding.
No test executes native network configuration commands. The dependency audit initially rejected
SQLitePCLRaw 2.1.11; Microsoft.Data.Sqlite was upgraded to 10.0.15, resolving SQLitePCLRaw 2.1.13.
Restore now succeeds with warnings treated as errors; audit warnings were not suppressed.

Independent review identified and fixed favorites filtering, pre-existing service-data trust,
bounded profile storage, unplugged-adapter transaction scope, boot/reconnect LAN configuration,
route drift reconciliation and unsupported/delayed native route restoration.

## Not yet validated

- Real adapter configuration, DHCP/SLAAC reacquisition, rollback and routing under Windows 10/11.
- MSI installation, upgrade, uninstall, SCM account/ACL behavior and Windows reboot restore.
- External security review, executable/MSI signing, GitHub-hosted CI execution and publishing.
- Visual/DPI/accessibility polish and actual tray interaction. Native accessibility inspection
  succeeded, but screenshot capture showed an unrelated foreground application, so no screenshot
  is presented as visual proof and no coordinate clicks were sent.
- Profile address/DNS editing currently uses JSON within the localized dashboard; service/OS
  diagnostic details and routing reasons remain English. Historical availability is sampled.

The [VM acceptance matrix](vm-acceptance.md) is the release gate for native behavior. The service
defaults to simulation; enabling live mode and enrolling real adapters require deliberate administrator
actions. No service was installed and no host network settings were changed during development.
