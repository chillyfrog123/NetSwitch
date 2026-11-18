# Security policy

This initial implementation is under development. Native network mutation and service installation
need the disposable-VM acceptance checks before a public stable release. Release artifacts are
unsigned unless a maintainer adds signing to the release process.

Report suspected privilege escalation or unauthorized network mutation privately through GitHub
private vulnerability reporting when the repository is published. Do not post sensitive network
configuration or full SQLite databases in public issues. There is no security email address yet.

## Trust boundaries

The service runs as LocalSystem. Its files and SQLite directory must be writable only by SYSTEM
and elevated administrators. The installer creates a protected data directory. The service checks
that live data paths are local and protected, and rejects reparse-point storage paths.
The live pipe allows local authenticated status queries; controller and administrator rights are
verified from the connecting Windows token. Only administrators may change enrollment or the
controller list. Authorized controllers may manage profiles within the already enrolled set.
Simulation uses a different per-user pipe and synthetic privileges for that user's simulated data.

Network changes use structured data and a fixed backend operation allowlist. IPC has no arbitrary
command execution endpoint. Size, time and profile limits protect service parsing. Snapshots are
durable before mutation. Rollback failure preserves the journal and suspends further changes.

Live network configuration may interrupt connectivity. NetSwitch cannot override more-specific
routes or VPN policy. Keep a VM console available for acceptance testing and review the logs.
