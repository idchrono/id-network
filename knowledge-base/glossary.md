# idnet Glossary

One canonical **term** per concept, so the same thing is not called one name in one module and another in another.
The rules: concept documents, code comments, specifications and commit messages use the term of the first column,
in the sense of the second, and none of the row's Avoid words — outside code spans and quoted labels (a class,
JSON key, config key or UI string stays quoted exactly as the source writes it, even when it carries an Avoid word;
the Names column records it). A new identifier for an existing concept is built from the term and its established
spelling in that layer — a new synonym is a defect of the change, not a new row. One concept, one term; one term,
one concept — a homonym gets one row per meaning, each with a qualifier in brackets.

**Layer labels** name the places a spelling lives: `Code:` (identifiers, thread names), `Log:` (log lines),
`API:` (a JSON key, query parameter or endpoint), `DB:`, `Config:` (a persisted/config key), `CLI:`,
`UI:` (a user-visible string). `*` stands for any text (`*Portfolio` is every name ending in `Portfolio`).
Legacy spellings stay listed, marked `legacy` with what replaced them.

This is the KB's concept glossary — not the web UIs' `ui/src/glossary.ts` (the SPA's canonical-wording pins, a
separate thing).

## Overlay addressing

| Term | Meaning | Names in code, API and UI | Avoid |
|---|---|---|---|
| IPv6 overlay subnet | The hosted network's IPv6 range: a **random unique-local /48** minted once at first boot and persisted in `networks.json` (never re-minted — a persisted value wins forever), inside the IPv6 overlay space `fc00::/7`. Every member's overlay IPv6 address is allocated sequentially in its low-order 32 bits. The v6 twin of the network's IPv4 overlay subnet (`100.64.0.0/16`); addresses are therefore not portable across servers ([architecture](core/architecture.md#overlay-addressing)). Not the IPv6 overlay *space* — `fc00::/7` is the block every hosted network's /48 is minted inside, not this network's range. | Code: `Ipv6Subnet`, `HostedNetwork.Ipv6Subnet`, `MeshNode.OverlaySubnetIpv6`, `Engine.SubnetIpv6`, `TunnelRouting.SubnetIpv6`; Config: `ipv6Subnet` (the `networks.json` key); wire: `SubnetIpv6` (on `Registered`); API: `subnetIpv6` (the client's `/api/state`) | IPv6 overlay space (that is `fc00::/7` — `ExitNode.OverlaySpaceV6`, `IpV6.IsOverlaySpace` — the block the /48 lives in, not the network's range), v6 prefix (names the shape, not the range) |
| Overlay IPv6 address | A member's own **/128** inside the network's IPv6 overlay subnet — the v6 twin of the overlay IP. Allocated sequentially beside the v4 address at registration (the reconnect lease carries both halves), carried by the directory entry and the web API, and answered as the zone's AAAA record. | Code: `AssignedIpv6`, `OverlayIpv6`, `Peer.OverlayIpv6`, `MeshNode.OverlayIpv6`, `Engine.OverlayIpv6`, `TunnelRouting.OverlayIpv6`, `DeviceStatus.OverlayIpv6`, `ClientStatus.OverlayIpv6`, `MemberSnapshot.OverlayIpv6`; wire: `AssignedIpv6` (the node's own, on `Registered`), `OverlayIpv6` (a peer's, on `PeerEntry` / `MeshPeer`); API: `overlayIpv6` | IPv6 address (too loose — every host carries one), v6 IP |

## Mesh & crypto

| Term | Meaning | Names in code, API and UI | Avoid |
|---|---|---|---|
| Peer-session rekey | The periodic re-handshake of an established peer ↔ peer session: a fresh XK handshake (fresh ephemerals — fresh `ee`) to every sessioned peer on its own deadline (~5 min; null = 5 min, `TimeSpan.Zero` = off) with ±20% per-peer jitter, the fresh key pair installed wholesale while the replaced receive generation keeps opening for a 10 s grace (capped at `DatagramPlane.MaxReceiveGenerations`) — bounding any single key set's lifetime ([node-agent](core/node-agent.md#session-establishment)). Not a continuous ratchet (no post-compromise security), and not the client ↔ server control-plane rekey (`rekey-init` / `rekey-ok`, [crypto-and-handshake](core/crypto-and-handshake.md)). | Code: `Options.PeerRekeyInterval`, `PeerRekeyCount`, `TestFirePeerRekey`, `NextRekeyUtc`, `Peer.InstallSessionKeys`, `Peer.OpenInbound`, `Peer.TearDownSession`; Log: "udp: session to … rekeyed — fresh keys, the replaced receive generation kept for the grace" | key rotation (loose — the periodic rekey bounds a key set's lifetime; the continuous-ratchet / post-compromise gap is separate and still open), session rekey (unqualified — in this KB it names the client ↔ server control-plane rekey; say peer-session rekey for the peer session) |

