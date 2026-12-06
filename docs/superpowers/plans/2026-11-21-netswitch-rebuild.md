# NetSwitch rebuild implementation plan

**Goal** - Switch manually between Ethernet and USB tethering from a compact Windows tray popout or a hotkey.

**Architecture** - A privileged boot service owns routing and mobile-data enforcement. A user-session tray process owns input, appearance and release checks. Windows Installer manages both processes.

**Tech stack** - C#, WPF, Windows networking and filtering APIs, WiX MSI.

**Spec** - `docs/superpowers/specs/2026-11-21-manual-switch-design.md`

## Global constraints

Windows 10/11 x64. Both adapters stay enabled. Mobile data requires explicit selection. GitHub updates are downloaded and installed manually. The popout follows the user's sketch.

## Review focus

Verify the three gestures separately using a switch counter and a popout-open counter. Hover must change neither counter, one left-click must issue exactly one switch, and right-click must only open the popout. After unplugging the preferred adapter, check the tooltip against the effective route, including the blocked-phone and split IPv4/IPv6 cases.

USB reconnect and boot before login, interrupted switches, shortcut conflicts, update failures after sleep, and upgrade from the existing 0.1.2 MSI.

## Build order

1. **Replace the tracked tree.** Verify the backup of the four local edits, retain Git history, license and approved documents, and stage the rebuild in isolation. Keep ignored work and user artifacts. Use one version property for the binaries, MSI and footer.
2. **Enforce selection in the service.** In `src/Service/SwitchController.cs` implement pairing and serialized switching by stable interface identity. Persist intent and confirmed state atomically. Use interface-specific filtering to deny off-link USB egress in Ethernet mode. Verify each supported address family. Test unplug, reconnect, interruption and cold boot with actual traffic in an isolated Windows environment.
3. **Implement tray controls.** In `src/Tray/Popout.xaml` and its view model, place the keybind, two status rows, theme toggle and version controls in the supplied order. Pin the popout to the taskbar work area. Share one toggle command between left-click and the registered hotkey. Handle missing targets and binding conflicts. Test both themes, keyboard traversal, display scaling and dismissal.
4. **Check GitHub releases.** In `src/Tray/ReleaseChecker.cs` request the latest stable release, compare numerical version components, and persist the six-hour due time. Coalesce timer, startup and resume checks. Use a fixed repository release URL and open it only on click. Test newer, equal, older, malformed and offline responses with a fake clock and HTTP handler. Test that no network request occurs on repeated popout opens.
5. **Package the upgrade.** In `installer/Package.wxs` retain upgrade code `81050C52-7CE0-4A34-AE61-1D04B0EA6DA3` and choose a higher MSI version than the shipped release. Use related-product detection for Update copy. Register service boot and tray sign-in startup. Test clean install, legacy upgrade, downgrade warning and consent, unattended downgrade rejection, retained settings on subsequent upgrade, and uninstall cleanup.
6. **Verify and deliver.** Build and test Release, inspect the resulting MSI tables and payload, render the popout and exercise the normal tray workflow. Record any Windows hardware or installation cases that could not be exercised. Deliver the rebuilt source and MSI with their tested versions.
