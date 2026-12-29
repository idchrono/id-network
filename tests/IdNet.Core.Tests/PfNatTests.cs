using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>The pure data of the macOS exit-node NAT block (NAT line, pass rule, marker block, anchor plan) — asserted
/// exactly like PfDnsRedirectTests asserts its twin, plus the anchor the install path loads (issue #254) and the one-time
/// legacy strip removal performs. Execution needs root + a Mac and is not exercised here; the anchor load/verify path
/// itself is driven off-host in <see cref="PfAnchorTests"/>.</summary>
public class PfNatTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void NatLine_Rewrites_Overlay_Sources_To_The_Wans_Own_Address()
    {
        // The pf form of MASQUERADE: sources in the CGNAT overlay block leave as the WAN's own address.
        Assert.Equal("nat on {en0} inet from 100.64.0.0/10 to any -> (en0)", PfNat.NatLine("en0"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void PassRule_Is_Stateful_And_Outbound_Only()
    {
        // New connections overlay→out; replies ride the created states, so inbound-initiated flows into the mesh are never opened.
        Assert.Equal("pass quick inet from 100.64.0.0/10 to any keep state", PfNat.PassLine());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Block_Is_Marker_Delimited_Around_The_Rules()
    {
        var block = PfNat.Block("en7");
        Assert.StartsWith(PfNat.MarkerBegin + "\n", block);
        Assert.Contains("nat on {en7} inet from 100.64.0.0/10 to any -> (en7)", block);
        Assert.EndsWith(PfNat.MarkerEnd + "\n", block);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Strip_Removes_Only_Our_Block_And_Touches_Nothing_Else()
    {
        var with = "set skip on lo0\n" + PfNat.Block("en0") + "scrub in all\n";
        Assert.Equal("set skip on lo0\nscrub in all\n", PfNat.StripBlock(with));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Strip_Leaves_The_Dns_Redirect_Block_Untouched()
    {
        // The two marker pairs coexist in one file: stripping the exit-node block must leave the DNS-redirect pair byte-for-byte.
        var with = "set skip on lo0\n" + PfDnsRedirect.Block(15353) + PfNat.Block("en0") + "scrub in all\n";
        Assert.Equal("set skip on lo0\n" + PfDnsRedirect.Block(15353) + "scrub in all\n", PfNat.StripBlock(with));

        // And the reverse: the DNS-redirect strip leaves our NAT block alone.
        var other = "set skip on lo0\n" + PfNat.Block("en0") + PfDnsRedirect.Block(15353) + "scrub in all\n";
        Assert.Equal("set skip on lo0\n" + PfNat.Block("en0") + "scrub in all\n", PfDnsRedirect.StripBlock(other));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Strip_Is_A_No_Op_Without_Markers()
    {
        const string user = "set skip on lo0\nscrub in all\n";
        Assert.Equal(user, PfNat.StripBlock(user));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // issue #254: the install path plans an anchor load — the host's /etc/pf.conf is never written or reloaded
    public void Plan_ReturnsTheNatAnchor_AndTheVerbatimNatBlock()
    {
        var (anchor, rules, signatures) = PfNat.Plan("en0");
        Assert.Equal(PfAnchor.NatName, anchor); // the dedicated translation child of Apple's wildcard, never /etc/pf.conf
        Assert.Equal(PfNat.Block("en0"), rules); // a rule block for the anchor, not a whole-file body
        Assert.DoesNotContain(PfDnsRedirect.PfConfPath, rules, StringComparison.Ordinal);

        // -s nat must carry the pool target, -s rules the pass source; the helper verifies both captures.
        Assert.Equal(new[] { "-> (en0)", "from 100.64.0.0/10" }, signatures);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // issue #254: Remove flushes only the NAT anchor, then strips only its own legacy marker block, once
    public void RemoveWith_FlushesTheNatAnchor_AndStripsOnlyTheLegacyNatBlock()
    {
        var path = Path.Combine(Path.GetTempPath(), "pf-legacy-nat-" + Guid.NewGuid().ToString("N"));
        try
        {
            var dns = PfDnsRedirect.Block(15353);
            File.WriteAllText(path, "set skip on lo0\n" + dns + PfNat.Block("en0") + "pass out all\n");
            var calls = new List<string>();
            void Run(string command, string args) => calls.Add($"{command} {args}");

            PfNat.RemoveWith(path, Run, Run);

            // Flush first (the running ruleset must drop our translation), then reload only because the strip changed the file.
            Assert.Equal([$"pfctl {PfAnchor.FlushArgs(PfAnchor.NatName)}", $"pfctl -f {path}"], calls);
            Assert.Equal("set skip on lo0\n" + dns + "pass out all\n", File.ReadAllText(path)); // the sibling pair stays byte-for-byte

            calls.Clear();
            PfNat.RemoveWith(path, Run, Run); // a second crash drain has nothing of ours left
            Assert.Equal([$"pfctl {PfAnchor.FlushArgs(PfAnchor.NatName)}"], calls); // flush again, but never reload an untouched file
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Overlay_Space_Matches_The_Linux_Exit_Node_Range()
    {
        // Both platforms must NAT the same CGNAT block or non-default networks (100.65.x.0/24) would silently fail to exit through one but not the other.
        Assert.Equal(ExitNode.OverlaySpace, PfNat.OverlaySpace);
    }
}
