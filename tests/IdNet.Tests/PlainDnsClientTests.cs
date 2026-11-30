using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using IdNet.Core.Dns;
using Xunit;

namespace IdNet.Tests;

/// <summary>A loopback DNS server answering on ONE port over both transports (plan dns-forwarding #135): the UDP leg
/// is real UDP to 127.0.0.1, the TCP leg is length-prefixed like RFC 1035 §4.2.2 requires. Acts are scripted per
/// transport (null = silence → the client's deadline fires); exchange counts drive the assertions.</summary>
internal sealed class FakePlainDnsServer : IDisposable
{
    private readonly UdpClient _udp;
    private readonly TcpListener _tcp;
    private readonly CancellationTokenSource _cts = new();

    public volatile Func<byte[], IPEndPoint, byte[]?>? UdpAct; // (query, querier) → response, null = silence
    public volatile Func<byte[], byte[]?>? TcpAct;             // query → response, null = silence
    public int UdpExchanges;
    public int TcpExchanges;
    public int Port { get; }

    public FakePlainDnsServer()
    {
        _tcp = new TcpListener(IPAddress.Loopback, 0);
        _tcp.Start();
        Port = ((IPEndPoint)_tcp.LocalEndpoint).Port;
        _udp = new UdpClient(AddressFamily.InterNetwork);
        try
        {
            _udp.Client.Bind(new IPEndPoint(IPAddress.Loopback, Port)); // same port on both transports, like a real server
        }
        catch (SocketException)
        {
            Dispose();
            throw; // the OS gave TCP a port UDP just took — a test rerun clears it
        }

        _ = Task.Run(UdpLoop);
        _ = Task.Run(TcpLoop);
    }

    private async Task UdpLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var got = await _udp.ReceiveAsync(_cts.Token);
                Interlocked.Increment(ref UdpExchanges);
                var resp = UdpAct?.Invoke(got.Buffer, got.RemoteEndPoint);
                if (resp is not null)
                {
                    await _udp.SendAsync(resp, got.RemoteEndPoint, _cts.Token);
                }
            }
            catch (Exception) when (_cts.IsCancellationRequested) { return; }
            catch { /* a garbage datagram is not worth dying over */ }
        }
    }

    private async Task TcpLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _tcp.AcceptTcpClientAsync(_cts.Token); }
            catch (Exception) { return; }
            _ = Task.Run(() => ServeTcpAsync(client));
        }
    }

    private async Task ServeTcpAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var header = new byte[2];
                if (await ReadExactAsync(stream, header) is null) { return; }
                var query = new byte[BinaryPrimitives.ReadUInt16BigEndian(header)];
                if (await ReadExactAsync(stream, query) is null) { return; }
                Interlocked.Increment(ref TcpExchanges);
                var resp = TcpAct?.Invoke(query);
                if (resp is null) { return; }
                var framed = new byte[resp.Length + 2];
                BinaryPrimitives.WriteUInt16BigEndian(framed, (ushort)resp.Length);
                resp.CopyTo(framed.AsSpan(2));
                await stream.WriteAsync(framed);
            }
            catch { /* the client gave up — nothing to say */ }
        }
    }

    private static async Task<byte[]?> ReadExactAsync(NetworkStream stream, byte[] into)
    {
        var got = 0;
        while (got < into.Length)
        {
            var n = await stream.ReadAsync(into.AsMemory(got));
            if (n == 0) { return null; }
            got += n;
        }

        return into;
    }

    public void Dispose()
    {
        _cts.Cancel();
        _udp.Dispose();
        _tcp.Stop();
    }
}

/// <summary>The plain DNS transport (plan dns-forwarding #135): UDP with one retry, TCP on truncation, the platform
/// hooks (mark / protect / the source-port bind seam — tests only since #341), the pinned default, and the error-only
/// stats the forwarder's breaker reads.</summary>
public class PlainDnsClientTests
{
    private static IPEndPoint Ep(FakePlainDnsServer s) => new(IPAddress.Loopback, s.Port);
    private static byte[] Query(ushort id = 1, string name = "example.com") => DnsWire.BuildQuery(id, name, DnsWire.TypeA);
    private static byte[] Answer(string ip, ushort id = 1, string name = "example.com") =>
        DnsWire.BuildResponse(id, name, DnsWire.TypeA, DnsWire.RcodeNoError, true, 60, IPAddress.Parse(ip));

