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

    private static readonly ProcessRunner Runner = new();

    /// <summary>#245: every NAT/sysctl spawn is bounded — iptables answers in milliseconds, the bound is for a wedged
    /// xtables-lock holder, same seconds-scale as the <see cref="LeakGuard"/> commands.</summary>
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);

    private static int RunQuiet(string file, string arguments)
    {
        try
        {
            return Runner.Run(file, ProcessRunner.SplitArguments(arguments), CommandTimeout).ExitCode;
        }
        catch { return -1; }
    }
}
