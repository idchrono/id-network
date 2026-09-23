# Knowledge Base Update Log

## 2026-09-23
* **Update**: Docker images are now published to Docker Hub as `idchrono/idnet-server` and `idchrono/idnet`. Compose profiles reference the Hub names. `container.sh build --push` pushes to Hub; `deploy-server-container.sh` pulls from Hub instead of using `docker save | ssh load`. [containerization.md](containerization.md), [deploy-run.md](deploy-run.md).
* **Archive**: Chain Connection plan completed (commit cc924cb) — nested TUN chain implemented, proxy mode removed from the desktop client. Moved to `plans/archive/features/chain-connection.md`. [desktop-client.md](desktop-client.md) updated: stale proxy-mode DNS paragraph removed.
* **Removal**: the macOS client is gone — `src/IdNet.Mac` (the `idnet-mac` app: profiles, web UI, launchd service), its tests (`MacAppTests`, `MacWebApiTests`) and `scripts/install-service-macos.sh` were deleted; `scripts/build.sh` no longer cross-compiles osx-arm64 (the `--no-macos` flag is gone) and the deploy scripts no longer pass it. [macos-client.md](macos-client.md) is marked **deprecated** (architecture record); what survives in code is the `IdNet.Core` macOS glue (`MacTun`, `MacNetConfig`, `UtunFraming`) with its off-macOS unit tests. [architecture.md](architecture.md), [node-agent.md](node-agent.md) and [deploy-run.md](deploy-run.md) updated accordingly.
* **Creation**: [scripts/deploy-server-container.sh](../scripts/deploy-server-container.sh) — remote VPS deployment of the server container from a dev machine (image push, host setup, legacy-binary migration, verify).
* **Fix**: The compose `exit` profile dropped `sysctls: net.ipv4.ip_forward` (docker rejects sysctls in the host network namespace) — the host must set it itself; [containerization.md](containerization.md) notes the requirement.
* **Update**: The web UI's bind address is fixed by the server: 127.0.0.1, plus the exit gateway's **overlay IP** (mesh members only) when the exit node is active — never a public interface. `--web-host` / `IDNET_WEB_HOST` are removed from the server (client apps keep theirs). Both compose server profiles now run host-networked: control/data bind the host ports directly, the web UI sits on the host loopback (+ the overlay IP for `exit`), and no ports are published. A co-located node container points its config at the host's bridge IP. [containerization.md](containerization.md).

## 2026-09-22
* **Update**: The server is now **container-only** — removed the standalone server deployment paths (`scripts/deploy-server.sh`, `scripts/run-server.sh`, the `server` role of `scripts/install-service.sh`, the `idnet-server` artifact of `scripts/build.sh`). [deploy-run.md](deploy-run.md) is now container-first (with a note for migrating old binary installs), and [containerization.md](containerization.md) is the primary server deployment guide.
* **Update**: Added YAML frontmatter to all 13 concept documents (type, title, description, tags, status, generated).
* **Fix**: Removed duplicate Responder paragraph in [node-agent.md](node-agent.md).
* **Fix**: Corrected stale macOS claim in [security-and-limitations.md](security-and-limitations.md) — macOS TUN is implemented.
* **Creation**: Established [index.md](index.md) with structured listing by category.
* **Creation**: Established this [log.md](log.md) for update history.
* **Update**: Restructured [README.md](README.md) as bundle root with OKF version declaration and quick-start guide.
