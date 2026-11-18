# NetSwitch design

Approved scope: open-source Windows 10/11 x64 network manager using WPF, a privileged service,
secured local named pipes, SQLite and WiX. Copyright: NetSwitch contributors; MIT.

## Boundaries

Only adapter GUIDs in the service-owned enrollment list may be changed. Enrollment changes
require an elevated administrator. The dashboard runs as a normal user. Local authenticated
users may inspect status; only explicitly authorized local controllers may select/edit profiles.
The installer does not enroll adapters. Normal developer runs use an isolated simulated backend.
An administrator must explicitly opt the installed service into live network changes.

Profiles independently define IPv4/IPv6 addressing, gateway, DNS and metrics. AddressMode.Unchanged
preserves a family's IP/DNS configuration; InternetCandidate adapters still participate in routing
preference for that family. Adapters remain enabled, including every unmanaged adapter. Internet checks are
optional for local-only profiles. Profile application records a durable configuration snapshot
before mutation. Exceptions restore it; failed rollback retains the journal for recovery.
Boot recovers an interrupted transaction before restoring the last selected profile.

## Routing

Failover changes route preference only. Backup IP and DNS configuration must survive unchanged.
Each family has independent reachability and DNS measurements. Prefer the user's requested
adapter, otherwise select the healthy managed candidate with lowest measured latency. Use
failure/recovery streaks to avoid oscillation. If no candidate works, choose the manually preferred
adapter and continue sampling. A recovering preferred adapter is selected after confirmation.
More-specific Windows/VPN routes remain authoritative; dashboard labels describe preference.

## Components

Core: immutable contracts, validation, route policy, transactional orchestrator, adaptive intervals.
Networking: read-only discovery, controlled Windows configuration, snapshots, source-bound probes,
and an in-memory deterministic simulation. Storage: SQLite profiles, enrollment, selection,
transaction journal and bounded history. IPC: bounded framed JSON and authenticated pipe ACLs.
Service: serialized command/monitor loop and boot recovery. App: localized WPF profile editor,
adapter enrollment controls, diagnostics/history, tray favorites and all-profile menu.

## Verification and release

Automated tests use simulation, fake probes, temporary SQLite databases and non-mutating IPC.
No developer test may alter the host network. Native mutation and MSI installation require a
separate disposable Windows VM acceptance run. Installer/build success is distinct from that
acceptance gate. English is fallback; JSON translation files require no application logic changes.
