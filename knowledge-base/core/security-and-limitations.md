---
type: Reference
title: Security model & limitations
description: Trust model, what the data plane protects, known limitations, and roadmap.
tags: [security, limitations, trust-model]
status: stable
generated: { by: agent/qwen3.8-flash-next, at: 2026-10-29T22:42:18Z }
sources:
  - id: web-auth-endpoints
    resource: src/IdNet.Server/Web/AuthEndpoints.cs
    title: Central session gate + /api/auth/* and /api/security/* routes (plan server-web-2fa-totp)
  - id: security-service
    resource: src/IdNet.Server/SecurityService.cs
    title: TOTP secret lifecycle, RAM-only session store, per-source login lockout
  - id: server-program
    resource: src/IdNet.Server/Program.cs
    title: Masked admin code in every startup log line; weak-code Warn; --web-trust-proxy parse (plan admin-public-exposure-hardening)
---

# Security model & limitations

Honest assessment of what idnet currently protects and what it does **not**. Read this before using it on anything sensitive — the crypto is purpose-built and unaudited, and membership/ACLs are MVP-grade.

## Trust model (as implemented)

- **The network PSK** is the root authorization + stealth secret of the (single) hosted network. Anyone who knows it can MAC a join into that network; anyone without it cannot register (`Membership.VerifyMac` rejects them).
- **Per-device identity (all clients).** Every device is bound to a **server-minted X25519 node key** (stored as `nodeIdHex`/`pubKeyHex` in `clients.json`): the server admits a join only if the record for `(network, nodeId)` exists, is unrevoked, and the pubkey matches. This gives **per-device revocation** (see [server.md](../server/server.md)). The removed legacy form — a locally generated keypair joining on the shared PSK alone — no longer exists.
- **Nodes trust their long-term X25519 static key.** The NodeId is its fingerprint; peers authenticate each other via the handshake using those keys (see [crypto-and-handshake.md](crypto-and-handshake.md)).
- **The server is trusted for coordination, and — since the always-on embedded exit node — for the network's exit traffic.** It relays member-to-member frames as opaque ciphertext and holds no peer session keys; but it runs the mesh's default internet exit, and opening full-tunnel frames is the essence of the exit role: the server decrypts the network's **exit** traffic (and sees its DNS queries) — unconditionally, not behind a toggle. Peer-to-peer traffic stays end-to-end; the server gains its own node identity (the exit node's keys), not anyone else's. It can, however, always see *who talks to whom* and control directory/endpoint data (see below).

## What the data plane does protect

Between two nodes that completed a handshake:
- **Confidentiality & integrity of every packet**, end-to-end (ChaCha20-Poly1305; the server relays opaque bytes — except frames addressed to the embedded exit gateway, which the exit role opens by definition: see the trust model).
- **Peer authentication** on session completion — an attacker lacking the right static keys can't establish a working session.
- **Forward secrecy per handshake** from ephemeral X25519 (`ee`, `es`).
- **Replay protection**: counter bound into each frame's AEAD + 64-frame sliding window.

## Known limitations & attack surface (MVP)

### Membership / access control
- **Web-UI clients: per-device identity + revocation.** Each device added in the UI is bound to a server-minted node key; "Revoke" marks the record revoked, evicts the live session, and refuses further (re)registration — the leaked/lost config stops working **without** touching any other device or rotating the network PSK. The node key's private half leaves only through the device's one-time join link (the config behind it), and the record stores only the fingerprint.
- **The network PSK is still the root secret.** Anyone holding a network's PSK can MAC a join for a keypair they know — but with the removed legacy path, that keypair must also have an unrevoked record, and a determined PSK-holder cannot mint one (that needs the web admin token). Impersonating a *recorded* device id is blocked (the pubkey must match the minted key), and a *new* keypair is refused on every network (`default` included). The PSK remains the authorization + stealth root, so its compromise still exposes the network's stealth keys and enables offline analysis — it just no longer admits unrecorded devices. *Path forward:* Ed25519 device certs signed by a network CA + per-peer access rules in the directory.
- **No ACLs between members.** Every member of a network can reach every other member of that network; revocation removes a device, it does not scope what the remaining devices may talk to.

### Endpoint discovery can be poisoned
A node's public endpoint is whatever UDP source address the server observed (`WhoAmI` or a relayed frame). An attacker on-path could try to spoof it and steer traffic (downgrade direct→relay, or DoS a peer by poisoning its recorded address). *Not implemented mitigations:* signed echo verification of endpoints, or pinning endpoints through the authenticated control channel.

### Handshake hardening gaps
- **Handshake→transport binding is implicit.** The stored transcript hash isn't mixed into transport keys nor used as AAD on the first frame — a cheap splice-resistance improvement that's still TODO (see [crypto-and-handshake.md](crypto-and-handshake.md)).
- **No key rotation / ratchet** within a long-lived session; no PSK in the handshake. Re-handshakes reset counters but don't continuously rotate.
- **Unaudited.** Reviewed only by unit tests, not an external audit.

### NAT traversal is best-effort
`PunchRequest`/`PunchHint` provide simultaneous-open signaling and relay covers failures, but there's no full ICE / port-prediction — symmetric-NAT pairs typically fall back to relay (slower, server sees traffic volume). `Ping`/`Pong` keepalive and direct-path confirmation are now dispatched in the agent: idle session-ready peers get an encrypted empty-`Data` probe (proves path *and* keys), a handshake-in-flight peer gets plaintext Pings; stale sessions (no authenticated reply for 3× the keepalive interval while sending) are torn down and re-handshaked.

### Server is a single point of failure & metadata sink
- Network definitions (the single `default` network's PSK) persist in `networks.json` and client records (node key fingerprints, revocation) in `clients.json`; **live membership is still in-memory** — a restart forces every node to re-register and re-handshake, but recorded clients reconnect with the same config and are admitted from the persisted record. The embedded exit node re-registers from its persisted keypair (`<data>/exit-node-key.json`) with its previous overlay IP.
- The server (and anyone watching it) sees connection timing and which members exchange traffic — standard VPN-metadata caveat for any relay/coordination design. It also sees the plaintext of the network's exit traffic (the embedded exit role — see the trust model) and (in the default `system` mode) the tunneled DNS queries of its exit users.

### Data-plane DoS surface
Inbound UDP is filtered only by the 4-byte magic before parsing; there's no rate limiting or proof-of-work on `WhoAmI`/relay requests, so a spammer can burn server send bandwidth toward recorded endpoints (bounded amplification — frames aren't enlarged). Registration has no throttling either. The clients' local DNS resolvers have a small per-connection buffer bound but no rate limiting, and the web API has none outside its login route (failed logins cost a uniform 1 s delay; 5 failures in 60 s lock a source out for 60 s — see [Web management UI](#web-management-ui); mitigation: don't expose it beyond localhost).

### Scope limits
- **IPv4 only** (`ExtractDestination` reads an IPv4 header; the overlay is `100.64.0.0/16`).
- Advertised LAN subnets ([lan-subnet-access](../features/exit-routing/lan-subnet-access.md)) are **self-declared by the gateway and not covered by the membership MAC** — same trust level as the `Gateway` flag itself: a compromised or misconfigured gateway can advertise any CIDR, and clients will route matching traffic into its tunnel. The LanCidr policy bounds this to explicit /8-or-narrower non-overlay CIDRs; it is an operator-trust feature, not a verified one.
- Linux and macOS nodes for the real TUN path (Windows not implemented); tests use in-memory loopback TUNs.

### Web management UI

- The UI/API is plain HTTP guarded by a **single bearer token** — upgradeable to two-factor (the next three bullets), but with 2FA off everything below is the whole story — and its bind address is fixed: 127.0.0.1 loopback only (admin access from outside goes through `ssh -L`) — there is no option to bind it to a public or mesh interface. Anyone who obtains the token can read device names + overlay IPs, revoke devices, and mint new client configs — each of which carries a **fresh private node key** plus the network PSK, i.e. full join capability for as many devices as the attacker mints. There is no audit log. Publishing the endpoint through a TLS reverse proxy is supported but strictly opt-in: point Nginx Proxy Manager at the loopback port and pass `--web-trust-proxy <proxy IP|CIDR>` so X-Forwarded-For / X-Forwarded-Proto are believed only from that peer (unset ⇒ forwarded headers never trusted); see [web-admin-public-exposure](../guides/web-admin-public-exposure.md).
- **Optional TOTP two-factor authentication (plan server-web-2fa-totp).** Turned on from the SPA's Security tab: `POST /api/security/totp/setup` mints a secret (QR via the otpauth URI), confirming one current authenticator code enables 2FA and persists flag + secret to `<data>/security.json` (created 0600). While enabled, a central session gate installed before all routing guards every `/api/` route except `GET /api/auth/status` and `POST /api/auth/login`: the raw admin token alone authenticates **only login**, and a successful login (token + current 6-digit code) returns a short-lived **session** token — 30-min *sliding* TTL (activity extends it), RAM-only (stored as SHA-256 hashes, so a heap dump yields nothing usable), capped at 1000, dropped on disable and on every server restart by design. The session rides `Authorization: Bearer` or the SSE-friendly `?session=` query; the static UI catch-all and `/join/…` stay public regardless of 2FA state. Failed logins cost a uniform 1 s delay (wrong-token and wrong-code are indistinguishable), and 5 failures within 60 s lock that source address out for 60 s (a success clears its history). With 2FA off nothing changes — today's bare-token behavior stays intact.
- **What TOTP over plain HTTP does and does not buy.** It defends the *static* credential: a stolen admin token is no longer sufficient by itself — the attacker also needs a current code from the device. But transport is still plain HTTP, so an **on-path attacker who observes one live login sees both halves** (the typed token and the fresh code) and can mint their own session; the second factor adds nothing confidential in flight. Until the roadmap's HTTPS lands, treat a login like typing a password on an open network: log in over `ssh -L`, and if the token was exposed while an attacker could watch logins, rotate it (`--web-token`) and re-enroll.
- **Recovery without backup codes — by design.** There are no one-time/backup codes. Lost authenticator ⇒ host access + `--web-totp-reset`: before anything starts the server erases the stored secret, disables 2FA, logs one line and serves normally. Root on the host therefore remains the ultimate authentication factor for the admin UI.
- Prefer access over an SSH local-forward / VPN; pin the token (`--web-token` / `IDNET_WEB_TOKEN`) and treat it like a credential. Rotation = restart with a new value. Revoking a minted device is the remediation for a leaked *config*; rotating the token is the remediation for a leaked *admin code*.

### One-time join links (`/join/<token>`)

- The join link is a **bearer credential**: it delivers the device's private node key + the network PSK to whoever
  redeems it. Mitigations: ≥128 bits of entropy (16 random bytes), **single-use** (atomic redemption — the first
  import burns it, even within the window), **10-minute TTL**, revocation check at redeem (revoking the device kills
  its unspent link), in-memory only (never persisted, dropped on server restart), never logged,
  `Cache-Control: no-store`, pending-link cap (1000). Brute force is infeasible at 128 bits; there is no rate limiting
  (same as the rest of the API).
- **Transport caveat (the big one)**: like the admin UI, the join endpoints are **plain HTTP by default**. On an
  exposed server the key hand-over is readable by an on-path attacker unless the web UI sits behind TLS (a reverse
  proxy). The admin UI no longer displaying the key does **not** change the in-flight exposure of
  `GET /join/{token}/config`. Until the roadmap's optional HTTPS lands, treat a join link like a password in
  transit: scan the QR over a trusted connection, or tunnel the web UI.
- The key is held in server RAM for at most 10 minutes per pending link (freed on redeem/sweep/expiry) — vs. leaving
  the server immediately in the old copy-the-file flow; accepted for the link UX.
- The `idnet://` deep link (desktop) and Android intent carry the *config URL*, not the config — the fetch still goes
  to the server, so the mitigations above apply unchanged. A running desktop instance only imports a handed-off link
  (no auto-connect), so a link tap can never yank a live session.

### DNS (client-side; plan dns-two-mode-unification)

- DNS moved off the server entirely: no member's queries are answered by the server, and the old "anyone reaching
  the exit's :53 can enumerate who is online" surface is gone — the exit node binds no DNS port. Each **client**
  answers `*.idnet` from its own live directory view (loopback-bound on desktops, in-tunnel on Android), so
  enumeration is limited to queries an attacker can already inject into that client's machine — not a network
  service ([client DNS modes](../features/system-dns/client-dns-modes.md)).
- Foreign-name resolution is the client's own choice: the default `system` mode leaves the OS resolver alone (plain
  DNS to the network's normal servers, which in full tunnel rides the tunnel and is visible to the exit — same
  trust level as the exit traffic itself); `direct-doh` moves it to DoH over TLS from the client's own connection,
  invisible to the exit node. Either way the server no longer sees every member's queries in plaintext — only what
  tunneling itself necessarily carries.

### Inbound source-IP anti-spoofing (plan server-socks5-proxy)

AEAD proves *which peer* sent a frame, but not that the inner IPv4 source address belongs to that peer. Without a
check, any member could inject packets "from" another member's overlay IP, fooling every receiver-side service that
trusts the overlay source (port forwards, the server's SOCKS5 device gate). `InboundSourcePolicy.Evaluate` enforces
on every decrypted inbound packet:

- src == sender's overlay IP → **Allow**.
- Any other src in the overlay space (`100.64.0.0/10`) → **DropSpoofedOverlay** (gateways included — a gateway's
  legitimate traffic carries its own overlay IP or a non-overlay source, never another member's).
- Non-overlay src from a gateway → **Allow** (internet/LAN replies carry public or LAN sources).
- Non-overlay src from a non-gateway → **DropForeignSource** (only gateways carry internet replies).
- Sender has no overlay IP yet → **DropUnknownPeer**.
- Truncated / bad IHL / non-IPv4-non-IPv6 version → **DropMalformed**.
- IPv6 → **Allow** unchanged (the overlay is IPv4-only; nothing inside it can be impersonated over v6).

Pure and allocation-free (`ReadOnlySpan<byte>` + `stackalloc`), called per packet on the data-plane hot path.
Mixed-version coverage: older nodes without this check still accept spoofed frames; the protection is receiver-side,
so upgrading the receiver closes the gap regardless of sender version. The gateway promotion race (a node becomes a
gateway mid-session) is safe: the verdict re-evaluates per packet against the current directory entry.

### Exit-traffic trust (embedded exit node)

- The server hosts the mesh's always-on exit: it decrypts full-tunnel frames (NAT egress out its public IP). There is no off switch — a deployment that needs a blind coordination server must run one that never carries exit duty, i.e. keep coordination off untrusted exit duty entirely or accept the exposure. The previous design ("internet exit is a client duty — run an exit-role client on any trusted egress host") remains available for exactly that case: an external `idnet-client-linux --exit-node` still works alongside the embedded one, and full-tunnel clients can prefer it — but the embedded exit is registered regardless.
- The optional **SOCKS5 proxy** ([socks-proxy.md](../features/socks-proxy/socks-proxy.md)) shares this trust: proxied traffic transits the same exit path and is visible to the server in plaintext. The proxy adds a device gate (overlay-source → registry device) and password authentication, but does not add encryption beyond the mesh's existing AEAD.

### Single network

- The server hosts exactly one network (`default`, `100.64.0.0/16`): network creation/renaming/deletion are removed, so there is no per-network partitioning left to reason about — one directory, one relay set, one stealth box. What was "per-network isolation" is now simply "the server's boundary": a node keypair joins THE network or is refused.
- The **data plane itself is not partitioned by anything** — it authenticates by static key, not by membership. Two nodes could still complete a direct handshake if they learned each other's public keys and endpoints out of band. Isolation between groups that distrust each other therefore requires separate servers (unchanged semantics, just no multi-network layer pretending otherwise).

## Roadmap to close these gaps
Per-device **certs** + ACLs (per-device node keys + revocation already exist for all clients, and the unrecorded legacy join path is removed — the remaining gap is signed certs and member-to-member ACLs) · endpoint verification via control channel · bind handshake transcript into transport keys / first-frame AAD · full ICE hole-punching with port prediction · periodic rekey of healthy sessions (stale-session teardown exists, scheduled rotation doesn't) · IPv6 · rate limiting on the server's UDP surface · web UI hardening (optional TOTP 2FA has shipped; still to do: HTTPS, per-device tokens, audit log) · multi-relay failover (DERP-style) and HA coordination.
