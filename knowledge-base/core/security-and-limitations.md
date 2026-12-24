---
type: Reference
title: Security model & limitations
description: Trust model, what the client ↔ server session layer and the data plane protect, residual risks, known limitations, and roadmap.
tags: [security, limitations, trust-model]
status: stable

generated: { by: agent/128-qwen4-35b-a3b, at: 2026-12-24T18:06:38Z }
sources:
  - id: spec-439
    resource: https://github.com/idchrono/id-network/issues/439
    title: 'Server: an unreadable security.json silently turns 2FA off — fail closed for web sign-in with a named recovery, keep serving'
  - id: spec-430
    resource: https://github.com/idchrono/id-network/issues/430
    title: 'Docs: correct the CipherState Reset, transcript-binding and wire-uniformity claims that contradict the code'
  - id: spec-334
    resource: https://github.com/idchrono/id-network/issues/334
    title: 'Server: restore the always-on embedded exit node (gateway role, NAT, #213 approval) — the server decrypts and egresses exit traffic again once its `server` record is approved; coordination-only means revoking that approval, not uninstalling anything'
  - id: spec-318
    resource: https://github.com/idchrono/id-network/issues/318
    title: 'Mesh liveness: keep one-way flows'' sessions, monotonic heartbeat clock, wakeable reconnect backoff'
  - id: spec-314
    resource: https://github.com/idchrono/id-network/issues/314
    title: 'Close the web-admin 2FA gaps: pre-2FA sessions, TOTP brute force and replay, unbounded login body'
  - id: spec-313
    resource: https://github.com/idchrono/id-network/issues/313
    title: "Coordination admission: refuse replayed in-window m1s, keep out-of-order control frames non-fatal, cap the data-link trial-open"
  - id: spec-236
    resource: https://github.com/idchrono/id-network/issues/236
    title: "Server CLI slim-down — admin bind + trust-proxy list moved from flags to settings/Web UI, flood guard always on, admin token never on argv; surface documented in Security model & limitations"
  - id: spec-220
    resource: https://github.com/idchrono/id-network/issues/220
    title: 'Join/config fetch: reject plain-http URLs to non-private addresses (TLS-or-LAN transport guard)'
  - id: spec-211
    resource: https://github.com/idchrono/id-network/issues/211
    title: "Secrets at rest and in logs: atomic 0600 everywhere, dirs 0700, live join URLs and token leaks closed"
  - id: spec-213
    resource: https://github.com/idchrono/id-network/issues/213
    title: "Server admission hardening: pre-auth rate limits and a server-approved gateway role"
  - id: flood-guard
    resource: src/IdNet.Core/Coordination/FloodGuard.cs
    title: token-bucket admission gates (accept / handshake / rekey / UDP trials) + per-source log throttle
  - id: spec-189
    resource: https://github.com/idchrono/id-network/issues/189
    title: "Strip the built-in internet exit: the server's embedded mesh node loses the gateway role (device exit-node → server)"
  - id: issue-180
    resource: https://github.com/idchrono/id-network/issues/180
    title: 'Remove the obsolete advertised LAN subnets feature (wire, API, routing, rules)'
  - id: spec-197-join-link-replacement
    resource: https://github.com/idchrono/id-network/issues/197
    title: "Server web UI: regenerate the join link of an already-connected device — replace its identity, warn that the previous config stops working"
  - id: plan-server-ux-silent-state-traps
    resource: https://github.com/idchrono/id-network/issues/81
    title: "Server UX 1/4: eliminate silent-state traps — <data>/web-token (0600) for the generated admin code; non-consuming /join/{token}/status; join-link re-issue burns the old token"
  - id: plan-per-client-keys
    resource: https://github.com/idchrono/id-network/issues/17
    title: "Per-client keys: replace the network pre-shared key with Noise IK client↔server sessions (import-only profiles)"
  - id: control-session
    resource: src/IdNet.Core/Protocol/ControlSession.cs
    title: client ↔ server Noise IK session (handshake, sealed control transport, rekey)
  - id: server-key-store
    resource: src/IdNet.Core/Coordination/ServerKeyStore.cs
    title: <data>/server-key.json — the server static key (minted once, 0600, never re-minted)
  - id: coordination-server
    resource: src/IdNet.Core/Coordination/CoordinationServer.cs
    title: silent admission, replay table, UDP session lookup (endpoint + trial), relay re-seal + anti-spoof
  - id: plan-relay-only
    resource: https://github.com/idchrono/id-network/issues/15
    title: 'Data plane: relay-only — remove the direct peer-to-peer path and all code it leaves dead'
  - id: plan-remove-compat
    resource: https://github.com/idchrono/id-network/issues/5
    title: Remove all backward-compatibility and migration code
  - id: web-auth-endpoints
    resource: src/IdNet.Server/Web/AuthEndpoints.cs
    title: Central session gate + /api/auth/* and /api/security/* routes (plan server-web-2fa-totp)
  - id: security-service
    resource: src/IdNet.Server/SecurityService.cs
    title: TOTP secret lifecycle, RAM-only session store, per-source login lockout
  - id: server-program
    resource: src/IdNet.Server/Program.cs
    title: Masked admin code in every startup log line; weak-code Warn; trust-list parse — env exit 2 at boot, settings list live via the Web UI card (plan admin-public-exposure-hardening, moved off the flag by spec #236)
  - id: plan-lan-direct
    resource: https://github.com/idchrono/id-network/issues/178
    title: 'Data plane: LAN-direct — peers in the same subnet talk directly, bypassing the relay'
  - id: issue-192-server-web-host
    resource: https://github.com/idchrono/id-network/issues/192
    title: 'Server web UI: opt-in bind address with deploy and firewall support (the bind later became a settings.json-backed Web UI setting in #236 — the issue itself was filed before the rename)'
---

# Security model & limitations

Honest assessment of what idnet currently protects and what it does **not**. Read this before using it on anything sensitive — the crypto is purpose-built and unaudited, and membership/ACLs are MVP-grade.

## Trust model (as implemented)

- **No shared network secret.** Since [#17](https://github.com/idchrono/id-network/issues/17) there is no network-wide key: a config holds only its own device's private node key plus the **server's public key** (`serverPubHex`). The former network PSK (membership MAC + shared stealth key) is removed.
- **The server static key** (`<data>/server-key.json`, minted on first boot, 0600, never silently re-minted) is the server's identity: every client authenticates the server by it in the session handshake, so whoever holds its private half can impersonate the server to every client (see [residual risks](#residual-risks-of-the-session-layer)).
- **Secrets on disk follow one rule.** Every credential file is BORN 0600 through the atomic `ServiceFiles.WriteSecretFile`, state dirs are 0700, a loose file from an older build is tightened on load (never a startup refusal), join-URL fetch errors carry `/join/<redacted>/...` instead of the token, and a `--web-token` on argv (client-only — the server flag is gone since #236) earns exactly one Warn whose shape cannot echo the value — see [secrets-at-rest.md](secrets-at-rest.md).
- **Per-device identity (all clients).** Every device is bound to a **server-minted X25519 node key** (stored as `nodeIdHex`/`pubKeyHex` in `clients.json`): the session handshake proves the key, and the server admits the client only if the record for that key exists, is unrevoked, and the pubkey matches. This gives **per-device revocation** (see [server.md](../server/server.md)). A locally generated keypair cannot join.
- **Nodes trust their long-term X25519 static key.** The NodeId is its fingerprint; peers authenticate each other via the handshake using those keys (see [crypto-and-handshake.md](crypto-and-handshake.md)).
- **The server is trusted for coordination — and, once its gateway approval is in place, for exit traffic.** It relays member-to-member frames as opaque ciphertext and holds no peer session keys, so member-to-member traffic stays end-to-end and the server gains its own node identity, not anyone else's. Its embedded mesh node (device `server`) is the mesh's **built-in internet exit** since [#334](https://github.com/idchrono/id-network/issues/334): it always advertises the gateway claim, and once the operator approves the `server` device record ([#213](https://github.com/idchrono/id-network/issues/213)) the traffic a full-tunnel member sends to it is decrypted at this host and NATed out its interface — the same exposure an external gateway carries. Until that approval the node opens nothing beyond its own traffic. External gateway hosts (`idnet-client-linux --exit-node`) remain an equivalent exit anywhere their operator wants egress — see [Exit-traffic trust](#exit-traffic-trust-the-built-in-exit-and-external-exit-nodes). While members are not LAN-direct, their frames transit the server, which sees *who talks to whom*, how much and when, and it controls directory data and where each member's frames are delivered (see below). LAN-direct frames (plan #178) skip the server entirely — a different observer sees them instead, on the local network ([LAN-direct paths](#lan-direct-paths-plan-178)).

## What the data plane does protect

Between two nodes that completed a handshake:
- **Confidentiality & integrity of every packet**, end-to-end (ChaCha20-Poly1305; the server relays opaque bytes — frames addressed to a gateway member are opened only at that member's host, per the exit-role trust note).
- **Peer authentication** on session completion — an attacker lacking the right static keys can't establish a working session.
- **Forward secrecy per handshake** from ephemeral X25519 (`ee`, `es`).
- **Replay protection**: counter bound into each frame's AEAD + 64-frame sliding window.

## What the client ↔ server session layer protects (per-client keys)

Every byte between a node and the server — control TCP, UDP datagrams, the TCP data-link — rides that node's own Noise IK session ([PROTOCOL.md](PROTOCOL.md#session-layer-client--server)):

- **Per-client keys.** Each client's traffic to the server is sealed under keys only that client and the server hold; the relay opens a frame with the sender's session and re-seals it with the recipient's. A leaked or revoked config therefore exposes only that one client: it gives no key to open, fingerprint or inject other clients' traffic, and a revoked key is refused at the next handshake.
- **No answers to probes.** Anything that is not an authenticated m1 from a recorded, unrevoked key with a fresh timestamp — wrong server key, garbage, a plain JSON `register`, a replayed m1 (one whose stamp the server already accepted for that node — see the restart residual below), an unknown or revoked key — is answered with **nothing**: the server closes the TCP connection without writing a byte (the reason goes only to its log). UDP datagrams that open under no live session (garbage, plain envelopes, replays, foreign or retired keys) are dropped without a reply; there is no plain `WhoAmI` / `WhoAmIResp` any more. m1 / m2 carry Elligator2-encoded ephemerals and random padding, and every later frame has a random nonce and an encrypted sequence number, so the bytes after each length prefix carry no constant pattern or counter. The TCP paths are not uniform from byte 0: every control frame starts with a plaintext 4-byte big-endian length (handshake frames always begin `00 00`, transport frames `00`) and every data-link frame with a plaintext 2-byte length — a stable marker a length-aware DPI can key on. UDP datagrams carry no length prefix.
- **Forward secrecy of the outer layer.** Session keys come from ephemeral X25519 and are replaced on every reconnect and every 5 minutes (rekey); stealing a node key or the server key later does not decrypt recorded sessions.
- **Replay protection.** m1 carries a TAI64N stamp that must be newer than the last accepted one for that node (the floor) — or be an **unseen** stamp strictly inside a **5-minute past window** of it (`Tai64N.MaxFutureSkew`, [#269](https://github.com/idchrono/id-network/issues/269)), so a client clock that steps backwards (VM snapshot revert, NTP step) recovers on its own with a fresh stamp. Since [#313](https://github.com/idchrono/id-network/issues/313) the per-node replay table (`Tai64NReplayFloor`) remembers every stamp it accepted inside that window (up to 64, pruned once they fall to `floor − window`), so **any already-accepted stamp is a replay** and is refused — on registration and on rekey alike — and a recorded m1 can no longer be replayed to evict the live session; a stamp at or older than the window edge stays refused, the floor itself never moves backwards, and while 64 in-window stamps are remembered only a strictly newer stamp is admitted; control frames have a strict sequence; UDP / data-link datagrams have a 64-entry window per session and direction.
- **Anti-spoof at the relay.** A datagram is relayed only if its inner `srcId` is the node whose session opened it, and a member's relay target (`ObservedUdp`) moves only on datagrams that open under its **current** session.
- **Unchanged inner layer.** Member-to-member payloads keep their own end-to-end XK-like session inside; the server cannot read them (except the exit traffic it serves itself, see the trust model).

### Residual risks of the session layer

- **Custom protocol, no external audit.** The handshake is the standard `Noise_IK_25519_ChaChaPoly_SHA256` pattern with test vectors (#16), but the session framing, key schedule, rekey and relay re-seal are our own design, reviewed only by tests (vectors, a 2000-handshake bit-frequency test, admission / replay / rekey / soak tests) — not by an external audit.
- **Replay after a server restart.** The per-node replay table (floor + accepted in-window stamps) lives in memory. After a restart it is empty: one m1 recorded before it can get one m2 answer (the same limitation as WireGuard), and for about 5 minutes after the client's first post-restart handshake an m1 recorded shortly before it is still an unseen in-window stamp — admitted once per recorded m1, which rebinds the member and so **evicts that client's live session** (the client reconnects). The attacker cannot complete the session (it lacks the client's private key). While the server runs, an already-accepted stamp is always refused ([#313](https://github.com/idchrono/id-network/issues/313)); the one other gap is an m1 the server **never received** (lost in transit): it is not in the table, so an observer who recorded it can replay it once inside the window. Persisting the table is on the roadmap. Residual: a client clock jumped back **more** than those 5 minutes is refused until a **server** restart clears the table.
- **UDP trial-decryption cost (gated since [#213](https://github.com/idchrono/id-network/issues/213)).** A datagram from an endpoint with no known session costs up to N AEAD opens (N = active sessions, newest first — microseconds each, tens of sessions in a home lab). The residual cost is bounded now: the flood guard spends one trial token per unmapped-source datagram (per source **50/s, burst 100**, plus a **1000/s, burst 2000** global bucket) and a datagram over budget is dropped **before** any trial decryption, never answered (`FloodGuard.TryAdmitUdpTrial`; the guard has been **always on** since [#236](https://github.com/idchrono/id-network/issues/236) removed its off switch — see [server.md](../server/server.md#server-admission-hardening-floodguard-213)).
- **Join link over plain HTTP — refused off-LAN since [#220](https://github.com/idchrono/id-network/issues/220); the override re-opens the swap risk.** The join link delivers the config (the device's private key and the server public key) through the client's `ClientConfig.FetchAsync`, which enforces the transport policy *TLS-or-local-network*: over plain `http://` it fetches only to a **private** destination — loopback, the literal `localhost`, RFC1918, link-local, or the CGNAT mesh-overlay space `100.64.0.0/10` (so `http://100.64.x.y:8787/join/…` over the tunnel and LAN servers keep working) — decided from the URL literal, never from DNS. Any other host over plain `http://` is refused **before a request is sent**, with the stable sentence `insecure config url:` naming `https://` as the fix (the desktop `/api/import-link` answers 400 with it, the Android join toast shows it verbatim). The operator escape hatch is CLI-only: `--allow-insecure-config-url` / env `IDNET_ALLOW_INSECURE_CONFIG_URL`, each use logging one `Warn`; the desktop web UI import and Android have no override. With the override the old caveat stands in full — an on-path attacker reads the key or swaps `serverPubHex` and acts as the server for that device (trust on first fetch). The operational answer stays the TLS reverse proxy ([web-admin-public-exposure](../guides/web-admin-public-exposure.md), [deploy-run](../guides/deploy-run.md#per-client-session-keys-server-key-file-and-reissuing-configs)); classifier `IpPrivacy` in `IdNet.Core/Net`.
- **Server key loss or compromise.** Losing `server-key.json` means every config must be reissued (a new key is minted; old configs fail their handshake silently). A stolen server key lets the thief impersonate the server to clients and decrypt **future** handshakes it can intercept; past sessions stay safe (forward secrecy).
- **Backups are secret.** A backup archive contains `server-key.json` and `clients.json`: treat every archive as a credential dump.
- **Refusal timing is not padded.** A refusal closes immediately (only a connection that sends nothing waits for the 30 s first-frame bound). The close carries no reason, but its timing is not made uniform.
- **Metadata stays visible.** An observer still sees a TCP connection and UDP datagrams to the server's port, their sizes (padded by at most 64 / 32 B) and timing; the server sees who talks to whom.

## Known limitations & attack surface (MVP)

### Membership / access control
- **Web-UI clients: per-device identity + revocation.** Each device added in the UI is bound to a server-minted node key; "Revoke" marks the record revoked, evicts the live session, and makes every later handshake of that key fail silently — the leaked/lost config stops working **without** touching any other device (there is no shared secret to rotate). The node key's private half leaves only through the device's one-time join link (the config behind it), and the record stores only the fingerprint.
- **Admission = a recorded key.** Joining needs the private half of a recorded, unrevoked node key — minting one needs the web admin token. Impersonating a recorded device needs that device's private key (the handshake proves it). *Path forward:* Ed25519 device certs signed by a network CA + per-peer access control in the directory.
- **No ACLs between members.** Every member of a network can reach every other member of that network; revocation removes a device, it does not scope what the remaining devices may talk to.
- **The gateway role is server-approved, not self-declared (#213).** A registration may *claim* the gateway role (`Register.Gateway`, set by `--exit-node`, and always set by the server's own embedded node since [#334](https://github.com/idchrono/id-network/issues/334)), but the role a receiver acts on is the conjunction **claim && approval**: the operator approves the device record (`approvedGateway` in clients.json, toggled in the web UI's devices table). An unapproved claim registers fine and runs as a plain member — the directory carries it as such, receivers drop its foreign-source packets, and the server logs one Warn at registration ("gateway claim without approval"). **Upgrade note (migration (a)):** after upgrading to a #213 server, every external exit-node host runs as a plain member until its device is approved in the web UI — the server warn at registration and the client doctor's `gateway-approval` check name the missing approval ([diagnostics-doctor](../features/observability/diagnostics-doctor.md)); approvals survive restarts with the store, a device that never claims stays plain. **The `server` record follows the same rule (#334):** the built-in exit is always claimed and never auto-approved, so a fresh install or a pre-#334 upgrade needs that one approval in Devices before its exit carries traffic — the same action that later revokes the role for a coordination-only server.

### Relay target is bound to the session
The data plane is relay-only, so the server delivers every frame addressed to a UDP member to that member's `ObservedUdp` — the source address of the last `WhoAmI` or relayed frame that **opened under the member's current session** (`CoordinationServer.RecordObserved`). Knowing a node id is no longer enough to move it: a datagram must be sealed under that member's session keys, its inner `srcId` must match, and a replay fails the window. (Before #17 anyone could spoof a plain envelope and blackhole a member.) Residual: an on-path attacker who can rewrite source addresses of the member's genuine datagrams (or capture one and deliver it from elsewhere before the original arrives) can move the relay target until the next genuine datagram moves it back — the same roaming trade-off as WireGuard; it still gets only ciphertext. Members on the tcp transport are unaffected (frames go to their bound data-link, which needs the session's link keys and the registration's `DataToken`).

### Handshake hardening gaps (peer ↔ peer session)
- **Handshake→transport binding is implicit.** The stored transcript hash isn't mixed into transport keys nor used as AAD on the first frame — a cheap splice-resistance improvement that's still TODO (see [crypto-and-handshake.md](crypto-and-handshake.md)).
- **No key rotation / ratchet** within a long-lived peer ↔ peer session. Re-handshakes reset counters but don't continuously rotate. (The outer client ↔ server session does rekey every 5 minutes.)
- **Unaudited.** Reviewed only by unit tests, not an external audit.

### Server is a single point of failure & metadata sink
- **It is the default data path.** Relayed traffic crosses the server twice (in and out), so a server outage stops it — but not every frame does: same-subnet members that already talk over the [LAN-direct lane](#lan-direct-paths-plan-178) (or can handshake from the outage directory cache) keep exchanging frames while the server is down. The server's bandwidth still bounds everything the relay carries, and every path not on one shared LAN.
- The network definition (id / name / subnet only) persists in `networks.json`, the server static key in `server-key.json`, and client records (node key fingerprints, revocation) in `clients.json`; **live membership, sessions and the handshake replay table are in-memory** — a restart forces every node to re-register with a fresh handshake, but recorded clients reconnect with the same config and are admitted from the persisted record. The embedded server node re-registers from its persisted keypair (`<data>/server-node-key.json`) with its previous overlay IP.
- The server (and anyone watching it) sees connection timing and which members exchange traffic — the standard metadata caveat for any relay/coordination design. Since [#334](https://github.com/idchrono/id-network/issues/334) it can also see a member's exit traffic when its built-in exit is approved (the embedded node carries the gateway role then): that plaintext is visible at this host, exactly as it is at an external gateway host running the exit role (see the trust model). Until the `server` record is approved it sees none of it.

### LAN-direct paths (plan #178)

Same-subnet members may exchange data-plane frames without the server. What that costs:

- **The LAN is a new observer.** A direct frame is the bare envelope: its `srcId`/`dstId` and the envelope header are **plaintext on the local network** (the IP payload stays end-to-end encrypted by the peer ↔ peer session — nothing the relay could read is revealed there). Anyone on-path on the shared LAN learns which two nodes talk, how much and when, and can attempt to impersonate an id only in the sense the relay could never prevent: nothing. The outage-gated raw `HsInit` acceptance trusts the **source address** matching the target's announced candidates while on-link — an attacker on the LAN can spoof source addresses; what the handshake yields for them is the same as for anyone: frames they still cannot read.
- **The ledger goes partially blind.** Direct transfers cross neither the relay nor `relayed=` counters; the server dashboard carries the footnote ("only traffic relayed through this server is counted — direct peer-to-peer transfers are not visible here").
- **Revocation timing.** While the server is reachable, revocation and `peer-left` propagate within seconds and drop the pin + candidates, and the directory cache is rewritten — the same seconds the relay path already had. During an **outage** the cached directory is the authority: a member revoked moments before the outage stays handshake-able by its same-subnet peers until the cache is rewritten (the cache only tracks the last successful directory view), and an already-pinned direct session keeps flowing until each side's keepalive/session teardown or a lost peer notice. The raw-handshake budget (5/min per source, 10/min global) bounds churn, not stale-trust duration.
- **Off by request.** `direct = off` on either side removes every claim above: that side announces no candidates and honors none, byte-for-byte the relay-only behavior.

### Data-plane DoS surface
Inbound UDP is filtered by AEAD: a datagram must open under a live session (one open for a known source endpoint, up to N opens — one per active session — for an unknown one; see [residual risks](#residual-risks-of-the-session-layer)). Nothing unauthenticated is answered or relayed, so an outsider can no longer make the server send toward recorded endpoints; a recorded client can still make it relay its own traffic (no rate limiting or proof-of-work). Server-side admission is budgeted by the [#213](https://github.com/idchrono/id-network/issues/213) **flood guard** (all rates defaults, **always on** — the `on|off` switch was removed by [#236](https://github.com/idchrono/id-network/issues/236)): TCP accepts 5/s per source (burst 20) and 100/s global (burst 200), m1 handshakes 3/s per source (burst 20) — over budget closes the socket with zero bytes written, so the refusal stays silent; rekeys are budgeted 2/min per live session (burst 4) and over-budget rekeys are silently ignored — the server keeps the session and sends no `rekey-ok`, and a `MeshNode` client treats that as `rekey-timeout` after `RekeyTimeout` (30 s) and reconnects with a full handshake ([#318](https://github.com/idchrono/id-network/issues/318)); the trial-decryption path is bucketed as above; and the five families of unauthenticated-connection log lines are throttled per source into 1-minute windows with a suppressed-count fold-in. (The client-side LAN-direct raw handshakes **are** throttled too — 5/min per source, 10/min global — but only while the server is unreachable; see [LAN-direct paths](#lan-direct-paths-plan-178).) The clients' local DNS resolvers have a small per-connection buffer bound but no rate limiting, and the web API has none outside its login route (failed logins cost a uniform 1 s delay; 5 failures in 60 s lock a source out for 60 s — see [Web management UI](#web-management-ui); mitigation: don't expose it beyond localhost).

### Scope limits
- **IPv4 only** (`ExtractDestination` reads an IPv4 header; the overlay is `100.64.0.0/16`).
- Linux and macOS nodes for the real TUN path (Windows not implemented); tests use in-memory loopback TUNs.

### Web management UI

- The UI/API is plain HTTP guarded by a **single bearer token** — upgradeable to two-factor (the next three bullets), but with 2FA off everything below is the whole story — and its bind address is **127.0.0.1 by default** (admin access from outside normally goes through `ssh -L`); the Web UI bind setting (`webHost` in `<data>/settings.json`, restart-applied since [#236](https://github.com/idchrono/id-network/issues/236) removed the `--web-host` flag) can widen it to an explicit IP or `0.0.0.0`, but that is an explicit operator choice — the UI is plain HTTP with no built-in TLS, so the admin code and TOTP codes travel unencrypted and anyone on that network reaches the login page (one startup Warn says so). Anyone who obtains the token can read device names + overlay IPs, revoke devices, and mint new client configs — each of which carries a **fresh private node key** plus the server's public key, i.e. full join capability for as many devices as the attacker mints. There is no audit log. Publishing the endpoint through a TLS reverse proxy is supported but strictly opt-in: point Nginx Proxy Manager at the loopback port and put that proxy in the **trust-proxy list** (Web UI `server access` card, live; env `IDNET_WEB_TRUST_PROXY` hard-overrides at boot) so X-Forwarded-For / X-Forwarded-Proto are believed only from those peers (empty list ⇒ forwarded headers never trusted); see [web-admin-public-exposure](../guides/web-admin-public-exposure.md).
- **Optional TOTP two-factor authentication (plan server-web-2fa-totp).** Turned on from the SPA's Security tab: `POST /api/security/totp/setup` mints a secret (QR via the otpauth URI), confirming one current authenticator code enables 2FA and persists flag + secret to `<data>/security.json` (created 0600). While enabled, a central session gate installed before all routing guards every `/api/` route except `GET /api/auth/status` and `POST /api/auth/login`: the raw admin token alone authenticates **only login**, and a successful login (token + current 6-digit code) returns a short-lived **session** token — 30-min *sliding* TTL (activity extends it), RAM-only (stored as SHA-256 hashes, so a heap dump yields nothing usable), capped at 1000, dropped on disable and on every server restart by design. The session rides `Authorization: Bearer` or the SSE-friendly `?session=` query — and since the SSE stream is one long-lived request rather than a sequence of them, the server revalidates that captured credential on every keepalive tick ([#278](https://github.com/idchrono/id-network/issues/278)), so a disable or an expired TTL closes an already-open stream within ~15 s instead of letting events reach a revoked operator indefinitely; the static UI catch-all and `/join/…` stay public regardless of 2FA state. Failed logins cost a uniform 1 s delay (wrong-token and wrong-code are indistinguishable), and 5 failures within 60 s lock that source out for 60 s (a success clears its history) — admission is atomic, so failures plus attempts in flight never exceed 5, and an IPv6 source is its `/64` ([#314](https://github.com/idchrono/id-network/issues/314)). Against guessing spread across many sources, 10 logins with the correct token but a wrong code within 15 min suspend all code checks for 15 min and log one Warn naming a likely token compromise (a wrong token never counts, so only a token holder can trigger it); a used code is rejected (RFC 6238 replay guard, RAM-only), the login body is capped at 4 KiB, and confirming 2FA drops every session minted while it was off. Since [#439](https://github.com/idchrono/id-network/issues/439) an **unusable** `security.json` — present but unreadable by the service user (a root-run copy or restore leaves one), invalid JSON, empty after a crash, or `enabled` without a decodable secret — **fails closed**: the gate stays up (`GET /api/auth/status` still answers `totpRequired: true`), no code is accepted, and `POST /api/auth/login` answers a uniform `503` naming the recovery — without evaluating the token, so the right and the wrong token get the byte-identical answer. One Error line names the failure class and the fix (never file bytes or secret material); the process keeps serving everything that does not depend on the admin UI (coordination, relay, join links, downloads). A **missing** file stays two-factor off — a fresh install, and what the documented restore semantics depend on (archives carry no `security.json`). Before #439 every such file earned one Warn and started with 2FA off — a silent downgrade to single-factor nobody decided on. With 2FA off nothing changes — today's bare-token behavior stays intact.
- **What TOTP over plain HTTP does and does not buy.** It defends the *static* credential: a stolen admin token is no longer sufficient by itself — the attacker also needs a current code from the device. But transport is still plain HTTP, so an **on-path attacker who observes one live login sees both halves** (the typed token and the fresh code) and can mint their own session (since #314 the observed code cannot be replayed once the operator's login used it, but the session token in that login's response is just as visible); the second factor adds nothing confidential in flight. Until the roadmap's HTTPS lands, treat a login like typing a password on an open network: log in over `ssh -L` or behind a TLS reverse proxy — a plain widened LAN bind (the bind setting) exposes the login to its network — and if the token was exposed while an attacker could watch logins, rotate it (env `IDNET_WEB_TOKEN` / the installer's `--web-token-stdin`) and re-enroll.
- **Recovery without backup codes — by design.** There are no one-time/backup codes. Lost authenticator ⇒ host access + `--web-totp-reset`: before anything starts the server erases the stored secret, disables 2FA, logs one line and serves normally. Root on the host therefore remains the ultimate authentication factor for the admin UI. An unusable `security.json` follows the same rule since [#439](https://github.com/idchrono/id-network/issues/439): it fails closed — the gate stays up and sign-in is refused (`503`) until an operator on the host **fixes the file** (readable by the service user, mode 0600) or **removes it** as root (equivalent to `--web-totp-reset`: two-factor then starts off; re-enroll) and restarts. The fail-open it replaced was a second, undocumented recovery that needed nobody.
- Prefer access over an SSH local-forward or the mesh itself; pin the token (env `IDNET_WEB_TOKEN`; the installer stores a pin in `/etc/idnet/web.env` — argv is never a token source since #236) and treat it like a credential. Rotation = change the pin and restart. Without a pin the generated code lives in **`<data>/web-token`** (0600 — since #236 the file is *read back*, so the code survives restarts; logs only ever carry the mask; plan [#81](https://github.com/idchrono/id-network/issues/81)). Revoking a minted device is the remediation for a leaked *config*; rotating the token is the remediation for a leaked *admin code*.

### One-time join links (`/join/<token>`)

- The join link is a **bearer credential**: it delivers the device's private node key (and the server's public key,
  `serverPubHex`) to whoever redeems it. Mitigations: ≥128 bits of entropy (16 random bytes), **single-use** (atomic redemption — the first
  import burns it, even within the window), **10-minute TTL**, revocation check at redeem (revoking the device kills
  its unspent link), in-memory only (never persisted, dropped on server restart), never logged,
  `Cache-Control: no-store`, pending-link cap (1000). Brute force is infeasible at 128 bits; there is no rate limiting
  (same as the rest of the API). Since plan [#81](https://github.com/idchrono/id-network/issues/81) a public
  **non-consuming** `GET /join/{token}/status` probe answers liveness and the why-dead reason so the join page can
  speak plainly; it never burns anything, and its (narrow) cost is stated here: whoever holds a token can ask whether
  it is still redeemable — including for a since-revoked device (the revocation check stays at redemption only) —
  which is exactly what holding the credential already implies. Re-issuing a never-connected device's link
  (`POST /api/clients/{id}/join-link`) atomically invalidates the old token rather than accumulating copies. Since plan
  [#197](https://github.com/idchrono/id-network/issues/197) the same endpoint can also **replace an already-connected
  device's identity** (only with the explicit `{"replace":true}` body, after the admin confirms it in the Devices row):
  the old node keypair stops working at its next handshake, every pending link of the device is burned and its live
  session is evicted — a lost or leaked config is retired instead of remaining a second usable credential.
- **Transport caveat (the big one)**: like the admin UI, the join endpoints are **plain HTTP by default**. On an
  exposed server the key hand-over is readable by an on-path attacker unless the web UI sits behind TLS (a reverse
  proxy). The admin UI no longer displaying the key does **not** change the in-flight exposure of
  `GET /join/{token}/config`. An on-path attacker can also **swap `serverPubHex`** for its own key and pose as the
  server to that device. Until the roadmap's optional HTTPS lands, treat a join link like a password in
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
  trust level as the exit traffic itself); `dns-forwarding` moves it to DoH over TLS (or to a plain server the user configured, [#135](https://github.com/idchrono/id-network/issues/135)) from the client's own connection,
  invisible to the exit node. Either way the server no longer sees every member's queries in plaintext — only what
  tunneling itself necessarily carries.

### Inbound source-IP anti-spoofing (`InboundSourcePolicy`)

AEAD proves *which peer* sent a frame, but not that the inner IPv4 source address belongs to that peer. Without a
check, any member could inject packets "from" another member's overlay IP, fooling every receiver-side service that
trusts the overlay source. `InboundSourcePolicy.Evaluate` enforces
on every decrypted inbound packet:

- src == sender's overlay IP → **Allow**.
- Any other src in the overlay space (`100.64.0.0/10`) → **DropSpoofedOverlay** (gateways included — a gateway's
  legitimate traffic carries its own overlay IP or a non-overlay source, never another member's).
- Non-overlay src from a gateway → **Allow** (internet/LAN replies carry public or LAN sources). "Gateway" here is the **effective** role since [#213](https://github.com/idchrono/id-network/issues/213) — claim && server approval (see [Membership / access control](#membership--access-control)); an unapproved claim is a plain member here and its foreign-source packets are dropped.
- Non-overlay src from a non-gateway → **DropForeignSource** (only gateways carry internet replies).
- Sender has no overlay IP yet → **DropUnknownPeer**.
- Truncated / bad IHL / non-IPv4-non-IPv6 version → **DropMalformed**.
- IPv6 → **Allow** unchanged (the overlay is IPv4-only; nothing inside it can be impersonated over v6).

Pure and allocation-free (`ReadOnlySpan<byte>` + `stackalloc`), called per packet on the data-plane hot path.
The protection is receiver-side. The gateway promotion race (a node becomes a
gateway mid-session) is safe: the verdict re-evaluates per packet against the current directory entry.

### Exit-traffic trust (the built-in exit and external exit nodes)

- **The built-in exit is the server itself ([#334](https://github.com/idchrono/id-network/issues/334), reversing [#189](https://github.com/idchrono/id-network/issues/189) by explicit decision).** The server's embedded mesh node always advertises the gateway claim, and once the operator approves the `server` device record the traffic a full-tunnel member sends to it is **decrypted and egressed at this host** through its WAN — foreign-name DNS in the `system` mode included, since that is ordinary tunneled :53 traffic (the node still serves no DNS port). The exposure is the same one an external gateway carries, now on the coordination server: whoever holds the host reads that traffic. The trust model's other half is unchanged — ordinary member-to-member frames stay opaque ciphertext, because the server holds no peer session keys.
- **The approver is the control, and the plumbing is not.** The forwarding + MASQUERADE setup runs at every start (`ip_forward` at runtime, idempotent `IDNET`/`IDFWD` chains for `100.64.0.0/10`) and is deliberately **not** gated on approval: approval gates discovery/routing, host state does not follow it. A failed setup is an Error plus `exitNat: {ok: false, reason}` on [`GET /api/server/mesh`](../server/web-api-contract.md#get-apiservermesh--the-embedded-nodes-status-and-exit-admin) and the Mesh access card — egress broken, the node still up; a crash that leaves chains re-converges on the next start and the uninstaller drains them (#247).
- **Coordination-only = revoke the gateway approval.** An operator who does not want the server to egress anything clears `approvedGateway` on the `server` record in Devices (no CLI flag, env var or setting exists — the role is always on). The live directory entry demotes at once, full-tunnel members fall back to another approved gateway or drop their non-mesh traffic per the leak guard, and the server decrypts nothing of theirs again — while the forwarding/NAT stays installed and the node keeps its overlay address, mesh listener and admin reachability. The host plumbing is process-scoped and leaves with a stop/dispose and an uninstall; the traffic is gone with the revoke.
- **Default-selection shift.** Once approved, the server's exit is typically the first gateway a client sees, so a client whose target is auto (first available) may begin routing through the server without any other change. Pin the intended gateway in the client's own routing table to keep another egress; no gateway-selection logic changed.
- **External exits remain equal peers.** Internet egress can equally run on external hosts the operator brings up in the gateway role (`idnet-client-linux --exit-node`), each approved as a gateway under the same #213 rule — those hosts decrypt the traffic they egress on their own hardware. A deployment that approves no gateway at all simply has no exit: full-tunnel members drop non-mesh traffic per their leak guard. **Do not co-host exits:** the built-in exit and a client exit on one host own the same `IDNET`/`IDFWD` chains, so either teardown removes the other's rules (the single-service assumption already documented for clients) — keep exit roles on separate hosts.
- **A pre-#189 deployment's fingerprints stay operator cleanup.** The stale `exit-node` device record, `<data>/exit-node-key.json` and a client-style `sysctl.d/90-idnet.conf` left on the server host are inert (`server-node-key.json` is the live identity; `install-service` owns `90-idnet-server.conf`) — remove them when convenient, not as a startup step ([server.md](../server/server.md#embedded-mesh-node-embeddedservernode)).

### Single network

- The server hosts exactly one network (`default`, `100.64.0.0/16`): network creation/renaming/deletion are removed, so there is no per-network partitioning left to reason about — one directory, one relay set, one server key. What was "per-network isolation" is now simply "the server's boundary": a node keypair joins THE network or is refused.
- The **data plane itself is not partitioned by anything** — it authenticates by static key, not by membership, and the relay forwards any member's frame to any other member by node id. Isolation between groups that distrust each other therefore requires separate servers (unchanged semantics, just no multi-network layer pretending otherwise).

## Roadmap to close these gaps
Per-device **certs** + ACLs (per-device node keys + revocation already exist for all clients, and an unrecorded keypair is refused — the remaining gap is signed certs and member-to-member ACLs) · bind the peer handshake transcript into transport keys / first-frame AAD · periodic rekey of healthy peer ↔ peer sessions (the client ↔ server session already rekeys every 5 minutes) · persist the handshake replay table across restarts · IPv6 · an external audit of the session layer · web UI hardening (optional TOTP 2FA has shipped; still to do: HTTPS, per-device tokens, audit log) · multi-relay failover (DERP-style) and HA coordination.
