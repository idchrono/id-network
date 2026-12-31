using System.Net;
using IdNet.Core.Dns;
using Xunit;

namespace IdNet.Tests;

/// <summary>The full answer builder (plan dns-doh-failover-cache task 01): it is what the forwarder's cache
/// re-renders answers through — per-record TTL override, the querier's exact question bytes, re-rendered (not
/// patched) owners. The contract is <c>TryParseResponse(bytes) == TryParseResponse(Build(parse(bytes)))</c>,
/// proven on the captured dns.google snapshots (the same 2026-10-13 fixtures <see cref="DnsServerTests"/> pins
/// the pointer-chain parsing with — never fetched live).</summary>
public class DnsWireAnswerTests
{
    // ---- captured dns.google snapshots (copies of DnsServerTests' fixtures; see the comment there) ----------

    private const string PosthogFixtureHex = "1234818000010009" +
        "00000000027573016907706f7374686f6703636f6d0000010001c00c000500010000003c003c21706f7374686f672d696e" +
        "67726573732d70726f642d75732d3235363435353437370975732d656173742d3103656c6209616d617a6f6e617773c019" +
        "c02e000100010000002f00040329ca9ec02e000100010000002f00040329ca91c02e000100010000002f00040329caabc0" +
        "2e000100010000002f00040329ca9ac02e000100010000002f00040329caa2c02e000100010000002f00040329caacc02e" +
        "000100010000002f00040329caa0c02e000100010000002f00040329ca9f";

    private const string MtalkFixtureHex = "1234818000010002" +
        "00000000056d74616c6b06676f6f676c6503636f6d0000010001c00c000500010000012c00110c6d6f62696c652d6774616c6b016cc012" +
        "c02e000100010000012c0004d155e9bc";

