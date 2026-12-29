using System.Net;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan #177 task 08: the Windows escape-refresh decision as pure row computation over a fixture forward table —
/// the exact shapes a handover leaves behind (tun /1 halves, an escape /32 still pointing at the DEAD gateway's adapter,
/// the physical 0.0.0.0/0 now owned by a different adapter). The re-carve target must be the real default's egress — the
/// /1 split never moves it — and the already-current answer must be NO-OP, because that is what terminates the route-change
/// notification loop our own re-carving opens. iphlpapi itself is host-only (PROGRESS manual battery); the debounce + host
/// wiring the shared 07 tests pin apply verbatim here (NetworkChangeDebounce + ClientHost.WireNetworkChanges).</summary>
public class WinEscapeRefreshTests
{
    private static readonly IPAddress Server = IPAddress.Parse("203.0.113.10");
    private static readonly IPAddress Any = IPAddress.Any;
    private const ulong TunLuid = 0xA1;
    private const ulong OldPhysLuid = 0xB1;
    private const ulong NewPhysLuid = 0xC2;

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Handover_Table_Re_Carves_The_Escape_Onto_The_New_Physical_Default()
    {
        var plan = WinNetConfig.RefreshEscapePlan(
        [
            new(Any, 1, Any, TunLuid, 1), // the /1 halves — prefix 1, never candidates for the default
            new(IPAddress.Parse("128.0.0.0"), 1, Any, TunLuid, 1),
            new(Server, 32, IPAddress.Parse("192.168.1.5"), OldPhysLuid, 5), // the stale escape: old gateway, dead adapter
            new(Any, 0, IPAddress.Parse("10.20.0.1"), NewPhysLuid, 25), // the CURRENT physical default (the /1 split never touched it)
            new(Any, 0, IPAddress.Parse("172.16.0.1"), 0xE4, 100), // a worse-metric second default — not the one Windows uses
            new(Any, 0, Any, 0xD3, 5), // gateway-less /0 (a directly-connected stub): not an egress
        ], Server);

        Assert.Equal((IPAddress.Parse("10.20.0.1"), NewPhysLuid), plan); // re-carve onto the real default's egress (delete of the stale /32 goes with it — caller walks the same snapshot)
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Already_Current_Escape_Answers_No_Op_The_Loop_Terminator()
    {
        var plan = WinNetConfig.RefreshEscapePlan(
        [
            new(Any, 1, Any, TunLuid, 1),
            new(Server, 32, IPAddress.Parse("10.20.0.1"), NewPhysLuid, 5), // escape already rides the current default
            new(Any, 0, IPAddress.Parse("10.20.0.1"), NewPhysLuid, 25),
        ], Server);

        Assert.Null(plan); // our own re-carve fires this same notifier — the no-op is where that loop ends
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Swallowed_Escape_Re_Carves_The_FM2_Heal()
    {
        var plan = WinNetConfig.RefreshEscapePlan( // the escape row is GONE — traffic to the server rides the /1 into the tunnel
        [
            new(Any, 1, Any, TunLuid, 1),
            new(IPAddress.Parse("128.0.0.0"), 1, Any, TunLuid, 1),
            new(Any, 0, IPAddress.Parse("10.20.0.1"), NewPhysLuid, 25),
        ], Server);

        Assert.Equal((IPAddress.Parse("10.20.0.1"), NewPhysLuid), plan);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void No_Physical_Default_Yet_Leaves_The_Line_Alone()
    {
        var plan = WinNetConfig.RefreshEscapePlan( // mid-handover: nothing with a real next hop exists
        [
            new(Any, 1, Any, TunLuid, 1),
            new(Server, 32, IPAddress.Parse("192.168.1.5"), OldPhysLuid, 5),
        ], Server);

        Assert.Null(plan); // rewriting onto nothing would delete a line that may still work; the next event retries
    }
}
