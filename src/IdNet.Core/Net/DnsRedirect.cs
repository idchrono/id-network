using IdNet.Core.Install;
using IdNet.Core.Mesh;

namespace IdNet.Core.Net;

/// <summary>System-DNS redirection for the desktop client: a named nat chain <see cref="Chain"/> that REDIRECTs the
/// host's own DNS traffic (udp/tcp 53) to the local resolver (<c>127.0.0.1:&lt;localPort&gt;</c>) without any resolv.conf
/// surgery — robust against NetworkManager / systemd-resolved churn. Two loop-avoidance RETURNs lead the chain: marked
/// sockets (idnet's own, <see cref="MeshNode.SocketMark"/> — including the forwarding resolver's upstream socket) and the
/// overlay space must pass through un-redirected, or every foreign query would bounce back into this machine forever.
/// Installed while per-domain exit-routing rules are active (plan exit-node-domain-rules), removed on disconnect and by
/// crash recovery (<c>cleanup-routing</c>). The command lists are pure and testable, like
/// <see cref="NetConfig.ProxyRoutingCommands"/>; only the jump rules and the create are conditional (idempotent).</summary>
public static class DnsRedirect
{
    /// <summary>The named nat chain — grep-friendly, distinct from the exit node's IDNET/IDFWD chains.</summary>
    public const string Chain = "IDNETDNS";

    /// <summary>Install the redirection (Linux, needs CAP_NET_ADMIN). Throws with the failing command's stderr —
    /// the caller decides to log and continue (the mesh stays up, the host keeps its own DNS).</summary>
    public static void Install(int localPort)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("system DNS redirection needs Linux (iptables) — run it on a Linux host");
        }

        if (RunQuiet($"-t nat -N {Chain}") != 0) { /* the chain already exists — it is flushed and refilled below */ }
        foreach (var arguments in InstallCommands(localPort))
        {
            RunOrThrow(arguments);
        }

        foreach (var jump in OutputJumps())
        {
            if (RunQuiet($"-t nat -C OUTPUT {jump}") != 0)
            {
                RunOrThrow($"-t nat -A OUTPUT {jump}"); // jump once, idempotently
            }
        }
    }

    /// <summary>Best-effort removal — session teardown and crash recovery (<see cref="NetConfig.CleanupRouting"/>).
    /// Never throws; a missing chain (never installed, or already removed) is the expected case.</summary>
    public static void Remove()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        foreach (var arguments in TeardownCommands())
        {
            RunQuiet(arguments);
        }
    }

    /// <summary>The ordered iptables argument strings that fill <see cref="Chain"/> (exposed for tests; no execution).
    /// The chain is flushed first, so re-installing over a stale/crashed run converges on the same rules. The leading mark
    /// rule lets idnet's OWN marked sockets (<see cref="MeshNode.SocketMark"/>) pass un-redirected.</summary>
    internal static IReadOnlyList<string> InstallCommands(int localPort) => BuildInstall(localPort);

    private static List<string> BuildInstall(int localPort)
    {
        return new List<string>
        {
            $"-t nat -F {Chain}",
            $"-t nat -A {Chain} -m mark --mark 0x{MeshNode.SocketMark:x}/0xffffffff -j RETURN", // marked sockets escape redirection (see class docs)
            $"-t nat -A {Chain} -d {ExitNode.OverlaySpace} -j RETURN", // loop avoidance (see class docs)
            $"-t nat -A {Chain} -p udp --dport 53 -j REDIRECT --to-ports {localPort}",
            $"-t nat -A {Chain} -p tcp --dport 53 -j REDIRECT --to-ports {localPort}",
        };
    }

    /// <summary>The OUTPUT jump rules, added only when absent (idempotent) — exposed for tests; no execution.
    /// The full form is <c>iptables -t nat -A OUTPUT &lt;rule&gt;</c>.</summary>
    internal static IReadOnlyList<string> OutputJumps() =>
    [
        $"-p udp --dport 53 -j {Chain}",
        $"-p tcp --dport 53 -j {Chain}",
    ];

    /// <summary>The ordered iptables argument strings for <see cref="Remove"/> (exposed for tests; no execution).</summary>
    internal static IReadOnlyList<string> TeardownCommands() =>
    [
        $"-t nat -D OUTPUT -p udp --dport 53 -j {Chain}",
        $"-t nat -D OUTPUT -p tcp --dport 53 -j {Chain}",
        $"-t nat -F {Chain}",
        $"-t nat -X {Chain}",
    ];

    private static readonly ProcessRunner Runner = new();

    /// <summary>#245: every iptables spawn is bounded — the redirect commands answer in milliseconds, the bound is
    /// for a wedged xtables-lock holder, same seconds-scale as the <see cref="LeakGuard"/> commands.</summary>
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Run an iptables command, throwing with its stderr when it fails (install path). A #245 timeout
    /// surfaces the same way — with the hung command and its bound in the message.</summary>
    private static void RunOrThrow(string arguments)
    {
        ProcessResult result;
        try
        {
            result = Runner.Run("iptables", ProcessRunner.SplitArguments(arguments), CommandTimeout);
        }
        catch (Exception ex) { throw new Exception($"`iptables {arguments}` failed: {ex.Message}"); } // e.g. iptables not installed, or a timeout
        if (result.ExitCode != 0)
        {
            throw new Exception($"`iptables {arguments}` failed: {result.StandardError.Trim()}");
        }
    }

    /// <summary>Best-effort iptables that never throws (teardown / idempotency probes); returns the exit code (-1 when it could not run at all — including on a #245 timeout, which is a failed probe).</summary>
    private static int RunQuiet(string arguments)
    {
        try
        {
            return Runner.Run("iptables", ProcessRunner.SplitArguments(arguments), CommandTimeout).ExitCode;
        }
        catch { return -1; }
    }
}
