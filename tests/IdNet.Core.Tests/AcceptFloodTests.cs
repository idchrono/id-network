using System.Net;
using System.Net.Sockets;
using IdNet.Core.Coordination;
using Xunit;

namespace IdNet.Tests;

/// <summary>The accept gate (plan server-admission-hardening #213 AC 1): a flood of new control connections from ONE source
/// beyond the per-source bucket is closed with zero bytes and zero handshake work, while a different source keeps working —
/// proven by binding test sockets to distinct loopback addresses (Linux answers on all of 127/8, so each address is its own
/// admission source). The global bucket is sized far above the test rates so only the per-source bucket can bite.</summary>
public class AcceptFloodTests
{
    private const string FloodSource = "127.0.0.2";

    /// <summary>Burst-only bucket per source: 3 tokens, effectively no refill.</summary>
    private static FloodGuardOptions BurstThreePerSource() => new()
    {
        NewConnectionsPerSecondPerSource = 0.001,
        NewConnectionsBurstPerSource = 3,
        NewConnectionsPerSecondGlobal = 10000,
        NewConnectionsBurstGlobal = 10000,
    };

    private static async Task<TcpClient> ConnectFromAsync(string source, int port)
    {
        var addr = IPAddress.Parse(source);
        var conn = new TcpClient(new IPEndPoint(addr, 0)); // bind the SOURCE address first: on Linux all of 127/8 answers, so each 127.0.0.x is its own admission source
        await conn.ConnectAsync(addr, port);
        return conn;
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Flood_Beyond_The_Per_Source_Budget_Is_Silently_Closed_Other_Sources_Keep_Working()
    {
        await using var fx = MeshServerFixture.Create(floodGuard: BurstThreePerSource());

        // The first three flood-source connections consume the burst (the handler then waits for their first frame).
        var held = new List<TcpClient>();
        for (var i = 0; i < 3; i++)
        {
            held.Add(await ConnectFromAsync(FloodSource, fx.Server.TcpPort));
        }

        // The next five are over budget: each is closed at once, without a handshake attempt — a silent refusal sent nothing.
        for (var i = 0; i < 5; i++)
        {
            var conn = await ConnectFromAsync(FloodSource, fx.Server.TcpPort);
            Assert.Equal(0, await ControlClient.ReadUntilClosedAsync(conn));
        }

        Assert.Equal(5, fx.Server.Flood.AcceptRefused);

        // An honest registration on a DIFFERENT source address (fresh bucket: the default loopback 127.0.0.1) is unaffected.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var (cfg, kp) = fx.Mint();
        var (_, reg, rej) = await ControlClient.RawRegisterAsync(fx.Server, kp, Convert.FromHexString(cfg.ServerPubHex), cfg.Network, "honest", cts.Token);
        Assert.NotNull(reg);
        Assert.Null(rej);

        foreach (var c in held)
        {
            c.Dispose();
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_Accept_Gate_Is_Unconditional_And_Refuses_Above_The_Default_Burst()
    {
        // Spec #236: the --flood-guard flag is gone — production defaults are the only posture. The default per-source
        // accept budget (burst 20, +5/s) must already bite a 30-connection hammer from ONE source…
        await using var fx = MeshServerFixture.Create();

        var held = new List<TcpClient>();
        for (var i = 0; i < 30; i++)
        {
            held.Add(await ConnectFromAsync(FloodSource, fx.Server.TcpPort));
        }

        try
        {
            await ControlClient.WaitUntilAsync(() => fx.Server.Flood.AcceptRefused >= 5, default, 10_000);
        }
        catch (TimeoutException)
        {
            Assert.Fail($"the default accept gate must refuse over-burst connections from one source (refused: {fx.Server.Flood.AcceptRefused})");
        }
        // …while an admitted connection stays open (the handler waits for its first frame) — refusal is selective, not a drop-everything switch.
        var timeout = await Assert.ThrowsAsync<TimeoutException>(() => ControlClient.ReadUntilClosedAsync(held[0], 300));
        Assert.Contains("kept the connection open", timeout.Message);

        foreach (var c in held)
        {
            c.Dispose();
        }
    }
}
