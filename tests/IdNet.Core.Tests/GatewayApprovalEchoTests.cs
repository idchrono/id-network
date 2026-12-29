using IdNet.Core.Coordination;
using IdNet.Core.Protocol;
using Xunit;

namespace IdNet.Tests;

/// <summary>The registration echo of migration (a) (plan server-admission-hardening #213): a <see cref="Registered"/> answers a
/// <c>gateway: true</c> claim with <c>GatewayApproved</c> — false while the device record lacks the approval, true once given —
/// and omits the field entirely for plain registrations, so old clients and old servers are unaffected in both directions.</summary>
public class GatewayApprovalEchoTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Echo_False_While_Unapproved_True_After_Approval_Omitted_Without_A_Claim()
    {
        await using var fx = MeshServerFixture.Create();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var (cfg, kp) = fx.Mint("echo-exit");
        var serverPub = Convert.FromHexString(cfg.ServerPubHex);

        // Claim without approval: the role is withheld AND the echo says so (migration (a) becomes visible to the client).
        var (conn1, reg1, _) = await ControlClient.RawRegisterAsync(fx.Server, kp, serverPub, cfg.Network, "echo-exit", cts.Token, gateway: true);
        Assert.NotNull(reg1);
        Assert.Equal(false, reg1!.GatewayApproved);
        conn1.Dispose();

        // The operator approves in the web UI (store write); the next registration runs as a real gateway — echo true.
        fx.Clients.SetApprovedGateway(cfg.ClientId!, true);
        var (conn2, reg2, _) = await ControlClient.RawRegisterAsync(fx.Server, kp, serverPub, cfg.Network, "echo-exit", cts.Token, gateway: true);
        Assert.NotNull(reg2);
        Assert.Equal(true, reg2!.GatewayApproved);
        conn2.Dispose();

        // A plain registration (this or an older client): the field is omitted — null on parse, exactly the pre-#213 shape.
        var (cfg2, kp2) = fx.Mint("plain-joe");
        var (conn3, reg3, _) = await ControlClient.RawRegisterAsync(fx.Server, kp2, Convert.FromHexString(cfg2.ServerPubHex), cfg2.Network, "plain-joe", cts.Token);
        Assert.NotNull(reg3);
        Assert.Null(reg3!.GatewayApproved);
        conn3.Dispose();
    }
}
