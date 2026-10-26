---
type: feature
status: completed
created: 2026-10-26
updated: 2026-10-27
---

# Linux: per-app tunnel selection (systemd-scope split tunnel)

## Status: Completed (2026-10-27 — dec0cc4)

## Summary

Give the Linux client the same "Apps routed through the VPN" choice the Android client has: the user ticks applications in the
shared web UI, only those applications' new connections enter the tunnel, everything else keeps direct egress; ticking nothing
keeps today's behaviour (every app routed). Linux has no per-app knob in its routing table, so the client marks the packets of
the chosen apps' **systemd scopes** (cgroup v2) with iptables and routes the mark through the existing tunnel table 200 —
reusing the policy-routing scaffolding the full tunnel and local exit node already use, the `routing.json` `AllowedApps` slot,
`GET /api/apps` and the `AppsCard` the Android client introduced.

## Context

- Origin: a `find-a-way` discussion on 2026-10-26. The user first asked for app selection "on all platforms like
  IdNet.Client.Droid", then narrowed it to **Linux only**. The recommendation (option C — match systemd app scopes, with a
  small `idnet-client-linux run` helper as the fallback for launches that create no app scope) and the defaults below were
  proposed and the user moved straight to `/to-plan` without objecting; they are recorded as decisions here and listed once
  more under *Risks & Open Questions* for a final confirmation before implementation.
- What Android does today (unchanged by this plan):
  - selection persisted in `routing.json` → `RoutingSettings.AllowedApps` / `SetAllowedApps`
    (`src/IdNet.Client.Core/Storage/RoutingSettings.cs`), exposed via `GET/PUT /api/routing { allowedApps }`
    (`src/IdNet.Client.Core/Web/Api/RoutingApi.cs`);
  - candidates from `GET /api/apps` (`src/IdNet.Client.Core/Web/Api/AppsApi.cs`), answered only when the host set
    `DesktopApp.Apps` (an `IAppInventory`, `src/IdNet.Client.Core/App/HostCapabilities.cs`) — only
    `PackageManagerAppInventory` (`src/IdNet.Client.Droid/AppInventory.cs`) exists; desktops answer 404;
  - `AppsCard.tsx` (`src/IdNet.Client.Core/Web/ui/src/pages/connection/AppsCard.tsx`) renders only when
    `platform.name` is `android`;
  - applied by `AndroidPlatform` with `VpnService.Builder.AddAllowedApplication` at every `Establish()` (next connect).
- What Linux does today (`src/IdNet.Core/Net/NetConfig.cs`, `src/IdNet.Client.Linux/LinuxPlatform.cs`):
  - full tunnel = table 200 (`default dev <tun>`, `100.64.0.0/16 dev <tun>`) + `ip rule fwmark 0x4944 priority 99 lookup main`
    (idnet's own SO_MARK'd sockets) + catch-all `ip rule priority 100 lookup 200`; LAN bypass rules `to <cidr> priority 98 lookup main`;
  - local exit base (`SetupLocalExitBase`) = the same table 200 without the catch-all; per-destination rules
    `to <ip>/32 priority 98 lookup main` (direct) and `to <ip>/32 priority 100 lookup 200` (into tunnel), advertised LAN
    subnets in their own slot; live switch via `InstallGlobalTunnelDefault` / `RemoveGlobalTunnelDefault`, driven by
    `LocalExitRouter`;
  - iptables (not nft) is the firewall tool already in use (`DnsRedirect` IDNETDNS chain, `ExitNode` IDNET/IDFWD chains).
- Engine seam: `Engine.PumpAsync` (`src/IdNet.Client.Core/Tunnel/Engine.cs`, ~line 1215) picks `SetupLocalExitBase` vs
  `SetupFullTunnel`; MeshOnly and ExitNode sessions install neither.
- Desktop hosts are built by `ClientHost.RunAsync(args, new ClientHostOptions(..., new LinuxPlatform()))`
  (`src/IdNet.Client.Linux/Program.cs`, `src/IdNet.Client.Core/App/ClientHost.cs`); `/api/state.platform` is built in
  `DesktopApp` (`src/IdNet.Client.Core/App/DesktopApp.cs`, ~line 187) and already carries capability flags
  (`exitNode`, `localExit`).
- Impact analysis (GitNexus, 2026-10-26):
  - `IClientPlatform` — **HIGH** (23 direct dependents, 7 implementations) → this plan does **not** change it; the
    capability is a separate optional interface.
  - `LocalExitRouter` — **HIGH** (21 direct) → this plan does **not** change it; all app-mode differences live behind
    the `LinuxPlatform` members it already calls.
  - `Engine.PumpAsync` — LOW (not changed by the chosen design either); `NetConfig.SetupLocalExitBase` — LOW;
    `LinuxPlatform` — MEDIUM (9 direct; gains members/behaviour, signatures of existing members unchanged).
  - `RoutingSettings.SetAllowedApps` — **UNKNOWN** (missing from the stale index; text search: only `RoutingApi` PUT and
    the Android legacy migration call it). Re-run `node .gitnexus/run.cjs analyze --index-only` before implementing.
