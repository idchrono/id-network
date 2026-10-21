---
type: bug
status: completed
created: 2026-10-20
updated: 2026-10-21
---

# Startup connect self-heal (desired-state supervisor) + server connection traceability

## Status: Completed (2026-10-21 — e6e9351)

## Summary

Incident on `desktop-global` (.249), 2026-10-20 ~13:4x local time: during a coordinated rollout the client's single start-up register attempt hit a transient failure — TCP was accepted but no answer to our sealed register within exactly its 10 s timeout. Because there is **no retry after an initial connect fails for the process lifetime**, the machine stayed offline ~3 h until someone pressed Connect in the web UI (which then succeeded in 174 ms with identical versions on both sides). Two defects: (1) a failed start-up/manual/service-mode connect ends at Idle "press Connect" forever — the desired-state plan deliberately chose "retry only on next restart"; (2) the server leaves no trace of an accepted-but-unanswered connection (`HandleControlAsync` lets unexpected exceptions kill its fire-and-forget task silently, and all per-connection diag lines are verbose-gated), making this failure class undiagnosable after the fact. Fix: a desired-state supervisor in `DesktopApp` that retries transient failures indefinitely with capped backoff (stops on fatal rejection / explicit disconnect) + server hardening (catch-all warn log, always-on Info-level connection lifecycle lines, 30 s first-frame timeout) + deploy toggle `IDNET_VERBOSE=1`.

## Context

- **Incident evidence** (.249 journal + VPS journal/file logs): server restarted with v...133922 at CEST 10:41:11 (= ~local 13:41); the old client reconnected fine (registered in 280 ms, stealth on) — proving PSK/sealing/server all healthy; self-update installed the new binary and restarted the service at local 13:41:50 (server logged `- desktop-global left` the same second); the one start-up attempt got TCP handshake OK but no register answer for exactly 10 s → `TimeoutException("coordination server accepted … never answered our register")`; other clients on the SAME version registered successfully in those exact seconds; manual connect at local 16:53 succeeded. So: a transient single-connection blip × zero retries = multi-hour outage, with no forensic trail on either side.
- **Client code paths** (shared `IdNet.Client.Core` — Linux/macOS/Windows desktop clients):
  - `DesktopApp.TryRestoreConnection` (`src/IdNet.Client.Core/App/DesktopApp.cs:~486`) — one-shot restore per process start; "a failed connect request KEEPS the desire … retry on the next restart" (archived plan `client-desired-state-reconnect`, AC line 70).
  - Service mode: `ClientHost.RunAsync` `--config` block (`src/IdNet.Client.Core/App/ClientHost.cs:~137`) — same dead end ("staying up — fix it in the web ui").
  - Manual connect: `TunnelEndpoints.cs:48 → RequestConnect`.
  - `Engine.Connect` returns as soon as the session is accepted; registration happens asynchronously inside `PumpAsync`; failure surfaces via `Engine.FailAsync` (`src/IdNet.Client.Core/Tunnel/Engine.cs:~1293`) → teardown + Idle status. The in-session auto-reconnect loop (`ArmReconnect`/`ReconnectAsync`, Engine.cs:1346/1368; budget `MeshNode.MaxReconnectAttempts=10` × `ReconnectBackoff(n)=min(30s, 2^(n-1))`) is armed only from `WatchForTunnelDeath` — never for a first connect that fails.
  - Failure classification source: exceptions thrown by `MeshNode.ConnectAndRegisterAsync` (`src/IdNet.Core/Mesh/MeshNode.cs:~1373`): `TimeoutException` (register silence) = transient; `InvalidOperationException("registration rejected by server: <reason>")` = fatal config/credential problem; socket/DNS errors around dial/write/read = transient.
- **Server code paths**: `CoordinationServer.HandleControlAsync` (`src/IdNet.Core/Coordination/CoordinationServer.cs:294`) is fire-and-forget from the accept loop (line 290) and catches only `IOException/ObjectDisposed/OperationCanceled`; any other exception on the first-frame sniff / register path kills the task silently — socket stays open, no answer, zero log lines. Per-connection diag (`tcp: connection from …`, close with `(never registered)` suffix, AEAD-sniff decisions) goes through `_diag`, which `Program.cs` wires to `ServerLog.Info` only under `IDNET_VERBOSE=1/--verbose` (Program.cs:~140/~207); the deployed unit sets no such env → nothing survives.
- **Find-a-way decision record** (this conversation, settled): Option B + server hardening; retry semantics = transient-only infinite capped-backoff retries while desire stands; stop on fatal rejection / explicit disconnect / profile deletion-replacement; typed failure outcome from Engine instead of string matching; first-frame timeout 30 s included by default; `IDNET_VERBOSE=1` is a deploy step, not code.

