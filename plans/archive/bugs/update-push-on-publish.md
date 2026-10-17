---
type: bug
status: completed
created: 2026-10-17
updated: 2026-10-17
---

# Client notices a new version only after reconnecting (push the update announcement)

## Status: Completed (2026-10-17 — 3a3bcc8)

## Summary

The self-update announcement travels to clients **only inside the `Registered` reply**, so a client that is already connected when the server publishes a release never hears about it until its next re-registration — exactly the reported symptom ("клиент замечает новую версию только после повторного подключения"). The fix mirrors the established DnsPolicy push: a new control frame carries the announcement to every live member the moment `DownloadsState` reloads (publish / delete-latest), plus on public-address changes; client-side plumbing below `MeshNode.SetUpdate` is already event-driven and needs no changes. A small SSE addition makes the desktop Updates card reflect the offer instantly instead of waiting for its 10 s poll.

## Context

- Announcement delivery today: `src/IdNet.Server/Program.cs:188–206` builds a per-registration provider stamped into every `Registered.Update`; on the client it is seeded only in the register handler — `MeshNode.SetUpdate(reg…)` path (`src/IdNet.Core/Mesh/MeshNode.cs:579`).
- Publishing hot-swaps the catalog without restart (`ReleasePublisher … onChanged: stp.Reload`, `Program.cs:315`), and `DownloadsState.Reload()` raises a ready-made `Changed` event after every successful publish/delete (`src/IdNet.Server/Web/DownloadsState.cs:26–38`) — but nothing subscribes it to connected members.
- The precedent pattern (push a policy network-wide): DnsPolicy frame + `SendToAll` / `GatewayPresenceChanged` wiring (`Program.cs:237`, `CoordinationServer.SendDnsPolicy/SendToAll`, `src/IdNet.Core/Coordination/CoordinationServer.cs:600,1069`; client dispatch `MeshNode.cs:~1573 case DnsPolicy`).
- Client-side readiness (no changes needed below MeshNode): `SetUpdate` stores + fires `UpdateChanged` only on actual content change (`MeshNode.cs:291–311`, dedup via `SameAnnouncement`); subscribers already exist — desktop `Engine.ForwardUpdateAnnouncement` → `DesktopApp.cs:85` → `UpdateService.OnAnnouncement` (offer + auto-apply kick, `src/IdNet.Client.Core/Updates/UpdateService.cs:123–165`), Android `IdNetVpnService.cs:127` → `UpdateFlow.OnAnnouncement`.
- Mixed-version safety is designed in: unknown discriminators are skipped as `ControlUnknown` without killing the control link (`src/IdNet.Core/Protocol/Control.cs:204–254`, dispatch diag at `MeshNode.cs`). Old client builds keep today's reconnect-only behavior — accepted, supporting them live was explicitly ruled out.
- Desktop UI freshness today: `UpdatesCard.tsx` polls `GET /api/update` every 10 s while the Connection page is open (`src/IdNet.Client.Core/Web/ui/src/pages/connection/UpdatesCard.tsx:24–31`); the client SSE stream (`src/IdNet.Client.Core/Web/EventsEndpoint.cs`) has state/presence/log/stats frames but no update frame.
- Related archived plans: `plans/archive/features/client-auto-update.md` (the feature this bug sits in), `plans/archive/features/release-upload-web-ui.md` (hot-swap holder).

## Scope

Included:

- New control message `UpdateNotify { UpdateAnnouncement? Announcement }` pushed to all live members on announcement change.
- Server wiring: push on `DownloadsState.Changed` and on `PublicAddress.Changed`.
- Client handling of the frame through the existing `SetUpdate` path (desktop + Android get it for free).
- Live desktop card: `UpdateService.StateChanged` event → SSE `"update"` frame → instant refetch in `UpdatesCard`; regenerate the bundled UI.

Excluded:

- Support for old client builds that predate the new frame (they keep reconnect-only detection; unknown frames must simply not break them).
- Throttling/staggering of mass auto-updates — simultaneous apply across ~10–15 clients per server is acceptable by decision.
- Any change to Android UI/flow logic, download pipeline, hashing or install paths.

## Acceptance Criteria

