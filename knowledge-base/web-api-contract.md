# Web management API — contract (T0)

**Status: implemented** (`serve --web`, tracks B/T3–T5) and **pinned**. This file is the wire shape of the web UI ↔
server interface; the C# side of the same contract lives in
[`src/IdNet.Core/Registry.cs`](../src/IdNet.Core/Registry.cs) (`INetworkRegistry`, `INetworkAdmin`,
`IDeviceDirectory`). **Change both together or not at all** — parallel tracks build against these shapes and mock them
with `InMemoryNetworkRegistry`.

Serialization: System.Text.Json, camelCase property names, null properties omitted. The records in Registry.cs are the
DTOs — endpoints serialize them directly, no extra wrapper types.

## Auth & transport

- Plain HTTP (no TLS) bound to **127.0.0.1 by default**; exposing it on a public interface is an explicit operator
  choice and requires a token.
- Every request must send `Authorization: Bearer <admin-token>` when a token is configured (serve flag/env — T3).
  Missing/bad token → `401`. **SSE exception:** `EventSource` cannot set headers, so `GET /api/events` also accepts
  `?token=<admin-token>` (checked in constant time); the Bearer header still works there too.
- Errors are always JSON: `{ "error": "<human-readable message>" }` with the status code carrying the class.

## Endpoints

### GET /api/networks

Source: `INetworkRegistry.GetNetworks()` (configured networks, including empty ones).

```json
{ "networks": [ { "networkId": "default", "name": "Default", "subnet": "100.64.0.0/16" } ] }
```

### POST /api/networks — create (INetworkAdmin.Create)

Request `{ "name": "home-net" }`. Id, subnet and PSK are allocated server-side; the id is a slug of the name
(`NetworkInfo.IsSafeLabel` rules: lowercase `a-z0-9-`, 1..32 chars). Duplicate/invalid → `400`/`409`.

Response `201`: `{ "network": { "networkId": "home-net", "name": "home-net", "subnet": "100.64.1.0/24" } }`

The PSK is **never** returned here — it leaves the server only inside an invite config (below).

### PATCH /api/networks/{id} — rename (INetworkAdmin.Rename)

Request `{ "name": "renamed" }`. Renaming does not change `networkId` (DNS labels for networks stay stable).
Subnet is immutable while a network exists. Unknown id → `404`. Response: updated `NetworkInfo`.

### DELETE /api/networks/{id} — delete config (INetworkAdmin.Delete)

Unknown → `404`; the implicit `"default"` network refuses with `409`. Live members are disconnected by server-side
wiring (T1). Response `204` empty.

### GET /api/networks/{id}/devices

Source: `INetworkRegistry.GetDevices(id)`. Unknown id → `404`. The implementation lists members with a live control
registration (the presence-reaped view of "online"); a device's `name` is its **effective DNS name** — the sanitized
registration name, suffixed with a short node id when two devices in the network share one — i.e. exactly the label
that resolves as `<name>.<networkId>.idnet`.

```json
{ "devices": [ {
    "nodeIdHex": "9f2b…",
    "name": "alice-laptop",
    "overlayIp": "100.64.1.2",
    "online": true,
    "lastSeenUtc": "2026-09-16T04:40:00Z",
    "publicEndpoint": "203.0.113.7:51234",
    "gateway": false,
    "clientVersion": "2026.09.16.044000"
} ] }
```

### POST /api/networks/{id}/invite — add-device config (INetworkAdmin.CreateDeviceConfig)

Request `{ "deviceName": "phone", "serverHost": "vps.example.com", "stealth": false }` — `serverHost` optional
(defaults to the request's `Host`), `stealth` optional (default `false`, toggles anti-DPI obfuscation in the
generated config). `deviceName` must satisfy `NetworkInfo.IsSafeLabel` — it becomes the device's DNS label; invalid →
`400`.

Response `200 application/json`: a ready [ClientConfig](../src/IdNet.Core/ClientConfig.cs) (same shape as
`idnet gen-config`). The config carries the network's PSK and, when the server hosts multiple networks
(`serve --networks`, T2 store), an optional `"network"` field so the client selects its network at register time; a
legacy single-PSK `serve` (the `SingleNetworkRegistry` bridge) omits it — such invites are valid for the default
network only. **Contains the network PSK — sensitive: never log, never cache in proxies.** The UI offers it as file
download / QR for Android import.

### GET /api/events — presence stream (SSE)

Bridges `INetworkRegistry.PresenceChanged`. One event type now, extensible later:

```
event: presence
data: {"joined":true,"networkId":"home-net","nodeIdHex":"9f2b…","name":"alice-laptop","overlayIp":"100.64.1.2"}
```

The stream opens with a `: connected` comment line (flushed immediately so clients observe the stream as open before
the first data), then a `: ping` comment line every 15 s to keep proxies from buffering the stream open-but-idle.
Clients treat events as cache invalidation: on any `presence` event, refetch that network's devices (the payload is
enough for a toast meanwhile).

## Endpoint → interface map (for track B wiring)

| endpoint | method behind it |
|---|---|
| GET /api/networks, GET …/{id}, GET …/{id}/devices | `INetworkRegistry` |
| POST/PATCH/DELETE /api/networks…, POST …/{id}/invite | `INetworkAdmin` (T2 storage) |
| GET /api/events | `INetworkRegistry.PresenceChanged` |

## DNS note (track C) — implemented (T6/T7)

DNS-by-name is **not** part of this HTTP API — it consumes `IDeviceDirectory.TryResolve(networkId, deviceName)` and
answers `<device>.<networkId>.idnet → overlay IP` from `serve --dns` (UDP :53) or `serve --dns-port PORT`.
Semantics:

- Case-insensitive on both the device name and the network label; the device-name part may be dotted
  (`alice.pc.work.idnet` finds the registered `alice-pc`) — both sides match through the same normalization
  (`DnsServer.NormalizeName`: lowercase, non-alphanumerics → `-`, ≤ 63 chars).
- A/AAAA in zone: A → the member's overlay IP (TTL 5 s); AAAA and other types → NOERROR with no answer (IPv4-only
  overlay). Unknown name or network → NXDOMAIN.
- **Collisions**: the server suffixes the later joiner's directory name with a short node id at registration
  (`dual`, `dual-a1b2c3`) — both stay resolvable, and the web UI shows the resolvable label.
- **Offline = NXDOMAIN** (the lease may already be reused).
- Names outside `*.idnet` → **REFUSED** (not NXDOMAIN), so resolvers that list the idnet server first fall through
  to the next configured nameserver; there is no upstream forwarding in this MVP.
