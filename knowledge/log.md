# Knowledge base update log

Newest first.

## 2026-10-05 (named rule groups)

- **Updated** [client/routing-settings](/knowledge/client/routing-settings.md) — `ExitNodes.Groups` ([{Name,Gateway}]) + optional per-rule `"Group"` membership ref; group validation rules (name non-empty ≤ 64 chars, unique case-insensitively, gateway non-empty, refs must resolve); new tri-state merge semantics (`MergeExitBlock`: absent slot = keep stored, present replaces/clears, validated on the MERGED result under one lock) — commit `6b9340a`.
- **Updated** [client/exit-node-domain-routing](/knowledge/client/exit-node-domain-routing.md) — groups are organizational only (the policy fingerprint ignores names; flat file order stays the single priority truth); UI group header rows in canonical layout ([G1][G2]…[ungrouped last]), new-group modal, delete demotes members instead of cascade-deleting, capture add-selected can target a group; PUT body is per-key tri-state parsed as a raw JSON tree because .NET 10 POCO binding collapses "key absent" with explicit null.
- **Updated** [client/domain-capture-mode](/knowledge/client/domain-capture-mode.md) — web UI "Add rules for selected" targets either one of the exit-node rule groups or a raw gateway (group-targeted adds carry the membership ref).

## 2026-10-05 (domain capture mode)

- **Created** [client/domain-capture-mode](/knowledge/client/domain-capture-mode.md) — observe-only DNS with zero exit rules: `ExitRoutingPolicy.WantsObservation` wish decoupled from rule count, per-session capped-LRU capture registry in `IpDomainMap`, debounced mirror to `captured-domains.json` (fresh round each connect), bulk `AddExitRules` + CLI `exit-rules observe on|off | add-from-capture <nodeId> [--all|--domain a,b]`, web-UI capture panel over `GET /api/domains`. Expresses no routing opinion while capturing — pick path byte-identical to today's zero-rule state (commit `f26f671`).
- **Updated** [client/exit-node-domain-routing](/knowledge/client/exit-node-domain-routing.md) — observation now follows the policy WISH (`≥1 rule OR observe-flag` under master ON), not just rule presence; panel shows a captured-domains counter; CLI/UI interface sections gained the capture-mode surface.
- **Updated** [client/routing-settings](/knowledge/client/routing-settings.md) — new top-level `ObserveDns` key (missing = off, omitted when off so legacy files keep their shape); bulk `AddExitRules` validate-all-first + idempotent skip-by-pattern semantics documented.
- **Updated** [core/dns-redirect](/knowledge/core/dns-redirect.md) — install condition reworded: while the policy WISHES observation (rules present OR observe-only capture mode), not merely "while rules are active".

## 2026-10-04 (local exit node: active-gateway reporting fix)

- **Updated** [client/local-exit-node](/knowledge/client/local-exit-node.md) — picking "this device (own internet)" on the Connection page used to look like a no-op: `/api/state.activeGateway` was read from `MeshNode.PickExitPeer`, which treats `"local"` as a non-gateway and falls through to an arbitrary mesh node, so the SSE frame right after the pick reverted the UI's selection. Now `Engine.ActiveGatewayNodeId` reports the sentinel while `LocalExitRouter.IsLocalDefault` is true (kernel ground truth — unsupported platforms / failed switches still report the real gateway) and a fresh state frame follows each async apply (`SelectGateway` + policy hot-reload).

## 2026-10-04 (desktop platform parity)

- **Created** [core/win-dns-override](/knowledge/core/win-dns-override.md) — Windows form of system-DNS redirection: the default-route adapter's DNS server list pointed at this host via one iphlpapi `SetCurrentAddressEntries` call; exact snapshot/restore + state-file crash recovery, stale-marker detection, port-53-only constraint (an interface DNS list has no per-server ports — while live, the local resolver binds loopback:53). No kernel mode, no netsh.
- **Created** [core/pf-nat](/knowledge/core/pf-nat.md) — macOS form of the exit-node role: marker block in /etc/pf.conf (NAT overlay space out the WAN + stateful pass), coexisting with the DNS-redirect markers; `route -n get default` resolves the WAN; runtime sysctl here, reboot persistence via install-service-macos.sh --exit-node.
- **Updated** [client/local-exit-node](/knowledge/client/local-exit-node.md) — Windows now supported (per-/32 forward entries on Wintun vs physical LUIDs via IP Helper; egress captured post-install where the escape row makes lookups answer with the real path); all three desktop platforms at parity.
- **Updated** [client/exit-node-domain-routing](/knowledge/client/exit-node-domain-routing.md) — DNS redirection now on ALL THREE desktop platforms (Windows adapter override + macOS pf block, both previously refused by name); upstream capture is cross-platform (`SystemNameservers.Capture`: resolv.conf on Linux+macOS, registry adapter list on Windows).
- **Fixed** a pre-existing gap found while wiring the parity: `MacPlatform.CleanupRouting` never removed the /etc/pf.conf DNS-redirect block (its doc claimed crash recovery did) — both pf blocks are now stripped by cleanup-routing.