## Server

| Term | Meaning | Names in code, API and UI | Avoid |
|---|---|---|---|
| Sealed backup archive | A backup archive sealed under the opt-in passphrase encryption (the `encryption` setting of the backup config, off by default): `idnet-backup-<stamp>.tar.gz.idnetenc` — a 57-byte header (magic `IDNETENC`, format version, PBKDF2 iteration count, 32-byte salt, 12-byte nonce) followed by 64 KiB ChaCha20-Poly1305 chunks (AAD = chunk index) and an authenticated empty end marker, so truncation or reordering fails authentication; the key is PBKDF2-HMAC-SHA256 over the backup passphrase + the archive's salt at the configured count (floor 600 000 — the OWASP 2023 baseline). Plaintext `.tar.gz` archives stay valid byte-for-byte; the manifest's `encrypted` bit and the name's suffix record the format per archive ([server](server/server.md#backups-data-dir-snapshot-web-ui-managed)). | Code: `EncryptedBackupArchive`, `EncryptedBackupWriter`, `EncryptedBackupReader`, `FileSuffix` (`.idnetenc`), `Magic` (`IDNETENC`), `MinIterations`, `BackupInfo.Encrypted`, `BackupEncryptionConfig`, `BackupEncryptionPatch`; Config: `encryption`, `encryption.iterations` (the backups.json block); API: `encrypted` (list row), `encryption` (config block) | backup encryption key, encryption key (the ChaCha20-Poly1305 key is DERIVED from the passphrase — never supplied or stored), encrypted tar.gz (the sealed shape is `.tar.gz.idnetenc`, not a gzip variant) |
| Backup passphrase | The secret that seals and opens a sealed backup archive. It rides only the create request (the Backups card's field → the POST body's `passphrase`; the request's field wins when both are supplied) or the `IDNET_BACKUP_PASSPHRASE` env seam (read per run; scheduled runs live on it) — never persisted (the `encryption` setting carries only enabled + iterations), never logged, never argv. A lost passphrase makes the archive unrecoverable — no recovery path, by design (the TOTP secret takes the same stance). | Code: `BackupService.PassphraseEnvVar`, `BackupPassphraseRequiredException`, `BackupService.CreateAsync`'s `passphrase` parameter; Config: `IDNET_BACKUP_PASSPHRASE` (env); API: `passphrase` (the POST /api/backups body); UI: "encrypt new archives with a passphrase" (the toggle), "passphrase (create now only — never saved)" (the field) | backup password (the word everywhere in the repo is passphrase), backup token / admin token (those name the web-admin credential), encryption key (derived — see the sealed backup archive) |

## Server web admin

| Term | Meaning | Names in code, API and UI | Avoid |
|---|---|---|---|
| Built-in TLS | The admin's optional HTTPS without a proxy or ACME: the primary web listener serves https on its **existing bind and port** with the operator's own PEM certificate/key pair (`<data>/tls/cert.pem` + `key.pem` by default), restart-applied like `webHost` and validated **fail-closed at startup** — missing/unparseable/expired refuses the boot with one Error naming the class, never a plain-http fallback; a daily recheck Warns inside the 14-day expiry window and renewal is manual (replace the pair, restart). The mesh listener never takes it (it stays http — its traffic rides the mesh's end-to-end encrypted sessions). Not the removed Let's Encrypt subsystem (no ACME, no public :443/:80) and not the reverse-proxy path ([web-admin-public-exposure](guides/web-admin-public-exposure.md)). | Config: `tls.enabled`, `tls.certPath`, `tls.keyPath`, `IDNET_UI_DEMO_TLS` (demo); Code: `TlsSettings`, `TlsOptions`, `TlsStartupFailure`, `WebOptions.Tls`; API: `GET/PUT /api/settings/tls`, `enabled`/`serving`/`certPath`/`keyPath`/`subject`/`notAfterUtc`/`restartRequired`; UI: "transport security" (the Access card), "tls enabled"/"tls disabled"; Log: "tls: missing/unparseable/expired — …", "tls: certificate '…' expires in …" | Let's Encrypt, ACME (the removed subsystem — automation never returned), built-in HTTPS (loose — the proxy path is https too) |

## Client runtime and resilience

| Term | Meaning | Names in code, API and UI | Avoid |
|---|---|---|---|
| Hang watchdog | The dedicated monitor thread in the shared client host that exits the process on a sustained hang — the live resolver's DNS query counter frozen while thread-pool latency probes fail — logging the reason first, so the service supervisor (procd / systemd) restarts it ([hang-watchdog](features/observability/hang-watchdog.md)). Not the doctor (a diagnosis the operator runs), not an external monitor, and not the test suite's [hang net](guides/testing.md). | Code: `HangWatchdog`, `idnet-hang-watchdog` (the monitor thread); Log: "hang watchdog: the process looks hung — …" | — |

## Test suite

| Term | Meaning | Names in code, API and UI | Avoid |
|---|---|---|---|
| Hang net (test suite) | The suite's uniform per-test ceiling: every `[Fact]`/`[Theory]` carries `Timeout = TestTimeouts.DefaultMs` (120 s), and xUnit v3 cancels and fails a test that passes it with `TestTimeoutException` — the outer layer, distinct from the inner outcome waits ([testing](guides/testing.md)). Not the client's hang watchdog (a process monitor). | Code: `TestTimeouts`, `TestTimeouts.DefaultMs`, `Timeout = TestTimeouts.DefaultMs` | timing budget, timeout budget (those name the inner `TimingBudget`/`Wait` layer), per-test tuned literal |
| Source guard | A test that scans the suite's own sources (`TestSourceScanner`) for a defect shape and fails on a violation, paired with planted-violation tests that prove the scan catches the shape — the suite's regression-guard idiom ([testing](guides/testing.md)). Not a product runtime guard (`ShutdownGuard`, the leak guard). | Code: `TestSourceScanner`, `*GuardTests`, `TestProjectBoundaryGuard` | — |
| Meaningfulness rubric | The standard every test is judged against: a real assertion (`Assert.`/`Should`/`.Throws`; a bare `Record.Exception` is not one), no tautology, exercising the product not a mock, no redundant coverage — the assertion-presence half guard-enforced, the judgment half agent-assisted, and a test that asserts through a named helper carries a `// meaningfulness: …` justification ([testing](guides/testing.md)). | Code: `TestMeaningfulnessGuardTests`, `// meaningfulness:` (the `JustificationMarker`) | — |
| Journal emitter (test suite) | A test class whose **engine writes** the control-link journal lines ("control link lost (…) / control reconnect attempt #N failed — … / control link restored after …") that another class's test orders by first-match over the shared AppLog ring. The lane guard's static-state signals see USE, not EMISSION, so each named emitter rides `engine-shared` serialized with the readers it can pollute — for the emission it cannot avoid, not for a static it touches ([testing](guides/testing.md)). A NEW emitter needs naming in the set until emission becomes a detectable signal. Not a product runtime guard, not a log sink the class owns. | Code: `LinkJournalEmitters` (the documented set in `EngineSessionCollectionTests`), `ControlLinkLossOverlayTests` (its one member), `ReconnectFailureJournalTests` (the reader the set protects) | — |

## Updates and releases

| Term | Meaning | Names in code, API and UI | Avoid |
|---|---|---|---|
| Update-feed test seam | The narrow PUBLIC guarded entry — the only path tests have to the official feed's two INTERNAL test hooks: the release-key override (the suite's stand-in test key pair stands in for the never-shipped release seed) and the feed guard (every official-feed fetch answers the refusal instead of touching the network). Every entry refuses a caller outside a `*.Tests` assembly, so it cannot become a runtime trust-anchor override; a feed a test WANTS to serve rides the existing public seams (`UpdateHttp.FetchManifestAsync`'s `handler` parameter or the caller's manifest-fetcher seam), never this class ([official update feed](features/client-updates/official-update-feed.md)). | Code: `UpdateTestSupport`, `UpdateTestSupport.UseTestReleaseKey`, `UpdateTestSupport.RefuseOfficialFeed`, `UpdateFeeds.ReleasePublicKeyHexOverride` (internal hook), `UpdateHttp.FetchGuard` (internal hook) | — |
