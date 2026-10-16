---
type: bug
status: completed
created: 2026-10-16
updated: 2026-10-16
---

# Auto-restore the tunnel after any client restart (desired connection state)

## Status: Completed (2026-10-16 — 71e5e29)

## Implementation Result

**Status:** completed · **Date:** 2026-10-16 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Desired-state store + DesktopApp intent wiring (+ tests) | done | New `ConnectionStateStore` (`connection-state.json`, camelCase `{ connectOnStart, profileId }`, atomic tmp+move + 0600, corrupt→defaults+repair); `DesktopApp.RequestConnect(Profile)` success → `MarkConnected(p.Id)` (intent at request time), `RequestDisconnect()` → `Clear()`, `DeleteProfile` clears only the desired profile's desire; 10 new tests. |
| 2 | ClientHost restore-on-start, strip autoConnectOnce (+ reworked tests) | done | `DesktopApp.TryRestoreConnection(bool serviceMode)` (unknown desired profile → cleared; failed connect keeps the desire; service mode no-op); `ClientHost` calls it instead of the consumed marker block; `ApplyStagedUpdateAsync` is a straight install passthrough; `UpdateSettings` lost all marker members (legacy `autoConnectOnce` key loads + is dropped on next save); 2 marker tests replaced, 4 dropped, 5 restore tests added; stale marker comments fixed in `UpdatesEndpoints`. |
| 3 | Knowledge-base update via the knowledge-base skill | done | `client-self-update.md`: "Restoring the connection across restarts" section (desired state, every-start restore, service-mode skip, no-flag update pipeline, one-time transition note) + frontmatter/sources; `index.md` line updated. |

**Changed areas:** `IdNet.Client.Core/Storage` (new ConnectionStateStore; UpdateSettings marker strip) · `IdNet.Client.Core/App` (DesktopApp wiring + restore method; ClientHost start-up block) · `IdNet.Client.Core/Web` (one stale comment) · `tests/IdNet.Tests` (2 new test files, 2 reworked) · `knowledge-base` (2 pages).

**Verification:** `dotnet test tests/IdNet.Tests/IdNet.Tests.csproj` → 1017/1017 green (baseline was 1006/1006: +10 new store/wiring tests, +5 restore tests, +1 legacy-file test, −2 marker tests, −4 Auto_Connect_Once tests); `grep -rni --include="*.cs" autoConnectOnce src/ tests/` → no matches; `dotnet build IdNet.slnx` → 0 errors; `dotnet format IdNet.slnx whitespace/style --verify-no-changes` → clean.

**Manual checks remaining (deployment-time verification, live Linux deploy):**
- Update (button or auto) while connected → after the restart the tunnel is back without touching the web UI (systemd `systemctl restart` branch; the re-exec branch shares the same restore call).
- `kill -9` the client (systemd `Restart=always` brings it back) → tunnel comes back on its own.
- Disconnect in the web UI, restart the service → client stays idle.
- Service install with `--config FILE`: connects at start as before, no double-connect from the restore path.
- One-time transition: a box deployed from the previous build reconnects once manually after this build lands, then every restart restores.

## Summary

When `idnet-client-linux` updates itself (web-UI Update button or opt-in auto-update), the process is replaced and restarted — and the tunnel does not come back: the mesh connection is dropped and stays down until someone presses Connect in the web UI. The same hole exists for every other process restart (crash, OOM kill, reboot, external redeploy). The current "one-shot `autoConnectOnce` marker" mechanism only covers update-triggered exits and is fragile across builds. Replace it with a persisted **desired connection state**: the client remembers "the user wanted to be connected with profile X" and auto-connects on every start while that desire stands; an explicit user disconnect clears it.

## Context

