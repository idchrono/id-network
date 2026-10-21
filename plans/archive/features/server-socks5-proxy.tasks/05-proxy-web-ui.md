# 05 — Server web UI: Proxy tab

**Status:** done
**Depends on:** 04
**Plan:** [Server SOCKS5 Proxy on the Mesh IP (+ inbound source-IP anti-spoofing)](../server-socks5-proxy.md)

## Description

Plan Approach step 5, in `src/IdNet.Server/Web/ui/src`: types in `types.ts`, `getProxy`/`putProxy` in `api.ts`, a `"proxy"` tab in `store.tsx` + `components/TabBar.tsx` + `App.tsx`. NEW `components/ProxyPage.tsx` following `BackupsPage.tsx` conventions:

- enable toggle, port, username;
- password setter with Generate (`crypto.getRandomValues`, 20 chars) and a "password set" indicator;
- allow-mode radio + device checklist from the clients list (hide revoked and `exit-node`);
- status line (`Listening on ip:port · N active` / `Unavailable: reason` / stopped);
- connection string `socks5h://user@ip:port`; right after saving a new password, show `socks5h://user:pass@ip:port` once with Copy and do not keep it in the store.

Reuse existing styles in `style.css`. Then regenerate the static bundles with `scripts/ui-build.sh` (bash; Node is at /c/Program Files/nodejs). Only server bundles should change — if the client bundle (`src/IdNet.Client.Core/Web/static/index.html`) changes from the rebuild, revert it with `git checkout`.

## Acceptance Criteria

- [ ] New vitest test (next to `__tests__/logs-modal.test.tsx`, using `fakeServer.ts`): the tab renders, a save sends a partial PUT, the new-password string is shown once; `npm test` in `src/IdNet.Server/Web/ui` green.
- [ ] `npm run build` (tsc + vite) succeeds; `src/IdNet.Server/Web/static/index.html` regenerated and contains the Proxy tab.
- [ ] `dotnet build IdNet.slnx` still clean.

## Result

Done (uncommitted).

Changed:
- `src/IdNet.Server/Web/ui/src/components/ProxyPage.tsx` (new) — Proxy tab: enable toggle, port, username, password + Generate (crypto.getRandomValues, 20 url-safe chars) + "password set" badge, all/selected radio + device checklist (revoked and `exit-node` hidden), status line, `socks5h://user@ip:port`, one-time `socks5h://user:pass@ip:port` with copy/dismiss held in component state only; save PUTs only changed fields.
- `src/IdNet.Server/Web/ui/src/types.ts` — `ProxyStatus` / `ProxySettings` / `ProxyUpdate`; `ClientRow.nodeIdHex` comment updated.
- `src/IdNet.Server/Web/ui/src/api.ts` — `getProxy(api)` / `putProxy(api, body)`.
- `src/IdNet.Server/Web/ui/src/store.tsx`, `components/TabBar.tsx`, `App.tsx` — `"proxy"` tab (between Downloads and Logs).
- `src/IdNet.Server/Web/ui/src/__tests__/proxy-page.test.tsx` (new) — 6 tests: tab renders status/connection string/filtered checklist, unavailable reason, partial PUT, new password shown once (gone after leaving the tab and after the next save), generatePassword shape.
- `src/IdNet.Server/Web/static/index.html` — rebuilt (contains the Proxy tab). join/downloads rebuilt byte-identical after normalizing CRLF→LF (the build emitted CRLF from CRLF sources; HEAD is LF).
- `src/IdNet.Core/Coordination/Registry.cs` + `src/IdNet.Server/Web/ClientsEndpoints.cs` — `ClientStatus` gains optional trailing `NodeIdHex`, always filled from the record.
- `knowledge-base/server/web-api-contract.md` — `/api/clients` documents `nodeIdHex`; Proxy section notes the UI tab behaviour.

Verification:
- `cd src/IdNet.Server/Web/ui && npm ci --prefer-offline` — OK.
- `npm test` — 2 files, 17 tests passed (6 new + 11 logs).
- `npm run build` (tsc + vite ×3) — OK; `static/index.html` contains `label:"Proxy"`.
- `dotnet build IdNet.slnx` — 0 errors; no warnings in touched files (all pre-existing).
- `dotnet test tests/IdNet.Tests --no-build --filter "FullyQualifiedName~WebApiTests|FullyQualifiedName~ProxyWebApiTests"` — 144 passed, 2 failed, both outside this change: `LogsWebApiTests.No_Params_Merges_Ring…` (Windows file lock on a temp log) and `DesktopWebApiTests.Stats_Idle_Has_The_Documented_Shape` (client desktop stats non-zero).

Deviations:
- `GET /api/clients` returned no `nodeIdHex` (`ClientStatus` had no such field), but `allowedDevices` holds node ids, so the checklist could not be built. Added the optional `NodeIdHex` field (gitnexus impact: LOW, one constructor caller). This also makes the existing exit-traffic labels in ClientsTable resolve.
- Ran `npm run build` only in the server ui instead of `scripts/ui-build.sh`, so the client bundle was not touched; task 01's version stays in the working tree.
- Proxy settings are kept in ProxyPage's local state instead of a store slice like backupsData, so the one-time credential can never land in the store. The bind IP shown while the proxy is not listening comes from `GET /api/server/mesh`.
