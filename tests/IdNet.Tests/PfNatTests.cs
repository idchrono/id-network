using System.Diagnostics;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>The pure data of the macOS exit-node NAT block (NAT line, pass rule, marker block, strip/build convergence) — asserted exactly like
/// PfDnsRedirectTests asserts its twin. Execution needs root + a Mac and is not exercised here; validating the built config costs no root and is
/// exercised on macOS with <c>pfctl -nf</c>.</summary>
public class PfNatTests
{
    // A synthetic stand-in for Apple's stock /etc/pf.conf (the shape PfDnsRedirectTests uses): the *-anchor lines are per-section anchor
    // invocations; only the top-level anchor line opens filtering. Never the real /etc/pf.conf.
    private const string AppleHead = "scrub-anchor \"com.apple/*\"\nnat-anchor \"com.apple/*\"\nrdr-anchor \"com.apple/*\"\ndummynet-anchor \"com.apple/*\"\n";
    private const string AppleTail = "anchor \"com.apple/*\"\nload anchor \"com.apple\" from \"/etc/pf.anchors/com.apple\"\n";
    [Fact]
    public void NatLine_Rewrites_Overlay_Sources_To_The_Wans_Own_Address()
    {
        // The pf form of MASQUERADE: sources in the CGNAT overlay block leave as the WAN's own address.
        Assert.Equal("nat on {en0} inet from 100.64.0.0/10 to any -> (en0)", PfNat.NatLine("en0"));
    }

    [Fact]
    public void PassRule_Is_Stateful_And_Outbound_Only()
    {
        // New connections overlay→out; replies ride the created states, so inbound-initiated flows into the mesh are never opened.
        Assert.Equal("pass quick inet from 100.64.0.0/10 to any keep state", PfNat.PassLine());
    }

    [Fact]
    public void Block_Is_Marker_Delimited_Around_The_Rules()
    {
        var block = PfNat.Block("en7");
        Assert.StartsWith(PfNat.MarkerBegin + "\n", block);
        Assert.Contains("nat on {en7} inet from 100.64.0.0/10 to any -> (en7)", block);
        Assert.EndsWith(PfNat.MarkerEnd + "\n", block);
    }

    [Fact]
    public void Strip_Removes_Only_Our_Block_And_Touches_Nothing_Else()
    {
        var with = "set skip on lo0\n" + PfNat.Block("en0") + "scrub in all\n";
        Assert.Equal("set skip on lo0\nscrub in all\n", PfNat.StripBlock(with));
    }

    [Fact]
    public void Strip_Leaves_The_Dns_Redirect_Block_Untouched()
    {
        // The two marker pairs coexist in one file: stripping the exit-node block must leave the DNS-redirect pair byte-for-byte.
        var with = "set skip on lo0\n" + PfDnsRedirect.Block(15353) + PfNat.Block("en0") + "scrub in all\n";
        Assert.Equal("set skip on lo0\n" + PfDnsRedirect.Block(15353) + "scrub in all\n", PfNat.StripBlock(with));

        // And the reverse: the DNS-redirect strip leaves our NAT block alone.
        var other = "set skip on lo0\n" + PfNat.Block("en0") + PfDnsRedirect.Block(15353) + "scrub in all\n";
        Assert.Equal("set skip on lo0\n" + PfNat.Block("en0") + "scrub in all\n", PfDnsRedirect.StripBlock(other));
    }

    [Fact]
    public void Strip_Is_A_No_Op_Without_Markers()
    {
        const string user = "set skip on lo0\nscrub in all\n";
        Assert.Equal(user, PfNat.StripBlock(user));
    }

    [Fact]
    public void Install_Content_Preserves_User_Rules_And_Converges_On_Reinstall()
    {
        const string user = "set skip on lo0\nscrub in all\n";
        var once = PfNat.BuildFileContent(user, "en0");
        Assert.StartsWith(user, once); // the user's rules survive, byte-for-byte...

        // Re-install over our own previous install (crash recovery / uplink change): one block, fresh content — no duplicates.
        var twice = PfNat.BuildFileContent(once, "en7");
        Assert.Equal(user + PfNat.Block("en7"), twice);
    }

