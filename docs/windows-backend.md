# Windows networking backend

`WindowsNetworkBackend(bool allowLiveChanges, Func<Guid,bool> isEnrolled,
IWindowsCommandRunner? runner = null)` implements `INetworkBackend`. Both the explicit live-change
flag and the service's current adapter enrollment predicate must permit every adapter before a
mutation is dispatched. Discovery uses .NET `NetworkInterface` read-only APIs. Capture is read-only;
it does not require live changes to be enabled. No backend operation disables an adapter.

The privileged boundary exposes four typed operations: Capture, Apply, PreferRoutes and Restore.
`PowerShellWindowsCommandRunner` always executes the assembly's fixed embedded dispatcher.
Operation data is bounded JSON on standard input, never interpolated into executable PowerShell.
Adapter identity is resolved by GUID to interface index immediately before each operation. Addresses,
families, prefixes, snapshot identity, metrics and native enum values are checked before dispatch.
There is no process, executable, command, script, hostname or shell field in the service command API.
The native process has a 45-second deadline and is terminated if cancelled.

## Configuration and snapshots

Each family independently supports Unchanged, Automatic or Static addressing. A changed family
sets its DNS list (empty means DHCP/default DNS), addressing policy and interface metric. IPv6
Automatic enables DHCP and router discovery; IPv6 Static disables both. Configuration writes target
the Windows ActiveStore; the service's saved profile supplies persistence and boot application.
DNS settings use Windows' DNS client cmdlets, whose changes persist in Windows configuration.

Snapshots capture each present family's DHCP and router-discovery policy, automatic/manual interface
metric, all unicast addresses and their prefix origin/SkipAsSource, DNS list and automatic/static DNS
origin, and the active default routes' next hop, metric and protocol. Only NetMgmt, Dhcp and Icmp
default-route origins are supported (Windows router-advertisement routes use Icmp). Other origins,
including Local/Other, reject snapshot validation before transaction mutation. Native Apply
independently preflights both changed families before its first write, covering protocol changes
between capture and application. DNS origin is read from the
adapter's Tcpip/Tcpip6 registry configuration because Get-DnsClientServerAddress alone does not
distinguish manually configured DNS from DHCP-provided DNS.

Restore recreates manual addresses and manually configured default routes, restores original
DHCP/router-discovery policy, DNS policy/list and metrics, and adjusts surviving automatic default
routes back to their captured metrics. DHCP and SLAAC addresses/routes are reacquired by their
original protocol; a leased address is never converted into a static address. A lease can change
while a transaction is running. The manual-alias restore sequence reapplies DHCP after address
creation because New-NetIPAddress can disable DHCP. DNS and policy restoration are attempted even
after an address/route error; restoration continues to other adapters and reports aggregate errors
so the transaction journal remains available for recovery. Restore polls native readback for up to
about three seconds per family, confirming policy, manual IP/prefix/SkipAsSource, DNS origin/list,
every original default route's protocol/gateway/metric and availability of reacquired DHCP/RA
addresses. Missing or unconfirmed state reports failure and retains the journal. The snapshot is not a lease-server
backup and cannot guarantee the same DHCP lease or SLAAC temporary address.

## Route preference

Failover accepts one family, one preferred managed GUID and the exact managed GUID set. It changes
only those interfaces' metrics and existing default-route metrics for that family. Effective managed
default costs are normalized to 5+0 for the preferred adapter and 50+100 for alternatives, so old
large route metrics cannot defeat the requested managed preference. The operation verifies the
metric readback. Interfaces with no default route are skipped, allowing local-only profiles without
a gateway. Interface/address configuration and DNS lists remain intact during failover.

More-specific routes are never removed or rewritten by route preference, and unmanaged interfaces
and their default routes are never modified. Windows continues to apply longest-prefix routing;
an unmanaged or VPN route can remain authoritative. These are managed default preferences, not a
promise that every application or destination must use the selected adapter. The configuration
metric is an initial value; the route policy can subsequently normalize it.

## Verification and probes

