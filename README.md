# NetSwitch

NetSwitch is a Windows 10/11 x64 tray app for switching between two supported network adapters, including Ethernet, USB tethering and supported virtual adapters.

Run the MSI, then right-click the NetSwitch tray icon to open Quick Switch. Use the gear to pair adapters and configure Data Guard; select Physical, Virtual or All adapters to filter the list. Physical is the default. Click the gear again to open appearance and shortcut settings. A left-click or the global shortcut switches the preferred connection.

Data Guard supports Off, Internet only (local network access remains available), and All traffic. A fully blocked adapter stays blocked until you turn the block off. The service starts at boot and the tray starts at sign-in. If Windows gives a reconnected device a different adapter identity, pair it again.

NetSwitch checks the latest stable GitHub release every six hours. When an update is available, the popout opens its release page. Download the latest MSI and run it to update the existing installation. Starting with 0.5.1, setup warns if the selected package is older and lets you choose **Install older** or **Cancel**. Unattended installs do not downgrade. An older build may not understand settings saved by a newer one. Older released MSI files retain the behavior they shipped with.

## Build and verify

On Windows with the .NET 10 SDK and PowerShell, run:

```powershell
dotnet run --project tests/ManualReleaseChecks -c Release
dotnet run --project tests/AdapterGuardChecks -c Release
dotnet run --project tests/ManualServiceChecks -c Release
./build.ps1
```

The build creates a self-contained x64 MSI in `outputs`. `Directory.Build.props` sets the shared product version; use a strictly increasing three-part version for packaged releases, including any build intended to upgrade an installed preview. Supply the optional `-PreviousPackagePath` argument to compare upgrade metadata with an older MSI.

The test executables exercise switching and recovery with simulated policy changes, local IPC, route classification and release-check timing. Hardware acceptance requires two live connections and packet capture during switching, USB reconnect, Ethernet loss and reboot. Those scenarios and an installed upgrade still require verification.
