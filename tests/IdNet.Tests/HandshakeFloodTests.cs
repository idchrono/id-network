using System.Net;
using System.Net.Sockets;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Protocol;
using Xunit;

namespace IdNet.Tests;

/// <summary>The IK-handshake budget (plan server-admission-hardening #213 AC 2): the noise responder pass (Elligator decode +
/// X25519 + AEAD) is gated per source BEFORE it runs — an over-budget m1 is refused with a close and zero bytes, while a
/// different loopback source registers normally. The accept bucket is sized generously here so only the handshake gate bites.</summary>
public class HandshakeFloodTests
{
    private const string FloodSource = "127.0.0.2";

    private static FloodGuardOptions HandshakeBurstThree() => new()
    {
        NewConnectionsPerSecondPerSource = 10000,
        NewConnectionsBurstPerSource = 10000,
        NewConnectionsPerSecondGlobal = 100000,
        NewConnectionsBurstGlobal = 100000,
        HandshakesPerSecondPerSource = 0.001, // burst only
        HandshakesBurstPerSource = 3,
    };

    /// <summary>One full register attempt from a bound source address. Returns the refusal when the server closed silently
    /// over budget (nothing read); a normal unknown-record refusal carries the reason instead.</summary>
    private static async Task<(Registered? Reg, RegisterRefusal? Rej)> RegisterFromAsync(string source, MeshServerFixture fx, ClientConfig cfg, KeyPair kp, CancellationToken ct)
    {
        var addr = IPAddress.Parse(source);
        var conn = new TcpClient(new IPEndPoint(addr, 0));
        try
        {
            await conn.ConnectAsync(IPAddress.Loopback, fx.Server.TcpPort, ct);
            var counted = new ReadCountingStream(conn.GetStream());
            var register = new Register
            {
                NodeIdHex = Identity.Display(kp.Id),
                PubKeyHex = kp.Public.ToHex(),
                Hostname = "attempt",
                Network = cfg.Network,
            };
            try
            {
                var (_, reply) = await ControlSession.ConnectAsync(counted, kp.Private, Convert.FromHexString(cfg.ServerPubHex), ControlFraming.Serialize(register), ct);
                return (ControlFraming.Deserialize(reply) as Registered, null);
            }
            catch (Exception e) when (e is EndOfStreamException or IOException)
            {
                return (null, new RegisterRefusal($"closed without answering m1 ({e.GetType().Name})", counted.BytesRead));
            }
        }
        finally
        {
            conn.Dispose();
        }
    }

    [Fact]
    public async Task M1_Flood_Beyond_The_Budget_Is_Refused_Before_The_DH_Work_Other_Sources_Keep_Working()
    {
        await using var fx = MeshServerFixture.Create(floodGuard: HandshakeBurstThree());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));

        // Six shaped m1s from one source: three consume the burst, three are refused before any crypto runs.
        var results = new List<(Registered? Reg, RegisterRefusal? Rej)>();
        for (var i = 0; i < 6; i++)
        {
            var (cfg, kp) = fx.Mint();
            results.Add(await RegisterFromAsync(FloodSource, fx, cfg, kp, cts.Token));
        }

        Assert.Equal(3, results.Count(r => r.Reg is not null));
        Assert.Equal(3, results.Count(r => r.Reg is null && r.Rej!.BytesReceived == 0 && r.Rej!.Reason.Contains("without answering")));
        Assert.Equal(3, fx.Server.Flood.HandshakeRefused);

        // An honest registration on a different source (fresh bucket: default loopback) is unaffected.
        var (cfgH, kpH) = fx.Mint();
        var (_, reg, rej) = await ControlClient.RawRegisterAsync(fx.Server, kpH, Convert.FromHexString(cfgH.ServerPubHex), cfgH.Network, "honest", cts.Token);
        Assert.NotNull(reg);
        Assert.Null(rej);
        Assert.Equal(3, fx.Server.Flood.HandshakeRefused); // the honest source did not touch the flood bucket either
    }

    [Fact]
    public async Task Flood_Guard_Off_Handshakes_All_Succeed()
    {
        await using var fx = MeshServerFixture.Create(floodGuard: new FloodGuardOptions { Enabled = false });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));

        for (var i = 0; i < 6; i++)
        {
            var (cfg, kp) = fx.Mint();
            var (reg, _) = await RegisterFromAsync(FloodSource, fx, cfg, kp, cts.Token);
            Assert.NotNull(reg); // every handshake completes — no budget consulted
        }

        Assert.Equal(0, fx.Server.Flood.HandshakeRefused);
    }
}
