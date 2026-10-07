---
type: Reference
title: Security model & limitations
description: Trust model, what the data plane protects, known limitations, and roadmap.
tags: [security, limitations, trust-model]
status: stable
generated: { by: agent/llama-cpp-gmk-96/Qwen3.8-27B-BF16, at: 2026-10-07T00:00:00Z }
---

# Security model & limitations

Honest assessment of what idnet currently protects and what it does **not**. Read this before using it on anything sensitive — the crypto is purpose-built and unaudited, and membership/ACLs are MVP-grade.

## Trust model (as implemented)

- **The per-network PSK** is the root authorization + stealth secret of its network. Anyone who knows it can MAC a join into that network; anyone without it cannot register (`Membership.VerifyMac` rejects them). Networks on one server don't share secrets.
- **Per-device identity (all clients).** Every device is bound to a **server-minted X25519 node key** (stored as `nodeIdHex`/`pubKeyHex` in `clients.json`): the server admits a join only if the record for `(network, nodeId)` exists, is unrevoked, and the pubkey matches. This gives **per-device revocation** (see [server.md](../server/server.md)). The removed legacy form — a locally generated keypair joining on the shared PSK alone — no longer exists.
- **Nodes trust their long-term X25519 static key.** The NodeId is its fingerprint; peers authenticate each other via the handshake using those keys (see [crypto-and-handshake.md](crypto-and-handshake.md)).
- **The server is trusted for coordination but not for confidentiality** — it only ever handles ciphertext and metadata. It can, however, see *who talks to whom* and control directory/endpoint data (see below).

## What the data plane does protect

Between two nodes that completed a handshake:
- **Confidentiality & integrity of every packet**, end-to-end (ChaCha20-Poly1305; server relays opaque bytes).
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
- Network definitions (IDs, PSKs, subnets) persist in `networks.json` and client records (node key fingerprints, revocation) in `clients.json`; **live membership is still in-memory** — a restart forces every node to re-register and re-handshake, but recorded clients reconnect with the same config and are admitted from the persisted record.
- The server (and anyone watching it) sees connection timing and which members exchange traffic — standard VPN-metadata caveat for any relay/coordination design.

### Data-plane DoS surface
Inbound UDP is filtered only by the 4-byte magic before parsing; there's no rate limiting or proof-of-work on `WhoAmI`/relay requests, so a spammer can burn server send bandwidth toward recorded endpoints (bounded amplification — frames aren't enlarged). Registration has no throttling either. The embedded DNS server has a small per-connection buffer bound but no rate limiting, and the web API has none at all (mitigation: don't expose it beyond localhost).

### Scope limits
- **IPv4 only** (`ExtractDestination` reads an IPv4 header; overlays are `100.64.0.0/16` + `100.65.x.0/24` per network).
- Advertised LAN subnets ([lan-subnet-access](../features/exit-routing/lan-subnet-access.md)) are **self-declared by the gateway and not covered by the membership MAC** — same trust level as the `Gateway` flag itself: a compromised or misconfigured gateway can advertise any CIDR, and clients will route matching traffic into its tunnel. The LanCidr policy bounds this to explicit /8-or-narrower non-overlay CIDRs; it is an operator-trust feature, not a verified one.
- Linux and macOS nodes for the real TUN path (Windows not implemented); tests use in-memory loopback TUNs.

### Web management UI

- The UI/API is plain HTTP guarded by a **single bearer token**, and its bind address is fixed: 127.0.0.1 loopback only (admin access from outside goes through `ssh -L`) — there is no option to bind it to a public or mesh interface. Anyone who obtains the token can read device names + overlay IPs, revoke devices, and mint new client configs — each of which carries a **fresh private node key** plus the network PSK, i.e. full join capability for as many devices as the attacker mints. There is no rate limiting, no audit log, no per-admin sessions. A reverse proxy in front of the loopback endpoint would defeat the binding — don't.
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

### DNS (server-controlled)

- The zone answers from the **live directory**: anyone reaching the UDP port can enumerate *online* device names (hostnames — potentially identifying) and their overlay IPs, per network. Offline members are NXDOMAIN. This grants no join or talk (that still requires the network PSK), but treat the DNS port as "reveals who is online and under what name".
- The server is now a **full resolver**: members' resolvers are pointed at it (the endpoint is delivered in
  `Registered`/`DnsPolicy`), and foreign names are forwarded to the upstream (DoH by default). The VPS therefore
  sees every member's queries in plaintext — the same trust level as the exit node seeing tunneled traffic; only
  run the DNS-enabled server where you trust the host. Member→server queries ride the encrypted mesh (to the
  gateway's overlay IP); the server→provider leg is DoH (TLS) by default.

### Multi-network isolation

- Server-side isolation (directory, join/leave broadcasts, punch hints, relay, `whoami`) is per-network and enforced: a node keypair can join **one** network per server, and the relay drops cross-network frames (src and dst must share a network).
- The **data plane itself is not partitioned by network** — it authenticates by static key, not by membership. Two nodes from different networks could still complete a direct handshake if they learned each other's public keys and endpoints out of band (e.g. via a shared exit node or VPS). Multi-network is therefore *management and routing* isolation (who is listed, who may join, what the server forwards), not a cryptographic boundary between groups that distrust each other's endpoints. For that, run separate servers.

## Roadmap to close these gaps
Per-device **certs** + ACLs (per-device node keys + revocation already exist for all clients, and the unrecorded legacy join path is removed — the remaining gap is signed certs and member-to-member ACLs) · endpoint verification via control channel · bind handshake transcript into transport keys / first-frame AAD · full ICE hole-punching with port prediction · periodic rekey of healthy sessions (stale-session teardown exists, scheduled rotation doesn't) · IPv6 · rate limiting on the server's UDP/DNS surface · web UI hardening (HTTPS, per-device tokens, audit log) · multi-relay failover (DERP-style) and HA coordination.