## Scope

**Included**
- Client (`IdNet.Client.Core`, all three desktop platforms at once): typed connect-failure event on `Engine`; desired-state supervisor in `DesktopApp` covering the restore path (interactive), manual Connect failures and service-mode `--config` start-up failure; tests.
- Server (`IdNet.Core/Coordination` + wiring in `src/IdNet.Server/Program.cs`): catch-all for unexpected exceptions in `HandleControlAsync`; always-on Info-level connection lifecycle lines; 30 s first-frame timeout on control connections (test-shrinkable ctor param); tests.
- Knowledge-base update via the knowledge-base skill.

**Excluded**
- Android client (`IdNet.Client.Droid` has its own VpnService reconnect logic — untouched).
- Wire protocol changes: none, no new frame types; status-line wording stays byte-compatible for UI consumers.
- In-session `ArmReconnect` budget/behavior (unchanged; existing AutoReconnectTests stay green unmodified or only extended).
- The known separate issues from the archived plan's Option C (`--config URL` burned join link, re-exec `ctl.sock` race) — out of scope here.

## Acceptance Criteria

Client:
- [ ] Start-up restore with a transient register failure retries automatically without human action; log shows backoff attempts ("desired connect retry <n> …") until success.
- [ ] Server down >5 min at client start → when it returns, the client registers within one backoff cycle (≤ ~30 s) and mesh is up with no manual Connect.
- [ ] Fatal rejection (`RegisterRejected`: unknown client / revoked / key mismatch / wrong network / MAC mismatch; or profile validation error) stops retrying: reason shown once in status/log; fixing the config + Connect works afterwards.
- [ ] Explicit Disconnect during a backoff cancels the supervisor immediately; process shutdown likewise; deleting/replacing the desired profile re-targets or stops it per existing desire semantics.
- [ ] Service mode (`--config FILE|URL`): start-up failure is retried by the same mechanism (no more one-shot "staying up" dead end).
- [ ] No double-retry: while Engine State ∈ {Connecting, Connected} the supervisor stays idle; in-session `ArmReconnect` behavior unchanged.

Server:
- [ ] A control connection whose first frame never arrives is closed after ~30 s with an Info line (`tcp: <remote> no first frame within 30s — closing`); normal connects are unaffected (no behavioral change for healthy clients).
- [ ] An unexpected exception during first-frame read / register handling (e.g. `InvalidDataException` from the AEAD sniffer) logs a Warn with remote endpoint and closes the connection; no unobserved task exceptions in tests (`TaskScheduler.UnobservedTaskException` stays clean).
- [ ] Accept/close lifecycle lines appear at Info level **without** `IDNET_VERBOSE`, including `(never registered)` for connections that never completed register (journal + daily file both, via existing ServerLog mirror/sink).

Deploy:
- [ ] `/etc/systemd/system/idnet-server.service` on 109.107.176.99 gains `Environment=IDNET_VERBOSE=1`; after daemon-reload+restart the journal shows the `[diag]` stream plus the new lifecycle/warn lines, verified with a live client connect/disconnect cycle.

Build:
- [ ] Full suite green (`dotnet test`, comparing against the known-good baseline for environmentally flaky InstanceSocketTests), `dotnet format IdNet.slnx whitespace style --verify-no-changes` clean (pre-commit hook runs it).

## Approach

Ordered steps with files/symbols named. Implementation order: Engine typed outcome → DesktopApp supervisor → server hardening → tests → KB docs → deploy step last.

1. **Typed connect-failure outcome — `src/IdNet.Client.Core/Tunnel/Engine.cs`**
   - New public record + event next to the existing events (lines ~149–167): `public sealed record ConnectFailureInfo(string Reason, bool Fatal)` and `public event Action<ConnectFailureInfo>? ConnectFailed`.
   - In the registration-failure paths where `FailAsync` is invoked from `PumpAsync` (~lines 1105 overlay-IP timeout, ~1273 StartAsync fault), classify BEFORE stringifying: `TimeoutException` or socket/DNS errors → Transient; `InvalidOperationException` whose message starts with `"registration rejected by server:"` → Fatal (reason = that full message); any other unexpected exception → Transient with the full text in Reason. Fire `ConnectFailed`, then run today's `FailAsync` unchanged — status line wording is byte-identical, classification is additive metadata only.