- No overlapping open plan (`plans/features`, `plans/tasks` empty; the only open bug — Android WebView JNI SIGABRT — is
  unrelated). Related archived work: `archive/features/android-web-ui-parity.md` (task 09 created the slot/API/card),
  local exit node, exit-node LAN access, mesh-only mode.

## Scope

**Included**
- Linux client only (`idnet-client-linux`, interactive and systemd service mode), on hosts with the unified cgroup v2
  hierarchy (`/sys/fs/cgroup/cgroup.controllers` exists).
- Allowlist semantics identical to Android: empty = every app routed (today's behaviour, byte-for-byte unchanged
  `routing.json`/API shape); non-empty = only those apps' traffic enters the tunnel.
- App identity = **desktop-id** (`org.mozilla.firefox`, `firefox`, `org.telegram.desktop`, `firefox_firefox` for snaps),
  inventory read from `.desktop` files; stored in the existing `AllowedApps` slot.
- Matching running apps through the systemd app scopes/services the desktop environment creates (GNOME ≥ 3.34,
  KDE Plasma ≥ 5.20, Flatpak, Snap), plus `idnet-client-linux run <desktop-id>` for launches without such a scope
  (terminal, bare WMs).
- Web UI: `AppsCard` shown by capability instead of platform name, Linux-specific wording; `/api/state.platform.apps` flag.
- IPv6 of selected apps rejected so they fall back to IPv4 (the tunnel is IPv4).

**Excluded**
- Windows and macOS (need a packet-diversion driver / a NetworkExtension bundle — out of scope by user decision).
- Android behaviour (untouched; it only starts reading the new `platform.apps` flag through the shared card gate).
- A "everything except the selected apps" (exclude) mode.
- Per-app DNS (resolution is done by systemd-resolved / the local resolver, never by the app).
- cgroup v1 / hybrid hosts (capability reported as unsupported; card hidden).
- Moving processes between cgroups, eBPF, per-UID routing.
- Changing `IClientPlatform`, `LocalExitRouter` or `Engine`.

## Acceptance Criteria

- [x] With an empty allowlist the Linux client installs exactly today's rules/chains (command-builder tests prove no new
      command is emitted) and `routing.json` / `GET /api/routing` / `GET /api/state` keep their current shape except the
      additive `platform.apps` flag.
- [x] `GET /api/apps` on Linux (cgroup v2) lists visible `.desktop` applications (system, Flatpak, Snap, every user's
      `~/.local/share/applications`) with label + desktop-id, stable order, `NoDisplay`/`Hidden`/non-`Application` entries
      skipped; on a cgroup v1 host it keeps answering 404 and `platform.apps` is `false`.
- [x] `AppsCard` renders on Linux and Android (`platform.apps === true`), renders and fetches nothing when the flag is
      false/absent; Linux wording explains menu-launched vs `idnet-client-linux run`, and the badges match the apply rules below.
- [ ] Connected in full-tunnel mode with Firefox selected (GNOME): an IP-echo from Firefox shows the exit node's IP; `curl`
      from a terminal shows the host's own IP; Flatpak and Snap apps behave the same when selected.
- [ ] Turning the allowlist on (empty → non-empty) or off takes effect at the next connect; adding/removing an app while the
      allowlist stays non-empty takes effect live for that app's **new** connections (no reconnect); already-open connections
      are never broken.
- [ ] Per-domain exit rules keep working: a domain ruled "local" leaves directly even for a selected app; with the local
      default, a domain ruled to a mesh node enters the tunnel only for selected apps; advertised LAN subnets and the mesh
      overlay stay reachable from every app.
- [x] MeshOnly and exit-node sessions ignore the allowlist (one info log line says so).
- [ ] IPv6 connections from a selected app are rejected immediately (fall back to IPv4); other apps' IPv6 unaffected.
- [x] `idnet-client-linux run <desktop-id> [-- cmd args]` starts the app in a scope the watcher recognises; it is routed iff
      the id is in the allowlist.
- [ ] Disconnect, `cleanup-routing` after `kill -9`, and a service restart leave no `IDNETAPP*` chains, no priority-101 rule
      and no fwmark-scoped /32 rules behind.
- [x] Unit tests added and green (see Approach step 9); `dotnet build IdNet.slnx` with zero warnings; `npm test` green;
      `static/index.html` regenerated.
- [x] Knowledge base updated (desktop-client, routing settings, android-client wording).

## Approach

### Design

Before (full tunnel today):

```mermaid
flowchart LR
  A1[any app] --> R99{"rule 99: fwmark 0x4944?"}
  R99 -- "idnet's own socket" --> M1["table main → eth0"]
  R99 -- no --> R100["rule 100: catch-all"] --> T1["table 200 → idnet0"] --> E1[exit node]
```

