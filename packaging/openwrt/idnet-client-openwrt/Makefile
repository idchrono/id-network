# idnet-client-openwrt ipk recipe (spec #380) — a MANUAL opkg install artifact, no feed hosting.
# Build the musl binary with the repo's scripts/build.sh --release, drop the matching arch binary
# into src/ (Build/Prepare below), set PKGARCH to the target's package arch, then from the OpenWrt
# SDK: make package/idnet-client-openwrt/compile. See ../README.md.
include $(TOPDIR)/rules.mk

PKG_NAME:=idnet-client-openwrt
PKG_VERSION:=2026.12.21
PKG_RELEASE:=1

# The self-contained musl binary is built by the repo (scripts/build.sh), not compiled here.
PKG_BUILD_DIR:=$(BUILD_DIR)/$(PKG_NAME)

include $(INCLUDE_DIR)/package.mk

define Package/idnet-client-openwrt
  SECTION:=net
  CATEGORY:=Network
  TITLE:=idnet mesh client — OpenWrt full-tunnel LAN gateway
  # The kernel/tool closure the gateway needs; opkg resolves the exact kmod set per target.
  # libstdcpp6 + libgcc1 are the .NET musl apphost's C++ runtime (the single-file exe links them).
  DEPENDS:=+kmod-tun +ip-full +iptables-nft +kmod-nft-nat +ca-bundle +libstdcpp6 +libgcc1
  # Set to the target's package arch (aarch64_generic, x86_64, …) — the binary is musl, self-contained.
  PKGARCH:=aarch64_generic
endef

define Package/idnet-client-openwrt/description
  The idnet mesh client for OpenWrt 24.10+ on powerful aarch64/x86_64 hardware. The router joins the
  mesh as an ordinary member and full-tunnels its home LAN: forwarded LAN traffic is SNATed to the
  router's overlay IP and egresses through the selected mesh exit, with a FORWARD leak guard (v4+v6)
  while a connect desire stands. procd service + UCI lifecycle config; administer via LuCI or the CLI.
endef

define Build/Prepare
	mkdir -p $(PKG_BUILD_DIR)
	# Drop the matching arch binary here before compiling (idnet-client-openwrt-arm64 / -x64):
	$(CP) ./src/idnet-client-openwrt $(PKG_BUILD_DIR)/idnet-client-openwrt
endef

define Build/Compile
	# Nothing to compile — the binary is pre-built (self-contained single file).
endef

define Package/idnet-client-openwrt/install
	$(INSTALL_DIR) $(1)/usr/bin
	$(INSTALL_BIN) $(PKG_BUILD_DIR)/idnet-client-openwrt $(1)/usr/bin/idnet-client-openwrt
endef

$(eval $(call BuildPackage,idnet-client-openwrt))
