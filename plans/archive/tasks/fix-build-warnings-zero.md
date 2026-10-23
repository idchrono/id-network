---
type: task
status: completed
created: 2026-10-23
updated: 2026-10-23
---

# Zero build warnings for IdNet.slnx (25 warnings fixed at source)

## Status: Completed (2026-10-23 — 8dea4ee)

## Summary

`dotnet build IdNet.slnx` currently emits 25 warnings across 7 categories (CS0420, CS8602, CS8604, CS8123, CS9113, CA1416, xUnit2013). Fix every warning at its source with idiomatic local changes so a clean build has zero output; two of them are latent NRE paths, not just noise. No suppression policy change (`NoWarn`, `TreatWarningsAsErrors`) — decided in find-a-way: fix by cause only.

## Context

Warning inventory from the current tree (all line numbers verified against HEAD):

| Count | Code | Location | Cause |
|-------|------|----------|-------|
| 8 | CS0420 | `src/IdNet.Client.Core/Tunnel/ExitRoutingPolicy.cs:52,56,61,77,82,91,119,141` | `_snapshot` declared `volatile` yet passed `ref` to `Volatile.Read/Write` |
| 2 | CS0420 | `src/IdNet.Core/Mesh/AccessControl.cs:36,39` | same for `PeerAccessPolicy._rules` |
| 2 | CS8602 | `src/IdNet.Core/Crypto/Identity.cs:27`, `src/IdNet.Server/EmbeddedExitNode.cs:145` | `Path.GetDirectoryName()` returns `string?`; code does `dir.Length > 0` → **latent NullReferenceException** if path has no directory part |
| 1 | CS8602 | `src/IdNet.Core/Mesh/MeshNode.cs:793` | `Options.GatewayCandidatesFor` is `Func<IPAddress?, IReadOnlyList<string>?>` (nullable result) iterated directly in `PickExitPeer` |
| 2 | CS8604 | `src/IdNet.Client.Core/Tunnel/LocalExitRouter.cs:233,241` | local `Parse(string)` (`:257`) returns `IPAddress?` but its result goes into non-nullable `IClientPlatform.RemoveTunnelRoute(IPAddress)` / `RemoveDirectRoute(IPAddress)`; the null throws inside `RemoveQuietly` and is swallowed — contradicting Parse's own comment "an unparseable entry is skipped" |
| 2 | CS8604 | `tests/IdNet.Tests/StealthInteropTests.cs:116,120` | `MeshNode.OverlayIp` is `IPAddress?`, passed to `FakeIpv4(IPAddress dst, …)` after registration was awaited |
| 2 | CA1416 | `src/IdNet.Client.Windows/WinPlatform.cs:485` | `WindowsIdentity.GetCurrent()` / `.IsSystem` flagged as windows-only; project deliberately targets plain `net10.0` for Linux cross-compilation (see csproj TFM note), so the analyzer cannot infer the OS |
| 2 | CS8123 | `src/IdNet.Client.Core/Tunnel/Engine.cs:903` | lambda tuple labels `(name:, ip:)` differ from target type `(string Name, IPAddress? OverlayIp)` of `MeshDeviceDirectory`'s self-info func — silently ignored |
| 1 | CS9113 | `src/IdNet.Core/Net/PortForwarder.cs:427` | primary-constructor parameter `owner` of `UdpFlow` never read (constructed at `:344` with `this`) |
| 3 | xUnit2013 | `tests/IdNet.Tests/RoutingSettingsTests.cs:924,927,931` | `Assert.Equal(0, r.ExitRules.Count)` instead of `Assert.Empty(r.ExitRules)` |

Related knowledge-base pages: mesh access policy snapshot pattern (`knowledge-base/guides/mesh-access.md`, referenced from `AccessControl.cs` doc comments); exit routing snapshots (`ExitRoutingPolicy` class doc). No open plan overlaps (plans/ has no open items).

## Scope

