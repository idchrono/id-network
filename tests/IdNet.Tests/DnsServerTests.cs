using System.Net;
using IdNet.Core;
using Xunit;

namespace IdNet.Tests;

/// <summary>Embedded DNS server (plan T6) against the fake directory — InMemoryNetworkRegistry is the executable
/// semantics of IDeviceDirectory, so no coordination server is needed here. The server is exercised over real UDP
/// (port 0 = ephemeral) with the same codec both sides use.</summary>
public class DnsServerTests
{
    private static (InMemoryNetworkRegistry Reg, DnsServer Dns) StartFixture()
    {
        var reg = new InMemoryNetworkRegistry();
        reg.AddNetwork(new NetworkInfo("work", "Work", "100.65.1.0/24"));
        reg.AddNetwork(new NetworkInfo("default", "Default", NetworkStore.DefaultSubnet));
        reg.UpsertDevice("work", new DeviceStatus("aa11", "alice", "100.65.1.10", true, DateTime.UtcNow, null));
        reg.UpsertDevice("default", new DeviceStatus("bb22", "legacy", "100.64.0.5", true, DateTime.UtcNow, null));
        var dns = new DnsServer(reg, 0);
        dns.Start();
        return (reg, dns);
    }

    private static (int Rcode, List<(ushort Type, int Ttl, IPAddress? A, string? CnameTarget)> Answers) Query(DnsServer dns, string name, ushort qtype = DnsWire.TypeA) =>
        ControlClient.DnsQuery(dns, name, qtype);

    [Fact]
    public async Task A_Query_Resolves_The_Member_Ip()
    {
        var (reg, dns) = StartFixture();
        await using var _dns = dns;
        var (rcode, answers) = Query(dns, "alice.work.idnet");
        Assert.Equal(DnsWire.RcodeNoError, rcode);
        var a = Assert.Single(answers);
        Assert.Equal(DnsWire.TypeA, a.Type);
        Assert.Equal(IPAddress.Parse("100.65.1.10"), a.A);
        Assert.Equal(DnsServer.TtlSeconds, a.Ttl);
    }

    [Fact]
    public async Task Lookup_Is_Case_Insensitive_On_Device_And_Network()
    {
        var (reg, dns) = StartFixture();
        await using var _dns = dns;
        var (rcode, answers) = Query(dns, "ALICE.WORK.IDNET.");
        Assert.Equal(DnsWire.RcodeNoError, rcode);
        Assert.Equal(IPAddress.Parse("100.65.1.10"), Assert.Single(answers).A);
    }

    [Fact]
    public async Task Dotted_Name_Part_Normalizes_To_The_Stored_Label()
    {
        var (reg, dns) = StartFixture();
        await using var _dns = dns;
        reg.UpsertDevice("work", new DeviceStatus("cc33", "alice-pc", "100.65.1.20", true, DateTime.UtcNow, null));
        // "alice.pc" normalizes to "alice-pc" — the same normalization the server applied at registration.
        var (rcode, answers) = Query(dns, "alice.pc.work.idnet");
        Assert.Equal(DnsWire.RcodeNoError, rcode);
        Assert.Equal(IPAddress.Parse("100.65.1.20"), Assert.Single(answers).A);
    }

    [Theory]
    [InlineData("ghost.work.idnet")]
    [InlineData("alice.nosuchnet.idnet")]
    [InlineData("work.idnet")]      // bare network label — no device name part
    [InlineData("idnet")]           // the zone apex itself
    public async Task Unknown_Thing_In_Zone_Is_NxDomain(string name)
    {
        var (reg, dns) = StartFixture();
        await using var _dns = dns;
        var (rcode, answers) = Query(dns, name);
        Assert.Equal(DnsWire.RcodeNxDomain, rcode);
        Assert.Empty(answers);
    }

    [Fact]
    public async Task Foreign_Zone_Is_Refused_Not_NxDomain()
    {
        var (reg, dns) = StartFixture();
        await using var _dns = dns;
        // REFUSED (not NXDOMAIN) so a resolver stack that lists us first falls back to the next nameserver.
        var (rcode, _) = Query(dns, "www.example.com");
        Assert.Equal(DnsWire.RcodeRefused, rcode);
    }

    [Fact]
    public async Task Aaaa_In_Zone_Is_NoError_Without_Answer()
    {
        var (reg, dns) = StartFixture();
        await using var _dns = dns;
        var (rcode, answers) = Query(dns, "alice.work.idnet", DnsWire.TypeAAAA);
        Assert.Equal(DnsWire.RcodeNoError, rcode);
        Assert.Empty(answers); // the overlay is IPv4-only
    }

    [Fact]
    public async Task Evicted_Member_Stops_Resolving()
    {
        var (reg, dns) = StartFixture();
        await using var _dns = dns;
        Assert.Equal(DnsWire.RcodeNoError, Query(dns, "alice.work.idnet").Rcode);
        Assert.True(reg.RemoveDevice("work", "aa11"));
        // Offline == NXDOMAIN by construction: the lease may already be handed to someone else.
        Assert.Equal(DnsWire.RcodeNxDomain, Query(dns, "alice.work.idnet").Rcode);
    }

    [Theory]
    [InlineData("Alice Laptop", "alice-laptop")]
    [InlineData("my_host!!", "my-host")]
    [InlineData("  spaced  out  ", "spaced-out")]
    [InlineData("a.b.c", "a-b-c")]
    [InlineData("!!!", "")]
    public void NormalizeName_Maps_Raw_Names_To_Dns_Labels(string raw, string expected) =>
        Assert.Equal(expected, DnsServer.NormalizeName(raw));

    [Fact]
    public void NormalizeName_Caps_At_One_Dns_Label()
    {
        var s = DnsServer.NormalizeName(new string('x', 64));
        Assert.Equal(63, s.Length);
    }
}
