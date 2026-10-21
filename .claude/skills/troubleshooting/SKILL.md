---
name: troubleshooting
description: Diagnose id-network connectivity problems — dead data plane, failed gateway (exit-node) switching, stuck handshakes, DNS failures. Use when the user reports "no internet through the mesh", "tunnel connected but nothing works", "switching exit-node breaks everything", or asks to debug a client/server node.
disable-model-invocation: false
---

# id-network Troubleshooting

Field guide for debugging live deployments of this mesh VPN system. Everything here is derived from real incidents; the failure-mode catalog (FM1–FM10) is the most valuable part — match symptoms there first, then run the standard workflow to confirm. It covers the desktop clients `idnet-client-mac` (`src/IdNet.Client.Mac`, utun), `idnet-client-linux` (`src/IdNet.Client.Linux`, `/dev/net/tun`) and `idnet-client-win` (`src/IdNet.Client.Windows`, Wintun), plus the Android app (`src/IdNet.Client.Droid`, VpnService). They share one core (protocol, handshake, `MeshNode`); where a failure mode is platform-specific it says so.

## System model in 30 seconds

- **Control plane**: one sealed TCP connection client → server (`--tcp` port). Carries registration, directory/presence updates and `SelectGateway` (the stored exit preference). Has its own reconnect loop; "control=up" in stats means this link is alive.
- **Data plane**: UDP P2P between members (handshake per peer pair), with relay fallback through the server's UDP port when no direct path exists. IP packets are encapsulated as `UdpType.Data` frames addressed to a specific peer; internet-bound traffic goes to the currently picked gateway (`PickExitPeer`: preferred → anchored → first available).
- **Full tunnel**: all IPv4 routed via the platform TUN (macOS `utun`, Linux `/dev/net/tun` device, Android VpnService fd). Loop-avoidance differs per platform — macOS has no socket marking, so it uses two /1 default routes + one `-host` escape route for the server IP only; Linux uses fwmark policy routing (table 200 holds `default via <tun>` and a priority-99 `fwmark … lookup main` rule) plus SO_MARK stamps on idnet's own control/data sockets (needs CAP_NET_ADMIN); Android carves local subnets out as disallowed routes and exempts the app's own sockets with `VpnService.protect()`. Consequence on macOS only: *every* locally-originated internet packet — including the mesh UDP socket's own datagrams to peer endpoints — enters utun and gets encapsulated by whatever gateway is currently active. This drives FM4; Linux/Android are immune because their own sockets bypass the tunnel.
- **Exit nodes / gateways**: the server runs an ALWAYS-ON embedded exit node — a real mesh member (device `exit-node`) inside the `idnet-server` process, reachable only via relay over a loopback data-link, so it is immune to direct-path problems (FM4-class): its frames never leave the host to reach the server. External exit clients (`--exit-node`) still work alongside it as just another gateway, with real network endpoints subject to NAT/firewall behavior. Exit egress through the built-in exit shows the SERVER's public IP.
- **Client DNS (two modes, client-side only)**: the server serves no DNS — no mesh endpoint, no DNS pushes. Every client runs its own zone resolver answering `<device>.<network>.idnet` from the live peer list (desktop: `DnsServer` on `127.0.0.1:15353`; Android: the in-tunnel `TunDnsResponder`). What happens to foreign names is the machine-wide DNS mode ([client-dns-modes.md](../../../knowledge-base/features/system-dns/client-dns-modes.md), plan dns-two-mode-unification): **`system` (default)** — the host's DNS path is untouched (plain :53 rides the tunnel as ordinary traffic in full tunnel); **`direct-doh`** — foreign names go over DoH from the client's own connection (pinned provider, no plain-UDP fallback) AND the host's system DNS is redirected into the local resolver: Linux via the `IDNETDNS` iptables chain, macOS via the pf rdr block, Windows by pointing EVERY UP adapter's DNS list at the resolver's loopback address (adapter-DNS override + bind-fallback chain — FM9), Android by `VpnService.AddDnsServer(127.0.0.1)` with the phone's resolver inside the tunnel. Any direct-doh install failure degrades the session to `system` with a loud log line.

