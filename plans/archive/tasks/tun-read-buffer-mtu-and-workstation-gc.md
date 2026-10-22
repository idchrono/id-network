---
type: task
status: completed
created: 2026-10-22
updated: 2026-10-22
---

# Shrink LinuxTun read buffer to the real interface MTU + pin Workstation GC for idnet-client-linux

## Status: Completed (2026-10-22 — 4ca155f)

## Summary

Two small memory-footprint hardening items found during the OOM/disconnect investigation (client RSS ~214 MB after 1 h on ubuntu-dev; `idnet-server`/clients under global-OOM pressure on a 961 MB VPS):
(1) `LinuxTun.ReaderLoop` allocates a fixed 65 535-byte read buffer although the project configures every tunnel interface at MTU **1400** (`NetConfig.ConfigureInterface`, Mac, Windows all use 1400); (2) the Linux client executable does not pin its GC mode — make Workstation GC explicit in `IdNet.Client.Linux.csproj` so a stray `DOTNET_gcServer=1`/runtime default can never flip it and heap retention grows on small hosts.

## Context

- Buffer: `src/IdNet.Core/Tun/Tun.cs:125-126` — `const int Mtu = 65_535; var buf = new byte[Mtu];`.
- The tunnel MTU is applied by `_platform.ConfigureInterface(...)` (`Engine.cs:1140`, re-applied at :1275) which runs **after** `CreateTun` (`Engine.cs:574`) — i.e. after the TUN fd exists, and possibly while `ReaderLoop` already reads. Default kernel TUN MTU is 1500; this project lowers it to 1400 (never raises above default in practice).
- Cross-platform convention: Linux `NetConfig.cs:32` (`mtu = 1400`), Mac `MacNetConfig.cs:30`, Windows `WinNetConfig.TunnelMtu = 1400`. Android keeps a 65 536 buffer with an explicit comment; out of scope here.
- GC: no csproj in the repo sets any `<ServerGarbageCollection>`/`<ConcurrentGarbageCollection>`, and neither systemd unit passes `DOTNET_gcServer`; local client shows VSZ ~68 GB (address-space reservation churn) while RSS creeps to 200+ MB.
- Per CLAUDE.md: run GitNexus impact on `LinuxTun` before editing, gate commits with `detect_changes`.

## Scope

Included:
- `LinuxTun.ReaderLoop`: size the read buffer from the interface's **actual** MTU (read `/sys/class/net/<name>/mtu`) instead of 65 535.
- Defensive re-query/grow if a `read()` ever returns exactly `buf.Length` bytes (possible truncation signal).
- `<ServerGarbageCollection>false</ServerGarbageCollection>` in `src/IdNet.Client.Linux/IdNet.Client.Linux.csproj`.

Excluded:
- Android (`AndroidTun.cs`) and macOS (`MacTun.cs ReadMtu = 65_535`) buffers — separate follow-up if desired.
- The per-packet `new byte[n]` copy / `.AsTask().GetAwaiter()` churn in the same loop (tracked as its own ArrayPool item).
- GC settings for Mac/Windows/Droid executables and `IdNet.Server`.

## Acceptance Criteria

- [x] ReaderLoop's buffer is sized from a successful `/sys/class/net/<name>/mtu` read (+ small headroom), with fallback to the current 65 535 when sysfs is unavailable.
- [x] A read that fills the whole buffer triggers one re-query and (if MTU grew) an enlarged loop continues without dropping or corrupting packets; otherwise a `[diag]` warning is logged once per size change.
- [x] `idnet-client-linux.runtimeconfig.json` in build output contains `"System.GC.Server": false`.
- [ ] Full-tunnel traffic verified manually: overlay ping with `-s 1372` (MTU-1400 minus headers) and a bulk download through the tunnel show no corruption/fragmentation failures.
- [x] `dotnet test tests/IdNet.Tests` passes; existing TUN-related suites (`TunSelfTestTests`) unaffected.

## Approach