2. **Desired-state supervisor — `src/IdNet.Client.Core/App/DesktopApp.cs` (+ one-line wiring in `ClientHost.RunAsync`)
   - New long-lived task owned by DesktopApp (`_desiredCts`, cancelled on `Dispose`), woken by `Engine.StateChanged`, the new `Engine.ConnectFailed`, and its own backoff timer (a TCS-based wait, no busy polling). Backoff provider is an optional ctor param defaulting to `(n) => MeshNode.ReconnectBackoff(n)` so tests can inject a 1 ms schedule.
   - Loop semantics: desire := `ConnectionState.ConnectOnStart` && desired profile resolvable. Act only when Engine State == Idle AND the last failure was transient AND not superseded (a "desire generation" counter bumped by successful RequestConnect / explicit Disconnect / DeleteProfile of the desired id). On act: AppLog `"desired connect retry <n> — attempting"` then `RequestConnect(desired)`; a validation error from that call is treated as fatal-stop for this generation.
   - Attempt counter resets when a session reaches Connected (`Engine.SessionStarted`). Stop conditions (cancel until next user Connect or profile change): Fatal `ConnectFailed`, explicit `RequestDisconnect()`, desired-profile deletion/replacement, `Dispose`. While State ∈ {Connecting, Connected} the loop does nothing — no fight with in-session `ArmReconnect` (which keeps owning mid-session deaths).
   - Entry points covered: `TryRestoreConnection` failure is no longer terminal (supervisor picks it up); manual Connect async failures are covered by the same mechanism; for service mode add a flag so the supervisor runs there too — `ClientHost.cs:~137` keeps its log line, retry now comes from the shared loop.

3. **Server hardening — `src/IdNet.Core/Coordination/CoordinationServer.cs` + wiring in `src/IdNet.Server/Program.cs`**
   - Constructor gains an optional always-on leveled channel consistent with the existing callback style (e.g. `Action<LogLevel, string>? log = null`, defaulting to no-op); Program wires it straight into `ServerLog.Info/Warn/Error`. `_diag` stays verbose-gated as today.
   - `HandleControlAsync`: move the accept/close lifecycle lines off `_diag` onto the new channel at Info (keep exact line shapes: `tcp: connection from <remote>`; close already carries `(never registered)` / node suffix). Add a generic `catch (Exception e)` after the specific catches → Warn `tcp: {remote} handler faulted ({e.GetType().Name}: {e.Message}) — closing` and return.
   - First-frame timeout: bound ONLY the first `ControlFraming.ReadAsync` in the loop with a linked CTS of 30 s (optional ctor param default, shrinkable like `presenceTimeout`, so tests can use ~1 ms); on expiry log Info (`tcp: {remote} no first frame within 30s — closing`) and return — the existing finally disposes. Subsequent reads keep their current unbounded behavior; DataLinkHello connections are covered by the same bound (they also start with a first frame).

4. **Tests — `tests/IdNet.Tests`**
   - New `DesiredConnectionSupervisorTests.cs`: transient failure → retries until success under injected 1 ms backoff; fatal rejection → exactly one attempt then stop, reason in status/log; Disconnect during backoff cancels immediately; desired-profile deletion stops the loop; service-mode path also retries. (Extends/parallels existing `DesiredConnectionStateTests` patterns.)
   - New or extended engine tests: classification — register timeout ⇒ Transient event with message preserved; RegisterRejected ⇒ Fatal, reason text intact; socket error ⇒ Transient. Existing `AutoReconnectTests` must stay green unmodified (behavior unchanged).
   - New `CoordinationConnectionLifecycleTests.cs` (using the existing `ControlClient` helper): silent client → connection closed after first-frame timeout + Info line captured via injected log channel; faulting stream on first read (`InvalidDataException`) → Warn logged, connection closed, no unobserved task exception; healthy register round-trip unaffected.

5. **Knowledge base — via the knowledge-base skill**
   - `knowledge-base/features/client-updates/client-self-update.md` "Restoring the connection across restarts": now also self-heals WITHIN a process lifetime for transient failures (supervisor), fatal rejections still stop with reason; service mode covered too.
   - Troubleshooting failure-mode catalog: new entry for this incident class ("start-up register blip → no retry until manual Connect; server left no trace") pointing at the supervisor + lifecycle lines as both fix and future diagnostic surface.
   - `knowledge-base/features/logging/file-logging.md`: note the always-on connection-lifecycle Info lines (no verbose needed) vs `_diag` still behind `IDNET_VERBOSE`.

6. **Deploy step (manual, after code ships to the VPS)** — on 109.107.176.99: add `Environment=IDNET_VERBOSE=1` under `[Service]` in `/etc/systemd/system/idnet-server.service`, `systemctl daemon-reload && systemctl restart idnet-server`; verify with a live client connect/disconnect cycle that the journal shows diag + lifecycle lines and daily file receives them.

**Verification battery (troubleshooting skill, post-deploy):** overlay pings from .249 to ≥1 peer; egress IP-echo = server public IP via built-in exit; `systemctl restart idnet-server` while all clients connected → every member rejoins within seconds including desktop-global with no human action; stop the server >5 min then start it → re-registration ≤30 s after return.