## Diagnostic surface

### Desktop clients (`idnet-client-mac`, `idnet-client-linux`) and the server

Every node with `--web` exposes a token-gated API on its web port (default 8788, **often bound to localhost only** — see FM8). The default token is random and printed at start; for service installs grab it from the journal (`journalctl -u idnet-client-linux | grep 'web ui'`).

| Endpoint | What it gives you |
| --- | --- |
| `/api/state?token=<tok>` | state, overlay IP, fullTunnel flag, peers with `online` + `lastSeenUtc`, platform capabilities |
| `/api/logs?token=<tok>` | ring buffer of app log lines; the `[diag]`-prefixed ones are the data-plane telemetry you want |
| `/api/gateways?token=<tok>` | gateway list + **`activeGateway`** (what `PickExitPeer` currently returns) |
| `POST /api/connect`, `POST /api/disconnect` | lifecycle; connect body may carry tunnel-mode flags |
| `POST /api/gateway/select` | switch preferred gateway at runtime — **body field is `nodeIdHex`**, see FM7 |

Both desktop clients share the same web UI — additionally `GET /api/stats` (live session + cumulative counters, drop reasons) and an SSE stream on `/api/events` — plus a CLI: `<binary> peers [--web-port N] [--web-token T]`.

### Android (`IdNet.Client.Droid`)

No web API. The diagnostic surface is the app itself: the main screen shows state/peers/exit-node, there's an in-app log panel (500-line ring buffer), and every line is mirrored to logcat — `adb logcat -s idnet` gives you the same `[diag]` vocabulary from below. The foreground notification doubles as a liveness indicator ("reconnecting…" vs connected).

### `[diag]` log vocabulary (MeshNode)

Identical on all platforms — read it via `/api/logs` (desktop clients), `adb logcat -s idnet` or the app's log panel (Android):

- `udp: HsInit -> <peer>: direct to candidate endpoint X:port` / `relay via server ...` — where a frame actually went. Non-Data frames are logged; Data frames are not (volume).
- `udp: endpoints for <peer>: [...] direct=<ep|none> viaRelayLastRx=bool` — the peer's known-endpoint list and path state, dumped on every handshake attempt.
- `handshake to <peer> went unanswered — re-initiating` — repeated lines = frames are leaving but never arriving (or replies never coming back). Correlate with the *other* side's logs: if it sees nothing → delivery problem; if it sees and answers → reply-path problem.
- `secure channel to <peer> established` + `direct path ... hole punched — no more relay` — session up. In macOS full-tunnel mode "hole punched" can be misleading (see FM4): the send direction may still traverse another gateway while only replies arrive directly.
- `session to <peer> went stale (no authenticated reply for 60s) — torn down` — liveness gave up; next packet re-handshakes.
- `stats: udp tx=N rx=M, peers=P, control=up|down` every ~60 s — **a frozen `rx` counter means the receive loop died silently** (FM1).

## Standard workflow

Run in order; stop as soon as a failure mode matches.

