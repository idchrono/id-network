using System.Net;
using IdNet.Core.Net;

namespace IdNet.Client.Linux;

/// <summary>The kernel routing steps <see cref="LinuxPlatform"/>'s session members take (plan linux-per-app-split-tunnel step 6).
/// A seam so the per-session app-mode decision — which step runs for a given allowlist, in which order — is unit-tested on any
/// OS with a recording fake; production is <see cref="NetConfigRoutingOps"/>, a one-line forward per step.</summary>
internal interface ILinuxRoutingOps
{
    // ---- today's steps (every-app routing) ----
    void SetupFullTunnel(string iface, IReadOnlyList<string>? localSubnets);
    void TeardownFullTunnel(IReadOnlyList<string>? localSubnets);
    void SetupLocalExitBase(string iface);
    void InstallGlobalTunnelDefault(IReadOnlyList<string>? localSubnets);
    void RemoveGlobalTunnelDefault(IReadOnlyList<string>? localSubnets);
    void AddTunnelRoute(IPAddress ip);

    // ---- app mode (a non-empty allowlist) ----
    void SetupAppMode(string iface, IPAddress overlayIp);
    void TeardownAppMode();

    /// <summary>The app-mode global default: LAN bypass rules (all apps, as today) + rule <see cref="Rt.PrioAppTunnel"/> — never the prio-100 catch-all.</summary>
    void InstallAppTunnelDefault(IReadOnlyList<string>? localSubnets);

    /// <summary>Reverse of <see cref="InstallAppTunnelDefault"/> (best effort, never throws).</summary>
    void RemoveAppTunnelDefault(IReadOnlyList<string>? localSubnets);

    void AddAppTunnelRoute(IPAddress ip);
}

/// <summary>Production <see cref="ILinuxRoutingOps"/>: forwards to <see cref="NetConfig"/> exactly as <see cref="LinuxPlatform"/> did before the seam.</summary>
internal sealed class NetConfigRoutingOps : ILinuxRoutingOps
{
    public static readonly NetConfigRoutingOps Instance = new();
    private NetConfigRoutingOps() { }

    public void SetupFullTunnel(string iface, IReadOnlyList<string>? localSubnets) => NetConfig.SetupFullTunnel(iface, localSubnets: localSubnets);
    public void TeardownFullTunnel(IReadOnlyList<string>? localSubnets) => NetConfig.TeardownFullTunnel(localSubnets: localSubnets);
    public void SetupLocalExitBase(string iface) => NetConfig.SetupLocalExitBase(iface);
    public void InstallGlobalTunnelDefault(IReadOnlyList<string>? localSubnets) => NetConfig.InstallGlobalTunnelDefault(localSubnets);
    public void RemoveGlobalTunnelDefault(IReadOnlyList<string>? localSubnets) => NetConfig.RemoveGlobalTunnelDefault(localSubnets);
    public void AddTunnelRoute(IPAddress ip) => NetConfig.AddTunnelRoute(ip);

    public void SetupAppMode(string iface, IPAddress overlayIp) => NetConfig.SetupAppMode(iface, overlayIp);
    public void TeardownAppMode() => NetConfig.TeardownAppMode();

    public void InstallAppTunnelDefault(IReadOnlyList<string>? localSubnets)
    {
        foreach (var cidr in Cidrs(localSubnets))
        {
            try { NetConfig.RunIpc($"rule add to {cidr} priority {Rt.PrioMarked - 1} lookup main"); } // the same LAN bypass slot NetConfig.InstallGlobalTunnelDefault uses — LAN stays physical for every app
            catch (Exception ex) { System.Diagnostics.Trace.TraceWarning($"local subnet bypass failed for {cidr}: {ex.Message}"); } // one bad CIDR must not block the session — same tolerance as SetupFullTunnel
        }

        NetConfig.InstallAppTunnelDefault();
    }

    public void RemoveAppTunnelDefault(IReadOnlyList<string>? localSubnets)
    {
        NetConfig.RemoveAppTunnelDefault();
        foreach (var cidr in Cidrs(localSubnets))
        {
            NetConfig.RunIpcQuiet($"rule del to {cidr} priority {Rt.PrioMarked - 1}");
        }
    }

    public void AddAppTunnelRoute(IPAddress ip) => NetConfig.AddAppTunnelRoute(ip);

    private static IEnumerable<string> Cidrs(IReadOnlyList<string>? localSubnets) =>
        (localSubnets ?? []).Select(c => c.Trim()).Where(c => c.Length > 0);
}
