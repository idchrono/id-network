# Knowledge base update log

Newest first.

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
