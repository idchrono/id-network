---
type: Reference
title: Web management API contract
description: REST/SSE JSON shapes for the server web UI, client CRUD, join links, backups, release downloads, and DNS-by-name semantics.
tags: [api, web-ui, rest, sse]
status: stable
generated: { by: agent/opencode-qwen3.8-flash-next, at: 2026-10-15T16:33:07Z }
---

# Web management API — contract (T0)

**Status: implemented** (`serve --web`, tracks B/T3–T5) and **pinned**. This file is the wire shape of the web UI ↔
server interface; the C# side of the same contract lives in
[`src/IdNet.Core/Coordination/Registry.cs`](../../src/IdNet.Core/Coordination/Registry.cs) (`INetworkRegistry`, `INetworkAdmin`,
`IDeviceDirectory`). **Change both together or not at all** — parallel tracks build against these shapes and mock them
with `InMemoryNetworkRegistry`.

Serialization: System.Text.Json, camelCase property names, null properties omitted. The records in Registry.cs are the
DTOs — endpoints serialize them directly, no extra wrapper types.

## Auth & transport

- Plain HTTP (no TLS), bound to **127.0.0.1** — and, with the exit node active, also to the gateway's **overlay IP**
  (reachable by mesh members over the overlay). It is never bound to a public interface (the bind address is not
  configurable); the token still guards it.
- Every request must send `Authorization: Bearer <admin-token>` when a token is configured (serve flag/env — T3).
  Missing/bad token → `401`. **SSE exception:** `EventSource` cannot set headers, so `GET /api/events` also accepts
  `?token=<admin-token>` (checked in constant time); the Bearer header still works there too.
- **Join endpoints are public**: `GET /join/{token}` and `GET /join/{token}/config` take **no** Bearer token — the
  token in the URL is the credential (single-use, 10-min TTL). Bearer is not accepted on them.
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
    "clientVersion": "2026.09.16.044000",
    "transport": "udp"
} ] }
```

`transport` (`DeviceStatus.Transport`, plan tcp-data-transport) is the member's effective data-plane transport: `"tcp"`
while a TCP data-link is bound on the server, else `"udp"` (see [server.md](server.md#tcp-data-links)). A tcp member has
no observed UDP endpoint, so its `publicEndpoint` is omitted.

### POST /api/networks/{id}/clients — add device (IClientAdmin.CreateClient)

Clients are created ONLY through the web UI (plan SPLIT T6) — the old `POST …/invite` endpoint and the CLI
`gen-config` are removed.

Request `{ "name": "office-phone", "stealth": false }` — `stealth` optional (default `false`,
toggles anti-DPI obfuscation in the generated config). `name` must satisfy `NetworkInfo.IsSafeLabel` — it becomes the
device's DNS label and is unique among ACTIVE clients of the network; invalid → `400`, duplicate → `409`, unknown
network → `404`.
There is **no `serverHost` field** (plan auto-server-address): the address the device dials is the server's own
auto-detected WAN address (`GET /api/server/address` below), with the request's `Host` header only as a last resort —
old clients/UIs sending the field are ignored. (Plan server-controlled-dns: the old `dns` body field is gone — clients
no longer carry resolver settings; a stray `dns` key in the request is ignored like any unknown property.)

Response `201 application/json` — a **one-time join link**, not the config (the private key never reaches the admin
UI or the clipboard anymore):

```json
{
  "client": { "clientId": "c-9f2b7c", "name": "office-phone", "networkId": "default" },
  "joinLink": "http://203.0.113.7:8787/join/AbC…",
  "joinExpiresAtUtc": "2026-09-21T03:41:00Z"
}
```

The link is built server-side: `{request-scheme}://{serverHost}:{web-port}/join/{token}` (same address resolution
as the config — the auto-detected WAN address, request `Host` as last resort — and the resolved web listen port).
The UI shows it
with a QR code and a live expiry countdown. The config itself (a ready [ClientConfig](../../src/IdNet.Core/Coordination/ClientConfig.cs)
carrying the client's **server-generated X25519 private node key** `nodeKeyHex`, the **network's shared PSK**
`pskHex`, `clientId`, `network`, `name`, `server`/ports, `stealth`) now leaves the server only through
`GET /join/{token}/config` below — **the link is a bearer credential: never log it, never cache it in proxies.**
The server stores a record (node key fingerprint: `nodeIdHex` + `pubKeyHex`, no secrets) in clients.json; the client
registers later with a MAC under the network PSK bound to `(network, nodeId, pubkey)`, so a leaked config
compromises exactly that device and can be revoked (below).

