using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Protocol;
using Xunit;

namespace IdNet.Tests;

/// <summary>The per-session rekey budget (plan server-admission-hardening #213 AC 3): an authenticated member spamming
/// <see cref="RekeyInit"/> has the excess refused WITHOUT tearing the session down — no rekey-ok frame, no close — and the
/// sealed session keeps working on its current keys (ping/pong proves it mid-test). Accepted rekeys within the budget still
/// complete normally, key switch and all.</summary>
public class RekeyFloodTests
{
    private static FloodGuardOptions RekeysPerMinute(double perMinute, double burst) => new()
    {
        RekeysPerMinutePerSession = perMinute,
        RekeysBurstPerSession = burst,
    };

    /// <summary>One rekey attempt on a sealed session: true when a rekey-ok answered (client keys switched accordingly — the
    /// SessionRekeyTests.RawRekeyAsync shape), false when nothing came back within 400 ms (the budget-refusal posture).</summary>
    private static async Task<bool> TryRekeyAsync(ControlSession session, KeyPair kp, byte[] serverPub, CancellationToken ct)
    {
        var initiator = ControlSession.BeginRekey(kp.Private, serverPub);
        await ControlFraming.WriteAsync(session, new RekeyInit { M1 = Convert.ToBase64String(initiator.Message1) }, ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(400);
        try
        {
            while (true)
            {
                var msg = await ControlFraming.ReadAsync(session, timeout.Token);
                if (msg is PeerJoined or PeerLeft)
                {
                    continue; // directory broadcasts interleave
                }

                var ok = Assert.IsType<RekeyOk>(msg);
                var keys = initiator.Complete(Convert.FromBase64String(ok.M2)).ForInitiator();
                session.SwitchReceiveKey(keys.Tcp.Recv);
                await session.SwitchSendKeyAsync(keys.Tcp.Send, ct);
                return true;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false; // silent refusal — the budget ignored it, the session was not touched
        }
    }

    private static async Task PingPongAsync(ControlSession session, CancellationToken ct)
    {
        await ControlFraming.WriteAsync(session, new ControlPing(), ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (true)
        {
            var msg = await ControlFraming.ReadAsync(session, timeout.Token);
            if (msg is PeerJoined or PeerLeft)
            {
                continue;
            }

            Assert.IsType<ControlPong>(msg);
            return;
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Rekey_Spam_Is_Refused_While_The_Session_Stays_Live_On_Current_Keys()
    {
        await using var fx = MeshServerFixture.Create(floodGuard: RekeysPerMinute(1, burst: 3));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var (conn, reg, _, kp) = await ControlClient.RegisterAsync(fx, "rekeyer", cts.Token);
        Assert.NotNull(reg);
        var session = (ControlSession)conn.GetStream();

        // The burst absorbs three; the fourth is over budget — ignored, not closed.
        Assert.True(await TryRekeyAsync(session, kp, fx.ServerKey.Public, cts.Token));
        Assert.True(await TryRekeyAsync(session, kp, fx.ServerKey.Public, cts.Token));
        Assert.True(await TryRekeyAsync(session, kp, fx.ServerKey.Public, cts.Token));
        Assert.False(await TryRekeyAsync(session, kp, fx.ServerKey.Public, cts.Token));
        Assert.Equal(1, fx.Server.Flood.RekeyRefused);

        // The session is alive on the keys of the LAST ACCEPTED rekey: ping/pong seals and answers under them.
        await PingPongAsync(session, cts.Token);

        Assert.False(await TryRekeyAsync(session, kp, fx.ServerKey.Public, cts.Token));
        Assert.Equal(2, fx.Server.Flood.RekeyRefused);
        await PingPongAsync(session, cts.Token); // still alive after a second refusal
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_Default_Rekey_Budget_Absorbs_The_Burst_Then_Refuses()
    {
        // Spec #236: the --flood-guard flag is gone — production defaults are the only posture. The default per-session
        // rekey budget (burst 4) absorbs a legitimate burst and refuses the spam beyond it, keeping the session live.
        await using var fx = MeshServerFixture.Create();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var (conn, reg, _, kp) = await ControlClient.RegisterAsync(fx, "rekeyer-default", cts.Token);
        Assert.NotNull(reg);
        var session = (ControlSession)conn.GetStream();

        for (var i = 0; i < 4; i++)
        {
            Assert.True(await TryRekeyAsync(session, kp, fx.ServerKey.Public, cts.Token), $"rekey {i} must complete inside the default burst");
        }

        Assert.False(await TryRekeyAsync(session, kp, fx.ServerKey.Public, cts.Token)); // burst exhausted → ignored, not closed
        Assert.Equal(1, fx.Server.Flood.RekeyRefused);
    }
}
