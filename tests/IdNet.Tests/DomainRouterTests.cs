using System.Net;
using IdNet.Core;
using Xunit;

namespace IdNet.Tests;

/// <summary>Passive DNS observation: which TUN traffic is inspected, how the IP→domain map is populated from
/// answer question sections, TTL clamping/expiration with a pinned clock, and the exit decision it feeds.</summary>
public class DomainRouterTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private sealed class Clock { public DateTime Now = T0; }

    /// <summary>A minimal IPv4/UDP datagram (IHL 5, no options) carrying <paramref name="payload"/> between the two endpoints.</summary>
    private static byte[] UdpDatagram(IPAddress src, ushort srcPort, IPAddress dst, ushort dstPort, byte[] payload)
    {
        var pkt = new byte[20 + 8 + payload.Length];
        pkt[0] = 0x45;                       // IPv4, IHL 5
        pkt[9] = 17;                         // UDP
        src.GetAddressBytes().CopyTo(pkt.AsSpan(12, 4));
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));
        pkt[20] = (byte)(srcPort >> 8); pkt[21] = (byte)srcPort;
        pkt[22] = (byte)(dstPort >> 8); pkt[23] = (byte)dstPort;
        var len = (ushort)(8 + payload.Length);
        pkt[24] = (byte)(len >> 8); pkt[25] = (byte)len;
        payload.CopyTo(pkt.AsSpan(28));
        return pkt;
    }

    private static byte[] DnsQuery(string name) => DnsWire.BuildQuery(0x1234, name, DnsWire.TypeA);
    private static byte[] DnsAnswer(string name, int ttl, IPAddress a, int rcode = DnsWire.RcodeNoError) =>
        DnsWire.BuildResponse(0x1234, name, DnsWire.TypeA, rcode, true, ttl, rcode == DnsWire.RcodeNoError ? a : null);

    private static RoutingPolicy Policy() => new()
    {
        DefaultExit = "gw-default",
        Rules = [new RoutingRule { Kind = RoutingRule.KindZone, Match = "ru", Exit = "gw-ru" }],
    };

    private static byte[] AnswerTo(string name, int ttl, IPAddress ip, ushort srcPort = 53) =>
        UdpDatagram(IPAddress.Parse("8.8.8.8"), srcPort, IPAddress.Parse("10.0.0.1"), 40000,
            DnsAnswer(name, ttl, ip));

    [Fact]
    public void Observe_Ignores_Non_Dns_Traffic()
    {
        var r = new DomainRouter(() => T0);
        var src = IPAddress.Parse("10.0.0.1");
        var dst = IPAddress.Parse("10.0.0.2");

        Assert.False(r.Observe(new byte[10]));                                            // too short
        Assert.False(r.Observe(UdpDatagram(src, 40000, dst, 80, System.Text.Encoding.UTF8.GetBytes("GET /")))); // not port 53 either side
        Assert.False(r.Observe(UdpDatagram(src, 40000, dst, 5353, System.Text.Encoding.UTF8.GetBytes("mDNS"))));  // not a DNS port
        var tcp = UdpDatagram(src, 40000, dst, 53, DnsQuery("x.ru"));
        tcp[9] = 6;                                                                       // TCP DNS is opaque to us
        Assert.False(r.Observe(tcp));
        Assert.False(r.Observe([0x60, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]));                  // IPv6 (the mesh is IPv4)
    }

    [Fact]
    public void Query_Is_Observed_But_Answer_Populates_The_Map()
    {
        var clock = new Clock();
        var r = new DomainRouter(() => clock.Now);

        Assert.True(r.Observe(UdpDatagram(IPAddress.Parse("10.0.0.1"), 40000, IPAddress.Parse("8.8.8.8"), 53, DnsQuery("yandex.ru"))));
        Assert.Equal("gw-default", r.ExitFor(IPAddress.Parse("1.1.1.1"), Policy())); // nothing learned yet

        Assert.True(r.Observe(AnswerTo("yandex.ru", 300, IPAddress.Parse("1.1.1.1")))); // answer arrives with SRC port 53
        Assert.Equal("gw-ru", r.ExitFor(IPAddress.Parse("1.1.1.1"), Policy()));
    }

    [Fact]
    public void Unknown_Ip_Or_Unmatched_Domain_Falls_Back_To_Default_Exit()
    {
        var r = new DomainRouter(() => T0);
        Assert.Equal("gw-default", r.ExitFor(IPAddress.Parse("9.9.9.9"), Policy())); // no mapping at all
        Assert.Null(r.ExitFor(IPAddress.Parse("9.9.9.9"), new RoutingPolicy()));     // no default either

        var r2 = new DomainRouter(() => T0);
        r2.Observe(AnswerTo("example.com", 300, IPAddress.Parse("2.2.2.2")));
        Assert.Equal("gw-default", r2.ExitFor(IPAddress.Parse("2.2.2.2"), Policy())); // mapped, but no rule for example.com
    }

    [Fact]
    public void Ttl_Below_Floor_Holds_The_Minimum_And_Entries_Expire()
    {
        var clock = new Clock();
        var r = new DomainRouter(() => clock.Now);
        var ip = IPAddress.Parse("1.1.1.1");

        r.Observe(AnswerTo("yandex.ru", 0, ip)); // ttl 0 clamps up to 30 s

        clock.Now = T0.AddSeconds(29);
        Assert.Equal("gw-ru", r.ExitFor(ip, Policy()));
        clock.Now = T0.AddSeconds(31);
        Assert.Equal("gw-default", r.ExitFor(ip, Policy())); // expired -> default
        Assert.Equal(0, r.ExpireSweep());                    // the sweep removes it for good
    }

    [Fact]
    public void Ttl_Above_Ceil_Is_Capped_At_One_Day()
    {
        var clock = new Clock();
        var r = new DomainRouter(() => clock.Now);
        var ip = IPAddress.Parse("1.1.1.1");
        r.Observe(AnswerTo("yandex.ru", 24 * 3600 + 3600, ip));

        clock.Now = T0.AddSeconds(24 * 3600 - 1);
        Assert.Equal("gw-ru", r.ExitFor(ip, Policy()));
        clock.Now = T0.AddSeconds(24 * 3600 + 1);
        Assert.Equal("gw-default", r.ExitFor(ip, Policy()));
    }

    [Fact]
    public void One_Ip_May_Map_To_Several_Domains_And_Caps_Per_Ip()
    {
        var r = new DomainRouter(() => T0);
        var ip = IPAddress.Parse("3.3.3.3");

        r.Observe(AnswerTo("cdn.example.com", 300, ip));
        r.Observe(AnswerTo("cdn.example.org", 300, ip));
        var policy = new RoutingPolicy
        {
            Rules =
            [
                new RoutingRule { Kind = RoutingRule.KindDomain, Match = "cdn.example.org", Exit = "exit-org" },
                new RoutingRule { Kind = RoutingRule.KindDomain, Match = "cdn.example.com", Exit = "exit-com" },
            ],
        };
        // A CDN address serving two names: whichever learned domain a rule claims is a correct decision —
        // the policy cannot rank two domains of one IP against each other.
        Assert.Contains(r.ExitFor(ip, policy), new[] { "exit-org", "exit-com" });

        // Per-IP fan-out cap: 16 domains per address — the oldest is evicted as new ones arrive, so after
        // two seeded + 15 filler domains the first seed is gone and the second still maps.
        for (var i = 0; i < 15; i++) r.Observe(AnswerTo($"d{i}.test", 300, ip));
        Assert.Null(r.ExitFor(ip, new RoutingPolicy
        {
            Rules = [new RoutingRule { Kind = RoutingRule.KindDomain, Match = "cdn.example.com", Exit = "exit-com" }],
        }));
        Assert.Equal("exit-org", r.ExitFor(ip, policy));
    }

    [Fact]
    public void Nxdomain_Responses_Do_Not_Map_Anything()
    {
        var r = new DomainRouter(() => T0);
        // The name WOULD hit the "ru" rule if it were mapped — the NXDOMAIN rcode must keep it out of the map.
        r.Observe(UdpDatagram(IPAddress.Parse("8.8.8.8"), 53, IPAddress.Parse("10.0.0.1"), 40000,
            DnsAnswer("yandex.ru", 0, IPAddress.Parse("9.9.9.9"), rcode: DnsWire.RcodeNxDomain)));
        Assert.Equal("gw-default", r.ExitFor(IPAddress.Parse("9.9.9.9"), Policy())); // unmapped -> default, not the rule
    }

    [Fact]
    public void Re_Observing_The_Same_Name_Refreshes_In_Place()
    {
        var clock = new Clock();
        var r = new DomainRouter(() => clock.Now);
        var ip = IPAddress.Parse("1.1.1.1");

        r.Observe(AnswerTo("yandex.ru", 30, ip));
        clock.Now = T0.AddSeconds(20);
        r.Observe(AnswerTo("yandex.ru", 30, ip)); // refreshed: now expires at T0+20s+30s
        clock.Now = T0.AddSeconds(45);
        Assert.Equal("gw-ru", r.ExitFor(ip, Policy())); // still alive (a non-refreshed entry would be dead at +30s)
        clock.Now = T0.AddSeconds(51);
        Assert.Equal("gw-default", r.ExitFor(ip, Policy()));
    }

    [Fact]
    public void ExpireSweep_Counts_Only_Live_Entries()
    {
        var clock = new Clock();
        var r = new DomainRouter(() => clock.Now);
        r.Observe(AnswerTo("yandex.ru", 300, IPAddress.Parse("1.1.1.1")));
        r.Observe(UdpDatagram(IPAddress.Parse("8.8.8.8"), 53, IPAddress.Parse("10.0.0.1"), 40001,
            DnsAnswer("example.com", 300, IPAddress.Parse("2.2.2.2"))));
        Assert.Equal(2, r.ExpireSweep());
        clock.Now = T0.AddSeconds(301);
        Assert.Equal(0, r.ExpireSweep());
    }
}
