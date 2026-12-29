using System.Net;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using Xunit;

namespace IdNet.Tests;

/// <summary>The directory broadcasts the APPROVED gateway role, not the claim (plan server-admission-hardening #213,
/// spec AC 7 + AC 8): an unapproved <c>gateway: true</c> registration appears everywhere with <c>Gateway=false</c> —
/// which <see cref="InboundSourcePolicy"/> on every receiver reads as no-internet-carrier — a claim without approval
/// logs one warn line, and approving through the store (the exact Program.cs event wiring the fixture replicates) flips
/// the live directory entry for every other member WITHOUT a re-registration; de-approval flips it back. Approval alone
/// (no claim) never advertises the role.</summary>
public class GatewayApprovalDirectoryTests
{
    private static readonly byte[] ForeignSourcePacket = BuildForeignPacket();

    private static byte[] BuildForeignPacket()
    {
        var p = new byte[20];
        p[0] = 0x45; // IPv4, IHL 5
        p[12] = 8; p[13] = 8; p[14] = 8; p[15] = 8; // an internet source — only a gateway may carry one
        return p;
    }

    private static async Task<PeerEntry> NextPeerJoinedAsync(ControlSession session, string hostSubstring, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (true)
        {
            var msg = await ControlFraming.ReadAsync(session, timeout.Token);
            if (msg is PeerJoined pj && pj.Peer.Hostname.Contains(hostSubstring, StringComparison.Ordinal))
            {
                return pj.Peer;
            }
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Unapproved_Claim_Is_Invisible_And_Approval_Flips_The_Live_Entry_Without_Reconnect()
    {
        var log = new List<(IdNet.Core.Logging.LogLevel Level, string Message)>();
        await using var fx = MeshServerFixture.Create(serverLog: (lvl, line) => { lock (log) { log.Add((lvl, line)); } });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (obsConn, obsReg, _, _) = await ControlClient.RegisterAsync(fx, "observer", cts.Token); // first: receives the claimer's PeerJoined
        Assert.NotNull(obsReg);
        var observer = (ControlSession)obsConn.GetStream();

        // A device that CLAIMS the gateway role — without approval (migration (a): fresh records are not approved).
        var (cfg, kp) = fx.Mint("claimer");
        var (claimerConn, claimerReg, _) = await ControlClient.RawRegisterAsync(fx.Server, kp, Convert.FromHexString(cfg.ServerPubHex), cfg.Network, "claimer", cts.Token, gateway: true);
        Assert.NotNull(claimerReg); // registration itself is not refused — only the ROLE is withheld

        var entry = await NextPeerJoinedAsync(observer, "claimer", cts.Token);
        Assert.False(entry.Gateway); // spec AC 7: the directory carries the EFFECTIVE role, not the claim

        // The receiver-side consequence (AC 7's proof): with the entry's own flags, internet-source packets from this
        // peer are refused — the self-declaration alone can no longer open the foreign-source path.
        Assert.Equal(InboundSourceVerdict.DropForeignSource,
            InboundSourcePolicy.Evaluate(ForeignSourcePacket, IPAddress.Parse(entry.OverlayIp), peerIsGateway: entry.Gateway));

        // Migration (a)'s operator-visible signal, once per such registration:
        await ControlClient.WaitUntilAsync(() => log.Any(l => l.Level == IdNet.Core.Logging.LogLevel.Warn && l.Message.Contains("gateway claim without approval", StringComparison.Ordinal)), cts.Token);

        // Approve through the STORE — the event wiring (fixture = Program.cs one-liner) propagates to the live session.
        fx.Clients.SetApprovedGateway(cfg.ClientId!, true);
        var approved = await NextPeerJoinedAsync(observer, "claimer", cts.Token);
        Assert.True(approved.Gateway); // spec AC 8: every other live member sees the flip with NO re-registration
        Assert.Equal(InboundSourceVerdict.Allow,
            InboundSourcePolicy.Evaluate(ForeignSourcePacket, IPAddress.Parse(approved.OverlayIp), peerIsGateway: approved.Gateway));

        // De-approval broadcasts back just as live.
        fx.Clients.SetApprovedGateway(cfg.ClientId!, false);
        var revoked = await NextPeerJoinedAsync(observer, "claimer", cts.Token);
        Assert.False(revoked.Gateway);

        claimerConn.Dispose();
        obsConn.Dispose();
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Approved_But_Not_Claimed_Stays_Plain_Member()
    {
        await using var fx = MeshServerFixture.Create();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (obsConn, _, _, _) = await ControlClient.RegisterAsync(fx, "observer-2", cts.Token);
        var observer = (ControlSession)obsConn.GetStream();

        var (cfg, kp) = fx.Mint("quiet");
        fx.Clients.SetApprovedGateway(cfg.ClientId!, true); // approved BEFORE joining — but the device never claims the role

        var (conn, reg, _) = await ControlClient.RawRegisterAsync(fx.Server, kp, Convert.FromHexString(cfg.ServerPubHex), cfg.Network, "quiet", cts.Token, gateway: false);
        Assert.NotNull(reg); // approval never turns an honest non-gateway device into one: the role needs BOTH halves

        var entry = await NextPeerJoinedAsync(observer, "quiet", cts.Token);
        Assert.False(entry.Gateway);

        conn.Dispose();
        obsConn.Dispose();
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Claim_Before_Approval_Becomes_Gateway_At_Registration_When_Already_Approved()
    {
        await using var fx = MeshServerFixture.Create();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (obsConn, _, _, _) = await ControlClient.RegisterAsync(fx, "observer-3", cts.Token);
        var observer = (ControlSession)obsConn.GetStream();

        var (cfg, kp) = fx.Mint("exit-box");
        fx.Clients.SetApprovedGateway(cfg.ClientId!, true);
        var (conn, reg, _) = await ControlClient.RawRegisterAsync(fx.Server, kp, Convert.FromHexString(cfg.ServerPubHex), cfg.Network, "exit-box", cts.Token, gateway: true);
        Assert.NotNull(reg);

        var entry = await NextPeerJoinedAsync(observer, "exit-box", cts.Token);
        Assert.True(entry.Gateway); // claim && approval at registration: the conjunction holds without any live bump

        // And the member's own directory presence reports the raw claim beside the effective flag (UI half, spec AC 8).
        await ControlClient.WaitUntilAsync(() => fx.Server.SnapshotMembers().Any(m => m.NodeIdHex == Identity.Display(kp.Id) && m.Gateway && m.GatewayClaimed), cts.Token);

        conn.Dispose();
        obsConn.Dispose();
    }
}
