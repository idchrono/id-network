using System.Net;
using System.Runtime.InteropServices;
using IdNet.Client;
using IdNet.Client.Platform;
using IdNet.Client.Tunnel;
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
///   physical gateway and LAN-bypass routes from <c>routing.json</>. Windows has no SO_MARK/fwmark exemption, which
///   is exactly why the escape route exists — hence this platform insists on the resolved server IP.</item>
/// <item>Local exit node (plan desktop-platform-parity) — per-destination /32 forward entries: direct out the physical
///   LUID (next hop = its gateway), into-tunnel on the Wintun LUID (no next hop). The global default-via-tunnel piece is
///   installable/removable at runtime, so TUN-default ↔ LOCAL-default flips work without reconnect — same shape as Linux'
///   ip-rules and macOS' host routes.</item>
/// <item>DNS redirection (per-domain exit routing) — an ADAPTER DNS override (<see cref="WinDnsOverride"/>): the
///   default-route-owning interface's server list is pointed at this host's local resolver while rules are active, with
///   exact snapshot/restore + crash recovery via a state file. No kernel-mode code (iphlpapi only); no netsh.</item>
/// <item>Exit node — refused by name: NATting the overlay range needs a WFP callout driver (kernel-mode + signing),
///   deferred to v2, so the shared web UI can say so instead of silently doing nothing.</item>
/// </list>
/// Everything here needs elevation (creating/opening a Wintun adapter, editing routes): run from an administrator
/// terminal or install as a service (<c>scripts/install-service-windows.ps1</c>, LocalSystem is elevated).</summary>
public sealed class WinPlatform : IClientPlatform
{
    /// <summary>The adapter this process opened/created — routing installs on its LUID, which only the open handle
    /// can authoritatively provide (wireguard-go's approach; .NET 10's managed NetworkInterface exposes no numeric
    /// ifindex to look one up by name).</summary>
    private WinTun? _tun;

    // Per-destination local-exit routing + live mode switches (plan desktop-platform-parity): the session context a switch needs, captured while it is still resolvable.
    private IPAddress? _serverIp;      // whose escape route goes with the global tunnel default (live mode switches)
    private IReadOnlyList<string>? _localSubnets; // LAN bypass CIDRs — a live switch to full tunnel must install them with the /1s
    private WinNetConfig.Egress? _physEgress;     // physical egress LUID + gateway for direct routes — captured at setup (see each capture site)

    public string Name => "Windows";

    public ITun CreateTun()
    {
        // Fail with an actionable message BEFORE the P/Invoke layer does: elevation is a hard requirement for both
        // creating and opening Wintun adapters, and AV/EDR driver-blocks surface as the same access-denied.
        if (!IsElevated())
        {
            throw new Exception("creating/opening the 'idnet' Wintun adapter needs elevation — run idnet-client-win from an administrator terminal (or install it as a service: scripts/install-service-windows.ps1)");
        }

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
        if (r.ServerIp is null)
        {
            throw new Exception("full tunnel on Windows needs the resolved server IP (for the loop-avoidance escape route)");
        }

        _serverIp = r.ServerIp; _localSubnets = r.LocalSubnets;
        WinNetConfig.SetupFullTunnel(RequireLuid(r.Interface), r.ServerIp, r.LocalSubnets); // teardown-first: clears stale state from a crashed run before resolving the egress

        // Capture the physical egress AFTER install: our /32 escape row now beats the /1 halves in any lookup for the
        // server — so this IS the real egress even if a crashed run left stale routes behind (just cleared). Direct
        // routes need its LUID + gateway; null only if the table changed under us mid-call, and AddDirectRoute then
        // throws with an actionable message that LocalExitRouter retries on its next change.
        _physEgress = WinNetConfig.GetEgress(r.ServerIp);
    }

    public void TeardownFullTunnel(TunnelRouting r) => WinNetConfig.TeardownFullTunnel(r.ServerIp, r.LocalSubnets); // stateless: matches routes by destination, no LUID needed

    /// <summary>Refused by name (deferred to v2): NATting the overlay range for other members' traffic needs a WFP
    /// callout driver — kernel-mode code plus signing. The refusal reason says so instead of pretending.</summary>
    public string? ExitNodeUnsupported =>
        "the exit-node role is deferred to v2 on Windows (NATting the overlay range needs a WFP callout driver) — run the exit node on a Linux or macOS member for now";

    public void SetupExitNodeNat() => throw new PlatformNotSupportedException(ExitNodeUnsupported);

    /// <summary>The adapter-DNS override form of the redirection (<see cref="WinDnsOverride"/>): while rules are active,
    /// the default-route-owning interface's DNS server list points at this host's local resolver. There is no mDNSResponder
    /// indirection on Windows to escape — apps ask our port directly and our forwards go straight out (escapeNonLocal is a
    /// deliberate no-op here). Throws on failure — the engine logs and continues without observation.</summary>
    public void SetupDnsRedirect(int localPort, bool escapeNonLocal = false) => WinDnsOverride.Install(localPort, DnsStatePath);

