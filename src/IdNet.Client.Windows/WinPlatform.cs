using System.Net;
using System.Runtime.InteropServices;
using IdNet.Client.Platform;
using IdNet.Core.Net;
using IdNet.Core.Tun;

namespace IdNet.Client.Windows;

/// <summary>The Windows OS layer of <see cref="IdNet.Client.App.ClientHost"/>. Win32 has no <c>/dev/net/tun</c>, no
/// <c>fwmark</c> and no iptables, so each piece has its own shape:
/// <list type="bullet">
/// <item>TUN — a Wintun adapter (<see cref="WinTun"/>): the pre-signed driver from the WireGuard project installs
///   itself through wintun.dll on first use (no kernel development); an existing "idnet" adapter is reused, so a
///   crash leaves nothing to clean up beyond its routes.</item>
/// <item>Routing — IP Helper API P/Invoke via <see cref="WinNetConfig"/>; full tunnel is the classic
///   <c>0.0.0.0/1 + 128.0.0.0/1</c> split on the Wintun LUID (all of IPv4 without touching the real default route —
///   it wins by prefix length, so no interface-metric manipulation) plus a /32 host escape for the server out the
///   physical gateway and LAN-bypass routes from <c>routing.json</c>. Windows has no SO_MARK/fwmark exemption, which
///   is exactly why the escape route exists — hence this platform insists on the resolved server IP.</item>
/// <item>DNS — none: parity with Linux/Mac after the DNS-forwarding removal (the shared Engine's zone-only resolver
///   answers *.idnet; system/adapter DNS stays untouched).</item>
/// <item>Exit node — refused by name: it is an iptables MASQUERADE feature with no Win32 equivalent, so the shared
///   web UI can say so instead of silently doing nothing.</item>
/// </list>
/// Everything here needs elevation (creating/opening a Wintun adapter, editing routes): run from an administrator
/// terminal or install as a service (<c>scripts/install-service-windows.ps1</c>, LocalSystem is elevated).</summary>
public sealed class WinPlatform : IClientPlatform
{
    /// <summary>The adapter this process opened/created — routing installs on its LUID, which only the open handle
    /// can authoritatively provide (wireguard-go's approach; .NET 10's managed NetworkInterface exposes no numeric
    /// ifindex to look one up by name).</summary>
    private WinTun? _tun;

    public string Name => "Windows";

    public ITun CreateTun()
    {
        // Fail with an actionable message BEFORE the P/Invoke layer does: elevation is a hard requirement for both
        // creating and opening Wintun adapters, and AV/EDR driver-blocks surface as the same access-denied.
        if (!IsElevated())
            throw new Exception("creating/opening the 'idnet' Wintun adapter needs elevation — run idnet-client-win from an administrator terminal (or install it as a service: scripts/install-service-windows.ps1)");

        var tun = new WinTun(); // reuse-first; creates + installs wintun.sys on first use
        _tun = tun;
        return tun;
    }

    public void ConfigureInterface(string iface, IPAddress ip, string subnet) =>
        WinNetConfig.ConfigureInterface(RequireLuid(iface), ip, subnet);

    public void SetupFullTunnel(TunnelRouting r)
    {
        // Without the server address there is no loop-avoidance escape route (no SO_MARK/fwmark on Windows) — refuse
        // rather than install a tunnel that cuts off the server it depends on. The engine then keeps mesh-only.
        if (r.ServerIp is null) throw new Exception("full tunnel on Windows needs the resolved server IP (for the loop-avoidance escape route)");
        WinNetConfig.SetupFullTunnel(RequireLuid(r.Interface), r.ServerIp, r.LocalSubnets);
    }

    public void TeardownFullTunnel(TunnelRouting r) => WinNetConfig.TeardownFullTunnel(r.ServerIp, r.LocalSubnets); // stateless: matches routes by destination, no LUID needed

    public string? ExitNodeUnsupported =>
        "it needs iptables MASQUERADE for the overlay range, which Windows has no equivalent of — run the exit node on a Linux server or a Linux member";

    public void SetupExitNodeNat() => throw new PlatformNotSupportedException(ExitNodeUnsupported);

    /// <summary>Refused by name (v1 is Linux-only): the redirection needs a WFP callout, which has no equivalent of the
    /// iptables chain this feature installs. Per-domain exit routing therefore observes nothing on Windows — only the
    /// persisted default applies; settings and the Core hook are shared so v2 lands as platform code alone.</summary>
    public void SetupDnsRedirect(int localPort, bool escapeNonLocal = false) => throw new PlatformNotSupportedException("system DNS redirection needs a WFP callout, which is not implemented in v1 (Linux-only for now) — per-domain exit routing observes nothing on Windows");

    public void TeardownDnsRedirect() { } // never installed here — best-effort by contract

    /// <summary>Refused by name (v2): per-destination local-exit routing needs dynamic host-route management on the Wintun LUID — same shape as the full tunnel, not implemented yet.</summary>
    public string? LocalExitUnsupported => "per-destination local-exit routing is not implemented in v1 (Linux/macOS only for now)";

    public void SetupLocalExitBase(TunnelRouting r) => throw new PlatformNotSupportedException(LocalExitUnsupported);
    public void InstallGlobalTunnelDefault() => throw new PlatformNotSupportedException(LocalExitUnsupported);
    public void RemoveGlobalTunnelDefault() { } // never installed here — best-effort by contract
    public void AddDirectRoute(IPAddress ip) => throw new PlatformNotSupportedException(LocalExitUnsupported);
    public void AddTunnelRoute(IPAddress ip) => throw new PlatformNotSupportedException(LocalExitUnsupported);
    public void RemoveDirectRoute(IPAddress ip) { }
    public void RemoveTunnelRoute(IPAddress ip) { }

    public void CleanupRouting() => WinNetConfig.CleanupRouting(); // best effort: flushes the /1 halves a killed process left behind (matched by destination — always ours); no local-exit state file exists on this platform

    /// <summary>The LUID of our own adapter, or an actionable error when this platform instance never created one
    /// (the engine always CreateTun()s first; anything else is a wiring bug worth failing loudly on).</summary>
    private NetLuid RequireLuid(string iface) =>
        _tun is { Name: var n } && n == iface ? _tun.Luid : throw new Exception($"cannot route '{iface}': this process did not create it (restart idnet-client-win)");

    // ---- elevation check ---------------------------------------------------------------------------

    /// <summary>True when the current token carries the elevated flag. A failure to even query the token is treated
    /// as "not elevated" — the real Wintun call would fail with its own message anyway.</summary>
    internal static bool IsElevated()
    {
        const uint TokenQuery = 0x0008;   // TOKEN_QUERY (winnt.h)
        const int TokenElevationClass = 12; // TokenElevation (winternl.h)

        if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out var token)) return false;
        try
        {
            var elevation = new TokenElevation();
            return GetTokenInformation(token, TokenElevationClass, ref elevation, (uint)Marshal.SizeOf(elevation), out _) && elevation.TokenIsElevated != 0;
        }
        finally { CloseHandle(token); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct TokenElevation { public uint TokenIsElevated; } // TOKEN_ELEVATION (winternl.h) — one DWORD, no padding concerns

    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, ref TokenElevation tokenInformation, uint bufferLength, out uint returnLength);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}
