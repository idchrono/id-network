using System.Net;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan #177 task 07, the Core half: the escape-refresh command shapes <see cref="MacNetConfig.RefreshEscapeCommands"/>
/// decides before any route(8) call runs — the converge commands read off real <c>route -n get default</c> output
/// (delete-then-add via the CURRENT physical gateway — never the poisoned server-IP lookup) and the leave-it-alone
/// answers. The route(8) / SCNetworkReachability calls themselves are macOS-only; the burst-debouncing and the host
/// wiring around them (Client.Core) stay in IdNet.Client.Core.Tests' MacEscapeRefreshTests. Spec #624: <see cref="MacNetConfig"/>
/// is <c>IdNet.Core</c> code, so these two moved here (ownership by where the code lives).</summary>
public class MacNetConfigRefreshEscapeTests
{
    // Real `route -n get default` shapes, indented exactly as route(8) prints them (the FM2 trim lesson: a leading-space match silently fails).
    private const string DefaultViaEn0 = "route to: default\ndestination: default\n         mask: default\n        gateway: 192.168.1.5\n      interface: en0\n";
    private const string DefaultViaUtun = "route to: default\ndestination: default\n         mask: default\n      interface: utun5\n";
    private const string DefaultNoIpv4Gateway = "route to: default\ndestination: default\n         mask: default\n        gateway: link#8\n      interface: en0\n"; // route(8) prints a scrape like this when the default has no IPv4 gateway to name

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Refresh_Converges_The_Escape_Onto_The_Current_Physical_Gateway_Delete_Then_Add()
    {
        var server = IPAddress.Parse("203.0.113.10");
        var cmds = MacNetConfig.RefreshEscapeCommands(DefaultViaEn0, server);

        Assert.Equal(
            [("route", "delete -host 203.0.113.10"), ("route", "add -host 203.0.113.10 192.168.1.5")],
            cmds); // delete BEFORE add: converge over any stale line, same idiom as AddDirectRoute
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Refresh_Leaves_The_Escape_Alone_When_The_Default_Route_Is_Not_A_Usable_Physical_Line()
    {
        var server = IPAddress.Parse("203.0.113.10");
        Assert.Empty(MacNetConfig.RefreshEscapeCommands(DefaultViaUtun, server)); // a utun answer would install the loop we are repairing
        Assert.Empty(MacNetConfig.RefreshEscapeCommands(DefaultNoIpv4Gateway, server)); // no IPv4 gateway to point at — the old line stays
        Assert.Empty(MacNetConfig.RefreshEscapeCommands("", server)); // no route fields at all
    }
}
