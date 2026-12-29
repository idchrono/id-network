using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using IdNet.Core.Crypto;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;

namespace IdNet.Tests;

/// <summary>Regression for #250: <c>ConnectAndRegisterAsync</c> created the control <see cref="TcpClient"/> up front and
/// never disposed it on ANY pre-return throw (connect failure, refused handshake, m2 timeout, <c>ApplyRegistration</c>
/// throwing) — with a persistent failure the reconnect loop re-dialing every ≤30 s leaked one socket per round — and a
/// throw after the plane swap left <c>_udpPlane</c>/<c>_linkPlane</c> riding the keys of a registration the caller sees
/// as FAILED. Now every throw restores the planes to their exact pre-attempt state and closes the socket. The
/// <see cref="MeshNode.Options.ProtectSocket"/> seam captures each attempt's control socket: it fires once per node with
/// the UDP socket (at construction) and with <c>control.Client</c> immediately before every dial — so the control socket
/// is the LAST socket captured by a failed attempt. Plane observation is reflection on the private fields (precedent:
/// SecurityServiceTests).</summary>
public class MeshNodeConnectLeakTests
{
    /// <summary>Issue AC1: N failed connect attempts against a refusing endpoint leave no live socket behind, and a node
    /// dialing the real server afterwards still registers.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Refused_Dials_Dispose_The_Control_Socket_And_A_Later_Registration_Still_Works()
    {
        await using var fx = MeshServerFixture.Create();
        var closedPort = ClosedLoopbackPort(); // nothing listens: the kernel answers with RST, the connect fails fast

        for (var i = 0; i < 5; i++)
        {
            var sockets = new List<Socket>();
            var (tun, _) = LoopbackTun.CreatePair();
            await using var node = fx.Node(tun, with: o => o with
            {
                ServerControlTcp = new IPEndPoint(IPAddress.Loopback, closedPort),
                ProtectSocket = CaptureInto(sockets),
            });
            await Assert.ThrowsAsync<SocketException>(() => node.StartAsync(CancellationToken.None));
            Assert.True(SocketDisposed(LastSocket(sockets)), $"attempt {i + 1}: the failed dial left its control socket open");
        }

        var (tun2, _) = LoopbackTun.CreatePair();
        await using var ok = fx.Node(tun2); // the refusals must not have cost the process anything: a later success still works
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await ok.StartAsync(cts.Token);
        Assert.NotNull(ok.OverlayIp);
    }

