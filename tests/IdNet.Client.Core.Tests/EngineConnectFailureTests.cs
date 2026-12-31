using System.Net;
using System.Net.Sockets;
using IdNet.Client;
using IdNet.Client.Platform;
using IdNet.Client.Tunnel;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Mesh;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan startup-connect-self-heal, the Engine half (task 01): every connect attempt that fails before reaching Connected
/// emits ConnectFailed exactly once with a typed Fatal flag — transient for register silence past its timeout and socket/DNS errors
/// around dial/write/read (and any other unexpected fault), fatal ONLY for a server-side rejection (the server dropping our handshake
/// right after m1 — <see cref="HandshakeRejectedException"/>, plan per-client-keys). The status line wording is byte-identical to the pre-feature behavior (FailAsync untouched); classification rides
/// along as additive metadata only. Driven end-to-end through a real Engine on a recording platform — dead control port (socket error),
/// silent listener that accepts but never answers (register timeout) and a live CoordinationServer dropping the handshake of an unknown key,
/// a revoked device or a config with the wrong server key (rejection).</summary>
[Collection("engine-shared")] // shares process-wide client statics (AppLog surface / ConfigPaths override / Console capture / ClientHost hook-store / ACL seams) — serialized with the other shared-statics classes (spec #617 split; xUnit allows one collection per class and these states are transitively connected)
public sealed class EngineConnectFailureTests
{
    /// <summary>A refused dial is transient: ConnectFailed fires once with Fatal=false and whatever text today's stringification already
    /// produced (the status line must keep it verbatim).</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Refused_Dial_Fires_Transient_ConnectFailed_And_Status_Line_Keeps_Todays_Wording()
    {
        var engine = NewEngine();
        Engine.ConnectFailureInfo? info = null; int fired = 0;
        engine.ConnectFailed += i => { Interlocked.Increment(ref fired); info = i; };
        try
        {
            // A deliberately dead control port on loopback: deterministic "never really connects" without a server fixture (the DesiredConnectionStateTests pattern)
            Assert.Null(engine.Connect(new ConnectParams("test", "127.0.0.1", 1, 1, KeyPair.Generate().Public, new string('a', 64)
, NetworkInfo.DefaultNetworkId, null)));

            await Wait.UntilAsync(() => info, i => engine.State == TunnelState.Idle, TimingBudget.Beat(2250)); // the typed shape: the failure event IS the produced outcome; the deadline (45 s as sampling-beat ratios) waits out MeshNode's hard-coded 10 s register timeout first — a miss here is a test failure with a clear message

            Assert.False(info!.Fatal); // a refused dial may be a transient blip — worth retrying while desire stands
            Assert.NotNull(info.Reason);
            Assert.NotEqual(HandshakeRejectedText, info.Reason); // a dead port is not a refused handshake
            Assert.Equal($"error: {info.Reason}", engine.Status); // the status line keeps today's exact wording, built from the SAME text the event carries
            Assert.Contains($"connect failed: {info.Reason}", AppLog.Snapshot()); // FailAsync's log line — unchanged by this feature
            Assert.Contains(AppLog.Entries(), e => e.Message == $"connect failed: {info.Reason}" && e.Level == IdNet.Core.Logging.LogLevel.Error); // a failed connect is an error, not info
            Assert.Equal(1, fired); // exactly one emission per failed attempt
        }
        finally { engine.Shutdown(); }
    }

    /// <summary>A server that accepts the TCP connection but never answers our register hits MeshNode's 10 s response timeout — the exact
    /// incident class behind this plan. Transient by definition (register silence), and the event must carry TimeoutException's message verbatim.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Silent_Server_Register_Timeout_Fires_Transient_With_MeshNodes_Message()
    {
        var engine = NewEngine();
        // The silent server: accepts every connection, never reads or writes — the register frame dies in its socket buffer. Accepted clients are held open for the test's whole life (a GC'd TcpClient would close the socket and turn silence into a read error).
        using var listenerCts = new CancellationTokenSource();
        var held = new List<TcpClient>();
        var listener = new TcpListener(IPAddress.Loopback, 0); // port 0 → ephemeral: no collision with parallel runs
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        _ = Task.Run(async () => { try { while (true) { var c = await listener.AcceptTcpClientAsync(listenerCts.Token); lock (held) { held.Add(c); } } } catch (OperationCanceledException) { /* test end */ } });

        Engine.ConnectFailureInfo? info = null; int fired = 0;
        engine.ConnectFailed += i => { Interlocked.Increment(ref fired); info = i; };
        try
        {
            Assert.Null(engine.Connect(new ConnectParams("test", "127.0.0.1", port, port, KeyPair.Generate().Public, new string('a', 64)
, NetworkInfo.DefaultNetworkId, null)));

            await Wait.UntilAsync(() => info, i => engine.State == TunnelState.Idle, TimingBudget.Beat(2250)); // > MeshNode's hard-coded 10 s register timeout — the slowest path in this class by design

            Assert.False(info!.Fatal);
            Assert.Equal("coordination server accepted the TCP connection but never answered our register", info.Reason!); // MeshNode's TimeoutException text, preserved through classification into the event
            Assert.Equal($"error: {info.Reason}", engine.Status);
            Assert.Equal(1, fired);
        }
        finally
        {
            listenerCts.Cancel(); // stop accepting; teardown already closed our control connection from its side
            lock (held) { foreach (var c in held) { try { c.Dispose(); } catch { /* already gone */ } } }
        }
    }

    /// <summary>The one user-facing text of a dropped handshake (plan per-client-keys task 09) — spelled out here, not read back from
    /// <see cref="MeshNode.HandshakeRefusedMessage"/>, so a wording drift fails a test instead of silently propagating.</summary>
    private const string HandshakeRejectedText = "the server did not accept the connection — the device may be revoked, or the config is outdated / the server key changed; import a new config";