1. **Calibrate clocks first.** Run `date -u` on every machine involved before correlating logs across nodes. Deployments mix timezones freely; uncalibrated correlation produces phantom timelines.
2. **Client state**: `/api/state`. Note which peers are `online`, their `lastSeenUtc`, and whether the node you care about is even in the directory (a member that never re-registered after a server restart simply isn't there yet). Android has no web API — read state from the app's main screen + logcat instead.
3. **Active gateway vs reality**: `/api/gateways` → compare `activeGateway` with where traffic should go. Then test egress: an IP-echo request made *from inside the tunnel* (`curl -s https://<any-ip-echo-service>` on desktop hosts; a browser/app or `adb shell curl` if present on phones). Expected result = the active gateway host's egress IP. Empty/timeout = data plane blackholed, not just "slow".
4. **Overlay pings**: `ping <overlay-ip>` for each peer of interest. This splits two failure classes: ping to a peer works but egress fails → that gateway's *forwarding* is broken (its own internet, NAT rules); both fail → the P2P session/path itself is dead.
5. **Read `[diag]` lines** around the moment things broke; identify which path frames take (`direct to candidate endpoint ...` vs `relay via server`) and whether handshakes loop unanswered.
6. **Cross-check the other side.** Get the target peer's own logs (desktop peers: their web UI over SSH if not publicly exposed — FM8; Android peers: `adb logcat -s idnet`) and its stats counters: is it *receiving* frames from this client at all? Its journal for crashes/restarts (`ps` start time vs directory `lastSeenUtc`; on phones, notification state + OEM battery-kill history).
7. **Server journal**: join/leave events (`[mesh] + <name> joined (ip)` / `- left`) and mass-leave bursts (all members dropping at once = server-side event: restart, network blip, state reset). The embedded exit node lives IN the server process — its NAT / `exit-node ON:` lines appear in the SERVER's journal (`[exit-node]` lifecycle lines too); an external exit-role client still logs them in the CLIENT's log on its own host.

## Failure-mode catalog

### FM1 — Receive loop died silently ("Connected", rx frozen)
**Signature**: control=up, stats `rx` counter stops moving while `tx` grows; all pings/egress fail on this node only.
**Root cause class**: an unhandled exception inside per-frame processing kills the UDP receive task (historically: unpinned GCHandle in TUN read/write paths throwing "Handle is not pinned"; any new thrower works the same way). The loop now has a catch-all guard that logs and continues — if you see rx frozen on a current build, look for an exception *outside* the guarded region or a task that was never restarted.
**Check**: `/api/logs` (or `adb logcat -s idnet`) for exceptions near the last successful `rx`; compare with a healthy peer's log shape.

### FM2 — Full tunnel ON, control link dies ~45 s later (self-DoS)
**Signature**: full-tunnel setup succeeds, everything works briefly, then "control: no reply ... reconnecting" and it never recovers while the full-tunnel routing stays installed (macOS /1 defaults; Linux table-200 rules).
**Root cause class**: the platform loop-avoidance was missing — on macOS the per-server `-host` escape route wasn't installed (e.g., physical gateway unresolvable; `route -n get` output is indented, parsers must trim); on Linux the priority-99 fwmark rule or the SO_MARK stamp failed. Either way idnet's own control traffic got swallowed by its own tunnel. Current code refuses to install /1 routes without a resolvable gateway and keeps the tunnel up with only mesh traffic routed instead (log: "could not enable full-tunnel routing …").
**Regression watch**: any change touching full-tunnel route setup — on macOS verify the escape host-route exists (`route -n get <server-ip>` shows the physical gateway, not utun); on Linux verify `ip rule` still carries the priority-99 fwmark→main and 100→table-200 rules.

### FM3 — "Connected" over a dead data plane (reconnect arm-race)
**Signature**: state=connected after a reconnect cycle, but no data flows; TUN pump had died during an in-flight reconnect and its death was swallowed by idempotent re-arm logic.
**Root cause class**: fixed via `CurrentTunDead()` check after session settle in each client's reconnect path (the Engine on desktops, the VpnService supervision loop on Android) — if you see this again on a current build, suspect a new code path that recreates state without checking pump liveness.

### FM4 — Switching preferred gateway to an internet-reachable node blackholes ALL traffic (macOS full tunnel only)
**Signature**: `POST /api/gateway/select` returns ok; within seconds every overlay ping and egress test fails; client log shows endless unanswered `HsInit -> <peer>: direct to candidate endpoint ...`; the target peer's own logs show **nothing received from this client**; switching back to a relay-routable gateway recovers instantly.
**Root cause**: in macOS full-tunnel mode there is no socket-level exclusion of idnet's own UDP traffic (no SO_MARK/pf equivalent implemented). The mesh socket's raw datagrams toward `<peer-public-ip>:port` match the /1 default routes, enter utun, and get re-encapsulated as Data addressed to `PickExitPeer()` — which is now *the very peer you're trying to reach*. Self-referential encapsulation until MTU (utun mtu 1400) drops everything. It "worked" before the switch only because sends were being carried by the previously-active gateway; replies arrived directly, so the path looked hole-punched when it wasn't. Linux and Android never hit this: their own sockets carry SO_MARK / `VpnService.protect`, so direct sends bypass the tunnel (a `[diag]` line "full tunnel without socket exemption …" appears only on platforms that lack both).
**Why relay-routable gateways are immune**: when a gateway's public endpoint can't be reached directly (NAT/firewall), its frames travel via relay — through the SERVER socket, which is carved out of the tunnel by the escape host-route — so no self-referential encapsulation.
**Fix (implemented)**: `MeshNode` records whether its UDP data socket is provably exempt from the tunnel (`TryMark` SO_MARK success on Linux, or Android `VpnService.protect`) and exposes it as `DirectSendsBypassTunnel`. When full-tunnel runs without exemption (macOS), `SendFrameAsync` skips both direct branches and relays every P2P frame through the server — whose socket is carved out of the tunnel by the escape host-route, so no recursion. Reply paths still work: peers answer directly at our learned public endpoint (inbound traffic ignores outbound routing) and WhoAmI probes keep that endpoint fresh in the directory. Cost: one extra hop via the server for all P2P traffic from such nodes; LAN-direct is also relayed until a per-socket exclusion exists on macOS. Regression test: `FullTunnel_Without_Socket_Exemption_Relays_P2P_Traffic` (MeshConnectivityTests).
**Verification that counts**: egress IP check in both directions of an A/B/A switch cycle — "switch works" without it is suspect, because stale direct paths can look alive for a while.

### FM5 — Stale endpoints after a peer restart
**Signature**: handshakes loop unanswered to one specific `ip:port` for minutes; the port changes between attempts only when the directory refreshes.
**Root cause class**: endpoint lists are append-only and the most recent non-loopback entry wins, so a restarted member's fresh port eventually supersedes dead ones — but until presence updates propagate (or the old process's socket is still half-alive), clients keep hitting the corpse. Not a bug per se; expect it after any node restart and confirm via the peer's own `ss -ulnp` which port its data socket actually holds now (desktop peers; on phones just wait for the directory to refresh and re-check endpoints in `[diag]`).
**Fix (implemented)**: two-sided recovery so a stale candidate can no longer blackhole forever. Client: after 2 consecutive unanswered handshake re-initiations, every subsequent HsInit dual-sends — raw candidate plus an explicit relay copy through the server (`udp: HsInit -> … dual-send (candidate + relay) after N failures` in `[diag]`), which forwards from its fresh WhoAmI view of the peer. Server: when a member's observed UDP endpoint changes, one `PunchHint` fans out to same-network peers so they append the live port and re-handshake immediately. Recovery needs no client restart; if handshakes still loop after ~30 s, check `[diag]` for the dual-send line — its absence means attempts haven't reached the threshold (endpoint churn keeps resetting it) or FM4 relay-only mode is in play. Regression tests: StaleEndpointHandshakeTests / PunchHintFanoutTests / StaleEndpointRecoveryTests.

