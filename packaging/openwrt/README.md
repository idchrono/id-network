# OpenWrt packaging (spec #380)

Manual `opkg install ./file.ipk` artifacts — **no opkg feed hosting**. The OpenWrt client rides the
SAME release pipeline as every other client (`scripts/build.sh` musl RID → the GitHub Release's
signed manifest → the one update feed); these ipk recipes are a convenience for operators who prefer
`opkg` over the `install-openwrt.sh` bootstrap. Nothing here hardcodes a downloads root.

## Layout

- `idnet-client-openwrt/Makefile` — the client ipk (the self-contained musl binary + the procd init
  is written by `install-service` at runtime, not packaged). Depends on
  `kmod-tun, ip-full, iptables-nft, kmod-nft-nat, ca-bundle` (the exact kmod closure is resolved by
  opkg per target) plus `libstdcpp6, libgcc1` — the .NET musl apphost's C++ runtime, without which the
  single-file executable cannot start.
- `luci-app-idnet/` — the hybrid LuCI app ipk (separate; depends on `luci-base` + the client):
  native overview (live state + Connect/Disconnect) and service (UCI `enabled`/`web_host`) pages;
  rules, logs and diagnostics embed the existing SPA in an iframe (one UI logic, no second rules UI).

## Building an ipk (OpenWrt SDK)

1. Build the musl binary for the target with the repo's release build:
   `scripts/build.sh --release --no-macos --no-windows --no-android` (produces
   `artifacts/idnet-client-openwrt-arm64` — aarch64 only).
2. Drop the matching binary into the package's `src/` (see the Makefile's `Build/Prepare`) and set
   `PKGARCH` to the target's package arch (an aarch64 one, e.g. `aarch64_generic`).
3. From the OpenWrt SDK/buildroot: `make package/idnet-client-openwrt/compile` (and
   `make package/luci-app-idnet/compile`). The resulting `bin/packages/.../*.ipk` is the artifact.

## Installing (manual, no feed)

```sh
scp idnet-client-openwrt_*.ipk root@router:/tmp/
ssh root@router opkg install /tmp/idnet-client-openwrt_*.ipk
# then enrol + start the service (writes /etc/init.d/idnet + /etc/config/idnet):
ssh root@router idnet-client-openwrt install-service --join 'https://<server>/join/<token>' --web-host 192.168.1.1
```

Or skip opkg entirely and use the static GitHub Release bootstrap from `INSTALL.md` (the supported one-command path):

```sh
curl -fsSL https://raw.githubusercontent.com/idchrono/id-network/master/install/install-openwrt.sh | sh
```

The server no longer hosts a `/downloads/` bootstrap (spec #461): GitHub Releases is the only source.

## LuCI token access

The client's web token lives in `<config dir>/web-token` (0600, root-only) — UCI owns ONLY the
service lifecycle (`enabled`, `web_host`, `join`), never the token or the profile/rules stores. The
LuCI view reads the token through a **root-only rpcd ACL** (`/usr/libexec/rpcd/idnet`), so it is
never exposed to a non-root LuCI session. The per-request Bearer check on `/api/*` is unchanged; the
client's CORS allowlist admits only the router's own LuCI origin (derived from `web_host`).
