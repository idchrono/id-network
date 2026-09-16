# Security model & limitations

Honest assessment of what idnet currently protects and what it does **not**. Read this before using it on anything sensitive — the crypto is purpose-built and unaudited, and membership/ACLs are MVP-grade.

## Trust model (as implemented)

- **The per-network PSK** is the root secret of its network. Anyone who knows it can join that network as a full member; anyone without it cannot register (`Membership.VerifyMac` rejects them). Networks on one server don't share secrets.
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
- **Shared PSK per network, no per-device identity.** There are no device certificates and no ACLs: every member of a network can reach every other member of that network. Compromise of a network's PSK = full membership of that network; there is no way to revoke one device without rotating the PSK for everyone in it. *Path forward:* Ed25519 device certs signed by a network CA + per-peer access rules in the directory.
- **No revocation / allowlist** — registration succeeds for any correct MAC, so you cannot pin which devices may join beyond holding the secret. (The web UI's "remove device" only deletes the stored lease/name; the keypair can rejoin any time — that is device *forgetting*, not revocation.)

### Endpoint discovery can be poisoned
A node's public endpoint is whatever UDP source address the server observed (`WhoAmI` or a relayed frame). An attacker on-path could try to spoof it and steer traffic (downgrade direct→relay, or DoS a peer by poisoning its recorded address). *Not implemented mitigations:* signed echo verification of endpoints, or pinning endpoints through the authenticated control channel.

### Handshake hardening gaps
- **Handshake→transport binding is implicit.** The stored transcript hash isn't mixed into transport keys nor used as AAD on the first frame — a cheap splice-resistance improvement that's still TODO (see [crypto-and-handshake.md](./crypto-and-handshake.md)).
- **No key rotation / ratchet** within a long-lived session; no PSK in the handshake. Re-handshakes reset counters but don't continuously rotate.
- **Unaudited.** Reviewed only by unit tests, not an external audit.

### NAT traversal is best-effort
`PunchRequest`/`PunchHint` provide simultaneous-open signaling and relay covers failures, but there's no full ICE / port-prediction — symmetric-NAT pairs typically fall back to relay (slower, server sees traffic volume). `Ping`/`Pong` keepalive and direct-path confirmation are now dispatched in the agent: idle session-ready peers get an encrypted empty-`Data` probe (proves path *and* keys), a handshake-in-flight peer gets plaintext Pings; stale sessions (no authenticated reply for 3× the keepalive interval while sending) are torn down and re-handshaked.

### Server is a single point of failure & metadata sink
- Network definitions (IDs, PSKs, subnets, leases) persist in `networks.json`; **live membership is still in-memory** — a restart forces every node to re-register and re-handshake, and overlay IPs are re-leased from the persisted lease map (stable across restarts only while the lease is fresh).
- The server (and anyone watching it) sees connection timing and which members exchange traffic — standard VPN-metadata caveat for any relay/coordination design.

### Data-plane DoS surface
Inbound UDP is filtered only by the 4-byte magic before parsing; there's no rate limiting or proof-of-work on `WhoAmI`/relay requests, so a spammer can burn server send bandwidth toward recorded endpoints (bounded amplification — frames aren't enlarged). Registration has no throttling either. The embedded DNS server has a small per-connection buffer bound but no rate limiting, and the web API has none at all (mitigation: don't expose it beyond localhost).

### Scope limits
- **IPv4 only** (`ExtractDestination` reads an IPv4 header; overlays are `100.64.0.0/16` + `100.65.x.0/24` per network).
- Linux nodes only for the real TUN path (macOS/Windows not implemented); tests use in-memory loopback TUNs.

### Web management UI

- The UI/API is plain HTTP guarded by a **single bearer token**, bound to 127.0.0.1 by default. If you expose it beyond localhost (`--web-host`, reverse proxy), anyone who obtains the token can read device names + overlay IPs, remove devices and mint join configs (which contain the network PSK — i.e. full join capability). There is no rate limiting, no audit log, no session or revocation.
- Prefer access over an SSH local-forward / VPN; pin the token (`--web-token` / `IDNET_WEB_TOKEN`) and treat it like a credential. Rotation = restart with a new value.

### DNS by name

- The zone answers from the **live directory**: anyone reaching the UDP port can enumerate *online* device names (hostnames — potentially identifying) and their overlay IPs, per network. Offline members are NXDOMAIN. This grants no join or talk (that still requires the network PSK), but treat the DNS port as "reveals who is online and under what name".
- Foreign names are REFUSED (no upstream forwarding), so pointing a resolver at the server for `idnet.` is safe; a full-tunnel member's `--dns <vps>` additionally routes those queries through the mesh to an exit node.

### Multi-network isolation

- Server-side isolation (directory, join/leave broadcasts, punch hints, relay, `whoami`) is per-network and enforced: a node keypair can join **one** network per server, and the relay drops cross-network frames (src and dst must share a network).
- The **data plane itself is not partitioned by network** — it authenticates by static key, not by membership. Two nodes from different networks could still complete a direct handshake if they learned each other's public keys and endpoints out of band (e.g. via a shared exit node or VPS). Multi-network is therefore *management and routing* isolation (who is listed, who may join, what the server forwards), not a cryptographic boundary between groups that distrust each other's endpoints. For that, run separate servers.

## Roadmap to close these gaps
Per-device certs + ACLs · endpoint verification via control channel · bind handshake transcript into transport keys / first-frame AAD · full ICE hole-punching with port prediction · periodic rekey of healthy sessions (stale-session teardown exists, scheduled rotation doesn't) · IPv6 · config file + systemd service · rate limiting on the server's UDP/DNS surface · web UI hardening (HTTPS, per-device tokens, audit log) · multi-relay failover (DERP-style) and HA coordination.
