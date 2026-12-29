using IdNet.Client.Diagnostics;
using IdNet.Client.Diagnostics.Checks;
using Xunit;

namespace IdNet.Tests;

/// <summary>The doctor's gateway-approval check (plan server-admission-hardening #213, migration (a) visibility), unit-tested
/// with fabricated control-status snapshots like every other check: an exit-node whose claim the server has not approved must
/// see a Warn naming the missing approval, an approved one a Pass, and everything that claims nothing (or is not connected)
/// a Skip — never a gate.</summary>
public class GatewayApprovalCheckTests
{
    private static DiagContext Ctx(bool connected = true, bool claimed = false, bool? approved = null) =>
        new()
        {
            ControlStatusProvider = () => new DiagControlStatus(
                connected, connected ? "Connected" : "Idle", connected, DateTime.UtcNow, connected, false, null,
                GatewayClaimed: claimed, GatewayApproved: approved),
        };

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Claim_Approved_Passes()
    {
        var res = await new GatewayApprovalCheck().RunAsync(Ctx(claimed: true, approved: true), CancellationToken.None);
        Assert.Equal(DiagStatus.Pass, res.Status);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Claim_Not_Approved_Warns_Naming_The_Missing_Approval()
    {
        var check = new GatewayApprovalCheck();
        Assert.False(check.Gate); // migration (a) is visibility, never a gate
        var res = await check.RunAsync(Ctx(claimed: true, approved: false), CancellationToken.None);
        Assert.Equal(DiagStatus.Warn, res.Status);
        Assert.Contains("gateway not approved", res.Detail, StringComparison.Ordinal);
        Assert.Contains("web ui", res.Hint, StringComparison.OrdinalIgnoreCase);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Claim_Without_Echo_Also_Warns()
    {
        var res = await new GatewayApprovalCheck().RunAsync(Ctx(claimed: true, approved: null), CancellationToken.None);
        Assert.Equal(DiagStatus.Warn, res.Status); // a pre-#213 server answers nothing — the role is unknown, say so
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task No_Claim_Or_No_Session_Skips()
    {
        Assert.Equal(DiagStatus.Skip, (await new GatewayApprovalCheck().RunAsync(Ctx(claimed: false, approved: null), CancellationToken.None)).Status);
        Assert.Equal(DiagStatus.Skip, (await new GatewayApprovalCheck().RunAsync(Ctx(connected: false, claimed: true, approved: false), CancellationToken.None)).Status);
        Assert.Equal(DiagStatus.Skip, (await new GatewayApprovalCheck().RunAsync(DiagContext.Empty, CancellationToken.None)).Status);
    }
}