- [x] A client connected when a new version is published sees the offer (and with auto-update ON applies it) without any reconnect — within seconds of publish.
- [x] Deleting the latest version during a live session updates clients live: surviving-version fallback announced, or `null` announcement clears/reset offers (`SetUpdate(null)` path).
- [x] A public-address change re-pushes the current announcement (new BaseUrl) to already-connected members; when downloads are disabled nothing is pushed.
- [x] The desktop Updates card reflects an offer/error/state transition as soon as the SSE `"update"` frame arrives; the existing 10 s poll remains as fallback and still works with SSE down.
- [x] An old client receiving `UpdateNotify` skips it (`ControlUnknown`, diag line) — no disconnect, no reconnect loop (framing-level test).
- [x] Registration seeding is unchanged: a fresh connect still gets the announcement in `Registered.Update`; identical repeated announcements fire no duplicate events.
- [x] Full test suite green; UI bundle regenerated via `scripts/ui-build.sh` so the shipped `Web/static/index.html` contains the new listener.

## Approach

```mermaid
sequenceDiagram
    participant Admin as Publish (web UI)
    participant Srv as CoordinationServer
    participant C as MeshNode (client in session)
    rect rgb(60,40,40)
    Note over Admin,C: BEFORE — announcement only inside Registered
    C->>Srv: register (t0)
    Srv-->>C: Registered { update: v1 }
    Admin->>Srv: publish v2 → DownloadsState.Changed fires, nobody listens
    Note over C: silent until reconnect ✗
    end
```

```mermaid
sequenceDiagram
    participant Admin as Publish (web UI)
    participant Srv as CoordinationServer
    participant C as MeshNode (client in session)
    rect rgb(30,60,30)
    Note over Admin,C: AFTER — push on publish / delete / address change
    C->>Srv: register
    Srv-->>C: Registered { update }  (seed unchanged)
    Admin->>Srv: publish v2 → DownloadsState.Changed [NEW subscriber]
    Srv-->>C: UpdateNotify { v2 } [NEW frame]
    Note over C: SetUpdate → UpdateChanged → offer / auto-apply ✓
    end
```

1. **Protocol** — `src/IdNet.Core/Protocol/Control.cs`: add `[JsonDerivedType(typeof(UpdateNotify), "update-notify")]` to the discriminator list (~lines 20–23); declare `public sealed record UpdateNotify : ControlMessage { public UpdateAnnouncement? Announcement { get; init; } }` next to `DnsPolicy` (server→member push of the current announcement, null = downloads switched off — same optionality as `Registered.Update`, line 107); add `"update-notify"` to `KnownTypes` (~line 234).
2. **Client dispatch** — `src/IdNet.Core/Mesh/MeshNode.cs`: in the control read-loop switch (next to `case DnsPolicy dp:` ~1573) add `case UpdateNotify un: SetUpdate(un.Announcement); break;`. Dedup and event semantics come from the existing `SetUpdate`/`SameAnnouncement`; no Engine/DesktopApp/Android changes.
3. **Server wiring** — `src/IdNet.Server/Program.cs`, right after the server is built (~line 237, beside the DNS-push subscription): a local `PushUpdate()` that returns when `updateAnnouncement is null` (downloads disabled) and otherwise calls `server.SendToAll(new UpdateNotify { Announcement = updateAnnouncement() })`; subscribe it to `dlState.Changed` (fires after `Current` swaps — re-read sees fresh data; covers publish, delete-latest fallback, switch-off) and to `publicAddress.Changed` (address detected/moved later: null→announcement or BaseUrl restamp).
4. **Live desktop card**:
   - `src/IdNet.Client.Core/Updates/UpdateService.cs`: add `public event Action? StateChanged`, raised OUTSIDE `_gate` whenever the observable snapshot (`_status` / `_available` / `_error`) actually changes — offer landing, silently-up-to-date transitions in `OnAnnouncement`, `Reset`, error set/clear (including auto-apply paths). Follow the "fire only on actual content change" discipline of `MeshNode.SetUpdate`.
   - `src/IdNet.Client.Core/Web/EventsEndpoint.cs`: subscribe an `Action onUpdate = () => onFrame("update", <snapshot json>)` alongside `onStats`, unsubscribe in the `finally`; reuse the `/api/update` snapshot shape — make `UpdatesEndpoints.Snapshot(o)` internal (currently private, line 95) and call it from both.
   - UI (`src/IdNet.Client.Core/Web/ui/src/`): add action `{ type: "update-changed" }` bumping a new `updateRev` counter in `store.ts` (precedent: `routingRev`); register `es.addEventListener("update", …)` next to the `"log"`/`"stats"` listeners in `App.tsx` (~375–393) dispatching it; add `updateRev` to the fetch effect deps in `pages/connection/UpdatesCard.tsx`, keeping the 10 s poll as fallback.
   - Regenerate the bundle: `scripts/ui-build.sh`.
