# Knowledge Base Update Log

## 2026-09-22
* **Update**: The server is now **container-only** — removed the standalone server deployment paths (`scripts/deploy-server.sh`, `scripts/run-server.sh`, the `server` role of `scripts/install-service.sh`, the `idnet-server` artifact of `scripts/build.sh`). [deploy-run.md](deploy-run.md) is now container-first (with a note for migrating old binary installs), and [containerization.md](containerization.md) is the primary server deployment guide.
* **Update**: Added YAML frontmatter to all 13 concept documents (type, title, description, tags, status, generated).
* **Fix**: Removed duplicate Responder paragraph in [node-agent.md](node-agent.md).
* **Fix**: Corrected stale macOS claim in [security-and-limitations.md](security-and-limitations.md) — macOS TUN is implemented.
* **Creation**: Established [index.md](index.md) with structured listing by category.
* **Creation**: Established this [log.md](log.md) for update history.
* **Update**: Restructured [README.md](README.md) as bundle root with OKF version declaration and quick-start guide.