### FM6 — Member reaped mid-run and never rejoins (zombie Pong / dead control loop)
**Signature**: a member is missing from the directory with no matching `+ joined` after its `- left`; if the member was the only gateway, full-tunnel clients lose egress (current builds: the embedded `exit-node` is always in the mesh, so this now means an exit-node member that vanished from the directory — egress breaks until it re-registers). Often preceded by a mass-leave burst (several `- … left` lines in one second = one reaper sweep after several members went silent at once, e.g. a VPS network blip) followed by silence — and nothing rejoins without a restart of the affected process(es).
**Root cause (identified)**: two compounding defects made "left" unrecoverable without a restart. (1) The presence reaper evicted heartbeat-silent members (>45 s, no control frames) but did NOT close their TCP connection — the server's per-connection read loop kept running with its `self` local still bound and answered pings on a session that no longer existed ("zombie Pongs"). A client whose reverse path still worked stayed liveness-fresh forever: never noticed it was reaped, never reconnected. Only `DisposeAsync` (service stop) closed those sockets — which is exactly why restarting idnet-server "fixed" it. (2) The control supervisor ran fire-and-forget with no catch-all: any unhandled fault while handling a directory frame (malformed pubkey hex, a socket error from the opportunistic PunchHint handshake, a throwing event handler) killed the whole loop silently — pings stop, server reaps us as "silent", nothing ever reconnects. Any in-process MeshNode started fire-and-forget dies permanently on such a fault until process restart.
**Fix (implemented)**: the reaper now disposes each evicted member's control connection, turning every reap into an immediate EOF — the client observes `server-closed`, reconnects and re-registers on its own; with `--verbose`/IDNET_VERBOSE=1 the journal gets a `presence: node=… silent for over 45s — evicted, control connection closed` line explaining each leave. The supervisor's heartbeat write is bounded (a stalled socket can no longer starve the liveness check) and frame handling has a catch-all that converts any fault into one clean reconnect (`bad-frame`) instead of a dead loop. Regression tests: `Reaped_Member_Sees_Eof_And_Reconnects_Without_Server_Restart`, `Malformed_Directory_Frame_Reconnects_Instead_Of_Killing_Control_Loop`.
**On old builds still in the field**: deployed nodes run their own binaries — until server AND clients are updated, restart remains the workaround. Investigate what caused the leave if it recurs (mass-leave burst = network blip toward the VPS).
**The built-in exit specifically**: the embedded `exit-node` is a full MeshNode with the same control supervisor, so on current builds it re-registers on its own after a reap (and its restart path re-uses the persisted `<data>/exit-node-key.json` keypair — same node id and IP). If `GET /api/server/mesh` reports `exit.state: "disabled"` instead, read `exit.reason`: it names the host-side failure (no `/dev/net/tun`, refused join, NAT/iptables failure) — chasing the reason beats blaming the mesh. Its loopback data-link means the exit is immune to FM4-class direct-path problems by construction.