    public void TeardownDnsRedirect() => WinDnsOverride.Remove(DnsStatePath); // best-effort by contract — never throws (no state file → nothing to do)

    /// <summary>Per-destination local-exit routing (plan desktop-platform-parity): per-/32 forward entries on the Wintun
    /// vs physical LUIDs, live-switchable global default-via-tunnel.</summary>
    public string? LocalExitUnsupported => null;

    /// <summary>The LOCAL-default session base: no kernel work — without the /1 split everything already exits directly.
    /// It converges over a crashed run (clearing stale /1s + escape) and remembers what a later live switch to full tunnel
    /// will need.</summary>
    public void SetupLocalExitBase(TunnelRouting r)
    {
        _serverIp = r.ServerIp; _localSubnets = r.LocalSubnets;
        WinNetConfig.TeardownFullTunnel(r.ServerIp, r.LocalSubnets); // converge over a crashed run — the base must be truly "everything direct" (same teardown-first as Linux' SetupLocalExitBase)

        // Best-effort capture of the physical egress for LATER direct routes. Pre-/1 here: nothing has split the default
        // yet, so the lookup answers with the real path. A pure-local session never uses it — unlike SetupFullTunnel, whose
        // absence would black-hole the control link, this must not throw (mirrors macOS' lenient base).
        if (r.ServerIp is { } server)
        {
            _physEgress = WinNetConfig.GetEgress(server);
        }
    }

    public void InstallGlobalTunnelDefault()
    {
        if (_serverIp is null || _tun is null)
        {
            throw new Exception("installing the global tunnel default needs an active session first (the server IP and adapter are captured at setup)"); // live switch only — see IClientPlatform docs
        }

        _physEgress = WinNetConfig.InstallGlobalTunnelDefault(_tun.Luid, _serverIp, _localSubnets); // resolves the egress itself BEFORE its own /1 install; LAN bypass routes come with it (see method docs)
    }

    public void RemoveGlobalTunnelDefault() => WinNetConfig.RemoveGlobalTunnelDefault(_serverIp, _localSubnets); // best effort by contract; null server = never connected → quiet no-ops

    public void AddDirectRoute(IPAddress ip)
    {
        if (_physEgress is not { } egress)
        {
            throw new Exception("a direct route needs an active session first (the physical egress is captured at setup)"); // mirrors macOS' refusal — LocalExitRouter retries on its next change
        }

        WinNetConfig.AddHostRoute(egress.IfLuid, ip, egress.NextHop); // /32 beats the /1 halves by prefix length; 0.0.0.0 gateway = directly connected (same as the server escape)
    }

    public void AddTunnelRoute(IPAddress ip)
    {
        if (_tun is null)
        {
            throw new Exception("a tunnel route needs an active session first (the Wintun adapter LUID comes from the open handle)"); // mirrors macOS' refusal — LocalExitRouter retries on its next change
        }

        WinNetConfig.AddHostRoute(_tun.Luid, ip, IPAddress.Any); // no gateway: the driver takes whole packets (same as the /1 halves)
    }

    // Plan exit-node-lan-access v1 scope: advertised-LAN subnet routing ships for Linux desktop only. The router catches this once and degrades to per-IP rules (a Wintun prefix-route port is the natural follow-up).
    public void AddTunnelSubnet(string cidr) => throw new PlatformNotSupportedException("advertised-LAN subnet routing is not supported on Windows in v1");

    public void RemoveDirectRoute(IPAddress ip) => WinNetConfig.RemoveHostRoute(ip); // best effort by contract — destination-matched delete needs no stored state; works in crash recovery too
    public void RemoveTunnelRoute(IPAddress ip) => WinNetConfig.RemoveHostRoute(ip);
    public void RemoveTunnelSubnet(string cidr) { } // nothing was ever installed on this platform — best-effort by contract

    /// <summary>Crash recovery for the <c>cleanup-routing</c> command: restore any adapter-DNS override a killed process left
    /// behind (state file), flush the full-tunnel /1 halves, and remove per-destination local-exit routes from their state file.</summary>
    public void CleanupRouting() { WinDnsOverride.Remove(DnsStatePath); WinNetConfig.CleanupRouting(); LocalExitRouter.CleanupLeftovers(this); DohProviderRoutes.CleanupLeftovers(this); } // + DoH provider host routes (plan client-dns-modes)

    /// <summary>The DNS-override snapshot's home — next to routing.json, one shared file (only one session runs at a time).</summary>
    private static string DnsStatePath => ConfigPaths.File("dns-override.json");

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

        if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out var token))
        {
            return false;
        }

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
