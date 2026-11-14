using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan leak-guard-desktop task 03: the macOS guard's pure pf block — the allow-list exactly, passes before the
/// catch-all block (pf is first-match), coexistence with the sibling marker pairs byte-for-byte, and the scripted
/// apply-core: validate BEFORE load, restore the previous file when validation fails (issue #46). No pfctl, no
/// /etc/pf.conf — the apply path is driven against a temp file with a scripted runner.</summary>
public class LeakGuardMacTests : IDisposable
{
    // The same synthetic stand-in for Apple's stock /etc/pf.conf the PfNat/PfDnsRedirect tests use. Never the real file.
    private const string AppleConf = "scrub-anchor \"com.apple/*\"\nnat-anchor \"com.apple/*\"\nrdr-anchor \"com.apple/*\"\ndummynet-anchor \"com.apple/*\"\nanchor \"com.apple/*\"\nload anchor \"com.apple\" from \"/etc/pf.anchors/com.apple\"\n";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "leakguard-mac-" + Guid.NewGuid().ToString("N"));

    private static GuardPolicy Policy(string? tun = "utun5", bool v6 = true) => new(
        tun,
        ["203.0.113.9", "2001:db8::9"],
        ControlTcpPort: 7777,
        ControlUdpPort: 7778,
        DoHAddresses: ["185.12.64.1"],
        LanCidrs: ["192.168.1.0/24", "fd00:beef::/64"],
        IncludeIpv6: v6);

    [Fact]
    public void Block_IsExactlyTheAllowList_PassesBeforeTheCatchAllBlock()
    {
        Assert.Equal(
            PfLeakGuard.MarkerBegin + "\n" +
            "table <idnetguard> const { 203.0.113.9, 2001:db8::9 }\n" +
            "table <idnetguard_doh> const { 185.12.64.1 }\n" +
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
            "block drop out quick all\n" + // everything else: the internet is NOT reachable while the guard stands
            PfLeakGuard.MarkerEnd + "\n",
            PfLeakGuard.Block(Policy()));
    }

    [Fact]
    public void Block_WithoutSessionOrV6_SkipsTunLineAndEveryV6Rule()
    {
        var block = PfLeakGuard.Block(Policy(tun: null, v6: false));
        Assert.DoesNotContain("on utun", block);
        Assert.DoesNotContain("inet6", block);
        Assert.DoesNotContain("2001:db8::9", block); // v6 addresses never enter the v6-less tables
        Assert.DoesNotContain("fd00:beef", block);
        Assert.Contains("table <idnetguard> const { 203.0.113.9 }", block);
        Assert.Contains("block drop out quick all", block); // the block is unconditional — that IS the feature
    }

    [Fact]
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

    [Fact]
    public void BuildFileContent_InsertsBeforeTheFirstFilterAnchor_AndConvergesOnOneCopy()
    {
        var once = PfLeakGuard.BuildFileContent(AppleConf, Policy());
        var guard = PfLeakGuard.Block(Policy());
        Assert.Contains(guard, once);
        Assert.True(once.IndexOf(guard, StringComparison.Ordinal) < once.IndexOf("\nanchor \"com.apple/*\"", StringComparison.Ordinal), "the guard must be evaluated before foreign filter anchors");

        // Re-install over our own stale block (crash convergence): still exactly one copy.
        Assert.Equal(1, Count(once, PfLeakGuard.MarkerBegin));
        var twice = PfLeakGuard.BuildFileContent(once, Policy(tun: "utun6"));
        Assert.Equal(1, Count(twice, PfLeakGuard.MarkerBegin));
        Assert.Contains("on utun6", twice);
        Assert.DoesNotContain("on utun5", twice);
    }

    [Fact]
    public void ApplyTo_ValidatesBeforeLoading_AndRestoresTheFileWhenValidationFails()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "pf.conf");
        File.WriteAllText(path, AppleConf);
        var calls = new List<string>();

        Assert.Throws<Exception>(() => PfLeakGuard.ApplyTo(path, Policy(), (command, args) =>
        {
            calls.Add($"{command} {args}");
            if (args == $"-n -f {path}") // EXACT args: a dialect drift (bare "-n <file>") is the #177 bug — never match it by prefix
            {
                throw new Exception("`pfctl -n -f` failed: rules out of order (scripted)");
            }
        })); // Install surfaces the failure to the caller (the lifecycle logs it) — after restoring the file

        Assert.Equal(AppleConf, File.ReadAllText(path)); // byte-identical restore — a broken pf.conf must never survive to the next boot
        Assert.Equal([$"pfctl -n -f {path}"], calls); // load never attempted

        // Success path: -n -f then -f, block in the file.
        calls.Clear();
        PfLeakGuard.ApplyTo(path, Policy(), (command, args) => calls.Add($"{command} {args}"));
        Assert.Equal([$"pfctl -n -f {path}", $"pfctl -f {path}"], calls);
        Assert.Contains(PfLeakGuard.MarkerBegin, File.ReadAllText(path));
    }

    [Fact]
    public void IsInstalled_OffMacOs_IsHonestFalse() => Assert.False(PfLeakGuard.IsInstalled()); // this host is Linux — the probe must not lie

    private static int Count(string haystack, string needle)
    {
        var n = 0;
        for (var i = haystack.IndexOf(needle, StringComparison.Ordinal); i >= 0; i = haystack.IndexOf(needle, i + 1, StringComparison.Ordinal))
        {
            n++;
        }

        return n;
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }
    [Fact] // plan dns-forwarding #135: one udp+tcp pass line per plain forwarder, before the catch-all block
    public void Block_PlainForwarders_GetBothProtocols()
    {
        var block = PfLeakGuard.Block(Policy() with { PlainDnsAddresses = [("192.168.1.1", 5300)] });
        var pass = "pass out quick proto { udp, tcp } from any to 192.168.1.1 port 5300 keep state";
        Assert.Contains(pass, block);
        Assert.True(block.IndexOf(pass, StringComparison.Ordinal) < block.IndexOf("block drop out quick all", StringComparison.Ordinal));
        Assert.Contains("pass out quick proto tcp from any to <idnetguard_doh> port 443 keep state", block); // the DoH shape is untouched beside it
    }

}