The token is 16 random bytes (base64url, 22 chars), **single-use** (atomic redemption), **valid 10 minutes**
(injectable; not persisted — a server restart drops all pending links), capped at 1000 pending, and revoked clients
are rejected at redemption. An expired/used link is gone — no re-issue (revoke the device, add it again).

### GET /api/server/address — the auto-detected WAN address (admin)

The server's best-known public IPv4 — the address stamped into new client configs and join links (plan
auto-server-address), so the operator never types the server's public address. Resolution order:
1. **pin** — `--public-ip` / `IDNET_PUBLIC_IP`; always wins (the escape hatch for VPN / CGNAT / multiple-egress
   setups, where auto-detection cannot work — a pin may be any IPv4, including a CGNAT one);
2. **http** — an IP-echo probe (`https://ifconfig.me/ip`, fallback `https://api.ipify.org`) at startup, refreshed
   ~every 10 min (a dynamic WAN IP follows along; a failed refresh keeps the stale value);
3. **observed** — the UDP source of a client datagram as seen by the server (by definition the endpoint clients
   dial), accepted only as a public IPv4 (LAN / Docker-bridge / loopback / link-local / CGNAT are filtered) and only
   while nothing better is known.

```json
{ "host": "203.0.113.7", "source": "http" }
```

`source` is `pin` | `http` | `observed`; when nothing is detected, `host` is **absent** (null-omission convention)
and `source` is `none` — the POST above then falls back to the request's `Host` header and the UI shows a yellow
warning. Unauthenticated → `401`. Changes (detection completing, a new egress IP) are pushed live as an `address`
event on `GET /api/events`.

### GET /api/server/mesh — self-node status (admin)

Source: the task-02 `SelfNodeState` holder + this host's live mesh bind (`WebServer.MeshPortSnapshot`). Whether the
server's embedded self-node is on the mesh and where its admin UI answers (plan server-mesh-web-ui):

```json
{ "state": "up", "overlayIp": "100.64.0.x", "port": 8787 }
```

`state` is `up` | `starting` | `disabled`; `overlayIp` and `port` are present **only while up** (null-omission
convention) — a starting/disabled node has no serving address, and the mesh listener binds only after registration.
The UI's "Mesh access" card renders this; same token gate as every other `/api` route (`401` without it).

### GET /join/{token} — join page (public)

Serves the embedded `static/join.html` verbatim — a React/Vite single-file build (sources in `src/IdNet.Server/Web/ui`,
committed into `Web/static`; C# no longer substitutes templates, the page reads its own token client-side from
`location.pathname`). **No admin auth, no config content** — the
page only offers "Open in idnet app" (`idnet://join?url=<origin>/join/<token>/config`, built client-side from
`location.origin` so reverse-proxied hosts work), "Download config (.json)" (an `<a href="…/config" download>`) and
"Copy link". `Cache-Control: no-store`. Viewing the page does **not** consume the token. `404` for an unknown token.

### GET /join/{token}/config — deliver the config (public)

`200 application/json`: the full `ClientConfig` JSON, `Cache-Control: no-store`,
`Content-Disposition: attachment; filename="idnet-<name>.json"`. **Consumes the token atomically** — the second
request (or any request after the first) gets `404`, as do unknown/expired tokens and clients revoked since the
link was minted. `404 { "error": … }` otherwise. The token in the URL is the credential: **no Bearer is accepted**
on either `/join/…` route, and the token is never logged.

