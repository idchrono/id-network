---
type: Config
title: Routing settings store (routing.json)
description: Machine-local routing file — LAN-bypass subnets, the machine-wide DNS egress choice, the full-tunnel/mesh-only connect choice, the data-plane transport (udp/tcp) plus the exit-node block; watcher-hot-reloaded into live sessions, memory authoritative.
tags: [client, config, storage]
status: stable
generated: { by: agent/claude-opus-5-5, at: 2026-10-15T12:00:00Z }
sources:
  - id: store
    resource: src/IdNet.Client.Core/Storage/RoutingSettings.cs
    title: Store implementation (watcher, validation, atomic writes)
  - id: cidr
    resource: src/IdNet.Core/Protocol/LanCidr.cs
    title: Advertised-subnet CIDR policy shared with server + client route builder
  - id: providers
    resource: src/IdNet.Client.Core/Storage/DohProviders.cs
    title: DoH provider preset table behind the DohProvider key's validation
  - id: endpoints
    resource: src/IdNet.Client.Core/Web/RoutingEndpoints.cs
    title: /api/routing surface (+ observeDns/dnsMode/dohProvider/fullTunnel/transport fields + per-key tri-state PUT body) + the POST /api/routing/check dry run
---

# Purpose

Holds what shapes how THIS device routes traffic while connected but has no server-side meaning — deliberately NOT part of a profile (a saved *server* configuration). One JSON object at `~/.config/idnet/routing.json` next to profiles.json.

# Shape & semantics

```json
{ "LocalSubnets": ["192.168.1.0/24"], "AdvertisedSubnets": ["10.20.0.0/16"], "ExitRulesEnabled": false, "ObserveDns": true, "DnsMode": "direct-doh", "DohProvider": "cloudflare", "FullTunnel": false, "Transport": "tcp", "ExitNodes": { "Default": "<nodeIdHex>", "Groups": [{ "Name", "Gateway" }], "Rules": [{ "Id", "Pattern", "Gateway", "Group"? }] } }
```

