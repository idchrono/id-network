using System.Net;
using IdNet.Core.Tun;

namespace IdNet.Client.Platform;

/// <summary>Everything a tunnel session needs to know about the routing it must install: the TUN interface, the
/// resolved server address (carved back out of a full tunnel so idnet's own traffic never loops) and the overlay
/// address the mesh handed out, plus the LAN CIDRs that must stay on the physical interface.</summary>
/// <remarks><paramref name="ServerIp"/> and <paramref name="OverlayIp"/> are null only on the teardown path taken
/// before a session ever registered — a platform that needs them must degrade to a best-effort flush.</remarks>
public sealed record TunnelRouting(
    string Interface, IPAddress? ServerIp, IPAddress? OverlayIp, IReadOnlyList<string>? LocalSubnets);

/// <summary>The OS layer of the client: creating the TUN device, addressing it, full-tunnel routing (every desktop
/// connection routes all traffic through the mesh's exit node) and exit-node NAT. <see cref="Engine"/> is written
/// entirely against this interface, so a platform port is one implementation plus a <c>Program.cs</c> — see
/// <c>LinuxPlatform</c> (idnet-client-linux) and <c>MacPlatform</c> (idnet-client-mac). Features a platform does not
/// have are refused by NAME (an <c>…Unsupported</c> reason string) rather than silently no-oped, so the shared web UI
/// can explain itself.</summary>
public interface IClientPlatform
{
    /// <summary>Human-readable platform name for log lines and error messages ("Linux", "macOS").</summary>
    string Name { get; }

    /// <summary>Create the OS TUN device. Throws with an actionable message (missing privileges, no driver).</summary>
    ITun CreateTun();

    /// <summary>Address the TUN and route the overlay subnet through it.</summary>
    void ConfigureInterface(string iface, IPAddress ip, string subnet);

    /// <summary>Route ALL non-idnet traffic through the mesh's exit gateway. Throws on failure — the engine then
    /// tears the routing down again and keeps the tunnel up (mesh-only) rather than failing the connect.</summary>
    void SetupFullTunnel(TunnelRouting routing);

    /// <summary>Undo <see cref="SetupFullTunnel"/> (best effort, never throws).</summary>
    void TeardownFullTunnel(TunnelRouting routing);

    /// <summary>Why this platform cannot run as a mesh exit node, or null when it can.</summary>
    string? ExitNodeUnsupported { get; }

    /// <summary>Enable forwarding + NAT for the overlay space (only called when <see cref="ExitNodeUnsupported"/> is null).</summary>
    void SetupExitNodeNat();

    /// <summary>Redirect this host's own DNS traffic (udp/tcp 53) to a local resolver port, so per-domain exit routing can
    /// observe what the machine resolves (plan exit-node-domain-rules). Called only while rules are active and a live
    /// forwarding resolver exists. Throws on failure — the engine logs and continues without observation.</summary>
    /// <param name="escapeNonLocal">True when every captured upstream is a loopback stub (systemd-resolved's 127.0.0.53):
    /// that daemon's own queries toward real DNS must then pass through un-redirected, or it can never reach the internet
    /// while we observe and every forwarded query loops back into this machine.</param>
    void SetupDnsRedirect(int localPort, bool escapeNonLocal = false);

    /// <summary>Undo <see cref="SetupDnsRedirect"/> (best effort, never throws) — session teardown; crash recovery goes through
    /// <see cref="CleanupRouting"/>.</summary>
    void TeardownDnsRedirect();

    /// <summary>Crash recovery for the <c>cleanup-routing</c> command: remove whatever routing/DNS state a killed
    /// process may have left behind.</summary>
    void CleanupRouting();
}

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
    public void SetupDnsRedirect(int localPort, bool escapeNonLocal = false) => throw new PlatformNotSupportedException(Reason);
    public void TeardownDnsRedirect() { } // nothing was ever installed — best-effort by contract
    public void CleanupRouting() { }
}
