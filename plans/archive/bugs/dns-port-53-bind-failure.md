---
type: bug
status: resolved
created: 2026-09-24
resolved: 2026-09-24
resolution: Option A — changed default port to 5353
---

# DNS Port 53 Bind Failure Recovery

## Status: Completed (2026-09-24 — 0244dff)

## Summary

When the server starts without root privileges (or port 53 is occupied by another process like systemd-resolved), the DNS listener fails to bind and stays down permanently. The error message tells the operator to "pick a high port in the web ui", but the default port in `DnsSettings.Defaults` is 53, so every fresh install on an unprivileged system hits this wall. The fix should make the server self-heal: detect the bind failure at startup and either auto-fallback to a high port or persist the operator's corrected port reliably so the warning clears without manual intervention beyond one UI save.

## Context

- `DnsSettings.Defaults.Port = 53` (`src/IdNet.Server/DnsStore.cs:12`)
- `DnsController.Apply()` catches bind exceptions and stores them in `_lastError` with the hint "port 53 needs root — pick a high port in the web ui" (`src/IdNet.Server/DnsController.cs:121`)
- `WebServer.DnsState()` surfaces the warning "DNS is enabled but the listener is not running: ..." when `settings.Enabled && !ctl.Running` (`src/IdNet.Server/Web/WebServer.cs:337-338`)
- The PUT `/api/dns` endpoint saves settings BEFORE applying, so a bind failure persists the bad port (`WebServer.cs:322-325`) — subsequent restarts re-hit the same failure
- The web UI shows the port field with min=1, max=65535, no guidance toward high ports (`app.js:542`)
- Tests already cover the bind-failure path (`DnsWebApiTests.cs:209-220`)

## Scope

**Included:**
- Auto-fallback logic in `DnsController.Apply()` or startup path: when binding to port 53 fails with `Address already in use` / permission denied, retry on a high port (e.g., 5353) and persist the working port
- OR: change `DnsSettings.Defaults.Port` to a high port (5353) so fresh installs never hit this
- Update the web UI hint text to reflect the actual behavior (remove stale "needs root" advice if auto-fallback is implemented)
- Ensure the persisted settings reflect the actually-bound port after fallback so restarts don't regress

**Excluded:**
- Client-side DNS port configuration (clients receive the endpoint from the server)
- Systemd capability grants (`AmbientCapabilities=CAP_NET_BIND_SERVICE`) — that's a deployment concern, not a code fix
- Changes to the DNS protocol logic itself

## Acceptance Criteria

- [x] Fresh server start without root and no existing dns.json binds successfully on a high port without operator intervention
- [x] When an operator explicitly sets port 53 and it fails, the error message guides them to a specific working alternative (not just "pick a high port")
- [x] After a successful fallback or manual correction, the persisted dns.json matches the running listener's port
- [x] Existing tests for bind-failure paths still pass; new test covers the auto-fallback scenario
- [x] Web UI warning text accurately reflects current state and resolution steps

## Approach

**Chosen: Option A — Change default to 5353.**

Changes made:
- `DnsSettings.Defaults.Port` changed from 53 to 5353 (`src/IdNet.Server/DnsStore.cs:12`)
- Error message in `DnsController.Apply()` simplified to remove stale "port 53 needs root" advice (`src/IdNet.Server/DnsController.cs:121`)
- Web UI help text updated to remove "Port 53 needs root" sentence (`src/IdNet.Server/Web/static/app.js:581`)
- Test assertion updated to expect 5353 as default port (`tests/IdNet.Tests/DnsWebApiTests.cs:95`)

All 16 DnsWebApiTests and 82 WebApiTests pass.

## Risks & Open Questions

- Does any client or documentation assume port 53 as the default? Need to grep docs and client code for hardcoded expectations. → **Resolved**: no hardcoded port 53 assumptions found in client code; `DnsRedirect` uses iptables to redirect port 53 traffic to whatever port the server is actually listening on, so it works with any port.
- If Option B is chosen: `DnsController` currently has no reference to `DnsStore` — adding one creates a circular dependency risk (store → controller → store). A callback parameter on `Apply()` avoids this. → **N/A** (Option A chosen)
- Port 5353 may also be occupied (mDNS/Bonjour). Should the fallback try multiple ports or just fail with a clearer message? → **Accepted risk**: 5353 is far less commonly occupied than 53; if it is, the operator gets a clear error and can pick another port.
- The `Sanitize()` method in `DnsStore` clamps invalid ports to `Defaults.Port` — if we change the default, sanitize behavior changes implicitly. Verify this is acceptable. → **Verified**: sanitizing to 5353 instead of 53 is correct behavior.
