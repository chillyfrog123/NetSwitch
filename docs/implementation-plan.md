# NetSwitch implementation plan

Goal: deliver a buildable, GitHub-ready vertical slice with explicit live-network safety gates.
Architecture: shared Core contracts; independent Windows backend and WPF client; service owns
SQLite and mutation. Stack: .NET 10, WPF/WinForms tray, SQLite, xUnit, WiX.
Spec: [design.md](design.md).

Global constraints: Windows 10/11 x64, MIT, English/Polish, no host-network changes during development.
Shared API is defined in `src/NetSwitch.Core/Models.cs` before parallel implementation.

Execution status: the implementation, automated checks, self-contained publishes and validated
MSI build below are complete for the preview. Native mutation/installer lifecycle acceptance and
visual/DPI polish remain explicit release gates; see `verification.md` and `vm-acceptance.md`.

Review focus: partial mutation rollback; unenrolled adapters; forged/oversized IPC; independent
IPv4/IPv6/DNS failure; boot recovery and all-candidates-down behavior.

## 1. Domain and transactions
- [x] Add xUnit cases for enrollment/validation, rollback (including rollback failure), pending recovery,
  routing-only failover, preferred recovery, all down, latency ordering and adaptive cadence.
- [x] Observe failing cases; implement ProfileValidator, RouteSelector, ProfileCycler,
  AdaptiveMonitor and ProfileApplier using the shared contracts; run tests.

## 2. Windows networking
- [x] Add tests for generated typed operations, snapshot restoration and simulator isolation.
- [x] Implement WindowsNetworkBackend and SimulatedNetworkBackend using INetworkBackend;
  never execute mutation commands in development. Implement IConnectivityProbe with source binding.
- [x] Run backend tests and compile; document native verification limits.

## 3. IPC and dashboard
- [x] Test bounded JSON framing and requests. Implement named-pipe client/server with local-only
  ACLs, authenticated identity and separate controller/admin authorization.
- [x] Implement localized WPF dashboard and tray selection, profile editing/import, health and history;
  use a service client and display disconnected/simulation states clearly. Build.

## 4. Service and storage
- [x] Test SQLite persistence, pending journal and historical retention using temporary files.
- [x] Implement serialized profile commands, protected enrollment/controller configuration, boot
  recovery, adaptive per-family health monitoring, routing-only failover/failback and history.
- [x] Exercise a full simulated service/client session and restart persistence without host mutation.

## 5. Packaging and review
- [x] Add WiX x64 MSI (service, dashboard, shortcuts, protected data directory), CI/release workflow,
  MIT, contribution/security/localization guides and VM acceptance instructions.
- [x] Run Release solution build, all tests, self-contained publish and MSI build. Review safety
  boundaries, correct findings, record actual results and remaining VM acceptance work.