- Symptom report (find-a-way session, 2026-10-16): client deployed via `scripts/deploy-desktop.sh` — a systemd unit **without** `--config` (connect happens via the web UI); update applied via the client's own Update button / auto-update. After the update restart the web UI is alive but the tunnel is down.
- What exists today (plan `client-auto-update` task 12, archived 2026-10-11):
  - `DesktopApp.ApplyStagedUpdateAsync` (src/IdNet.Client.Core/App/DesktopApp.cs:90) marks `autoConnectOnce` in `~/.config/idnet/update-settings.json` (`UpdateSettings.MarkAutoConnectOnce`, src/IdNet.Client.Core/Storage/UpdateSettings.cs:67) before handing the artifact to the platform installer; discards it on install failure.
  - The next start consumes it once (`ClientHost.RunAsync`, src/IdNet.Client.Core/App/ClientHost.cs:141) and calls `DesktopApp.RequestConnect()` with the persisted active profile — interactive mode only; service mode (`--config`) clears it without acting.
  - Tests: `tests/IdNet.Tests/AutoUpdatePathTests.cs` (`Update_Triggered_Exit_Marks_One_Shot_Reconnect_Consumed_Exactly_Once`, `Failed_Install_Discards_the_One_Shot_Marker`), `tests/IdNet.Tests/UpdateSettingsTests.cs` (Auto_Connect_Once_* trio). The archived plan lists "interactive-mode auto-connect after update-triggered exit (full process restart)" as an unverified manual check — this bug is that check failing in the field.
- Gaps found during exploration:
  1. The marker only fires on update-triggered exits: crash, OOM kill, reboot, or an external redeploy leave the restarted client idle (no marker was ever written).
  2. A build without the marker updating into a build with it (or vice versa) loses the signal entirely.
  3. Related but out of scope here: `--config URL` service installs die on every restart (the one-time join link is burned at first fetch, `scripts/install-service-linux.sh:309` bakes the URL into `ExecStart` → fetch fails → exit 2 → `Restart=always` loop), and the re-exec restart branch races the old instance's `ctl.sock` (`LinuxPlatform.RunRestartPlan` spawns the child before the parent releases the socket — `UnixInstanceChannel.TryBind` sees a live listener and exits 1).
- `ClientHost`/`DesktopApp` are shared by the Linux, macOS and Windows desktop clients — the fix lands on all three at once. Android (`IdNet.Client.Droid/IdNetVpnService.cs`) has its own reconnect logic and is untouched.
- The engine's in-session reconnect loop (`Engine.ArmReconnect`, src/IdNet.Client.Core/Tunnel/Engine.cs:1428) handles transient link loss and stays as is; this plan only covers the across-process-restart case.

## Scope

**Included**
- New persisted desired-state store (`~/.config/idnet/connection-state.json`): `connectOnStart` + `profileId`.
- Writing it on successful connect requests, clearing it on explicit user disconnect (and on deletion of the desired profile).
- Auto-connect on start from desired state in `ClientHost` (interactive mode; skipped in service mode).
- Complete removal of the `autoConnectOnce` marker: `UpdateSettings`, `DesktopApp.ApplyStagedUpdateAsync`, `ClientHost`, and the marker tests.
- Knowledge-base update (`client-self-update.md` reconnect section + `index.md` line).

**Excluded**
- `--config URL` burned-link fix and the re-exec `ctl.sock` race (find-a-way Option C — separate tasks, user decision).
- Android client behavior.
- Any change to the engine's in-session reconnect or to the update pipeline itself (download/verify/install/restart are untouched — only the marker bookkeeping around them).

## Acceptance Criteria

