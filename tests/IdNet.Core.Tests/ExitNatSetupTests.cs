using IdNet.Core.Install;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>#279 (iptables jump, not goto), the setup half: <see cref="ExitNode.SetupNat"/> installs the POSTROUTING/FORWARD
/// rules as JUMPS (<c>-j</c>) — a goto never returns, so transit traffic missing IDNET/IDFWD would terminate on the built-in
/// policy and silently skip the rules other software appended after ours. Proved on the exact argv through a recording
/// <see cref="IProcessRunner"/>: no iptables is ever spawned from tests. Symmetry with <see cref="ExitNode.TeardownNat"/> is
/// asserted rule-for-rule: every rule setup adds, teardown deletes with the same verb pair.</summary>
public class ExitNatSetupCommandTests
{
    private sealed class RecordingRunner : IProcessRunner
    {
        public List<string> Calls { get; } = [];

        /// <summary>Exit code a rule-<c>-C</c> probe answers with: 0 = "the jump is already installed" (add skipped), 1 = fresh host.</summary>
        public int CheckAnswer { get; init; } = 1;

        public ProcessResult Run(string fileName, IReadOnlyList<string> args, string? standardInput = null)
        {
            var line = $"{fileName} {string.Join(' ', args)}";
            Calls.Add(line);
            return new ProcessResult(line.Contains(" -C ") ? CheckAnswer : 0, "", "");
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Setup_nat_installs_the_jumps_with_j_not_g()
    {
        if (!OperatingSystem.IsLinux())
        {
            return; // the spawn-shape contract is the Linux one, like the teardown class
        }

        var runner = new RecordingRunner();
        ExitNode.SetupNat(runner);

        Assert.Equal(
        [
            "sysctl -w net.ipv4.ip_forward=1",
            "iptables -t nat -N IDNET",
            "iptables -t nat -F IDNET",
            $"iptables -t nat -A IDNET -s {ExitNode.OverlaySpace} -j MASQUERADE",
            "iptables -t nat -D POSTROUTING -g IDNET",
            "iptables -t nat -C POSTROUTING -j IDNET",
            "iptables -t nat -A POSTROUTING -j IDNET",
            "iptables -N IDFWD",
            "iptables -F IDFWD",
            $"iptables -A IDFWD -s {ExitNode.OverlaySpace} -j ACCEPT",
            $"iptables -A IDFWD -d {ExitNode.OverlaySpace} -m conntrack --ctstate RELATED,ESTABLISHED -j ACCEPT",
            "iptables -D FORWARD -g IDFWD",
            "iptables -C FORWARD -j IDFWD",
            "iptables -A FORWARD -j IDFWD",
        ], runner.Calls);
        Assert.DoesNotContain(runner.Calls, c => c.Contains(" -A ") && c.Contains(" -g ")); // a goto is never installed — setup only deletes the -g rules released builds left behind (they would terminate the chain)
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Setup_nat_skips_the_adds_when_both_jumps_are_already_installed()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var runner = new RecordingRunner { CheckAnswer = 0 };
        ExitNode.SetupNat(runner);

        Assert.DoesNotContain("iptables -t nat -A POSTROUTING -j IDNET", runner.Calls);
        Assert.DoesNotContain("iptables -A FORWARD -j IDFWD", runner.Calls); // idempotent re-converge: chains refilled, jumps not stacked
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Teardown_deletes_exactly_what_setup_added()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var added = new RecordingRunner();
        ExitNode.SetupNat(added);
        var setupAdds = added.Calls.Where(c => c.Contains(" -A POSTROUTING ") || c.Contains(" -A FORWARD ")).ToList();
        Assert.Equal(2, setupAdds.Count); // the two jump rules — the setup↔teardown pair this asserts on

        foreach (var add in setupAdds)
        {
            var delete = add.Replace(" -A ", " -D ");
            Assert.Contains(delete, ExitNode.TeardownNatCommands().Select(c => $"{c.Tool} {c.Arguments}")); // same rule, jump verb on both ends
        }
    }
}