    [Fact]
    public void Install_Content_Into_An_Empty_File_Is_Just_The_Block()
    {
        Assert.Equal(PfNat.Block("en0"), PfNat.BuildFileContent("", "en0"));
    }

    [Fact]
    public void Block_Goes_In_The_Translation_Section_Not_At_The_End_Of_An_Apple_Config()
    {
        // pf enforces options → normalization → queueing → translation (nat) → filtering: appended at EOF the whole file is refused
        // ("Rules must be in order") on macOS' default /etc/pf.conf — the block must land right before the top-level anchor line,
        // never inside the *-anchor lines above it (the exact equality below pins the slot).
        var built = PfNat.BuildFileContent(AppleHead + AppleTail, "en0");
        Assert.Equal(AppleHead + PfNat.Block("en0") + AppleTail, built); // Apple's options and tail survive byte-for-byte

        var again = PfNat.BuildFileContent(built, "en7"); // re-install over our own previous install: one block, same slot
        Assert.Equal(AppleHead + PfNat.Block("en7") + AppleTail, again);
        Assert.Equal(1, again.Split(PfNat.MarkerBegin).Length - 1);
    }

    [Fact]
    public void Build_Coexists_With_The_Dns_Redirect_Block_In_The_Translation_Section()
    {
        // A file with the DNS-redirect block installed, as PfDnsRedirect itself writes it: the NAT block must slot into the translation
        // section alongside it with the DNS pair untouched, and each strip must restore the other byte-for-byte.
        var dnsInstalled = PfDnsRedirect.BuildFileContent(AppleHead + AppleTail, 15353);
        var built = PfNat.BuildFileContent(dnsInstalled, "en0");
        Assert.Equal(AppleHead + PfDnsRedirect.Block(15353) + PfNat.Block("en0") + AppleTail, built);
        Assert.Equal(dnsInstalled, PfNat.StripBlock(built)); // removing the exit node restores the DNS-installed file byte-for-byte...
        Assert.Equal(AppleHead + PfNat.Block("en0") + AppleTail, PfDnsRedirect.StripBlock(built)); // ...and the reverse (strip side also in Strip_Leaves_The_Dns_Redirect_Block_Untouched)
    }

    [Fact]
    public void Pfctl_Accepts_The_Placed_Block_And_Rejects_The_Old_Append_At_Eof()
    {
        if (!OperatingSystem.IsMacOS()) { return; } // pfctl is macOS-only — off-macOS this returns early, keeping the suite green (guard as in SelfUpdateInstallTests)

        var (placed, placedOut) = ValidateWithPfctl(PfNat.BuildFileContent(AppleHead + AppleTail, "en0"));
        Assert.True(placed == 0, $"pf refused the shape we install: {placedOut}");

        // The pre-#46 shape — the block appended after Apple's top-level anchor line: the fixture must reproduce the rejection, or it proves nothing.
        var (appended, appendedOut) = ValidateWithPfctl(AppleHead + AppleTail + PfNat.Block("en0"));
        Assert.True(appended != 0, $"pf accepted the old append-at-EOF shape — the fixture is toothless: {appendedOut}");
    }

    /// <summary>Validates a pf-config body with <c>pfctl -nf</c> — parse and check only, nothing loads, so it needs no root (issue #46 evidence).</summary>
    private static (int ExitCode, string Output) ValidateWithPfctl(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), "idnet-pfnat-test-" + Guid.NewGuid().ToString("N") + ".conf"); // synthetic config, never the real /etc/pf.conf
        try
        {
            File.WriteAllText(path, content);
            using var p = Process.Start(new ProcessStartInfo("/sbin/pfctl", "-nf " + path) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
            var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit();
            return (p.ExitCode, output);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Overlay_Space_Matches_The_Linux_Exit_Node_Range()
    {
        // Both platforms must NAT the same CGNAT block or non-default networks (100.65.x.0/24) would silently fail to exit through one but not the other.
        Assert.Equal(ExitNode.OverlaySpace, PfNat.OverlaySpace);
    }
}