- [ ] After a self-update restart (systemd `systemctl restart` branch or re-exec branch) of a previously connected client, the client reconnects automatically with the previously active profile. _(deployment-time verification; the shared restore decision is unit-tested)_
- [ ] After a crash / `kill -9` / reboot with systemd `Restart=always`, the restarted client reconnects automatically. _(deployment-time verification; same restore path)_
- [x] After an explicit user disconnect (web UI), a process restart leaves the client idle — the disconnect intent is honored.
- [x] Desired state survives failed connect attempts at start (server unreachable at boot): the desire stays, the client logs the failure and stays up (same contract as service mode's "initial connect failed … staying up").
- [x] Service mode (`--config FILE|URL`) behavior is unchanged: it connects via its config and does not run the desired-state restore.
- [x] Deleting the profile named in the desired state clears the pending desire.
- [x] `autoConnectOnce` is fully removed: no fields/methods in `UpdateSettings`, no marker logic in `DesktopApp`/`ClientHost`; an old `update-settings.json` that still carries the `autoConnectOnce` key loads fine (key ignored, dropped on the next save).
- [x] New tests cover the store (absent/corrupt file → defaults, persist/clear round-trip) and the new wiring (connect marks desired, disconnect clears, delete clears, start-up restore skips unknown profile and service mode); marker tests are removed/reworked; full test suite green; `dotnet format IdNet.slnx whitespace style` clean (pre-commit hook runs it).
- [x] `knowledge-base/features/client-updates/client-self-update.md` documents desired-state reconnect instead of the one-shot marker.

## Approach

Before/after (from the find-a-way decision):

```mermaid
flowchart LR
    subgraph Before["Before: one-shot marker"]
        U1[update-exit] -->|mark autoConnectOnce| R1[restart] -->|consume once| C1[connect]
        X1[crash / reboot / redeploy] --> R2[restart] --> I1["idle (manual Connect)"]
    end
    subgraph After["After: desired state"]
        C2[connect request OK] -->|persist connected:profileId| R3[restart] -->|desired?| C3[auto-connect]
        D2[user disconnect] -->|clear desired| R4[restart] --> I2[idle]
    end
```

1. **New store** `src/IdNet.Client.Core/Storage/ConnectionStateStore.cs` (naming after `AccessRuleStore`): file `~/.config/idnet/connection-state.json` via `ConfigPaths.File(...)`, JSON shape `{ "connectOnStart": false, "profileId": null }` (camelCase, `JsonSerializerDefaults.Web`). Read once per start like its siblings; absent/corrupt file → defaults (`false`/null). API: `ConnectOnStart`, `ProfileId` (read-only peeks), `MarkConnected(string profileId)`, `Clear()`. Persist with the same atomic tmp+move + 0600 pattern as `UpdateSettings.PersistLocked` (src/IdNet.Client.Core/Storage/UpdateSettings.cs:93); memory stays authoritative on disk failure.
2. **DesktopApp writes intent** (src/IdNet.Client.Core/App/DesktopApp.cs):
   - Ctor: create `ConnectionStateStore` (own injectable path param for tests, like the other stores).
   - `RequestConnect(Profile)` (line 405): in the `err is null` branch next to `PersistSelection(p.Id)` (line 441) also `ConnectionState.MarkConnected(p.Id)`. Synchronous intent write — no dependency on `Engine.SessionStarted`, so a connect that passes request validation but fails later during handshake still leaves "wanted connected", which is the desired retry-on-next-restart semantics.
   - `RequestDisconnect()` (line 462): `ConnectionState.Clear()` immediately (intent-based, regardless of teardown outcome).
   - `DeleteProfile(id)` (line 285): after removing, if `ConnectionState.ProfileId == id` → `Clear()`.
3. **ClientHost restores on start** (src/IdNet.Client.Core/App/ClientHost.cs:137–152): replace the whole `ConsumeAutoConnectOnce` block with:
   - Only when `opts.ConfigPath is null` (service mode keeps its `--config` connect and skips restore) and `app.ConnectionState.ConnectOnStart`:
   - Resolve the profile by `ConnectionState.ProfileId` (lock `_gate` via `FindProfile`); unknown id → `Clear()` + AppLog line, no connect.
   - `app.RequestConnect(profile)`; log success/failure. On failure keep the desire (retry on the next restart) and stay up, mirroring the service-mode wording ("staying up — fix it in the web ui").
   - This runs before the web server starts (same position as today's block), so the UI's first state poll already shows connecting/connected.
4. **Strip the marker from the update path**: `DesktopApp.ApplyStagedUpdateAsync` (lines 85–100) shrinks to a straight `await Engine.Platform.InstallSelfUpdateAsync(...)` passthrough (the doc comment becomes: restart restoration is desired state's job now — no marker write, no discard-on-failure). `UpdateSettings` loses `_autoConnectOnce`, `AutoConnectOncePending`, `MarkAutoConnectOnce`, `ConsumeAutoConnectOnce`, the `AutoConnectOnce` member of `FileShape`, and the marker paragraphs of the class doc comment. Old files with the extra key deserialize fine (unknown key ignored) and the key disappears on the next save.
5. **Tests** (tests/IdNet.Tests/):
   - New `ConnectionStateStoreTests`: absent file → defaults; `MarkConnected`/`Clear` round-trip persists and re-reads; corrupt file → defaults and next save repairs; mode 0600.
   - Rework `AutoUpdatePathTests`: the two marker tests are replaced by — install-success path leaves no marker writes at all (update restart restoration is now invisible to the update path); failed install no longer needs marker discard logic.
   - Rework `UpdateSettingsTests`: drop the Auto_Connect_Once trio; keep autoUpdate coverage (absent file, set + persist, CLI/env precedence tests are elsewhere and untouched).
   - DesktopApp-level: connect marks desired / disconnect clears / delete-of-desired-profile clears; ClientHost restore: desired + known profile → connect requested; unknown profile → cleared + no connect; `--config` present → no restore.
6. **Knowledge base**: rewrite the "Reconnecting after an update restart" section of `knowledge-base/features/client-updates/client-self-update.md` (desired state in `connection-state.json` replaces the one-shot marker; the update path no longer touches any flag) and the one-shot mention in `knowledge-base/index.md:50`. `log.md` entry comes with the commit (knowledge-base skill).

Implementation order: store → DesktopApp wiring → ClientHost swap + marker strip → tests → docs.

## Alternatives Considered

- **Option A — patch the existing one-shot `autoConnectOnce` path** (diagnose logs, fix the exact break): rejected — it only ever covers update-triggered exits; crash/OOM/reboot/redeploy still leave the client idle, and the single-shot special case stays fragile across builds (the likely cause here is exactly such a build-boundary or a silent consume-side failure). Keep it as a fallback only if the logs disprove the desired-state diagnosis.
- **Option C — harden `--config URL` (persist the fetched config) + fix the re-exec `ctl.sock` race**: orthogonal to this bug, user decision to split into separate tasks; do not fold into this plan.
- **Keep `autoConnectOnce` one release alongside desired state**: rejected by decision — delete completely; the transition cost is one manual reconnect (see Risks).

## Risks & Open Questions

- **One-time transition**: a client deployed from the current build has no `connection-state.json`; after deploying this fix the first restart (including the update that ships it) will not restore — the user reconnects once via the web UI and from then on every restart restores. Legacy `autoConnectOnce` markers on disk are ignored (explicit decision: no migration shim). Document this in the KB page.
- **Policy change**: every restart of a "was connected" client now reconnects. This is the requested behavior for headless/deploys; for interactive desktop use it means "VPN comes back after reboot" — judged desirable; the explicit-disconnect escape hatch is preserved and tested.
- **Boot-time retry noise**: desired=connected + unreachable server → each restart attempts one connect and logs the failure; no crash, no loop inside the process (the engine's own reconnect loop is disarmed on the failed attempt like any user connect).
- **Impact-analysis note**: `DesktopApp.RequestConnect` walks at LOW risk (4 impacted, 1 direct caller) per GitNexus; `ClientHost.RunAsync` is the host entry point for all three desktop platforms — changes there must keep the `--config` service path byte-for-byte compatible in behavior.
- No open questions remain from the decision record: marker fate (delete) and Option C split (separate tasks) are settled; the log-based diagnosis of the current failure became optional evidence and does not gate this plan.
