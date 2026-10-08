using System.Diagnostics;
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
    public static void Install(int localPort, bool escapeNonLocal = false)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("system DNS redirection needs Linux (iptables) — run it on a Linux host");
        }

        if (RunQuiet($"-t nat -N {Chain}") != 0) { /* the chain already exists — it is flushed and refilled below */ }
        foreach (var arguments in InstallCommands(localPort, escapeNonLocal))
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
    /// rule lets idnet's OWN marked sockets (<see cref="MeshNode.SocketMark"/>, incl. the resolver's upstream socket) pass
    /// un-redirected — without it every forwarded query would bounce back into this machine's own DNS.</summary>
    internal static IReadOnlyList<string> InstallCommands(int localPort, bool escapeNonLocal = false) =>
        BuildInstall(localPort, escapeNonLocal);

    private static List<string> BuildInstall(int localPort, bool escapeNonLocal)
    {
        var cmds = new List<string>
        {
            $"-t nat -F {Chain}",
            $"-t nat -A {Chain} -m mark --mark 0x{MeshNode.SocketMark:x}/0xffffffff -j RETURN", // marked sockets escape redirection (see class docs)
            $"-t nat -A {Chain} -d {ExitNode.OverlaySpace} -j RETURN", // loop avoidance (see class docs)
        };
        if (escapeNonLocal)
        {
            // The captured upstreams are the OS's own stub resolver (systemd-resolved's 127.0.0.53): that daemon is ALSO a
            // local process sending udp/53 — its queries toward REAL DNS must escape, or they bounce back into this machine's
            // resolver and it can never reach the internet while we observe (a cross-process loop: every forwarded query dies).
            cmds.Add($"-t nat -A {Chain} ! -d 127.0.0.0/8 -j RETURN");
        }

        cmds.Add($"-t nat -A {Chain} -p udp --dport 53 -j REDIRECT --to-ports {localPort}");
        cmds.Add($"-t nat -A {Chain} -p tcp --dport 53 -j REDIRECT --to-ports {localPort}");
        return cmds;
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

    /// <summary>Run an iptables command, throwing with its stderr when it fails (install path).</summary>
    private static void RunOrThrow(string arguments)
    {
        string err;
        int code;
        try
        {
            var psi = new ProcessStartInfo("iptables", arguments) { RedirectStandardError = true, UseShellExecute = false };
            using var p = Process.Start(psi)!;
            err = p.StandardError.ReadToEnd();
            p.WaitForExit();
            code = p.ExitCode;
        }
        catch (Exception ex) { throw new Exception($"`iptables {arguments}` failed: {ex.Message}"); } // e.g. iptables not installed
        if (code != 0)
        {
            throw new Exception($"`iptables {arguments}` failed: {err.Trim()}");
        }
    }

    /// <summary>Best-effort iptables that never throws (teardown / idempotency probes); returns the exit code (-1 when it could not run at all).</summary>
    private static int RunQuiet(string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo("iptables", arguments) { RedirectStandardError = true, UseShellExecute = false };
            using var p = Process.Start(psi)!;
            p.StandardError.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode;
        }
        catch { return -1; }
    }
}