### FM7 — Gateway select API silently clears preference
**Signature**: "switching does nothing" or "it switched to auto"; log shows `gateway: preference cleared (auto-pick)` at exactly your request time.
**Root cause**: the JSON body field is **`nodeIdHex`**. Sending any other name (e.g., `nodeId`) deserializes to null, and a null selection means *clear preference* — the API still returns ok. Always verify with `/api/gateways.activeGateway` after selecting; never trust the 200 alone.

### FM8 — Peer web UI unreachable from outside ≠ peer down
**Signature**: `curl http://<peer-public-ip>:8788/...` times out or refuses while the member is clearly online in the directory.
**Root cause class**: client web servers commonly bind to loopback only; a refused port on the public IP proves nothing about process health. Probe via SSH: `curl 127.0.0.1:<web-port>/api/state?token=...` on the host itself, and check `ps` start time + journal for restarts/crashes. (Android has no web server at all — its health is read from logcat/notification state instead.)

### FM9 — Windows: exit rules silently inert — DNS observation dead (Windows client only)
**Signature**: per-domain exit rules (`\.ru$`/`\.io$` → `local`, …) steer nothing — matching sites egress through the default gateway — while `ExitRulesEnabled` is on in `%LOCALAPPDATA%\idnet\routing.json`. The tell-tale trio: `captured-domains.json` is `{"Domains":[]}`, `dns-override.json` is ABSENT (the override was never installed), and the resolver listens only on `127.0.0.1:15353` (the zone-only shape — on Windows any redirecting resolver forces loopback :53). Current builds also say it plainly: log line `exit-rules inert: DNS observation not running (<reason>) — per-domain rules cannot match` (once per apply, `/api/logs`), and `/api/state` / the stats frame carry `dns.observationActive: false` + `dns.observationInertReason` (the Routing page shows an amber `exit-rules inert — <reason>` label). No such line on a silent build = pre-fix binary; confirm `appVersion` before blaming code.
**Root cause class**: the observation/redirect chain broke at one of its two Windows stages — (1) loopback :53 squatted by another service (incident shape: ICS/SharedAccess' svchost on `0.0.0.0:53`; Win11's dnscache stub owns `127.0.0.53:53`) and no bind fallback ran or every step failed (`WinResolverBind`: plain `127.0.0.1:53` → `SO_REUSEADDR` → `127.0.0.54..58` marker alias); (2) the adapter mapping failed — pre-fix builds depend on `InterfaceIdx` DWORDs that some hosts do not carry at all, making the install impossible (fixed: GUID conversion primary). Upstream capture is no longer a stage — observation is DoH-fed (plan dns-two-mode-unification): it needs the `direct-doh` mode's resolver, not the host's upstream list, so an inert reason on a CURRENT build is usually simply `DNS mode 'system' …` (switch the DNS card to direct-doh) or the :53 bind failure. Whatever remains is named by `observationInertReason` — read it first.
**Check**:
- Who holds UDP :53: `Get-NetUDPEndpoint -LocalPort 53` → owning PID → `Get-Process -Id <pid>`; a svchost maps via `Get-Service`/`tasklist /svc` (SharedAccess = ICS, dnscache = the Win11 stub).
- Adapter DNS shape: `reg query HKLM\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces /s /v DhcpNameServer` vs `/v NameServer` — real servers under DhcpNameServer with empty NameServer = the DHCP shape a pre-fix build cannot read. `/v InterfaceIdx` with 0 matches tree-wide = the mapping shape a pre-fix build cannot resolve.
- Whether the client holds :53 itself: `Get-NetUDPEndpoint -LocalPort 53 -OwningProcess <client-pid>`; a marker-alias bind also logs `dns: loopback :53 is held by another service — the resolver took the marker alias 127.0.0.5x:53 …` and shows the alias in `ipconfig /all` (Loopback Pseudo-Interface 1).
- The healthy end state to compare against (requires DNS mode `direct-doh`): log lines `local dns: udp <addr>:53 …` + `dns: system DNS redirected through the local resolver …`, `dns-override.json` present with an `Adapters` snapshot list, Routing-page panel green ("observing"). In `system` mode the same panel is inert BY DESIGN.
**Recovery**: run `idnet-client-win cleanup-routing` elevated (restores every adapter from the state file, removes a leftover marker alias, flushes routes), then restart the client and re-check the signature — rules that still report inert on a CURRENT build carry their reason in the log/status; chase that reason, not this FM. Verify with the A/B/A egress-IP cycle (a rule-matching site must show this machine's own egress for `local`).
**Workaround note**: disabling ICS/SharedAccess or setting static DNS on the adapters clears the conflict on ONE host — that is a workaround, not the fix. DHCP-assigned DNS is the Windows default and wildcard/stub :53 holders are common on dev and router boxes; the capture + bind-chain fixes are what make the class work. Never close an inert-report on a pre-fix build as "host fixed".

### FM10 — Start-up register blip → client idle at "press Connect" with an empty server journal
**Signature**: start-up, manual or service-mode connect attempt dies in registration during a transient failure; the client sits Idle (`error: …` / `reconnect failed after 10 attempts — press Connect`) and nothing retries until manual action. Meanwhile the SERVER's journal shows NOTHING about the connection — no accept line, no close line (incident shape of 2026-10-20: register accepted but never answered).
**Root cause class**: two compounding defects made one blip permanent AND untraceable. (1) No retry policy for a connect that passed validation then failed in flight — the start-up restore / manual Connect fired ONE attempt; while the desire stood, retries came only on the next RESTART of an interactive process (service mode never restores at all), so a single register blip sat idle until someone pressed Connect. (2) Silent fire-and-forget handler death + verbose-gated diag — an unexpected exception inside the server's per-connection control task killed it with no catch-all and no log line (the register was simply never answered), while every line that could have explained anything (`[diag]`) sat behind IDNET_VERBOSE=1, which default deployments do not set.
**Fix (implemented)**: three parts so a blip self-heals AND leaves a trail. Client: `Engine.ConnectFailed` now carries the typed outcome `(Reason, Fatal)` per failed attempt — only "registration rejected by server:" is fatal; DesktopApp's desired-state supervisor retries transient failures while desire stands with capped backoff (2^(n−1) s, cap 30 s), generation-stamped so a new Connect / explicit disconnect / deletion of the desired profile supersedes pending retries immediately, and takes over exactly where Engine's bounded in-session auto-reconnect gives up on budget exhaustion. Server: an always-on leveled channel logs per-connection lifecycle at Info WITHOUT IDNET_VERBOSE — `tcp: connection from …` on accept, the close line with its WHY-suffix (`(never registered)` / `(data-link node=…)`), a no-first-frame-within-Ns timeout close (default 30 s bound on ONLY the first control-frame read) — and Warn on last-resort handler fault; `[diag]` per-frame telemetry stays behind IDNET_VERBOSE=1.
**Post-fix diagnostic surface**: journal gets accept/close lines for every control connection even in default deployments (`(never registered)` = it never got past registration); client log carries `desired connect retry N after backoff — attempting` / `will not retry (fatal): …`; set IDNET_VERBOSE=1 on service units when you need to see where frames actually flowed.
**On old builds still in the field**: until server AND clients are updated, a start-up blip is permanent without manual action and leaves no journal trail — restart remains the workaround; confirm `appVersion` before blaming code (FM9's trap).

## Server-side checks (generic)

- Service unit runs the server binary with tcp/udp port, data dir and web+token; confirm the running command line matches intent (`systemctl cat <unit>`). The server IS the mesh's internet exit: the always-on embedded `exit-node` member joins over a loopback data-link and NATs members' traffic out the host — it serves no DNS (DNS is per-client; there is no `--doh-url`/`IDNET_DOH_URL`). Forwarding is persisted in `/etc/sysctl.d/90-idnet.conf`; the unit grants `CAP_NET_ADMIN` + `/dev/net/tun`.
- After any service start: expect each expected member's `[mesh] + <name> joined` within seconds — including the two embedded ones (`idnet-server`, `exit-node`); absence = FM6. The `exit-node ON:` / NAT lines and any `[exit-node]` unavailable/degraded reason appear in the SERVER journal now; an external exit client still logs them on its own host.
- Mass leave/join bursts in one second across all members = server-side event, not N client problems at once.
- A member that never rejoined after a restart has its own process problem — go to *its* host (FM8 for access).

## Verification battery (run after ANY fix or switch)

1. `ping <gateway-overlay-ip>` and one other peer's overlay IP — 0% loss expected.
2. Egress check from the client: an IP-echo request must return **the active gateway's public IP** — with the built-in exit that is always the **server's** IP (the default when no external gateway is preferred). This is the single test that catches FM4-class blackholes; a plain "https works" can pass via stale paths and lie to you.
3. `curl -sI https://<well-known-site>` → 200 through the tunnel.
4. DNS: in the default `system` mode expect NO mesh names (`*.idnet` does not resolve for applications — that is by design; test zone answers by querying `127.0.0.1:15353` directly on a desktop) and normal foreign resolution (plain :53, possibly through the tunnel). In `direct-doh` expect BOTH: one `<device>.<network>.idnet` name (desktops: the redirected local resolver; Android: the in-tunnel responder, proving `AddDnsServer(127.0.0.1)` took effect) and one foreign domain (DoH from the client's own connection — the log's `local dns:` line shows the mode).
5. For switch tests specifically, do a full **A/B/A cycle** with egress-IP verification after each step — both directions must independently prove out.

## Build & test

```bash
# everything at once into ./artifacts/ (server + linux client + mac client; APK when an android toolchain is present, --android to require it)
scripts/build.sh

# individual single-file builds
dotnet publish src/IdNet.Client.Mac    -c Release -r osx-arm64  --self-contained true -p:PublishSingleFile=true -o <out-dir>
dotnet publish src/IdNet.Client.Linux  -c Release -r linux-x64  --self-contained true -p:PublishSingleFile=true -o <out-dir>

# Android APK (needs `dotnet workload install android` + JDK 17 + SDK with platforms/android-*)
export ANDROID_HOME=$HOME/Android && dotnet publish src/IdNet.Client.Droid -c Release   # -> bin/Release/net10.0-android/publish/network.idnet.app-Signed.apk; adb install -r

# full suite (a handful of InstanceSocketTests can fail environmentally on some hosts — compare against a known-good baseline, don't chase them blindly)
dotnet test
```

Deployed nodes run their own builds; always confirm the running `appVersion`/binary timestamp matches the commit you think is deployed before blaming code.
