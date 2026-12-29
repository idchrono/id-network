using IdNet.Client.App;
using IdNet.Client.Diagnostics;
using IdNet.Client.Diagnostics.Checks;
using IdNet.Client.Platform;
using IdNet.Client.Tunnel;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan exit-node-role honesty (#181, AC 5): the doctor's exit-NAT voice. The verdict table (role off → Skip,
/// role on + degraded → Warn naming the failing command's reason, everything standing → Pass, platform without the probe →
/// Skip-unknown), the pure <see cref="LinuxProbe.AssessExitNat"/> reading of the three kernel facts, and the registration
/// position — last in the TunRouting layer, never a gate. Mirrors the DiagChecks* pattern: fake intent + fake probe, no root,
/// no iptables.</summary>
public sealed class DiagExitNatTests
{
    private static readonly ExitNatObserved AllGood = new(true, true, true, "ip_forward=1; nat chain IDNET present; filter chain IDFWD present");

    private static Task<DiagCheckResult> Run(ExitNatObserved? probe, bool? exitRole = true) =>
        new ExitNatCheck().RunAsync(
            new DiagContext
            {
                ExitNatProvider = exitRole is null ? null : () => new DiagExitNatIntent(exitRole.Value),
                Platform = probe is null ? new NoProbePlatform() : new FakeProbePlatform(probe),
            },
            CancellationToken.None);

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Role_Off_And_Unknown_Intent_Skip()
    {
        var off = await Run(AllGood, exitRole: false);
        Assert.Equal(DiagStatus.Skip, off.Status);
        Assert.Contains("not the exit node", off.Detail);
        Assert.Contains("--exit-node", off.Detail); // the Skip names the flag so an operator can tell role-off from broken

        var unknown = await Run(AllGood, exitRole: null);
        Assert.Equal(DiagStatus.Skip, unknown.Status);
        Assert.Contains("intent unknown", unknown.Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Forwarding_Off_Warns_Naming_Ip_Forward()
    {
        var r = await Run(AllGood with { IpForwardOn = false, Detail = "ip_forward=0; nat chain IDNET present; filter chain IDFWD present" });
        Assert.Equal(DiagStatus.Warn, r.Status);
        Assert.Contains("ip_forward=0", r.Detail);
        Assert.Contains("reinstall", r.Hint);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Missing_Chain_Warns_With_The_Failing_Command_Reason_Verbatim()
    {
        var observed = AllGood with
        {
            NatChainPresent = false,
            Detail = "ip_forward=1; nat chain IDNET absent (`iptables -t nat -S IDNET` failed: chain/add/del error); filter chain IDFWD present",
        };
        var r = await Run(observed);
        Assert.Equal(DiagStatus.Warn, r.Status);
        Assert.Contains("`iptables -t nat -S IDNET` failed: chain/add/del error", r.Detail); // the failing command's reason, verbatim (AC)
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Everything_Standing_Passes_Quoting_The_Probe_Facts()
    {
        var r = await Run(AllGood);
        Assert.Equal(DiagStatus.Pass, r.Status);
        Assert.Equal(AllGood.Detail, r.Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Platform_Without_The_Probe_Skips_As_Unknown_Never_As_Healthy()
    {
        var r = await Run(probe: null);
        Assert.Equal(DiagStatus.Skip, r.Status);
        Assert.Contains("no exit-NAT probe", r.Detail);
    }

    // ---- the pure kernel reading ---------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void AssessExitNat_All_Facts_Present()
    {
        var (forward, nat, fwd, detail) = LinuxProbe.AssessExitNat("1\n", "-N IDNET\n-A IDNET -s 100.64.0.0/10 -j MASQUERADE\n", null, "-N IDFWD\n-A IDFWD -s 100.64.0.0/10 -j ACCEPT\n", null);
        Assert.True(forward);
        Assert.True(nat);
        Assert.True(fwd);
        Assert.Contains("ip_forward=1", detail);
        Assert.Contains("nat chain IDNET present", detail);
        Assert.Contains("filter chain IDFWD present", detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void AssessExitNat_Names_Each_Missing_Part_With_Its_Reason()
    {
        var (forward, nat, fwd, detail) = LinuxProbe.AssessExitNat(
            "0\n", null, "`iptables -t nat -S IDNET` failed: chain/add/del error", "-N IDFWD\n", null);
        Assert.False(forward);
        Assert.False(nat);
        Assert.True(fwd);
        Assert.Contains("ip_forward=0", detail);
        Assert.Contains("nat chain IDNET absent (`iptables -t nat -S IDNET` failed: chain/add/del error)", detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void AssessExitNat_Unreadable_Forward_Is_Missing_Not_Healthy()
    {
        var (forward, _, _, detail) = LinuxProbe.AssessExitNat(null, "-N IDNET\n", null, "-N IDFWD\n", null);
        Assert.False(forward);
        Assert.Contains("ip_forward unreadable", detail);
    }

    // ---- registration ----------------------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Registered_Last_In_TunRouting_And_Never_A_Gate()
    {
        var suite = DiagSuite.Create(DiagContext.Empty);
        var ids = suite.Select(c => c.Id).ToList();
        Assert.Equal(ids.IndexOf("tun-routing") + 1, ids.IndexOf("exit-nat")); // end of its layer block
        var check = suite.First(c => c.Id == "exit-nat");
        Assert.False(check.Gate);
        Assert.Equal(DiagLayer.TunRouting, check.Layer);
    }

    /// <summary>Desktop platform answering exactly the exit-NAT probe (the other DIM members carry no opinion — the check never calls them).</summary>
    private sealed class FakeProbePlatform : IClientDiagnostics
    {
        private readonly ExitNatObserved _observed;
        public FakeProbePlatform(ExitNatObserved observed) => _observed = observed;

        public string Name => "fake-exit-nat";
        public DiagProbeResult TunProbe() => throw new NotSupportedException();
        public DiagProbeResult RoutingProbe(TunnelRouting? active) => throw new NotSupportedException();
        public LeakGuardObserved? LeakGuardProbe(GuardPolicy? expected) => throw new NotSupportedException();
        public ExitNatObserved? ExitNatProbe() => _observed;
    }

    /// <summary>A platform object that is no <see cref="IClientDiagnostics"/> at all (the Android/CI-fake shape).</summary>
    private sealed class NoProbePlatform;
}
