using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan leak-guard-desktop task 03, reshaped by issue #254: the macOS guard's pure pf block — the allow-list
/// exactly, passes before the catch-all block (pf is first-match), coexistence with the sibling marker pairs
/// byte-for-byte, and the anchor plan the install path loads and verifies (name, rule body, kernel signatures). No
/// pfctl and no /etc/pf.conf — the anchor path itself is driven in <see cref="PfAnchorTests"/>.</summary>
public class LeakGuardMacTests
{
    private static GuardPolicy Policy(string? tun = "utun5", bool v6 = true) => new(
        tun,
        ["203.0.113.9", "2001:db8::9"],
        ControlTcpPort: 7777,
        ControlUdpPort: 7778,
        DoHAddresses: ["185.12.64.1"],
        LanCidrs: ["192.168.1.0/24", "fd00:beef::/64"],
        IncludeIpv6: v6);

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Block_IsExactlyTheAllowList_PassesBeforeTheCatchAllBlock()
    {
        Assert.Equal(
            PfLeakGuard.MarkerBegin + "\n" +
            "table <idnetguard> const { 203.0.113.9, 2001:db8::9 }\n" +
            "table <idnetguard_doh> const { 185.12.64.1 }\n" +
            "table <idnetguard_carve>\n" + // spec #373: the carve-out RUNTIME table — declared EMPTY (no const: pfctl -T add/delete owns its membership)
            "pass in quick all keep state\n" + // INPUT untouched; reply traffic rides these states
            "pass out quick on lo0 keep state\n" +
            "pass out quick on utun5 keep state\n" + // the session's own path
            "pass out quick inet from any to 192.168.1.0/24 keep state\n" +
            "pass out quick inet6 from any to fd00:beef::/64 keep state\n" +
            "pass out quick inet from any to 255.255.255.255/32 keep state\n" +
            "pass out quick inet from any to 224.0.0.0/4 keep state\n" +
            "pass out quick inet6 from any to fe80::/10 keep state\n" +
            "pass out quick inet6 from any to ff00::/8 keep state\n" +
            "pass out quick proto tcp from any to <idnetguard> port 7777 keep state\n" +
            "pass out quick proto udp from any to <idnetguard> port 7778 keep state\n" +
            "pass out quick proto tcp from any to <idnetguard_doh> port 443 keep state\n" +
            "pass out quick inet from any to <idnetguard_carve> keep state\n" + // spec #373: the router's per-destination DIRECT allows, right before the catch-all
            "pass out quick inet6 from any to <idnetguard_carve> keep state\n" +
            "block drop out quick all\n" + // everything else: the internet is NOT reachable while the guard stands
            PfLeakGuard.MarkerEnd + "\n",
            PfLeakGuard.Block(Policy()));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Block_WithoutSessionOrV6_SkipsTunLineAndEveryV6Rule()
    {
        var block = PfLeakGuard.Block(Policy(tun: null, v6: false));
        Assert.DoesNotContain("on utun", block);
        Assert.DoesNotContain("inet6", block);
        Assert.DoesNotContain("2001:db8::9", block); // v6 addresses never enter the v6-less tables
        Assert.DoesNotContain("fd00:beef", block);
        Assert.Contains("table <idnetguard> const { 203.0.113.9 }", block);
        Assert.Contains("table <idnetguard_carve>", block); // spec #373: the carve-out table is v4-agnostic — declared either way
        Assert.Contains("pass out quick inet from any to <idnetguard_carve> keep state", block); // …and its v4 pass stands with the block
        Assert.DoesNotContain("pass out quick inet6 from any to <idnetguard_carve>", block); // but the v6 twin follows the v6 gate
        Assert.Contains("block drop out quick all", block); // the block is unconditional — that IS the feature
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Strip_LeavesSiblingMarkerPairsByteIdentical()
    {
        var guard = PfLeakGuard.Block(Policy());
        var dns = PfDnsRedirect.Block(15353);
        var nat = PfNat.Block("en0");
        var with = "set skip on lo0\n" + dns + guard + nat + "scrub in all\n";
        Assert.Equal("set skip on lo0\n" + dns + nat + "scrub in all\n", PfLeakGuard.StripBlock(with));

        // …and the siblings' own strips never eat OUR pair (each touches only its own markers).
        Assert.Contains(guard, PfDnsRedirect.StripBlock(with));
        Assert.Contains(guard, PfNat.StripBlock(with));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Plan_ReturnsTheGuardAnchor_ItsBlock_AndTheKernelSignatures()
    {
        var policy = Policy();
        var (anchor, rules, signatures) = PfLeakGuard.Plan(policy);
        Assert.Equal(PfAnchor.GuardName, anchor); // the child of Apple's filter wildcard, never /etc/pf.conf
        Assert.Equal(PfLeakGuard.Block(policy), rules); // loaded verbatim — comments and the const tables included
        Assert.Contains("block drop out quick", signatures); // markers/tables do not survive into the kernel ruleset — fragments do
        Assert.Contains("pass in quick all", signatures);
        Assert.Contains("pass out quick on lo0", signatures);
        Assert.Contains("on utun5", signatures);

        // Regression: the pf ruleset optimizer folds the destination CIDR passes (including the broadcast allow) into an
        // automatic table when enough of them overlap — the signatures must keep matching that optimized read-back.
        const string optimized = """
            pass out quick inet6 from any to fdb2:2c26:f4e4::/64 flags S/SA keep state
            pass out quick inet6 from any to fe80::/10 flags S/SA keep state
            pass out quick on lo0 all flags S/SA keep state
            pass out quick on utun5 all flags S/SA keep state
            pass out quick inet from any to <__automatic_520c54e0_0> flags S/SA keep state
            pass in quick all flags S/SA keep state
            pass out quick proto tcp from any to <idnetguard> port = 7777 flags S/SA keep state
            block drop out quick all
            """;
        Assert.True(PfAnchor.Verify(optimized, PfLeakGuard.GuardSignatures(Policy())));
        Assert.False(PfAnchor.Verify(optimized.Replace("block drop out quick all", ""), PfLeakGuard.GuardSignatures(Policy())));

        var (_, _, withoutSession) = PfLeakGuard.Plan(Policy(tun: null));
        Assert.Contains("block drop out quick", withoutSession);
        Assert.DoesNotContain(withoutSession, signature => signature.StartsWith("on ", StringComparison.Ordinal)); // no tunnel → nothing to require
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void RemoveWith_FlushesTheAnchor_AndStripsOnlyTheLegacyGuardBlock()
    {
        var path = Path.Combine(Path.GetTempPath(), "pf-legacy-" + Guid.NewGuid().ToString("N"));
        try
        {
            var dns = PfDnsRedirect.Block(15353);
            File.WriteAllText(path, "set skip on lo0\n" + dns + PfLeakGuard.Block(Policy()) + "pass out all\n");
            var calls = new List<string>();
            void Run(string command, string args) => calls.Add($"{command} {args}");

            Assert.True(PfLeakGuard.RemoveWith(path, Run, Run, (_, _) => "")); // the read-back shows no deny — verified gone

            // Flush the anchor first (the running ruleset must drop our block), then the carve-out table (#373 — session-scoped
            // router state emptied with the block), then reload only because the strip changed the file.
            Assert.Equal(
                [
                    $"pfctl {PfAnchor.FlushArgs(PfAnchor.GuardName)}",
                    $"pfctl {PfLeakGuard.CarveTableFlushArgs}",
                    $"pfctl -f {path}",
                ],
                calls);
            Assert.Equal("set skip on lo0\n" + dns + "pass out all\n", File.ReadAllText(path)); // the sibling pair stays byte-for-byte

            calls.Clear();
            Assert.True(PfLeakGuard.RemoveWith(path, Run, Run, (_, _) => "")); // a second crash drain has nothing of ours left
            Assert.Equal( // flush again — anchor AND carve table — but never reload an untouched file
                [$"pfctl {PfAnchor.FlushArgs(PfAnchor.GuardName)}", $"pfctl {PfLeakGuard.CarveTableFlushArgs}"],
                calls);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void RemoveWith_Reads_The_Anchor_Back_And_Reports_Whether_The_Deny_Stands()
    {
        // Spec #349: "removed" is only claimed on the kernel proof — the anchor read-back after the flush must show
        // the catch-all deny ABSENT; a flush that did not lift the block reports false, never a silent success.
        var path = Path.Combine(Path.GetTempPath(), "pf-verify-" + Guid.NewGuid().ToString("N"));
        try
        {
            var calls = new List<string>();
            void Run(string command, string args) => calls.Add($"{command} {args}");

            var standing = "pass out quick on lo0 keep state\nblock drop out quick all\n"; // the kernel still shows the deny
            string Capture(string command, string args) { calls.Add($"{command} {args}"); return standing; }
            Assert.False(PfLeakGuard.RemoveWith(path, Run, Run, Capture));
            Assert.Equal(
                [
                    $"pfctl {PfAnchor.FlushArgs(PfAnchor.GuardName)}",
                    $"pfctl {PfLeakGuard.CarveTableFlushArgs}", // #373: the carve-out table empties with the block, before the read-back
                    $"pfctl {PfAnchor.ShowRulesArgs(PfAnchor.GuardName)}",
                ],
                calls); // the read-back is pinned: the guard's OWN anchor, -s rules — and the flushes ran first

            calls.Clear();
            Assert.True(PfLeakGuard.RemoveWith(path, Run, Run, (_, _) => "pass out quick on lo0 keep state\n")); // other rules, no deny: gone
            Assert.True(PfLeakGuard.RemoveWith(path, Run, Run, (_, _) => "")); // the empty anchor: gone
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void IsInstalled_OffMacOs_IsHonestFalse() => Assert.False(PfLeakGuard.IsInstalled()); // this host is Linux — the probe must not lie

    [Fact(Timeout = TestTimeouts.DefaultMs)] // plan dns-forwarding #135: one udp+tcp pass line per plain forwarder, before the catch-all block
    public void Block_PlainForwarders_GetBothProtocols()
    {
        var block = PfLeakGuard.Block(Policy() with { PlainDnsAddresses = [("192.168.1.1", 5300)] });
        var pass = "pass out quick proto { udp, tcp } from any to 192.168.1.1 port 5300 keep state";
        Assert.Contains(pass, block);
        Assert.True(block.IndexOf(pass, StringComparison.Ordinal) < block.IndexOf("block drop out quick all", StringComparison.Ordinal));
        Assert.Contains("pass out quick proto tcp from any to <idnetguard_doh> port 443 keep state", block); // the DoH shape is untouched beside it
    }
}
