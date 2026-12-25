# Install idnet

Each command below downloads the official release manifest
(`https://github.com/idchrono/id-network/releases/latest/download/manifest.json`) over HTTPS, selects the artifact for
the machine, checks it against the manifest's SHA-256 and hands over to the binary's own `install-service` (systemd
unit, LaunchDaemon or Windows service). Re-running the same command is the supported way to **update** — the installed
binary is replaced in place and the service, settings and data are kept.

The scripts need root (`sudo` or a root shell) — or an elevated PowerShell on Windows. The commands are pinned to the
`master` branch, the stable branch that matches `releases/latest`.

## Linux client (x64 / arm64)

```sh
curl -fsSL https://raw.githubusercontent.com/idchrono/id-network/master/install/install.sh | sudo sh
```

## macOS client (Apple Silicon)

```sh
curl -fsSL https://raw.githubusercontent.com/idchrono/id-network/master/install/install.sh | sudo sh
```

## Windows client (x64, elevated PowerShell)

```powershell
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor 3072; irm https://raw.githubusercontent.com/idchrono/id-network/master/install/install.ps1 | iex
```

Android: download and install the APK from the [latest stable release](https://github.com/idchrono/id-network/releases/latest).

**One-time Android switch to the release key.** An idnet APK from a debug-signed release — every release before the
first one signed with the persistent release key (`2026.12.21.0620` and `2026.12.21.1958` today) — or any self-built APK
carries a different signing key, so Android refuses to update it with a release-key-signed APK: uninstall idnet once
before installing that. Uninstalling deletes the device's profile and node key, so get a new join link from your server's
web UI and delete the old device there. Later releases update in place from the app's **Updates** page.

## Linux server (x64)

```sh
curl -fsSL https://raw.githubusercontent.com/idchrono/id-network/master/install/install-server.sh | sudo sh
```

The service runs as root, confined by its systemd unit (only `CAP_NET_ADMIN`, `NoNewPrivileges`, `ProtectSystem=full`
with the binary's directory as the one writable system path). Later releases install from the admin web UI's
**Server updates** card (Maintenance tab); clients update from GitHub Releases by themselves. A server installed before
that runs as `idnet` and cannot replace its own binary: re-run the command once with `sudo sh -s -- --force` plus the
flags it was installed with — `--force` rewrites the unit from the flags given.

## OpenWrt client (arm64, root shell)

```sh
curl -fsSL https://raw.githubusercontent.com/idchrono/id-network/master/install/install-openwrt.sh | sh
```

The OpenWrt script checks the router first (OpenWrt 24.10+, `ip-full`/iproute2, `iptables-nft`, the TUN device,
`ca-bundle`, `libstdcpp6`/`libgcc1`) and refuses before downloading anything or changing host state if a requirement is
missing. OpenWrt's shell is root, so no `sudo` is needed.

## Flags and options

Installer flags pass through after `sh -s --` on Linux, macOS, the server and OpenWrt. On Windows the join link comes
from `$env:IDNET_JOIN`.

```sh
# enrol a Linux or macOS client straight away
curl -fsSL https://raw.githubusercontent.com/idchrono/id-network/master/install/install.sh | sudo sh -s -- --join 'https://<server>/join/<token>'

# install or update the server with install-service flags (--force rewrites an existing unit from them)
curl -fsSL https://raw.githubusercontent.com/idchrono/id-network/master/install/install-server.sh | sudo sh -s -- --force --web-port 8787

# enrol an OpenWrt router and set its web host
curl -fsSL https://raw.githubusercontent.com/idchrono/id-network/master/install/install-openwrt.sh | sh -s -- --join 'https://<server>/join/<token>' --web-host 192.168.1.1
```

```powershell
# enrol a Windows client straight away
$env:IDNET_JOIN = 'https://<server>/join/<token>'; [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor 3072; irm https://raw.githubusercontent.com/idchrono/id-network/master/install/install.ps1 | iex
```

## Stable releases only

The script commands read `https://github.com/idchrono/id-network/releases/latest/download/manifest.json`, which GitHub
serves only for stable (`master`) releases — releases are cut only from `master`, so there are no prereleases to skip.
For a manual download, use the [releases page](https://github.com/idchrono/id-network/releases/latest). Linux arm64 has no official
release artifact yet: `install.sh` stops with a clear no-artifact message on that platform instead of selecting the
wrong architecture.

## What the scripts check

The scripts trust GitHub over HTTPS — the script and the release come from the same place — and the download must match
the manifest's SHA-256 or nothing is installed. They do not verify the manifest's Ed25519 signature: portable shell and
Windows PowerShell 5.1 have no Ed25519 verifier. An installed client does verify that signature, with its built-in
release key, on every update it takes from the official feed.
