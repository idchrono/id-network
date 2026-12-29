using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>The guard's install command list (plan dns-doh-failover-cache AC12): the provider-route union reaches the
/// guard — exactly one DoH ACCEPT per address, so both providers stay reachable under an armed guard. Spec #624:
/// <see cref="LeakGuard.InstallCommands"/> is <c>IdNet.Core</c> code, so the test moved here from
/// DiagChecksLeakGuardTests (ownership by where the code lives) — the doctor's verdict-table coverage stays there.</summary>
public class LeakGuardInstallCommandsTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Guard_Commands_Expose_Exactly_One_Accept_Per_Provider_Address()
    {
        var union = new[] { "192.0.2.1", "192.0.2.8", "198.51.100.9" }; // provider A's two pins + provider B's re-pinned one
        var cmds = LeakGuard.InstallCommands(new GuardPolicy("idnet0", ["203.0.113.9"], 7098, 7099, union, []));
        foreach (var ip in union)
        {
            Assert.Single(cmds, c => c.Contains($"-d {ip} -p tcp --dport 443 -j ACCEPT"));
        }
    }
}