Clients import via `ClientConfig.FetchAsync(url)` (Core): it normalizes a bare page link (`/join/<token>` →
`/join/<token>/config`) and maps `404` to "join link is expired, already used, or unknown — generate a new one in
the server web ui". A new client pointed at an old server gets the same `404` — the error reads as a hint to update
the server or import a config file.

### GET /api/networks/{id}/clients — configured clients (IClientAdmin.GetClients + live presence)

Source: `IClientAdmin.GetClients(id)` (clients.json, secrets stripped) merged with
`INetworkRegistry.GetDevices(id)` (live presence, joined by `nodeIdHex`). Unknown id → `404`. Revoked clients stay
listed (audit) with `revoked: true` and no live fields.

```json
{ "clients": [ {
    "clientId": "c-9f2b7c",
    "name": "office-phone",
    "networkId": "default",
    "online": true,
    "overlayIp": "100.65.1.4",
    "lastSeenUtc": "2026-09-16T04:40:00Z",
    "createdAtUtc": "2026-09-15T18:02:11Z",
    "revoked": false,
    "clientVersion": "2026.09.16.044000",
    "gateway": false,
    "transport": "tcp"
} ] }
```

`online`/`overlayIp`/`lastSeenUtc`/`clientVersion`/`gateway`/`transport` come from the live session (false/""/omitted while
offline); `createdAtUtc`/`revoked` come from the stored record. `gateway: true` marks an exit node. `transport`
(`ClientStatus.Transport`, plan tcp-data-transport) is `"udp"` or `"tcp"` for an ONLINE row — the effective data-plane
transport, `"tcp"` while a TCP data-link is bound — and is null/omitted for offline rows. The admin SPA's clients table
(`components/ClientsTable.tsx`) shows a small `tcp` badge next to the name of an online tcp row (udp rows show none). SSE
`presence` events carry no transport — the UI refetches the clients list on each event.

### DELETE /api/networks/{id}/clients/{clientId} — revoke (IClientAdmin.RevokeClient)

Marks the record revoked and evicts the live session (the server closes the control connection and broadcasts
`PeerLeft`). Idempotent. Unknown id → `404`. Response `204` empty. A revoked client's config stops working: its next
(re)registration is refused with `client revoked`.

### GET /api/dns — DNS state (plan server-controlled-dns)

The mesh's DNS is server-global and configured only here. `503` when the server was built without the DNS wiring
(test-only). Response — nulls omitted as usual:

```json
{
  "settings":  { "enabled": true, "port": 53, "useDoh": true, "dohUrl": "https://cloudflare-dns.com/dns-query" },
  "endpoint":  { "ip": "100.64.0.1", "port": 53 },
  "warnings":  [],
  "counters":  { "queries": 1234, "answeredLocal": 42, "forwarded": 1190, "failed": 2 },
  "doh":       { "errorCount": 0 },
  "lastError": null
}
```

- `settings` — the persisted `dns.json` values (`DnsSettings`; `plainUpstream?` appears when set).
- `endpoint` — the value delivered to members: non-null only while the listener runs **and** a gateway is
  registered in the default network (its overlay IP + the listen port); omitted otherwise.