## Alternatives Considered

(from the find-a-way session)
- **Option A — arm existing bounded `ArmReconnect` on start-up failure** (≤10 attempts, ~9–15 min budget): rejected as primary fix — does not close outages longer than the budget and keeps two divergent reconnect semantics; remains a valid fallback if B's supervisor proves riskier in review.
- **Register retry over the same live TCP connection without teardown**: doesn't help packets lost on the path (the observed failure mode) and complicates framing state machine — rejected.
- **systemd-level retry via exit code + RestartSec**: breaks the "web UI stays up to fix a broken profile" contract and churns the process forever for permanently-broken configs — rejected.

## Risks & Open Questions

- Supervisor vs user-intent races (fast Connect/Disconnect toggling, profile swap mid-backoff): mitigated by the desire-generation counter + State gating; this is the main review-risk area of the plan — test coverage in step 4 targets it explicitly.
- Infinite retry against a permanently unreachable server = one log line per ≤30 s while down: accepted for headless service use (matches systemd `Restart=always` philosophy); status line stays stable ("reconnecting…"). If too noisy in practice, the cap is a single constant — no redesign needed.
- GitNexus index state at plan time: 51 commits behind this branch's HEAD and the working worktree not indexed; impact analysis was supplemented with text search per AGENTS.md (`RequestConnect` UNKNOWN risk resolved — exactly 3 call sites enumerated). Re-run `analyze` before implementation if graph gates matter for review.
- Open questions from the decision record: none (first-frame timeout settled as included, 30 s default).

## Implementation Result

**Status:** completed · **Date:** 2026-10-21 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Engine: typed connect-failure outcome (`ConnectFailed` event) | done | `Engine.ConnectFailureInfo(Reason, Fatal)` + `ConnectFailed`, fired exactly once per failed async connect attempt (all three emission points); only "registration rejected by server:" is fatal; status wording byte-identical (+3 tests; HIGH impact flag on FailAsync reviewed — signature/body untouched) |
| 2 | DesktopApp desired-state supervisor | done | event-driven, generation-stamped retry loop for transient failures while desire stands (backoff via `MeshNode.ReconnectBackoff`, cap 30 s); stops on fatal rejection / explicit disconnect / profile deletion; takes over at in-session budget exhaustion (+7 tests; two additive Engine seams: `AutoReconnectActive` + loop-end StateChanged fire) |
| 3 | Server connection traceability + catch-all handler faults + first-frame timeout | done | always-on leveled `_log` channel (accept/close lifecycle lines incl. `(never registered)` at Info, last-resort handler fault at Warn), ctor-shrinkable `firstFrameTimeout` bounding ONLY the first control read (default 30 s); wired to ServerLog in Program.cs (+3 tests) |
| 4 | Knowledge-base update | done | client-self-update.md within-lifetime self-heal section, file-logging.md always-on-vs-IDNET_VERBOSE note, troubleshooting FM10 entry (FM range bumped); every claim verified against shipped code |

**Changed areas:**
- `src/IdNet.Client.Core` — Engine.cs (typed failure outcome + two supervisor seams), App/DesktopApp.cs (the supervisor)
- `src/IdNet.Core/Coordination` + `src/IdNet.Server` — CoordinationServer.cs (`log:` channel, catch-all, first-frame timeout), Program.cs wiring
- `tests/IdNet.Tests` — EngineConnectFailureTests, DesiredConnectionSupervisorTests, ServerConnTraceabilityTests (13 new facts)
- Docs: knowledge-base/{features/client-updates/client-self-update.md, features/logging/file-logging.md, index.md, log.md}, .agents/skills/troubleshooting/SKILL.md

**Verification:** `dotnet build IdNet.slnx` 0 errors; `dotnet test`: **1148/1148 green** (baseline before any task: 1135/1135); both format checks (`whitespace`, `style`) clean. Each task's acceptance criteria were re-verified by the orchestrator on its own run and cumulatively in every subsequent one.

**Manual checks remaining:**
- Deploy: add `Environment=IDNET_VERBOSE=1` to `/etc/systemd/system/idnet-server.service` (VPS 109.107.176.99), daemon-reload + restart; confirm the journal shows both `[diag]` and the always-on lifecycle/Warn lines across a live connect/disconnect cycle — production change, needs explicit go-ahead.
- Post-deploy verification battery: overlay pings from .249 to ≥1 peer; egress IP-echo = server public IP via built-in exit; `systemctl restart idnet-server` while all clients connected → every member rejoins within seconds including desktop-global with no human action; stop the server >5 min then start it → re-registration ≤30 s after return.
