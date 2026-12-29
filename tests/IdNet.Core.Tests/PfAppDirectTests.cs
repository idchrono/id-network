using System.Net;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>The cleanup path of the macOS app-direct pf block (issue #19). Nothing installs the block any more — the relay
/// terminates in userspace — so what is left to prove is that a pair an older-version run left in /etc/pf.conf is removable:
/// a stale two-half block stripped byte-for-byte, foreign marker pairs (<see cref="PfNat"/> / <see cref="PfDnsRedirect"/>) and the
/// user's own rules untouched, a half-written pair (killed mid-install) included, and the strip converging when
/// <c>cleanup-routing</c> runs it again. Asserted like <see cref="PfNatTests"/> / <see cref="PfDnsRedirectTests"/>: pure data,
/// off-macOS; editing the real /etc/pf.conf needs root + a Mac and is not exercised here.</summary>
public class PfAppDirectTests
{
    private static readonly IPAddress Overlay = IPAddress.Parse("100.64.0.7");
    private const int Port = 51_234; // the port the removed listener used to sit on

    /// <summary>macOS' stock /etc/pf.conf (the com.apple anchors): translation anchors first, then the filter anchor.</summary>
    private const string StockPfConf =
        "scrub-anchor \"com.apple/*\"\n" +
        "nat-anchor \"com.apple/*\"\n" +
        "rdr-anchor \"com.apple/*\"\n" +
        "dummynet-anchor \"com.apple/*\"\n" +
        "anchor \"com.apple/*\"\n" +
        "load anchor \"com.apple\" from \"/etc/pf.anchors/com.apple\"\n";

    /// <summary>The translation half an older version wrote, its exact bytes — the strip has to take what is really on disk
    /// (translation section, before Apple's filter anchor).</summary>
    private static readonly string StaleTranslationHalf =
        PfAppDirect.MarkerBegin + "\n" +
        $"no rdr on lo0 inet proto tcp from {Overlay}/32 to {{ {Overlay}/32, 127.0.0.0/8 }}\n" +
        $"rdr on lo0 inet proto tcp from {Overlay}/32 to any -> 127.0.0.1 port {Port}\n" +
        PfAppDirect.MarkerEnd + "\n";

    /// <summary>The filtering half of the same pair, at the end of the file.</summary>
    private static readonly string StaleFilterHalf =
        PfAppDirect.MarkerBegin + "\n" +
        $"pass in quick on utun7 route-to (lo0 127.0.0.1) inet proto tcp from {Overlay}/32 to ! 100.64.0.0/10 keep state\n" +
        PfAppDirect.MarkerEnd + "\n";

    /// <summary>The stock file as an older version left it after a killed app-mode session: the pair's translation half in the
    /// translation section (before Apple's filter anchor), its pass half at EOF.</summary>
    private static readonly string StaleStock =
        "scrub-anchor \"com.apple/*\"\nnat-anchor \"com.apple/*\"\nrdr-anchor \"com.apple/*\"\ndummynet-anchor \"com.apple/*\"\n" +
        StaleTranslationHalf +
        "anchor \"com.apple/*\"\nload anchor \"com.apple\" from \"/etc/pf.anchors/com.apple\"\n" +
        StaleFilterHalf;

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Strip_Removes_Both_Stale_Halves_And_Restores_The_File_Byte_For_Byte()
    {
        var stripped = PfAppDirect.StripBlock(StaleStock);

        Assert.Equal(StockPfConf, stripped);
        Assert.DoesNotContain(PfAppDirect.MarkerBegin, stripped);
        Assert.Equal(stripped, PfAppDirect.StripBlock(stripped)); // second run — teardown, then cleanup-routing — converges, changes nothing
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Strip_Is_A_No_Op_Without_Our_Markers()
    {
        Assert.Equal(StockPfConf, PfAppDirect.StripBlock(StockPfConf));
        Assert.Equal("", PfAppDirect.StripBlock("")); // a pf.conf that never saw us
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Strip_Removes_A_Half_Written_Pair_From_A_Run_Killed_Mid_Install()
    {
        // The write that died halfway leaves the begin marker and its rules, and no end marker: everything from the marker on is ours.
        var killed = "set block-policy drop\n" + PfAppDirect.MarkerBegin + "\nno rdr on lo0 inet proto tcp all\n";

        Assert.Equal("set block-policy drop", PfAppDirect.StripBlock(killed));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Strip_Leaves_Foreign_Rules_And_Marker_Pairs_Byte_For_Byte()
    {
        var others = "# the user's own\nset block-policy drop\n" + PfDnsRedirect.Block(15353) + PfNat.Block("en0");
        var stale = others + StaleTranslationHalf + StaleFilterHalf;

        Assert.Equal(others, PfAppDirect.StripBlock(stale));

        // And the reverse: cleanup-routing runs the three strips in a row, so neither of the others may take our stale halves —
        // or anything else that is not its own pair.
        var withoutDns = PfDnsRedirect.StripBlock(stale);
        Assert.Equal(2, withoutDns.Split('\n').Count(l => l == PfAppDirect.MarkerBegin)); // both of our halves still there
        Assert.Contains(PfNat.Block("en0"), withoutDns);
        var withoutNat = PfNat.StripBlock(stale);
        Assert.Equal(2, withoutNat.Split('\n').Count(l => l == PfAppDirect.MarkerBegin));
        Assert.Contains(PfDnsRedirect.Block(15353), withoutNat);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Remove_Is_A_Quiet_No_Op_Off_MacOS() // meaningfulness: the assertion is the absence of a throw — Remove off-macOS is a quiet no-op
    {
        if (OperatingSystem.IsMacOS())
        {
            return; // the real thing would edit /etc/pf.conf — never on a dev Mac
        }

        PfAppDirect.Remove(); // cleanup path (RemoveAppDirect / cleanup-routing) off-macOS: nothing to strip, nothing thrown
    }
}