## 2026-10-04 (server built-in exit node removed)

- **Removed** the server's embedded exit-node mode (`idnet-server --exit-node` / `IDNET_EXIT_NODE` / `--gateway-key`): the auto-created "exit-node" client in the default network, its TUN + NAT setup, and the web UI's overlay-IP bind are gone — internet exit is a CLIENT duty only (a member running `idnet-client-linux --exit-node`). The server now binds 127.0.0.1 exclusively (`WebOptions.Host` dropped; loopback-only Kestrel listen).
- **Updated** legacy KB + README to match: [knowledge-base/server.md](../knowledge-base/server.md) (no embedded-gateway PSK section), [deploy-run.md](../knowledge-base/deploy-run.md), [node-agent.md](../knowledge-base/node-agent.md) (exit node = client role; relay note kept for FM4 context), [android-client.md](../knowledge-base/android-client.md), [security-and-limitations.md](../knowledge-base/security-and-limitations.md); `scripts/deploy-server.sh` + `install-service-linux.sh` server role no longer accept/pass `--exit-node` (desktop role keeps it; the installer now rejects it for `server`).
- **Kept**: `IdNet.Core.Net.ExitNode.SetupNat()`/`OverlaySpace` (client exit role + DNS loop avoidance), `ClientStore.EnsureClient` (generic existing-keypair registration, still test-used — doc reworded off the removed feature).

## 2026-10-03 (local exit node)

- **Created** [client/local-exit-node](/knowledge/client/local-exit-node.md) — "local" as a first-class exit choice: `Gateway.Local` sentinel, TUN-default vs LOCAL-default session modes, per-destination ip-rule/host-route carving driven by the observation map's Changed events (LocalExitRouter), live mode switches without reconnect, state-file crash recovery via cleanup-routing; Windows v1 refuses by name.
- **Updated** [client/exit-node-domain-routing](/knowledge/client/exit-node-domain-routing.md) — cross-reference to the local exit node feature (its FirstRuleMatch is the per-destination intent decision).

## 2026-10-03

- **Created** [core/pf-dns-redirect](/knowledge/core/pf-dns-redirect.md) — macOS form of system-DNS redirection: one pf rdr rule in a managed /etc/pf.conf block, loop avoidance by sender (dedicated 127.0.0.2 forward source; Darwin has no SO_MARK), stub-resolver hosts only.
- **Updated** [client/exit-node-domain-routing](/knowledge/client/exit-node-domain-routing.md) — DNS redirection now Linux + macOS (Windows/non-stub Macs refuse by name); `DnsServer.UpstreamSource` dedicated forward source for the pf exclusion.
- **Updated** [core/dns-redirect](/knowledge/core/dns-redirect.md) — non-loopback escape rule for stub upstreams (systemd-resolved's own udp/53 must reach real DNS, or it loops into the local resolver and every forward SERVFAILS).
- **Updated** [client/exit-node-domain-routing](/knowledge/client/exit-node-domain-routing.md) — concurrent query handling + per-forward sockets in DnsServer (no more starved zone answers / stolen responses); verified live: forwarded 48, failed 0.

## 2026-10-02

- **Updated** [client/exit-node-domain-routing](/knowledge/client/exit-node-domain-routing.md) — live DNS-observation panel (green/amber/gray + counters + recent observations ring via `StatsSnapshot.Dns`).
- **Updated** [client/exit-node-domain-routing](/knowledge/client/exit-node-domain-routing.md) — master switch (`ExitRulesEnabled`, off = stored but ignored), read-only default mirroring the Connection-page pick, gateway `<select>` with device names.
- **Updated** [client/routing-settings](/knowledge/client/routing-settings.md) — new top-level `ExitRulesEnabled` key (missing = on).
- **Created** [client/exit-node-domain-routing](/knowledge/client/exit-node-domain-routing.md) — per-domain exit rules + default, hot-reloaded; DNS observation opt-in while ≥1 rule exists (commit `4f3e0b5`).
- **Created** [client/routing-settings](/knowledge/client/routing-settings.md) — routing.json store: subnets + ExitNodes block, watcher reload, validation, atomic writes.
- **Created** [core/dns-redirect](/knowledge/core/dns-redirect.md) — IDNETDNS nat chain incl. the new mark-exclusion rule for idnet's own sockets (commit `4f3e0b5`).
