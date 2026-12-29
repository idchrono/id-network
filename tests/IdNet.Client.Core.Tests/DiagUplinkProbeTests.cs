using System.Net;
using System.Net.Sockets;
using IdNet.Client.Diagnostics;
using IdNet.Client.Diagnostics.Checks;
using IdNet.Client.Platform;
using IdNet.Client.Tunnel;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan #177 task 03: the uplink fact — does this machine have a default route at all — as the pure parsers read
/// it (real-format fixtures) and as <c>server-tcp</c> phrases it: an unreachable server with NO default route is a down
/// network (reconnect when it is back), NOT the FM2 self-DoS; with a default route (or without an answer) the traditional
/// FM2 hint stands byte-for-byte, it is UI copy.</summary>
public class DiagUplinkProbeTests
{
    // ---- pure parsers ------------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void MacParser_RouteGetDefault_AnswerWithFields_HasDefaultRoute()
    {
        // Verbatim shape of `route -n get default` on macOS 26 — right-aligned keys, values to be trimmed on BOTH sides.
        const string output = """
               route to: default
            destination: default
                   mask: default
                gateway: 192.168.1.1
              interface: en0
             if_address: 192.168.1.42
            use size: 176   MTU: 1500  expire: -1
             flags: <DONE,REJECT,STATIC>

            """;
        Assert.True(MacProbe.HasDefaultRoute(output));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void MacParser_RouteGetDefault_FieldlessAnswer_HasNoDefaultRoute()
        => Assert.False(MacProbe.HasDefaultRoute("route: writing to routing socket: not possible\n"));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void LinuxParser_IpRouteShowDefault_NonEmptyAndEmpty()
    {
        Assert.True(LinuxProbe.HasDefaultRoute("default via 192.168.1.1 dev wlan0 proto dhcp src 192.168.1.42 metric 600\n"));
        Assert.False(LinuxProbe.HasDefaultRoute(""));
        Assert.False(LinuxProbe.HasDefaultRoute("  \n"));
    }

    // ---- server-tcp verdicts -----------------------------------------------------------------------------------------

    private const string Fm2Hint = "no route to the server — check local connectivity and any firewall dropping the control port; if it worked before full-tunnel was enabled, see FM2 (self-DoS: the tunnel swallowing its own control traffic)";

    private static DiagContext Ctx(SocketError error, bool? uplink) => new()
    {
        ServerEndpoint = new Uri("http://203.0.113.10:7443"),
        TcpProbe = (_, _, _, _) => Task.FromException<double>(new SocketException((int)error)),
        Platform = uplink is null ? null : new UplinkFake(uplink),
    };

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task ServerTcp_NetworkUnreachable_NoDefaultRoute_NamesTheDeadUplinkNotFm2()
    {
        var result = await new ServerTcpCheck().RunAsync(Ctx(SocketError.NetworkUnreachable, uplink: false), CancellationToken.None);

        Assert.Equal(DiagStatus.Fail, result.Status);
        Assert.Contains("no default route", result.Hint);
        Assert.DoesNotContain("self-DoS", result.Hint); // the tunnel is NOT accused while the machine has no route at all
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task ServerTcp_NetworkUnreachable_DefaultRouteExists_KeepsTheFm2HintByteForByte()
    {
        var result = await new ServerTcpCheck().RunAsync(Ctx(SocketError.NetworkUnreachable, uplink: true), CancellationToken.None);

        Assert.Equal(DiagStatus.Fail, result.Status);
        Assert.Equal(Fm2Hint, result.Hint);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task ServerTcp_NetworkUnreachable_WithoutUplinkAnswer_KeepsTheFm2Hint()
    {
        var result = await new ServerTcpCheck().RunAsync(Ctx(SocketError.HostUnreachable, uplink: null), CancellationToken.None);

        Assert.Equal(Fm2Hint, result.Hint); // no platform answer → the traditional generic guidance, never a guess
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task ServerTcp_TimedOutWithDeadUplink_StaysOnTheFm2Arm()
    {
        // #177 refines ENETUNREACH/EHOSTUNREACH only: a TIMEOUT already presumes a route (nothing replies), so its text is untouched.
        var result = await new ServerTcpCheck().RunAsync(Ctx(SocketError.TimedOut, uplink: false), CancellationToken.None);

        Assert.Equal(Fm2Hint, result.Hint);
    }

    /// <summary>A scripted probe seam: only the uplink fact matters here, everything else is the fake's honest silence.</summary>
    private sealed class UplinkFake(bool? uplink) : IClientDiagnostics
    {
        public string Name => "TestOS";
        public DiagProbeResult TunProbe() => new(true, "not this class's subject");
        public DiagProbeResult RoutingProbe(TunnelRouting? active) => new(true, "not this class's subject");
        public LeakGuardObserved? LeakGuardProbe(GuardPolicy? expected) => null;
        public bool? HasDefaultRoute() => uplink;
    }
}
