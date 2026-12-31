using IdNet.Core.Install;

namespace IdNet.Core.Net;

/// <summary>Turns a Linux host into an internet egress for mesh traffic: forwarding on + idempotent
/// MASQUERADE/FORWARD rules for the overlay space. Used by clients running the exit role (<c>idnet-client-linux
/// --exit-node</c>) so repeated setup converges on the same custom chains instead of stacking rules.
/// The source range is the whole CGNAT block 100.64.0.0/10 — the overlay space every hosted network allocates
/// from (default is 100.64.0.0/16, named networks take /24s in 100.65.x.0/24); a narrower rule would silently
/// fail to NAT non-default networks through the exit.
/// <para/>Spec #639 adds the v6 half: the mesh's v6 space is the UULA block <see cref="OverlaySpaceV6"/> (every
/// network's random /48 lives inside it), NATed out the WAN with <c>ip6tables</c> MASQUERADE + the same FORWARD
/// pair — but ONLY when the host actually has a v6 uplink. Without one the v6 half is refused cleanly with a
/// NAMED reason (the return of <see cref="SetupNat"/>): mesh v6 egress traffic drops, the v4 mesh and the role
/// itself stay up — a half-working v6 exit is worse than an honest refusal.</summary>
public static class ExitNode
{
    public const string OverlaySpace = "100.64.0.0/10";

    /// <summary>Spec #639: the IPv6 overlay space — the unique-local block <c>fc00::/7</c> every hosted network's
    /// random UULA /48 is minted inside. The v6 twin of <see cref="OverlaySpace"/>: the NAT source range for mesh
    /// v6 traffic leaving through this host.</summary>
    public const string OverlaySpaceV6 = "fc00::/7";

    /// <summary>The named reason <see cref="SetupNat"/> gives when the host has no v6 uplink: the v6 half is
    /// refused (mesh v6 egress drops) while the v4 NAT and the mesh stay up. Surfaced by the caller as a Warn
    /// line — the refusal is a fact the operator needs, not a silent skip.</summary>
    public const string V6RefusedReason = "no IPv6 uplink on this host — mesh IPv6 egress refused (v6 internet traffic drops; the mesh and v4 egress are unaffected)";

