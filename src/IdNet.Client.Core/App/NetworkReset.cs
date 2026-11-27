using IdNet.Client.Platform;

namespace IdNet.Client.App;

/// <summary>What one network-settings reset did: <c>Ok</c> is the verified verdict (nothing idnet owns is left),
/// <c>Leftovers</c> the same answer in the probe's own terms, and <c>Detail</c> the sentence the CLI/web
/// surface shows verbatim.</summary>
public sealed record NetworkResetResult(bool Ok, bool Leftovers, string Detail);

/// <summary>Spec #337: the ONE network-settings reset sequence — the manual remedy a stranded host needs (stale routes,
/// a firewall rule or the exit-node NAT a killed process left behind, plus the system-DNS override). The CLI's
/// <c>cleanup-routing</c> and the web action both run exactly this, so neither can drift from the other. Every step is
/// best-effort by the platform contracts; the verification at the end is what turns "best effort" into an honest verdict.
/// <para>The order matters: the routing/DNS drain first, then (unless the run keeps it on purpose) the leak-guard debris,
/// then the exit-node NAT — which a drain alone never touches (#247 state), so a host that lost its exit role to a crash
/// gets that NAT removed here too — and only then the leftover probe, with the guard chains counted exactly when this run
/// was allowed to lift them.</para></summary>
public static class NetworkReset
{
    /// <summary>Shown when the probe confirms nothing idnet owns survives the reset.</summary>
    public const string SuccessDetail = "network settings reset — routes, firewall rules, the exit-node NAT and the DNS override were removed.";

    /// <summary>Shown when the probe still finds idnet's markers — the teardown ran unprivileged (or was refused).</summary>
    public const string LeftoversDetail = "idnet network state is still present — the reset was not permitted (run the client with administrator rights).";

    /// <summary>Runs the reset and reports its verified verdict. <paramref name="keepLeakGuard"/> mirrors the CLI's
    /// <c>--keep-leak-guard</c>: the standing egress block belongs to a still-wanted connect desire, so its debris lift is
    /// skipped and the probe must not count its chains as leftovers. Never throws — an unexpected failure becomes a
    /// failed result carrying the message, so a web POST answers an honest sentence instead of a 500.</summary>
    public static NetworkResetResult Run(IClientPlatform platform, bool keepLeakGuard = false)
    {
        try
        {
            platform.CleanupRouting();
            if (!keepLeakGuard)
            {
                platform.CleanupLeakGuardDebris();
            }

            platform.TeardownExitNodeNat();
            var leftovers = platform.RoutingLeftoversPresent(includeLeakGuard: !keepLeakGuard);
            return new NetworkResetResult(Ok: !leftovers, Leftovers: leftovers, Detail: leftovers ? LeftoversDetail : SuccessDetail);
        }
        catch (Exception ex)
        {
            return new NetworkResetResult(Ok: false, Leftovers: true, Detail: ex.Message);
        }
    }
}
