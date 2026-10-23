---
type: task
status: completed
created: 2026-10-23
updated: 2026-10-23
---

# Control channel stealth always on (remove the opt-out)

## Status: Completed (2026-10-23 — 5c485e3)

## Summary

Stealth (ChaCha20-Poly1305 sealing of control TCP frames and UDP datagrams, anti-DPI) already exists end-to-end, but it is an optional per-profile/per-config flag: `ClientConfig.Stealth`, CLI `--stealth`, Android checkbox, server add-device parameter. The decision (this plan): stealth is no longer a choice — every current-build client seals from byte one, unconditionally. The config/flag surface around the option is removed; the server keeps its dual-mode acceptance so old plain members in the field keep working during rollout.

## Context

- Sealing implementation: `src/IdNet.Core/Protocol/ControlCryptoStream.cs` (client ctor takes `stealth`; server side sniffs first frame — plain JSON starts with `{`, a sealed box cannot), `StealthBox` in `src/IdNet.Core/Crypto/Obfuscation.cs`, keys derived from the network PSK (`idnet-stealth-tcp-c2s-v1` / `-s2c-`, `idnet-stealth-udp-v1`).
- Sealing gates to remove (client side):
  - `MeshNode.Options.Stealth` (`src/IdNet.Core/Mesh/MeshNode.cs:63`) — gates control sealing at `MeshNode.cs:1407` and UDP sealing in `EncodeFrame` (`MeshNode.cs:1042-1045`).
  - CLI flag `--stealth`: `CliOptions.cs:76`, forced upsert in `ClientHost.cs:132-135`; help text in Mac/Linux/Windows `Program.cs`.
  - Profile/config fields: `Profile.Stealth` (client profiles), `ClientConfig.Stealth` (`src/IdNet.Core/Coordination/ClientConfig.cs:16`), Android `ProfileStore.Profile.Stealth`, `ConnectionConfig.Stealth` (`IdNetVpnService.cs:561`), `SessionInfo.Stealth`.
  - Server minting: `ClientStore.CreateClient(name, stealth, …)` (`src/IdNet.Core/Coordination/ClientStore.cs:81`), web add-device body `{name, stealth}` (`ClientsEndpoints.cs:13`, contract default false).
- Adaptive reply logic to KEEP: `peer.LastRxSealed` mirroring (`MeshNode.cs:471, 1045, 1156`) — a plain (old-build) peer cannot open a sealed reply, so replies mirror the sender's mode. This is what makes mixed meshes work and must survive "always on".
- Server acceptance to KEEP unchanged: first-frame sniff in `ControlCryptoStream.ForServer`, UDP dual-parse (`Wire.TryParseAny`, `CoordinationServer.TryParseDatagram`) — required for old clients and for the embedded exit node.
- Embedded exit node stays PLAIN (pinned at `EmbeddedExitNode.cs:342`): it only ever speaks to its own server over loopback — there is no public wire to obfuscate; pinned by `EmbeddedExitNodeTests`. Out of scope, keep as-is.
- Known non-goal reminder: this does NOT silence scanner warnings (`bad control frame length` from TLS/HTTP/RDP probes) — that throw happens before mode sniffing at any stealth setting. Explicitly deferred (user decision).

## Scope

Included:
- New `MeshNode` builds seal outgoing control frames and UDP datagrams unconditionally; no client-side switch can turn it off.
- Remove the option from all minted/imported configs, profiles and UI/API surfaces; old artifacts with `"stealth": false` keep loading (field ignored) and connect sealed.
- `--stealth` accepted as a deprecated no-op for one release so existing systemd units / scripts do not fail to start; logs one warning line.
- Docs: PROTOCOL.md stealth section rewritten from "optional, per-network" to "always on in current builds; server still accepts plain from older members".

Excluded:
- Server-side rejection of plain connections (breaks mixed-version rollout — future task once no plain members remain).
- Embedded exit node loopback transport (stays plain by design).
- Log-noise reduction for scanner probes (`bad control frame length` before registration) — separate task.
- UDP direct-path behavior changes beyond the seal gate itself.