**Included:** all 25 warnings above, src and tests; the two latent NRE fixes that come out of them.

**Excluded:** build-policy changes (`TreatWarningsAsErrors`, per-project `warnaserror`, new analyzer enables), any refactor beyond what a warning's fix requires, future-warning-proofing.

## Acceptance Criteria

- [x] `dotnet build IdNet.slnx` completes with `0 Warning(s)`.
- [x] `dotnet test` passes unchanged (volatile-swap semantics for `PeerAccessPolicy` / `ExitRoutingPolicy` are covered by existing tests — confirm they still pass; no behavior change intended anywhere except the two null paths).
- [x] No `#pragma warning disable`, no new `NoWarn`, no `!` in src code (null-forgiving allowed only in the two test call sites if a local capture is uglier than warranted).
- [x] Pre-commit formatting hook (`dotnet format IdNet.slnx whitespace style`) clean on touched files.

## Approach

Ordered steps, each independently compilable:

1. **CS0420 — one volatility mechanism.** In `ExitRoutingPolicy.cs` drop the `volatile` modifier from `_snapshot`; keep every access as explicit `Volatile.Read/Write` (already all of them; ctor assignment stays a plain write before publication). Adjust the class doc comment "a reference type so the field can be volatile" to say "so it swaps atomically via Volatile.*". In `AccessControl.cs` do the same for `_rules`, and convert the remaining direct read in `IsAllowed` (`Evaluate(_rules, …)` → `Evaluate(Volatile.Read(ref _rules), …)`) so removing the modifier cannot silently downgrade that hot-path read. Rationale for keeping `Volatile.*` rather than the reverse: the swap-site intent is documented at each call and dominates both files' usage.

2. **Latent NREs (CS8602 ×3).**
   - `Identity.Save` and `EmbeddedExitNode.Save`: replace `if (dir.Length > 0)` with `if (dir is { Length: > 0 })`.
   - `MeshNode.PickExitPeer`: wrap the candidate loop — `if (_opt.GatewayCandidatesFor is { } candidates && candidates(destinationIp) is { } ids)` then iterate `ids` (null result = no opinion, falls through exactly like an empty list does today).

3. **Null route entries (CS8604 ×2).** `LocalExitRouter.CleanupLeftovers`: bind `Parse(s)` and skip nulls instead of calling remove with null — matches Parse's documented "skipped, not fatal": `if (Parse(s) is { } ip) RemoveQuietly(() => platform.RemoveTunnelRoute(ip));` (same for `RemoveDirectRoute`).

4. **Tuple labels (CS8123).** `Engine.cs:903`: drop the `(name:, ip:)` labels from the self-info lambda — names come from the target type `(string Name, IPAddress? OverlayIp)`.

5. **Dead parameter (CS9113).** Delete `RuleState owner` from `UdpFlow`'s primary constructor (`PortForwarder.cs:427`) and the `this` argument at its single construction site (`:344`).

6. **CA1416 guard.** In `WinPlatform.IsElevated()` gate the WindowsIdentity line behind a runtime check the analyzer honors: `if (OperatingSystem.IsWindows() && WindowsIdentity.GetCurrent().IsSystem) { return true; }`. No cascade to callers (`Program` path at `:59` unchanged), no csproj change. Rejected alternative recorded below.

7. **Tests.**
   - `RoutingSettingsTests.cs:924,927,931`: `Assert.Equal(0, r.ExitRules.Count)` → `Assert.Empty(r.ExitRules)`.
   - `StealthInteropTests.cs:116,120`: registration is already awaited above both lines, so capture once after the wait — `var aIp = a.OverlayIp!; var bIp = b.OverlayIp!;` — and pass those to `FakeIpv4` (keeps the assertion honest via the preceding `WaitUntilAsync`, one `!` per node instead of four).

8. **Verify:** full `dotnet build IdNet.slnx -v n` → 0 warnings; `dotnet test`; GitNexus `detect_changes({scope: "all"})` before committing per AGENTS.md.

