# Adapter switching and Data Guard

Right-click the tray icon for Quick Switch and the installed version/update button. Click the gear to configure the two adapters or their individual protection. Click the now red gear again for the centered general settings window, or Back to return to Quick Switch. Left-clicking the tray icon still switches the active adapter. The list starts with physical adapters; Virtual and All are available. Each adapter is identified by its Windows interface GUID, not by whether it is USB.

- **Off:** No Data Guard restriction.
- **Internet only:** Keeps local network access and blocks outbound and forwarded IPv4/IPv6 Internet traffic on the adapter when it is a standby adapter. The block is paused while this is the selected adapter. NetSwitch refuses to block your preferred route when it cannot see another connected adapter with internet access.
- **All traffic:** Administratively disables that adapter, including local and non-IP traffic. This can disconnect the current session. Quick Switch cannot activate a fully blocked adapter. Set the mode back manually; NetSwitch only re-enables an adapter if it previously took ownership of disabling it.

You can turn Data Guard Off even while NetSwitch is recovering from a failed switch. If Windows cannot apply the change immediately, NetSwitch keeps the Off request and retries instead of reinstating the old block. Other interrupted or failed changes reconcile to the most recent confirmed configuration. The service's network journal tracks original interface settings. If a previously disabled device is removed, reconnect it to restore it; a device disabled before NetSwitch took control is not automatically enabled.

Cloud verification: Release cross-build for Windows, mocked guard/route/rollback tests, tray model tests. Before deploying to a machine that depends on remote access, check the WPF interactions and both guard modes with a spare adapter in a disposable Windows session.
