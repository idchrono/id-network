using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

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
        // Issue #628: reserve→bind under parallelism — the OS-assigned port can be taken between this
        // reservation and the UDP bind below (a parallel test's socket wins the gap), giving "Address
        // already in use"; the old contract died on the first collision ("a test rerun clears it"). Each
        // collision now re-reserves a fresh port, bounded so a genuinely exhausted range cannot loop
        // forever; after the bound the original error shape (dispose + rethrow) still surfaces.
        for (var attempt = 0; ; attempt++)
        {
            _tcp = new TcpListener(IPAddress.Loopback, 0);
            _tcp.Start();
            Port = ((IPEndPoint)_tcp.LocalEndpoint).Port;
            _udp = new UdpClient(AddressFamily.InterNetwork);
            try
            {
                _udp.Client.Bind(new IPEndPoint(IPAddress.Loopback, Port)); // same port on both transports, like a real server
                break;
            }
            catch (SocketException)
            {
                if (attempt >= 9) { Dispose(); throw; }
                _udp.Dispose(); // the gap was taken — release both reservations…
                _tcp.Stop();    // …and reserve a fresh port
            }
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
