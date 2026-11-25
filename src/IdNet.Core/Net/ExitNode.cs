using IdNet.Core.Install;

namespace IdNet.Core.Net;

/// <summary>Turns a Linux host into an internet egress for mesh traffic: forwarding on + idempotent
/// MASQUERADE/FORWARD rules for the overlay space. Used by clients running the exit role (<c>idnet-client-linux
/// --exit-node</c>) so repeated setup converges on the same custom chains instead of stacking rules.
/// The source range is the whole CGNAT block 100.64.0.0/10 — the overlay space every hosted network allocates
/// from (default is 100.64.0.0/16, named networks take /24s in 100.65.x.0/24); a narrower rule would silently
/// fail to NAT non-default networks through the exit.</summary>
public static class ExitNode
{
    public const string OverlaySpace = "100.64.0.0/10";

    /// <summary>Enables ip_forward + MASQUERADE/FORWARD for the overlay space (Linux, needs CAP_NET_ADMIN).
    /// Idempotent: the IDNET/IDFWD chains are flushed and refilled, the jump rules are added only when absent.
    /// The POSTROUTING/FORWARD rules are JUMPS (<c>-j</c>), never gotos: a transit packet that misses IDNET/IDFWD must fall
    /// through to the rules other software appended after ours (docker/ufw/<c>DOCKER-USER</c>) instead of terminating on the
    /// built-in policy — see the warning in <c>NetConfig.cs</c> ("anything appended after it would never be reached").
    /// Setup also clears the goto rules (<c>-g IDNET</c>/<c>-g IDFWD</c>) released builds installed: a quiet <c>-D</c> of an
    /// absent rule fails silently, so upgraded hosts converge on the jumps and fresh hosts see no change.</summary>
    /// <param name="runner">Caller-owned runner (tests record instead of spawning; null = the production runner —
    /// the same seam <see cref="TeardownNat"/> carries).</param>
    public static void SetupNat(IProcessRunner? runner = null)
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
    }

    /// <summary>The <see cref="SetupNat"/> counterpart's command shapes (#247, exposed for tests; no execution): the two
    /// jump rules go first (delete-if-present: a quiet <c>-D</c> of an absent jump fails silently, which is what makes the
    /// whole teardown idempotent), each followed by the quiet delete of the goto rule released builds installed (absent on
    /// fresh hosts; without it a surviving goto reference would make the chain delete below fail), then both chains are
    /// flushed and deleted — the exact reverse of the setup's jump→chain order, so no chain is ever deleted while still
    /// referenced. All <c>Quiet</c>: absent chains, a role never taken and a second run after a crash all read as success.</summary>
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
