using IdNet.Core.Dns;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>The pure data of the macOS pf redirection (rule line, marker block, anchor plan) — asserted exactly like
/// DnsRedirectCommandsTests asserts iptables, plus the anchor the install path loads (issue #254), the one-time legacy strip
/// removal, and the ordered install proof of issue #312 (pf enabled, the stock <c>com.apple/*</c> anchor points, then the
/// anchor read-back), driven off-host through the same runner/capture seams as <see cref="PfAnchorTests"/>. Execution needs
/// root + a Mac and is not exercised here; pf itself is only ever a scripted delegate.</summary>
public class PfDnsRedirectTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pf-dns-proof-" + Guid.NewGuid().ToString("N"));

    /// <summary>The stock /etc/pf.conf attachment as <c>pfctl -s rules</c> prints it — the wildcard pair our child anchor
    /// hangs off. A host whose live ruleset lacks the pair never evaluates the anchor, however the kernel stored it.</summary>
    private const string StockMainRuleset =
        "scrub-anchor \"com.apple/*\" all fragment reassemble\n" +
        "nat-anchor \"com.apple/*\" all\n" +
        "rdr-anchor \"com.apple/*\" all\n" +
        "dummynet-anchor \"com.apple/*\" all\n" +
        "anchor \"com.apple/*\" all\n" +
        "load anchor \"com.apple\" from \"/etc/pf.anchors/com.apple\"\n";

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Rule_Captures_Only_Loopback_Destinations_On_Port_53()
    {
        // udp/tcp 53, destination in the loopback space (apps → stub). The local resolver answers from its own
        // high port and forwards foreign names over DoH (plan dns-two-mode-unification) — a DoH-only list re-enters
        // nothing, so this default shape carries no exclusion; the plain-forwarder escape is below (plan #135).
        // Darwin pf grammar: explicit interface + family on standalone rdr ("on lo0 inet") — macOS' pfctl rejects a missing iface.
        Assert.Equal("rdr pass on lo0 inet proto { udp, tcp } to 127.0.0.0/8 port 53 -> 127.0.0.1 port 15353", PfDnsRedirect.RuleLine(15353));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // plan dns-forwarding #135 / issue #295: the plain escape is an ordered no-rdr ahead of the rdr — Darwin pf has no port negation
    public void Block_With_PlainEscape_Emits_The_NoRdr_Escape_Before_The_Rdr()
    {
        Assert.Equal(
            "no rdr on lo0 inet proto { udp, tcp } from any port 53500:53515 to 127.0.0.0/8 port 53",
            PfDnsRedirect.EscapeLine());
        Assert.Equal(53515, PfDnsRedirect.PlainDnsSourcePortBase + PlainDnsClient.SourceRangeWidth - 1); // the pinned text above moves with the client's width — this pins them together

        // Translation rules are first-match-wins: the escape range leaves untranslated, every ephemeral-port lookup still
        // reaches the rdr. Two rules, because pfctl on Darwin answers `syntax error` for a negated port range.
        var block = PfDnsRedirect.Block(15353, excludePlainSourcePorts: true);
        Assert.Equal(
            PfDnsRedirect.MarkerBegin + "\n"
            + "no rdr on lo0 inet proto { udp, tcp } from any port 53500:53515 to 127.0.0.0/8 port 53\n"
            + "rdr pass on lo0 inet proto { udp, tcp } to 127.0.0.0/8 port 53 -> 127.0.0.1 port 15353\n"
            + PfDnsRedirect.MarkerEnd + "\n",
            block);

        var (_, rules, signatures) = PfDnsRedirect.Plan(15353, excludePlainSourcePorts: true);
        Assert.Equal(block, rules); // the anchor loads the escape pair verbatim
        Assert.Equal(new[] { "-> 127.0.0.1 port 15353", "127.0.0.0/8", "no rdr on lo0", "53500" }, signatures); // single tokens only: pf builds normalise the range differently
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // issue #295: Darwin's pf rejects EVERY `port ! …` form (rdr and pass alike) and refuses the whole anchor file
    public void No_Generated_Block_Negates_A_Port()
    {
        Assert.DoesNotContain("port !", PfDnsRedirect.RuleLine(15353), StringComparison.Ordinal);
        Assert.DoesNotContain("port !", PfDnsRedirect.Block(15353), StringComparison.Ordinal);
        Assert.DoesNotContain("port !", PfDnsRedirect.Block(15353, excludePlainSourcePorts: true), StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // regression pin (spec AC): without plain entries the block is byte-identical to the pre-#135 shape
    public void Without_PlainEntries_The_Block_Is_Byte_Identical()
    {
        Assert.Equal(PfDnsRedirect.Block(15353), PfDnsRedirect.Block(15353, excludePlainSourcePorts: false));
        Assert.Equal(
            PfDnsRedirect.MarkerBegin + "\n"
            + "rdr pass on lo0 inet proto { udp, tcp } to 127.0.0.0/8 port 53 -> 127.0.0.1 port 15353\n"
            + PfDnsRedirect.MarkerEnd + "\n",
            PfDnsRedirect.Block(15353)); // a DoH-only session's anchor does not move
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Block_Is_Marker_Delimited_Around_The_Rule()
    {
        var block = PfDnsRedirect.Block(15353);
        Assert.StartsWith(PfDnsRedirect.MarkerBegin + "\n", block);
        Assert.Contains("rdr pass on lo0 inet proto { udp, tcp } to 127.0.0.0/8 port 53 -> 127.0.0.1 port 15353", block);
        Assert.EndsWith(PfDnsRedirect.MarkerEnd + "\n", block);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // issue #254: the install path plans an anchor load — the host's /etc/pf.conf is never written or reloaded
    public void Plan_ReturnsTheDnsAnchor_AndTheVerbatimRdrBlock()
    {
        var (anchor, rules, signatures) = PfDnsRedirect.Plan(15353);
        Assert.Equal(PfAnchor.DnsName, anchor); // the dedicated translation child of Apple's wildcard, never /etc/pf.conf
        Assert.Equal(PfDnsRedirect.Block(15353), rules); // a rule block for the anchor, not a whole-file body
        Assert.DoesNotContain(PfDnsRedirect.PfConfPath, rules, StringComparison.Ordinal);
        Assert.Equal(new[] { "-> 127.0.0.1 port 15353", "127.0.0.0/8" }, signatures); // the fragments that survive pfctl -sn
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // issue #254: Remove flushes only the DNS anchor, then strips only its own legacy marker block, once
    public void RemoveWith_FlushesTheDnsAnchor_AndStripsOnlyTheLegacyDnsBlock()
    {
        var path = Path.Combine(Path.GetTempPath(), "pf-legacy-dns-" + Guid.NewGuid().ToString("N"));
        try
        {
            var nat = PfNat.Block("en0");
            File.WriteAllText(path, "set skip on lo0\n" + PfDnsRedirect.Block(15353) + nat + "pass out all\n");
            var calls = new List<string>();
            void Run(string command, string args) => calls.Add($"{command} {args}");

            PfDnsRedirect.RemoveWith(path, Run, Run);

            // Flush first (the running ruleset must drop our rdr), then reload only because the strip changed the file.
            Assert.Equal([$"pfctl {PfAnchor.FlushArgs(PfAnchor.DnsName)}", $"pfctl -f {path}"], calls);
            Assert.Equal("set skip on lo0\n" + nat + "pass out all\n", File.ReadAllText(path)); // the sibling pair stays byte-for-byte

            calls.Clear();
            PfDnsRedirect.RemoveWith(path, Run, Run); // a second crash drain has nothing of ours left
            Assert.Equal([$"pfctl {PfAnchor.FlushArgs(PfAnchor.DnsName)}"], calls); // flush again, but never reload an untouched file
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Strip_Removes_Only_Our_Block_And_Touches_Nothing_Else()
    {
        var with = "set skip on lo0\n" + PfDnsRedirect.Block(15353) + "scrub in all\n";
        Assert.Equal("set skip on lo0\nscrub in all\n", PfDnsRedirect.StripBlock(with));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Strip_Is_A_No_Op_Without_Markers()
    {
        const string user = "set skip on lo0\nscrub in all\n";
        Assert.Equal(user, PfDnsRedirect.StripBlock(user));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // issue #254: pf reports its own state — never the removed ipfw sysctl OID
    public void PfStatusEnabled_ReadsPfsOwnStatus()
    {
        Assert.True(PfDnsRedirect.PfStatusEnabled("Status: Enabled for 0 days 00:00:05 (0x0)"));
        Assert.True(PfDnsRedirect.PfStatusEnabled("  status: ENABLED\nDebug: Urgent\n")); // indented and case-folded
        Assert.False(PfDnsRedirect.PfStatusEnabled("Status: Disabled for 0 days"));
        Assert.False(PfDnsRedirect.PfStatusEnabled("pfctl: /dev/pf: No such file or directory")); // unknown text is not "enabled"
        Assert.False(PfDnsRedirect.PfStatusEnabled(""));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // issue #254: exactly one pfctl -E, only when pf says it is off
    public void EnsurePfEnabled_EnablesPfExactlyOnce_OnlyWhenTheProbeSaysDisabled()
    {
        var enableCalls = 0;
        PfDnsRedirect.EnsurePfEnabled(() => "Status: Enabled for 0 days", () => enableCalls++);
        Assert.Equal(0, enableCalls); // already on: no redundant -E

        PfDnsRedirect.EnsurePfEnabled(() => "Status: Disabled for 0 days", () => enableCalls++);
        Assert.Equal(1, enableCalls); // off: enabled exactly once
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // issue #312: the proof is ordered and cheap on a healthy host — status, status again, main ruleset, one load
    public void Install_ProvesThePfLayers_ThenLoadsTheBlockExactlyOnce()
    {
        var calls = new List<string>();
        string? loaded = null;

        PfDnsRedirect.InstallWith(15353, excludePlainSourcePorts: false, _dir,
            (command, args) =>
            {
                calls.Add($"run {args}");
                var at = args.IndexOf(" -f ", StringComparison.Ordinal);
                if (at >= 0)
                {
                    loaded = File.ReadAllText(args[(at + 4)..]);
                }
            },
            (command, args) =>
            {
                calls.Add($"capture {args}");
                return args switch
                {
                    "-s info" => "Status: Enabled for 0 days 00:00:05 (0x0)\n",
                    "-s rules" => StockMainRuleset,
                    _ => "rdr pass on lo0 inet proto { udp, tcp } to 127.0.0.0/8 port 53 -> 127.0.0.1 port 15353\n",
                };
            });

        // Already enabled, so no -E; the second status read is the proof that translation is being served, and the main
        // ruleset is only read once the status proves anything.
        Assert.Equal(["capture -s info", "capture -s info", "capture -s rules"], calls.Take(3));
        Assert.Equal(6, calls.Count); // then: load, filter read-back, translation read-back — nothing else
        Assert.StartsWith($"run -a {PfAnchor.DnsName} -f ", calls[3], StringComparison.Ordinal);
        Assert.Equal($"capture {PfAnchor.ShowRulesArgs(PfAnchor.DnsName)}", calls[4]);
        Assert.Equal($"capture {PfAnchor.ShowNatArgs(PfAnchor.DnsName)}", calls[5]);
        Assert.Equal(1, calls.Count(call => call.StartsWith("run -a ", StringComparison.Ordinal))); // exactly one load
        Assert.Equal(PfDnsRedirect.Block(15353), loaded); // the rdr block goes in verbatim, not a re-derived approximation
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // issue #312: layer 1 — pf off is its own failure, named, and no anchor is ever loaded
    public void Install_ThrowsPfDisabled_WithoutLoadingTheAnchor()
    {
        var captureCalls = new List<string>();
        var runCalls = new List<string>();

        var thrown = Assert.Throws<InvalidOperationException>(() => PfDnsRedirect.InstallWith(15353, excludePlainSourcePorts: false, _dir,
            (command, args) => runCalls.Add(args),
            (command, args) =>
            {
                captureCalls.Add(args);
                return "Status: Disabled for 0 days\n";
            }));

        Assert.StartsWith("pf disabled", thrown.Message, StringComparison.Ordinal);
        Assert.Contains("Status: Disabled for 0 days", thrown.Message, StringComparison.Ordinal); // quotes the status it saw
        Assert.Equal(["-s info", "-s info"], captureCalls); // the proof re-read failed; the main ruleset was never asked
        Assert.Equal(["-E"], runCalls); // the enable was attempted, and that is the only command issued
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)] // issue #312: layer 2 — a replaced main ruleset, a filter-only one and a translation-only one are all inert
    [InlineData("pass out all keep state\n")] // replaced: none of the stock anchor points survived
    [InlineData("anchor \"com.apple/*\" all\n")] // only the filter wildcard: our rdr is evaluated through rdr-anchor
    [InlineData("rdr-anchor \"com.apple/*\" all\n")] // only the translation wildcard: a partially loaded stock pair
    public void Install_ThrowsWhenTheMainRulesetHasNoAppleAnchorPoint_WithoutLoadingTheAnchor(string mainRules)
    {
        var captureCalls = new List<string>();
        var runCalls = new List<string>();

        var thrown = Assert.Throws<InvalidOperationException>(() => PfDnsRedirect.InstallWith(15353, excludePlainSourcePorts: false, _dir,
            (command, args) => runCalls.Add(args),
            (command, args) =>
            {
                captureCalls.Add(args);
                return args == "-s info" ? "Status: Enabled for 0 days\n" : mainRules;
            }));

        Assert.Contains("main ruleset has no com.apple anchor point", thrown.Message, StringComparison.Ordinal);
        var missing = PfDnsRedirect.MissingAppleAnchorPoints(mainRules);
        Assert.NotEmpty(missing);
        Assert.All(missing, point => Assert.Contains(point, thrown.Message, StringComparison.Ordinal)); // names every point that is gone
        Assert.Equal(["-s info", "-s info", "-s rules"], captureCalls); // stopped at this layer — no anchor read-back
        Assert.Empty(runCalls); // nothing loaded, and no -E: pf was already enabled
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // issue #312: the stock attachment pair is required; pfctl's indentation and trailing `all` are not facts
    public void MissingAppleAnchorPoints_RequiresBothStockWildcards()
    {
        Assert.Empty(PfDnsRedirect.MissingAppleAnchorPoints(StockMainRuleset));
        Assert.Empty(PfDnsRedirect.MissingAppleAnchorPoints("  rdr-anchor \"com.apple/*\"\n\tanchor \"com.apple/*\" all\n"));
        Assert.Equal(new[] { "rdr-anchor \"com.apple/*\"" }, PfDnsRedirect.MissingAppleAnchorPoints("anchor \"com.apple/*\" all\n"));
        Assert.Equal(new[] { "anchor \"com.apple/*\"" }, PfDnsRedirect.MissingAppleAnchorPoints("rdr-anchor \"com.apple/*\" all\n"));
        Assert.Equal(2, PfDnsRedirect.MissingAppleAnchorPoints("pass out all keep state\n").Count); // a flush left only `all`/passes
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // issue #312 AC: a dropped rdr in the read-back still fails closed with the #254 wording, and the anchor is flushed
    public void Install_ThrowsTheUnverifiedAnchorFailure_WhenTheRdrIsMissing()
    {
        var runCalls = new List<string>();

        var thrown = Assert.Throws<InvalidOperationException>(() => PfDnsRedirect.InstallWith(15353, excludePlainSourcePorts: false, _dir,
            (command, args) => runCalls.Add(args),
            (command, args) => args switch
            {
                "-s info" => "Status: Enabled for 0 days\n",
                "-s rules" => StockMainRuleset,
                _ => "", // the kernel's anchor dumps carry no rdr
            }));

        Assert.Equal($"pf anchor {PfAnchor.DnsName}: the loaded rules are not verified present", thrown.Message);
        Assert.Equal(PfAnchor.FlushArgs(PfAnchor.DnsName), runCalls[^1]); // an unverified anchor is flushed, never left half-armed
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }
}
