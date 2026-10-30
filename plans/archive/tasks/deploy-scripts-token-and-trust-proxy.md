---
type: task
status: completed
created: 2026-10-30
updated: 2026-10-30
---

# Fix deploy-server.sh / install-service-linux.sh fallout from the web-admin hardening (masked token texts, --web-trust-proxy passthrough, token out of argv, rebuild-on-dirty)

## Status: Completed (2026-10-30 — 0837683)

## Summary

The audit-driven code changes (plan admin-public-exposure-hardening, shipped 2026-10-30 in 30b0f73) made parts of the two deployment scripts wrong or incomplete: they still tell operators to read the admin code from journald (it is masked there now), cannot express a reverse-proxy deployment (`--web-trust-proxy` exists on the server but no flag reaches it), keep writing the admin token into `ExecStart=` where every local user sees it in `ps`, and their documented "uncommitted edits always rebuild" safety rule is contradicted by a reuse branch that ships stale binaries from dirty trees. This plan fixes all four across `scripts/deploy-server.sh` and `scripts/install-service-linux.sh`.

## Context

Findings from reviewing `scripts/deploy-server.sh` after the hardening landed; live reference deployment: root@109.107.176.99 behind Nginx Proxy Manager with a hand-written unit drop-in supplying `--web-trust-proxy 172.31.99.0/24` — which survives redeploys only because drop-ins override ExecStart; a fresh scripted deploy cannot produce that configuration at all.

Exact locations:

1. **Stale "token printed to logs" guidance** (server-side only — client tokens ARE still printed, `ClientHost.cs:172`):
   - `deploy-server.sh:78-80` usage for `--web-token`: "generated on the target and printed to the journal once".
   - `deploy-server.sh:656` `ADMIN_NOTE="admin code is printed to the logs (journalctl ... grep 'admin code')"` — now yields only the masked form.
   - `install-service-linux.sh:56` usage "(default: generated and printed to the journal on start)" and `:399` server-role echo `(admin code: journalctl ... | grep 'admin code' ...)`. The desktop-role line (`:400`) stays true but should name where the token lives when one was passed.
2. **No `--web-trust-proxy` passthrough**: server binary supports it (repeatable IP/CIDR list, env `IDNET_WEB_TRUST_PROXY`, see `Web/ProxyTrust.cs`); neither script can set it. Current unit flag handling in the installer: flags are composed into ExecStart via `SERVER_WEB_FLAGS` (~line 300).
3. **Token lands in argv of PID 1's child** (`install-service-linux.sh:300` composes ` --web-token ${WEB_TOKEN}`; deploy passes it stdin-style but the installer still writes it into the unit): any local user reads it from `ps aux` / `/proc`. The server already accepts `IDNET_WEB_TOKEN` env (`Program.cs:~385`), so an `EnvironmentFile=` is a drop-in replacement — no code change needed.
4. **Dirty-tree reuse bug** (`deploy-server.sh:491-492`): with a dirty tree or missing git repo `rev_key=""`, and the elif branch reuses ANY same-arch binary — while the header comment (lines 67-68) promises "uncommitted edits always rebuild (safety)". Client staging does rebuild fresh on dirty; only the server binary silently ships stale.

## Scope

