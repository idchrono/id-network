---
type: Config
title: Routing settings store (routing.json)
description: Machine-local routing file — LAN-bypass subnets plus the exit-node block; watcher-hot-reloaded into live sessions, memory authoritative.
tags: [client, config, storage]
status: stable
generated: { by: agent/Qwen3.8-27B-BF16, at: 2026-10-05T04:03:59Z }
sources:
  - id: store
    resource: src/IdNet.Client.Core/Storage/RoutingSettings.cs
    title: Store implementation (watcher, validation, atomic writes)
  - id: endpoints
    resource: src/IdNet.Client.Core/Web/RoutingEndpoints.cs
    title: /api/routing surface (+ observeDns field)
---

# Purpose

Holds what shapes how THIS device routes traffic while connected but has no server-side meaning — deliberately NOT part of a profile (a saved *server* configuration). One JSON object at `~/.config/idnet/routing.json` next to profiles.json.

# Shape & semantics

```json
{ "LocalSubnets": ["192.168.1.0/24"], "ExitRulesEnabled": false, "ObserveDns": true, "ExitNodes": { "Default": "<nodeIdHex>", "Rules": [{ "Id", "Pattern", "Gateway" }] } }
```

- `LocalSubnets` — CIDRs that bypass the tunnel (LAN, printer, NAS…). Missing/corrupt file reseeds to `192.168.1.0/24`; an explicit empty list is respected ("route everything").
- `ExitRulesEnabled` — master switch for per-domain exit routing; a missing key reads as ON so pre-toggle files keep working. Off keeps the block but empties the shared policy (see [concept](/knowledge/client/exit-node-domain-routing.md)).
- `ObserveDns` — capture-mode flag: DNS observation with zero rules ([domain capture mode](/knowledge/client/domain-capture-mode.md)). Missing key reads as OFF and an off value is omitted from the file (`WhenWritingNull`) so pre-feature files keep their exact old shape. Master switch still outranks it (off ⇒ no observation at all).
- `ExitNodes` — per-domain exit routing ([concept](/knowledge/client/exit-node-domain-routing.md)). Omitted from the file entirely when neither default nor rules are set, so pre-feature files keep their exact old shape (upgrade-safe both directions).

# Behavior

- **Hot reload**: a FileSystemWatcher (Changed/Created/Renamed — Renamed covers this store's own atomic tmp+move writes) debounces ~150 ms and re-reads; the shared compiled `Policy` object is swapped in place so live sessions see edits on their next packet. A corrupt/partial read keeps the last good state — memory is authoritative.
- **Validation at save**: patterns non-empty, ≤ 512 chars (`MaxPatternLength`, ReDoS guard), compilable; gateways non-empty. Node ids are not checked against a live mesh (the client may be offline) — an unknown id simply never matches at pick time. Bulk `AddExitRules(gateway, patterns)` validates ALL patterns first (one bad regex rejects the whole batch — nothing half-persisted) and skips already-present patterns verbatim, so re-running it is a no-op success.
- **Writes** are atomic tmp+move with mode 0600 on Unix, so external readers (CLI, hand edits) never see half-written files.
- Static `Load`/`Save` preserve whatever exit block is already on disk; first-start migration (`SeedFromLegacyProfiles`) rescues per-profile `LocalSubnets` from pre-move profiles.json without clobbering a configured policy.