    [Fact]
    public async Task Answers_Over_Udp_Single_Exchange_No_Tcp()
    {
        using var server = new FakePlainDnsServer();
        server.UdpAct = (_, _) => Answer("192.0.2.9");
        using var client = new PlainDnsClient(Ep(server), TimeSpan.FromSeconds(2));
        var answer = await client.ResolveAsync(Query(), default);
        Assert.NotNull(answer);
        Assert.True(DnsWire.TryParseResponse(answer!, out _, out var rcode, out _, out var parsed));
        Assert.Equal(DnsWire.RcodeNoError, rcode);
        Assert.Equal(IPAddress.Parse("192.0.2.9"), Assert.Single(parsed).A);
        Assert.Equal(1, server.UdpExchanges);
        Assert.Equal(0, server.TcpExchanges);
        Assert.Null(client.Stats.LastErrorMessage); // a clean run records nothing
    }

    [Fact]
    public async Task Silence_Times_Out_Retries_Exactly_Once_Then_Reports_Error_Once()
    {
        using var server = new FakePlainDnsServer(); // default: silence
        var events = new List<DohStats>();
        using var client = new PlainDnsClient(Ep(server), TimeSpan.FromMilliseconds(150), retries: 1);
        client.Error += events.Add;
        Assert.Null(await client.ResolveAsync(Query(), default));
        Assert.Equal(2, server.UdpExchanges); // first try + exactly one retry
        Assert.Single(events);                // one event per failed CALL, like DohClient…
        Assert.Equal(2, events[0].ErrorCount); // …whose count is per ATTEMPT — the retry recorded too
        Assert.Contains("timed out", events[0].LastErrorMessage);
    }

    [Fact]
    public async Task Truncated_Udp_Answer_Is_Re_Sent_Over_Tcp_To_The_Same_Endpoint()
    {
        using var server = new FakePlainDnsServer();
        var full = Answer("192.0.2.5");
        var truncated = (byte[])full.Clone();
        truncated[2] |= 0x02; // the TC bit — and a fragment: only the header survives
        byte[]? tcpSaw = null;
        server.UdpAct = (_, _) => truncated[..Math.Min(truncated.Length, 12)]; // header-only fragment answers first
        server.TcpAct = q => { tcpSaw = q; return full; };
        using var client = new PlainDnsClient(Ep(server), TimeSpan.FromSeconds(2));
        var answer = await client.ResolveAsync(Query(), default);
        Assert.Equal(full, answer); // the TCP answer is returned, not the fragment
        Assert.Equal(Query(), tcpSaw); // the SAME query bytes, re-sent
        Assert.Equal(1, server.UdpExchanges);
        Assert.Equal(1, server.TcpExchanges); // once — no retry storm around the TCP leg
    }

    [Fact]
    public async Task Tcp_Leg_Failure_Fails_The_Call_A_Fragment_Is_Never_Served()
    {
        using var server = new FakePlainDnsServer();
        var truncated = Answer("192.0.2.5");
        truncated[2] |= 0x02;
        server.UdpAct = (_, _) => truncated;
        // TcpAct stays null: the server never answers TCP
        using var client = new PlainDnsClient(Ep(server), TimeSpan.FromSeconds(2), retries: 0);
        Assert.Null(await client.ResolveAsync(Query(), default));
        Assert.Equal(1, server.UdpExchanges);
        Assert.Equal(1, server.TcpExchanges);
        Assert.Contains("truncated", client.Stats.LastErrorMessage);
    }

    [Fact]
    public async Task Protect_Hook_Runs_On_Every_Socket_And_Source_Range_Bind_Lands_Inside_It() // task 10/12 seams
    {
        using var server = new FakePlainDnsServer();
        IPEndPoint? querier = null;
        server.UdpAct = (_, from) => { querier = (IPEndPoint)from; return Answer("192.0.2.1"); };
        var protectedCount = 0;
        using var client = new PlainDnsClient(Ep(server), TimeSpan.FromSeconds(2),
            protectSocket: _ => { Interlocked.Increment(ref protectedCount); return true; },
            sourcePortRange: _ => 54000); // the macOS guard's base port (task 12)
        Assert.NotNull(await client.ResolveAsync(Query(), default));
        Assert.Equal(1, protectedCount);
        Assert.NotNull(querier);
        Assert.InRange(querier!.Port, 54000, 54000 + PlainDnsClient.SourceRangeWidth - 1); // bound INSIDE the excluded range
    }