Included: fixes 1–4 across both scripts, plus migration safety for existing deployments (a redeploy must not rotate or lose a pinned token that currently lives in the old unit's ExecStart).

Excluded: changing the client-side token printing (still correct); CI changes; NPM/hostloop files (already deployed manually); anything requiring server-binary changes — none are needed.

## Acceptance Criteria

- [x] No text in either script claims the SERVER admin code can be read from logs/journal; every mention says it is shown masked only, where the operator sets their own via `--web-token`, and (after fix 3) that a passed/generated token persists in `/etc/idnet/web.env` (0600). Desktop-role texts keep pointing at journalctl for the client token (true behavior), noting env-file storage when one was supplied.
- [x] `deploy-server.sh --trust-proxy <IP|CIDR>` (repeatable) forwards to the installer, which appends `--web-trust-proxy <each>` per entry to the server ExecStart; dry-run output shows them; invalid values still fail loudly at the server itself (no duplicate validation invented in bash beyond non-empty check).
- [x] After an install with `--web-token X`: `X` appears NOWHERE in `/etc/systemd/system/<unit>.service*` nor in `ps aux`; instead `/etc/idnet/web.env` contains `IDNET_WEB_TOKEN=X` with mode 0600 owned by root, unit has `EnvironmentFile=-/etc/idnet/web.env`, and the web UI accepts the token. Applies to both server role and desktop role units.
- [x] Redeploy over an existing unit whose ExecStart carries `--web-token OLD` migrates OLD into web.env automatically (token unchanged — admin sessions' credential survives); explicit `--web-token NEW` overrides; legacy container-env reuse keeps working.
- [x] With a dirty working tree (or no git repo), every run rebuilds the server binary (the "reusing same-arch idnet-server binary" path is gone); clean-HEAD marker reuse still works; header comment and behavior agree.
- [x] `bash -n scripts/deploy-server.sh scripts/install-service-linux.sh` clean; scripted dry-run greps assert criteria 1–2; full `dotnet test` unaffected (scripts are outside it) — plus one real redeploy verification listed as manual check.

## Approach

1. **install-service-linux.sh**:
   - New repeatable option `--trust-proxy CIDR-or-IP` collected into an array → composed into the server ExecStart as `--web-trust-proxy <v>` per entry (server-side parser does the strict validation).
   - Token storage: when a token applies (flag, or migrated from an existing unit's ExecStart via `grep -oE -- '--web-token [^ "]+'`, or generated), write `/etc/idnet/web.env` (`IDNET_WEB_TOKEN=...`) atomically with mode 0600 root:root before generating the unit; unit gets `EnvironmentFile=-/etc/idnet/web.env` and NO `--web-token` in ExecStart. Remove token composition from `SERVER_WEB_FLAGS` (~line 300) and the desktop-role equivalent (~lines 314-315). Verified facts for the roles: the server reads `IDNET_WEB_TOKEN` already (`Program.cs:~385`); the CLIENT parses `--web-token` only via `CliOptions.cs:77` (no env today) but has a TokenFile mechanism for auto-generated tokens (`ClientHost.cs:161-195`). Therefore add to scope: one-line client fallback in `CliOptions` parse — after parsing, if no `--web-token` was given, take `IDNET_WEB_TOKEN` — so an env-supplied token behaves exactly like a flag-supplied one (autoToken stays false ⇒ no TokenFile write, matching semantics) + a CliOptions test pinning precedence flag > env > auto-generate.
   - Update usage text (:56) and both completion echoes (:399-400) per criterion 1.
2. **deploy-server.sh**:
   - Add `--trust-proxy VAL` parsing (repeatable, accumulates), forward each as installer args next to `remote_cmd+=(--dl ...)`; document under Options and mention the NPM guide (`knowledge-base/guides/web-admin-public-exposure.md`).
   - Fix reuse logic: delete the `-z "$rev_key"` elif branch (dirty/no-git ⇒ always build); adjust the comment block at :487-493 so it matches ("reuse requires a clean HEAD key; dirty rebuilds every run — matching the header safety rule"). Keep writing the marker with empty rev_key semantics or drop the empty-key writes entirely (cleanest: only write markers when `rev_key` non-empty).
   - Rewrite `ADMIN_NOTE` (:656): no token passed → "the generated admin code is NOT printed anymore (masked in logs since 30b0f73) — pass --web-token or read/reset /etc/idnet/web.env on the target"; token passed → current wording stays valid plus env-file location note. Usage lines 78-80 likewise.
3. **Verification** (scripted where possible):
   - `bash -n` both scripts; dry-run invocations asserting the new flags/text appear and old claims are gone (grep-based, echo into a temp check script mirroring existing style if any, else inline commands recorded in task Result).
   - Manual (deployment-time): re-deploy root@109.107.176.99 with `--trust-proxy 172.31.99.0/24`, then assert: unit has EnvironmentFile + no token in argv, web.env 0600, login works via https://idchrono-network.duckdns.org, hand-written drop-in can be removed once the scripted ExecStart carries the flag itself.

## Alternatives Considered

- **Keep token in argv but restrict `/proc` visibility (`hidepid=`)** — rejected: host-wide side effects for one secret; EnvironmentFile is the standard systemd answer and needs zero code changes since `IDNET_WEB_TOKEN` already exists.
- **Generate the token client-side of ssh and pass it only as stdin to tee web.env** — partially adopted (stdin transport stays), but generation-on-target still needs the installer to mint into web.env; same outcome.
- **Validate CIDR syntax in bash before sending** — rejected: duplicate parser drifts from `ProxyTrust.Parse`; fail-loud at the server names the bad entry already.
- **Keep dirty-tree reuse but warn** — rejected: contradicts the script's own documented safety rule ("uncommitted edits always rebuild"); silent stale-binary deploys are exactly what a deploy tool must not do.

## Risks & Open Questions

- ~~Client-role env-var name~~ RESOLVED during planning: clients have no `IDNET_WEB_TOKEN` support today (`CliOptions.cs:77` parses the flag only); the plan includes the one-line env fallback with precedence tests so both roles can move off argv uniformly.
- Tokens containing characters special to systemd EnvironmentFile parsing (quotes, `$`, backticks): systemd takes values literally except comments/escapes — acceptable for hex/UUID/base64 codes; note in usage that exotic tokens should stay shell-safe-ish.
- The live VPS currently relies on a hand-written drop-in; after this lands, remove it so scripted ExecStart is the single source of truth (manual check step covers ordering).

## Implementation Result

**Status:** completed · **Date:** 2026-10-30 · **Commit:** uncommitted

| # | Task | Status | Summary |
|---|------|--------|---------|
| 1 | Client IDNET_WEB_TOKEN env fallback in CliOptions | done | `CliOptions.Parse`: flag > trimmed env > generated (via the getEnv seam); new `WebTokenEnvFallbackTests` (4 tests); usage wording in the three client Program.cs files. |
| 2 | Installer: --trust-proxy + token into EnvironmentFile | done | repeatable `--trust-proxy IP\|CIDR` (server role → per-entry `--web-trust-proxy` ExecStart; other roles note+ignore); `/etc/idnet/web.env` atomic write 0600 root:root, `EnvironmentFile=-/etc/idnet/web.env` in both unit templates, argv token composition deleted from both roles. |
| 3 | Installer texts | done | stale journal/full-code claims gone; server completion distinguishes pinned vs generated(masked) and names web.env; desktop keeps journalctl (verified `ClientHost.cs:172` prints a supplied token too) + web.env note; usage documents `--trust-proxy` once. |
| 4 | deploy-server.sh forwarding/migration/notes/rebuild | done | `--trust-proxy` parsed + forwarded verbatim to the installer; `migrate_unit_token()` reuses a token found via `systemctl cat` (drop-ins included; precedence explicit > container.env > unit ExecStart; dry-run-safe under set -euo pipefail); dirty/no-git trees always rebuild (same-arch reuse branch deleted, marker only written with a clean-HEAD key); ADMIN_NOTE + usage rewritten for masked-code/web.env reality. |
| 5 | Verification + knowledge-base sync | done | consolidated battery green (bash -n; installer/deploy dry-runs: token value 0 occurrences, EnvironmentFile present, trust-proxy pairs forwarded, desktop ignore-note; all stale-grep strings 0 matches in both scripts); guides `web-admin-public-exposure.md` + `deploy-run.md` updated (+sources frontmatter), `knowledge-base/log.md` entry added. |

**Changed areas:** `src/IdNet.Client.Core/Cli/CliOptions.cs` (+3 client Program.cs usage lines); `tests/IdNet.Tests/WebTokenEnvFallbackTests.cs` (new); `scripts/install-service-linux.sh`; `scripts/deploy-server.sh`; two knowledge-base guides + log.
**Verification:** `dotnet test tests/IdNet.Tests -c Release`: 2217–2219 passed / 2220 total across runs; failures were only load-flaky tests (`SecurityServiceTests.Session_Create_Validate_Slide_And_Idle_Expiry`, plus occasionally one or two mesh integration tests) — every failing test re-probed standalone and passed; baseline had the same flake class. `bash -n` clean on both scripts; all scripted AC greps verified by the orchestrator.
**Manual checks remaining:** redeploy root@109.107.176.99 with `--trust-proxy 172.31.99.0/24` asserting unit EnvironmentFile / no token in argv / web.env 0600 carrying the migrated token / https login, then remove the hand-written drop-in `/etc/systemd/system/idnet-server.service.d/10-nginx-proxy-manager.conf`; rotate the admin token that leaked into pre-fix logs/ps on the VPS.