5. **Tests**:
   - Framing/mixed-version (pattern of `DnsPolicyTests` "framing / mixed versions" section, `tests/IdNet.Tests/DnsPolicyTests.cs`): `"update-notify"` round-trips; a reader predating it yields `ControlUnknown`, link stays alive.
   - Server wiring in `tests/IdNet.Tests/UpdateAnnouncementWiringTests.cs`: publish through the holder → connected member receives `UpdateNotify` carrying the new version + hashes (assert via the raw control-client harness used by DnsPolicy push tests); delete-latest → pushed announcement falls back or goes null.
   - MeshNode-side in `tests/IdNet.Tests/UpdateAnnouncementTests.cs`: feeding an `UpdateNotify` sets `Update` and fires `UpdateChanged`; a content-equal repeat fires nothing; `null` resets with one event (extends the existing "MeshNode side" section).
   - `tests/IdNet.Tests/UpdateServiceTests.cs`: `StateChanged` fires exactly on real transitions — not for duplicate/equal announcements, equal-stamp no-ops or repeated nulls.
   - UI: reducer unit test for `updateRev` bump (`ui/src/__tests__`, fakeServer pattern); live-browser instant-card-refresh check stays a deployment-time manual verification (repo convention).

## Alternatives Considered

- **B — client periodic poll over the control channel** (`UpdateQuery` → reply): self-healing but adds latency up to the interval, constant background traffic for a once-a-month event, and more moving parts than reusing the existing `DownloadsState.Changed` hook. Lost on effort + noise.
- **C — piggyback the announcement on heartbeat `ControlPong`**: no new message type (better old-client compat), but delivery is bound to ping cadence instead of instant-on-publish, and it couples policy distribution onto a liveness mechanism when the codebase already has an explicit push pattern (`DnsPolicy`). Old-build compatibility was explicitly ruled out as a requirement.

## Risks & Open Questions

- None blocking. Notes:
  - `SendToAll` broadcasts to all live members regardless of network — consistent with how registration announcements are stamped today (single global catalog per server).
  - Push on every `PublicAddress.Changed` may re-send an announcement whose only difference is BaseUrl; client-side dedup treats it as a change and the state machine handles a same-version restamp silently.
  - Forgetting `scripts/ui-build.sh` leaves the shipped bundle without the SSE listener — covered by AC.

## Implementation Result

**Status:** completed · **Date:** 2026-10-17 · **Commit:** 3a3bcc8

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Protocol frame `UpdateNotify` + MeshNode dispatch | done | New `"update-notify"` control message (JsonDerivedType + KnownTypes) in Control.cs; MeshNode routes it through the existing deduping `SetUpdate`; framing round-trip/old-reader tests + MeshNode push test added. |
| 2 | Server push wiring on publish/delete/address change | done | Program.cs `PushUpdate()` subscribed to `DownloadsState.Changed` and `PublicAddress.Changed`, broadcasting via `SendToAll` (early-return when downloads disabled); three wiring tests incl. fallback/null pushes. |
| 3 | Live desktop card (StateChanged → SSE "update" → UI) | done | `UpdateService.StateChanged` fires outside `_gate` only on observable change; EventsEndpoint pushes a named `"update"` frame reusing the `/api/update` snapshot (`Snapshot` made internal); store gains `updateRev`, App.tsx listens, UpdatesCard refetches keeping its 10 s poll; bundle regenerated. |
| 4 | Update knowledge-base | done | client-self-update.md gained a "Live push" section; PROTOCOL/wire-protocol/server/web-api/desktop-client/deploy-run pages updated to registration-seed + live-push reality and the SSE `update` frame; log.md entry added per skill conventions. |

**Changed areas:** IdNet.Core (control protocol, MeshNode dispatch) · IdNet.Server (announcement push wiring in Program.cs) · IdNet.Client.Core (UpdateService event, EventsEndpoint/UpdatesEndpoints web layer, ui store/App/UpdatesCard + regenerated static bundle) · tests (framing, MeshNode push, server wiring, UpdateService events, SSE frame, UI reducer) · knowledge-base.

**Verification:** `dotnet test IdNet.slnx` — 1039/1039 green (baseline was 1029); vitest — 135/135; regenerated `Web/static/index.html` contains the `"update"` listener (`grep -c 'addEventListener("update"' → 1`).

**Manual checks remaining:**
- Live mesh: publish while a client is connected → offer appears within seconds without reconnect (auto-update ON applies it).
- Browser on the desktop Connection page: card flips instantly when the SSE `update` frame arrives, and still via ≤10 s poll with SSE down.
- A pre-frame old build receiving `UpdateNotify`: skip diag logged, control link stays up.

**Deviations:** deleting every release is unreachable (`ReleasePublisher.Delete` refuses the last one), so the null-push path was demonstrated by reloading an empty catalog instead — same code path as switch-off.
