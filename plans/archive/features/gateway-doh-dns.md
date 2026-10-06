---
type: feature
status: completed
created: 2026-10-05
---

# Gateway DNS via DoH (encrypted mesh DNS egress)

## Status: Completed (2026-10-06 — 0661aab; full suite 633/633 green. Manual VPS tcpdump / Android device / mixed-version checks remain as deployment-time verification.)

## Summary

Make the exit node serve DNS on its overlay IP and forward foreign names over **DNS-over-HTTPS**, so that full-tunnel clients' name resolution is encrypted end-to-end (Noise inside the mesh, TLS to the provider) instead of leaving every gateway as plaintext UDP :53. Clients need no platform plumbing at all: a single core routing rule rewrites dport-53 packets toward the selected gateway's overlay IP — which makes the already-delivered `DnsPolicy` endpoint (`<gw overlay IP>:53`) real for the first time, and fixes `*.idnet` resolution on plain full-tunnel Android as a side effect. The dormant DoH machinery in core (`DohClient`, `ForwardMode.Doh`) is wired up as-is; no new DNS code beyond one capability bit and the steering rule.

## Context

- **What exists today.**
  - Full-tunnel clients send their system resolvers' :53 packets into the TUN; `MeshNode.OnTunPacketAsync` (`src/IdNet.Core/Mesh/MeshNode.cs:370`) routes them via `PickExitPeer(ip)` and the gateway NAT-forwards them out its physical NIC — **plaintext UDP from the VPS to whatever resolver the client configured** (ISP/carrier). Inside the mesh everything is AEAD-encrypted; only this last leg is not.
  - The server already delivers a DNS endpoint per client: `Registered.Dns` and `DnsPolicy { DnsEndpoint }`, computed as `<selected gateway overlay IP>:53` (`src/IdNet.Core/Coordination/CoordinationServer.cs:344, 447-456`). **Nothing listens there** — the Android client logs it as "informational only" because pointing `AddDnsServer` at it failed once a specific gateway was chosen (`src/IdNet.Droid/IdNetVpnService.cs:141-143`).
  - The exit node is now a **client role** (`idnet-client-linux --exit-node`, since `f1a6e45` dropped the server's built-in one): it advertises itself as gateway, gets a TUN with its overlay IP, and runs MASQUERADE NAT for the overlay space (`src/IdNet.Core/Net/ExitNode.cs`). It never full-tunnels itself (`Engine.cs:331-332`) — so a resolver bound to its overlay IP has clean direct egress.
  - The DoH stack is **built and tested but dormant**: `DohClient` (RFC 8484, Direct/Tunnel routes via SO_MARK + Android protect seam, hot-swappable URL/route, error-only stats — `src/IdNet.Core/Dns/DohClient.cs`) and `DnsServer.ForwardMode.Doh` (`src/IdNet.Core/Dns/DnsServer.cs`, foreign names → provider, SERVFAIL on failure). No product code instantiates either; tests exist (`tests/IdNet.Tests/DohClientTests.cs`, `DnsDohForwardTests.cs`).
  - Desktop runs a local resolver at loopback (zone-only by default; forwarding to captured system upstreams only while exit-rule observation is wished — `Engine.EnsureLocalDns`, `src/IdNet.Client.Core/Tunnel/Engine.cs:458-468`). Android has no local resolver.
  - Dead plumbing from the pre-server-controlled-dns era, zero callers in src or tests: `MeshNode.ForwardDnsViaTunnelAsync` + `_pendingDnsQueries` (`MeshNode.cs:1030, 174-178`) and its reply matcher `TryCompleteDnsReply` (only invoked from `OnData`, `MeshNode.cs:732`).

## Design decisions

1. **The gateway serves DNS; the client steers :53 to it.** The exit node binds a `DnsServer` on `<overlay IP>:53` — answering `*.idnet` from its own live directory view (`MeshDeviceDirectory(GetPeers(), networkId)`, same as every other member's local resolver) and forwarding foreign names via DoH over its physical NIC. No deep-packet-interception of forwarded traffic, no per-member state on the gateway: it is just another mesh service reachable by overlay IP.
2. **Steering lives in core, not platforms.** In `OnTunPacketAsync`, a full-tunnel packet with dport 53 (UDP) has its destination rewritten to the selected gateway's overlay IP and is sent directly to that peer — bypassing per-domain candidate walk for DNS (`PickExitPeer(destinationIp: null)` semantics = "what unmapped traffic leaves through", `MeshNode.cs:451, 505`). Source address/port are preserved so replies match the client's resolver socket. **No port rewriting** (a reply must return to :53), hence the gateway binds exactly 53 and `DnsEndpoint.Port` stays 53 as today.
   - Desktop full-tunnel: system DNS → TUN → rewritten → gateway DoH. No resolv.conf surgery, no new platform code — the existing IDNETDNS/pf/adapter-override redirections are untouched (they only install in observation mode and intercept before the TUN).
   - Android: identical path through `VpnService`'s blocking tunnel; **no `AddDnsServer`, no VPN re-establish on gateway switch** (the steering target moves live with the pick — this is exactly why the old `AddDnsServer(overlayIp)` approach failed and was removed).
   - Split mode: :53 never enters the TUN → unchanged by design.
3. **A capability bit makes it version-safe.** `Register` gains an optional `bool Dns` (advertised when this node serves mesh DNS), copied into `PeerEntry.Dns` for directory broadcasts, stored on `MeshNode.Peer`. The steering rule fires only when the picked gateway advertises it; otherwise packets take today's NAT-forward path byte-for-byte. Old client + new server/gateway: field ignored (existing convention). New client + old gateway: no capability → legacy plaintext egress until that node is upgraded — graceful, per-gateway rollout.
4. **DoH resolver on by default in the exit role** (`--no-dns` to opt out), provider URL configurable with presets (Cloudflare / Google / AdGuard) and a custom endpoint; plain-UDP upstream fallback deliberately NOT included in v1 (one path, visible error stats — see Risks). Bind failure (port 53 needs root/CAP_NET_BIND_SERVICE — the exit role already runs elevated for NAT) → log loudly, register with `Dns=false`, clients fall back automatically.
5. **`DohClient`/`ForwardMode.Doh` are reused as-is** on the gateway: plain egress socket (no mark needed — the node is not full-tunneling itself), provider hostname resolved by its own system DNS (clean bootstrap, no loop). The dead tunnel-forward plumbing (`ForwardDnsViaTunnelAsync`, `_pendingDnsQueries`, `TryCompleteDnsReply`) is removed in this change.
6. **`Registered.Dns`/`DnsPolicy` stay as delivered** — they become accurate documentation of where :53 actually goes (the server already tracks per-client selection via `SelectGateway`). No new server logic beyond propagating the capability bit; client steering derives its target locally from the directory so it stays fresh through auto-pick and live gateway switches without a push round-trip.

## Scope

**In:**

1. Protocol: optional `Dns` bool on `Register` + `PeerEntry`; tolerance both directions (old/new).
2. Server: copy the flag into member state / directory broadcasts; no other behavior change.
3. Exit-node role (`IdNet.Client.Core`, Linux v1): start/stop a gateway DNS listener with the session — bind `<overlay IP>:53`, `ForwardMode.Doh` + configured provider, zone from own directory view; advertise capability in registration only while it is actually listening (re-advertise on hot re-apply); graceful degradation per decision 4.
4. Gateway DoH config: data-dir file (`dns.json`: enabled / dohUrl preset-or-custom) + CLI overrides (`--doh-url`, `--no-dns`), same store conventions as routing.json; surfaced in the client web UI status (endpoint, provider, DohStats errors).
5. Core steering rule in `OnTunPacketAsync` per decision 2 (+ stats counter for steered DNS packets).
6. Removal of dead tunnel-forward plumbing (decision 5) and correction of now-stale "informational only" comments (`IdNetVpnService.cs:141-143`, `Engine.cs:326`).
7. Tests + manual verification per Acceptance Criteria; knowledge-base/README DNS sections updated to describe the new egress path.

**Out (follow-ups):** TCP dport 53 steering and EDNS-large-response handling beyond what plain UDP already carries today; local observation resolver forwarding via `ForwardMode.Doh` (Tunnel route) instead of marked-UDP upstreams — closes the last plaintext DNS leg on desktop machines running exit-rule observation, small change in `EnsureLocalDns`; per-network multi-listener for a gateway joined to several networks; plain-UDP fallback from the gateway when the DoH provider is down.

## Acceptance Criteria

- [ ] Full-tunnel Linux client: public names resolve through the selected gateway's DoH resolver — tcpdump on the VPS shows **no** :53 egress, only 443 to the configured provider; `*.idnet` resolves from any full-tunnel member.
- [ ] Android plain full tunnel (no observation plumbing): both a public name and `<peer>.<network>.idnet` resolve — the latter is broken today because the phone's carrier DNS cannot know `.idnet`. *(manual device test, same bar as prior Droid DNS work)*
- [ ] Switching exit node on the Connection page moves DNS egress to the new gateway live (no reconnect); per-gateway byte counters show the DNS traffic.
- [ ] Old/legacy gateway without the capability: client falls back to today's NAT-forwarded :53 path — no SERVFAIL storm, behavior identical to pre-change for that gateway. *(mixed-version test with an old build)*
- [ ] `--no-dns` / bind failure on a gateway: it registers without the capability; clients using it keep working via legacy egress; log line explains why DNS is not served.
- [ ] Provider outage: foreign names SERVFAIL (visible in DohStats + UI), zone answers unaffected, recovery automatic when the provider responds again.
- [ ] `dotnet build -c Release` + full test suite green.

## Approach

1. **Protocol & server** — add `Dns` to `Register`/`PeerEntry` (optional bool, JSON-ignore-null like `Subnet`), thread through member state and directory snapshots; round-trip + old/new tolerance tests in the existing protocol test files.
2. **Gateway resolver** — new small component in `IdNet.Client.Core` (e.g. `Tunnel/GatewayDns.cs`) owning one `DnsServer(directory, port: 53, bind: overlayIp, ForwardMode.Doh, doh: DohClient(url))`; Engine starts it after registration when the session is an exit node and config allows, stops on teardown; capability flag fed into `MeshNode.Options` → `Register`. Bind failure path per decision 4. Reuse `DnsServer.Counters` + `DohStats` for the UI status block (extend the existing stats frame).
3. **Steering rule** — in `OnTunPacketAsync`, before the exit-peer branch: if `_opt.FullTunnel && IpV4.DstPort(span) == 53` and the unmapped pick (`PickExitPeer(null)`) is a gateway with the capability → rebuild the packet's destination to its overlay IP (reuse `IpPacket.cs` helpers), send to that peer, count it. Everything else untouched; unit-test the matrix (port, mode, capability present/absent, reply path unharmed).
4. **Cleanup & docs** — remove dead plumbing + stale comments; update knowledge base (`dns-redirect.md`, exit-node/routing pages) and README DNS section: "full-tunnel clients resolve via the selected gateway's DoH resolver (provider configured on that node); split mode unchanged".

## Risks & Open Questions

- **Provider outage = SERVFAIL for foreign names** until recovery or provider/gateway switch — no plain-UDP fallback in v1. Acceptable? (Mitigation: error stats are surfaced; switching the default gateway is one click.)
- **Privacy trade-off to document:** queries reach the DoH provider attributed to the VPS's IP, not the client's — better than today (ISP sees cleartext domains from the VPS) but the chosen provider still sees all names. Custom/self-hosted URL supported for those who care.
- **Interaction with Local Exit Node** (`archive/features/local-exit-node.md`): in LOCAL-default mode no global TUN route exists, so :53 never reaches `OnTunPacketAsync` — steering is a no-op there (DNS exits locally). In TUN-default mode DNS follows the unmapped pick even when some domains are local-mapped. Verify both during implementation; coordinate with `rules-override-gateway-pick.md`.
- **Port 53 on non-root exit nodes** → refused by name with an actionable message, same pattern as other platform refusals (`ExitNodeUnsupported`).
- **Single-network assumption:** one listener per process serving the joined network's zone — a machine running several profiles in different networks serves DNS for its active session only (documented limitation; multi-listener is a follow-up).
