---
type: Config
title: Routing settings store (routing.json)
description: 'Machine-local routing.json: the ONE ordered routing rule table (app/domain/ip rows, gateway/local/block actions, first match wins, local rows first) + the default for unmatched traffic, DNS observation, the machine-wide DNS egress choice, transport and the LAN-direct lane; hot-reloaded into live sessions.'
tags: [client, config, storage]
status: stable
generated: { by: agent/claude-opus-5.5, at: 2026-11-24T23:47:00+05:00 }
sources:
  - id: spec-283
    resource: https://github.com/idchrono/id-network/issues/283
    title: 'Routing policy: one ordered rule table replaces exit rules, internet filter and LAN bypass (the flat Rules + Default shape, the ordering law, the retired keys)'
  - id: issue-307-upgrade-seed-row
    resource: https://github.com/idchrono/id-network/issues/307
    title: 'Upgraded profiles silently lose the LAN-bypass seed row — an existing pre-#283 routing.json loads the empty table (no seed row), by policy'
  - id: issue-221-doh-private-only
    resource: https://github.com/idchrono/id-network/issues/221
    title: 'DNS forwarding: restrict plain-http DoH entries to private addresses (load-filter drop + Warn)'
  - id: issue-134-drop-migration
    resource: https://github.com/idchrono/id-network/issues/134
    title: Remove the one-time dns-forwarding rename migration from routing.json
  - id: issue-172
    resource: https://github.com/idchrono/id-network/issues/172
    title: 'Leak guard must yield to exit-node "this device" — the store grows a public Changed event as the idle-target-change trigger'
  - id: issue-167-system-dns
    resource: https://github.com/idchrono/id-network/issues/167
    title: 'The `system` forwarder alias stored verbatim in DnsProviders; GET /api/routing adds the display-only systemDns key (never a routing.json key, PUT never reads it)'
  - id: dns-doh-failover-cache
    resource: https://github.com/idchrono/id-network/issues/131
    title: 'Client resolver: DNS response cache + ordered multi-provider DoH failover via DnsForwarder'
  - id: cli
    resource: src/IdNet.Client.Core/Cli/RulesCommand.cs
    title: 'the `rules` CLI (list/add/move/enable/disable/remove/default/test/observe/add-from-capture) — the file editor the hot reload exists for'
  - id: store
    resource: src/IdNet.Client.Core/Storage/RoutingSettings.cs
    title: Store implementation (watcher, validation, atomic writes, the seed row, the lenient reader)
  - id: policy
    resource: src/IdNet.Core/Mesh/RoutePolicy.cs
    title: 'the shared compiled policy: Matches/Effective/Plan/Set + the Changed event'
  - id: cidr
    resource: src/IdNet.Core/Protocol/Ipv4Cidr.cs
    title: Generic IPv4 CIDR parse/match shared by the store and the server
  - id: providers
    resource: src/IdNet.Core/Dns/DohProviders.cs
    title: DoH preset table + DefaultProviders chain behind the DnsProviders list's validation (entries pass DnsForwarderGrammar)
  - id: endpoints
    resource: src/IdNet.Client.Core/Web/Api/RoutingApi.cs
    title: '/api/routing GET/PUT (rules wholesale replace + default tri-state; the retired keys refused BY NAME) + the POST /api/routing/check dry run'
---

# Purpose

