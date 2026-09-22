---
type: Component
title: Linux desktop client (idnet-desktop)
description: Linux desktop client with profiles, embedded web UI, tray, service mode, local DNS resolver, and self-update.
tags: [linux, desktop, client]
status: stable
generated: { by: agent/qwen3.8, at: 2026-09-22T00:00:00Z }
---

# Linux desktop client (`idnet-desktop`) — architecture

The `IdNet.Droid` analogue for Linux: one self-contained binary (**`idnet-desktop`**, `src/IdNet.Desktop`) that
reuses `IdNet.Core` unchanged (same handshake, wire protocol, `MeshNode`, `LinuxTun`) and wraps it in one process
with three front doors:

1. **Profiles + embedded local web UI** (Kestrel, the same token-gated pattern as the server's admin UI) — the
   primary way to manage the client: import a web-UI one-time join link (or a config file), switch profiles,
   connect/disconnect, watch devices and logs.
2. **Optional tray icon** (`libappindicator3` via P/Invoke) — open web UI / connect-toggle / quit; icon state
   mirrors the tunnel state. Skipped automatically when there is no `DISPLAY`/`WAYLAND_DISPLAY` (headless).
3. **Service mode** — `idnet-desktop --config FILE|URL` imports the config (fetching the link over HTTP, burning it
   on the server) and connects immediately; the same binary then runs unattended as a systemd service with nothing
   else to configure.
4. **`idnet://` deep link** (URL scheme) — the join page's "Open in idnet app" button; single-instance via
   `~/.config/idnet/ctl.sock` (see below).

No protocol code lives in this project; `Engine` is a state machine (`Idle → Connecting → Connected`) that runs
exactly the lifecycle the CLI's `up` runs: TUN create → register → wait for overlay IP (15 s deadline) →
`ip addr/route` on the TUN → optional full-tunnel policy routing → overlay-IP reassignment watch (a server restart
resets its allocator; the interface is reconfigured when the IP changes) → teardown on stop (full-tunnel rules
removed, TUN closed). The TUN/routing helpers were factored out of the CLI into **`IdNet.Core/NetConfig.cs`** so
`idnet` and `idnet-desktop` share one implementation (table 200, `fwmark` 99, priority 100).

## Configuration storage (`ProfileStore`)

Named profiles persist as one JSON object at **`~/.config/idnet/profiles.json`** (`{"profiles":[…],"active":"<id>"}`)
created **0600** — a profile is credential material (it carries the device's private key + network PSK). Missing or
corrupt file → reseeded with one empty profile, so the UI always has something to select (the Droid behaviour).

A `Profile` is field-for-field the Android client's (minus the Android-only per-app allowlist, which has no Linux
equivalent) plus a stable `Id` the API addresses it by:

- **Connection**: `Name`, `Host`, `TcpPort`/`UdpPort` (default 7443), `PskHex`, `FullTunnel`, `Stealth`, `Dns[]`,
  and the DoH triple `DohEnabled`/`DohUrl`/`DohRoute` (`"direct"`, default off — see
  [the local resolver section](#local-dns-resolver--dns-over-https-plan-dns-over-https)).
- **Identity (import-only)**: `NodeKeyHex` (the server-minted private key), `ClientId` (revocation target in the
  server's `clients.json`), `Network` (hosted network id), `DeviceName` (the DNS label). A hand edit — profile `PUT`
  or the web form — **cannot change these**: `UpsertProfile` overwrites them with the stored values, so editing a
  profile can never change *who* the device is. A profile missing a node key or network (a pre-per-client profile
  left on disk) can no longer connect — Connect refuses it with a hint to re-import a fresh config (the local
  keypair at `~/.config/idnet/key.json` is gone with the legacy flow).

**Import** comes in two shapes and both end in the same path: `POST /api/import` (raw body = a config JSON
verbatim) or `POST /api/import-link { "url": "http://…/join/…" }` (the one-time link — the server's web UI is the
primary path; the link is fetched via Core's `ClientConfig.FetchAsync`, which burns it on the server). The config is
parsed via `ClientConfig.Parse` (same validation as the CLI — it must carry `nodeKeyHex` + `clientId` + `network`,
the removed legacy form fails), copied, and the imported profile is made the active one. Re-importing the same
device — matched by `ClientId`, else by `NodeKeyHex` — **updates the existing profile in place** (same `Id`), so a
re-issued config for a device never accumulates duplicates. New names get `-2`, `-3`… suffixes on collision.
Deleting a profile that the live tunnel is using is refused (disconnect first). A 404 link fetch maps to
"join link is expired, already used, or unknown — generate a new one in the server web ui" (HTTP 400).

## The local web API (token-gated)

Embedded Kestrel, **127.0.0.1:8788** by default (`--web [PORT]`, `--web off`, `--web-host HOST`, `--web-token CODE`
— default token is random, printed to stdout/journal at start: `web ui : http://127.0.0.1:8788/?token=…`). Same
contract style as the server UI: Bearer token on `Authorization`, with a **`?token=` query fallback** because
`EventSource` cannot set headers (the SSE stream uses it). Null JSON properties are omitted.

| endpoint | what it does |
|---|---|
| `GET /api/state` | `state` (`idle`/`connecting`/`connected`), `status`, active `profile`, `fullTunnel`, `stealth`, `overlayIp`, `subnet`, `serverVersion`, `nodeId`, `appVersion`, `update` (`offered?` = `{updateId,version,size,sha256,uploadedAtUtc}`, `fileReady`, `version?`, `status`), `peers[]` (`nodeId`,`name`,`overlayIp`,`gateway`,`version`) |
| `GET /api/stats` | `{txBps, rxBps}` (6 s average), `session?` (live: `profile`,`host`,`network`,`fullTunnel`,`stealth`,`startedUtc`,`uptimeSec`, `txBytes`/`rxBytes`/`txPackets`/`rxPackets` since session start, `udpTxBytes`/`udpRxBytes`, `drops`), `cumulative` (lifetime: same traffic fields + `udpTxBytes`/`udpRxBytes` + `controlDrops`, `sessions`, `drops`), `drops[]` (`atUtc`,`reason`,`detail`,`linkUptimeSec`,`downtimeSec?`,`reconnectAttempt`), `sessions[]` (history, ≤200: `…endReason`,`txBytes…`) |
| `GET /api/dns/stats` | the local resolver's status (plan dns-over-https): the active profile's resolved DoH config (`enabled`, `url?`, `route`) + the live session's error-only `DohStats` (`lastErrorAtUtc?`, `errorCount`, `lastErrorMessage?`) + `resolverPort?` (null while no session / the bind failed) |
| `POST /api/connect` | `{profileId?, fullTunnel?}` → 202 when starting; **409** + `error` for bad/missing profile, empty or non-hex PSK, no host, or "already connected — disconnect first" |
| `POST /api/disconnect` | 202; teardown is async, the UI follows state via SSE |
| `POST /api/update` | start the in-band download of the offered build (see below) → 202; **409** + `error` when not connected, no offer, or a download is already running; progress rides the SSE `state` stream |
| `POST /api/update/apply` | replace the running binary with the verified download and restart the process → 202 `{restarting:true}`; **409** + `error` when no verified file (or the replace failed) |
| `GET /api/profiles` | `{profiles:[…], activeId}` |
| `POST /api/profiles` | create (name+host required; 201); `PUT /api/profiles/{id}` update (identity fields preserved; 404 unknown); `DELETE /api/profiles/{id}` (204; 404; 500-refusal when the tunnel is on it) |
| `POST /api/import` | raw body = one-time config JSON → 201 + the resulting profile; 400 on parse errors |
| `POST /api/import-link` | `{ "url": "http://…/join/…" }` → fetches the config (burning the link), imports → 201 + the resulting profile; 400 with the fetch/parse error (404 link → "expired, already used, or unknown") |
| `GET /api/logs` | `{lines}` — ring buffer (500 lines) of the app log, which is also mirrored to stderr (the journal) |
| `GET /api/events` | SSE: initial `state` snapshot (plus a `stats` snapshot when a session is live), then `state` on every transition, `presence` (`joined`/`name`/`overlayIp`) on joins/leaves, `log` on each new line, `stats` on every change worth showing (~1 Hz while a session is live), `doh-error` (the `DohStats` payload) on every DoH failure of the live session; 15 s `: ping` keepalive |

Static SPA (`index.html` + `app.js` + `style.css`) is served from **embedded resources** through a flat catch-all
route (no traversal) so the single-file publish stays intact; the UI auto-consumes `?token=` from the tray's
`xdg-open` link.

## Local DNS resolver + DNS-over-HTTPS (plan dns-over-https)

Every live session starts a small local resolver — Core's `DnsServer` — bound to **`127.0.0.1:5353`**
(`Engine.LocalDnsPort`, loopback only, torn down **before** the node on stop). Point the host's resolver at it and:

- **`<device>.<network>.idnet`** answers from the **live mesh peer list** (Core's `MeshDeviceDirectory` — a client
  has no server registry to read, so only the peers we can actually reach resolve; names matched through
  `DnsServer.NormalizeName` on both sides, network-strict; a peer without an overlay IP doesn't resolve).
- **foreign names** are forwarded: when the active profile has **DoH enabled** they go over
  **DNS-over-HTTPS** (RFC 8484 — the binary wire format POSTed as `application/dns-message`), otherwise they use
  the existing plain-UDP forwarding to the profile's `Dns` upstreams.

`DohClient` (`IdNet.Core`) owns the HTTPS path: one pooled keep-alive `HttpClient`, per-attempt 5 s deadline, 2
retries with 100/200 ms backoff, and a `SocketsHttpHandler.ConnectCallback` that stamps every new socket with the
route's `SO_MARK` (the same `SocketMarking` seam the mesh's own sockets use):

- **`dohRoute: "direct"`** — mark `0x4944` (`MeshNode.SocketMark`): the full-tunnel's fwmark rule sends the socket
  to the main table, so it goes straight out the local connection and **never loops back into the TUN** — the
  critical path when full tunnel is on;
- **`dohRoute: "tunnel"`** — mark `0x4950` (`Rt.ProxyMark`): the traffic rides the TUN and exits through the mesh's
  exit node — DNS stays private at the cost of latency.

Both the URL and the route **hot-swap mid-session** (`UpdateUrl`/`UpdateRoute` rebuild the pooled handler, because
pooled connections keep the mark they were created with). A DoH failure (HTTP error, timeout, connection failure,
unparseable reply) **falls back to plain-UDP forwarding** for that query; no upstreams left → **SERVFAIL** (a
DoH-only profile with no `Dns` upstreams). A caller-side cancellation is not counted as an error.

**Config**: the profile's `Dns`/`DohEnabled`/`DohUrl`/`DohRoute`, edited in the web UI's **DNS section** (its own
card below **Connection** — it applies to the *selected* profile, re-renders on profile switch, and saves through
`PUT /api/profiles`, 400 on a bad route; the profile edit modal no longer carries the DNS fields, but its PUT is a
full replace so it carries the stored DNS values through untouched). Save is disabled for a profile that has no
server host yet (the server refuses a hostless PUT). Plus process-wide overrides `--dns-doh-url URL` /
`IDNET_DNS_DOH_URL` and `--dns-doh-route direct|tunnel` / `IDNET_DNS_DOH_ROUTE` (a typo in the route is a start-time
error, exit 2; the override wins over the profile). Connecting with DoH on but an empty/non-`http(s)` URL is
refused with a hint.

**Observability is error-only by design** — `record DohStats(LastErrorAtUtc?, ErrorCount, LastErrorMessage)` has no
success metrics: it feeds `GET /api/dns/stats` (resolved config + live stats + resolver port) and an SSE
`doh-error` frame on every failure; the UI renders a DoH line under Statistics (hidden while DoH is off, showing
the last failure's time + message and the running count). The resolver itself is **best effort**: a bind failure
(port taken) logs and continues without it — it never takes the tunnel down.

## Traffic and link statistics (`StatsStore`)

A `StatsStore` (owned by `DesktopApp`, wired to the `Engine`) samples the active session's
`MeshNode.GetTrafficStats()` once per second and maintains three things:

- **Current speed** — a 7-sample (1 s) sliding window = a 6 s span; `txBps`/`rxBps` are the byte delta over the
  actual span (0 until ≥0.5 s of window exists — no number rather than a noisy one).
- **Live session** — counters since session start (a fresh `MeshNode` per session, so its raw totals are already
  session-scoped).
- **Lifetime cumulative + history** — delta-once totals accumulated across sessions, persisted to
  **`~/.config/idnet/stats.json`** (`{"version":1,"cumulative":{…},"sessions":[…],"drops":[…]}`), atomic
  tmp+rename, 0600, lists capped at 200 entries (the cumulative is unbounded; a wrong `version` reseeds fresh).
  Flushed every 10 s when the counters moved, on session start/end, on drop/restore, and once more in
  `Shutdown` — a crash loses at most one flush interval.

Counted (`TrafficStats`, raised by `MeshNode`):

- `tunTx`/`tunRx` bytes+packets — at the TUN boundary (what the OS handed us / what we handed the OS);
- `udpTx`/`udpRx` bytes — data-plane wire bytes (envelope + AEAD on top of the TUN bytes);
- **locally-observable loss only** — `dropNoPeer` (no peer for the destination), `dropNoExit` (full tunnel, no
  exit advertised), `dropUnroutable` (split mode, off-mesh destination), `dropQueueOverflow`, `rxAuthFailed`
  (AEAD/replay failures on the data plane), `staleSessions` (dead-peer session teardowns). End-to-end UDP loss is
  not measurable in this protocol (there is no ACK), so it is *not* faked — the UI says so instead.
- **Control link** — `MeshNode.LinkLost`/`LinkRestored` (stable reason codes `link-dead`/`no-reply`/`read-error`/
  `server-closed`, detail text, link uptime before the drop, reconnect attempt #) are forwarded by the `Engine`
  into the store: each drop is one `drops[]` row; `downtimeSec` is filled when the reconnect re-registers
  (downtime = restore − loss). `controlDrops` counts them. A failed reconnect (server still down) is backoff
  retrying with **no** extra drop rows — the read phase only runs on a live channel, so a disposed stream can't
  fabricate `read-error` events.

## Service mode (headless)

```
idnet-desktop --config /etc/idnet/office.json [--full-tunnel] [--stealth] [--web off] [--no-tray]
idnet-desktop --config 'http://vps.example.com:8787/join/AbC…' [--full-tunnel]   # the one-time join link
```

`--config FILE|URL` (a bare positional path/url works too) is the whole setup: it imports the profile, connects,
and on a failed initial connect **stays up** — the web UI can fix the profile (bad PSK/host) and retry without
restarting the service. A `http://`/`https://` value is a join link, fetched (and thereby consumed) over HTTP;
anything else is a config file. Without a display the tray simply doesn't start. `cleanup-routing` subcommand =
crash recovery for leftover full-tunnel rules (also wired as the systemd `ExecStopPost`).

## Deep link (`idnet://`) + single instance

The join page's "Open in idnet app" button fires `idnet://join?url=<…/join/<token>/config>`. The desktop client is
the URL-scheme handler, but the scheme handler **spawns a fresh process** — so the client enforces one owner:

- On start it tries to bind **`~/.config/idnet/ctl.sock`** (honors `XDG_CONFIG_HOME`). Bound = this process owns the
  instance. A stale socket from a crash is probed (a live listener accepts the probe) and replaced.
- A second process **carrying a URL** (deep link / `--config URL`) sends the URL over the socket (one UTF-8 line,
  ≤4 KB) and exits 0; the owning instance fetches + imports it and logs the result (visible live in its web UI's log
  tail over SSE). A running instance **only imports — it never auto-connects**, so a hand-off can't yank a live
  session. A second process **without** a URL exits with a clear "already running" error (instead of a TUN/port
  clash).
- A **fresh** instance with a URL imports **and auto-connects** (the `--config URL` semantics) — that's the
  "open the link on a machine with nothing running" path.
- The socket is unlinked on shutdown.

**URL-scheme registration (Linux)** — `scripts/url-scheme.sh`: writes
`~/.local/share/applications/idnet.desktop` (`Exec=idnet-desktop %u`, `MimeType=x-scheme-handler/idnet;`,
`NoDisplay=true`), then `update-desktop-database` + `xdg-mime default`. `--remove` unregisters. After that, a
browser link tap routes straight to the running (or fresh) client.

`scripts/install-service.sh desktop --config FILE` installs it: unit `idnet-desktop.service`, `User=root` (TUN +
routing need `CAP_NET_ADMIN`; `setcap cap_net_admin+ep` on the binary is the unprivileged alternative for
interactive use), `Restart=always`, `KillSignal=SIGINT` (graceful teardown), `ExecStopPost` cleanup-routing, and
the `tun` module load at boot. The UI token is printed to the journal:
`journalctl -u idnet-desktop | grep 'web ui'`.

## In-band self-update (plan SELF-UPDATE)

Same flow as Android (see [android-client.md](./android-client.md)): the server offers a newer build in
`registered.latestUpdate` when this client's `platform` (`linux`) + `clientVersion` are behind, and the web UI's
Connection card shows an update row — **Update** (download), progress, **Install** (apply).

- **Download** (`Engine.RequestUpdateDownload`) streams the artifact over the control channel into
  `$TMPDIR/idnet-update-<version>.bin`, verifying `size` + `sha256` over the reassembled bytes (Core's
  `MeshNode.DownloadUpdateAsync`). A verified file stays on disk after a disconnect — applying it needs no tunnel.
- **Apply** (`Engine.ApplyUpdate`) replaces the running binary: copy to `<binary>.new` (same directory → same
  filesystem → atomic `rename` over the live path, whose running inode stays alive) → restore the exec bits →
  restart. Under systemd (a unit name found in `/proc/self/cgroup`) it runs `systemctl restart <unit>`; otherwise it
  re-execs the same binary with the same arguments, then exits. The TUN dies with the old process; the new one
  starts **idle** — connect again after the restart.
- The offer re-checks `AppVersion.Compare` locally, so dev builds never suggest an update and a mis-stamped older
  upload can't trigger one.

## MVP limits

- One tunnel at a time (one `Engine`); multiple networks = multiple profiles, not concurrent sessions.
- No per-app split tunnel (Android's allowed-apps list has no Linux equivalent here — full-tunnel or not).
- Tray via `libappindicator3` only (GNOME/KDE ship it as `libayatana-appindicator3`); no DBus menu, no system-tray
  fallback. No polkit agent yet — non-root interactive use means pre-granted `CAP_NET_ADMIN`.
- DNS resolvers listed in a profile are registered with `MeshNode` (they go through the tunnel to an exit node);
  the OS resolver is not rewritten on Linux (Android's `VpnService` is the only client that hijacks DNS) — the
  session's **local resolver** (`127.0.0.1:5353`, see above) is opt-in: the host has to point its resolver at it.
