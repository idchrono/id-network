---
type: Config
title: Routing settings store (routing.json)
description: Machine-local routing file — LAN-bypass subnets, the machine-wide DNS egress choice, the route mode (full | mesh; unknown stored values read as mesh, FullTunnel:false mesh mirror), the data-plane transport (udp/tcp), the per-app allowlist (Android packages / Linux desktop-ids) plus the exit-node block whose Default is the full-tunnel target; watcher-hot-reloaded into live sessions, memory authoritative.
tags: [client, config, storage]
status: stable
generated: { by: agent/claude-opus-5-5, at: 2026-10-27T09:32:50Z }
sources:
  - id: full-tunnel-plan
    resource: plans/features/full-tunnel-app-domain-rules.md
    title: Full tunnel with app and domain rules — two modes, keyless inference from FullTunnel only, unknown → mesh, Default = full-tunnel target
  - id: route-mode-plan
    resource: plans/archive/features/route-mode-selector.md
    title: Archived route mode selector plan — RouteMode key, mesh mirror, master switch retired
  - id: route-mode-type
    resource: src/IdNet.Client.Core/Storage/RouteMode.cs
    title: RouteMode enum + wire-name helpers
  - id: plan
    resource: plans/features/exit-rules-mandatory-groups-collapse.md
    title: Feature plan (mandatory group membership + collapsible UI groups)
  - id: cli
    resource: src/IdNet.Client.Core/Cli/ExitRulesCommand.cs
    title: exit-rules CLI (add/add-from-capture require --group; list marks legacy rows)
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
  - id: routing-api
    resource: src/IdNet.Client.Core/Web/Api/RoutingApi.cs
    title: GET/PUT /api/routing allowedApps slot (omitted while empty; present array replaces, [] clears)
  - id: app-split-plan
    resource: plans/archive/features/linux-per-app-split-tunnel.md
    title: Linux per-app tunnel selection — the allowlist slot now also drives Linux (desktop-ids)
---

# Purpose

Holds what shapes how THIS device routes traffic while connected but has no server-side meaning — deliberately NOT part of a profile (a saved *server* configuration). One JSON object at `~/.config/idnet/routing.json` next to profiles.json.

# Shape & semantics

```json
{ "LocalSubnets": ["192.168.1.0/24"], "AdvertisedSubnets": ["10.20.0.0/16"], "ExitRulesEnabled": false, "ObserveDns": true, "DnsMode": "system", "RouteMode": "mesh", "FullTunnel": false, "Transport": "tcp", "AllowedApps": ["org.mozilla.firefox"], "ExitNodes": { "Default": "<nodeIdHex>", "Groups": [{ "Name", "Gateway" }], "Rules": [{ "Id", "Pattern", "Gateway", "Group" }] } }
```