    [Fact]
    public void Default_Source_Port_Range_Is_Null_On_Any_Runner() // #341: the macOS fixed-window default is retired — a default-built client dials with ephemeral source ports off every OS; the pin asserts the decision directly, so it holds off-macOS CI
    {
        Assert.Null(PlainDnsClient.DefaultSourcePortRange);
    }

    [Fact]
    public async Task Concurrent_Default_Builds_Answer_Without_Source_Port_Collisions() // #341 regression: pre-fix the macOS default bound every dial into one 16-port window, so parallel lookups collided in bind() before reaching the network (EADDRINUSE → breaker churn)
    {
        using var server = new FakePlainDnsServer();
        server.UdpAct = (_, _) => Answer("192.0.2.31");
        var events = new List<DohStats>();
        using var client = new PlainDnsClient(Ep(server), TimeSpan.FromSeconds(2), retries: 0); // the default shape: no sourcePortRange seam
        client.Error += events.Add;
        var first = client.ResolveAsync(Query(1, "a.test"), default);
        var second = client.ResolveAsync(Query(2, "b.test"), default);
        var answers = await Task.WhenAll(first, second);
        Assert.All(answers, Assert.NotNull); // macOS bursts: A+AAAA, several names in parallel — both answers arrive
        Assert.Equal(2, server.UdpExchanges);
        Assert.Empty(events); // no provider-error event …
        Assert.DoesNotContain("in use", client.Stats.LastErrorMessage ?? ""); // …and no EADDRINUSE recorded
    }

    [Fact]
    public void Default_Factory_Binds_Plain_Slots_To_PlainDnsClient_With_The_Linux_Mark_Flag() // seam proof, mirrors the DoH mark-flag test
    {
        var plain = new DnsForwarder.Provider("192.0.2.7:5353", null, new IPEndPoint(IPAddress.Parse("192.0.2.7"), 5353));
        var doh = new DnsForwarder.Provider("https://p.test/dns-query");
        using var fwd = new DnsForwarder([plain, doh]);
        var plainClient = Assert.IsType<PlainDnsClient>(fwd.ProviderTransport("192.0.2.7:5353")); // a plain entry never builds a DohClient
        Assert.Equal(new IPEndPoint(IPAddress.Parse("192.0.2.7"), 5353), plainClient.Endpoint);
        Assert.Equal(OperatingSystem.IsLinux(), plainClient.UsesSocketMark); // the escape flag follows the OS, like DoH's
        Assert.IsType<DohClient>(fwd.ProviderTransport("https://p.test/dns-query")); // URL slots keep the DoH client
        Assert.Null(fwd.ProviderClient("192.0.2.7:5353")); // and plain slots have no DoH handle to re-pin through
    }

    [Fact]
    public async Task Udp_Answer_From_A_Foreign_Source_Endpoint_Is_Dropped()
    {
        // spec #278: the upstream socket stays silent; a DIFFERENT local port answers the query with a perfectly
        // well-formed response — the source check is the transport's only origin verification, and it must drop this.
        using var upstream = new UdpClient(AddressFamily.InterNetwork);
        upstream.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var upstreamEp = (IPEndPoint)upstream.Client.LocalEndPoint!;
        using var impostor = new UdpClient(AddressFamily.InterNetwork);
        impostor.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        var querierSeen = new TaskCompletionSource<IPEndPoint>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            var got = await upstream.ReceiveAsync();
            querierSeen.TrySetResult(got.RemoteEndPoint);
            // the upstream itself never answers — only the impostor does
        });

        using var client = new PlainDnsClient(upstreamEp, TimeSpan.FromMilliseconds(800), retries: 0, useSocketMark: false);
        var resolve = client.ResolveAsync(Query(7, "spoof.test"), CancellationToken.None);
        var querier = await querierSeen.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await impostor.SendAsync(Answer("192.0.2.77", 7, "spoof.test"), querier);

        Assert.Null(await resolve.WaitAsync(TimeSpan.FromSeconds(5))); // the impostor's source port is not the endpoint — dropped, and the silent real upstream leaves only the deadline
    }
}