No diagrams: every step is a local tweak with no structural or message-flow change.

## Alternatives Considered

- **Option B — suppress categories** (`NoWarn`/`#pragma warning disable` for CS0420;CS8602;CS8604;CS8123;CS9113;CA1416): fastest, but silences future real bugs in the same categories and leaves the two latent NREs. Rejected — user asked to fix, not hide.
- **Keep `volatile`, drop `Volatile.Read/Write` calls** (the other CS0420 resolution): equivalent semantics, but loses the explicit acquire/release intent documented at each swap site and touches more lines than deleting one modifier. Rejected.
- **CA1416 via `<NoWarn>CA1416</NoWarn>` in `IdNet.Client.Windows.csproj`** ("whole assembly is windows-only by design"): defensible given the deliberate plain-net TFM, but blindsides genuine future CA1416 findings in that project. Rejected in favor of the runtime guard.
- **TreatWarningsAsErrors regression gate**: explicitly declined during find-a-way (may break builds on SDK/analyzer upgrades). Out of scope.

## Risks & Open Questions

- Step 1 touches the packet hot path (`PeerAccessPolicy.IsAllowed`) — mechanically safe (same memory-ordering guarantees), but run the existing policy tests before commit; warn if any test asserted volatile-field layout specifically (none known).
- Removing `owner` from `UdpFlow` assumes no reflection/serialization over it — none exists (private sealed class); re-check with `context()`/grep before deleting per AGENTS.md impact rule.
- None open otherwise.

## Implementation Result

**Status:** completed · **Date:** 2026-10-23 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | One volatility mechanism (CS0420 ×10) | done | Dropped redundant `volatile` modifiers in `ExitRoutingPolicy._snapshot` / `PeerAccessPolicy._rules`; wrapped the direct read in `IsAllowed` into `Volatile.Read` so nothing silently downgraded; doc comment updated. GitNexus flagged `PeerAccessPolicy` HIGH upstream — internal-only edits, covered by green policy tests. |
| 2 | Null-safety fixes in src (CS8602 ×3, CS8604 ×2) | done | `dir is { Length: > 0 }` in both `Save`s (latent NRE closed), null-result guard on `GatewayCandidatesFor` invocation in `PickExitPeer`, null-Parse entries skipped in `CleanupLeftovers`. GitNexus flagged `PickExitPeer` CRITICAL upstream — edit preserves fall-through semantics exactly; covering tests green. |
| 3 | Remaining warnings + tests | done (orchestrator-implemented after 2 agent deaths) | Tuple labels dropped (`Engine.cs`), dead `owner` param removed from `UdpFlow` (+ its single construction site), `OperatingSystem.IsWindows()` CA1416 guard in `WinPlatform.IsElevated`, three `Assert.Empty` swaps, two captured locals with one `!` per node in `StealthInteropTests`. Two dispatched subagents reported completion but left zero tree changes; remainder implemented directly and verified. |

**Changed areas:** IdNet.Client.Core (Tunnel/Engine, ExitRoutingPolicy, LocalExitRouter), IdNet.Core (Crypto/Identity, Mesh/AccessControl, Mesh/MeshNode, Net/PortForwarder), IdNet.Server (EmbeddedExitNode), IdNet.Client.Windows (WinPlatform), IdNet.Tests (RoutingSettingsTests, StealthInteropTests).
**Verification:** `dotnet build IdNet.slnx --no-incremental` → **0 Warning(s), 0 Error(s)** (was 25); `dotnet test`: **1329/1329 green**; `dotnet format … whitespace/style --verify-no-changes` clean; no new pragmas/NoWarn anywhere; `!` only at the two specified test captures. Note: the hook's literal command `dotnet format IdNet.slnx whitespace style` crashes on SDK 10.0.113 (pre-existing repo/hook quirk — it treats `style` as a project path); the valid equivalents pass.
**Manual checks remaining:** None.