- `LocalSubnets` — CIDRs that bypass the tunnel (LAN, printer, NAS…). Missing/corrupt file reseeds to `192.168.1.0/24`; an explicit empty list is respected ("route everything").
- `AdvertisedSubnets` — CIDRs of physical LANs behind THIS device's exit node, advertised on registration so other clients route them here ([LAN access through an exit node](lan-subnet-access.md)). Validated at save by the shared LanCidr policy (explicit `a.b.c.d/prefix`, prefix ≥ 8, no overlay-space overlap); entries are canonicalized + deduped before persisting and one bad entry rejects the whole set. Missing/empty key is omitted from the file (`WhenWritingNull`) so pre-feature files keep their exact old shape; captured at connect time — an edit takes effect on the next re-registration.
- `ExitRulesEnabled` — the retired master switch for per-domain exit routing, replaced by the [route mode](route-modes.md). It is still round-tripped verbatim and read by nothing (it is no longer a route-mode inference input): the shared policy is always compiled, and every Full-tunnel session applies it. The web PUT still accepts `exitRulesEnabled`; the SPA no longer sends it.
- `ObserveDns` — capture-mode flag: DNS observation with zero rules ([domain capture mode](domain-capture-mode.md)). Missing key reads as OFF and an off value is omitted from the file (`WhenWritingNull`) so pre-feature files keep their exact old shape. Like the rules, it takes effect only in a Full-tunnel (non-exit-node) session.
- `DnsMode` + `DohProvider` — the machine-wide DNS egress choice ([client DNS modes](../system-dns/client-dns-modes.md)): where foreign-name lookups go — `system` (default; the OS resolvers untouched) or `direct-doh` (DoH out this machine's own connection) — and, for direct-doh, through which DoH provider (preset name or http(s) URL, `cloudflare` default). Moved out of the brief per-profile shape 2026-10-08 — one choice for every profile. Keys omitted while never set (pre-move files keep their shape); a removed mode name stored by an older build (`tunnel-doh`, `gateway`) or any unknown value reads as `system` on load and is rewritten to the canonical name on the next save. Unlike the policy keys these apply at CONNECT time only (no hot swap); the watcher still keeps memory honest after a hand edit.
- `RouteMode` — the [route mode](route-modes.md) for the next connect: `full | mesh`, trimmed and case-insensitive. `SetRouteMode` rejects the removed names `apps` / `domains` with `route mode '<x>' was removed — use full or mesh` and anything else with `unknown route mode '<x>' — use full or mesh`, writing nothing. It applies at CONNECT time only: there is no policy re-apply, and the watcher keeps memory honest.
  - `full` is always written as NO key, so fresh and pre-feature files keep their exact shape; `mesh` is written as `"mesh"` plus the `FullTunnel:false` mirror.
  - A file without the key infers from `FullTunnel` only: `false` → mesh, otherwise full. `RouteModeStored` is false only while a keyless file infers mesh (not yet frozen by a save).
  - A present but unknown value — including the removed `apps` / `domains` and garbage — reads as **mesh**, with one warning per distinct value (`routing.json: route mode '<x>' is no longer supported — reading it as mesh only; pick Full tunnel to route internet traffic`), on load and on watcher hot reload alike. The next save rewrites it canonically.
  - Switching modes never clears `AllowedApps`, rules, groups or the default.
- `FullTunnel` — since the route mode, a derived getter plus a downgrade mirror ([mesh-only mode](mesh-only-mode.md)). The getter reads `RouteMode != mesh`, and `MeshOnly => !FullTunnel`. Every save writes `false` in mesh only and drops the key otherwise, so an older build still reads mesh-only. `SetFullTunnel` stays as a shim with its old contract: `false` sets mesh; `true` sets full only when the mode is mesh and is a no-op otherwise. The Android legacy migration and the API's `fullTunnel` alias call it.
- `Transport` — the data-plane transport for the next connect (plan tcp-data-transport; see [node-agent](../../core/node-agent.md#data-plane-transport-udp--tcp-data-link)): missing = `udp` (default), `"tcp"` = carry all mesh traffic over one TCP data-link to the server (relay-only). Only an explicit tcp lands in the file — `SetTransport("udp")` removes the key (`WhenWritingNull`), so pre-feature files keep their exact shape; an invalid value on disk reads as udp. `SetTransport` accepts `udp`/`tcp` trimmed and case-insensitively, anything else is an error (`ParseTransport`/`TransportName` are the shared helpers; the getter returns Core's `DataTransport`). Applies at CONNECT time only; the CLI's `--transport udp|tcp` overrides it for one run without touching the file. Note the file key is PascalCase `Transport` like its siblings, while the `/api/routing` JSON slot is `transport`.
- `AllowedApps` — the per-app tunnel allowlist. It is **no longer Android-only**:
  - What it holds: Android package names, or on Linux **desktop-ids** (`org.mozilla.firefox`, `firefox_firefox`); Linux
    matching ignores a trailing `.desktop`.
  - Semantics: the list applies in the Full tunnel [route mode](route-modes.md), first in its
    [rule order](route-modes.md#the-rule-order-in-full-tunnel): a selected app's traffic always enters the tunnel, even to a
    domain whose rule says `local`. Mesh-only and exit-node sessions keep the list and ignore it: the platform providers
    (`DesktopApp.SessionAllowedApps`) return it only while the LIVE session runs Full tunnel. Android applies it only when the
    target is "this device" (a per-app VPN, `AppsOnlyVpn`); there an empty list with target "this device" runs the session
    mesh-only.
  - Edited in the web UI's Routing → Apps sub-tab (selected apps only, "+ add app" picker).
  - File shape: only a non-empty list lands in the file. `SetAllowedApps` trims, drops empties and dedupes in pick order, and an
    empty result removes the key (`WhenWritingNull`), so unrestricted files keep their exact pre-slot shape. A missing key reads
    as empty, and a hand edit that drops it clears the list. `Load`/`Save` and the legacy-profile seeding never drop a stored list.
  - Web surface: `allowedApps` on `GET/PUT /api/routing` (omitted while empty; a present array replaces, `[]` clears). The
    candidates come from `GET /api/apps` ([desktop-client](../../clients/desktop-client.md#the-local-web-api-token-gated)).
  - When it applies differs per platform. Android bakes it into the next `Establish()`, so every change waits for the next
    connect. On Linux ([per-app tunnel](../../clients/desktop-client.md#per-app-tunnel-linux)) turning the list on/off (empty ↔
    non-empty) applies at the next connect, but during a Full-tunnel session with a non-empty list the scope watcher
    re-reads the slot every ≤ 5 s, so edits reach the selected apps' new connections live.
  - Ignored in mesh-only and exit-node sessions, and on hosts without the capability (macOS, Windows, cgroup v1 Linux).
- `ExitNodes` — per-domain exit routing ([concept](exit-node-domain-routing.md)), applied in the Full tunnel [route mode](route-modes.md). `Default` is the Full-tunnel target for traffic that neither a selected app nor a rule claims: missing = auto (the first available exit-node), `"local"` = this device (direct), a node id = that node. The Connection-page target picker writes it (`exitNodes.default`: null = auto); the Routing page's Save no longer does. Omitted from the file entirely when neither default, groups nor rules are set, so pre-feature files keep their exact old shape (upgrade-safe both directions).
  - `Groups` — named rule groups: each is a label + ONE gateway owning an array of member patterns. Membership (`Rule.Group`) is MANDATORY — every rule must name a group (matching stays first-match-wins in flat file order, and the UI's canonical layout [G1][G2]… makes table top-to-bottom equal match priority); legacy ungrouped rows from pre-mandatory-group files stay persisted and are listed, but are NEVER applied. Missing key reads as no groups; an empty list serializes back to NO key (legacy shape preserved).
  - `Rule.Group` — MANDATORY membership ref naming a group, resolved case-insensitively at save time; every rule must carry one (a blank or unknown ref is rejected at save — see validation below). The rule's gateway is its group's pick (the UI writes the group header's gateway onto members on save) — groups add no new matching semantics.

# Behavior

- **Hot reload**: a FileSystemWatcher (Changed/Created/Renamed — Renamed covers this store's own atomic tmp+move writes) debounces ~150 ms and re-reads; the shared compiled `Policy` object is swapped in place so live sessions see edits on their next packet. A corrupt/partial read keeps the last good state — memory is authoritative.
- **Validation at save**: patterns non-empty, ≤ 512 chars (`MaxPatternLength`, ReDoS guard), compilable — the per-pattern check is `ValidatePattern` (trimmed; returns the bare message, `Validate` prefixes `rule #N: `), shared with the web API's dry-run `POST /api/routing/check`, which reports these errors per index for an UNSAVED working set and, given a test domain, the winning rule/gateway/candidates without persisting anything ([desktop-client](../../clients/desktop-client.md#the-local-web-api-token-gated)); gateways non-empty. Node ids are not checked against a live mesh (the client may be offline) — an unknown id simply never matches at pick time. Group names must be non-empty, ≤ 64 chars (`MaxGroupNameLength`) and unique case-insensitively; group gateways follow the same non-empty rule as every other exit-node id; membership is MANDATORY on every write path (web PUT via `MergeExitBlock`, CLI `add`/`add-from-capture`, bulk add) — every rule must carry a non-empty group ref that resolves case-insensitively to an existing group: a rule with no group is rejected with `rule #N: the group is required (rules without a group are not applied)` and one naming an unknown group with `rule #N: unknown group '<name>'` — so removing a group while members still reference it is rejected until the members are gone (the web delete-group deletes its members together with the group). Bulk `AddExitRules(gateway, patterns, groupName)` validates ALL patterns first (one bad regex rejects the whole batch — nothing half-persisted) and skips already-present patterns verbatim, so re-running it is a no-op success. `SetDns(dnsMode?, dohProvider?)` merges per slot (null keeps, a present value replaces, a blank provider resets to the default preset) and validates BOTH inputs before writing — a strict `ClientDnsModes.TryParse` for the mode (only `direct-doh`/`system` are accepted; a removed name such as `gateway` is rejected with `unknown DNS mode '<name>' — use direct-doh or system`), `DohProviders.Resolve` for the provider — so a rejected edit changes nothing.
- **Tri-state exit-block writes**: `SetExitNodes` bulk-replaces; `MergeExitBlock(setDefault, defaultGateway, rules?, groups?)` merges under ONE lock acquisition — each non-null argument replaces its slot, null keeps the stored value, and validation runs on the MERGED result (so a dangling ref introduced by any combination of slots is caught before anything reaches disk or the live policy). The web PUT maps JSON key PRESENCE onto this: absent = keep, present = replace/clear — which also means two overlapping partial saves from different tabs cannot clobber each other's untouched slots. `advertisedSubnets` follows the same per-key tri-state (present array replaces; an empty list clears) and is validated BEFORE any exit-block slot in the body is applied, and `dnsMode`/`dohProvider`/`routeMode`/`fullTunnel`/`transport` ride the same present-sets/absent-keeps contract with their validation grouped with the other 400-capable slots (a non-string, removed (`apps`/`domains`) or unknown `routeMode`, a non-bool `fullTunnel`, or a `transport` that is not the string `udp`/`tcp`, is a 400 like any wrong-typed slot; `routeMode` wins over the `fullTunnel` alias when both are present; none of them triggers a policy re-apply) — so no rejected PUT ever leaves a partial save.
- **Writes** are atomic tmp+move with mode 0600 on Unix, so external readers (CLI, hand edits) never see half-written files.
- Static `Load`/`Save` preserve whatever DNS keys, route mode, full-tunnel mirror, transport and exit block are already on disk (a migration must never flip a stored mesh-only choice back to full tunnel, drop a stored route mode, nor flip a stored tcp back to udp); first-start migration (`SeedFromLegacyProfiles`) rescues per-profile `LocalSubnets` (union across profiles) and the per-profile `DnsMode`/`DohProvider` of 24f9267-era files (the ACTIVE profile's choice wins, else the first profile carrying them) from a pre-move profiles.json without clobbering configured values — an existing routing file only ever GAINS missing DNS keys.
