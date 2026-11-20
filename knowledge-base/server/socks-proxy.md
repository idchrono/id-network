---
type: Feature
title: Proxy on the mesh IP (SOCKS5 + HTTP)
description: Server-side SOCKS5 and HTTP forward proxies bound to the embedded server node's overlay IP, letting mesh peers route internet traffic through the server with per-device access control and shared password authentication.
tags: [proxy, socks5, http-proxy, server, mesh-restricted]
status: stable
generated: { by: agent/qwen3.8-flash-next, at: 2026-11-21T01:40:00+05:00 }
sources:
  - id: spec-277
    resource: https://github.com/idchrono/id-network/issues/277
    title: "Full-project review 2026-11-20 A: credential files — proxy password fail-open (credential-shape gate)"
  - id: spec-189
    resource: https://github.com/idchrono/id-network/issues/189
    title: "Strip the built-in internet exit: the server's embedded mesh node loses the gateway role (device exit-node → server)"
  - id: spec-156
    resource: https://github.com/idchrono/id-network/issues/156
    title: "Web UI: replace every on/off checkbox with the Storybook ui/Switch toggle"
  - id: issue-120-proxy-under-access
    resource: https://github.com/idchrono/id-network/issues/120
    title: 'Server web UI 4-tab collapse — the proxies move onto the Access page (2FA first, then the proxy section); #proxy-intro drops its redundant allowed-devices clause; proxy status now auto re-reads on tab focus (manual refresh kept)'
  - id: plan-103-dedupe-server-ui-copy
    resource: https://github.com/idchrono/id-network/issues/103
    title: "Server web UI dedupe: the Proxy intro drops the stale mesh-IP fragment and the Basic-auth half-sentence — each fact now renders once, on #proxy-overlay-note and under the connection strings"
  - id: plan-server-ux-dedupe-round2
    resource: https://github.com/idchrono/id-network/issues/92
    title: "Web UI audit fixes: Proxy tab prints an endpoint exactly twice (status line + connection string), port captions are plain labels, the forgotten-password sentence renders once on #proxy-pw-hint"
  - id: plan-server-ux-dedupe-glossary
    resource: https://github.com/idchrono/id-network/issues/84
    title: "Server UX 4/4: dedupe texts and columns, one glossary, honest hierarchy — Proxy tab states the overlay-only restriction as its own line at the top of the status block, above the listener lines it qualifies"
  - id: plan-server-ux-actions
    resource: https://github.com/idchrono/id-network/issues/82
    title: "Server UX 2/4: from state to action — Proxy tab inline pre-save credential/port warnings + replace-the-forgotten-password hint"
  - id: http-proxy-server
    resource: src/IdNet.Core/Net/HttpProxyServer.cs
    title: HttpProxyServer — CONNECT + absolute-form forward proxy with Basic auth, lockout and limits
  - id: socks5-server
    resource: src/IdNet.Core/Net/Socks5Server.cs
    title: Socks5Server — RFC 1928/1929 CONNECT proxy with lockout and limits
  - id: destination-filter
    resource: src/IdNet.Core/Net/Socks5DestinationFilter.cs
    title: Socks5DestinationFilter — public-internet-only egress policy
  - id: proxy-service
    resource: src/IdNet.Server/Proxy/ProxyService.cs
    title: ProxyService — config persistence, device gate, credential verification, lifecycle
  - id: proxy-config
    resource: src/IdNet.Server/Proxy/ProxyConfig.cs
    title: ProxyConfig + ProxyStatus records
  - id: proxy-endpoints
    resource: src/IdNet.Server/Web/ProxyEndpoints.cs
    title: GET/PUT /api/proxy REST surface
  - id: proxy-page
    resource: src/IdNet.Server/Web/ui/src/components/ProxyPage.tsx
    title: Admin UI Proxy tab — inline pre-save warnings (missing credentials / port outside 1024..65535) + "save a new password" hint (plan #82) + overlay-only statement first in the status block (plan #84); each endpoint printed twice (status line + connection string) and the reset sentence once (plan #92)
---

# Proxy on the mesh IP (SOCKS5 + HTTP)

The coordination server runs two optional forward proxies bound to the embedded server node's overlay IP: a **SOCKS5 proxy** (RFC 1928 CONNECT + RFC 1929 username/password, default port **1080**) and an **HTTP forward proxy** (CONNECT for TLS plus absolute-form requests for plain HTTP, `Proxy-Authorization: Basic`, default port **3128**). Each has its own enable switch (the kit `Switch` since plan [#156](https://github.com/idchrono/id-network/issues/156)); they share one device gate, destination filter and credential pair. Mesh peers can route internet traffic through them; non-mesh sources are rejected before any auth exchange. The proxies are configured and monitored through the admin web UI's **Access** page (the proxy section; `GET/PUT /api/proxy`).

## Purpose and scope

- **Mesh-only access.** Each listener binds `<server-node-overlay-ip>:<port>` (SOCKS5 default **1080**, HTTP default **3128**; a port collision between them is refused). Only packets arriving from the overlay space (`100.64.0.0/10`) are accepted; everything else is dropped before authentication. This makes the proxies unreachable from the public internet or the host's LAN.
- **Public-internet egress only.** The `Socks5DestinationFilter` denies every non-routable destination: loopback, RFC1918, CGNAT/overlay (`100.64.0.0/10`), link-local, multicast, reserved, broadcast, IPv6 ULA/site-local/link-local/multicast, and the server's own addresses (public + all interface addresses, refreshed on change). IPv6 forms embedding IPv4 (mapped, compatible, NAT64) are judged as their inner IPv4 address. The proxy never reaches back into the mesh or the server itself.
- **Not a general-purpose proxy.** SOCKS5 supports only the CONNECT command; BIND and UDP ASSOCIATE return `command not supported`, authentication is username/password only (method `0x02`). The HTTP listener speaks forward-proxy HTTP/1.1: `CONNECT host:port` for TLS, absolute-form `http://host/path` requests relayed as origin-form (any method), everything else — relative paths, unknown schemes — answered `400`. Neither proxy terminates or re-encrypts TLS; there is no listener-level HTTPS.

## Settings (`proxy.json`)

Persisted in `<data>/proxy.json` (atomic tmp+move, mode 0600 on Unix), hot-reloaded on every `PUT /api/proxy`:

| Field | Type | Default | Notes |
|---|---|---|---|
| `enabled` | bool | `false` | SOCKS5 listener binds only when true AND the server node is Up |
| `port` | int | `1080` | Range 1024..65535; refused if it collides with a server port or with `httpPort` |
| `httpEnabled` | bool | `false` | HTTP listener binds independently of the SOCKS5 toggle (also needs server node Up) |
| `httpPort` | int | `3128` | Same range and collision rules as `port`; clamped to 3128 when out of range on load |
| `username` | string? | null | Required when enabled; trimmed; ≤255 UTF-8 bytes |
| `password` | object? | null | PBKDF2-SHA256 hash (see below); required when enabled |
| `allowMode` | `"all"` \| `"selected"` | `"all"` | Which devices may connect |
| `allowedDevices` | string[] | `[]` | Node IDs (NodeIdHex) admitted in `selected` mode; case-insensitive |

A fresh install has no `proxy.json`; defaults apply until the first save.

### Password hashing

Passwords are stored as PBKDF2-SHA256 with a random 16-byte salt and a 32-byte derived key. The iteration count (default **210,000**) is persisted with the hash so a future default bump keeps old hashes verifiable. Verification uses constant-time comparison (`CryptographicOperations.FixedTimeEquals`) for both username (over SHA-256 digests) and password. A verified-credential cache holds the SHA-256 digest of the last accepted password so repeated logins skip PBKDF2; a credential change clears the cache.

Minimum password length: **12 characters**. Maximum credential length: **255 UTF-8 bytes** (RFC 1929 limit; the HTTP Basic header carries base64 of the same pair, so it stays inside this bound too).

A stored credential pair is attempted only when it is **complete and in range** ([#277](https://github.com/idchrono/id-network/issues/277)): `hashB64` decodes as strict base64 to exactly 32 bytes, the salt to 16 bytes, and `iterations` sits inside **[1000, 5,000,000]**. A malformed pair — an empty or whitespace-only `hashB64`, a wrong salt/hash length, an iteration count outside the range — authenticates nothing and burns no PBKDF2 CPU: the proxies come up **off** with the usual `proxy off` line, and `VerifyCredentials` re-checks the shape before the derivation, so a planted config can never spend the server's CPU on a hash that cannot verify.

Credentials are required when *either* proxy is enabled — one username/password serves both protocols. The HTTP listener verifies them from `Proxy-Authorization: Basic`: a **missing** header gets a free `407 Proxy Authentication Required` challenge (browser negotiation; not counted against the lockout), while a present-but-wrong or undecodable value counts as a failed login, incurs the delay and answers another 407.

Since plan [#82](https://github.com/idchrono/id-network/issues/82) the admin **Proxy** tab says this **before** the save: a protocol toggled on without a complete username+password pair (the stored hash or a freshly typed password counts) warns inline that saving will not start it, an out-of-range port says so beside the field, and a hint under the password (`#proxy-pw-hint`) names the forgotten-password path — just save a new password, the server never asks for the previous one. Since plan [#92](https://github.com/idchrono/id-network/issues/92) that hint is the page's **only** render of the sentence: the one-time credential panel (`#proxy-once`) keeps just the hash fact ("The server keeps only a hash — this string cannot be shown again."). The server stays the authority ([web-api-contract → Proxy tab](web-api-contract.md#put-apiproxy--save-the-settings)). Since plan [#84](https://github.com/idchrono/id-network/issues/84) the tab states the restriction to the mesh **first**: `#proxy-status` opens with its own line — "The proxies are available only inside the mesh (overlay address)." (`#proxy-overlay-note`) — directly above the per-protocol listener lines it qualifies; the sentence left the middle of the intro paragraph. Plan #92 finished the same sweep on **endpoints**: each one is printed **exactly twice**, in the status line (the live truth) and in its ready-to-paste form (`#proxy-conn` for SOCKS5, the `HTTP_PROXY`/`HTTPS_PROXY` pair under it — neither carries the password, which is only ever shown once, in the reveal panel after a save); the port captions are plain `SOCKS5 port` / `HTTP port` labels — the old endpoint suffix in a caption would be a third copy of the same ip:port. Plan [#103](https://github.com/idchrono/id-network/issues/103) finished the sweep on the **intro**: `#proxy-intro` says what the proxies are and how to point at them — no mesh-IP fragment (its fact belongs to `#proxy-overlay-note`) and no shared-credentials Basic-auth copy (the line under the env-var hints owns it); a vitest case counts each fact at exactly one render of the page.

## Device gate (per-connection authorization)

Before any authentication exchange, the proxy resolves the source overlay IP to a device:

1. Look up the live member directory (`CoordinationServer.SnapshotMembers`) by overlay IP.
2. Fall back to the persisted IP assignment (`ClientStore.GetAssignedIps`) for offline-but-assigned addresses.
3. Reject if no record exists, the record is revoked, or the device is the server's own node (node-id match, name exactly `server` case-insensitively, or the suffixed self-name `server-<8 hex>` — the old broad `server-` prefix match is gone: a user device like `server-room` is served).
4. In `selected` mode, reject unless the node ID appears in `allowedDevices`.

The result is a `Socks5Peer(deviceId, name)` used for logging and per-device limits. Unknown or revoked devices are closed silently before any auth exchange.

## Connection limits and lockout

| Limit | Default | Scope |
|---|---|---|
| Max concurrent connections | 256 | Global across all devices |
| Max connections per device | 64 | Per device ID |
| Handshake timeout | 10 s | Greeting + auth + request (incl. DNS resolution) |
| Connect timeout | 10 s | Outbound TCP to destination |
| Failed-auth delay | 1 s | Per failed login attempt |
| Lockout threshold | 5 failures | Within the lockout window |
| Lockout window | 60 s | Sliding window for failure counting |
| Lockout duration | 5 min | Connections closed immediately during lockout |

Lockout is per source IP. A locked-out source has its connections closed before any auth exchange (the HTTP listener answers the 407 first when it can); one warn line is logged per lockout event. The two listeners keep **independent** counters and lockout tables — failing logins against one protocol never lock out the other. Credentials are never logged.

## Destination filtering

Every resolved destination address passes `Socks5DestinationFilter.IsAllowed` before the outbound connect. For DOMAINNAME requests, **every** resolved address is checked and only the first allowed one is dialed — no second resolution. Denied addresses produce a `not allowed` reply.

The filter normalizes IPv6 forms carrying an embedded IPv4 address (IPv4-mapped `::ffff:a.b.c.d`, IPv4-compatible `::a.b.c.d`, NAT64 `64:ff9b::/96`) to that IPv4 address before checking, so `::ffff:127.0.0.1` cannot bypass the loopback rule.

Own-address detection enumerates all local interface addresses plus the server's public address, cached for 30 seconds and invalidated on public-address change.

## Lifecycle

The proxy follows the embedded server node:

1. `ProxyService.AttachServerNode(node)` subscribes to `OverlayIpChanged` and waits for the node's startup to settle.
2. When the node is Up, each enabled protocol binds its own `<overlay-ip>:<port>` — one shared read drives both listeners; a disabled or unbound protocol simply has no entry in `Status.Listeners`.
3. An overlay-IP reassignment triggers a rebind of every bound listener (stop + start on the new endpoint).
4. Config changes apply live: each toggle starts/stops only its own listener; port changes rebind it; credential and allow-list changes affect only new connections (existing relays survive both proxies).
5. A bind failure is recorded per protocol in `Status.Reason` (reasons joined with "; ") and logged; the other proxy keeps running, and retries happen on the next config or overlay-IP event.

Disposal stops both listeners and closes every active relay. `Status.state` is `listening` when at least one protocol is bound; otherwise `unavailable` (with the joined reasons) if any toggle is on, else `stopped`.

## HTTP forward proxy details

- **CONNECT** tunnels raw TCP to `host:port` after a successful Basic check — this is how browsers carry HTTPS through the proxy.
- **Absolute-form requests** (`GET http://host/path …`) are rewritten to origin-form and forwarded; only the `http://` scheme appears in absolute URIs (https traffic arrives as CONNECT). Responses stream back unmodified.
- The request head (request line + headers) is capped at 8 KiB — beyond it a **431** is sent. Header names/values round-trip byte-exact via Latin-1; hop-by-hop headers (`proxy-authorization`, `connection` listed tokens, `keep-alive`, `proxy-connection`, `transfer-encoding`, `te`, `trailer`, `upgrade`) are stripped before forwarding.
- Status codes: **407** auth (with the challenge), **403** destination denied by the filter or DNS left no allowed address, **502** connect failure / unresolvable name, **504** dial timeout, **400** malformed request line or unsupported form. CONNECT defaults to port 443 and absolute-form `http://` to 80 when none is given.

## Trust model

- **The proxy trusts the overlay source IP.** AEAD proves which peer sent a frame, but the inner source address could be spoofed by any member. The companion **inbound source-IP anti-spoofing** policy (`InboundSourcePolicy`) ensures decrypted packets carry only the source their sender is entitled to — without it, any member could impersonate another's overlay IP and pass the device gate. See [security-and-limitations](../core/security-and-limitations.md).
- **The server sees proxied traffic in plaintext.** A forward proxy terminates the TCP session at application layer by nature: proxied connections are readable at the ProxyService. The proxy adds no additional encryption layer beyond the mesh's existing AEAD. (#189 note: this has nothing to do with the exit role — the server embeds no exit; the proxies simply terminate their own connections.)
- **Password is the shared secret.** Any mesh peer with valid credentials can use the proxy (subject to the device gate). There is no per-user credential; the single username/password pair is shared among allowed devices.

## Logging

- `socks5: listening on <endpoint>` — listener started (Info)
- `socks5: stopped listening on <endpoint>` — listener stopped (Info)
- `socks5: connect <device-name> (<source-ip>) → <host>:<port>` — successful connection (Info)
- `socks5: <device-name> (<source-ip>) locked out for N min after M failed logins` — lockout triggered (Warn)
- `http-proxy: listening on <endpoint>` / `stopped listening on …` / `connect <device> (<ip>) → <target>` / `<device> (<ip>) locked out for N min after M failed logins` — the HTTP listener's equivalents of the lines above (Info, lockout Warn)
- `[proxy] enabled/disabled from the web ui` — config toggle (Info)
- `[proxy] cannot bind socks5|http on <endpoint>: <reason>` — per-listener bind failure (Error)

Credentials are never logged.

## Troubleshooting

| Symptom | Cause | Fix |
|---|---|---|
| Status shows `unavailable: waiting for the embedded server node` | The server node hasn't started yet | Wait; check server logs for server-node errors |
| Status shows `unavailable: cannot bind …` | Port collision or permission error | Choose a different port; check `ss -ltnp` |
| Connection closed before auth | Non-overlay source, revoked device, or lockout | Connect from within the mesh; check device revocation; wait out lockout |
| `not allowed` reply | Destination is non-public or is the server itself | The proxy reaches only the public internet |
| Auth fails repeatedly / endless 407 popup | Wrong credentials or lockout active on that listener | Verify username/password; wait out the 5-minute lockout (the other protocol stays usable) |
| HTTP client says "proxy refused" but SOCKS works | `httpEnabled` off, wrong port, or env var missing scheme prefix | Enable the HTTP proxy on the **Access** page; use `HTTP_PROXY=http://user@<overlay-ip>:3128` |
| Existing relays survive credential change | By design | Disconnect and reconnect to use new credentials |
