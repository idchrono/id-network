# Security model & limitations

Honest assessment of what idnet currently protects and what it does **not**. Read this before using it on anything sensitive — the crypto is purpose-built and unaudited, and membership/ACLs are MVP-grade.

## Trust model (as implemented)

- **The network PSK** is the root secret. Anyone who knows it can join the mesh as a full member; anyone without it cannot register (`Membership.VerifyMac` rejects them).
- **Nodes trust their own long-term X25519 static key.** The NodeId is its fingerprint; peers authenticate each other via the handshake using those keys (see [crypto-and-handshake.md](./crypto-and-handshake.md)).
- **The server is trusted for coordination but not for confidentiality** — it only ever handles ciphertext and metadata. It can, however, see *who talks to whom* and control directory/endpoint data (see below).

## What the data plane does protect

Between two nodes that completed a handshake:
- **Confidentiality & integrity of every packet**, end-to-end (ChaCha20-Poly1305; server relays opaque bytes).
- **Peer authentication** on session completion — an attacker lacking the right static keys can't establish a working session.
- **Forward secrecy per handshake** from ephemeral X25519 (`ee`, `es`).
- **Replay protection**: counter bound into each frame's AEAD + 64-frame sliding window.

## Known limitations & attack surface (MVP)

### Membership / access control
- **Shared PSK, no per-device identity.** There are no device certificates and no ACLs: every member can reach every other member. Compromise of the PSK = full mesh membership; there is no way to revoke one device without rotating the PSK for everyone. *Path forward:* Ed25519 device certs signed by a network CA + per-peer access rules in the directory.
- **No revocation / allowlist** — registration succeeds for any correct MAC, so you cannot pin which devices may join beyond holding the secret.

### Endpoint discovery can be poisoned
A node's public endpoint is whatever UDP source address the server observed (`WhoAmI` or a relayed frame). An attacker on-path could try to spoof it and steer traffic (downgrade direct→relay, or DoS a peer by poisoning its recorded address). *Not implemented mitigations:* signed echo verification of endpoints, or pinning endpoints through the authenticated control channel.

### Handshake hardening gaps
- **Handshake→transport binding is implicit.** The stored transcript hash isn't mixed into transport keys nor used as AAD on the first frame — a cheap splice-resistance improvement that's still TODO (see [crypto-and-handshake.md](./crypto-and-handshake.md)).
- **No key rotation / ratchet** within a long-lived session; no PSK in the handshake. Re-handshakes reset counters but don't continuously rotate.
- **Unaudited.** Reviewed only by unit tests, not an external audit.

### NAT traversal is best-effort
`PunchRequest`/`PunchHint` provide simultaneous-open signaling and relay covers failures, but there's no full ICE / port-prediction — symmetric-NAT pairs typically fall back to relay (slower, server sees traffic volume). `Ping`/`Pong` keepalive and direct-path confirmation are now dispatched in the agent: idle session-ready peers get an encrypted empty-`Data` probe (proves path *and* keys), a handshake-in-flight peer gets plaintext Pings; stale sessions (no authenticated reply for 3× the keepalive interval while sending) are torn down and re-handshaked.

### Server is a single point of failure & metadata sink
- In-memory, no persistence or HA: a restart forces every node to re-register and re-handshake; overlay IPs aren't recycled across restarts predictably.
- The server (and anyone watching it) sees connection timing and which members exchange traffic — standard VPN-metadata caveat for any relay/coordination design.

### Data-plane DoS surface
Inbound UDP is filtered only by the 4-byte magic before parsing; there's no rate limiting or proof-of-work on `WhoAmI`/relay requests, so a spammer can burn server send bandwidth toward recorded endpoints (bounded amplification — frames aren't enlarged). Registration has no throttling either.

### Scope limits
- **IPv4 only** (`ExtractDestination` reads an IPv4 header; overlay is `100.64.0.0/16`).
- Linux nodes only for the real TUN path (macOS/Windows not implemented); tests use in-memory loopback TUNs.

## Roadmap to close these gaps
Per-device certs + ACLs · endpoint verification via control channel · bind handshake transcript into transport keys / first-frame AAD · full ICE hole-punching with port prediction · periodic rekey of healthy sessions (stale-session teardown exists, scheduled rotation doesn't) · IPv6 · config file + systemd service · rate limiting on the server's UDP surface · multi-relay failover (DERP-style) and HA coordination.