`NativeProfileVerifier` always reads configuration back, including address mode, static addresses,
gateway, DNS policy/list and manual-metric policy. The native mutation checks its exact numeric
metric immediately, while later profile checks allow the routing policy to change that value.
Local-only profiles need no internet. Profiles with RequireInternet also need an adapter passing
both independent reachability and DNS measurements for each configured candidate family.

`SourceBoundConnectivityProbe` uses numeric IPv4/IPv6 TCP endpoints and the adapter's own configured
DNS servers. It never calls the process/global DNS resolver. Every TCP and UDP socket binds both
the adapter-specific source address and Windows IP_UNICAST_IF/IPV6_UNICAST_IF interface index.
IPv6 link-local scope IDs are set explicitly. Missing source addresses, unavailable resolver families,
timeouts and resolver failure do not trigger an unbound/global fallback. Multiple TCP endpoints
and up to four configured resolvers/sources are checked concurrently with finite per-socket timeouts
(1.5 seconds by default). TCP and DNS results remain independent. UDP DNS queries have random
transaction IDs and validate the reply source/port, DNS transaction/header, echoed question and a
structurally valid A/AAAA answer. Truncated DNS replies fail conservatively; TCP DNS fallback is not
implemented. TCP connection success measures endpoint reachability, not unrestricted internet or
successful captive-portal authentication. Default checks contact Cloudflare/Google numeric TCP
addresses and query `example.com` using the configured resolvers.

`SimulatedNetworkBackend` and `SimulatedConnectivityProbe` never invoke native networking APIs.
They expose two deterministic adapters:

| Adapter | GUID |
| --- | --- |
| Simulated Ethernet | `11111111-1111-1111-1111-111111111111` |
| Simulated Wi-Fi | `22222222-2222-2222-2222-222222222222` |

Simulation supports configuration, snapshots/restore, independent family preferences and
`SetHealth(adapterId, family, reachable, dnsHealthy, latencyMs)` for deterministic monitor tests.
Health diagnostics are explicitly marked SIMULATION and include the selected source address.

## Verification status and remaining acceptance

Automated networking tests exercise opt-in/enrollment gating, rejected malformed/injected addresses,
snapshot identity and all-before-any validation, simulation restoration, independent-family failover,
source/resolver confinement, independent DNS failure, malformed DNS responses and local-only native
readback. Four tests execute the actual embedded PowerShell dispatcher with all networking cmdlets
replaced by in-memory functions and module autoload disabled. These verify high-metric route
normalization, preservation of unmanaged/more-specific/other-family routes, absence of address/DNS
calls during failover, DHCP/manual-alias/static-DNS restoration, rejection of unsupported original
defaults before mutation and failed restoration when a dynamic default is missing. They perform no host network
changes. Native backend compilation and these tests are distinct from real-driver acceptance.

Before enabling live mode in a production installer, use a disposable Windows 10/11 VM to validate:

1. DHCP IPv4, DHCPv6/SLAAC and static dual-stack configuration on physical and virtual adapters.
2. DNS automatic/static-origin registry readback and per-family Set-DnsClientServerAddress behavior.
3. ActiveStore behavior, DHCP lease/RA reacquisition, rollback after every partial mutation and reboot
   recovery with pending journals. Exact live lease restoration is not promised.
4. TCP/UDP source + interface binding with packet capture while backup/VPN adapters remain enabled.
5. Managed preference against high metrics, other-family failures, more-specific VPN routes and
   unmanaged default routes, including disconnected adapters and local-only profiles.
6. MSI/service permission boundaries and interrupted uninstall/recovery behavior.

No real adapter configuration or elevated native mutation was executed during development.

## Primary technical references

- [Set-NetIPInterface](https://learn.microsoft.com/en-us/powershell/module/nettcpip/set-netipinterface)
- [Set-NetRoute](https://learn.microsoft.com/en-us/powershell/module/nettcpip/set-netroute)
- [Set-DnsClientServerAddress](https://learn.microsoft.com/en-us/powershell/module/dnsclient/set-dnsclientserveraddress)
- [Windows IPv4 socket options](https://learn.microsoft.com/en-us/windows/win32/winsock/ipproto-ip-socket-options)
- [Windows IPv6 socket options](https://learn.microsoft.com/en-us/windows/win32/winsock/ipproto-ipv6-socket-options)
