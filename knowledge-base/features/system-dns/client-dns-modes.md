---
type: Domain
title: 'Client DNS egress (fixed: forwarding through this device''s resolver)'
description: 'DNS egress is fixed: every non-exit session runs `dns-forwarding` whose chain is the `system` alias alone — foreign names are forwarded through this machine''s own detected DNS servers, detected and configured at connect, and the platform''s system-DNS redirection is armed for the session. Stored `DnsMode`/`DnsProviders` values are ignored and dropped on the next save; `system` is an engine-internal state only — the exit-node role''s force and the degrade target. The zone-only resolver is always up; DNS observation counts only a resolved name behind a proven redirect. The resolver''s drain, the redirect bring-up and the forwarder''s walk are hardened against thread-pool starvation — a dedicated receive and DNS-gate thread, a total per-query deadline, proof hysteresis (a miss is not a verdict) — and the resolver''s dispose is bounded (one wake-up datagram to the server''s own bound endpoint plus a bounded join of the receive thread): dispose can never hang.'
tags: [client, dns, doh, linux, macos, windows, android, openwrt]
status: stable
generated: { by: agent/qwen4-35b-a3b, at: 2027-01-02T10:15:00+05:00 }
---

# Purpose

Every full-tunnel session (Linux, macOS, Windows, Android, OpenWrt) runs a resolver that answers `*.idnet` from the mesh
directory. What happens to every OTHER name is **FIXED**: the session forwards foreign names out **this
machine's own connection through this device's detected DNS servers** — the `system` chain alias alone, expanded at
connect (the alias mechanism) — and the platform's system-DNS redirection (Linux
[IDNETDNS nat chain](dns-redirect.md), macOS [active-service DNS override](pf-dns-redirect.md), Windows
[adapter-DNS override](win-dns-override.md), OpenWrt the [dnsmasq upstream chain](../../clients/openwrt-client.md#dns-chain-openwrtdns--openwrtsystemdns)) is **always armed** for a forwarding session, so the machine's own
lookups reach that resolver. There is nothing to configure and nothing to pick: the persisted settings carry no DNS
egress mode or chain.

The engine knows two states — the table below is the mode matrix, and only the first is the one a session
connects with:

| engine state | local resolver | system DNS | foreign-name egress | provider sees |
|---|---|---|---|---|
| `dns-forwarding` — **the fixed state**: every non-exit session connects with it | `ForwardMode.Doh` over the **DnsForwarder** — the chain is the `system` alias ALONE, expanded at connect into the detected plain servers (each carrying its own port — the OpenWrt expansion reads the operator's dnsmasq upstreams, https-dns-proxy's `127.0.0.1#5053` included), **no plaintext fallback** | redirected (always armed) | out this machine's own connection — plain UDP/TCP to the detected servers, first entry that answers wins, the whole walk inside one total per-query deadline | this machine's IP (at the detected servers) |
| `system` — an **engine-internal state only**: the exit-node role's force and the degrade target, never a choice | zone-only, and nothing points at it (observation forced off) | untouched — byte-identical to disconnected | the OS resolvers' own plain :53, as ordinary traffic: through the exit node (NATed out) in TUN-default, direct in LOCAL-default, a LAN resolver stays on the LAN through the bypass | the OS resolver (whoever it is) — idnet observes nothing |

An exit-node session never full-tunnels itself: the engine forces its effective mode to `system` (Engine.cs — a
process fact), so zone-only resolver, no redirection, no provider pre-resolution or pin at connect, no
re-pin loop (`DnsStatus.DnsMode` reports it as such). No protocol or server changes — DNS egress is purely
client-side machine state. Android carries the same fixed shape in its `routing.json` settings
([Android client](../../clients/android-client.md#dns-fixed-egress)), answered by the in-tunnel
[TunDnsResponder](#android-the-fixed-egress-through-tundnsresponder).

**There is no user-facing DNS choice.** The SPA has no DNS page, mode selector or forwarder chain editor;
`routing.json` carries no `DnsMode`/`DnsProviders` keys (a load that still finds the keys ignores the values, applies
the fixed behaviour and logs one `AppLog.Warn` naming the drop — a stored custom chain is lost permanently, the log is
the record; the next save writes the keys away, the one-shot shape self-heal); `GET/PUT /api/routing` carries no DNS
slots (a PUT naming `dnsMode`/`dnsProviders` is ignored without error). `RoutingSettings.DnsMode`/`DnsProviders` are
fixed read-only projections (`ClientDnsMode.DnsForwarding` / `["system"]`) — the connect params and the diagnostics
read "what is configured" and there is exactly one answer. The forwarder engine (`DnsForwarder`, the preset table, the
entry grammar) stays in `IdNet.Core` — it serves the system chain, and the grammar's preset/URL/plain-entry machinery
is kept by the implementation default with no UI door pointing at it.

**Unsupported modes.** `tunnel-doh` (DoH through the tunnel) and `gateway` (system DNS steered to a Dns-capable exit
node) are not supported, and neither is their machinery — there is no exit-node DoH serving stack, directory DNS
capability bit, `DnsPolicy` push or :53 steering rule ([wire protocol](../../core/wire-protocol.md)). A stored
unrecognised name reads as the fixed default (the tolerant parse) and is rewritten on the next save; the strict API
rejects it ([settings](#settings--api)).

**Stored legacy names.** The mode is `dns-forwarding` and the list is `dnsProviders`; `direct-doh` and `dohProviders`
have no readers, and a `routing.json` still carrying them falls under the general rule for unrecognised persisted
shapes: the unknown mode reads as the default, the unknown list key as never-set, and the next save drops both. The
strict API refuses the `dohProvider`/`dohProviders` keys **by name** so older callers learn the names are not
supported.

**The `system` alias IS the chain.** The literal `system` is one more chain entry: not an address but *the DNS servers this machine's OS uses
right now*, expanded **at connect** so it keeps the apply-at-next-connect semantics (every connect re-detects; a live
session never re-follows). That alias is the whole chain: the fixed chain is
`["system"]`, and the engine expands it into the detected plain servers before the connect's provider setup (a
once-per-connect lazy snapshot), each entry carrying the port it was detected at. Detection never fabricates an
entry: the parsers are the filter — the WAN parsers ride `DnsForwarderGrammar` (loopback stubs, a systemd-resolved/ICS
`127.x`, `0.0.0.0` and IPv6 never survive them), and the OpenWrt operator-upstream parser keeps loopback entries
carrying a NON-default port (https-dns-proxy's `127.0.0.1#5053`/`#5054` — the resolvers this router was configured to
trust) while dropping the dnsmasq stub (:53) and the resolver's own bind; the grammar's loopback rejection stays
exactly where hand-written entries are validated. Zero-survivors is at most absent, and that case degrades the
session to `system` (below). There is no read-only `systemDns` GET key — detection lives at the engine edge only.

# Settings & API

- **DNS egress is not a persisted setting** — `routing.json` carries no `DnsMode`/`DnsProviders`
  keys. `RoutingSettings` answers them as fixed projections (`DnsMode => ClientDnsMode.DnsForwarding`,
  `DnsProviders => ["system"]`) for the connect params and the diagnostics; a load that still FINDS the stored keys
  ignores the values (a stored `"system"` or a custom chain both read as the fixed behaviour) and logs ONE
  `AppLog.Warn` — `routing.json: the retired DNS egress keys (DnsMode/DnsProviders) were ignored — DNS forwarding
  through this device's resolver is now fixed; the next save drops the keys from the file` — while the save passes
  nulls so the keys never come back (the one-shot shape self-heal, next to the other stored legacy keys
  ([store](../exit-routing/routing-settings.md))). `profiles.json` carries no DNS keys either: any `DnsMode`/
  `DohProvider` key found there is ignored on load and dropped on the next save.
- **Forwarder machinery in Core** — `DohProviders` (the preset table cloudflare/google/adguard +
  `DefaultProviders`), `DnsForwarderGrammar` (preset | `system` alias | https URL | private http URL |
  `IPv4[:port]`; `Error(entry)` is the single rejection wording) and the `DnsForwarder` pipeline all stay — the
  fixed chain's `system` alias parses through the same grammar and expands through the same connect path. The SPA
  does not accept a forwarder entry.
- **Wire names** — `ClientDnsModes.DnsForwarding` (`"dns-forwarding"`) / `System` (`"system"`);
  `ClientDnsModes.Default` is `DnsForwarding` (the constant only feeds the tolerant parses that read a
  never-set or unrecognised stored name); `TryParse` (strict) / `ParseOrDefault` (tolerant) / `ToWire()` stay for the
  engine's internal reads and the stats frame.
- **API** — `GET /api/routing` emits no DNS slots (`dnsMode`/`dnsProviders`/`systemDns` are absent — there is no
  stored choice to mirror and no UI display for the detected servers). `PUT /api/routing`
  **ignores `dnsMode`/`dnsProviders` without error** (an older UI or script sending them changes nothing; the fixed
  behaviour needs no input). The singular/plural DoH keys answer **by name** with an error
  (`dohProvider is retired — send dnsProviders instead …`, likewise `dohProviders`) — a deliberate deviation from
  ignore-unknown-keys so older clients learn the names are not supported. Profiles never carry them: `PUT /api/profiles/{id}`
  accepts only `name` (any other key is a 400) and there is no create route.
- **Engine input** — `ConnectParams.DnsMode` / `DohProviders` (`IReadOnlyList<string>?` — the engine-internal slot
  kept its name). `DesktopApp.RequestConnect` passes `Routing.DnsMode`/`Routing.DnsProviders` — the fixed
  projections — so EVERY non-exit connect asks for `dns-forwarding` with the system-only chain; the slot's
  `System` default stays for callers that never choose (none do for DNS).
- **Applied at connect time** — detection + redirection happen at every connect; there is no setting to save and
  nothing to reconnect for. A live session never re-follows a network change (the next connect re-detects).

# Lifecycle

1. **Pre-resolve every DoH entry at connect** (`Engine.ConnectCore`, before the TUN exists; only in
   `dns-forwarding` — which is every non-exit session): the list is parsed entry-by-entry with
   `DnsForwarderGrammar.TryParseEntry`. **Plain entries resolve nothing** — the address IS the endpoint (dedup by
   `(address, port)`; the log says the entry "goes out directly"). A DoH entry's host is resolved with plain system
   DNS — IPv4 only, bounded by `ProviderResolveTimeout` (5 s per entry); a dead one drops with a warn (its absence
   never fails the connect). **The `system` alias expands here** (the whole chain): the first time the
   loop reaches the `System`-kind entry the engine calls `_platform.DetectSystemDns()` ONCE and keeps that snapshot
   for the connect; each detected server becomes a plain provider in the alias's place — the endpoint is built from
   the entry's OWN address + port (a non-default port joins the entry text the way a hand-written `1.2.3.4:5300`
   does, so two upstreams on one address — https-dns-proxy's pair — stay distinct entries), dedup by endpoint,
   first-wins — and the survivors are ordinary plain entries from then on — no re-pin, no routes, and Android's
   `AnnounceConnect` bake simply sees them. Nothing detected → the alias drops with a warn naming the cause; the
   rest of the chain lives, and a chain whose ONLY entry was the alias (the fixed chain — detection answering
   nothing) lands in the zero-survivors degrade below. The fixed chain has no DoH entries in practice, so the
   pre-resolve pass has nothing to resolve — the mechanism stays for the engine's internal states.
2. **Provider routes** (`DohProviderRoutes`, created in the session pump (`SessionPump.PumpAsync`) after routing setup and BEFORE the
   `LocalExitRouter`, so its exclusion set is live from the router's first apply) — direct-only: a host route per
   pinned IP of **every DoH provider** out the physical interface (`AddDirectRoute`) — a plain entry needs no route
   (its address is a direct one; it joins the leak-guard allow list instead, see
   [leak guard](../exit-routing/leak-guard.md)). The FIXED chain's detected servers are plain entries, so no
   provider routes are created for them in practice — the machinery stays for the engine's internal DoH states. On
   Linux no route — the DoH socket carries `SO_MARK` 0x4944 and the fwmark rule sends it to the main table
   (`Engine.SocketMarkEscapes`). Pinned IPs are excluded from `LocalExitRouter`'s per-IP sets for the whole session;
   the applied set is mirrored per provider to `doh-provider-routes.json`; `cleanup-routing` on every platform calls
   `DohProviderRoutes.CleanupLeftovers`.
3. **Resolver + redirection** (`EnsureLocalDns`; the forwarder kind waits for `DnsRoutingReady`):
   - The bring-up's blocking half (install/proof/teardown — proof budgets, 2 s retry delays, synchronous uci +
     dnsmasq restart on OpenWrt) runs on the engine's **dedicated DNS-gate thread** (`idnet-dns-gate`) and is awaited
     by the pump — never on a pool thread: a process-wide thread-pool starvation must neither stall the resolver's
     own plumbing nor be fed by it. The queue gate only serializes the hand-off; each work item takes `_dnsGate`
     itself exactly as before, and the gate thread never takes `InstallLock`, so a pump awaiting a gate item cannot
     deadlock with teardown. An idle engine never spawns the thread (the first item starts it); a throwing item is
     logged and swallowed — a dead gate would stall every later DNS-gate path, teardown included.
   - The DoH resolver is built with no upstreams; foreign names go through the shared **`DnsForwarder`**
     (`src/IdNet.Core/Dns/DnsForwarder.cs`), which owns the whole egress pipeline (see below) — with no forwarder
     attached (legacy seams) `DnsServer.ForwardQueryAsync` has nothing to fall back to and SERVFAILs, never
     plaintext :53.
   - Redirection is **always armed for a forwarding session** — every non-exit session IS one, so the
     redirect is always installed: Linux
     [IDNETDNS chain](dns-redirect.md), Windows [adapter-DNS override](win-dns-override.md), macOS the **active
     network service's DNS override** ([macOS override](pf-dns-redirect.md)) — the resolver binds loopback:53 there
     (a service's DNS list has no port), the previous servers are snapshotted and restored, and the install is
     proven through the OS resolver instead of the kernel. On Windows the resolver binds loopback:53 whenever the
     override is wanted (adapter DNS has no port) — at the address `WinResolverBind`'s fallback chain could actually
     hold (plain → SO_REUSEADDR → a `127.0.0.54..58` marker alias, never the dnscache stub's `127.0.0.53`), and the
     override points the adapters at exactly that address. On macOS the address comes from `MacResolverBind`'s ladder
     (`127.0.0.1`, else `127.0.0.2..127.0.0.9`; `127.0.0.53` is mDNSResponder's own stub and never a candidate), and
     `SetupDnsRedirectWithPlainEscape` means the same thing as `SetupDnsRedirect`: the plain-forwarder source-port
     escape exists only for pf's `rdr`, which macOS does not install. On OpenWrt dnsmasq
     holds `:53` for the LAN, so the resolver binds the engine's alternate loopback pick and dnsmasq's UCI upstream
     (`dhcp.@dnsmasq[0]` `noresolv=1` + `server=<addr>#<port>`) points EVERY query at it — the original upstreams
     snapshotted to `openwrt-dns.json` and restored on teardown/failure/`cleanup-routing`, re-applied when the WAN
     resolvers move ([OpenWrt client](../../clients/openwrt-client.md#dns-chain-openwrtdns--openwrtsystemdns)).
     NEVER for an exit-node session
     or a `system`-state session — their resolver is forced zone-only and the host keeps its own DNS untouched.
   - **The install is proved, not assumed**. On Linux/Windows the platform can read its
     redirect back (the nat chain, the adapter lists) and Android answers on the tunnel fd — those mark it proven at
     install. On macOS and OpenWrt — system-resolver redirects (`DnsRedirectUsesSystemResolver = true`) — the proof
     goes through the path that matters:
     `DnsGate.ProveSystemDnsRedirect` resolves fresh `idnet-probe-<16 hex>.idnet` names (inside the session resolver's
     own zone, which every forwarding resolver must forward — `.invalid` is answered locally by OpenWrt's stock dnsmasq
     under `boguspriv`) through `Dns.GetHostAddressesAsync` (mDNSResponder / dnsmasq, not this process's socket)
     and requires the session resolver's `DnsServer.Counters.Queries` to rise within 2 s; NXDOMAIN, REFUSED and a
     forwarded answer all count. Each fresh name gets a 250 ms attempt window (`SystemDnsProbeAttemptWindow`), and a new
     one is re-issued until the budget expires, so a transient restart window (dnsmasq not listening yet) cannot fail
     the proof. **A miss is not a verdict** — proof hysteresis: the resolver may simply be stalled, and tearing the
     redirection down in that state buys 1–3 s of dead LAN DNS (the dnsmasq restart) plus an amplifying
     re-install/re-prove loop. Consecutive misses accumulate inside a 60 s window (`ProofMissWindow`), and the
     destructive `RemoveRedirect` + dnsmasq restart needs BOTH the count at `ProofMissDestructiveCount` (3) AND the
     failure signature — one fresh probe sent STRAIGHT to the session resolver's own bind (bypassing dnsmasq and the
     OS resolver) counted within 1 s (`RedirectBrokenSignature`, `DirectProbeBudget`) — proving the resolver is alive
     and the redirection is what is broken. Anything else retries the proof non-destructively: an already-installed
     redirection is only re-proved, never reinstalled (reinstalling restarts dnsmasq — the destructive part the
     hysteresis exists to bound), and when the attempts run out with a miss the redirection STAYS UP — the session
     keeps its mode, the proof retries on the next apply (reconnect / routing change), and the log says `keeping the
     redirection installed` — the resolver-stalled case belongs to the [hang watchdog](../observability/hang-watchdog.md),
     not to a teardown. Only the confirmed-broken verdict restores the previous servers and degrades the session with
     the layer word `system DNS does not reach the session resolver (…)`.
     the loopback self-test (a fresh query from an ephemeral port to `127.0.0.53:53` counted by the resolver within
     ~1 s) survives behind its `LoopbackProbeSender` seam as the behaviour test; no production adapter takes that path.
   - **Failed redirection installs are retried**: a failed `SetupDnsRedirect` is NOT converged state — it retries in
     place with a short backoff (3 attempts × 2 s), then again on every later policy change, without rebuilding an
     already-healthy resolver; one transient kernel or tool fault at session start cannot leave system DNS
     unredirected for the whole session. A **proof miss** retries the PROOF, not the install: an already-installed
     redirection is re-proved on the next attempt only, and a miss alone never tears it down (the hysteresis above —
     the keep path survives the full three-attempt course with the session in its mode). A resolver that cannot bind
     (on macOS: `MacResolverBind`
     exhausts all nine loopback aliases — `loopback :53 is taken on every alias`, and nothing is pointed anywhere),
     or whose redirection still fails after those retries, flips THIS session to `system` (`DegradeToSystem`) — the
     provider routes are disposed, their IPs handed back to the local-exit router, and the matrix re-runs once
     (`EnsureLocalDns` loops at most two passes). Reconnect to retry forwarding.
4. **Observation composes** ([exit routing](../exit-routing/exit-node-domain-routing.md)): the DoH resolver's `onForwardedAnswer` feeds `s.Domains`
   whenever the policy wishes observation — ≥1 enabled `domain` row
   (`RoutePolicy.ObservesDns`) — in a Full-tunnel
   (non-exit-node) session (`RulesApply`), read live, so flipping rows needs no rebuild and no second
   resolver. Android's in-tunnel responder feeds THE SAME map — its answers reach it through the sink
   carried by `AnnounceConnect`. Observation is **forwarder-fed only** on every platform; every
   non-exit session HAS a forwarding resolver (the fixed state), so observation needs no mode flip to start — only
   the wish.
5. **Re-pin** every `DohRepinInterval` (30 min), **per DoH provider** (plain entries hold their endpoint — the loop
   skips them): the FIXED chain's entries are plain (the detected servers), so the loop has nothing to re-pin in
   practice — the mechanism stays for the engine's internal DoH states. For a DoH entry: the provider's own hostname
   is resolved **over DoH through its current pin** (`DohClient.ResolveAddressesAsync`) — never through system DNS,
   which points at us; a dead own-dial falls back to asking **through another provider's client**; a provider whose
   re-pin gets no answer keeps its last-good pins. A new set moves routes first, then
   `DnsForwarder.UpdatePinnedAddresses` + `DohClient.UpdatePinnedAddresses` rebuild the pooled handler. An engine
   auto-reconnect tears the redirection down first, so it re-pins from a clean system resolver at step 1.
6. **`system`** short-circuits every step above — that state is reached only two ways: the exit-node
   role's connect-time force, and a degrade. `ClientDnsModes.IsForwarding()` is false, so no pre-resolution or pin
   (step 1), no `DohProviderRoutes` (step 2), no re-pin loop (step 5); `EnsureLocalDns` forces observation off, so
   the resolver is zone-only on plain loopback and `SetupDnsRedirect` is never called (local-dns log line: "system
   DNS untouched (mode system)"). `DegradeToSystem` returns early — nothing in the mode can fail into a degrade. The
   connect log line says `dns system`.
7. **Teardown**: resolver (and its DoH client) disposed, redirection removed (macOS: every
   service the override recorded restored from `dns-override.json`, which is then deleted), provider routes disposed
   — all before the local-exit routes and the global routing flush. The removal runs on the engine's dedicated
   **DNS-gate thread** and is awaited, not blocked on — `TeardownDnsRedirect` is a synchronous platform call (uci + a
   dnsmasq restart on OpenWrt: seconds) and must not occupy a pool thread; the gate thread runs queued items in
   order, so an in-flight re-apply queued first cannot race it. An exit-node session never redirects at all: the
   engine forces its effective mode to `system`.

# The forwarder pipeline (DnsForwarder)

One class, shared by the desktop `DnsServer` and Android's `TunDnsResponder`. Per query:
parse → **fresh cache hit** (A answers only) → **single-flight join** (concurrent queries for one name share one
upstream exchange, each waiter gets its own id patched back) → the **ordered entry loop**: dial entry i on its own
transport — a `DnsForwarder.Provider` carries either a DoH url (+pins) or a plain `IPEndPoint`; the default
transport factory builds a `DohClient` for urls and a `PlainDnsClient` for endpoints (`DohClientFactory` seam: plain
slots are built by the forwarder itself, the seam only shapes DoH). On failure its per-entry **breaker** counts
(2 failures → open, cooling 30 s, doubling per open up to a 300 s cap, half-open probe; one throttled
`doh-breaker-open:{entry}` log line per opening, `doh-breaker-close:{entry}` on recovery; skipping a cooled entry
logs nothing). The whole walk is bounded by **ONE total per-query deadline** (`DnsForwarder.DefaultQueryDeadline`,
5 s default; ctor `queryDeadline`) — the sequential worst case (5 s per attempt × retries × providers, ~30 s with
three slow providers) could hold one of the resolver's 32 in-flight slots that long, and a full slot set drops every
query. Expiry stops the walk (the stale cache may still answer), the caller answers SERVFAIL and the in-flight slot
is released with it; a dial cut short by the deadline is not a provider failure — the breaker keeps its own
per-provider truth and the clients' own timeouts) → store the answer with its TTL. A successful failover words one throttled `doh-failover:{entry}` line
("answered by … after N earlier provider(s) failed"). Exhaustion: **serve-stale** — an expired cached answer within
`clamp(ttl, 30, 1800)` s of grace is served with TTL rendered 3 (no event, counters show it); else one aggregated
`AllProvidersFailed` event (every entry + reason) → SERVFAIL. Cache: LRU 2048 entries, TTL capped at 3600 s,
NXDOMAIN cached 30 s; pins refresh live (`UpdatePinnedAddresses`, DoH entries only). Counters ride the stats frame:
`cacheHits`, `staleHits` and per-entry `providerForwards` (order-aligned with `dnsProviders`). Never a plaintext :53
fallback — a PLAIN entry IS plaintext to a configured server, never a silent fallback to it. The fixed
chain's entries are exactly the detected servers' plain endpoints: the failover loop runs over the machine's own
resolvers, and the whole chain failing (detection answered nothing → degrade; or every detected server refuses) is
the SERVFAIL/degrade path below.

**Provenance** (the [route trace](../observability/route-trace.md)).
`ForwardTracedAsync(query)` (internal) is the pipeline itself. It answers `(Answer, AnsweredBy, FromCache)`, where
`AnsweredBy` is the list entry (`Provider.Entry`) that answered. A cache hit carries the entry that filled the cache,
which every `CacheEntry` now stores. A stale serve after a total failure is also `FromCache` and carries its filler.
An exhausted list answers null, and a single-flight joiner inherits the leader's provenance. `ForwardAsync` is
`ForwardTracedAsync` with the provenance dropped, so there is still one path and the public `byte[]` API is unchanged.

**`DnsServer.ResolveAsync(name, ct)`** is the in-process twin of a UDP query. It builds an A query and runs it through
`AnswerAsync`, the query path the UDP handler itself now calls. That path counts the query, answers `*.idnet` from the
directory, forwards everything else (feeding `onForwardedAnswer` on success, so the IP→domain observation records it
exactly as for a browser's lookup) or REFUSES a foreign name when zone-only. The answer is a `DnsResolution(Resolver,
AnsweredBy, FromCache, Addresses, Error)`:
- `Resolver` is `mesh-directory`, `forwarder` or `none`. `none` means a zone-only resolver, and the caller resolves through the OS instead.
- `Addresses` are the A records in wire order.
- `Error` names SERVFAIL ("every forwarder entry failed", or "the resolver is stopping"), NXDOMAIN, REFUSED, an unparsable answer or an unqueryable name.

**Zone boundary, response parsing and the in-flight bound**, the same for the desktop `DnsServer` and Android's `TunDnsResponder`:
- **The `.idnet` zone match is on a label boundary** (`DnsServer.IsInZone`, shared by both): the bare `idnet` apex or a
  name ending in `.idnet`, case-insensitive. `foo.rapidnet` and `corpidnet` are foreign names — forwarded, or REFUSED
  by a zone-only resolver — instead of getting a local NXDOMAIN.
- **The zone answers A and AAAA** from the live directory's two halves (`IDeviceDirectory.TryResolve` / `TryResolveIpv6`,
  served on both hosts by `MeshDeviceDirectory` — the desktop over the session's peer list, Android over the same): an A query gets the
  member's overlay IPv4, an AAAA query its /128 overlay IPv6 — `DnsWire` renders and parses both, the answer record's type
  following the query's. A name that resolves in one family but not the other answers **NODATA** for the missing one (never
  NXDOMAIN for a name that does resolve), and NXDOMAIN only when neither family resolves; a v4-only member (an older
  server's directory carries no v6 half) answers NODATA for its AAAA. The node's OWN name resolves too — the directory's
  self seam carries its own overlay IPv6 beside its overlay IPv4 — since the peer list never contains self.
- **The upstream response parser walks the whole message** (`TryParseResponse`): after the answers it skips the
  authority section (`nscount` — an SOA, NS records) and then the additional section (glue, EDNS OPT), and owner names
  in those records may be labels followed by a compression pointer, the root name or a pointer chain (followed under
  the same hop guard as answer names). A well-formed answer therefore parses instead of becoming a failover and finally
  SERVFAIL; a truncated record, a dangling or cyclic pointer, or a reserved label type is still rejected.
- **At most 32 queries are answered at once** (`DnsInFlightLimiter.DefaultMax`). The desktop receive loop and
  Android's `TunDnsResponder.Consume` share this bound — a query over the bound is still consumed (it never belongs to
  the mesh) but dropped unanswered and counted in `TunDnsResponder.DroppedQueries`, with one throttled
  `dns-inflight-cap` log line. A random-subdomain storm from a local app does not start one task and one DoH request
  per name; the querier's stub resolver retries. The bound is a resolver FIELD (`DnsServer`'s own limiter), and the
  drops at it are counted (`DnsServer.DroppedAtBound`) — the cheap, counted drop every querier's retry covers.
- **The desktop receive loop runs on a DEDICATED background thread** (`idnet-dns-receive`), not a pool continuation —
  the drain must survive thread-pool starvation. Each iteration blocks that thread on the socket with a SYNCHRONOUS
  receive: an async receive's completion needs a pool thread to be DELIVERED (which is exactly what starvation
  removes), so the loop blocks the kernel call itself and a datagram wakes it under ANY pool state. The thread counts
  every datagram it reads (`DnsServer.Received`) BEFORE dispatching the handler to the in-flight limiter — under
  starvation the handler-side counters freeze while this one keeps growing, which is the drain-vs-serve distinction
  the hang watchdog and the starvation acceptance need: the socket keeps draining/dropping (counted), the kernel
  backlog cannot grow, and queriers get answers or drops, never silence. A fault in the loop is swallowed loudly and
  the loop keeps listening; cancellation does NOT reach the blocked kernel call on its own, so disposal wakes the
  loop with one wake-up datagram and joins it on a bounded wait before closing the socket (the dispose contract in
  the interface table below).

Cancelling abandons the wait, but the forward runs to completion and still fills the cache. `Engine.ResolveAsync`
reaches the live session's resolver, and is null while idle.

# Android: the fixed egress through TunDnsResponder

Android has no desktop-style redirect — its forwarding is answered inside the tunnel
([Android client](../../clients/android-client.md)):

- The fixed shape comes from the SAME shared `RoutingSettings`/`DesktopApp` stack: the phone's `routing.json` carries
  no DNS keys (a stored `dnsMode`/`dnsProviders` is ignored on load and dropped by the next save),
  and every non-exit connect announces `dns-forwarding` with the system-only chain. There is no per-device forwarder list.
- `dns-forwarding`: the DNS shape is the ENGINE's, not the platform's:
  the engine expands the `system` alias into the detected servers before the tunnel exists (plain entries need
  nothing — their parsed endpoint IS the provider) and `AnnounceConnect` carries the **effective** mode + the
  survivors **with their connect-time pins** (`IReadOnlyList<DnsForwarder.Provider>`); `Establish` bakes exactly that
  and resolves nothing itself. A session whose chain ALL fails pre-resolution is announced `system` — no
  `AddDnsServer`, no carrier, no responder; a forwarding announce with an empty list — a shape the engine never
  sends — warns and likewise behaves like system.
  The phone's resolver is pointed INTO the tunnel and a `TunDnsResponder`
  (`src/IdNet.Core/Dns/TunDnsResponder.cs`, with the `TunIp` IPv4/UDP codec) consumes the device's DNS packets off the
  tunnel fd: `<device>.<network>.idnet` from the live member directory, a provider host from its pre-resolved pin set
  (recursion guard; the pin map never holds plain entries — an endpoint is not a host to guard), and foreign names
  over the `DnsForwarder`'s transports — that is the plain UDP clients over the DETECTED servers — on
  **protected sockets** (`VpnService.protect` — direct egress outside the tunnel), chain order and breaker included.
  **No plain-UDP fallback** — the whole chain failing answers SERVFAIL, the same posture as the desktop resolver.
  the responder carries an `onForwardedAnswer`
  hook (Establish passes the sink announced by the engine): every forwarded NOERROR answer feeds the session's
  `IpDomainMap`, letting DNS-observation consumers (the [routing table](../exit-routing/routing-settings.md)'s domain
  rows) see phone traffic — while those rows themselves stay not-applied on Android.
- **The carrier ladder**: rung 1 is the canonical `AddDnsServer("127.0.0.1")`; some devices (proven on Samsung One UI)
  reject loopback tunnel DNS servers outright from `VpnService.check`, so the platform falls back to carrying the resolver
  on an UNOWNED address inside the overlay subnet (queries then arrive as ordinary routed packets; our own interface IP
  would be delivered in-kernel and never reach the fd). Core supports this via `TunIp.TryParseDnsQuery(…, alsoAcceptDestination)`
  + `TunDnsResponder(carrierAddress:)` — claim queries aimed at the carrier and reply FROM that exact address.
- `system` (the degrade/exit-node state): no `AddDnsServer`, no responder — the phone's resolvers stay exactly as they
  are and their :53 rides the tunnel as ordinary traffic.
- **Detecting the phone's own servers** (the chain's input): `DetectSystemDns` asks `ConnectivityManager` for
  the active network's `LinkProperties.DnsServers` — public since API 21, so every supported Android (8+, minSdk 26)
  answers. An empty list means no
  active network or no servers, and the connect degrades to `system` with its warn. Labeled by transport (Wi-Fi/Cellular). The `system` alias itself needs nothing
  platform-specific — the engine expands it to plain survivors before `AnnounceConnect`, so the bake is the ordinary
  plain-entry path.
- Android never steers: Core has no `SteerDns` option and no :53 steering rule.

# Interface (new / changed members)

| type | member | notes |
|---|---|---|
| `ClientDnsMode` / `ClientDnsModes` | `DnsForwarding` \| `System`; `Default = DnsForwarding`, `IsForwarding` | `Default` is `DnsForwarding` (DNS egress is fixed — the constant only feeds the tolerant parses of a never-set or unrecognised stored name); `System` stays as the engine-internal state: the exit role's force and the degrade target. `IsForwarding` = dns-forwarding only — every "a forwarding mode" branch in the Engine (pinning, routes, re-pin, degrade, `DnsStatus` entries/pins) uses it, so `System` can never fall into one |
| `RoutingSettings` | `DnsMode` / `DnsProviders` (fixed projections) | `DnsMode => ClientDnsMode.DnsForwarding`, `DnsProviders => ["system"]` — read-only, for the connect params and the diagnostics; `routing.json` carries no such keys (load ignores them with ONE Warn naming the drop, save never writes them) |
| `DohClient` (Core) | ctor `protectSocket`, `pinnedAddresses` (optional) | pinned → `ConnectCallback` uses the pin for the URL's host and the handler sets `UseProxy = false`; Android passes `protectSocket` for direct egress (desktop Linux uses SO_MARK via `useSocketMark`) |
| | `PinnedAddresses`, `Host`, `UpdatePinnedAddresses(list)` | empty list ignored (keep the last good pin); same set keeps the warm pool |
| | `UpdateUrl(url)`, `ResolveAddressesAsync(host, ct)` | a host change drops the pin (the caller re-pins); A records over DoH, null on failure / no A |
| `DohClient` (Core) | response buffer cap — one DNS message, `MaxDnsMessageBytes` 65 535 | both `HttpClient`s `BuildClient` builds — the injected-handler one and the pooled `SocketsHttpHandler` one, hot-swaps included — carry `MaxResponseContentBufferSize = MaxDnsMessageBytes`: one DoH response carries one DNS message (RFC 8484) and a DNS message never exceeds 65 535 bytes (RFC 1035 §4.2.2's 16-bit length prefix), so an oversized body fails inside `SendAsync` as an ordinary provider failure — `DoH request failed: …`, recorded in `Stats` and counted by the forwarder's breaker — instead of being buffered whole. No shipped configuration builds a `DohClient` — the fixed chain is plain — so this hardens Core's DoH machinery; the doctor's `doh-reachability` probe reads response headers only and stays untouched |
| `DohProviderRoutes` | `SetPins(IReadOnlyList<(Url, Pins)>)`, `Apply`, `Owns`, `Applied`, `Dispose`, `CleanupLeftovers` | direct host routes only, grouped by owning provider (a re-pin moves only its owner's routes); `SetPins` only removes stale routes — adds wait for `Apply`, after the local-exit router released its own |
| `DnsForwarder` (Core) | ctor `(providers, diag, transportFactory?, …, queryDeadline?)`, `ForwardAsync(byte[])`, `ProviderClient(url)`, `UpdatePinnedAddresses(url, pins)`, `Stats`/`CacheHits`/`StaleHits`/`ProviderForwards`, `event AllProvidersFailed` | the whole egress pipeline (cache → single-flight → ordered failover → breaker → serve-stale); constants: cooldown 30 s doubling to 300 s, 2 failures to open, LRU 2048, TTL cap 3600 s, negative 30 s, stale grace `clamp(ttl,30,1800)`, total per-query deadline `DefaultQueryDeadline` 5 s (one deadline for the whole provider walk — expiry stops the walk, SERVFAIL/stale answers, the in-flight slot released; a dial cut short is not a provider failure) |
| `DnsForwarder.Provider` | `(Entry, Pins?, Endpoint?)`, `IsPlain` | mixed list: a `Provider` is a DoH url (+pins) or a plain `IPEndPoint`; the `transportFactory` seam gets the same `Provider` and shapes `DohClient`/`PlainDnsClient` per kind — the DEFAULT builds both itself. The fixed chain's providers are exactly the detected servers' plain endpoints |
| `IClientPlatform` | `AnnounceConnect(ConnectParams p, IReadOnlyList<DnsForwarder.Provider>? dohProviders = null, Action<string, IReadOnlyList<IPAddress>, int>? onObservedAnswer = null)` | `p.DnsMode` is the EFFECTIVE (post-degrade) mode and the payload is the engine's survivor list with its connect-time pins (null in system mode) — the ONE source of the DNS shape a one-shot platform bakes; platforms never pre-resolve. The third parameter is the session's DNS-observation sink (question name, A-record IPs, TTL) — a platform answering outside the engine's resolver (Android on the tunnel fd) forwards its forwarded answers there; the engine gates recording on the live combined wish. Desktops keep the default no-op (Linux overrides only for its app-groups note, ignores both payloads) |
| `DnsForwarderGrammar` (Core) | `TryParseEntry(text, out kind, out plainEndpoint?)`, `Error(entry)`, `IsEntry(text)`, `KindOf(text)` | the one entry grammar (preset \| `system` alias \| https URL \| `IPv4[:port]`; `DnsEntryKind { DoH, Plain, System }`) — kept in Core; `Error` is THE rejection wording shared by the API's 400 responses |
| `IClientPlatform` | `DetectSystemDns()` → `IReadOnlyList<SystemDnsServer>`; `SystemDnsServer(string Address, string Source, int Port = DnsForwarderGrammar.DefaultPlainPort)` | this machine's currently-used DNS servers — DIM default `[]` (an unknown platform refuses by absence), NEVER throws, and every survivor is plain IPv4 text dialable at its OWN `Port` (any/IPv6 can never pass; loopback passes only where a platform's own parser keeps a non-default port — the grammar's loopback rejection stays for hand-written entries). Linux: `resolvectl dns` then resolv.conf (5 s cache); macOS: the `dns-override.json` snapshot while it yields recorded servers (the live answer would be the override itself), else `scutil --dns` (5 s cache) with the override's `127.0.0.1..9` markers filtered; Windows: UP non-loopback adapters' DnsAddresses; Android: LinkProperties DNS (public since API 21 — every supported Android 8+); OpenWrt: FIRST the operator's dnsmasq upstreams (`uci show dhcp.@dnsmasq[0].server`, or the persisted snapshot when the live section is idnet's own redirect — https-dns-proxy's `127.0.0.1#5053`/`#5054` included, the dnsmasq stub and the resolver's own bind — both loopback :53 — excluded), then `/tmp/resolv.conf.auto` (netifd's WAN-side resolvers) and the `dns-server` arrays of `ubus call network.interface.wan status` as the fallback (5 s cache; NEVER the dnsmasq stub at :53 — that would loop the chain). Its production consumers are the Engine's connect-time alias expansion (the fixed chain's input), the doctor's `doh-reachability` and the route trace's `RouteTraceHost` (its system-DNS fact names each server at its own port); there is no display-only `systemDns` GET key |
| `PlainDnsClient` (Core) | ctor `(endpoint, timeout?, retries?, useSocketMark?, diag?, protectSocket?, sourcePortRange?)`, `ResolveAsync`, `Stats` | plain UDP/TCP transport: 512-byte exchange, TC bit → immediate TCP retry, one socket per attempt; the `sourcePortRange` bind seam (`SourceRangeWidth = 16`) is TEST-ONLY; the default (`DefaultSourcePortRange`, pinned by tests) is null, so plain sockets use ephemeral source ports like every other platform. This is the transport the fixed chain's detected servers ride |
| `DnsServer` (Core) | `Counters` (7-tuple ending `CacheHits`, `StaleHits`, `ReceiveErrors`) | cache hits never counted as forwards; 0 outside a DoH session; `ReceiveErrors` = receive-loop exceptions swallowed since process start |
| `DnsServer` (Core) | `Received`, `DroppedAtBound` | the dedicated receive thread's own progress: datagrams READ from the socket (`Received` — grows even when the thread pool is starved and not one handler runs, which is exactly how "the socket keeps draining" is told apart from "the resolver is answering") and queries dropped at the in-flight bound without a handler (`DroppedAtBound`); both read any time, written from the receive thread |
| `DnsServer` (Core) | receive-loop resilience + `SIO_UDP_CONNRESET` off on the listening socket | every exception except cancellation does not kill the receive loop — it runs on the dedicated `idnet-dns-receive` thread (`ReceiveLoop`, a synchronous `ReceiveSync` per iteration), and counts, logs a throttled `dns: resolver receive error: … (loop continues, #N in a row)` **debug** line through the resolver's diag sink (the engine wires that sink to `AppLog.Debug`), sleeps 50 ms once faults repeat (the dedicated thread — a backoff sleep here costs the pool nothing), and the next datagram resets; success at cancellation still breaks the loop cleanly. On Windows a Windows ICMP port-unreachable answering the resolver's socket would otherwise surface as an unobserved `SocketException(10054)` and the resolver would go silent for the whole session. The **unconnected listening socket** is tuned **right after the bind** with `IOControl(SioUdpConnReset, [0, 0, 0, 0], null)` — `SioUdpConnReset` (`internal const int`, pinned by `DnsServerTests.Sio_Udp_ConnReset_Is_The_Windows_Control_Code`) is `0x9800000C`, `_WSAIOW(IOC_VENDOR, 12)` = `IOC_IN (0x80000000)` + `IOC_VENDOR (0x18000000)` + `12`, with a 4-byte BOOL `FALSE` input; .NET exposes no enum member for it, so the socket ignores ICMP port-unreachables instead of raising 10054 on its next receive. A refused tuning writes ONE line through the ctor's diag sink — `dns: could not disable SIO_UDP_CONNRESET on the resolver socket: … — receive faults stay possible` — and the bind still never fails because of tuning; the loop resilience stays the safety net, not the mechanism |
| `DnsServer` (Core) | dispose contract — cancel → one wake-up datagram → bounded join → close | `DisposeAsync` can never hang: it cancels, sends **ONE wake-up datagram to the server's own bound endpoint** (four zero bytes suffice — the loop drops it unread; a wildcard bind is reached through its family's loopback address, `127.0.0.1`/`::1`; best effort — a failed wake writes ONE line through the ctor's diag sink — `dns: could not send the wake-up datagram: … — dispose relies on the bounded join` — and the join stands as the backstop), **joins the receive thread for up to 2 s** (`ReceiveJoinBudget`), and only then disposes the socket and the forwarder. The wake exists because cancellation does not reach the blocked synchronous receive and closing the socket is no reliable wake either: Linux/Windows end a blocked `recvfrom` with an error, but macOS leaves it parked and `UdpClient.Dispose` can spin on it indefinitely — dispose must not depend on the close. On a loop that outlives the join budget, ONE diag line names it — `dns: receive loop did not exit within 2000 ms — disposing under it` — and dispose PROCEEDS under the thread (a background thread the socket close ends shortly after). The loop's **post-receive token check** drops the wake-up datagram — and any datagram received after cancellation — silently: the check sits BEFORE the `Received` increment and the dispatch, so no counter moves, no handler runs and nothing is logged. Idempotent: a second `DisposeAsync` is a strict no-op — the wake and the join never repeat against a gone socket. The same wake-join-close order [`LinuxTun.Dispose` follows](../../core/node-agent.md#tun-device-tuncs) |
| `DnsServer` (Core) | ctor `socketTuner: Action<Socket>? = null`; `ReceiveSeam` (internal) | test seams: the tuner receives the bound `Socket` in both construction shapes (plain/reuseAddress) — the Windows behaviour test captures it that way to prove the tuning's effect; the seam overrides one receive call (throw/continue) to prove loop resilience without a real ICMP peer. The loop runs on its dedicated thread and BLOCKS on the seam's task, so the seam's task must complete or throw promptly — a test that parks it parks the loop (the seam is armed before `Start` and re-read every iteration: a started loop is already blocked on the real socket and only re-reads the seam between datagrams) |
| `LocalExitRouter` | ctor `excluded` predicate | pinned provider IPs stay out of the router's per-IP sets for the whole session |
| `DnsServer` (Core) | `ResolveAsync(name, ct)` → `DnsResolution` | the UDP handler's own path (`AnswerAsync`: count → zone → forwarder + observation, or REFUSED when zone-only) run in-process for the route trace, with the answering source, forwarder entry and cache flag |
| `DnsForwarder` (Core) | `ForwardTracedAsync(byte[])` (internal) | the forward pipeline with its provenance `(Answer, AnsweredBy, FromCache)`; `ForwardAsync` is this path with the provenance dropped |
| `DnsServer` (Core) | `ForwardMode { Direct, Doh }` | `Doh` forwards foreign names over the attached forwarder (no survivors = SERVFAIL); `Direct` (the default) answers the zone only and REFUSES everything else. `ForwardMode` has only `Direct` and `Doh`; there is no plain-upstream path (the enum name `Doh` outlives the transport) |
| `TunDnsResponder` (Core) | `Consume(byte[] ipPacket)`, `DroppedQueries` | Android's tunnel-fd DNS answering (zone + pinned host + protected DoH; true = consumed), bounded to 32 in-flight answers like `DnsServer` — the drops are counted |
| `TunDnsResponder` (Core) | ctor `onForwardedAnswer: Action<string, IReadOnlyList<IPAddress>, int>? = null` | forwarded NOERROR A answers (name, IPs, longest A TTL — the desktop `DnsServer` hook's semantics; zone/pinned/SERVFAIL answers never fire it, observer faults are swallowed) go to the session's observation sink; the engine gates recording on the live wish |
| `Engine` | `DnsObservationStatus.DnsMode` / `DnsProviders` / `DnsPinned` (per entry, aligned) / `DoH` / `CacheHits` / `StaleHits` / `ProviderForwards` | effective mode (`"dns-forwarding"` | `"system"` — a degraded or exit-role session reports `system`, empty list); the frame's entry list carries the entry texts (a plain entry's "pin" is its own address — the fixed chain's entries ARE the detected servers' addresses); `Mode` stays `"doh"` or `"zone-only"`; the counter tail is the 1 Hz stats frame's |
| `Engine` | `DnsObservationStatus.ReceiveErrors` / `BindAddress` | resolver health tail: receive-loop failures since process start + the socket's actual bind address (a Windows marker alias like `127.0.0.54` when :53 is taken elsewhere); wire keys `receiveErrors`/`bindAddress` in the frame's `dns` object — typed and reported (diagnostic report, `DnsStatus`), deliberately not rendered in the SPA |
| `IClientPlatform` | `DnsRedirectUsesSystemResolver` (DIM, default `false`) | whether `SetupDnsRedirect` points THIS machine's own resolver at the loopback resolver (macOS: the active network service's DNS list) instead of translating in the kernel. True ⇒ the resolver binds loopback:53 at the platform's ladder pick and the install is proved through the OS resolver (`DnsGate.ProveSystemDnsRedirect`); false keeps every other platform's own proof |
| `Engine` | `DnsObservationStatus.ObservationActive` / `ObservationInertReason` | observation health: whether resolved names are actually reaching the routing table — a DoH resolver behind a redirect that was not **proven** counts as not observing (macOS's proof is a fresh name through the system resolver; Linux/Windows/Android are proven by the install itself) — and, when the wish wants them but nothing observes, the reason the once-per-apply `routing rules inert: …` log line quoted (Routing page's amber label) |
| `Engine` (internal test seams) | `ProviderHostResolver(url, ct)`, `DohClientFactory(url, pins, diag)`, `SocketMarkEscapes`, `DohRepinInterval`, `DohRoutesStatePath`, `LocalExitStatePath`, `LoopbackProbeSender`, `SystemDnsProbeSender`, `DirectProbeSender` | production keeps the defaults; the forwarder's `transportFactory` adapter feeds the seam DoH URLs but builds plain transports itself. `LoopbackProbeSender(stub, name, ct)` scripts the loopback self-test — a delivered query proves the wiring, a swallowed one is the inert case — and its presence arms that proof on any host, so no test dials the machine's stub. `SystemDnsProbeSender(name, ct)` scripts the system-resolver proof the same way: a sender aimed at the session resolver proves the wiring, one that drops the name is the inert case; the proof sends fresh `.idnet` names and re-issues one per 250 ms attempt window until the 2 s budget, so a sender can drop an early query and prove the redirect on a later fresh name. `DirectProbeSender(endpoint, name, ct)` scripts the proof-hysteresis signature probe the same posture: a sender that reaches the resolver's own bind counts (the redirection is what is broken — the destructive verdict past the miss threshold), one that counts nothing is the "resolver stalled" case the signature must read as false (no teardown) |
| `TunDnsResponder` (Core) | ctor `providerPins: IReadOnlyDictionary<string, IReadOnlyList<IPAddress>>` | per-provider pre-resolved pins (empty set → SERVFAIL for that provider's host; a non-A query for a pinned host answers NODATA) |

# Status / UI

The 1 Hz stats frame's `dns` object carries the live-session facts (`dnsMode` — the EFFECTIVE mode, `"system"`
for a degraded or exit-role session; `dnsProviders`/`dnsPinned` — the entry texts and their pins, empty when not
forwarding; `doH` error stats, `cacheHits`/`staleHits`/`providerForwards`, the health tail and the
observation flags). The SPA has no DNS UI: the shell is four views (Connection · Traffic · Devices ·
Diagnostics; `#/dns` redirects to `#/connection`), with no mode selector, forwarder chain editor, detected-system-DNS
row or Connection card DNS line (`dnsModeLineView`). The mode/chain words appear only where they are live-session
facts the operator did not choose: the route trace's session block and the diagnostic report (the doctor's
`doh-reachability` probes the fixed chain — the detected servers — and `system-dns-path` proves the redirect;
[diagnostics](../observability/diagnostics-doctor.md), [route trace](../observability/route-trace.md)). The Traffic
page is the rules table only, and its `ip → local` rows (the LAN bypass) are edited in that ONE table — whose save
carries the next-connect `subnets` signal ([control-center-shell](../client-web-ui/control-center-shell.md), [routing settings](../exit-routing/routing-settings.md)).

# Observation contract (macOS proof)

`DnsObservationStatus.ObservationActive` is the honest answer to "can a `domain` row match ordinary app traffic": it requires `RulesApply` (a full-tunnel, non-exit-node session), a DoH resolver (`DnsKind != ZoneOnly`), a redirect that is **installed** (`DnsRedirectInstalled`) **and proven** (`DnsRedirectProven`). The third flag exists because the kernel storing a rule proves neither that it translates nor that a lookup reaches us, so each platform must prove its own redirect. Platforms that can read their redirect back — the Linux nat chain, the Windows adapter lists — and Android's in-tunnel responder (no redirect to install) mark it proven at install; **macOS is proved through the system resolver** (see below). `ObservationActive` is false for an exit-node session by construction: `RulesApply` is false there (the engine also forces its effective DNS mode to `system`), so nothing needs observing and no inert reason is recorded.

A forwarding session on macOS enforces the redirect the way macOS actually obeys it: `IClientPlatform.DnsRedirectUsesSystemResolver` is true, so the resolver binds the first free loopback alias at **:53** (`MacResolverBind`: `127.0.0.1`, then `127.0.0.2`..`127.0.0.9`; `127.0.0.53` is mDNSResponder's stub and excluded), and `MacDnsOverride` points the ACTIVE network service's DNS list at that exact address — snapshotting the previous servers to `dns-override.json` before the first write and restoring them on teardown, on a failed apply and by `cleanup-routing`. The install is proven by `DnsGate.ProveSystemDnsRedirect`: fresh `idnet-probe-<16 hex>.idnet` queries (the resolver's own zone, forwarded by every forwarding resolver) resolved through `Dns.GetHostAddressesAsync` must raise `DnsServer.Counters.Queries` within 2 s, each fresh name getting a 250 ms attempt window before the next is issued. A failed install (a refusing `networksetup`, a failed snapshot) is retried up to 3 times; a **proof miss** is not a one-attempt verdict either — the proof hysteresis applies here too: the proof retries (re-proving without reinstalling), and the previous servers go back at once — the session degrades — only past the consecutive-miss threshold (3 within 60 s) AND when the direct-to-resolver signature shows mDNSResponder/the OS path is what is not forwarding while the resolver's own bind answers; a signature that reads the resolver's own stall keeps the redirect (the [hang watchdog](../observability/hang-watchdog.md) owns that case). The chain's `system` entry is expanded from the real servers before the override (and `MacPlatform.DetectSystemDns` serves the recorded snapshot while the override is live), so it can never resolve into the resolver it expands. Full mechanism: [macOS override](pf-dns-redirect.md).

On failure the session **degrades to `system`** — `DegradeToSystem` flips the session's mode and the re-run removes the redirect (`redirectInstalled: false`), while `Session.DnsRedirectFailure` keeps the failing layer, which becomes the frame's reason. The reason is never the bare mode:

- `the system DNS redirection is not proven: <layer word>` — a forwarding session whose redirect could not be proven. On macOS the layer word is `system DNS does not reach the session resolver (…)`; a test that drives the loopback self-test through `LoopbackProbeSender` keeps that proof's own text.
- `DNS mode 'system' — this machine's lookups are not forwarded or observed` — an engine-internal state's reason: a session whose effective mode is `system` WITHOUT a recorded redirect failure. No user-reachable path lands there (every non-exit session connects forwarding; a degrade names its failing layer instead; an exit-node session records no reason at all) — the wording stays pinned because the engine's matrix still carries the state and the tests drive it directly.
- A resolver that could not bind or a zone-only session keeps its own reason (on macOS the bind ladder's `loopback :53 is taken on every alias — tried: …` reaches the degrade line; Windows keeps its bind chain, upstream capture empty).

`ObservationInertReason` is null when observation is live or when no rule asked for it (a table with zero enabled domain rows stays silent). It reaches the 1 Hz stats frame's `dns.observationActive` / `dns.observationInertReason`, the once-per-apply `routing rules inert: DNS observation not running (<reason>) — per-domain rows cannot match` warn line, and the doctor's `system-dns-path` verdict and the Route trace's observation facts, which print the layer words (the Routing page has no amber panel). The route trace reads the same two fields, and the doctor's `system-dns-path` reads them on a session that still reports `dns-forwarding` — a session already degraded to `system` is skipped there and surfaced by `doh-reachability`, with the layer word riding `observationInertReason` ([diagnostics](../observability/diagnostics-doctor.md), [route trace](../observability/route-trace.md)).

# Verification

Automated (`ClientDnsModesTests`, recording platform + real `CoordinationServer`, no root; forwarder internals in
`DnsForwarderTests`): strict/tolerant mode parsing (unrecognised names read as the default), shared preset table, SERVFAIL
without upstreams, pinned connect to an unresolvable host over real sockets, re-pin semantics (incl. two-provider
re-pin with cross-provider fallback and dead-provider pin freeze), provider-route add/remove/retry/crash cleanup (per
provider), local-exit exclusion, multi-provider failover / dead-at-connect drop / all-dead degrade to `system`,
mixed-list plain entries (no DNS lookup at connect, never re-pinned, address stays a direct route exclusion) — and
the stored legacy keys' end state (a file carrying them reads as never-set, is left byte-intact on load and dropped by
the next save), and the engine matrix (dns-forwarding with host routes, Linux direct without routes, system =
no redirect and no pre-resolution, degrade to system on pre-resolution and on redirect failure, observation fed by DoH
answers, re-pin over DoH moving routes, and `system`: no pin/routes/redirect + zone-only, the dedicated inert reason
with rules, never degrades), the alias cluster (grammar acceptance + the Error-text pin, engine expansion /
endpoint dedupe / drop-with-warn beside live entries / sole-alias degrade / once-per-connect detection / plain chains
never asking), and the FIXED chain's positive shape — a sole `system` alias with detection forwards through
the detected servers (`Sole_System_Alias_With_Detection_Forwards_Through_The_Detected_Servers`) — and the proof
matrix — a swallowed loopback self-test degrades with `loopback redirect inert (self-test not seen)` on the frame,
`ObservationActive: false`, the redirect taken back out and exactly one `routing rules inert` line; a delivered one
keeps observation active with no reason; a platform-reported layer failure reaches the reason verbatim — and the macOS matrix: a system-override session binds the ladder's pick and points the override at the same address, a
scripted system-resolver sender the resolver counts proves it on the first try (the probe name is a fresh
`idnet-probe-<16 hex>.idnet`, never `.invalid`), a sender that drops the first query and answers a later fresh
probe proves the redirect within the 2 s budget (all names distinct and in `.idnet`), a probe the resolver never sees
keeps the redirection when the direct-to-resolver signature reads the resolver's own stall too (the session stays
unproven in `dns-forwarding`, no teardown), while the same probe with the signature counting (the resolver's own bind
answers — the OS path is what is not forwarding) comes down past the miss threshold and degrades with
`system DNS does not reach the session resolver` on the frame after re-issuing more than one fresh `.idnet` probe
across the budget, and a miss-then-hit proves on the retry without teardown or reinstall,
the `system` entry expands from the real servers and never contains the override address, a held `127.0.0.1:<port>`
moves the resolver and the system DNS to the next alias, and an exhausted ladder changes no DNS and degrades with its
own reason (`MacDnsOverrideTests`, `MacResolverBindTests` and `MacPlatformTests` cover the override's pure surface, the
state file, re-apply and `cleanup-routing`). The settings surface lives in `RoutingSettingsTests` (the fixed
projections, the stored legacy keys ignored on load + dropped by the next save with the drop-log line, the rules/transport/
direct keys' own shapes) plus the `/api/routing` contract in `DesktopWebApiTests` (GET emits no DNS slots; a PUT
naming `dnsMode`/`dnsProviders` is ignored without error; the unrecognised-name 400s); Android's responder in
`TunDnsResponderTests` (codec/checksums, zone/NXDOMAIN/DoH/SERVFAIL, pinned-host recursion guard, pin map). The
resolver socket's Windows tuning is pinned in `DnsServerTests` — `Sio_Udp_ConnReset_Is_The_Windows_Control_Code` (the
constant `0x9800000C` on every runner), `Windows_Resolver_Socket_Ignores_Icmp_Port_Unreachable` (Windows-gated: the
tuned socket's receive times out instead of raising `ConnectionReset` after one datagram to a loopback port with no
listener) and `Windows_Tuning_Failure_Is_Diagnosed_And_Never_Fails_The_Bind` (Windows-gated: a refused tuning — the
`IOControl` throwing — leaves one line through the ctor's diag sink and never fails the bind). The starvation
hardening is pinned by the dedicated receive thread and the pool-load drain (`DnsServerTests` —
`Receive_Loop_Runs_On_A_Dedicated_Thread_Not_The_Pool`, `Pool_Load_Keeps_The_Resolver_Socket_Draining_And_Every_Datagram_Answered_Or_Dropped`),
the dispose contract (`DnsServerTests` — `The_Wake_Up_Datagram_Is_Dropped_Silently_After_Cancellation` (live server, no traffic: after dispose `Received` = 0, every counter 0 and the diag empty — the wake left no trace),
`A_Receive_Loop_That_Outlives_The_Join_Budget_Does_Not_Hang_Dispose` (a loop parked on a cancellation-ignoring seam: dispose stays bounded and exactly one `receive loop did not exit within` line),
`A_Failed_Wake_Leaves_The_Bounded_Join_As_The_Backstop` (a gone socket turns the wake into one diag line and dispose still completes), `A_Second_Dispose_Is_A_No_Op` (idempotent and silent),
and the bounded-dispose watchdog every live-resolver test disposes through — `DnsDisposeWatchdogTests`: a hanging stub dispose fails its owning test within the budget plus a scheduling margin, the message naming `DnsServer` and the budget; a dispose that faults within budget still surfaces its fault),
the total per-query deadline (`DnsForwarderTests` — `Black_Holed_List_Returns_Within_The_Total_Deadline_And_Releases_The_Slot`,
`Failover_Within_The_Deadline_Still_Answers`), the proof hysteresis (keep / retry-prove / confirmed-broken) and the
pool-responsive failing proof (`ClientDnsModesTests` — `System_Resolver_Proof_Miss_While_The_Resolvers_Own_Bind_Is_Silent_Keeps_The_Redirection`,
`System_Resolver_Proof_Miss_Then_Hit_Proves_On_Retry_Without_Teardown`, `Confirmed_Broken_Redirect_Comes_Down_After_The_Miss_Threshold`,
`Failing_Proof_Leaves_The_Pool_Responsive`), the port-carrying alias expansion
(`System_Entry_Expansion_Carries_The_Detected_Port`), the OpenWrt operator-upstream parser
(`OpenWrtSystemDnsTests`) and the [hang watchdog](../observability/hang-watchdog.md) (`HangWatchdogTests`). The per-OS
parsers & filters + the DIM default (`SystemDnsDetectionTests`), the doctor's alias probes (`DiagChecksDnsTests`)
and the per-platform redirect tests stay. Manual: a live
end-to-end connect on a real machine — the OS-level redirection armed + detected-server forwarding in the wild per
platform (engine tests + the demo cover the mechanism and the UI; a real device proves the armed redirection); plus the
other manual checks — WAN
captures per platform, `cleanup-routing` after a killed client, Windows busy :53 on a live ICS/dnscache host (the bind
chain itself is automated on faked probes/exec in `WinDnsOverrideTests`), on-device Android tunnel, and macOS's
deployment check — after connect `networksetup -getdnsservers <active service>` answers the bound loopback address, a
fresh `dscacheutil` name appears in `dns.recent`, a saved `domain → gateway` row steers the flow, and after disconnect
the previous servers are back; the real-host `DetectSystemDns` spot checks (systemd-resolved stub hosts,
macOS multiple resolvers, Windows multi-NIC, an Android 12+ phone and an Android 8–11 one).

# Caveats

- **Entry outage** = the chain fails over; the whole chain down = stale cache within grace, else SERVFAIL for foreign
  names until recovery (zone answers unaffected) — no *automatic* fallback to the next transport on a whim: the list IS
  the policy, and the resolver never dials a server nobody configured (the plaintext-:53-to-the-OS prohibition is
  untouched; a plain entry is plaintext to the machine's OWN detected resolver by design — the fixed chain
  dials exactly those addresses, never a silent fallback to an OS resolver mid-session).
- **Bootstrap**: system DNS broken or undetectable at connect → the session degrades to `system`, whose lookups are
  the OS resolvers' own (ordinary tunnel traffic) — never a dead end. This is the ONLY way a connected
  session ends up without forwarding, and it names itself (the frame's `dnsMode: "system"` + the degrade log line).
- macOS/Windows host routes cover ALL traffic to a pinned provider IP (e.g. a browser's own DoH to the same address) —
  machinery the fixed chain's plain entries do not use.
- macOS redirection is the **active network service's DNS override** ([macOS override](pf-dns-redirect.md)):
  while a forwarding session runs — every non-exit session — the session resolver holds loopback **:53**
  (`127.0.0.1`, else `127.0.0.2`..`127.0.0.9`; `127.0.0.53` is mDNSResponder's stub and excluded) and the active
  service's server list points at it, snapshot first to `dns-override.json` and restored on teardown, on a failed
  apply and by `cleanup-routing`. Only the active service is touched (a per-interface resolver or another VPN's scoped
  settings are left alone), and the install is **proved** through the OS's own resolver — fresh
  `idnet-probe-<16 hex>.idnet` names resolved by `Dns.GetHostAddressesAsync` (each with a 250 ms attempt window,
  re-issued across the 2 s budget) must be counted by the session resolver — so "works on any host" is a claim the
  install demonstrates; a miss across the budget retries the proof (no reinstall), and the previous servers go back —
  degrading to `system` with `system DNS does not reach the session resolver` on the frame — only past the
  consecutive-miss threshold with the not-forwarding signature confirmed (a miss alone keeps the redirect; the
  hysteresis above). All nine loopback
  aliases held means no DNS is changed (the resolver cannot exist where the service would point). There is no
  plain-forwarder source-port escape on macOS: a plain entry dials its configured address directly
  and is not affected by the OS resolver override at all. Browser-internal DoH
  (Chrome/Firefox) bypasses any OS-level redirect and is not interceptable client-side — it is a known limitation, not
  a redirect fault; a crash can leave the service pointed at the dead resolver until `cleanup-routing` restores it,
  which is why the snapshot is written before the first change and that drain runs on macOS.
- Windows: a busy loopback:53 runs the bind-fallback chain (plain → SO_REUSEADDR → a `127.0.0.54..58` marker alias);
  only when EVERY step fails does a forwarding session degrade to `system`. The override covers every UP DNS-carrying
  adapter ([win-dns-override](win-dns-override.md)).
- **The `system` chain is live state** (the whole chain): it means "this machine's DNS **at connect time**"
  — a network change (Wi-Fi ↔ cellular, DHCP renewal) moves what the next connect dials, never the current session;
  a connect whose detection cannot answer degrades to `system` (warn) rather than dial a stale address; the alias is
  never resolved into stored state anywhere — routing.json and the wire keep the literal (and routing.json
  keeps no DNS keys at all).
- **A degraded/exit-role `system` session's trade-offs** (the engine-internal state): `*.idnet` names do not resolve
  system-wide (no split-DNS / NRPT / `/etc/resolver/idnet`) — reach peers by overlay IP; domain rows go inert with
  the dedicated reason `DNS mode 'system' — this machine's lookups are not forwarded or observed` (once-per-apply
  `routing rules inert: …` line, `ObservationInertReason`, the doctor's `system-dns-path` verdict (the Routing page has
  no amber label; a table with zero domain rows stays silent); lookups are the OS resolvers' plaintext :53 — encrypted to the exit node inside the
  tunnel in TUN-default, but in the clear from there (or from this machine in LOCAL-default). No
  user-reachable path picks this state — it arrives only by the exit role's force or a degrade — and an exit-node
  session records no inert reason at all (no rule applies to its own traffic).