Holds what shapes how THIS device routes traffic while connected but has no server-side meaning — deliberately NOT part of a profile (a saved *server* configuration). One JSON object at `~/.config/idnet/routing.json` next to profiles.json. Since plan [one-routing-table #283](https://github.com/idchrono/id-network/issues/283) the routing policy is ONE ordered table: everything that used to be a separate knob — the LAN bypass list, the per-gateway domain rules, the app assignments, the internet filter — is now a row of it, or gone.

# Shape & semantics

```json
{ "Rules": [{ "Id": "12ab34cd…", "Kind": "ip", "Match": "192.168.1.0/24", "Action": "local" },
           { "Id": "…8hex", "Kind": "domain", "Match": "(?:^|\\.)example$", "Action": "gateway", "NodeId": "<nodeIdHex>" },
           { "Id": "…", "Kind": "app", "Match": "firefox", "Action": "gateway", "NodeId": "<nodeIdHex>", "Enabled": false }],
  "Default": "<nodeIdHex> | local | block",
  "ObserveDns": true, "DnsMode": "system", "Transport": "tcp", "Direct": "off" }
```

- `Rules` — the whole routing policy, **file order = match priority** (first enabled matching row wins). A row is `{ Id, Kind, Match, Action, NodeId?, Enabled? }`:
  - `Kind` ∈ `app | domain | ip` — the matcher: an app id (Linux desktop-id / Android package / macOS bundle id or path), a domain regex (matched against the resolved name), an IPv4 CIDR (matched on the packet destination).
  - `Action` ∈ `gateway | local | block` — leave through `NodeId`'s exit node (the only action carrying a node id), bypass the tunnel out this device, or refuse. The matrix: an `ip` row is never `gateway` (a raw destination has no flow identity to pin to a node — `local` or `block` only); a `gateway` row names a node, `local`/`block` carry none.
  - `Enabled` — per-row switch; the compact encoding writes only `false` (`WhenWritingNull`), an omitted key reads ON.
  - `Id` — 8–32-hex, minted by the store when a write omits it; unique (a hand edit repeating an id keeps the FIRST row, warned).
- The two order laws, enforced at save and checked on load:
  - **Every `local` row precedes every flow row** (`gateway`/`block`) — the OS carves the local routes out of the tunnel BEFORE any flow decision runs, so a local row below a flow row could never win. The error names the index. A hand-edited file that breaks the law still loads (warned): `Matches` answers the rows as stored, while the kernel `Plan()` honors only the LEADING local run.
  - **No `block` row under `Default = local`** — with the tunnel gone nothing could refuse traffic; the refusal rides the tunnel.
- `Default` — what the unmatched traffic does: omitted = auto (the first available exit node), `"local"` = this device, `"block"` = refuse everything unmatched, a node id = that node. Omitted from the file when unset.
- `ObserveDns` — capture-mode flag: DNS observation with zero domain rows ([domain capture mode](domain-capture-mode.md)). Missing reads OFF; an off value is omitted from the file. Like the rows, it applies only in a non-exit-node session.
- `DnsMode` + `DnsProviders` — the machine-wide DNS egress choice ([client DNS modes](../system-dns/client-dns-modes.md)): where foreign-name lookups go — `system` (default) or `dns-forwarding` (out this machine's own connection) — and through which ORDERED mixed forwarder list (preset names, the live `system` alias ([#167](https://github.com/idchrono/id-network/issues/167)), https URLs or plain `IPv4[:port]` servers tried in order, [#131](https://github.com/idchrono/id-network/issues/131); a never-set key reads `DohProviders.DefaultProviders`). One choice for every profile, applied at CONNECT time (the policy keys below hot-swap; these do not). Entries are trimmed on load, one outside the grammar drops out (an empty surviving list stays empty — a configured choice); a stored `http://` DoH entry to a non-private address drops with one `AppLog.Warn` ([#221](https://github.com/idchrono/id-network/issues/221)). Unlike the policy keys these apply at connect, so a live session keeps the mode it connected with.
- `Transport` — the data-plane transport for the next connect (`udp` default; `"tcp"` only when set — see [node-agent](../../core/node-agent.md#data-plane-transport-udp--tcp-data-link)). Applies at CONNECT time only; the CLI's `--transport udp|tcp` overrides one run without touching the file. The file key is PascalCase; the `/api/routing` slot is `transport`.
- `Direct` — the LAN-direct data-plane lane (plan [lan-direct #178](../../core/node-agent.md#lan-direct-lane-plan-178)): missing = ON; only `"off"` lands in the file. Applies at CONNECT time; not exposed on `/api/routing` (settings + CLI only).
- `RouteMode` — **RETIRED** (the routing-mode selector was fully removed; every desktop connection is [full tunnel](full-tunnel.md)): ignored on load, written away on the next save.
- **Retired keys** — `ExitNodes` (with `Rules`/`Apps`/`Default`/`DomainGroupsOff`/`AppGroupsOff` and the pre-#119 `Groups`/`AppGroups` containers), `InternetFilter`, `LocalSubnets`, `AppRulesEnabled` / `DomainRulesEnabled` ([spec #283](https://github.com/idchrono/id-network/issues/283)): unknown keys — ignored on load, dropped by the next save, SILENTLY (losing old settings is policy, not an oversight, [#5](https://github.com/idchrono/id-network/issues/5)). The web API does NOT stay silent: a PUT naming one of them answers 400 BY NAME (see Behavior).

# Behavior

- **Seed row**: a missing file starts with the ONE row `ip 192.168.1.0/24 → local` and an unset default — "keep the LAN off the tunnel out of the box" (the `LocalSubnets` list's job, folded into the table; `DefaultLan` is its constant). An explicit empty `Rules: []` is respected ("route everything").
- **Upgrade from a pre-#283 file** ([#307](https://github.com/idchrono/id-network/issues/307)): the seed row is minted ONLY when the file is missing (or unreadable at startup — a corrupt file reseeds defaults; a hot reload keeps the last good state instead), never for a file that parses — an EXISTING `routing.json` without a `Rules` key reads as the empty table (`ReadRules(null)` → no rows). A profile whose file predates [#283](https://github.com/idchrono/id-network/issues/283) therefore loads, and after the next save persists, an EMPTY table: no seed row, no LAN bypass — its retired `LocalSubnets` list is dropped silently like the other retired keys, so the old `LocalSubnets` coverage ends at the upgrade. That is policy (no migrations, [#5](https://github.com/idchrono/id-network/issues/5); the silent load of [#283](https://github.com/idchrono/id-network/issues/283)), not an oversight. The user adds the LAN rows back as ordinary `ip → local` rows: CLI `idnet-client rules add ip 192.168.1.0/24 local` (grammar in the `rules` line under See also) or the SPA's Traffic rules table. Observed in the [#287](https://github.com/idchrono/id-network/issues/287) device verification (task 04 upgrade artifacts): upgraded profile → `no rules`; fresh profile → seed row present.
- **Hot reload**: a FileSystemWatcher (Changed/Created/Renamed — Renamed covers this store's own atomic tmp+move writes) debounces ~150 ms and re-reads; the shared compiled `RoutePolicy` is swapped in place (`Set`, fingerprint no-op inside) so live sessions see edits on their next packet — no reconnect. A corrupt/partial read keeps the last good state; memory is authoritative. Dropping a key on reload resets that slot to its default (a dropped `Default` falls back to auto).
- **`Changed` event** ([#172](https://github.com/idchrono/id-network/issues/172)): fires after a settled change — at the persist choke point (`PersistLocked`: every persisting setter, even when the disk write itself failed) and after a SUCCESSFUL hot reload; never at construction, never on a read that kept the last-good state. Our own atomic write is re-read like any external edit, so an in-process save normally fires the event TWICE — subscribers must be idempotent. Subscribers run on the mutating thread under the settings gate. `DesktopApp` subscribes for the [leak guard](leak-guard.md): the idle exit-target picker persists `Default` with NO session running — without this event nothing would re-check the guard until the next engine state change.
- **Validation at save** (`MergeRules(rules?, setDefault, defaultRaw)` — the web PUT's and the CLI's one write; everything validates before anything is written): row kinds and actions parse; matchers are non-empty and compile (domain regexes through the shared ReDoS-capped `MaxPatternLength` + compile check; CIDRs parse and canonicalize); the action/matcher matrix and the two order laws hold; ids are unique; one `app` row per app id (a second row for the same canonical app is rejected). Error wording is per-row `rule #N: …` (1-based), e.g. `rule #2: an ip row cannot send traffic to a gateway — ip rows go local or block`, `a “local” row must come before every flow row — the OS carves local routes before the tunnel, so this row would never win`, `a “block” row needs the tunnel as default — the refusal rides it; move the default off “local” or the block row out`. Node ids are not checked against a live mesh (the client may be offline) — an unknown id simply never matches at pick time; the policy treats it as no gateway and the pick falls to the Default.
- **Lenient load** (`ReadRules`): a bad hand-edited row drops with ONE `AppLog.Warn` naming it; a non-matching kind/action string, a non-regex domain, a broken CIDR — same; ids/paths trim, kinds/actions normalize to wire lowercase; a duplicate id or a second row for one app keeps the FIRST (warned); a row missing its id gets a minted one. Only WRITES reject.
- **Web API** `/api/routing` ([desktop-client](../../clients/desktop-client.md#the-local-web-api-token-gated)): `GET` → `{ rules: [{id,kind,match,action,nodeId?,enabled}], default? (omitted while auto), observeDns, dnsMode, dnsProviders, transport, systemDns?, appBlockReason }`. `PUT` per-key tri-state: `rules` present array replaces the whole table (`[]` clears, absent keeps; a row with `id: ""` gets a minted id), `default` present sets — `null`/`""` clears to auto — absent keeps; `observeDns`/`dnsMode`/`dnsProviders`/`transport` as before. Row `app` ids get `IClientPlatform.NormalizeAppId` before validation, and the platform-only refusals answer 400 `rule #N: …` — an `app → block` row where `AppBlockUnsupported` names why the host cannot enforce it (on the Linux kernel split: "the kernel split carries no per-flow identity, so an app “block” row cannot be enforced here" — [#285](https://github.com/idchrono/id-network/issues/285); the same refusal runs on a gated host as the interface default mirrors the exit-node gate's reason), an `app → local` row where the OS cannot reflect it (the exact HostApps reason), an app id starting with `/` where `AppPaths` is false. `appBlockReason` — always present in the GET, `null` where the row is accepted — is that reason surfaced for display: the SPA disables the `block` action on `app` rows with it as the hint, and `idnet-client rules add` fails with it (exit 1, nothing written); it is read-only, never a PUT key. **A PUT naming a retired key is refused BY NAME, not silently dropped** (a script must learn the replacement, not lose its write): `exitNodes is retired — the rules table (rows + default) is the routing policy now`, `localSubnets is retired — an “ip → local” row in the rules table is the LAN bypass now`, `internetFilter is retired — a “block” row in the rules table is the refusal now`, likewise the section switches and the old group keys. The Traffic rules panel folds the Default select into its ONE Save (AC4): a Save PUT carries `rules` always and `default` only when the select moved (dirty/discard cover both together), while the Connection page's target picker keeps writing the slot alone, immediately.
- **Dry-run check** `POST /api/routing/check` takes `{ rules: [draft rows], default?, app?, domain?, ip? }` — an UNSAVED working set; the rows are shape-checked (each error `{ index, message }`, `index` being the row index in the body as sent) and an `app → block` row on a gated host adds its own `{index, message}` with the block gate's reason — the dry run says what the save would say ([#285](https://github.com/idchrono/id-network/issues/285)), then the QUERY (any of app/domain/ip — the resolver answers with a name, the TUN with a packet, so any subset may be asked) is run over the VALID rows: `{ errors: [...], match: { rowIndex, action, nodeId } | null }`. With a query asked the match is always answered — `rowIndex: null` means no row matched and `action` carries the Default's word (`auto` | `local` | `block` | the node id). A test ip that is not an address is an `{index: -1}` error. Nothing is persisted. The UI's test box speaks the same verdicts (`row #3 → frankfurt`, `row #1 → this device (direct)`, `no row → block — refuse`).
- **Writes** go through the shared secret writer (`ServiceFiles.WriteSecretFile`): born 0600, atomic tmp+move, the state dir created 0700 ([#211](https://github.com/idchrono/id-network/issues/211), [secrets at rest](../../core/secrets-at-rest.md)) — external readers (CLI, hand edits) never see half-written files or a world-readable window.
- **Unknown keys** are ignored on load and dropped by the next write ([#5](https://github.com/idchrono/id-network/issues/5), no migrations): the #283 retired keys above, the retired scalar DoH-provider key beside `DnsMode`, the `direct-doh` mode name and `DnsProviders` spelling ([#135](https://github.com/idchrono/id-network/issues/135)/[#134](https://github.com/idchrono/id-network/issues/134)), `RouteMode` — all silent on disk; only the WEB layer refuses a retired name (see the PUT above).

# See also

- [Full tunnel](full-tunnel.md) — where the compiled table runs (the one walk per flow) · [exit-node domain routing](exit-node-domain-routing.md) — the domain rows' concept page · [domain capture mode](domain-capture-mode.md) — observation + `add-from-capture` feeding the table · [local exit node](local-exit-node.md) — what a session on the other end ignores.
- `rules` CLI: `list | add <kind> <match> <local|block|gateway[:node]> [--before id] | move | enable | disable | remove | default | test | observe | add-from-capture` ([desktop-client](../../clients/desktop-client.md)). The block gate travels to the CLI too ([#285](https://github.com/idchrono/id-network/issues/285)): `add app <id> block` on a gated host prints the platform's reason on stderr and exits 1 WITHOUT touching the store — the CLI reads it from the platform (`AppBlockUnsupported`), same as the API, since it writes the file directly and never validates over HTTP.