1. **LinuxTun buffer** (`src/IdNet.Core/Tun/Tun.cs`, ReaderLoop + new private helper):
   - Add a tiny `TryReadInterfaceMtu(string name)` helper: read and parse `/sys/class/net/<name>/mtu` (plain text, no P/Invoke; verified present on the target hosts). No ioctl needed.
   - At ReaderLoop start: query MTU for `Name`; on success allocate `new byte[Math.Clamp(mtu + 4, 128, MtuMax)]` (+4 B headroom — TUN reads with IFF_NO_PI return bare IP packets ≤ MTU); when sysfs is unreadable keep the existing 65 535 fallback.
   - In the loop: if `n == buf.Length`, re-read sysfs once; grow the buffer to the new MTU (or fall back) and log `[diag] tun read buffer resized …` via a one-shot callback — never silently truncate.
2. **GC pin** (`src/IdNet.Client.Linux/IdNet.Client.Linux.csproj`): add `<ServerGarbageCollection>false</ServerGarbageCollection>` to the existing PropertyGroup with a short comment (small-host RSS; explicit against env/runtime drift). Verify emitted runtimeconfig after `dotnet build`.
3. **Gates**: GitNexus `impact LinuxTun --direction upstream` before edits (expected: ctor/RunAsync callers in platform layer + tests only, LOW risk — no public signature changes); commit with `detect_changes --scope all`; run the manual MTU battery on ubuntu-dev against a live network.

## Alternatives Considered

- **Hardcode 1500** instead of querying: rejected — silently truncates if an operator raises the interface MTU (jumbo), and diverges from whatever `ConfigureInterface` applies after loop start.
- **Add `int Mtu` to `ITun`, set by Engine**: rejected for now — widens a cross-platform seam (Mac/Android/Droid implementations must follow) for one private buffer; ioctl keeps the change inside LinuxTun.
- **Also switch Android/Mac buffers in this task**: deferred — different device setup paths (`VpnService` / utun framing), need their own verification batteries.
- **Rely on `DOTNET_gcServer=0` env var instead of csproj**: rejected for the pin itself (env can be overridden per unit); keep it only as a deployment-side belt-and-braces option alongside systemd drop-ins from the incident notes.

## Risks & Open Questions

- MTU is applied after ReaderLoop starts (`Engine.cs:1140` vs `CreateTun` at :574): first query may see kernel default 1500 — safe (buffer ≥ packets) but means steady-state buffer is max(queried, later-applied); the fill-length re-query covers raises.
- Direct RSS saving from item 1 alone is small (~64 KB per instance); its value is correctness/consistency with the project's MTU convention and smaller stack/GC working set under churn — the ArrayPool follow-up carries the bulk of the traffic-driven savings.
- Workstation GC can slightly increase pause times on multi-core hosts; acceptable for a daemon, but worth one before/after RSS+latency observation on ubuntu-dev after deploy (open: measure 24 h trend).

## Implementation Result

**Status:** completed · **Date:** 2026-10-22 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Size LinuxTun.ReaderLoop read buffer from sysfs MTU | done | `Tun.cs`: `MtuMax` const + `TryReadInterfaceMtu`/`TryReadMtuFile`/`BufferSizeForMtu` helpers; ReaderLoop sizes buffer from sysfs (+4 B, clamped), re-queries once on full-buffer read and grows with a `[diag]` line per size change (warn-once when sysfs unreadable); optional `diag` ctor param wired to AppLog in `LinuxPlatform.CreateTun`; new `LinuxTunMtuTests` (15 cases, no root). |
| 2 | Pin Workstation GC for idnet-client-linux | done | `IdNet.Client.Linux.csproj`: `<ServerGarbageCollection>false</ServerGarbageCollection>` with comment; emitted runtimeconfig verified. |

**Changed areas:** `src/IdNet.Core/Tun/Tun.cs` (LinuxTun internals only, no `ITun` change), `src/IdNet.Client.Linux/LinuxPlatform.cs` (diag sink wiring), `src/IdNet.Client.Linux/IdNet.Client.Linux.csproj` (GC pin), `tests/IdNet.Tests/LinuxTunMtuTests.cs` (new).
**Verification:** `dotnet build IdNet.slnx` 0 errors; `dotnet format IdNet.slnx whitespace style --verify-no-changes` clean; `dotnet test tests/IdNet.Tests` 1321/1321 green (baseline 1306 + 15 new); `idnet-client-linux.runtimeconfig.json` contains `"System.GC.Server": false`.
**Manual checks remaining:** full-tunnel battery on ubuntu-dev (overlay ping `-s 1372` + bulk download, no corruption/fragmentation); 24 h RSS/latency trend after deploy to confirm the Workstation GC pin.
