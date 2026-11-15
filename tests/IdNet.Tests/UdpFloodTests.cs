using System.Net;
using System.Net.Sockets;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Protocol;
using Xunit;

namespace IdNet.Tests;

/// <summary>The UDP trial-decryption gate (plan server-admission-hardening #213 AC 4): a datagram from an endpoint that maps
/// to no session forces the trial loop (one AEAD open per active session) — the gate budgets the MISS path per source address
/// (fresh ports of one host share the bucket) plus globally, dropping over-budget datagrams before any trial and never
/// answering. The hot mapping of honest members never consults a bucket.</summary>
public class UdpFloodTests
{
    private const string FloodSource = "127.0.0.2";

    private static FloodGuardOptions TrialsBurstFive() => new()
    {
        UdpTrialsPerSecondPerSource = 0.001, // burst only
        UdpTrialsBurstPerSource = 5,
        UdpTrialsPerSecondGlobal = 100000,
        UdpTrialsBurstGlobal = 1000000, // the global bucket must not bite here — only the per-source one can
    };

    private static async Task<byte[]?> ReceiveWithinAsync(UdpClient sock, TimeSpan wait, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(wait);
        try { return (await sock.ReceiveAsync(timeout.Token)).Buffer; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
    }

    [Fact]
    public async Task Spray_From_Fresh_Ports_Of_One_Source_Is_Guarded_Before_The_Trial_Honest_Member_Keeps_Working()
    {
        await using var fx = MeshServerFixture.Create(floodGuard: TrialsBurstFive());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));

        // An honest member on the default loopback: register, then a first WhoAmI (one cold trial) answered and hot-mapped.
        var (conn, reg, _, kp) = await ControlClient.RegisterAsync(fx, "honest-udp", cts.Token);
        Assert.NotNull(reg);
        using var sock = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var ep = new IPEndPoint(IPAddress.Loopback, fx.Server.UdpPort);
        await sock.SendAsync(conn.SealDatagram(UdpType.WhoAmI, kp.Id, [], []), ep, cts.Token); // a fresh seal each time — the session's replay window drops identical datagrams
        var reply = await ReceiveWithinAsync(sock, TimeSpan.FromSeconds(3), cts.Token);
        Assert.NotNull(reply);
        Assert.True(conn.TryOpenDatagram(reply!, out var env), "the WhoAmIResp must open under the member's own session");
        Assert.Equal(UdpType.WhoAmIResp, env.Type);
        Assert.Equal(0L, fx.Server.Flood.UdpTrialGuarded);

        // Spray 40 garbage datagrams from 40 fresh ports of ONE source: five consume the trial burst, 35 are guarded —
        // dropped before the trial loop, zero bytes answered.
        byte[] garbage = [.. Enumerable.Repeat<byte>(0xA5, 32)];
        for (var i = 0; i < 40; i++)
        {
            using var flood = new UdpClient(new IPEndPoint(IPAddress.Parse(FloodSource), 0));
            await flood.SendAsync(garbage, ep, cts.Token);
        }

        await ControlClient.WaitUntilAsync(() => fx.Server.Flood.UdpTrialGuarded >= 35, cts.Token);

        // The honest hot path is untouched by the spray: WhoAmI answers again without consuming any budget.
        await sock.SendAsync(conn.SealDatagram(UdpType.WhoAmI, kp.Id, [], []), ep, cts.Token);
        var reply2 = await ReceiveWithinAsync(sock, TimeSpan.FromSeconds(3), cts.Token);
        Assert.NotNull(reply2);
        Assert.True(conn.TryOpenDatagram(reply2!, out var env2)); // hot mapping answered it — no bucket consulted (AC 4)
        var guardedNow = fx.Server.Flood.UdpTrialGuarded;
        Assert.True(guardedNow is >= 35 and <= 40, $"guarded={guardedNow} (expected the 35 over-burst sprays, got {guardedNow})");

        conn.Dispose();
    }

    [Fact]
    public async Task Flood_Guard_Off_Nothing_Is_Guarded()
    {
        await using var fx = MeshServerFixture.Create(floodGuard: new FloodGuardOptions { Enabled = false });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ep = new IPEndPoint(IPAddress.Loopback, fx.Server.UdpPort);

        byte[] garbage = [.. Enumerable.Repeat<byte>(0xA5, 32)];
        for (var i = 0; i < 40; i++)
        {
            using var flood = new UdpClient(new IPEndPoint(IPAddress.Parse(FloodSource), 0));
            await flood.SendAsync(garbage, ep, cts.Token);
        }

        await Task.Delay(200, cts.Token); // give the loop time to have processed every datagram
        Assert.Equal(0L, fx.Server.Flood.UdpTrialGuarded); // with the guard off the miss path runs unthrottled, as before #213
    }
}