- `LocalSubnets` — CIDRs that bypass the tunnel (LAN, printer, NAS…). Missing/corrupt file reseeds to `192.168.1.0/24`; an explicit empty list is respected ("route everything").
- `AdvertisedSubnets` — CIDRs of physical LANs behind THIS device's exit node, advertised on registration so other clients route them here ([LAN access through an exit node](lan-subnet-access.md)). Validated at save by the shared LanCidr policy (explicit `a.b.c.d/prefix`, prefix ≥ 8, no overlay-space overlap); entries are canonicalized + deduped before persisting and one bad entry rejects the whole set. Missing/empty key is omitted from the file (`WhenWritingNull`) so pre-feature files keep their exact old shape; captured at connect time — an edit takes effect on the next re-registration.
- `ExitRulesEnabled` — master switch for per-domain exit routing; a missing key reads as ON so pre-toggle files keep working. Off keeps the block but empties the shared policy (see [concept](exit-node-domain-routing.md)).
- `ObserveDns` — capture-mode flag: DNS observation with zero rules ([domain capture mode](domain-capture-mode.md)). Missing key reads as OFF and an off value is omitted from the file (`WhenWritingNull`) so pre-feature files keep their exact old shape. Master switch still outranks it (off ⇒ no observation at all).
- `DnsMode` + `DohProvider` — the machine-wide DNS egress choice ([client DNS modes](../system-dns/client-dns-modes.md)): where foreign-name lookups go (`direct-doh` default / `tunnel-doh` / `gateway`) and through which DoH provider (preset name or http(s) URL, `cloudflare` default). Moved out of the brief per-profile shape 2026-10-08 — one choice for every profile. Keys omitted while never set (pre-move files keep their shape); unknown values normalize to the defaults on load. Unlike the policy keys these apply at CONNECT time only (no hot swap); the watcher still keeps memory honest after a hand edit.
- `FullTunnel` — the connect-mode choice ([mesh-only mode](mesh-only-mode.md)): missing/`true` = full tunnel (the historical behavior, every connection routes all traffic through the mesh's exit node), `false` = mesh-only (`MeshOnly => !FullTunnel` — join the mesh with zero host footprint, peers reachable by overlay IP only). Only an explicit OFF lands in the file (`SetFullTunnel(true)` removes the key via `WhenWritingNull`), so a machine that never unticks keeps the exact pre-feature shape and a hand edit that drops the key resets to full tunnel at the next connect. Like the DNS keys this applies at CONNECT time only — no policy re-apply; the watcher keeps memory honest.
- `Transport` — the data-plane transport for the next connect (plan tcp-data-transport; see [node-agent](../../core/node-agent.md#data-plane-transport-udp--tcp-data-link)): missing = `udp` (default), `"tcp"` = carry all mesh traffic over one TCP data-link to the server (relay-only). Only an explicit tcp lands in the file — `SetTransport("udp")` removes the key (`WhenWritingNull`), so pre-feature files keep their exact shape; an invalid value on disk reads as udp. `SetTransport` accepts `udp`/`tcp` trimmed and case-insensitively, anything else is an error (`ParseTransport`/`TransportName` are the shared helpers; the getter returns Core's `DataTransport`). Applies at CONNECT time only; the CLI's `--transport udp|tcp` overrides it for one run without touching the file. Note the file key is PascalCase `Transport` like its siblings, while the `/api/routing` JSON slot is `transport`.
- `ExitNodes` — per-domain exit routing ([concept](exit-node-domain-routing.md)). Omitted from the file entirely when neither default, groups nor rules are set, so pre-feature files keep their exact old shape (upgrade-safe both directions).
  - `Groups` — named rule groups: each is a label + ONE gateway owning an array of member patterns. Membership (`Rule.Group`) is organizational only — matching stays first-match-wins in flat file order, but the UI's canonical layout ([G1][G2]…[ungrouped last]) makes table top-to-bottom equal match priority. Missing key reads as no groups; an empty list serializes back to NO key (legacy shape preserved).
  - `Rule.Group` — optional membership ref naming a group, resolved case-insensitively at save time; blank normalizes away so the file never carries an empty `"Group"` key. A rule's own gateway still applies (the UI resolves it from its group on save) — groups add no new matching semantics.

# Behavior

- **Hot reload**: a FileSystemWatcher (Changed/Created/Renamed — Renamed covers this store's own atomic tmp+move writes) debounces ~150 ms and re-reads; the shared compiled `Policy` object is swapped in place so live sessions see edits on their next packet. A corrupt/partial read keeps the last good state — memory is authoritative.
- **Validation at save**: patterns non-empty, ≤ 512 chars (`MaxPatternLength`, ReDoS guard), compilable — the per-pattern check is `ValidatePattern` (trimmed; returns the bare message, `Validate` prefixes `rule #N: `), shared with the web API's dry-run `POST /api/routing/check`, which reports these errors per index for an UNSAVED working set and, given a test domain, the winning rule/gateway/candidates without persisting anything ([desktop-client](../../clients/desktop-client.md#the-local-web-api-token-gated)); gateways non-empty. Node ids are not checked against a live mesh (the client may be offline) — an unknown id simply never matches at pick time. Group names must be non-empty, ≤ 64 chars (`MaxGroupNameLength`) and unique case-insensitively; group gateways follow the same non-empty rule as every other exit-node id; every rule's optional membership ref must resolve to a present group (case-insensitive) — so clearing groups while members still reference one is rejected until they are demoted. Bulk `AddExitRules(gateway, patterns)` validates ALL patterns first (one bad regex rejects the whole batch — nothing half-persisted) and skips already-present patterns verbatim, so re-running it is a no-op success. `SetDns(dnsMode?, dohProvider?)` merges per slot (null keeps, a present value replaces, a blank provider resets to the default preset) and validates BOTH inputs before writing — a strict `ClientDnsModes.TryParse` for the mode, `DohProviders.Resolve` for the provider — so a rejected edit changes nothing.
- **Tri-state exit-block writes**: `SetExitNodes` bulk-replaces; `MergeExitBlock(setDefault, defaultGateway, rules?, groups?)` merges under ONE lock acquisition — each non-null argument replaces its slot, null keeps the stored value, and validation runs on the MERGED result (so a dangling ref introduced by any combination of slots is caught before anything reaches disk or the live policy). The web PUT maps JSON key PRESENCE onto this: absent = keep, present = replace/clear — which also means two overlapping partial saves from different tabs cannot clobber each other's untouched slots. `advertisedSubnets` follows the same per-key tri-state (present array replaces; an empty list clears) and is validated BEFORE any exit-block slot in the body is applied, and `dnsMode`/`dohProvider`/`fullTunnel`/`transport` ride the same present-sets/absent-keeps contract with their validation grouped with the other 400-capable slots (a non-bool `fullTunnel`, or a `transport` that is not the string `udp`/`tcp`, is a 400 like any wrong-typed slot; `transport` is written last and triggers no policy re-apply) — so no rejected PUT ever leaves a partial save.
- **Writes** are atomic tmp+move with mode 0600 on Unix, so external readers (CLI, hand edits) never see half-written files.
- Static `Load`/`Save` preserve whatever DNS keys, full-tunnel choice, transport and exit block are already on disk (a migration must never flip a stored mesh-only choice back to full tunnel, nor a stored tcp back to udp); first-start migration (`SeedFromLegacyProfiles`) rescues per-profile `LocalSubnets` (union across profiles) and the per-profile `DnsMode`/`DohProvider` of 24f9267-era files (the ACTIVE profile's choice wins, else the first profile carrying them) from a pre-move profiles.json without clobbering configured values — an existing routing file only ever GAINS missing DNS keys.