- `warnings` — human-readable advisories (e.g. "enabled but the listener is not running", "running but no endpoint
  is served — no gateway is registered").
- `counters` / `doh` / `lastError` — live listener stats; `doh` carries the upstream provider's error state
  (`lastErrorAtUtc?`, `errorCount`, `lastErrorMessage?`), omitted while not running or DoH is off.

### PUT /api/dns — save + apply at runtime

Request body = the `settings` shape (full replace):

```json
{ "enabled": true, "port": 53, "useDoh": true, "dohUrl": "https://dns.google/dns-query", "plainUpstream": "1.1.1.1" }
```

Validation → `400`: `port` outside 1..65535; `useDoh: true` with a non-absolute/non-`https://` `dohUrl`;
`plainUpstream` not an IPv4 `ip[:port]` (port defaults to 53; the message says what was wrong). The settings are
**persisted first**, then the listener is (re)built; a bind failure (port in use, not root for 53) → `409` with the
reason — the settings stay saved, the listener is down until the port is fixed. On success the new endpoint is
pushed to the members as a `DnsPolicy` and the response is the updated state (GET shape).

### Backups — the in-server backup service (plan container-deploy)

The server snapshots its own data directory (a `tar.gz` of the whole dir: `networks.json` with **every network's
PSK**, `clients.json`, the gateway key, `dns.json`, `backups.json` — minus the backup
directory itself and stray `*.tmp`) on a schedule. These endpoints are the whole management surface; a backup is a
**full credential dump**, so the download is Bearer-gated + `no-store`. All five answer `503` "backups are not
wired on this server" when the service is not constructed (test-only — the shipped server always wires it).

### GET /api/backups — config + archive list

```json
{
  "config":  { "enabled": true, "intervalHours": 24, "keep": 14, "directory": "" },
  "running": false,
  "backups": [ {
    "fileName": "idnet-backup-2026.09.23-120000.tar.gz",
    "createdAtUtc": "2026-09-23T12:00:00Z",
    "sizeBytes": 48213,
    "sha256": "…"
  } ]
}
```

`directory` empty = the default `<data>/backups`. `running` is true while a snapshot is in flight (the UI keeps
its "create now" button disabled on it). `backups` is newest first and joined with the directory — a file deleted
out from under the manifest drops out of the list.

### PATCH /api/backups/config — save the settings

Partial body (nulls/omitted keep the current values): `{ "enabled"?, "intervalHours"?, "keep"?, "directory"? }`.
Out of range → `400` (`intervalHours` 1..8760, `keep` 1..100, `directory` must be absolute when non-empty) with the
reason as `error`. The settings persist to `<data>/backups.json` before the response; the scheduler loop picks the
change up on its next pass. Response: `{ "config": { …the updated settings… } }`.

### POST /api/backups — create now

Runs a snapshot synchronously (single-flight): `201 { "backup": { …the list row… } }` when it finishes, `409`
"a backup is already running" while one is in flight (scheduled or manual). A large data dir can take a while —
the request stays open until the archive is written and recorded.

### GET /api/backups/{fileName} — download the archive

Streams the archive: `Content-Type: application/gzip`, `Content-Disposition: attachment; filename="…"`,
`Cache-Control: no-store`. `fileName` must be an exact manifest entry (no path separators — a traversal-shaped
name is `404`), and the file must still exist on disk. Unknown or deleted → `404`. The Bearer token may also be
sent as `?token=…` (the same fallback the SSE stream uses — a plain `<a href>` download).

### DELETE /api/backups/{fileName} — delete an archive

Deletes the manifest entry and the file (exact entry only, no traversal). Unknown → `404`. Response `204` empty.

### Downloads — read the catalog + publish/roll back releases

The published-client-artifact catalog (plan client-auto-update, write surface plan release-upload-web-ui). The
read route answers from the **CURRENT** catalog snapshot (the shared `DownloadsState` holder), so a publish made
through the write routes appears here — and on the public `/downloads` endpoint and the registration announcement —
**without a server restart**. All three write routes answer `503` `"publishing is not wired on this server"` until a
`ReleasePublisher` is wired (it is whenever `--dl` is on). The public `/downloads` port maps NO write route and stays
read-only; the admin UI reaching these routes is loopback-bound (`ssh -L 8787:127.0.0.1:8787`).

### GET /api/downloads — catalog read

```json
{ "enabled": true, "dir": "/var/lib/idnet-downloads",
  "versions": [ { "version": "2026.10.11.171500", "latest": true,
    "artifacts": [ { "platform": "linux-x64", "file": "idnet-client-linux-x64", "sha256": "…", "size": 123 } ] } ] }
```

`enabled`/`dir` mirror the `--dl` / `--dl-dir` resolution; `versions` is newest-first and cross-checked against disk
(a manifest entry whose dir or files are gone never appears), `latest` marks the offered release. Empty/null-omitted
fields follow the repo camelCase convention.

### PUT /api/downloads/artifact/{version}/{name} — stage one artifact (write)

Raw request-body stream (NOT JSON — the bytes go straight to `<dl-dir>/.staging-<version>/<name>` with SHA-256
computed on the fly; the only size cap is Kestrel's global 100 MB request-body limit). `version` must be a release
stamp (`YYYY.MM.DD.HHMMSS`, passing the shape regex AND `DownloadsCatalog.IsSafeName`); `name` must be one of the
whitelist `idnet-client-linux-x64 | idnet-client-linux-arm64 | idnet-client-mac | idnet-client-win.exe |
idnet-android.apk`. Anything else is rejected **before** any disk touch. A re-stage of the same `(version, name)`
replaces the previous body. Success echoes the integrity data the client uses for its own cross-check:

```json
{ "version": "2026.10.11.171500", "name": "idnet-client-linux-x64", "sha256": "…", "size": 123 }
```

Bad stamp / name outside the whitelist → `400` (the message names the offending value); the version is already
published → `409`.

### POST /api/downloads/publish — finalize a staged release (write)

Request `{ "version": "2026.10.11.171500", "manifest": "<optional manifest.json text>" }`. `manifest` is the staged
folder's OWN `manifest.json`; when present, every staged artifact is cross-checked against it (both directions)
BEFORE the atomic move; when absent/empty the cross-check is simply skipped. On success the staging dir moves
atomically into `<dl-dir>/<version>/`, versions prune to the newest 3 (never the fresh one), and the root
`manifest.json` is rewritten (this release + retained older, `latest` = the published version). The response is the
published release's artifact table in the same row shape as the GET's `versions[]` entries:

```json
{ "version": "2026.10.11.171500", "latest": true,
  "artifacts": [ { "platform": "linux-x64", "file": "idnet-client-linux-x64", "sha256": "…", "size": 123 } ] }
```

`400` for an invalid JSON body, a missing `"version"`, a bad stamp, nothing staged, or a **cross-check mismatch** (a
mismatch is `400`, not `422` — the fix is client-side; the message names the offending artifact; on any `400` the
staging is cleaned so nothing is left on disk); `409` when the version is already published or another publish holds
the single-flight gate. Every rejection leaves catalog, manifest and `<dl-dir>` byte-identical.

### DELETE /api/downloads/{version} — roll back a release (write)

Drops `<dl-dir>/<version>/` and its manifest entry; `latest` is left untouched so the catalog's newest-surviving
fallback re-announces the next-newest version to new registrations (the UI confirm dialog names it). Response `204`
empty. Bad stamp → `400`; version not published → `404`; the delete would remove the ONLY published release → `409`
(≥1 must survive, or none when the catalog is already empty).

### GET /api/events — presence stream (SSE)

Bridges `INetworkRegistry.PresenceChanged`, the WAN-address detector's `Changed` (plan auto-server-address), the
backup service's `Completed` (plan container-deploy) and the catalog holder's `Changed` (plan
release-upload-web-ui). Four event types, extensible later:

```
event: presence
data: {"joined":true,"networkId":"home-net","nodeIdHex":"9f2b…","name":"alice-laptop","overlayIp":"100.64.1.2"}

event: address
data: {"host":"203.0.113.7","source":"http"}

event: backup
data: {"status":"completed","fileName":"idnet-backup-2026.09.23-120000.tar.gz"}

event: downloads
data: {"versions":2,"latest":"2026.10.11.171500"}
```

The `address` event carries the detector's new value (see `GET /api/server/address`) and only fires while the
detector is wired (the shipped server always is). The `backup` event fires after every run (scheduled or manual)
with `status` `completed` | `failed` (`fileName` on success) and only fires while the backup service is wired. The
`downloads` event fires once per successful publish/delete reload with the new catalog's `versions` count and
`latest` version (`null` when the catalog is empty), and only fires while the `DownloadsState` holder is wired
(downloads enabled).

The stream opens with a `: connected` comment line (flushed immediately so clients observe the stream as open before
the first data), then a `: ping` comment line every 15 s to keep proxies from buffering the stream open-but-idle.
Clients treat events as cache invalidation: on any `presence` event, refetch that network's devices; on a `backup`
event, refetch `GET /api/backups`; on a `downloads` event, refetch `GET /api/downloads` (the payloads are enough for
a toast meanwhile).

## Endpoint → interface map (for track B wiring)

| endpoint | method behind it |
|---|---|
| GET /api/networks, GET …/{id}, GET …/{id}/devices | `INetworkRegistry` |
| POST/PATCH/DELETE /api/networks… | `INetworkAdmin` (T2 storage) |
| POST /api/networks/{id}/clients, GET …/clients, DELETE …/clients/{clientId} | `IClientAdmin` (clients.json store) + `INetworkRegistry` (presence merge, eviction) + `JoinLinkStore` (mint/redeem) |
| GET /join/{token}, GET /join/{token}/config | `JoinLinkStore` (in-memory, single-use) + revocation check via `IClientAdmin` |
| GET /api/server/address | `PublicAddress` (the server's WAN-address detector: pin → http echo → observed UDP source) |
| GET /api/server/mesh | `SelfNodeState.Current` + the mesh host's bound port (`WebServer.MeshPortSnapshot`) — plan server-mesh-web-ui |
| GET/PUT /api/dns | `DnsStore` (dns.json) + `DnsController` (live listener) + `INetworkRegistry` (endpoint = gateway presence); PUT pushes a `DnsPolicy` through the coordination server |
| GET /api/backups, PATCH /api/backups/config, POST /api/backups, GET/DELETE /api/backups/{fileName} | `BackupService` (backups.json + the data-dir snapshots; plan container-deploy) |
| GET /api/downloads | `DownloadsState.Current` (the current catalog snapshot; falls back to the startup catalog) |
| PUT /api/downloads/artifact/{version}/{name}, POST /api/downloads/publish, DELETE /api/downloads/{version} | `ReleasePublisher` (stage → atomic move + manifest merge + prune → rollback; reloads `DownloadsState` on success; plan release-upload-web-ui) |
| GET /api/events | `INetworkRegistry.PresenceChanged` + `PublicAddress.Changed` + `BackupService.Completed` + `DownloadsState.Changed` |

## DNS (track C, T6/T7 — rewritten by plan server-controlled-dns)

The listener is configured through `GET/PUT /api/dns` above (persisted `dns.json`, defaults: enabled, port 53, DoH
on with Cloudflare) — the old `--dns` / `--dns-port` / `--dns-upstream` / `--dns-forward` serve flags are gone. It
binds `0.0.0.0:<port>` and consumes `IDeviceDirectory.TryResolve(networkId, deviceName)` for the zone. Semantics:

- Case-insensitive on both the device name and the network label; the device-name part may be dotted
  (`alice.pc.work.idnet` finds the registered `alice-pc`) — both sides match through the same normalization
  (`DnsServer.NormalizeName`: lowercase, non-alphanumerics → `-`, ≤ 63 chars).
- A/AAAA in zone: A → the member's overlay IP (TTL 5 s); AAAA and other types → NOERROR with no answer (IPv4-only
  overlay). Unknown name or network → NXDOMAIN.
- **Collisions**: the server suffixes the later joiner's directory name with a short node id at registration
  (`dual`, `dual-a1b2c3`) — both stay resolvable, and the web UI shows the resolvable label.
- **Offline = NXDOMAIN** (the lease may already be reused).
- Names outside `*.idnet` are **forwarded to the upstream** (the DoH provider when `useDoh`, falling back to the
  optional plain-UDP upstream, then SERVFAIL) — the server is a full resolver, not just a zone.
- The **endpoint** (what members' resolvers are pointed at) is the *gateway's* overlay IP + the listen port, and it
  exists only while a gateway is registered in the default network; the listener itself runs on the server host.
