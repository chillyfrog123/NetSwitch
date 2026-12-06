# NetSwitch manual Ethernet and USB switch

Design for review  Windows 10 and 11 x64

## Everyday use

Setup asks the user to identify the wired adapter and their phone's USB tethering adapter. The phone must be connected with tethering enabled to finish pairing. Ethernet is the initial selection. Left-clicking the tray icon or pressing the same configurable global shortcut toggles the choice. Right-click opens a compact menu showing adapter names, connection state, current selection, and controls for changing the shortcut and paired adapters. The icon and tooltip distinguish the selected connection from a disconnected adapter. A request to select an unavailable adapter leaves the previous choice in effect and explains what happened.

## Routing and mobile data

Hovering the tray icon shows the current in-use adapter by its Windows display name, for example "Using Ethernet 2". Read the effective default route independently of the saved preference, including after a cable is unplugged. If no usable route exists, show "No active internet adapter". If IPv4 and IPv6 use different adapters, identify each. Hover is read-only. A single left-click switches immediately without opening the popout. Right-click opens the popout without switching.

Keep both adapters enabled. Prefer the selected adapter for new default-route traffic in each supported IP family. Preserve IP addresses, DNS configuration, and access to directly attached LANs. Existing sessions may need to reconnect. A loss of internet never triggers an automatic selection change.

When Ethernet is selected, block off-link internet traffic through the paired phone, including IPv4 and IPv6. This must hold across cable loss, DHCP renewals, phone reconnect, service restart and reboot before sign-in. Route priority alone cannot enforce this. Use persistent, interface-scoped Windows filtering for enforcement and route preferences for selection. Cover traffic from apps explicitly bound to the phone. Validate the filter's behavior on real Windows before claiming support. The guarantee begins after pairing completes and covers the identified USB adapter. A phone presented by Windows as a new network adapter requires pairing again.

Remember the last explicit selection. If USB is selected and disconnected, display it as unavailable. Ethernet can carry traffic under ordinary Windows routing until the selected phone returns. Only selecting USB grants permission to use the phone. Other adapters, VPN settings and router configuration are outside the app's management.

## Approaches

The user chose an installed tray app and Windows service. One administrator approval during installation allows routine switching from the desktop without repeated prompts. A portable elevated process would be simpler to distribute but would leave startup and reconnect enforcement dependent on when the user launches it.

## Implementation choices proposed for review

Use a native Windows tray UI in C# with a small privileged service. Start the service at boot and the tray at sign-in. Restrict local service requests to the configured user and administrators, and validate the operation and adapter pair. Store adapter identities and the last confirmed selection. Serialize switches, verify routing and filter state before reporting success, and recover interrupted changes conservatively. Keep the mobile-data block during ambiguous recovery. Detect hotkey conflicts and retain the previous working shortcut. Provide a normal Windows installer and uninstaller. Restore only app-owned changes during removal.

## Rebuild and acceptance

The approved layout uses a rounded tray-anchored popout. Place the editable keybind above a divider. Show two adapter rows with name, link and internet status and a green USING indicator for the effective route. Separate the footer with a green line. Put NetSwitch and its installed version at bottom left, a light/dark toggle and the release button at bottom right. Start with the Windows theme, remember the user's override and support keyboard operation.

The signed-in tray process checks the latest stable release of chillyfrog123/NetSwitch on first use and every six hours, including overdue checks after sleep. Opening the popout must not trigger extra requests. When current, display a disabled "Up to date" button with the panel background. For a newer release, show the version and enable the button to open its GitHub release page. The user downloads and runs the MSI manually. Distinguish failed checks from confirmed current status.

Ship a per-machine x64 MSI. Detect prior versions, label the action Update, preserve settings created by the rebuild and warn before an interactive downgrade. Unattended downgrades are rejected. Start the service at boot and launch the tray at user sign-in.

Preserve the four uncommitted installer edits separately before replacing tracked content in the existing GitHub repository. Keep Git history through an ordinary replacement commit. The first release focuses on the tray workflow.

Check both toggle controls, right-click menu, shortcut conflicts, disconnected targets and repeated switches. On a dual-adapter Windows test system, verify actual egress for each supported IP family and wired LAN access while USB is selected. With Ethernet selected, capture on the phone adapter during Ethernet loss, reconnect and startup and verify that off-link internet probes cannot leave through it. Check service interruption and uninstallation. Record which checks ran on hardware and which remain unverified.
