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
    /// Idempotent: the IDNET/IDFWD chains are flushed and refilled, the jump rules are added only when absent.</summary>
    public static void SetupNat()
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("exit-node NAT setup needs Linux (iptables) — run it on a Linux host");
        }

        RunQuiet("sysctl", "-w net.ipv4.ip_forward=1"); // persisted across reboots by the exit profile (compose sysctl / the service unit); this covers the runtime
        RunQuiet("iptables", "-t nat -N IDNET");
        RunQuiet("iptables", "-t nat -F IDNET");
        RunQuiet("iptables", $"-t nat -A IDNET -s {OverlaySpace} -j MASQUERADE");
        if (RunQuiet("iptables", "-t nat -C POSTROUTING -g IDNET") != 0)
        {
            RunQuiet("iptables", "-t nat -A POSTROUTING -g IDNET"); // jump once, idempotently
        }

        RunQuiet("iptables", "-N IDFWD");
        RunQuiet("iptables", "-F IDFWD");
        RunQuiet("iptables", $"-A IDFWD -s {OverlaySpace} -j ACCEPT");
        RunQuiet("iptables", $"-A IDFWD -d {OverlaySpace} -m conntrack --ctstate RELATED,ESTABLISHED -j ACCEPT");
        if (RunQuiet("iptables", "-C FORWARD -g IDFWD") != 0)
        {
            RunQuiet("iptables", "-A FORWARD -g IDFWD");
        }
    }

    /// <summary>The <see cref="SetupNat"/> counterpart's command shapes (#247, exposed for tests; no execution): the two
    /// jump rules go first (delete-if-present: a quiet <c>-D</c> of an absent jump fails silently, which is what makes the
    /// whole teardown idempotent), then both chains are flushed and deleted — the exact reverse of the setup's
    /// jump→chain order, so no chain is ever deleted while still referenced. All <c>Quiet</c>: absent chains, a role
    /// never taken and a second run after a crash all read as success.</summary>
    internal static IReadOnlyList<NetCommand> TeardownNatCommands() =>
    [
        new("iptables", "-t nat -D POSTROUTING -g IDNET", Quiet: true),
        new("iptables", "-t nat -F IDNET", Quiet: true),
        new("iptables", "-t nat -X IDNET", Quiet: true),
        new("iptables", "-D FORWARD -g IDFWD", Quiet: true),
        new("iptables", "-F IDFWD", Quiet: true),
        new("iptables", "-X IDFWD", Quiet: true),
    ];

    /// <summary>Undo <see cref="SetupNat"/>'s chains and jump rules (#247) — best effort (never throws), idempotent;
    /// a no-op off Linux like the other teardowns. Deliberately does NOT revert <c>ip_forward</c>: the runtime value
    /// has no owner on a shared host — the exit-role installer's sysctl drop-in and its uninstaller own persistence.</summary>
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

    private static int RunQuiet(string file, string arguments) => RunQuiet(null, file, arguments);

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
