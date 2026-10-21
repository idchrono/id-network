# 06 — Update knowledge-base

**Status:** done
**Depends on:** 05
**Plan:** [Server SOCKS5 Proxy on the Mesh IP (+ inbound source-IP anti-spoofing)](../server-socks5-proxy.md)

## Description

Plan Approach step 6.1, via the `knowledge-base` skill (`.claude/skills/knowledge-base/SKILL.md`):

- NEW `knowledge-base/features/socks-proxy/socks-proxy.md` (purpose, mesh-only usage, settings, allow-list, password hashing, trust model, limits, logs, troubleshooting);
- update `server/server.md` (proxy section);
- update `core/security-and-limitations.md` (inbound anti-spoofing invariant, gateway promotion race, mixed-version coverage, proxy trust model);
- update `guides/mesh-access.md` (receivers can trust the overlay source);
- verify `server/web-api-contract.md` from task 04; update `index.md` and `log.md`.

Describe what the code actually does (read it), not just the plan.

## Acceptance Criteria

- [ ] All listed pages exist/are updated and are linked from `knowledge-base/index.md`; a `log.md` entry is added.
- [ ] Facts match the code (ports, limits, file names, API shape, verdict names).

## Result

DONE — all listed pages created/updated and linked from index.md; log.md entry added.

- NEW [features/socks-proxy/socks-proxy.md](../../knowledge-base/features/socks-proxy/socks-proxy.md): purpose, mesh-only bind, public-internet egress filter, settings shape, PBKDF2 password hashing, device gate, limits/lockout, destination filter normalization, lifecycle, trust model, logging, troubleshooting.
- UPDATED [server/server.md](../../knowledge-base/server/server.md): new "SOCKS5 proxy" section with cross-link.
- UPDATED [core/security-and-limitations.md](../../knowledge-base/core/security-and-limitations.md): new "Inbound source-IP anti-spoofing" subsection + proxy trust bullet in exit-traffic trust.
- UPDATED [guides/mesh-access.md](../../knowledge-base/guides/mesh-access.md): receivers can trust overlay source note.
- VERIFIED [server/web-api-contract.md](../../knowledge-base/server/web-api-contract.md): proxy endpoints already documented from task 04.
- UPDATED [index.md](../../knowledge-base/index.md): new `features/socks-proxy/` group listed.
- UPDATED [log.md](../../knowledge-base/log.md): 2026-10-22 entries for all changes.
