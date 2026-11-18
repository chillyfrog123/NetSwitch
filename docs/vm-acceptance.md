# Disposable Windows VM acceptance

These checks are intentionally not automated against the developer machine. Use Windows 10 x64
and Windows 11 x64 VMs with console access, two virtual NICs, a checkpoint, and separate IPv4/IPv6
connectivity. Windows 10 support depends on the operating system's own servicing/support status.

1. Install the MSI as administrator. Verify automatic service startup, uninstall/reinstall and
   service/file/data ACLs. Default install must stay in simulation until explicitly enabled.
2. Verify a standard local user can read status but cannot edit profiles or enrollment. Authorize
   that user's SID from an elevated client and check profile access, then revoke it. Remote pipe
   access and a fake pipe server must fail. Oversized/malformed input must not crash the service.
3. Enable live mode using the documented service setting. Enroll only NIC A. Attempt a profile
   containing NIC B: assert no NIC changes. Enroll B deliberately and record a full baseline.
4. Apply DHCP then static IPv4 and IPv6 profiles, gateway and DNS changes, local-only profile,
   scoped IPv6 addresses, missing adapter and duplicate/invalid input. Compare OS readback.
5. Drop upstream A while keeping its LAN alive. After failure confirmation B becomes preferred,
   with exactly the same B IP/DNS as before. Verify A remains enabled for LAN. Recover A and check
   confirmed failback. Repeat IPv4-only, IPv6-only and DNS-only failures separately.
6. Block both upstreams: route preference must return to manually preferred A, without churn.
   Verify lowest-latency healthy backup among three or more enrolled candidates.
7. Force an apply error halfway through; compare addresses, DHCP/SLAAC, DNS source, interface
   metrics, active/persistent defaults and custom more-specific routes with baseline. Cancel a
   request and terminate the service during mutation; restart and verify journal recovery.
8. Force rollback failure. Journal must remain and all later mutations must be blocked. Restore
   the missing NIC/correct the underlying fault and restart; journal recovery must succeed.
9. Restart Windows. Last selected profile must restore after recovery; no unrelated NIC changes.
   Disconnect all NICs, sleep/wake, rename a NIC, test a VPN and counter resets during monitoring.
10. Check tray favorites/all-profile controls, DPI scaling, English/Polish/fallback culture,
    screen-reader labels, monitoring history retention and operation when the service is absent.

Record OS build, adapter/driver versions, test outcome and snapshots with private fields removed.
Production readiness requires this matrix, installer lifecycle testing and an independent security
review; a successful compiler or simulator run does not establish native correctness.
