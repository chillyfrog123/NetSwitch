# Installer and update notification plan — 18 November 2026

Build 0.1.1 fixes the installer OS check, adds optional release notifications and publishes the
first GitHub release. The user explicitly chose to keep `chillyfrog123/NetSwitch` private.

## Required behavior

- Windows 10/11 x64 must pass a true OS check even when MSI reports WindowsBuild=9600/VersionNT=603.
- First install offers Install; an older related product offers Update with data-preservation copy;
  same version supports maintenance and newer installed versions block downgrade. Keep UpgradeCode.
- ProgramData SQLite/profile/enrollment/controller/history/rollback/settings and per-user settings
  and translations survive binary replacement. Installer must not remove or reseed user data.
- Optional automatic release check, manual Check now, and an explicit Open GitHub releases action.
  Download is a browser redirect only. No background MSI download, execution or token storage.
- Private repositories are inaccessible to anonymous release APIs; automatic checks stay quiet,
  manual checks explain unavailable access, and the GitHub browser link remains usable after sign-in.
- Persist update preferences while preserving language settings. Bound network operations, validate
  release versions and URLs, skip drafts/prereleases, throttle/deduplicate prompts, honor disabling.

## Parallel implementation and verification

- Installer owner: fix OS gate, update UX, safe major upgrades, non-mutating MSI COM regression checks.
- Dashboard owner: update checker, settings/EN/PL UI, fake-HTTP policy and settings tests.
- Coordinator: shared version/build/release handling, database preservation test, complete build/test,
  source/artifact review and private GitHub release publication.

Native install, uninstall and upgrade acceptance remain separate VM checks. Development must not
change host network settings, install a privileged service, or run an MSI install sequence.
