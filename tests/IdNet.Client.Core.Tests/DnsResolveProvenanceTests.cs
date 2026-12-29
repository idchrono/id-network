using System.Net;
using IdNet.Client.Tunnel;
using IdNet.Core.Coordination;
using IdNet.Core.Dns;
using Xunit;

namespace IdNet.Tests;

/// <summary><see cref="DnsServer.ResolveAsync"/> (spec #300 route trace): the trace resolves its host through the
/// session resolver's own query path and learns who answered — mesh directory or forwarder entry, cache hit or not —
/// while the observation sink records the answer exactly as for a browser's lookup. Upstreams are scripted
/// <see cref="IDnsTransport"/>s wired through the forwarder's transport factory; no network is dialed.</summary>
public class DnsResolveProvenanceTests
{
    private const string First = "https://first.test/dns-query";
    private const string Second = "https://second.test/dns-query";

    private static readonly IPAddress Ip1 = IPAddress.Parse("192.0.2.10");
    private static readonly IPAddress Ip2 = IPAddress.Parse("192.0.2.11");

    /// <summary>A scripted upstream: <c>null</c> answer = a failed dial (the forwarder fails over).</summary>
    private sealed class ScriptedTransport(Func<byte[], byte[]?> answer) : IDnsTransport
    {
        public int Dials;

        public Task<byte[]?> ResolveAsync(byte[] query, CancellationToken ct)
        {
            Interlocked.Increment(ref Dials);
            return Task.FromResult(answer(query));
        }

        public DohStats Stats => new(null, 0, null);

        public void Dispose() { }
    }

    private static ScriptedTransport Dead() => new(_ => null);

    private static ScriptedTransport Answers(params IPAddress[] ips) =>
        new(q => DnsWire.BuildAnswerResponse(q, DnsWire.RcodeNoError, ips.Select(ip => (DnsWire.TypeA, 300, (IPAddress?)ip, (string?)null)).ToList()));

    private static DnsServer Resolver(ScriptedTransport first, ScriptedTransport second, IDeviceDirectory? directory = null,
        Action<string, IReadOnlyList<IPAddress>, int>? observe = null)
    {
        var byEntry = new Dictionary<string, IDnsTransport> { [First] = first, [Second] = second };
        var forwarder = new DnsForwarder([new DnsForwarder.Provider(First), new DnsForwarder.Provider(Second)], null, (p, _) => byEntry[p.Entry]);
        return new DnsServer(directory ?? new InMemoryNetworkRegistry(), 0, null, DnsServer.ForwardMode.Doh, forwarder,
            IPAddress.Loopback, observe);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Forwarded_name_names_the_answering_entry_and_a_repeat_is_a_cache_hit()
    {
        var first = Dead();
        var second = Answers(Ip1, Ip2);
        await using var dns = Resolver(first, second);

        var cold = await dns.ResolveAsync("example.com", CancellationToken.None);
        Assert.Equal(DnsResolution.Forwarder, cold.Resolver);
        Assert.Equal(Second, cold.AnsweredBy); // the first entry failed over to the second
        Assert.False(cold.FromCache);
        Assert.Equal(new[] { Ip1, Ip2 }, cold.Addresses);
        Assert.Null(cold.Error);

        var warm = await dns.ResolveAsync("example.com", CancellationToken.None);
        Assert.True(warm.FromCache);
        Assert.Equal(Second, warm.AnsweredBy); // the entry that filled the cache
        Assert.Equal(new[] { Ip1, Ip2 }, warm.Addresses);
        Assert.Equal((1, 1), (first.Dials, second.Dials)); // the repeat touched no upstream
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Resolving_records_the_observation_a_browser_lookup_would()
    {
        using var map = new IpDomainMap();
        await using var dns = Resolver(Dead(), Answers(Ip1, Ip2), observe: map.Record);

        await dns.ResolveAsync("example.com", CancellationToken.None);

        Assert.Equal(new[] { "example.com" }, map.DomainsFor(Ip1));
        Assert.Equal(new[] { "example.com" }, map.DomainsFor(Ip2));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Mesh_name_answers_from_the_directory_without_touching_the_forwarder()
    {
        var reg = new InMemoryNetworkRegistry();
        reg.UpsertDevice(new DeviceStatus("bb01", "box", "100.64.0.7", true, DateTime.UtcNow));
        var first = Answers(Ip1);
        var second = Answers(Ip2);
        await using var dns = Resolver(first, second, reg);

        var r = await dns.ResolveAsync("box.work.idnet", CancellationToken.None);

        Assert.Equal(DnsResolution.MeshDirectory, r.Resolver);
        Assert.Equal(new[] { IPAddress.Parse("100.64.0.7") }, r.Addresses);
        Assert.Null(r.AnsweredBy);
        Assert.Null(r.Error);
        Assert.Equal((0, 0), (first.Dials, second.Dials)); // mesh names never leave the machine
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Zone_only_resolver_sends_a_foreign_name_back_to_the_OS_resolver()
    {
        await using var dns = new DnsServer(new InMemoryNetworkRegistry(), 0, bind: IPAddress.Loopback);

        var r = await dns.ResolveAsync("example.com", CancellationToken.None);

        Assert.Equal(DnsResolution.None, r.Resolver);
        Assert.Empty(r.Addresses);
        Assert.False(string.IsNullOrEmpty(r.Error));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Exhausted_chain_is_an_error_with_no_addresses()
    {
        await using var dns = Resolver(Dead(), Dead());

        var r = await dns.ResolveAsync("example.com", CancellationToken.None);

        Assert.Equal(DnsResolution.Forwarder, r.Resolver);
        Assert.Null(r.AnsweredBy);
        Assert.Empty(r.Addresses);
        Assert.Contains("SERVFAIL", r.Error);
    }
}
