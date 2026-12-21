# luci-app-idnet ipk recipe (spec #380) — the hybrid LuCI app, a MANUAL opkg install artifact.
# Native overview (live state + Connect/Disconnect) and service (UCI lifecycle) pages; rules, logs and
# diagnostics embed the existing client SPA in an iframe (one UI logic, no second rules UI).
include $(TOPDIR)/rules.mk

LUCI_TITLE:=LuCI support for the idnet mesh client (OpenWrt)
LUCI_DEPENDS:=+luci-base +idnet-client-openwrt
LUCI_PKGARCH:=all

PKG_NAME:=luci-app-idnet
PKG_VERSION:=2026.12.21
PKG_RELEASE:=1

include $(TOPDIR)/feeds/luci/luci.mk

# call BuildPackage - OpenWrt buildroot signature
$(eval $(call BuildPackage,luci-app-idnet))