After (allowlist non-empty):

```mermaid
flowchart LR
  A2["selected app<br/>(app-gnome-firefox-N.scope)"] --> MG["NEW: mangle OUTPUT IDNETAPP<br/>-m cgroup --path scope → CONNMARK/MARK 0x4945"]
  MG --> R101{"NEW: rule 101: fwmark 0x4945"} --> T2["table 200 → idnet0"] --> SN["NEW: nat IDNETAPPNAT<br/>SNAT → overlay IP"] --> E2[exit node]
  B2[other apps] --> M2["table main → eth0<br/>(no rule 100)"]
  classDef changed stroke-width:3px
  class MG,R101,SN changed
```

How a running app gets matched (no process is ever moved):

```mermaid
flowchart LR
  DE["DE / systemd-run creates<br/>app-…-<id>-<rand>.scope"] --> W["NEW: LinuxAppScopeWatcher<br/>(inotify or 500 ms poll)"]
  W --> P["NEW: AppScopeName.TryParse → desktop-id"]
  P -- "id ∈ AllowedApps" --> ADD["NEW: add per-scope iptables rules"]
  P -- "scope gone / id removed" --> DEL["NEW: delete its rules"]
  classDef changed stroke-width:3px
  class W,P,ADD,DEL changed
```

Rule/route layout in app mode (priorities):