    /// <summary>Enables ip_forward + MASQUERADE/FORWARD for the overlay space (Linux, needs CAP_NET_ADMIN).
    /// Idempotent: the IDNET/IDFWD chains are flushed and refilled, the jump rules are added only when absent.
    /// The POSTROUTING/FORWARD rules are JUMPS (<c>-j</c>), never gotos: a transit packet that misses IDNET/IDFWD must fall
    /// through to the rules other software appended after ours (docker/ufw/<c>DOCKER-USER</c>) instead of terminating on the
    /// built-in policy — see the warning in <c>NetConfig.cs</c> ("anything appended after it would never be reached").
    /// Setup also clears the goto rules (<c>-g IDNET</c>/<c>-g IDFWD</c>) released builds installed: a quiet <c>-D</c> of an
    /// absent rule fails silently, so upgraded hosts converge on the jumps and fresh hosts see no change.
    /// Spec #639: the v6 half (IDNET6/IDFWD6 in ip6tables + <c>net.ipv6.conf.all.forwarding</c>) follows the same
    /// shape — but only after a v6-uplink probe; without an uplink it is skipped and the NAMED refusal
    /// (<see cref="V6RefusedReason"/>) comes back instead of null.
    /// <param name="runner">Caller-owned runner (tests record instead of spawning; null = the production runner —
    /// the same seam <see cref="TeardownNat"/> carries).</param>
    /// <returns>null when the v6 half installed (or the v4 half did and the host has no v6 stack to refuse —
    /// see below); <see cref="V6RefusedReason"/> when the host has no v6 uplink and the v6 half was refused.</returns>
    public static string? SetupNat(IProcessRunner? runner = null)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("exit-node NAT setup needs Linux (iptables) — run it on a Linux host");
        }

        RunQuiet(runner, "sysctl", "-w net.ipv4.ip_forward=1"); // persisted across reboots by the exit profile (compose sysctl / the service unit); this covers the runtime
        RunQuiet(runner, "iptables", "-t nat -N IDNET");
        RunQuiet(runner, "iptables", "-t nat -F IDNET");
        RunQuiet(runner, "iptables", $"-t nat -A IDNET -s {OverlaySpace} -j MASQUERADE");
        RunQuiet(runner, "iptables", "-t nat -D POSTROUTING -g IDNET"); // pre-jump goto from released builds: delete it before probing for the jump (quiet -D of an absent rule fails silently)
        if (RunQuiet(runner, "iptables", "-t nat -C POSTROUTING -j IDNET") != 0)
        {
            RunQuiet(runner, "iptables", "-t nat -A POSTROUTING -j IDNET"); // jump once, idempotently
        }

        RunQuiet(runner, "iptables", "-N IDFWD");
        RunQuiet(runner, "iptables", "-F IDFWD");
        RunQuiet(runner, "iptables", $"-A IDFWD -s {OverlaySpace} -j ACCEPT");
        RunQuiet(runner, "iptables", $"-A IDFWD -d {OverlaySpace} -m conntrack --ctstate RELATED,ESTABLISHED -j ACCEPT");
        RunQuiet(runner, "iptables", "-D FORWARD -g IDFWD"); // pre-jump goto from released builds: delete it before probing for the jump (quiet -D of an absent rule fails silently)
        if (RunQuiet(runner, "iptables", "-C FORWARD -j IDFWD") != 0)
        {
            RunQuiet(runner, "iptables", "-A FORWARD -j IDFWD");
        }

        // Spec #639: the v6 half — only on a host with a v6 uplink; otherwise the named refusal (mesh v6 egress
        // drops, the mesh stays up). The probe is the runner's <c>ip -6 route show default</c>: empty output (or a
        // failing command) reads as "no v6 uplink" — a v6-less kernel never installs half a v6 NAT.
        if (!HasV6Uplink(runner))
        {
            return V6RefusedReason;
        }

        RunQuiet(runner, "sysctl", "-w net.ipv6.conf.all.forwarding=1");
        RunQuiet(runner, "ip6tables", "-t nat -N IDNET6");
        RunQuiet(runner, "ip6tables", "-t nat -F IDNET6");
        RunQuiet(runner, "ip6tables", $"-t nat -A IDNET6 -s {OverlaySpaceV6} -j MASQUERADE");
        if (RunQuiet(runner, "ip6tables", "-t nat -C POSTROUTING -j IDNET6") != 0)
        {
            RunQuiet(runner, "ip6tables", "-t nat -A POSTROUTING -j IDNET6"); // jump once, idempotently
        }

        RunQuiet(runner, "ip6tables", "-N IDFWD6");
        RunQuiet(runner, "ip6tables", "-F IDFWD6");
        RunQuiet(runner, "ip6tables", $"-A IDFWD6 -s {OverlaySpaceV6} -j ACCEPT");
        RunQuiet(runner, "ip6tables", $"-A IDFWD6 -d {OverlaySpaceV6} -m conntrack --ctstate RELATED,ESTABLISHED -j ACCEPT");
        if (RunQuiet(runner, "ip6tables", "-C FORWARD -j IDFWD6") != 0)
        {
            RunQuiet(runner, "ip6tables", "-A FORWARD -j IDFWD6");
        }

        return null;
    }

    /// <summary>Spec #639: the v6-uplink probe behind <see cref="SetupNat"/>'s v6 half — <c>ip -6 route show
    /// default</c> through the caller's runner: a non-empty stdout is a v6 default route (the WAN the mesh v6
    /// traffic would leave through); empty output or a command that cannot run reads as "no v6 uplink" and the
    /// half is refused with <see cref="V6RefusedReason"/>. Pure over the runner seam — tests answer the probe.</summary>
    internal static bool HasV6Uplink(IProcessRunner? runner)
    {
        try
        {
            var result = (runner ?? Runner).Run("ip", ["-6", "route", "show", "default"], CommandTimeout);
            return result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.StandardOutput);
        }
        catch { return false; } // the tool is missing or the spawn failed: no v6 uplink to NAT onto
    }

    /// <summary>The <see cref="SetupNat"/> counterpart's command shapes (#247, exposed for tests; no execution): the two
    /// jump rules go first (delete-if-present: a quiet <c>-D</c> of an absent jump fails silently, which is what makes the
    /// whole teardown idempotent), each followed by the quiet delete of the goto rule released builds installed (absent on
    /// fresh hosts; without it a surviving goto reference would make the chain delete below fail), then both chains are
    /// flushed and deleted — the exact reverse of the setup's jump→chain order, so no chain is ever deleted while still
    /// referenced. All <c>Quiet</c>: absent chains, a role never taken and a second run after a crash all read as success.
    /// Spec #639: the ip6tables twins (IDNET6/IDFWD6) follow the same shape — a host that never took the v6 half reads
    /// as clean, exactly like a v4-only host reading the v4 half.</summary>
    internal static IReadOnlyList<NetCommand> TeardownNatCommands() =>
    [
        new("iptables", "-t nat -D POSTROUTING -j IDNET", Quiet: true),
        new("iptables", "-t nat -D POSTROUTING -g IDNET", Quiet: true),
        new("iptables", "-t nat -F IDNET", Quiet: true),
        new("iptables", "-t nat -X IDNET", Quiet: true),
        new("iptables", "-D FORWARD -j IDFWD", Quiet: true),
        new("iptables", "-D FORWARD -g IDFWD", Quiet: true),
        new("iptables", "-F IDFWD", Quiet: true),
        new("iptables", "-X IDFWD", Quiet: true),
        new("ip6tables", "-t nat -D POSTROUTING -j IDNET6", Quiet: true),
        new("ip6tables", "-t nat -F IDNET6", Quiet: true),
        new("ip6tables", "-t nat -X IDNET6", Quiet: true),
        new("ip6tables", "-D FORWARD -j IDFWD6", Quiet: true),
        new("ip6tables", "-F IDFWD6", Quiet: true),
        new("ip6tables", "-X IDFWD6", Quiet: true),
    ];

    /// <summary>Undo <see cref="SetupNat"/>'s chains, jump rules and the pre-jump goto rules from earlier releases (#247)
    /// — best effort (never throws), idempotent; a no-op off Linux like the other teardowns. Deliberately does NOT revert
    /// <c>ip_forward</c>: the runtime value has no owner on a shared host — the exit-role installer's sysctl drop-in and its uninstaller own persistence.</summary>
    /// <param name="runner">Caller-owned runner (tests record instead of spawning; null = the production runner —
    /// house seam style, cf. the platforms' <c>ServiceRunner</c>).</param>
    public static void TeardownNat(IProcessRunner? runner = null)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        foreach (var command in TeardownNatCommands())
        {
            RunQuiet(runner, command.Tool, command.Arguments);
        }
    }

    private static readonly ProcessRunner Runner = new();

    /// <summary>#245: every NAT/sysctl spawn is bounded — iptables answers in milliseconds, the bound is for a wedged
    /// xtables-lock holder, same seconds-scale as the <see cref="LeakGuard"/> commands.</summary>
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Runs one best-effort command on <paramref name="runner"/> (null = the production runner) — a spawn
    /// failure or nonzero exit reads as -1, never as an exception (idempotent teardown, degraded setup stays non-fatal).</summary>
    private static int RunQuiet(IProcessRunner? runner, string file, string arguments)
    {
        try
        {
            return (runner ?? Runner).Run(file, ProcessRunner.SplitArguments(arguments), CommandTimeout).ExitCode;
        }
        catch { return -1; }
    }
}
