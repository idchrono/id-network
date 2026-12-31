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

        /// <summary>Spec #639: the stdout the v6-uplink probe (<c>ip -6 route show default</c>) answers with — empty
        /// (the default) = a host without a v6 WAN, the clean-refusal case; a default-route line = the v6 half installs.</summary>
        public string V6DefaultRoute { get; init; } = "";

        public ProcessResult Run(string fileName, IReadOnlyList<string> args, string? standardInput = null)
        {
            var line = $"{fileName} {string.Join(' ', args)}";
            Calls.Add(line);
            if (line == "ip -6 route show default")
            {
                return new ProcessResult(0, V6DefaultRoute, ""); // the v6-uplink probe — its stdout is the verdict
            }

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
            "ip -6 route show default", // spec #639: the v6-uplink probe that gates the v6 half — empty stdout here, so the half is refused (see the v6 tests below)
        ], runner.Calls);
        Assert.DoesNotContain(runner.Calls, c => c.Contains(" -A ") && c.Contains(" -g ")); // a goto is never installed — setup only deletes the -g rules released builds left behind (they would terminate the chain)
    }

    // ---- spec #639: the exit role's v6 half — NATed when the host has a v6 WAN, refused cleanly when it does not ----

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Setup_nat_installs_the_v6_half_when_the_host_has_a_v6_uplink()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var runner = new RecordingRunner { V6DefaultRoute = "default via fe80::1 dev wan0 metric 1024 pref medium" };
        var refusal = ExitNode.SetupNat(runner);

        Assert.Null(refusal); // the v6 half installed — no refusal
        Assert.Equal(
        [
            "sysctl -w net.ipv6.conf.all.forwarding=1",
            "ip6tables -t nat -N IDNET6",
            "ip6tables -t nat -F IDNET6",
            $"ip6tables -t nat -A IDNET6 -s {ExitNode.OverlaySpaceV6} -j MASQUERADE",
            "ip6tables -t nat -C POSTROUTING -j IDNET6",
            "ip6tables -t nat -A POSTROUTING -j IDNET6",
            "ip6tables -N IDFWD6",
            "ip6tables -F IDFWD6",
            $"ip6tables -A IDFWD6 -s {ExitNode.OverlaySpaceV6} -j ACCEPT",
            $"ip6tables -A IDFWD6 -d {ExitNode.OverlaySpaceV6} -m conntrack --ctstate RELATED,ESTABLISHED -j ACCEPT",
            "ip6tables -C FORWARD -j IDFWD6",
            "ip6tables -A FORWARD -j IDFWD6",
        ], runner.Calls.Where(c => c.StartsWith("ip6tables") || c.Contains("ipv6")).ToList()); // the v6 half's exact argv, in order — the v4 shape above is unchanged
        Assert.Contains($"ip6tables -t nat -A IDNET6 -s {ExitNode.OverlaySpaceV6} -j MASQUERADE", runner.Calls); // mesh v6 egress NATs out the WAN
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Setup_nat_refuses_the_v6_half_with_a_named_reason_when_the_host_has_no_v6()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var runner = new RecordingRunner(); // empty probe stdout: no v6 WAN
        var refusal = ExitNode.SetupNat(runner);

        Assert.Equal(ExitNode.V6RefusedReason, refusal); // the NAMED reason — the operator-visible fact, not a silent skip
        Assert.DoesNotContain(runner.Calls, c => c.Contains("ip6tables")); // no half-installed v6 NAT: the v6 egress simply drops
        Assert.Contains("iptables -t nat -A IDNET -s 100.64.0.0/10 -j MASQUERADE", runner.Calls); // …while the v4 NAT and the mesh stand
        Assert.Contains("iptables -A FORWARD -j IDFWD", runner.Calls);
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

        var added = new RecordingRunner { V6DefaultRoute = "default via fe80::1 dev wan0 metric 1024 pref medium" }; // spec #639: the v6 half installs too — its jumps must delete with the same verb pair
        ExitNode.SetupNat(added);
        var setupAdds = added.Calls.Where(c => c.Contains(" -A POSTROUTING ") || c.Contains(" -A FORWARD ")).ToList();
        Assert.Equal(4, setupAdds.Count); // the two v4 jump rules + the two v6 twins (spec #639) — the setup↔teardown pair this asserts on

        foreach (var add in setupAdds)
        {
            var delete = add.Replace(" -A ", " -D ");
            Assert.Contains(delete, ExitNode.TeardownNatCommands().Select(c => $"{c.Tool} {c.Arguments}")); // same rule, jump verb on both ends
        }
    }
}
