using System.Net;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;

namespace IdNet.Client;

/// <summary>Everything a tunnel session needs to know about the routing it must install: the TUN interface, the
/// resolved server address (carved back out of a full tunnel so idnet's own traffic never loops) and the overlay
/// address the mesh handed out, plus the LAN CIDRs that must stay on the physical interface.</summary>
/// <remarks><paramref name="ServerIp"/> and <paramref name="OverlayIp"/> are null only on the teardown path taken
/// before a session ever registered — a platform that needs them must degrade to a best-effort flush.</remarks>
public sealed record TunnelRouting(
    string Interface, IPAddress? ServerIp, IPAddress? OverlayIp, IReadOnlyList<string>? LocalSubnets);

/// <summary>The OS layer of the client: creating the TUN device, addressing it, full-tunnel routing, system-DNS
/// redirection, exit-node NAT and extended mode. <see cref="Engine"/> is written entirely against this interface,
/// so a platform port is one implementation plus a <c>Program.cs</c> — see <c>LinuxPlatform</c> (idnet-client-linux)
/// and <c>MacPlatform</c> (idnet-client-mac). Features a platform does not have are refused by NAME (an
/// <c>…Unsupported</c> reason string) rather than silently no-oped, so the shared web UI can explain itself.</summary>
public interface IClientPlatform
{
    /// <summary>Human-readable platform name for log lines and error messages ("Linux", "macOS").</summary>
    string Name { get; }

    /// <summary>Create the OS TUN device. Throws with an actionable message (missing privileges, no driver).</summary>
    ITun CreateTun();

    /// <summary>Address the TUN and route the overlay subnet through it.</summary>
    void ConfigureInterface(string iface, IPAddress ip, string subnet);

    /// <summary>Route ALL non-idnet traffic through the mesh's exit gateway. Throws on failure — the engine then
    /// tears the routing down again and keeps the tunnel up in split mode.</summary>
    void SetupFullTunnel(TunnelRouting routing);

    /// <summary>Undo <see cref="SetupFullTunnel"/> (best effort, never throws).</summary>
    void TeardownFullTunnel(TunnelRouting routing);

    /// <summary>Why this platform cannot run as a mesh exit node, or null when it can.</summary>
    string? ExitNodeUnsupported { get; }

    /// <summary>Enable forwarding + NAT for the overlay space (only called when <see cref="ExitNodeUnsupported"/> is null).</summary>
    void SetupExitNodeNat();

    /// <summary>Why this platform has no extended mode (per-app / per-domain routing), or null when it has one.</summary>
    string? ExtendedModeUnsupported { get; }

    /// <summary>Create the per-session extended-mode runtime (only called when <see cref="ExtendedModeUnsupported"/>
    /// is null).</summary>
    IExtendedModeRuntime CreateExtendedMode(Action<string> log);

    /// <summary>Point the host's own DNS at the local mesh resolver on <paramref name="localPort"/>. Returns a
    /// one-line description of what was installed (logged verbatim — platforms redirect different amounts of
    /// traffic); throws on failure, which the engine logs without taking the tunnel down.</summary>
    string InstallDnsRedirect(int localPort);

    /// <summary>Undo <see cref="InstallDnsRedirect"/> (best effort, never throws; idempotent).</summary>
    void RemoveDnsRedirect();

    /// <summary>Crash recovery for the <c>cleanup-routing</c> command: remove whatever routing/DNS state a killed
    /// process may have left behind.</summary>
    void CleanupRouting();
}

/// <summary>The per-session extended-mode runtime (per-app and per-domain mesh routing). One instance per tunnel
/// session; <see cref="IDisposable.Dispose"/> stops every service it started.</summary>
public interface IExtendedModeRuntime : IDisposable
{
    /// <summary>Install the policy routing extended mode needs. Throws — the engine tears it down again and keeps
    /// the tunnel up without extended routing.</summary>
    void SetupRouting(string iface, IReadOnlyList<string>? localSubnets);

    /// <summary>Remove that routing (best effort, never throws).</summary>
    void TeardownRouting(IReadOnlyList<string>? localSubnets);

    /// <summary>Start the runtime services once the routing is in place — best effort, never throws:
    /// a failure here must not take the tunnel down. <paramref name="meshDns"/> is the server's DNS policy
    /// endpoint (null when it has not arrived yet; <see cref="OnDnsPolicy"/> delivers a later one).</summary>
    void Start(DnsEndpoint? meshDns);

    /// <summary>The server's DNS policy arrived or changed mid-session (best effort, never throws).</summary>
    void OnDnsPolicy(DnsEndpoint? meshDns);

    /// <summary>The live per-domain DNS cache: resolved include-domain IPs with their TTLs (empty when no
    /// interceptor is running).</summary>
    IReadOnlyDictionary<string, DnsCacheEntry> DnsCache { get; }
}

/// <summary>One resolved include-domain IP with the TTL deadline it was cached under (the /api/dns-cache surface).</summary>
public sealed record DnsCacheEntry(string Ip, string Domain, DateTime ExpiresUtc);

/// <summary>The platform used when a <see cref="DesktopApp"/> is built without one — tests and any host that only
/// drives the profile/web surface. Every kernel-touching member refuses by name instead of no-oping, so a binary
/// that forgot to pass its real platform fails loudly on the first connect rather than pretending to work.</summary>
public sealed class NoClientPlatform : IClientPlatform
{
    public static readonly NoClientPlatform Instance = new();
    private NoClientPlatform() { }

    private const string Reason = "no platform layer is wired into this process";

    public string Name => "none";
    public ITun CreateTun() => throw new PlatformNotSupportedException(Reason);
    public void ConfigureInterface(string iface, IPAddress ip, string subnet) => throw new PlatformNotSupportedException(Reason);
    public void SetupFullTunnel(TunnelRouting routing) => throw new PlatformNotSupportedException(Reason);
    public void TeardownFullTunnel(TunnelRouting routing) { }
    public string? ExitNodeUnsupported => Reason;
    public void SetupExitNodeNat() => throw new PlatformNotSupportedException(Reason);
    public string? ExtendedModeUnsupported => Reason;
    public IExtendedModeRuntime CreateExtendedMode(Action<string> log) => throw new PlatformNotSupportedException(Reason);
    public string InstallDnsRedirect(int localPort) => throw new PlatformNotSupportedException(Reason);
    public void RemoveDnsRedirect() { }
    public void CleanupRouting() { }
}
