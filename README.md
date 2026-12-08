# NetSwitch

NetSwitch is a Windows 10/11 x64 tray app for choosing a preferred network adapter. You can select physical and virtual adapters.

Run the MSI, then right-click the NetSwitch tray icon and open the gear. Under **Selected adapters**, choose an adapter and click **Add**. Repeat for each adapter you want in Quick Switch. Select **Use** next to an adapter in Quick Switch to prefer it. A left-click on the tray icon or the global shortcut cycles through available selected adapters. Click the gear twice from Quick Switch to open appearance and shortcut settings.

Data Guard supports **Off**, **Internet only** (local network access stays available), and **All traffic**. To restore an adapter disabled by NetSwitch, open the gear, find the adapter under **Data Guard** and choose **Off**. Protected adapters stay visible even when disconnected or hidden by the adapter type filter. The service starts at boot and the tray starts at sign-in. Opening NetSwitch manually can ask Windows for approval to start its service. If Windows gives a reconnected device a new adapter identity, add it again.

NetSwitch checks the latest stable GitHub release every six hours. When an update is available, the popout opens its release page. [Download the current MSI](https://github.com/chillyfrog123/NetSwitch/releases/latest) and run it to update an earlier 0.2.x installation. Starting with 0.2.2, setup warns if the selected package is older and lets you choose **Install older** or **Cancel**. Unattended installs do not downgrade. An older build may not understand settings saved by a newer one. Older released MSI files retain the behavior they shipped with.

## Build and verify

On Windows with the .NET 10 SDK and PowerShell, run:

```powershell
dotnet run --project tests/ManualReleaseChecks -c Release
dotnet run --project tests/AdapterGuardChecks -c Release
dotnet run --project tests/ManualTrayChecks -c Release
dotnet run --project tests/ManualServiceChecks -c Release
./build.ps1
```

The build creates a self-contained x64 MSI in `outputs`. `Directory.Build.props` sets the shared product version; use a strictly increasing three-part version for packaged releases, including any build intended to upgrade an installed preview. For a release, commit the version bump first, then run `./build.ps1 -ReleaseTag vX.Y.Z`. The tag must match the product version, the checkout must be clean, and both executables must embed the checkout’s commit. GitHub Actions enforces the same rules on tag builds. Supply the optional `-PreviousPackagePath` argument to compare upgrade metadata with an older MSI.

The NetSwitch release line is 0.1.1, 0.1.2, 0.2.0, 0.2.1, 0.2.2, 0.2.3, 0.2.4 and 0.2.5. The rebuilt historical snapshots [0.2.2](https://github.com/chillyfrog123/NetSwitch/releases/tag/v0.2.2) and [0.2.3](https://github.com/chillyfrog123/NetSwitch/releases/tag/v0.2.3) correspond to the earlier 0.5.1 and 0.5.2 builds. The latest patch is listed on the [current release page](https://github.com/chillyfrog123/NetSwitch/releases/latest). Windows treats the 0.2.x installers as older than installations already reporting 0.5.x.

To diagnose adapter enumeration without applying network changes, run `dotnet run --project tests/ManualServiceChecks -c Release -- --adapter-read-only`.

The test executables exercise switching and recovery with simulated policy changes, local IPC, route classification and release-check timing. Hardware acceptance requires two live connections and packet capture during switching, USB reconnect, Ethernet loss and reboot. Those scenarios and an installed upgrade still require verification.
