---
type: feature
status: completed
created: 2026-10-04
completed: 2026-10-04
---

# Desktop platform parity (macOS + Windows)

## Status: Completed (2026-10-04 — 1ac6da5)

## Summary

Bring `IdNet.Client.Mac` and `IdNet.Client.Windows` to behavioral parity with the Linux desktop client (`idnet-client-linux`, the reference): per-destination local-exit routing, system-DNS redirection into the local resolver (which feeds the IP→domain map that exit rules / local-exit observe), and — on macOS only in v1 — the exit-node role (forwarding + NAT of other members' traffic out this host's WAN). Windows keeps refusing the exit-node role by name (WFP callout driver, deferred to v2+); everything else works identically across all three platforms.

## Context

Capability matrix today (Linux = reference):

| Capability | Linux | macOS | Windows |
| --- | --- | --- | --- |
| Full tunnel | ✓ | ✓ | ✓ |
| Local exit node ("local", per-destination direct/tunnel routes) | ✓ ip-rules prio 98/100, table 200 | ✓ host routes (`route add -host`) | ✗ refused by name — "not implemented in v1 (Linux/macOS only for now)" |
| System-DNS redirect → local resolver | ✓ iptables `IDNETDNS` chain | ✓ managed pf rdr block (`PfDnsRedirect`, stub hosts = the macOS norm) | ✗ refused by name — "needs a WFP callout" |
| Exit-node role (NAT other members' traffic) | ✓ iptables MASQUERADE + ip_forward | ✗ refused by name — "no Darwin equivalent of iptables MASQUERADE" (pf can do it) | ✗ refused by name — deferred, needs WFP driver |

Code anchors:
- Platform seam `src/IdNet.Client.Core/Platform/IClientPlatform.cs`: capabilities are refused BY NAME (`…Unsupported` reason strings surfaced in the shared web UI / CLI), so flipping a capability to supported is platform code only — no Core/UI changes expected.
- The tunnel `Engine` already drives all of this platform-agnostically: local-exit mode switching + per-IP route churn via `LocalExitRouter`, and DNS redirect install/teardown gated on active exit-routing rules (`src/IdNet.Client.Core/Tunnel/Engine.cs:460`) with graceful degradation when a platform refuses.
- Windows netconfig is pure iphlpapi P/Invoke, no netsh: `WinNetConfig.SetupFullTunnel` resolves the physical egress via `GetBestRoute4`, then installs forward entries (`CreateIpForwardEntry2` / `DeleteIpForwardEntry2`) — including a default-via-tun entry plus server-escape and LAN-bypass routes. The same mechanism extends to per-/32 local-exit entries.
- macOS already has the managed-pf-block precedent: `PfDnsRedirect` installs/removes one block in `/etc/pf.conf` + `pfctl`. Exit NAT is a second, analogous block.

## Scope

In scope (v1):
1. **Windows — local exit node**: per-/32 direct/tunnel forward entries on the physical vs tunnel LUIDs; live-switchable global default-via-tun so TUN-default ↔ LOCAL-default flips work without reconnect; crash recovery via `cleanup-routing`.
2. **Windows — system-DNS redirect by adapter DNS override**: while exit routing is active, set the active interface's DNS server list to 127.0.0.1:<localPort> (iphlpapi, no netsh), snapshot + restore on teardown and after crashes via a state file. No kernel-mode code.
3. **macOS — exit-node role**: `SetupExitNodeNat` implemented as ip_forwarding=1 + a managed pf NAT block (`nat on <wan> from 100.64.0.0/10 to any -> (<wan>)`) so a Mac can advertise the gateway and egress other members' traffic; idempotent install, best-effort removal.

Out of scope:
- **Windows exit-node role** — stays refused by name (WFP callout driver = kernel-mode + signing). The refusal reason is reworded to say it's deferred to v2 rather than "no equivalent exists". No WFP work in this plan.
- macOS non-stub DNS hosts (custom resolver configurations) — keep refusing by name as today.
- Android, protocol/server changes, per-domain LAN-access routing (separate open plans).

## Acceptance Criteria

Windows:
- [ ] `platform.localExit` capability is true; "local" is selectable in the Connection picker and usable as a Routing default/rule gateway on Windows.
- [ ] TUN-default mode installs the same route shape Linux does (default via tun + server escape + LAN bypass); LOCAL-default mode leaves everything direct except per-/32 tunnel routes for mapped destinations — added/removed live as the observation map changes, no reconnect on a default switch.
- [ ] With exit-routing rules active, the interface owning the default route reports DNS = 127.0.0.1:<localPort>; with them cleared (or on teardown/crash via `cleanup-routing`) the previous server list is restored exactly.
- [ ] Per-domain exit routing observes real traffic end-to-end on Windows: a rule steers egress for its domains, unmapped traffic follows the default — same behavior as Linux.

macOS:
- [ ] `platform.exitNode` capability is true; `idnet-client-mac --exit-node` starts, advertises the gateway in the directory, and forwards + NATs overlay (`100.64.0.0/10`) traffic out its WAN via the managed pf block with ip_forwarding=1 set at runtime (persisted by the launchd service install).
- [ ] Teardown removes the pf block and clears forwarding state best-effort; re-setup is idempotent.
- [ ] A full-tunnel Linux member egresses through a macOS exit node end-to-end (egress IP check from inside its tunnel).

Shared:
- [ ] Build clean, full test suite green, plus new unit tests for the Windows route/DNS builders and the macOS pf NAT block builder.
- [ ] `knowledge-base/` updated per the commit skill; refusal reasons in UI stay accurate on all three platforms.

## Approach

Phase 1 — Windows consumer parity (local-exit + DNS override):
1. `WinNetConfig`: add the local-exit surface mirroring the Linux/macOS shape — state capture for a later live switch, `InstallGlobalTunnelDefault` / `RemoveGlobalTunnelDefault` extracted from `SetupFullTunnel` so the default-via-tun entry can be flipped at runtime, and `AddDirectRoute`/`AddTunnelRoute`/`Remove*` as per-/32 forward entries on the physical LUID (direct) vs tunnel LUID.
2. `WinPlatform`: `LocalExitUnsupported => null`, wire the methods through; `SetupDnsRedirect` → new component below. No Core changes expected — Engine + LocalExitRouter are platform-agnostic.
3. New `WinDnsOverride` component: pick the interface owning the default route, snapshot its current DNS server list, set 127.0.0.1:<port> via iphlpapi (`SetCurrentAddressEntries`, no netsh), persist the snapshot to a state file for crash recovery; teardown/`cleanup-routing` restores it. `escapeNonLocal` is a no-op on Windows (queries go straight to our port — there is no mDNSResponder indirection to escape).
4. Tests: route-builder unit tests in the style of `LinuxLocalExitCommandTests` / the MacNetConfig host-route builders; DNS snapshot/restore logic tested against faked iphlpapi results where feasible; a live-verification checklist for a real Windows box (egress IP A/B across a default switch, Settings-visible restore after kill).

Phase 2 — macOS exit-node role:
1. New `PfNat` component next to `PfDnsRedirect`: resolve the WAN interface from the default route at setup time; install one managed block in `/etc/pf.conf` with `nat on <wan> from 100.64.0.0/10 to any -> (<wan>)` plus pass rules for established overlay traffic; set `net.inet.ip.forwarding=1` at runtime and persist it via the launchd service install (`install-service-macos.sh`).
2. `MacPlatform`: `ExitNodeUnsupported => null`, `SetupExitNodeNat → PfNat.Install/Remove`. The Engine's existing AdvertiseGateway path, the CLI flag, and the UI capability flag then work unchanged.
3. Tests: pf block builder unit tests; live verification on a Mac (two-member egress check).

## Risks & Open Questions

- Windows adapter-DNS override is visible in Settings while active and touches user network config — mitigated by exact snapshot/restore + crash-recovery state file; multi-NIC hosts use the interface owning the default route (documented limitation if that changes mid-session).
- Per-/32 host-route churn at scale (thousands of observed domains) on Windows/macOS — same accepted trade-off as today's macOS implementation; measure during live verification.
- macOS exit NAT resolves the WAN iface once at setup; a network change mid-session leaves stale nat rules until re-setup (documented v1 limitation).
- Deferred: Windows exit-node role needs a WFP callout driver (kernel-mode + signing) — tracked as v2, refusal reason updated to say so.
