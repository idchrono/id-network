---
type: Feature
title: SOCKS5 proxy on the mesh IP
description: Server-side SOCKS5 proxy bound to the embedded exit node's overlay IP, letting mesh peers route internet traffic through the server with per-device access control and password authentication.
tags: [proxy, socks5, server, mesh-only]
status: stable
generated: { by: agent/opencode, at: 2026-10-22T00:00:00Z }
sources:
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
    title: Admin UI Proxy tab
---

# SOCKS5 proxy on the mesh IP

The coordination server runs an optional **SOCKS5 proxy** (RFC 1928 CONNECT + RFC 1929 username/password) bound to the embedded exit node's overlay IP. Mesh peers can route internet traffic through it; non-mesh sources are rejected before any auth exchange. The proxy is configured and monitored through the admin web UI's **Proxy** tab (`GET/PUT /api/proxy`).

## Purpose and scope

- **Mesh-only access.** The listener binds `<exit-node-overlay-ip>:<port>` (default port **1080**). Only packets arriving from the overlay space (`100.64.0.0/10`) are accepted; everything else is dropped before authentication. This makes the proxy unreachable from the public internet or the host's LAN.
- **Public-internet egress only.** The `Socks5DestinationFilter` denies every non-routable destination: loopback, RFC1918, CGNAT/overlay (`100.64.0.0/10`), link-local, multicast, reserved, broadcast, IPv6 ULA/site-local/link-local/multicast, and the server's own addresses (public + all interface addresses, refreshed on change). IPv6 forms embedding IPv4 (mapped, compatible, NAT64) are judged as their inner IPv4 address. The proxy never reaches back into the mesh or the server itself.
- **Not a general-purpose proxy.** Only the CONNECT command is supported; BIND and UDP ASSOCIATE return `command not supported`. Authentication is username/password only (method `0x02`); unauthenticated clients receive `no acceptable methods`.

## Settings (`proxy.json`)

Persisted in `<data>/proxy.json` (atomic tmp+move, mode 0600 on Unix), hot-reloaded on every `PUT /api/proxy`:

| Field | Type | Default | Notes |
|---|---|---|---|
| `enabled` | bool | `false` | Listener binds only when true AND the exit node is Up |
| `port` | int | `1080` | Range 1024..65535; refused if it collides with a server port |
| `username` | string? | null | Required when enabled; trimmed; ≤255 UTF-8 bytes |
| `password` | object? | null | PBKDF2-SHA256 hash (see below); required when enabled |
| `allowMode` | `"all"` \| `"selected"` | `"all"` | Which devices may connect |
| `allowedDevices` | string[] | `[]` | Node IDs (NodeIdHex) admitted in `selected` mode; case-insensitive |

A fresh install has no `proxy.json`; defaults apply until the first save.

### Password hashing

Passwords are stored as PBKDF2-SHA256 with a random 16-byte salt and a 32-byte derived key. The iteration count (default **210,000**) is persisted with the hash so a future default bump keeps old hashes verifiable. Verification uses constant-time comparison (`CryptographicOperations.FixedTimeEquals`) for both username (over SHA-256 digests) and password. A verified-credential cache holds the SHA-256 digest of the last accepted password so repeated logins skip PBKDF2; a credential change clears the cache.

Minimum password length: **12 characters**. Maximum credential length: **255 UTF-8 bytes** (RFC 1929 limit).

## Device gate (per-connection authorization)

Before any authentication exchange, the proxy resolves the source overlay IP to a device:

1. Look up the live member directory (`CoordinationServer.SnapshotMembers`) by overlay IP.
2. Fall back to the persisted IP assignment (`ClientStore.GetAssignedIps`) for offline-but-assigned addresses.
3. Reject if no record exists, the record is revoked, or the device is the embedded exit node itself.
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

Lockout is per source IP. A locked-out source has its connections closed before any auth exchange; one warn line is logged per lockout event. Credentials are never logged.

## Destination filtering

Every resolved destination address passes `Socks5DestinationFilter.IsAllowed` before the outbound connect. For DOMAINNAME requests, **every** resolved address is checked and only the first allowed one is dialed — no second resolution. Denied addresses produce a `not allowed` reply.

The filter normalizes IPv6 forms carrying an embedded IPv4 address (IPv4-mapped `::ffff:a.b.c.d`, IPv4-compatible `::a.b.c.d`, NAT64 `64:ff9b::/96`) to that IPv4 address before checking, so `::ffff:127.0.0.1` cannot bypass the loopback rule.

Own-address detection enumerates all local interface addresses plus the server's public address, cached for 30 seconds and invalidated on public-address change.

## Lifecycle

The proxy follows the embedded exit node:

1. `ProxyService.AttachExitNode(exit)` subscribes to `OverlayIpChanged` and waits for the exit node's startup to settle.
2. When the exit node is Up and the config is enabled, the listener binds `<overlay-ip>:<port>`.
3. An overlay-IP reassignment triggers a rebind (stop + start on the new endpoint).
4. Config changes apply live: enable/disable starts/stops the listener; port changes rebind; credential and allow-list changes affect only new connections (existing relays survive).
5. A bind failure is recorded in `Status.Reason` and logged; the proxy stays available for retry.

Disposal stops the listener and closes every active relay.

## Trust model

- **The proxy trusts the overlay source IP.** AEAD proves which peer sent a frame, but the inner source address could be spoofed by any member. The companion **inbound source-IP anti-spoofing** policy (`InboundSourcePolicy`) ensures decrypted packets carry only the source their sender is entitled to — without it, any member could impersonate another's overlay IP and pass the device gate. See [security-and-limitations](../../core/security-and-limitations.md).
- **The server sees proxied traffic in plaintext.** Like all exit traffic, proxied connections are decrypted at the embedded exit node. The proxy adds no additional encryption layer beyond the mesh's existing AEAD.
- **Password is the shared secret.** Any mesh peer with valid credentials can use the proxy (subject to the device gate). There is no per-user credential; the single username/password pair is shared among allowed devices.

## Logging

- `socks5: listening on <endpoint>` — listener started (Info)
- `socks5: stopped listening on <endpoint>` — listener stopped (Info)
- `socks5: connect <device-name> (<source-ip>) → <host>:<port>` — successful connection (Info)
- `socks5: <device-name> (<source-ip>) locked out for N min after M failed logins` — lockout triggered (Warn)
- `[proxy] enabled/disabled from the web ui` — config toggle (Info)
- `[proxy] cannot bind <endpoint>: <reason>` — bind failure (Error)

Credentials are never logged.

## Troubleshooting

| Symptom | Cause | Fix |
|---|---|---|
| Status shows `unavailable: waiting for the embedded exit node` | Exit node hasn't started yet | Wait; check server logs for exit-node errors |
| Status shows `unavailable: cannot bind …` | Port collision or permission error | Choose a different port; check `ss -ltnp` |
| Connection closed before auth | Non-overlay source, revoked device, or lockout | Connect from within the mesh; check device revocation; wait out lockout |
| `not allowed` reply | Destination is non-public or is the server itself | The proxy reaches only the public internet |
| Auth fails repeatedly | Wrong credentials or lockout active | Verify username/password; check server logs for lockout warns |
| Existing relays survive credential change | By design | Disconnect and reconnect to use new credentials |
