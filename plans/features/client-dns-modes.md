---
type: feature
status: draft
created: 2026-10-06
---

# Per-Client DNS Egress Modes (direct DoH default, hybrid over gateway-served DNS)

## Summary

Give every full-tunnel client a per-profile choice of where its foreign-name lookups go — **`direct-doh`** (the new default: the client's own local resolver forwards them over DoH straight out the machine's internet connection), **`tunnel-doh`** (same, but the DoH traffic rides inside the mesh and exits from the gateway), or **`gateway`** (today's behavior after plan gateway-doh-dns: :53 is steered into the TUN to a Dns-capable exit node). The client already runs a loopback resolver in every session (`Engine.EnsureLocalDns`) and already has the system-DNS redirection plumbing installed for observation mode — this feature makes that resolver the universal DNS front door, with `ForwardMode.Doh` (already built) as its foreign-name egress. No protocol or server changes: each client is self-contained in its choice, old builds keep today's gateway-steering path byte-for-byte, and the exit node's DoH service stays available for clients that pick it.

## Context

- **What exists after 0661aab (gateway-doh-dns).** Full-tunnel clients' :53 enters the TUN; `MeshNode.OnTunPacketAsync` steers UDP/53 at the selected gateway's overlay IP when it advertises the `Dns` capability (`src/IdNet.Core/Mesh/MeshNode.cs:384-392`). The exit node serves DNS there with DoH egress configured **on that host** — so every client using a given gateway shares its provider, and lookups are attributed to the VPS's IP at the provider.
- **The dormant-but-alive client machinery.** `DohClient` (RFC 8484; `Direct` route = SO_MARK escape out of the full tunnel, `Tunnel` route = through the mesh; hot-swappable URL/route; error-only stats + SSE `doh-error`) and `DnsServer.ForwardMode.Doh` (zone from live directory, foreign names → provider, SERVFAIL on failure) — both in Core, currently instantiated only by the exit role.
- **Precedent.** This exact feature shipped once before: archived plans dns-over-https (`5245094`, desktop profile `doh.enabled/url/route`) and android-dns-over-https (`c34e51f`, `TunDnsResponder` answering the phone's DNS on the tunnel fd with a pre-resolved provider host pinned as recursion guard). Both were superseded by server-controlled-dns (which removed `TunDnsResponder` in `1801df0`) and then gateway-doh-dns. The Core pieces survived; this plan re-lands them behind an explicit mode choice instead of replacing the mesh path wholesale.
- **The local resolver today.** `Engine.EnsureLocalDns` (`src/IdNet.Client.Core/Tunnel/Engine.cs:497`) builds a loopback `DnsServer` per session — zone-only by default, or a FORWARDING resolver (marked UDP upstreams escaping tunnel + redirect) only while exit-rule observation is wished. The platform redirection seam (`SetupDnsRedirect`: IDNETDNS iptables chain on Linux with stub-upstream escape rules for systemd-resolved/mDNSResponder) installs/removes around that state and is removed again on teardown / `cleanup-routing`.
- **The recursion hazard.** With system DNS redirected at the local resolver, a foreign-name forward over DoH must not need to resolve the provider's hostname through itself: `.NET`'s own name resolution for the DoH connection uses unmarked sockets that the redirect captures. The old Android plan solved this by pre-resolving the provider host before `Establish()` and pinning it; desktop needs the same guard at the `DohClient` seam (it currently self-resolves in its connect callback).
- **Absorbed follow-up.** gateway-doh-dns's Out list names "local observation resolver forwarding via `ForwardMode.Doh` instead of marked-UDP upstreams — closes the last plaintext DNS leg on desktop machines running exit-rule observation". With direct DoH as the default mode, that item lands inside this feature for free.

## Design decisions

1. **The local resolver is the universal front door; the mode decides foreign-name egress and whether system DNS is redirected at all.** `direct-doh` / `tunnel-doh`: the session's loopback resolver runs with `ForwardMode.Doh`, and the platform redirection installs unconditionally (every full-tunnel, non-exit-node session) — :53 never enters the TUN for this client, so the gateway steering rule simply doesn't fire for it. `gateway`: no local foreign-name handling; system DNS is left to flow into the tunnel exactly as today (steering does the rest). The redirection therefore installs when mode ∈ {direct-doh, tunnel-doh} OR observation is wished in gateway mode — the latter keeps today's marked-UDP-upstream forwarding path untouched.
2. **Recursion guard: pre-resolve + pin.** At connect time, BEFORE TUN/policy-routing/redirection exist, resolve the provider hostname with plain system DNS and pass the pinned endpoint(s) into `DohClient` (small new seam — its connect callback uses them instead of self-resolving; re-pinned on reconnect and URL hot-swap). Pre-resolution failure degrades THIS session to `gateway` mode with a loud log line, so name resolution keeps working through the mesh when both paths are available.
3. **Per-profile fields, wire format untouched.** `Profile` gains `DnsMode` (`"direct-doh"` | `"tunnel-doh"` | `"gateway"`, missing → `direct-doh`) and `DohProvider` (preset name or https URL, default Cloudflare — same preset table as the exit role's dns.json). This follows the old dns-over-https profile precedent and Android's per-connection settings pattern (`FullTunnel`, `PreferredExitNodeId`), letting different networks use different egress. No protocol/server changes: old builds ignore the fields (existing convention) and keep today's path; new builds with no explicit choice take direct DoH — a deliberate behavior change on upgrade, documented in Risks.
4. **Observation composes instead of duplicating.** When exit rules are active AND mode is direct/tunnel-doh, the single `ForwardMode.Doh` resolver also feeds `s.Domains` via its existing `onForwardedAnswer` hook — per-domain routing observes DoH answers; no second forwarding path exists. Marked-UDP-upstream observation survives only for gateway-mode sessions (unchanged).
5. **Exit-node role and split mode untouched.** An exit node never full-tunnels itself: zone-only resolver, no redirection of its own DNS (`!s.Params.ExitNode` guard already in `EnsureLocalDns`). Linux desktop has no split mode — every non-exit connection is full tunnel, so the matrix above covers all sessions.

## Scope

**In (v1 = Linux desktop):**

1. Profile: additive `DnsMode` + `DohProvider` fields with JSON tolerance both directions; provider preset table shared with the exit role's settings (extract from `GatewayDnsSettings`).
2. `DohClient`: pinned-endpoint seam for its connect callback (+ re-pin on URL change); self-resolution retained only as the no-redirect fallback used by the exit role today.
3. Engine: mode matrix in `EnsureLocalDns` per decision 1 (direct/tunnel → `ForwardMode.Doh` + unconditional redirection; gateway+observation → today's marked-UDP path; exit-node → zone-only); provider pre-resolution at connect with degrade-to-gateway on failure (decision 2).
4. Web UI: profile-editor DNS block (mode selector, provider presets/custom URL) and a status line reusing the existing `doh-error` SSE + resolver port display. Applied at connect time like other profile fields — no mid-session hot-swap in v1.
5. Tests per Acceptance Criteria; README/knowledge-base DNS sections updated to describe all three modes (the "DNS (exit-node served)" section gains a client-side counterpart).

**Out (follow-ups):** Android (`TunDnsResponder` revival from `1801df0^`, `AddDnsServer(127.0.0.1)` + protect seam — the design is documented in that archived plan) and macOS/Windows redirection seams via Desktop Platform Parity; client-side CLI overrides (`--dns-mode`, `--doh-url`); plain-UDP upstream fallback from the local resolver when the provider is down (consistent with gateway-doh's v1 decision: one path, visible error stats).

## Acceptance Criteria

- [ ] Linux full-tunnel client on a fresh profile (no explicit mode): foreign names resolve via DoH **from the machine's own IP** — tcpdump on its WAN link shows 443 to the provider and no :53 egress for those queries; `*.idnet` still resolves from the directory. *(manual)*
- [ ] `DnsMode: gateway`: behavior identical to pre-change — steering rule active, local resolver zone-only (or observation as today), tcpdump shows :53 riding the tunnel to a Dns-capable gateway.
- [ ] `DnsMode: tunnel-doh`: DoH traffic exits through the mesh — on the VPS, 443 from the gateway's IP to the provider; no :53 anywhere for that client. *(manual)*
- [ ] Recursion guard holds end-to-end: the provider hostname is never resolved through the local resolver (no loop in logs); killing system DNS at connect time degrades the session to `gateway` mode with a log line explaining why, and names still resolve via the mesh.
- [ ] Provider outage: foreign names SERVFAIL (visible in UI error stats), zone answers unaffected, recovery automatic when the provider responds again.
- [ ] Rules active + direct-doh: per-domain exit routing works off DoH-fed `s.Domains` — a matched domain's traffic leaves through its rule's gateway while DNS itself stays local; observation capture mode (zero rules) records names from DoH answers too.
- [ ] Teardown / `cleanup-routing`: redirection removed, no dangling iptables state, system DNS back to normal with the tunnel down.
- [ ] Old profiles.json without the new fields reads as direct-doh on a new build; an old client build against a new server is unaffected (wire format untouched — golden vectors unchanged). *(mixed-version check)*
- [ ] `dotnet build -c Release` + full test suite green.

## Approach

1. **Settings** — add the two fields to `Profile` (`src/IdNet.Client.Core/Storage/ProfileStore.cs`) with missing→default tolerance; extract the preset table (cloudflare/google/adguard URLs) out of `GatewayDnsSettings.Resolve` into a shared helper both roles use; thread mode+provider through `DesktopApp.Connect` → `ConnectParams`.
2. **Pinning seam** — extend `DohClient` to accept pre-resolved endpoint(s) for its connect callback (rebuild the pooled handler on re-pin, same as URL hot-swap); keep self-resolution when no pin is supplied so the exit role's plain-egress path stays byte-identical.
3. **Engine mode matrix** — in `EnsureLocalDns`, branch on the session's mode per decision 1; move provider pre-resolution to connect start (before TUN/routing install) and store the pinned endpoint(s) on the session, re-resolving on reconnect; degrade-to-gateway path logs loudly and flips the effective mode for that session only.
4. **UI** — profile-editor DNS block + status line as scoped above.
5. **Tests & docs** — unit-test the matrix (resolver build per mode × observation wished/not, redirection install/teardown conditions through the platform seam), pinning/recursion with a scripted handler, settings round-trip/tolerance; update README DNS section and knowledge base to describe all three modes side by side.

## Risks & Open Questions

- **Upgrade behavior change (decided):** existing profiles flip from gateway-served DNS to direct DoH on the next connect — lookups become attributed to each client's own IP at the provider, and the ISP sees TLS connections to a public DoH endpoint (no domains). Mitigation: one-click `gateway` mode in the UI; documented in README/KB. Accepted per plan request 2026-10-06.
- **Provider outage = SERVFAIL for foreign names** on that client until recovery — no plain-UDP fallback in v1 (same accepted trade as gateway-doh). Zone answers are unaffected either way.
- **Bootstrap window:** if system DNS is broken at connect time, pre-resolution fails and the session degrades to `gateway` mode — which needs a live Dns-capable gateway; with both down, foreign names fail until reconnect. Edge case; logged loudly.
- **Redirection becomes the default path** for desktop full-tunnel sessions (it was observation-only before): the stub-upstream escape rules in `SetupDnsRedirect` (systemd-resolved / mDNSResponder at 127.0.0.53) must keep working under normal operation, not just capture mode — regression risk on resolved-based distros; covered by manual verification on a systemd-resolved machine.
- **Coordinate when they land:** Desktop Platform Parity (the macOS/Windows redirection seams this feature's follow-ups will reuse) and Local Exit Node LOCAL-default semantics for `DnsMode: gateway` sessions only (direct/tunnel modes never put :53 in the TUN, so they are orthogonal).