    private const string Clients1FixtureHex = "1234818000010007" +
        "0000000008636c69656e74733106676f6f676c6503636f6d0000010001c00c000500010000012c000c07636c69656e7473016cc015" +
        "c031000100010000012c00044a7dcd65c031000100010000012c00044a7dcd64c031000100010000012c00044a7dcd8a" +
        "c031000100010000012c00044a7dcd66c031000100010000012c00044a7dcd8bc031000100010000012c00044a7dcd71";

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(PosthogFixtureHex)]
    [InlineData(MtalkFixtureHex)]
    [InlineData(Clients1FixtureHex)]
    public void Golden_snapshots_round_trip_through_the_builder(string fixtureHex)
    {
        var original = Convert.FromHexString(fixtureHex);
        Assert.True(DnsWire.TryParseResponse(original, out var id, out var rcode, out var questionName, out var answers));
        Assert.NotEmpty(answers);

        // The builder takes the querier's query, not the provider's response — rebuild one for the same name/id.
        var query = DnsWire.BuildQuery(id, questionName, DnsWire.TypeA);
        var rendered = DnsWire.BuildAnswerResponse(query, rcode, answers);

        Assert.True(DnsWire.TryParseResponse(rendered, out var id2, out var rcode2, out var question2, out var answers2));
        Assert.Equal(id, id2);
        Assert.Equal(rcode, rcode2);
        Assert.Equal(questionName, question2);
        Assert.Equal(answers, answers2); // same tuples — types, per-record TTLs, IPs, CNAME targets, in order
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Builder_rewrites_per_record_ttl_and_keeps_multiple_a_records()
    {
        var query = DnsWire.BuildQuery(0x4242, "multi.test", DnsWire.TypeA);
        var answers = new (ushort Type, int Ttl, IPAddress? A, string? CnameTarget)[]
        {
            (DnsWire.TypeA, 61, IPAddress.Parse("192.0.2.1"), null),
            (DnsWire.TypeA, 7, IPAddress.Parse("192.0.2.2"), null),
        };

        var rendered = DnsWire.BuildAnswerResponse(query, DnsWire.RcodeNoError, answers);

        Assert.True(DnsWire.TryParseResponse(rendered, out var id, out var rcode, out var name, out var parsed));
        Assert.Equal(0x4242, id);
        Assert.Equal(DnsWire.RcodeNoError, rcode);
        Assert.Equal("multi.test", name);
        Assert.Equal(61, parsed[0].Ttl);
        Assert.Equal(IPAddress.Parse("192.0.2.1"), parsed[0].A);
        Assert.Equal(7, parsed[1].Ttl);
        Assert.Equal(IPAddress.Parse("192.0.2.2"), parsed[1].A);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Builder_renders_a_cname_chain_the_answers_follow()
    {
        var query = DnsWire.BuildQuery(1, "chained.test", DnsWire.TypeA);
        var answers = new (ushort Type, int Ttl, IPAddress? A, string? CnameTarget)[]
        {
            (DnsWire.TypeCNAME, 300, null, "edge.cdn.test"),
            (DnsWire.TypeCNAME, 120, null, "node-3.edge.cdn.test"),
            (DnsWire.TypeA, 30, IPAddress.Parse("203.0.113.9"), null),
        };

        var rendered = DnsWire.BuildAnswerResponse(query, DnsWire.RcodeNoError, answers);

        Assert.True(DnsWire.TryParseResponse(rendered, out _, out var rcode, out var name, out var parsed));
        Assert.Equal(DnsWire.RcodeNoError, rcode);
        Assert.Equal("chained.test", name);
        Assert.Equal(3, parsed.Count);
        Assert.Equal("edge.cdn.test", parsed[0].CnameTarget);
        Assert.Equal("node-3.edge.cdn.test", parsed[1].CnameTarget);
        Assert.Equal(IPAddress.Parse("203.0.113.9"), parsed[2].A);
        Assert.Equal(30, parsed[2].Ttl);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Builder_echoes_the_queriers_exact_question_bytes()
    {
        var query = DnsWire.BuildQuery(9, "ExAmPle.CoM", DnsWire.TypeA);
        var answers = new (ushort Type, int Ttl, IPAddress? A, string? CnameTarget)[]
            { (DnsWire.TypeA, 60, IPAddress.Parse("198.51.100.7"), null) };

        var rendered = DnsWire.BuildAnswerResponse(query, DnsWire.RcodeNoError, answers);

        // question section (from offset 12) is copied verbatim — byte-for-byte, case included.
        var questionLen = query.AsSpan(12).IndexOf((byte)0); // first 0 byte ends the name; +1 root +4 qtype/class
        Assert.True(questionLen > 0);
        Assert.True(
            query.AsSpan(12, questionLen + 5).SequenceEqual(rendered.AsSpan(12, questionLen + 5)),
            "rendered question differs from the querier's bytes");
        // ...and the parser reads the mixed case back out of the echoed question:
        Assert.True(DnsWire.TryParseResponse(rendered, out _, out _, out var echoed, out _));
        Assert.Equal("ExAmPle.CoM", echoed);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(DnsWire.RcodeNoError)]
    [InlineData(DnsWire.RcodeNxDomain)]
    [InlineData(DnsWire.RcodeServFail)]
    public void Builder_renders_answerless_responses(int rcode)
    {
        var query = DnsWire.BuildQuery(5, "gone.test", DnsWire.TypeA);
        var rendered = DnsWire.BuildAnswerResponse(query, rcode, []);

        Assert.True(DnsWire.TryParseResponse(rendered, out var id, out var gotRcode, out var name, out var parsed));
        Assert.Equal(5, id);
        Assert.Equal(rcode, gotRcode);
        Assert.Equal("gone.test", name);
        Assert.Empty(parsed);
        // RD echoed from the query, RA set — same flag policy as BuildResponse:
        Assert.Equal(0x8180 | 0x0100 | (rcode & 0x000F), (rendered[2] << 8) | rendered[3]);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Builder_rejects_queries_it_cannot_echo()
    {
        Assert.Throws<ArgumentException>(() => DnsWire.BuildAnswerResponse([1, 2, 3], DnsWire.RcodeNoError, []));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryParseResponse_truncated_mid_rr_returns_false_not_throws()
    {
        // spec #278: a single A RR is 16 bytes (the 0xC00C pointer + 10 fixed + 4 rdata) — cutting the packet so only
        // the pointer survives used to make the fixed-part reads throw an ArgumentException out of the parser.
        var full = DnsWire.BuildResponse(7, "cut.test", DnsWire.TypeA, DnsWire.RcodeNoError, true, 60, IPAddress.Parse("192.0.2.9"));
        var answerAt = full.Length - 16;
        var cut = full[..(answerAt + 2)];
        Assert.Equal(0xC0, cut[answerAt]);
        Assert.Equal(0x0C, cut[answerAt + 1]);

        Assert.False(DnsWire.TryParseResponse(cut, out _, out _, out _, out _));

        // a cut inside the fixed RR header (but past the pointer) must answer the same way
        Assert.False(DnsWire.TryParseResponse(full[..(answerAt + 8)], out _, out _, out _, out _));
    }

    // ---- spec #639: the AAAA record — built, parsed and re-rendered like its A twin ---------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void BuildResponse_renders_an_AAAA_record_for_an_AAAA_query()
    {
        var v6 = IPAddress.Parse("fd6a:f42c:9107::30");
        var pkt = DnsWire.BuildResponse(0xBEEF, "dual.work.idnet", DnsWire.TypeAAAA, DnsWire.RcodeNoError, true, 5, v6);
        Assert.True(DnsWire.TryParseResponse(pkt, out var id, out var rcode, out var question, out var answers));
        Assert.Equal(0xBEEF, id);
        Assert.Equal(DnsWire.RcodeNoError, rcode);
        Assert.Equal("dual.work.idnet", question);
        var answer = Assert.Single(answers);
        Assert.Equal(DnsWire.TypeAAAA, answer.Type);
        Assert.Equal(v6, answer.A); // the AAAA record carries the 16-byte address, surfaced by the parser
        Assert.Equal(5, answer.Ttl);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void BuildAnswerResponse_round_trips_an_AAAA_answer()
    {
        // The forwarder's cache re-renders through this builder — a forwarded AAAA answer must survive the trip
        // (parse → re-render → parse) exactly like an A answer does.
        var v6 = IPAddress.Parse("2001:db8::1");
        var query = DnsWire.BuildQuery(0x1234, "v6.test", DnsWire.TypeAAAA);
        var answers = new (ushort Type, int Ttl, IPAddress? A, string? CnameTarget)[]
        {
            (DnsWire.TypeAAAA, 61, v6, null),
            (DnsWire.TypeAAAA, 7, IPAddress.Parse("2001:db8::2"), null),
        };
        var rendered = DnsWire.BuildAnswerResponse(query, DnsWire.RcodeNoError, answers);
        Assert.True(DnsWire.TryParseResponse(rendered, out var id, out var rcode, out var question, out var parsed));
        Assert.Equal(0x1234, id);
        Assert.Equal(DnsWire.RcodeNoError, rcode);
        Assert.Equal("v6.test", question);
        Assert.Equal(answers, parsed); // same tuples — types, per-record TTLs, IPs, in order
    }
}
