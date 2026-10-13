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
    /// <param name="serverAddress">The loopback address the local resolver ACTUALLY holds (plan
    /// windows-exit-rules-dns-observation): Windows' adapter-DNS override writes server addresses — no ports — so when
    /// the :53 bind-fallback chain moved the resolver onto a marker alias (127.0.0.54-58), the override must point the
    /// adapters at THAT address instead of assuming 127.0.0.1. Null = the platform's default (loopback). Linux/macOS
    /// ignore it: their kernel redirections match udp/tcp 53 whatever address the resolver bound.</param>
    void SetupDnsRedirect(int localPort, bool escapeNonLocal = false, IPAddress? serverAddress = null);

    /// <summary>Undo <see cref="SetupDnsRedirect"/> (best effort, never throws) — session teardown; crash recovery goes through
    /// <see cref="CleanupRouting"/>.</summary>
    void TeardownDnsRedirect();

    // ---- local exit node: per-destination routing (plan local-exit-node) ------------------------------------
    // The kernel decides PER DESTINATION IP whether traffic leaves via this machine's own internet or enters the tunnel,
    // driven by what DNS observation has seen. A platform without dynamic route management refuses by name — the engine
    // then degrades to plain mesh routing instead of dead-ending the host's internet.

    /// <summary>Why this platform cannot do per-destination local-exit routing (dynamic bypass/into-tunnel routes), or null when it can.</summary>
    string? LocalExitUnsupported { get; }

    /// <summary>The LOCAL-default session base: a full tunnel MINUS the global default-via-tunnel — everything exits directly,
    /// only per-destination into-tunnel routes enter the mesh. Throws on failure like <see cref="SetupFullTunnel"/>.</summary>
    void SetupLocalExitBase(TunnelRouting routing);

    /// <summary>Add ONLY the global default-via-tunnel piece of a full tunnel (plus whatever loop-avoidance it needs), so a live
    /// session can switch local-default → full-tunnel without reconnecting. Uses this instance's current session context — call only
    /// while connected, after <see cref="SetupFullTunnel"/> or <see cref="SetupLocalExitBase"/> ran. Throws on failure.</summary>
    void InstallGlobalTunnelDefault();

    /// <summary>Remove ONLY the global default-via-tunnel piece — the reverse live switch (full-tunnel → local-default). Best effort, never throws.</summary>
    void RemoveGlobalTunnelDefault();

    /// <summary>Add a per-destination route so traffic to this IP leaves via the physical interface instead of the mesh — TUN-default mode, for domains whose rule says local. Idempotent; throws on failure (the caller retries on its next change).</summary>
    void AddDirectRoute(IPAddress destination);

    /// <summary>Add a per-destination route so traffic to this IP enters the tunnel — LOCAL-default mode, for domains whose rule names a real node. Idempotent; throws on failure.</summary>
    void AddTunnelRoute(IPAddress destination);

    /// <summary>Add a route so traffic destined for an ADVERTISED LAN subnet (a CIDR some gateway says it can reach) enters the tunnel — LOCAL-default mode only, plan exit-node-lan-access. Idempotent; throws on failure.</summary>
    void AddTunnelSubnet(string cidr);

    /// <summary>Remove one of each (best effort, never throws) — session teardown and crash recovery go through these too.</summary>
    void RemoveDirectRoute(IPAddress destination);
    void RemoveTunnelRoute(IPAddress destination);
    void RemoveTunnelSubnet(string cidr);

    /// <summary>Crash recovery for the <c>cleanup-routing</c> command: remove whatever routing/DNS state a killed
    /// process may have left behind (incl. per-destination local-exit routes).</summary>
    void CleanupRouting();

    // ---- self-update: install a verified artifact over this process's own executable (plan client-auto-update) ---

    /// <summary>The install + restart half of a self-update (plan client-auto-update): replace this process's own executable with the hash-verified artifact at <paramref name="stagedFile"/> and bring the new version back up. Linux/macOS write `<exe>.new` next to the install path, chmod it 0755 and rename over the original — atomic on one filesystem, so a crash never leaves a half-written binary; Windows renames the running exe aside to `<exe>.old` (deleted at the next start) and copies under the original name. The restart goes through the service manager when this machine runs as one — systemd `restart <basename>.service`, launchd `kickstart -k system/network.idnet.mac`, or a stop/start of the <c>idnet-client-win</c> service — otherwise the new binary is re-exec'd/relaunched with exactly the args that started this process. Returns null once installed and the restart triggered (the old instance exits itself, so nothing must follow a successful call); non-null = human-readable actionable error when the install path cannot be written by this user (names what's missing + points at the server's public /downloads page) — surfaced verbatim by the web layer.</summary>
    Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct);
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
    public void SetupDnsRedirect(int localPort, bool escapeNonLocal = false, IPAddress? serverAddress = null) => throw new PlatformNotSupportedException(Reason);
    public void TeardownDnsRedirect() { } // nothing was ever installed — best-effort by contract
    public string? LocalExitUnsupported => Reason;
    public void SetupLocalExitBase(TunnelRouting routing) => throw new PlatformNotSupportedException(Reason);
    public void InstallGlobalTunnelDefault() => throw new PlatformNotSupportedException(Reason);
    public void RemoveGlobalTunnelDefault() { } // nothing was ever installed — best-effort by contract
    public void AddDirectRoute(IPAddress destination) => throw new PlatformNotSupportedException(Reason);
    public void AddTunnelRoute(IPAddress destination) => throw new PlatformNotSupportedException(Reason);
    public void AddTunnelSubnet(string cidr) => throw new PlatformNotSupportedException(Reason);
    public void RemoveDirectRoute(IPAddress destination) { }
    public void RemoveTunnelRoute(IPAddress destination) { }
    public void RemoveTunnelSubnet(string cidr) { }
    public void CleanupRouting() { }
    public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => throw new PlatformNotSupportedException(Reason); // refuses by name like its other kernel-touching members — a host without a platform cannot replace itself
}
