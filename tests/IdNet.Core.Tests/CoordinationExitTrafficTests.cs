using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #329 item 2: exit-traffic accounting is hit concurrently for the SAME {client}:{exit} key in
/// production — the UDP relay loop adds the client→exit bytes while that exit node's (or the client's) data-link loop
/// adds the exit→client bytes on the very same counter entry. The old <c>GetOrAdd</c> + re-write read-modify-write
/// raced and lost counts; every concurrent increment must land.</summary>
public class CoordinationExitTrafficTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Concurrent_Accounting_On_One_Exit_Key_Accumulates_Without_Loss()
    {
        await using var fx = MeshServerFixture.Create();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // Two registered members — a plain client and an APPROVED gateway claiming the role: the pairing
        // AccountExitTraffic keys off (dst.IsGateway / src.IsGateway, plan #213 effective role).
        var (cfgA, kpA) = fx.Mint("exit-stress-client");
        var (cfgG, kpG) = fx.Mint("exit-stress-gw");
        fx.Clients.SetApprovedGateway(cfgG.ClientId!, true);
        var connA = await ControlClient.RawRegisterAsync(fx.Server, kpA, Convert.FromHexString(cfgA.ServerPubHex), cfgA.Network, "exit-stress-client", cts.Token);
        var connG = await ControlClient.RawRegisterAsync(fx.Server, kpG, Convert.FromHexString(cfgG.ServerPubHex), cfgG.Network, "exit-stress-gw", cts.Token, gateway: true);
        Assert.Null(connA.Rej);
        Assert.Null(connG.Rej);

        // Drive the seam exactly as the two relay paths do, concurrently on the same key: half the tasks relay
        // client→exit (TxBytes on "{client}:{exit}"), half exit→client (RxBytes on that SAME entry).
        const int Threads = 8, Rounds = 500, Bytes = 37;
        var tasks = new List<Task>(Threads * 2);
        for (var t = 0; t < Threads; t++)
        {
            tasks.Add(Task.Run(() =>
            {
                for (var i = 0; i < Rounds; i++)
                {
                    fx.Server.AccountExitTraffic(kpA.Id, kpG.Id, Bytes);
                }
            }));
            tasks.Add(Task.Run(() =>
            {
                for (var i = 0; i < Rounds; i++)
                {
                    fx.Server.AccountExitTraffic(kpG.Id, kpA.Id, Bytes);
                }
            }));
        }

        await Task.WhenAll(tasks);

        var pairs = fx.Server.GetExitTrafficForClient(Identity.Display(kpA.Id)); // the same snapshot the Devices column reads
        var exitHex = Identity.Display(kpG.Id);
        Assert.Equal((long)Threads * Rounds * Bytes, pairs[exitHex].TxBytes); // total == total bytes relayed, nothing lost to the race
        Assert.Equal((long)Threads * Rounds * Bytes, pairs[exitHex].RxBytes);

        connA.Conn.Dispose();
        connG.Conn.Dispose();
    }
}
