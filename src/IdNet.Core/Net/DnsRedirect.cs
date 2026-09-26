using System.Diagnostics;

namespace IdNet.Core.Net;

/// <summary>System-DNS redirection for the desktop client (plan server-controlled-dns): a named nat chain
/// <see cref="Chain"/> that REDIRECTs the host's own DNS traffic (udp/tcp 53) to the local resolver
/// (<c>127.0.0.1:&lt;localPort&gt;</c>), so the machine uses the server-controlled mesh DNS without any
/// resolv.conf surgery — robust against NetworkManager / systemd-resolved churn. Installed while the server's
/// DNS policy is active (any tunnel mode), removed on disconnect and by crash recovery (<c>cleanup-routing</c>).
/// The leading <c>-d &lt;overlay space&gt; -j RETURN</c> is loop avoidance: the local resolver's OWN upstream
/// queries go to the gateway's overlay IP and must pass through un-redirected, or every foreign query would
/// bounce back into the resolver forever. The command lists are pure and testable, like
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
            throw new PlatformNotSupportedException("system DNS redirection needs Linux (iptables) — run it on a Linux host");
        if (RunQuiet($"-t nat -N {Chain}") != 0) { /* the chain already exists — it is flushed and refilled below */ }
        foreach (var arguments in InstallCommands(localPort)) RunOrThrow(arguments);
        foreach (var jump in OutputJumps())
            if (RunQuiet($"-t nat -C OUTPUT {jump}") != 0) RunOrThrow($"-t nat -A OUTPUT {jump}"); // jump once, idempotently
    }

    /// <summary>Best-effort removal — session teardown and crash recovery (<see cref="NetConfig.CleanupRouting"/>).
    /// Never throws; a missing chain (never installed, or already removed) is the expected case.</summary>
    public static void Remove()
    {
        if (!OperatingSystem.IsLinux()) return;
        foreach (var arguments in TeardownCommands()) RunQuiet(arguments);
    }

    /// <summary>The ordered iptables argument strings that fill <see cref="Chain"/> (exposed for tests; no execution).
    /// The chain is flushed first, so re-installing over a stale/crashed run converges on the same rules. The two
    /// mark-RETURNs exempt the extended-mode DNS interceptor's OWN upstream queries (<see cref="AppRouting.InternalMark"/>) —
    /// excluded domains must resolve via the real system resolver, off-mesh; nothing else ever carries that mark.</summary>
    internal static IReadOnlyList<string> InstallCommands(int localPort) =>
    [
        $"-t nat -F {Chain}",
        $"-t nat -A {Chain} -d {ExitNode.OverlaySpace} -j RETURN", // loop avoidance (see class docs)
        $"-t nat -A {Chain} -p udp --dport 53 -m mark --mark {AppRouting.InternalMark} -j RETURN",
        $"-t nat -A {Chain} -p tcp --dport 53 -m mark --mark {AppRouting.InternalMark} -j RETURN",
        $"-t nat -A {Chain} -p udp --dport 53 -j REDIRECT --to-ports {localPort}",
        $"-t nat -A {Chain} -p tcp --dport 53 -j REDIRECT --to-ports {localPort}",
    ];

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
        if (code != 0) throw new Exception($"`iptables {arguments}` failed: {err.Trim()}");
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
