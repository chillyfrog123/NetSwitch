# NetSwitch

NetSwitch is a Windows 10/11 x64 tray app for choosing between wired Ethernet and a phone connected through USB tethering.

Run the MSI, connect the phone with USB tethering enabled, then right-click the NetSwitch tray icon to pair the two adapters. A left-click or the global shortcut switches the preferred connection. Hover over the icon to see the adapter used for the default route. Right-click to view connection status, change the shortcut or switch themes.

Selecting Ethernet installs a filter on the paired USB interface to block off-link traffic. Both adapters remain enabled for local access. The service starts at boot and the tray starts at sign-in. An unplugged phone that Windows later identifies as a different adapter requires pairing again.

NetSwitch checks the latest stable GitHub release every six hours. When an update is available, the popout opens its release page. Download the MSI and run it to update the existing installation.

## Build and verify

On Windows with the .NET 10 SDK and PowerShell, run:

```powershell
dotnet run --project tests/ManualReleaseChecks -c Release
dotnet run --project tests/ManualServiceChecks -c Release
./build.ps1
```

The build creates a self-contained x64 MSI in `outputs`. Supply the optional `-PreviousPackagePath` argument to compare upgrade metadata with an older MSI.

The test executables exercise switching and recovery with simulated policy changes, local IPC, route classification and release-check timing. Hardware acceptance requires two live connections and packet capture during switching, USB reconnect, Ethernet loss and reboot. Those scenarios and an installed upgrade still require verification.
