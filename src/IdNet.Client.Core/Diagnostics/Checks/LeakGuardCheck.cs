using IdNet.Client.Platform;
using IdNet.Core.Net;

namespace IdNet.Client.Diagnostics.Checks;

/// <summary>Leak-guard layer, first in the walk and deliberately NOT a gate (plan leak-guard-desktop): does the OS egress
/// block the desktop guard installs match the connect intent? The intent is the DesktopApp lifecycle truth (armed from the
/// Connect press until an explicit Disconnect or a target switch off the tunnel); the reality is the platform probe reading
/// the kernel (chain + jump + deny on Linux, the guard anchor's rules + pf status + the com.apple/* attachment on macOS, the profile policy + rule group + state
/// file on Windows). The verdict table is the spec's: armed+matching passes; armed-without-the-block FAILS — this is the
/// detector for the exact leak this feature removes — and armed-with-a-stale-allow-list warns (it only ever narrows, and
/// refreshes at the next session). Not armed while a block stands is debris (fail, cleanup-routing drains it); not armed and
/// nothing installed is the honest idle state — UNLESS the arm itself failed for a standing connect desire (issue #177): the
/// quiet pass hid the pfctl-bug session running unprotected, so a failed arm now FAILS beside the armed-but-open row.
/// Armed WITH a remembered arm error (#449 — the Linux install's partial shape: the IPv4 half stands, the IPv6 half
/// failed, and the lifecycle keeps the arm) FAILS as its own row: part of the block is missing, so some traffic may
/// leave direct.
/// The layer runs before Server on purpose: while the guard holds, "the server
/// is unreachable" reads very differently — and nothing may hide this check behind a lower gate.</summary>
public sealed class LeakGuardCheck : IDiagCheck
{
    public string Id => "leak-guard";

    public DiagLayer Layer => DiagLayer.LeakGuard;

    public string Title => "Leak guard matches the connect intent";

    public bool Gate => false; // a guard verdict never invalidates the network layers; and no lower gate may hide it

    public Task<DiagCheckResult> RunAsync(DiagContext ctx, CancellationToken ct)
    {
        var wanted = ctx.LeakGuardProvider?.Invoke();
        if (wanted is null)
        {
            return Task.FromResult(Result(DiagStatus.Skip, "no leak-guard intent on this host — no desktop guard seam", null));
        }

        if (ctx.Platform is not IClientDiagnostics diag)
        {
            return Task.FromResult(Result(DiagStatus.Skip, "no leak-guard probe on this platform", null));
        }

        var observed = Probe(diag, wanted.Expected);
        if (observed is null)
        {
            return Task.FromResult(Result(DiagStatus.Skip, "no leak-guard probe on this platform", null));
        }

        return Task.FromResult(Judge(wanted.Armed, observed, wanted.ArmError));
    }

    private static LeakGuardObserved? Probe(IClientDiagnostics diag, GuardPolicy? expected)
    {
        try
        {
            return diag.LeakGuardProbe(expected);
        }
        catch
        {
            return null; // a failing probe reads as no probe — the check Skip is honest, a crash Fail would blame the guard
        }
    }

    /// <summary>The canonical verdict table (decision record of #123, extended by #177) — texts are wire contract for the UI copy.</summary>
    internal static DiagCheckResult Judge(bool armed, LeakGuardObserved observed, string? armError = null)
    {
        if (armed)
        {
            if (!observed.Installed)
            {
                return Result(DiagStatus.Fail,
                    "leak guard armed but egress is not blocked — traffic is leaving direct",
                    "reconnect (the guard re-installs at the Connect press) or restart the client; the doctor treats an armed-but-open guard as the leak this feature exists to catch. Detail: " + observed.Detail);
            }

            if (armError is not null)
            {
                // #449: the partial install KEPT the arm — the IPv4 half stands while the IPv6 half is missing, and the
                // intent carries the remembered error. A clean pass would hide the missing half; the debris and
                // failed-arm rows belong to not-armed intents, so this is its own FAIL.
                return Result(DiagStatus.Fail,
                    "leak guard armed, but part of its install failed — some traffic may be leaving direct",
                    "reconnect (the guard re-installs at the Connect press) or restart the client; part of the block is missing. Arm error: " + armError);
            }

            if (!observed.AllowListMatches)
            {
                return Result(DiagStatus.Warn,
                    "guard installed with a stale allow-list — it refreshes on the next session",
                    "no action needed unless a LAN device stopped answering; the block only ever narrows, and a fresh session re-converges it. Detail: " + observed.Detail);
            }

            return Result(DiagStatus.Pass, $"leak guard armed: internet blocked, LAN allowed — {observed.Detail}", null);
        }

        if (observed.Installed)
        {
            // spec #349: the hint names BOTH restore remedies — the CLI and the #337 web action (the detail text is
            // wire contract for the UI copy and stays).
            return Result(DiagStatus.Fail,
                "leak guard debris while disconnected — run cleanup-routing",
                "the block stands with no connect intent behind it (a crashed predecessor?): `idnet cleanup-routing` drains it, or the Diagnostics → Network settings action does the same from the web UI — or press Connect to take the tunnel back. Detail: " + observed.Detail);
        }

        if (armError is not null)
        {
            // #177 (the incident): an Install that threw leaves NOT armed + nothing installed — the quiet idle pass hid the
            // pfctl-bug session running UNPROTECTED. A connect desire with a failed arm is that very leak, reported now.
            return Result(DiagStatus.Fail,
                "leak guard required by the connect intent but its install failed — traffic is leaving direct",
                "reconnect (the guard re-installs at the Connect press) or restart the client; the doctor treats a failed arm as the leak this feature exists to catch. Arm error: " + armError);
        }

        return Result(DiagStatus.Pass, $"no guard installed, nothing blocked — {observed.Detail}", null);
    }

    private static DiagCheckResult Result(DiagStatus status, string detail, string? hint = null) =>
        new("leak-guard", DiagLayer.LeakGuard, "Leak guard matches the connect intent", status, detail, hint, 0);
}