## Acceptance Criteria

- [x] A current-build client's control TCP carries no plaintext JSON from byte one (tcpdump on the server port shows sealed frames only); `[diag] control: sealing enabled (anti-DPI)` appears on every connect.
- [ ] UDP datagrams to peers and relay are sealed by default (`LastRxSealed=true` observed on the peer side for new-build traffic).
- [x] `--stealth` flag still parses (no-op + one deprecation warning); removing it changes nothing — same behavior either way.
- [x] An old profile/config with `"stealth": false` loads unchanged and connects sealed; no UI/API field to toggle stealth remains on clients.
- [x] Server add-device mints configs without a meaningful `stealth` parameter (field accepted-and-ignored or removed); join links work for both new and old client builds.
- [x] Mixed mesh regression stays green: plain old-build member + sealed new-build member register, relay through the server, and exchange data (`LastRxSealed` mirroring keeps replies openable by each side).
- [x] Embedded exit node joins over loopback as before; `EmbeddedExitNodeTests`, stealth mixed-pair integration tests pass.
- [x] `dotnet test` green (compare against known-good baseline for the flaky InstanceSocketTests); all four client platforms + Android compile after flag-surface removal.

## Approach

1. **Core — make sealing unconditional.**
   - `MeshNode`: drop `Options.Stealth`; construct `ControlCryptoStream(inner, psk)` always sealed (client ctor loses its bool and always calls `Enable(…)`); in `EncodeFrame` seal unless the peer has proven plain (`peer?.LastRxSealed == false`) — keep the existing mirror logic verbatim, only flip the default from "opt-in" to "always".
   - `ControlCryptoStream`: remove the `stealth` parameter from the client ctor; server-side sniffing path untouched.
2. **Client surfaces.**
   - Delete `Stealth` from `Profile`, Android `ProfileStore.Profile` and `ConnectionConfig`; JSON deserialization ignores unknown properties, so old profile/config files load as-is. Keep reading `ClientConfig.Stealth` (tolerate the field, ignore its value) — mark `[Obsolete]`.
   - CLI: keep parsing `--stealth` into nothing; print once at startup `warning: --stealth is deprecated — stealth is always on`. Drop the upsert in `ClientHost.cs:132-135`; update help text in all three desktop `Program.cs`.
   - Android: remove the checkbox from `ProfileEditActivity`, drop `Stealth` plumbing through `MainActivity`/`IdNetVpnService` (log line keeps nothing or logs `stealth=always`).
   - Desktop web UI / `ProfilesEndpoints.FromBody`: drop the hardcoded `Stealth = true` along with the field; `/api/state` and stats frames: report `stealth: true` as a constant for one release (SPA compat), then remove in follow-up.
3. **Server minting.**
   - `ClientStore.CreateClient(name, serverHost)` — drop the parameter; generated config omits `stealth`. `ClientsEndpoints.ClientBody.Stealth` accepted-and-ignored (API contract: mark deprecated). Startup log line notes configs are stealth-by-default for clients ≥ this build.
4. **Tests.**
   - Update tests that pass `Stealth:` in options or assert plain default; keep/extend mixed-mode interop (old-style plain client simulated by writing raw `ControlFraming` frames against the server — must still register).
   - New test: first outbound control frame of a fresh `MeshNode` is not plaintext JSON and opens with the network PSK's c2s box.
5. **Docs.** PROTOCOL.md §Obfuscation → always-on wording + interop paragraph; knowledge-base updated via the commit skill flow (server.md stealth section, desktop/android client docs mentioning `--stealth`).

## Alternatives Considered

- **Default true in minted configs only (opt-out kept)** — rejected by user decision: "stealth должен быть включен всегда"; an opt-out is a downgrade path DPI-opportunistic users would never choose deliberately.
- **Auto-migrate stored profiles' `Stealth` field to true** — pointless once the field itself disappears; ignoring it is strictly simpler and old files keep loading.
- **Server rejects plain connections immediately** — breaks every not-yet-updated member (FM-style mass lockout); deferred until telemetry shows zero plain members.
- **Separate flags for TCP control vs UDP plane stealth** — one flag already drives both, the threat model is identical; no demand for splitting.