    /// <summary>The refusal class the in-session revoke loop hits forever (issue Context): the server reads m1 and closes
    /// without m2 → HandshakeRejectedException — the socket must not survive it.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Refused_Handshake_Disposes_The_Control_Socket()
    {
        await using var fx = MeshServerFixture.Create();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        _ = Task.Run(async () => // accept, consume m1 (so the close lands as an EOF on the client's m2 read, not a write reset), answer nothing
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(cts.Token);
                var stream = client.GetStream();
                var header = new byte[4];
                await stream.ReadExactlyAsync(header, cts.Token); // [4-byte BE len][m1]
                var n = BinaryPrimitives.ReadInt32BigEndian(header);
                await stream.ReadExactlyAsync(new byte[n], cts.Token);
                client.Dispose(); // the silent refusal: EOF where m2 was expected
            }
            catch { /* the client's observed failure is what the test asserts */ }
        });

        var sockets = new List<Socket>();
        var (tun, _) = LoopbackTun.CreatePair();
        await using var node = fx.Node(tun, with: o => o with
        {
            ServerControlTcp = new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port),
            ProtectSocket = CaptureInto(sockets),
        });

        await Assert.ThrowsAsync<HandshakeRejectedException>(() => node.StartAsync(cts.Token));
        Assert.True(SocketDisposed(LastSocket(sockets)), "the refused handshake left its control socket open");
    }

    /// <summary>The timeout leak path (issue Context: "m2 timeout"): a hanging endpoint that never answers m2 must end
    /// with TimeoutException AND a closed socket. This test carries the suite's one ~10 s wait — the handshake response
    /// timeout in ConnectAndRegisterAsync is hardcoded.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Hanging_Handshake_Times_Out_And_Disposes_The_Control_Socket()
    {
        await using var fx = MeshServerFixture.Create();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var held = new TaskCompletionSource<TcpClient>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90)); // #628: the product's 10 s register-timeout conversion (ControlPlaneLink) rides the thread pool; a storm-starved continuation can land it past a 30 s cts, which would surface as OCE instead of the expected TimeoutException — widen so the product's timeout fires first
        _ = Task.Run(async () => // accept, take m1, then go silent — the middlebox black hole
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(cts.Token);
                var header = new byte[4];
                await client.GetStream().ReadExactlyAsync(header, cts.Token);
                held.TrySetResult(client); // deliberately NOT answered
            }
            catch { held.TrySetCanceled(cts.Token); }
        });

        var sockets = new List<Socket>();
        var (tun, _) = LoopbackTun.CreatePair();
        await using var node = fx.Node(tun, with: o => o with
        {
            ServerControlTcp = new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port),
            ProtectSocket = CaptureInto(sockets),
        });

        await Assert.ThrowsAsync<TimeoutException>(() => node.StartAsync(cts.Token));
        Assert.True(SocketDisposed(LastSocket(sockets)), "the handshake timeout left its control socket open");
        (await held.Task.WaitAsync(TimeSpan.FromSeconds(5))).Dispose(); // release the scripted black hole
    }

    /// <summary>Issue AC2 on the caller path: a server that completes the real Noise handshake but answers a Registered
    /// the client cannot APPLY (no Subnet) — ApplyRegistration throws AFTER the plane swap. The exception must surface
    /// and the planes must be exactly the pre-attempt state (never a first connect "registered" on dead keys).</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Unappliable_Registration_Surfaces_And_Leaves_The_Planes_At_Their_Pre_Attempt_State()
    {
        await using var fx = MeshServerFixture.Create();
        await using var scripted = new ScriptedControlServer(fx.ServerKey);
        scripted.Enqueue(Registration("100.64.9.9") with { Subnet = null }); // full handshake, m2 that ApplyRegistration rejects
        var sockets = new List<Socket>();
        var (tun, _) = LoopbackTun.CreatePair();
        await using var node = fx.Node(tun, with: o => o with
        {
            ServerControlTcp = scripted.EndPoint,
            ProtectSocket = CaptureInto(sockets),
        });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => node.StartAsync(cts.Token));
        Assert.Contains("Subnet", failure.Message, StringComparison.Ordinal); // the exception surfaces verbatim
        Assert.Null(PlaneField(node, "_udpPlane")); // captured and restored: a never-successfully-registered node has no plane
        Assert.Null(PlaneField(node, "_linkPlane"));
        Assert.True(SocketDisposed(LastSocket(sockets)), "the failed registration left its control socket open");
    }

    /// <summary>Issue AC2 where the half-swap actually bites: a reconnect whose handshake completes but whose registration
    /// fails must NOT leave the live node riding the failed session's datagram keys while its control channel is gone —
    /// the previous registration's plane instances stay installed (the supervisor narrates the failure and retries).</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Failed_ReRegistration_Restores_The_Pre_Attempt_Planes()
    {
        await using var fx = MeshServerFixture.Create();
        await using var scripted = new ScriptedControlServer(fx.ServerKey);
        scripted.Enqueue(Registration("100.64.9.1")); // dial 1 (StartAsync): a good registration
        scripted.Enqueue(Registration("100.64.9.2") with { Subnet = null }); // dial 2: handshake ok, registration fails after the swap
        scripted.RejectRest = true; // later retries refuse before m2 — planes stay restored while the supervisor backs off
        var sockets = new List<Socket>();
        var diag = new ConcurrentQueue<string>();
        var (tun, _) = LoopbackTun.CreatePair();
        await using var node = fx.Node(tun, with: o => o with
        {
            ServerControlTcp = scripted.EndPoint,
            ProtectSocket = CaptureInto(sockets),
            Diag = m => diag.Enqueue(m),
        });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await node.StartAsync(cts.Token);
        var udpPlane = PlaneField(node, "_udpPlane");
        var linkPlane = PlaneField(node, "_linkPlane");
        Assert.NotNull(udpPlane); // the good registration installed its planes

        node.ForceReconnect(); // scripted network change: the supervisor re-dials, the scripted endpoint poisons that registration
        await ControlClient.WaitUntilAsync(() => diag.Any(m => m.Contains("reconnect attempt #1 failed")), cts.Token, 20_000);

        Assert.Same(udpPlane, PlaneField(node, "_udpPlane")); // the same instances as before the attempt — never half-swapped onto the failed session
        Assert.Same(linkPlane, PlaneField(node, "_linkPlane"));
        Assert.True(SocketDisposed(LastSocket(sockets)), "the failed re-registration left its control socket open");
    }

    // ---- helpers ---------------------------------------------------------------------------------------------

    private static Registered Registration(string ip) => new()
    {
        AssignedIp = ip,
        Subnet = "100.64.0.0/16",
        ServerVersion = "test",
        Peers = [],
        DataToken = Convert.ToHexString(new byte[32]), // hex of 32 random bytes per the contract — the scripted server is deterministic
    };

    private static int ClosedLoopbackPort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop(); // free it again: connects to it answer RST
        return port;
    }

    private static Func<Socket, bool> CaptureInto(List<Socket> into) => s =>
    {
        lock (into)
        {
            into.Add(s);
        }

        return true; // this is a capture, not a protect
    };

    private static Socket LastSocket(List<Socket> into)
    {
        lock (into)
        {
            Assert.NotEmpty(into);
            return into[^1];
        }
    }

    /// <summary>The disposed-state probe: <see cref="Socket.Available"/> throws <see cref="ObjectDisposedException"/> once
    /// the socket is closed (<see cref="Socket.Handle"/> deliberately stays silent on .NET), and the captured reference
    /// itself keeps the socket alive, so this is deterministic — no GC-finalizer race.</summary>
    private static bool SocketDisposed(Socket socket)
    {
        try
        {
            _ = socket.Available;
            return false;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }

    private static object? PlaneField(MeshNode node, string name) =>
        typeof(MeshNode).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(node);

    /// <summary>A scripted control endpoint that speaks the real server side of the Noise IK handshake under the fixture
    /// server's key and answers m2 with whatever <see cref="Registered"/> the test queued (valid or unappliable). With
    /// <see cref="RejectRest"/> set, connections beyond the queue are refused after m1 (EOF, no swap in the client).</summary>
    private sealed class ScriptedControlServer : IAsyncDisposable
    {
        private readonly KeyPair _serverKey;
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly ConcurrentQueue<byte[]> _payloads = new();
        private readonly ConcurrentBag<TcpClient> _clients = [];
        private readonly CancellationTokenSource _cts = new();

        public ScriptedControlServer(KeyPair serverKey)
        {
            _serverKey = serverKey;
            _listener.Start();
            _ = Task.Run(AcceptLoop);
        }

        /// <summary>Connections beyond the scripted queue are refused after m1 (EOF, no m2) — they never swap planes.</summary>
        public bool RejectRest { get; set; }

        public IPEndPoint EndPoint => (IPEndPoint)_listener.LocalEndpoint;

        public void Enqueue(Registered registered) => _payloads.Enqueue(ControlFraming.Serialize(registered));

        private async Task AcceptLoop()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                    _clients.Add(client); // every socket we ever accept is closed by DisposeAsync — ControlSession never owns one
                    var scripted = _payloads.TryDequeue(out var payload) ? ServeAsync(client, payload) : RejectRest ? RefuseAsync(client) : CloseAsync(client);
                    _ = Task.Run(async () =>
                    {
                        try { await scripted; } catch { /* the client asserts on its own observed failure */ }
                    });
                }
            }
            catch (OperationCanceledException) { /* disposal */ }
        }

        private async Task ServeAsync(TcpClient client, byte[] m2Payload)
        {
            var incoming = await ControlSession.AcceptAsync(client.GetStream(), _serverKey.Private, _cts.Token);
            await incoming.CompleteAsync(m2Payload, _cts.Token); // m2 carries the Registered; the channel stays open until disposal
        }

        private async Task RefuseAsync(TcpClient client)
        {
            var m1 = await ReadM1Async(client);
            ControlSession.Accept(client.GetStream(), m1, _serverKey.Private).Abort(); // authenticate m1, answer nothing
            client.Dispose(); // EOF where m2 was expected — the client's swap site is never reached
            await Task.CompletedTask;
        }

        private static Task CloseAsync(TcpClient client)
        {
            client.Dispose();
            return Task.CompletedTask;
        }

        private async Task<byte[]> ReadM1Async(TcpClient client)
        {
            var stream = client.GetStream();
            var header = new byte[4];
            await stream.ReadExactlyAsync(header, _cts.Token); // [4-byte BE len][m1]
            var m1 = new byte[BinaryPrimitives.ReadInt32BigEndian(header)];
            await stream.ReadExactlyAsync(m1, _cts.Token);
            return m1;
        }

        public ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            while (_clients.TryTake(out var client))
            {
                client.Dispose();
            }

            return ValueTask.CompletedTask;
        }
    }
}