    /// <summary>A server-side refusal is fatal: an unknown client's handshake is dropped silently after m1 (plan per-client-keys), which
    /// MeshNode surfaces as <see cref="HandshakeRejectedException"/>. Retrying can never heal it — only a new config can.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Unknown_Key_Handshake_Drop_Fires_Fatal_With_The_Import_A_New_Config_Message() // meaningfulness: asserts via AssertHandshakeRejectedAsync (the fatal HandshakeRejectedException wording)
    {
        await using var fx = MeshServerFixture.Create(); // real CoordinationServer + client store, ephemeral ports
        var (cfg, _) = fx.Mint();                        // a REAL record exists — the identity below is deliberately NOT one of them

        // A valid handshake with an unregistered keypair: the server's lookup misses and it closes without answering (ControlConnectionHandler.OnRegister)
        await AssertHandshakeRejectedAsync(fx, cfg, nodeKeyHex: new string('a', 64), serverPubHex: cfg.ServerPubHex);
    }

    /// <summary>A revoked device: its record still exists but is revoked, so the server drops the handshake — same message, same fatal class.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Revoked_Client_Handshake_Drop_Fires_Fatal_With_The_Import_A_New_Config_Message()
    {
        await using var fx = MeshServerFixture.Create();
        var (cfg, _) = fx.Mint();
        Assert.True(fx.Clients.RevokeClient(cfg.ClientId)); // the admin revoked this device before it ever connected

        await AssertHandshakeRejectedAsync(fx, cfg, nodeKeyHex: cfg.NodeKeyHex, serverPubHex: cfg.ServerPubHex);
    }

    /// <summary>An outdated config (the server's key changed since it was minted): the m1 is sealed to a key the server does not hold, it
    /// cannot authenticate it and closes silently — indistinguishable on the wire from a revocation, so the same message.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Wrong_Server_Key_Handshake_Drop_Fires_Fatal_With_The_Import_A_New_Config_Message() // meaningfulness: asserts via AssertHandshakeRejectedAsync (the fatal HandshakeRejectedException wording)
    {
        await using var fx = MeshServerFixture.Create();
        var (cfg, _) = fx.Mint(); // a valid, unrevoked device — only the server key in its config is wrong

        await AssertHandshakeRejectedAsync(fx, cfg, nodeKeyHex: cfg.NodeKeyHex, serverPubHex: KeyPair.Generate().Public.ToHex());
    }

    /// <summary>Connects through a real Engine and asserts the dropped handshake surfaces as exactly <see cref="HandshakeRejectedText"/>:
    /// in the typed event (fatal, fired once) and in the status line the web UI shows — never as the register timeout.</summary>
    private static async Task AssertHandshakeRejectedAsync(MeshServerFixture fx, ClientConfig cfg, string nodeKeyHex, string serverPubHex)
    {
        var engine = NewEngine();
        Engine.ConnectFailureInfo? info = null; int fired = 0;
        engine.ConnectFailed += i => { Interlocked.Increment(ref fired); info = i; };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            Assert.Null(engine.Connect(new ConnectParams("test", "127.0.0.1", fx.Server.TcpPort, fx.Server.UdpPort, Convert.FromHexString(serverPubHex), nodeKeyHex, cfg.Network, null)));

            await Wait.UntilAsync(() => info, i => engine.State == TunnelState.Idle, TimingBudget.Beat(2250));

            Assert.Equal(HandshakeRejectedText, MeshNode.HandshakeRefusedMessage); // one wording everywhere
            Assert.True(info!.Fatal); // config/credential class — retrying while desire stands can never succeed
            Assert.Equal(HandshakeRejectedText, info.Reason!); // the server names no reason on the wire — only that it refused
            Assert.Equal($"error: {HandshakeRejectedText}", engine.Status); // what /api/state's "status" carries to the web UI
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8), $"the refusal must surface on the server's close, not after MeshNode's 10 s register timeout (took {sw.Elapsed})");
            Assert.Equal(1, fired);
        }
        finally { engine.Shutdown(); }
    }

    private static Engine NewEngine() => TestClientApp.CreateEngine(new RecordingPlatform());

    /// <summary>Records kernel-facing calls minimally (the DesiredConnectionStateTests pattern): loopback TUN pair so a session can start; everything else is a no-op because none of it runs before registration fails.</summary>
    private sealed class RecordingPlatform : IClientPlatform
    {
        public string Name => "recording";
        public ITun CreateTun() => LoopbackTun.CreatePair().A;
        public void ConfigureInterface(string iface, IPAddress ip, string subnet, IPAddress? ipv6 = null, string? subnetIpv6 = null) { }
        public void SetupFullTunnel(TunnelRouting r) { }
        public void TeardownFullTunnel(TunnelRouting r) { }
        public string? ExitNodeUnsupported => null;
        public void SetupExitNodeNat() { }
        public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) { }
        public void TeardownDnsRedirect() { }
        public string? LocalExitUnsupported => null;
        public void SetupLocalExitBase(TunnelRouting r) { }
        public void InstallGlobalTunnelDefault() { }
        public void RemoveGlobalTunnelDefault() { }
        public void AddDirectRoute(IPAddress d) { }
        public void AddTunnelRoute(IPAddress d) { }
        public void RemoveDirectRoute(IPAddress d) { }
        public void RemoveTunnelRoute(IPAddress d) { }
        public void AddTunnelPrefixRoute(string cidr) { }
        public void RemoveTunnelPrefixRoute(string cidr) { }
        public void CleanupRouting() { }
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => Task.FromResult<string?>(null); // present for the interface — this test never installs anything
    }
}