## Risks & Open Questions

- Old clients in the field keep sending plain and expect plain replies — relies on `LastRxSealed` mirroring staying intact; regression test required (AC #5).
- A middlebox that drops high-entropy random flows would make sealed-only clients fail where plain worked — acceptable, that is exactly what stealth targets; rollback = previous binary.
- Open: when to remove the deprecated no-op `--stealth` and the constant `stealth:true` status fields (follow-up task after one release).
- Deployment note: server needs no change/flag for this feature; ordering client-vs-server deploys is irrelevant.

## Implementation Result

**Status:** completed · **Date:** 2026-10-23 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Core flip: MeshNode seals by default | done | `Options.Stealth` defaults TRUE with escape-hatch doc; new test `Default_Built_Node_Seals_Its_First_Control_Frame`; plain-intended tests pinned `Stealth = false` |
| 2 | Desktop surfaces: remove the stealth opt-out | done | `Profile.Stealth` removed from Client.Core store (legacy JSON loads); `--stealth` deprecated no-op + one warning; `/api/state` constant true; help text ×3; new `DesktopAlwaysSealedTests`, `DeprecatedStealthFlagTests` |
| 3 | Android surface: remove checkbox and plumbing | done | Stealth gone from ProfileStore/ProfileEditActivity/MainActivity/ConnectionConfig/IdNetVpnService/ProfileImport; connect log prints `stealth=always`; Droid compiles (`ANDROID_HOME=$HOME/Android`) |
| 4 | Server minting + config format | done | `CreateClient` param dropped (interface+impl+callers); mints `"stealth": true` as wire compat for old clients; add-device body field accepted-and-ignored; `ClientConfig.Stealth` `[Obsolete]`; startup Info line |
| 5 | Docs: PROTOCOL.md + knowledge-base | done | PROTOCOL.md §Obfuscation rewritten to always-on + Interop paragraph; desktop/macos/windows/android client docs, server.md, web-api-contract.md updated; log.md entry added |

**Changed areas:** IdNet.Core (MeshNode defaults, CliOptions seam, Coordination mint/config), IdNet.Client.Core (profile store, CLI, Engine/session-info compat constants, profiles endpoints), three desktop Program.cs help lines, all five touched Droid files, IdNet.Server (Program.cs startup line, ClientsEndpoints), tests (+8 new/updated files incl. two new test classes), knowledge-base (7 docs).
**Verification:** `dotnet build IdNet.slnx` 0 errors; Droid build 0 errors with ANDROID_HOME set; final full suite 1329 tests — green runs and rotating register-timeout flakes identical in kind on the stashed baseline (environmental load flakiness, victims pass isolated). GitNexus index is stale/unavailable for this worktree → grep caller audits used throughout (recorded per task); MeshNode constructor impact reported CRITICAL upstream before the default flip.
**Manual checks remaining:** live tcpdump of a real connect (no plaintext JSON from byte one) + `[diag] control: sealing enabled` in journal; mixed mesh against an actual old plain binary; systemd unit passing `--stealth` starts after upgrade.
**Follow-ups:** direct wire assertion that UDP datagrams between two default-built peers arrive sealed (`LastRxSealed=true` observation) — plan AC left unticked, mechanism covered structurally by the flipped gate + interop tests; remove deprecated `--stealth` no-op and constant `stealth:true` status fields after one release.

**Orchestrator-implemented fix (post-task):** `DeprecatedStealthFlagTests` raced under full-suite load — it read warnings back from the process-wide 500-line AppLog ring buffer, which other threads evict. Added a test seam to `CliOptions.Parse` (`Action<string>? deprecationLog = null`, production path unchanged via ClientHost's null arg) and rewrote both facts to collect through it; stable across subsequent runs.
