# Adapter switching and Data Guard

Right-click the tray icon and open the gear. Choose a device under **Selected adapters** and click **Add**. Each addition appends to the list used by Quick Switch. **Remove** takes that adapter out of Quick Switch. Its Data Guard setting remains available below. The type filter starts at **All adapters**. NetSwitch identifies each adapter by its Windows interface GUID.

Choose **Use** in Quick Switch to activate a specific adapter, or **Next adapter** to cycle through the list. The tray icon and keyboard shortcut also cycle through connected adapters that can be activated. Upgrades from 0.2.5 import both of your selected adapters, their order, your active choice and your configured guards.

- **Off:** No Data Guard restriction.
- **Internet only:** Keeps local network access and blocks outbound and forwarded IPv4/IPv6 Internet traffic on the adapter when it is a standby adapter. The block is paused while this is the selected adapter. NetSwitch refuses to block your preferred route when it cannot see another connected adapter with internet access.
- **All traffic** disables the adapter in Windows, blocking local and non-IP traffic as well. NetSwitch checks for another usable connection before applying a full block that would take your last connection offline. To re-enable the device, open the gear, find its Data Guard row and click **Off**. The row stays available even if the device disappears from the network list. NetSwitch re-enables only devices it disabled.

You can turn Data Guard Off even while NetSwitch is recovering from a failed switch. If Windows cannot apply the change immediately, NetSwitch keeps the Off request and retries instead of reinstating the old block. Other interrupted or failed changes reconcile to the most recent confirmed configuration. The service's network journal tracks original interface settings. If a previously disabled device is removed, reconnect it to restore it; a device disabled before NetSwitch took control is not automatically enabled.
