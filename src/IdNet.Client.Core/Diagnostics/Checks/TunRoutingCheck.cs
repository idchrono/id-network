using IdNet.Client.Platform;

namespace IdNet.Client.Diagnostics.Checks;

/// <summary>TunRouting-layer gate (plan diagnostics-doctor-page check #5): while a session claims connectivity, the TUN device
/// must exist, carry an overlay address, and have its platform's policy routing wired around it — Linux' fwmark prio-99→main /
/// prio-100→table 200 pair, macOS' server escape route leaving via the physical gateway, Windows' adapter plus a readable,
/// recognized DNS-override state. Everything above this layer (peers, egress) rides that state, so a failure here gates hard.
/// Probes come through the optional <see cref="IClientDiagnostics"/> seam resolved off <see cref="DiagContext.Platform"/>:
/// platforms without one Skip with the reason rather than guessing, and disconnected sessions Skip because there is nothing to
/// verify yet. All guidance lives HERE (the probes only report facts): missing CAP_NET_ADMIN on Linux, and the
/// <c>cleanup-routing</c> command whenever connected-but-absent or half-installed state suggests a killed run left debris.</summary>
public sealed class TunRoutingCheck : IDiagCheck
{
    public string Id => "tun-routing";

    public DiagLayer Layer => DiagLayer.TunRouting;

    public string Title => "TUN device and policy routing intact";

    public bool Gate => true; // peers/egress measured over broken iface+routing are noise, not evidence

    public async Task<DiagCheckResult> RunAsync(DiagContext ctx, CancellationToken ct)
    {
        var control = ctx.ControlStatusProvider?.Invoke(); // read ONCE — one run must judge one consistent snapshot
        if (control is { Connected: false } offline)
        {
            return Result(DiagStatus.Skip, $"not connected ({offline.StatusText}) — no TUN/routing expected", null);
        }

        if (ctx.Platform is not IClientDiagnostics probe)
        {
            return Result(DiagStatus.Skip, "no diagnostics probe for this platform", null);
        }

        // The probes are synchronous read-only shell-outs; hop off the runner's thread so its per-check timeout still bites
        // while they wait on `ip`/`ifconfig`/`netsh`, and hand RoutingProbe a null active route — platforms fall back to the
        // session context they captured at setup (the wiring task can pass the live TunnelRouting once it projects one).
        // The EFFECTIVE route mode decides which kernel shape counts as healthy (plan route-mode-selector adaptation):
        // full pair vs app-split catch-all vs domain base vs mesh untouched-instead-of-missing.
        var (tun, route) = await Task.Run(
            () => (probe.TunProbe(), probe.RoutingProbe(null, control?.RouteMode)), ct).ConfigureAwait(false);

        if (tun.Ok && route.Ok)
        {
            return Result(DiagStatus.Pass, $"{tun.Detail}; {route.Detail}", null);
        }

        // A known non-full-tunnel session (mesh-only / local-default base) legitimately lacks the global routing rules:
        // failing here would gate DataPlane on state that was never supposed to exist. Warn with the facts instead.
        if (tun.Ok && !route.Ok && control is { FullTunnelActive: false })
        {
            return Result(DiagStatus.Warn, $"{tun.Detail}; {route.Detail} — full tunnel not active, policy routing not expected", null);
        }

        return Result(DiagStatus.Fail, $"{tun.Detail}; {route.Detail}", Hint(probe.Name, tun.Ok, route.Ok));
    }

    /// <summary>Actionable next step for a failed pair: permission truth first (Linux cannot even create the device without
    /// CAP_NET_ADMIN), then the converge-over-debris command named per platform.</summary>
    private static string Hint(string os, bool tunOk, bool routeOk)
    {
        var lines = new List<string>();
        if (!tunOk && os.Equals("Linux", StringComparison.Ordinal))
        {
            lines.Add("creating/addressing the TUN needs root or CAP_NET_ADMIN — check how the client binary is started");
        }

        lines.Add(!tunOk && !routeOk
            ? $"nothing of the session's kernel state exists while connected — reconnect; after a killed run clear debris with `{CleanupCommand(os)} cleanup-routing`"
            : $"half-installed state suspected ({(tunOk ? "device up but its routing is missing" : "routing present but the device is gone")}) — run `{CleanupCommand(os)} cleanup-routing` and reconnect");
        return string.Join(". ", lines);
    }

    /// <summary>The crash-recovery command spelled out for this OS (the binaries are one name apart).</summary>
    private static string CleanupCommand(string os) => os switch
    {
        "Linux" => "idnet-client-linux",
        "macOS" => "idnet-client-mac",
        "Windows" => "idnet-client-win",
        _ => "idnet-client", // unknown probe family — still points at the right subcommand
    };

    private DiagCheckResult Result(DiagStatus status, string detail, string? hint)
        => new(Id, Layer, Title, status, detail, hint, 0); // the runner stamps DurationMs, not the checks
}