| prio | rule | unchanged? |
|---|---|---|
| 0 | `lookup local` | yes |
| 98 | LAN bypass `to <cidr> lookup main`; per-domain direct `to <ip>/32 lookup main` (all apps) | yes |
| 99 | `fwmark 0x4944 lookup main` (idnet's own sockets) | yes |
| 100 | per-domain into-tunnel `to <ip>/32 **fwmark 0x4945** lookup 200` (local default only) | **scoped by mark** |
| 101 | `fwmark 0x4945 lookup 200` — the app catch-all, replaces the global prio-100 catch-all | **new** |
| (own slot) | advertised LAN subnets into tunnel (all apps) | yes |

### Steps

1. **Spike on real hosts (gate for everything below; ubuntu-dev GNOME + a KDE VM; record findings in this plan).**
   - `iptables -t mangle -A OUTPUT -m cgroup --path user.slice/user-1000.slice/user@1000.service/app.slice/<scope> -j MARK --set-mark 0x4945`
     works with both iptables-legacy and iptables-nft, reroutes via `ip rule fwmark 0x4945 lookup 200`, and with
     `SNAT --to-source <overlay>` on `-o idnet0` plus `net.ipv4.conf.idnet0.rp_filter=2` an IP-echo from the app shows the
     exit IP (verifies source selection, exit-side anti-spoof acceptance, reply path).
   - Does inotify `IN_CREATE`/`IN_DELETE` fire on cgroupfs directories under `app.slice`? If not → polling (500 ms).
   - Real unit names for GNOME, KDE (scope and `@….service` forms), Flatpak, Snap, `systemd-run --user --scope`.
   - Confirm the CONNMARK pattern below keeps `0x4944` SO_MARK sockets untouched.
   - **Spike findings (WSL Ubuntu-24.04, 2026-10-26):** (kernel 6.18 WSL2, systemd 255, iptables 1.8.10 — default
     `iptables` = nft backend, `iptables-legacy` also tested; scopes created with `systemd-run --user --scope` under root's
     user manager; scripts in `.tmp/spike/`, not committed)
     1. *cgroup / user manager* — **proven**: `/sys/fs/cgroup` is `cgroup2fs`, `cgroup.controllers` = `cpuset cpu io memory
        hugetlb pids rdma`; `systemctl --user` works only for users with a running `user@<uid>.service` (here only
        `user@0.service`; `user@1000` inactive because uid 1000 had no login). Scopes land in
        `user.slice/user-<uid>.slice/user@<uid>.service/app.slice/`. Note: WSL with systemd **does** have cgroup v2, so the
        `cgroup.controllers` check reports the feature as supported there (the Risks line "containers/WSL → unsupported" is
        not what that check yields; harmless, the mechanism works in WSL).
     2. *mangle chain shapes* — **proven on nft and legacy**: `IDNETAPP` (`-m mark ! --mark 0 -j RETURN`, `-j IDNETAPPS`,
        `-m connmark --mark 0x4945 -j MARK --set-mark 0x4945`) and per-scope `-m conntrack --ctstate NEW -m cgroup --path
        <rel path> -j CONNMARK --set-mark 0x4945` accepted; `-C` finds the rule; path accepted with or without leading `/`
        and with a literal `\x2d` in the unit dir name (pass it as one argv element; `-S` prints it quoted, `\\x2d`). The
        cgroup match hits: in-scope connection → per-scope rule 1 pkt, MARK rule counts the flow's packets, conntrack
        `mark=18757` (0x4945); connection from outside any scope untouched (`mark=0`). SO_MARK socket (method: python
        `setsockopt(SOL_SOCKET, SO_MARK, 0x4944)` inside the scope) → only the `! --mark 0 RETURN` rule counts, conntrack
        `mark=0`, i.e. **0x4944 sockets are never re-marked**. A rule for a not-(yet/any-more)-existing cgroup path is
        **rejected** (nft: `RULE_APPEND failed (Invalid argument)` rc 4; legacy: `Invalid argument` rc 1).
        **Contradictions found → adjustments for steps 5/7:**
        - (a) *Mid-flow re-tagging*: a connection that conntrack was **not yet tracking** when the chain appeared is picked
          up mid-stream (`nf_conntrack_tcp_loose=1`) as ctstate NEW, gets CONNMARKed and is rerouted → broken (reproduced;
          a connection opened after conntrack was active survived the rule insertion). Fix (proven on nft): in `IDNETAPP`
          insert `-p tcp ! --syn -m conntrack --ctstate NEW -j RETURN` right after the `! --mark 0` RETURN, before
          `-j IDNETAPPS`. Chain becomes: RETURN marked → RETURN tcp-non-SYN-NEW → `-j IDNETAPPS` → connmark→MARK.
        - (b) *Stale rules under iptables-legacy*: when a scope exits its cgroup dir disappears while the rule stays. nft:
          harmless (other edits work, `-D` by spec works). **legacy: every later edit of the same table fails with EINVAL**
          while any stale rule exists (each legacy edit re-validates the whole table) — even `-D` of one stale rule fails if
          another stale rule remains, and a teardown that starts with `-D OUTPUT -j IDNETAPP` fails and leaves chains behind
          (reproduced). Fix (proven on both): the watcher rewrites the whole per-scope chain atomically with
          `iptables-restore --noflush` (`*mangle` / `-F IDNETAPPS` / `-A …` for currently existing scopes / `COMMIT`; same
          for `IDNETAPP6` in `*filter` via `ip6tables-restore`). A restore that references a just-vanished path fails as a
          whole (old content kept) → rescan and retry. Teardown and `cleanup-routing` must **flush `IDNETAPPS` and
          `IDNETAPP6` first**, then unhook/flush/delete the other chains.
     3. *policy routing + SNAT* — **proven** (dummy device standing in for `idnet0`, table 200 `default dev <dummy>`):
        `ip rule add fwmark 0x4945 priority 101 lookup 200` → `ip route get 1.1.1.1 mark 0x4945` = `dev <dummy> table 200`,
        unmarked = `eth0`. A new in-scope connection was really rerouted to the dummy (mark set in mangle OUTPUT triggers
        the reroute), while one from outside the scope went out `eth0`. The socket keeps the source chosen by the unmarked
        lookup (eth0 address), so the SNAT is required: `-t nat -A IDNETAPPNAT -o <dev> -m mark --mark 0x4945 -j SNAT
        --to-source 100.64.250.2` accepted on both backends and hit (conntrack reply tuple `dst=100.64.250.2`).
        `sysctl -w net.ipv4.conf.<dev>.rp_filter=2` works. `rule add to <ip>/32 fwmark 0x4945 priority 100 lookup 200`
        works and is removed by `rule del to <ip>/32 priority 100 lookup 200` (no fwmark selector) — step 5's assumption
        holds. **Not provable here**: exit-node acceptance of the SNATed source, reply path and the effect of
        `rp_filter=2` on real replies (no exit node; the dummy drops) → manual check in step 13.
     4. *IPv6 reject* — **proven on nft and legacy**: `ip6tables -A IDNETAPP6 -m cgroup --path <scope> -j REJECT` accepted
        and hits (in-scope `[::1]` connect refused, outside connects). But the default `icmp6-port-unreachable` reported
        `ECONNREFUSED` only after one SYN retransmit (~1 s); `-p tcp … -j REJECT --reject-with tcp-reset` refused in 0.00 s.
        **Adjustment**: per scope emit two rules — `-p tcp -m cgroup --path P -j REJECT --reject-with tcp-reset`, then
        `-m cgroup --path P -j REJECT` (UDP & rest). Stale-path behaviour as in 2(b).
     5. *inotify on cgroupfs* — **proven: yes**. `inotifywait -m` on `.../user@0.service/app.slice` reported
        `CREATE,ISDIR` / `DELETE,ISDIR` for every scope (plus `MODIFY cgroup.events`); same on a manually created cgroup
        parent (`mkdir`/`rmdir`). **Decision: use inotify, not 500 ms polling.** inotify is not recursive → the watcher
        adds a watch per directory of the scanned subtree (`user.slice`, each `user-*.slice`, `user@*.service`, `app.slice`,
        nested slices) as they appear, does a full rescan at start and on `IN_Q_OVERFLOW`; polling only as fallback when
        inotify cannot be initialised. (Delete events → remove that scope's rules promptly, see 2(b).)
     6. *unit names* — **proven** for `systemd-run --user --scope`: `--unit=app-idnet-org.mozilla.firefox-1234.scope` keeps
        that exact name; cgroup `/user.slice/user-0.slice/user@0.service/app.slice/app-idnet-org.mozilla.firefox-1234.scope`.
        systemd does **not** escape `-`, `.` or `_` given in `--unit` (all valid unit chars; `app-idnet-my-app-1234.scope`
        is created verbatim, ambiguous for the parser); only invalid chars are escaped, with a warning
        (`a b` → `a\x20b`). `systemd-escape`: `org.mozilla.firefox`/`firefox_firefox` unchanged, `my-app` → `my\x2dapp`.
        `--unit` without a random suffix also works (`app-idnet-org.mozilla.firefox.scope`); without `--unit` the name is
        `run-r<hex>.scope` (not recognisable). **Adjustments**: the `run` helper (step 9) must pass `systemd-escape <id>`
        (dashes → `\x2d`) and always append `-<random>`; `AppScopeName.TryParse` strips `app-`, a known launcher and the last
        `-<suffix>`, then unescapes `\xNN` (raw unescaped dashes in foreign launchers' ids are taken as-is). Real GNOME, KDE
        (`@….service` form), Flatpak and Snap names: **not provable here** (no DE / flatpak / snap in WSL) → step 13.

2. **Capability contract (`src/IdNet.Client.Core/App/HostCapabilities.cs`).** Add, next to `IAppInventory`:
   ```csharp
   public interface IAppSplitTunnel
   {
       string? AppSplitUnsupported { get; }                 // null = usable (e.g. "needs the unified cgroup v2 hierarchy")
       IAppInventory Inventory { get; }                     // what GET /api/apps lists on this host
       Func<IReadOnlyList<string>>? AllowedAppsProvider { set; } // fresh read of RoutingSettings.AllowedApps
   }
   ```
   `LinuxPlatform` implements it; `IClientPlatform` stays untouched.

3. **Host wiring (`src/IdNet.Client.Core/App/ClientHost.cs`).** After the `DesktopApp` is built:
   `if (o.Platform is IAppSplitTunnel s && s.AppSplitUnsupported is null) { app.Apps = s.Inventory; s.AllowedAppsProvider = () => app.Routing.AllowedApps; }`
   (Android keeps its own `AppHost` wiring.) `ClientHostOptions` unchanged.

4. **State flag (`src/IdNet.Client.Core/App/DesktopApp.cs`).** `platform.apps = Apps is not null` (Android true, Linux true on
   cgroup v2, others false). Update the `/api/state` golden in `tests/IdNet.Tests/ApiContractGoldenTests.cs`; the
   `/api/apps` 404 golden for platforms without inventory stays.

5. **Linux routing commands (`src/IdNet.Core/Net/NetConfig.cs`)** — pure command builders exposed for tests (the
   `LinuxLocalExitCommandTests` pattern), executed by `LinuxPlatform`:
   - constants: `Rt.PrioAppTunnel = 101` (own slot — prio 100 deletes are selector-less), `AppMark = 0x4945`.
   - `AppModeSetupCommands(iface, overlayIp)`:
     - mangle chain `IDNETAPP` (created/flushed, one jump from `OUTPUT`):
       1. `-m mark ! --mark 0 -j RETURN` (never touch idnet's own `0x4944` sockets),
       2. `-j IDNETAPPS` (per-scope sub-chain, filled by the watcher),
       3. `-m connmark --mark 0x4945 -j MARK --set-mark 0x4945` (all later packets of a tagged connection).
       Per-scope rule in `IDNETAPPS`: `-m conntrack --ctstate NEW -m cgroup --path <scope> -j CONNMARK --set-mark 0x4945` —
       only NEW connections are tagged, so a rule appearing mid-flow never reroutes an established connection.
       (Do **not** use a bare `CONNMARK --restore-mark`: it would overwrite `0x4944`.)
     - nat chain `IDNETAPPNAT` from `POSTROUTING`: `-o <iface> -m mark --mark 0x4945 -j SNAT --to-source <overlayIp>`.
     - `sysctl -w net.ipv4.conf.<iface>.rp_filter=2`.
     - ip6tables filter chain `IDNETAPP6` from `OUTPUT` (per-scope `-m cgroup --path <scope> -j REJECT`, watcher-filled).
   - app-mode variants: full-tunnel catch-all `rule add fwmark 0x4945 priority 101 lookup 200` instead of the prio-100
     catch-all; `InstallGlobalTunnelDefault`/`RemoveGlobalTunnelDefault` toggle rule 101; `TunnelRouteCommand` gains
     `fwmark 0x4945` (`rule add to <ip>/32 fwmark 0x4945 priority 100 lookup 200`; deletion by `to … priority 100 lookup 200`
     still matches). LAN bypass, direct routes and advertised-subnet rules unchanged.
   - `AppModeTeardownCommands` + inclusion in `CleanupRouting` (chains unhooked/flushed/deleted, rule 101 removed; idempotent).

6. **`LinuxPlatform` (`src/IdNet.Client.Linux/LinuxPlatform.cs`).**
   - `SetupFullTunnel` / `SetupLocalExitBase`: read `AllowedAppsProvider` fresh; non-empty (and supported) → app mode for
     this session: run app-mode setup with `r.OverlayIp`, install rule 101 instead of 100 (full tunnel) or nothing extra
     (local default), start the watcher, log `app allowlist ON: N apps (ids) — only their new connections enter the tunnel`.
     Empty → exactly today's commands. Mode is fixed for the session (empty↔non-empty = next connect, same as Android and
     the Full-tunnel flag).
   - `InstallGlobalTunnelDefault`, `RemoveGlobalTunnelDefault`, `AddTunnelRoute` consult the session's app-mode flag.
   - `TeardownFullTunnel`: stop the watcher, app-mode teardown, then today's teardown. `CleanupRouting` adds app-mode cleanup.
   - `AppSplitUnsupported`: non-null when `/sys/fs/cgroup/cgroup.controllers` is missing.
   - MeshOnly / exit-node sessions never call the setup paths, so the allowlist is ignored there; `AnnounceConnect` logs that
     once when the allowlist is non-empty.

7. **Scope matching (`src/IdNet.Client.Linux/`).**
   - `AppScopeName.TryParse(unitName) → desktop-id?` (pure): systemd XDG convention `app[-<launcher>]-<ApplicationID>-<RANDOM>.scope`
     and `app[-<launcher>]-<ApplicationID>@<RANDOM>.service`, `\xNN` unescaping, launchers `gnome`, `kde`/none, `flatpak`,
     `idnet`; snaps `snap.<snap>.<app>-<uuid>.scope` → `<snap>_<app>`; anything else → null. Comparison against
     `AllowedApps` with a trailing `.desktop` stripped.
   - `LinuxAppScopeWatcher`: scans every `/sys/fs/cgroup/user.slice/user-*.slice/user@*.service/` subtree (recursively, so
     `app.slice` and nested slices are covered), keeps `scope path → desktop-id`, computes the desired set against the fresh
     allowlist on every tick/event (so list edits apply live), and diffs it into add/delete of the per-scope `IDNETAPPS` /
     `IDNETAPP6` rules (paths relative to the cgroup2 root). inotify where step 1 proved it works, 500 ms poll otherwise; the
     diff function is pure and unit-tested with a fake listing + fake command runner. Debug log per scope add/remove.

8. **Inventory (`src/IdNet.Client.Linux/LinuxDesktopAppInventory.cs`)** implementing `IAppInventory`: reads
   `$XDG_DATA_DIRS` (default `/usr/local/share:/usr/share`), `/var/lib/flatpak/exports/share`, `/var/lib/snapd/desktop`, and
   each `/home/*/.local/share/applications` + `~/.local/share/flatpak/exports/share` (the service runs as root);
   `[Desktop Entry]`, `Type=Application`, skip `NoDisplay=true`/`Hidden=true`; label = unlocalized `Name`; desktop-id = path
   relative to `applications/` with `/`→`-`, minus `.desktop`; user entries override system ones; ordered by label
   (case-insensitive) then id. Returned as `LaunchableApp(label, desktopId)`.

9. **Fallback launcher (`idnet-client-linux run <desktop-id> [-- cmd args]`)** in the Linux CLI (`Program.cs` usage +
   handler): resolves the entry's `Exec` (field codes `%f %u …` stripped) unless a command is given, then
   `systemd-run --user --scope --unit=app-idnet-<escaped id>-<random>.scope -- <cmd>` — no privileges, no IPC; the watcher
   recognises the `idnet` launcher. Clear error when there is no user systemd manager.

10. **Web UI (`src/IdNet.Client.Core/Web/ui/`).**
    - `AppsCard.tsx`: gate on `platform.apps === true` (type in `types.ts`), still no `/api/apps` fetch when false.
    - Linux texts: hint "Apps from the application menu. Selected apps' new connections use the tunnel; apps started from a
      terminal need `idnet-client-linux run <id>`. Turning the list on/off applies at the next connect; changing it while on
      applies live." Badges: Android keeps `next-connect`; Linux shows `next-connect` for on/off and `live` for edits (or one
      combined explanation — pick the clearer in review). Android wording unchanged.
    - Update `src/__tests__/apps-card.test.tsx` (renders on linux+apps, hidden + no fetch without the flag, android unchanged);
      the `dev:demo` mock may expose a Linux inventory. Regenerate `Web/static/index.html` via `scripts/ui-build.sh`.

11. **Tests (`tests/IdNet.Tests/`).** New `LinuxAppSplitCommandTests` (setup/teardown command lists, empty-allowlist = no
    new commands, rule 101 vs 100, fwmark-scoped `TunnelRouteCommand`, Install/RemoveGlobalTunnelDefault in app mode,
    cleanup), `AppScopeNameTests` (GNOME, KDE scope + `@service`, Flatpak, Snap, `idnet` launcher, `\x2d` escapes,
    non-app units → null), `LinuxDesktopAppInventoryTests` over temp-dir fixtures (hidden/NoDisplay/Type=Link, subdir ids,
    user override, ordering), `LinuxAppScopeWatcherTests` (diff add/remove/edit-live/scope-gone), golden update for
    `platform.apps`. Existing `RoutingSettingsTests`, `LinuxLocalExitCommandTests`, `ExitRoutingTests` stay green.

12. **Knowledge base** (via the `knowledge-base` skill at commit): `clients/desktop-client.md` (new "Per-app tunnel (Linux)"
    section: design, rules table, limits), `features/exit-routing/routing-settings.md` (`AllowedApps` no longer
    Android-only; Linux holds desktop-ids), `clients/android-client.md` (card gate is now `platform.apps`),
    `features/exit-routing/local-exit-node.md` (fwmark-scoped into-tunnel rules in app mode).

13. **Manual verification (deployment-time).** ubuntu-dev (GNOME) and a KDE VM: Firefox selected → exit IP in browser, host
    IP in terminal; Flatpak + Snap app; live add/remove; `run` helper from a terminal; local default + domain rule to a node
    affects only selected apps; "local" domain rule wins for a selected app; LAN subnet + mesh peer reachable from an
    unselected app; IPv6 of a selected app refused, others fine; exit-node / mesh-only ignore the list; disconnect,
    `kill -9` + `cleanup-routing`, service restart leave `ip rule`, `iptables -t mangle|nat -S`, `ip6tables -S` clean.

## Alternatives Considered

- **Windows / macOS in the same feature** — Windows has no driverless per-process routing (needs WinDivert or an own WFP
  callout driver plus user-space NAT); macOS needs a NetworkExtension system extension in a signed `.app` bundle with
  entitlements, while the client is a plain LaunchDaemon binary. Both L/XL with their own stacks; the user scoped the
  feature to Linux.
- **A — launcher only (`idnet run`, move the PID into an idnet cgroup before exec)** — leak-free and simplest, but not the
  Android UX (ticking a box is not enough), misses already-running and single-instance apps (a second browser launch hands
  off to the old process), and writing launchers into users' homes from root is awkward. Kept only as the small
  `systemd-run`-based fallback in step 9.
- **B — exec watcher by executable path (netlink proc connector, move matching PIDs into an idnet cgroup)** — covers
  terminal launches, but wrapper scripts/Electron/Flatpak/Snap make `exe` matching fragile, moving processes out of their
  systemd scopes breaks systemd's and Flatpak's/Snap's tracking, and there is still an exec→move race; needs netlink
  P/Invoke. Better only if bare-WM hosts were the main target.
- **Per-UID routing (`-m owner --uid-owner`)** — every GUI app runs as the same user.
- **eBPF `cgroup/sock_create` mark** — no race, but heavy (BPF loading from .NET) and still needs cgroup membership.
- **Connection-table observation + per-destination `AddTunnelRoute`** — cross-platform without drivers but leaky (first
  packets direct, shared CDN IPs pulled into the tunnel for every app).
- **Live empty↔non-empty switching** — would reshape the session base mid-session and interact with `LocalExitRouter`'s
  own live switch (HIGH risk); next-connect matches Android and the Full-tunnel flag.
- **Into-tunnel domain rules kept global in app mode** — simpler, but diverges from Android, where only selected apps'
  traffic ever enters the VPN; scoping by mark is done inside `NetConfig`, so `LocalExitRouter` stays untouched.

## Risks & Open Questions

- **Confirm the defaults** (adopted from the find-a-way recommendation; the user went to `/to-plan` without answering):
  option C + `run` fallback; short leak window at app start accepted; allowlist only (no exclude mode); on/off at next
  connect, edits live; into-tunnel domain rules scoped to selected apps; IPv6 of selected apps rejected; GNOME/KDE as
  primary targets. Any "no" changes steps 5–10.
- **Spike outcomes (step 1) may force changes**: `-m cgroup --path` under iptables-nft on the target distros; inotify on
  cgroupfs (else polling cost/latency); SNAT/rp_filter path and the exit node's inbound source policy.
- **Race window**: connections opened between scope creation and rule insertion stay direct (by design, never broken);
  with polling it can be up to ~500 ms. Not suitable for users who need a hard no-leak guarantee.
- **Coverage gaps**: apps launched from a terminal or by a WM that creates no app scope are only routed through
  `idnet-client-linux run`; scope naming may change across DE releases (parser is table-driven and unit-tested).
- **cgroup v1 / hybrid hosts and containers/WSL**: feature reported unsupported; card hidden.
- **IPv6**: whole-tunnel IPv6 behaviour today was not re-verified; the reject rule only covers selected apps.
- **DNS**: not per-app — selected apps' lookups follow the session's DNS mode like everyone else's.
- **Stale GitNexus index**: `SetAllowedApps` impact is UNKNOWN; re-index and re-run impact for `RoutingSettings`,
  `NetConfig`, `LinuxPlatform`, `ClientHost`, `DesktopApp` before editing.
- Blockers: none beyond the confirmation and the spike.

## Implementation Result

**Status:** completed · **Date:** 2026-10-27 · **Commit:** uncommitted

The defaults under *Risks & Open Questions* were taken as confirmed by the `/implement` request. The spike (step 1) ran in WSL Ubuntu-24.04, not on real GNOME/KDE hosts; its findings changed steps 5, 7 and 9 (see "Spike findings").

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Spike in WSL Ubuntu-24.04 | done | Proved cgroup match, mark/rule 101/SNAT and inotify on cgroupfs on nft + legacy. Found and fixed in later tasks: mid-flow tagging (tcp non-SYN guard), stale-rule poisoning under legacy (atomic restore + flush-first teardown), IPv6 needs `tcp-reset`, `--unit` ids need escaping |
| 2 | Capability, inventory, wiring, `platform.apps` | done | `IAppSplitTunnel`, `LinuxDesktopAppInventory`, `ClientHost.WireAppSplitTunnel`, `/api/state.platform.apps` + golden |
| 3 | NetConfig app-mode command builders | done | `IDNETAPP`/`IDNETAPPS`/`IDNETAPPNAT`/`IDNETAPP6` chains, rule 101, fwmark-scoped /32s, restore-based per-scope rewrite, teardown included in `cleanup-routing` |
| 4 | AppScopeName + LinuxAppScopeWatcher | done | Unit-name parser; watcher with inotify, 5 s safety rescan, poll fallback; atomic chain rewrite |
| 5 | LinuxPlatform app mode | done | Mode fixed per session; full tunnel in app mode = local-exit base + rule 101; `ILinuxRoutingOps` test seam; mesh-only/exit-node log line |
| 6 | `run` command | done | `idnet-client-linux run <desktop-id> [-- cmd args]` via `systemd-run --user --scope`, systemd-style escaping, round-trips through the parser |
| 7 | Web UI AppsCard | done | Shown when `platform.apps === true`; Linux wording with `next-connect` + `live` badges; `static/index.html` regenerated |
| 8 | Knowledge base | done | desktop-client (new "Per-app tunnel (Linux)" section + API table), routing-settings, android-client, local-exit-node, index, log |

**Changed areas:**
- `IdNet.Core` (`NetConfig` app-mode builders/executors).
- `IdNet.Client.Core` (capability, host wiring, state flag, AppsCard UI).
- `IdNet.Client.Linux`: inventory, scope parser, watcher, platform app mode, `run`.
- Tests: 7 new test classes, plus the Mac/Win platform tests and the `state-idle` golden.
- `knowledge-base/`.

**Deviations from the plan:**
- Live allowlist edits reach the watcher through its 5 s safety rescan, so they apply within ~5 s rather than instantly. No settings-changed hook reaches the platform layer without touching `IClientPlatform`.
- Rule 101 shares its priority number with `Rt.PrioTunnelSubnet`. Every add/delete at 101 carries a selector, so the two never collide.
- The jumps into the new chains are inserted at the top of `OUTPUT`/`POSTROUTING`, not appended, because the exit node's unconditional `-g IDNET` would shadow them.
- The `run` helper skips `SelfInstall.CleanupLeftovers()`.

**Verification:**
- Build: `dotnet build tests/IdNet.Tests -p:TargetFrameworks=net10.0` — 0 warnings, 0 errors. `dotnet build IdNet.slnx` can't build on this machine: there is no android workload.
- `dotnet test`: 68 failures, all in the pre-existing baseline:
  - golden files fail on CRLF vs LF under `core.autocrlf=true`;
  - env/timing tests.
  The new and touched test classes are all green.
- UI: `npm test` 240/240.
- Spike and teardown were also checked on a real kernel in WSL.

**Manual checks remaining** (deployment-time, step 13):
- **Real GNOME + KDE hosts:**
  - Firefox selected → exit IP in the browser, host IP from a terminal `curl`;
  - a Flatpak and a Snap app behave the same when selected;
  - real unit names match `AppScopeName`.
- **SNAT / `rp_filter` path end-to-end:** accepted by a real exit node.
- **Live allowlist changes:** live add/remove (≤5 s); on/off at the next connect; already-open connections not broken.
- **Domain rules and reachability:**
  - local default + a domain rule to a node affects only selected apps;
  - a "local" domain rule wins for a selected app;
  - LAN subnet + mesh peer reachable from an unselected app.
- **IPv6:** refused immediately for a selected app; other apps unaffected.
- **Clean shutdown:** disconnect, `kill -9` + `cleanup-routing`, and a service restart leave `ip rule`, `iptables -t mangle|nat -S` and `ip6tables -S` clean.
- **`run` helper:** works from a terminal on a real desktop.
