using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Logging;
using IdNet.Core.Protocol;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan startup-connect-self-heal, task 03: per-connection lifecycle lines (accept/close) and handler faults must be visible even when debug lines are filtered out — through the always-on leveled channel injected at construction — a silent client may not hold an open socket forever, and no connection-task exception may escape into unobserved-task noise.
/// Raw TcpClients against a real CoordinationServer with a shrunk firstFrameTimeout (the 30 s production default would make a silent-client test take half a minute), so assertions pin the EXACT line shapes Program.cs maps onto ServerLog.Info/Warn/Error — without launching the server process, whose top-level statements are unreachable from unit tests.</summary>
public sealed class ServerConnTraceabilityTests
{
    /// <summary>FIFO capture of an always-on channel — what Program.cs would hand to ServerLog. ConcurrentQueue because connection tasks enqueue into it from thread-pool threads; its order is exactly emission order, which the ordering assertions below rely on.</summary>
    private sealed class ChannelSink
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message)> _q = new();

        public void Capture(LogLevel level, string message) => _q.Enqueue((level, message));

        /// <summary>Ordered snapshot of everything emitted so far (level + exact text).</summary>
        public IReadOnlyList<(LogLevel Level, string Message)> Lines() => [.. _q];
    }

    /// <summary>A live-server fixture wired to an in-memory ClientStore exactly as production (PerClientKeyTests pattern), plus the always-on log channel under test. No collection attribute needed — nothing here touches AppLog or shared engine state; each fact gets its own server + capture.</summary>
    private sealed class Fixture : IAsyncDisposable
    {
        public ClientStore Clients { get; }
        public CoordinationServer Server { get; }

        /// <summary>The injected always-on channel's sink — every line the server emits on it, in order.</summary>
        public ChannelSink Log { get; }

        private Fixture(CoordinationServer server, ClientStore clients, ChannelSink log) { Server = server; Clients = clients; Log = log; }

        /// <param name="firstFrameTimeout">The bound on the FIRST control-frame read only. Shrunk here so a silent client's close lands within seconds instead of 30 s (the production default); null reproduces that default.</param>
        public static Fixture Create(TimeSpan? firstFrameTimeout)
        {
            var networks = new NetworkStore(null);
            var serverKey = KeyPair.Generate(); // the server static key whose public half the store stamps into configs (production: server-key.json)
            var clients = new ClientStore(null, serverKey.Public);
            // The two task-03 ctor params are appended at the END of the signature so every pre-existing call site compiles unmodified; diag stays null — the verbose sink is deliberately untouched by this feature. `log` outlives this method: connection tasks keep calling into it from thread-pool threads for the fixture's whole life
            var log = new ChannelSink();
            // Method group, not a lambda: no closure to reason about and one construction (no placeholder server to dispose)
            var server = new CoordinationServer(networks.Snapshot(), serverKey, tcpPort: 0, udpPort: 0, clientLookup: clients.FindByNodeId, log: log.Capture, firstFrameTimeout: firstFrameTimeout); // named after a named arg — C# requires it (CS8323)
            server.Start();
            return new Fixture(server, clients, log);
        }

        /// <summary>Mint a per-client record (what the web ui hands out) and return its node key + the server key it dials for RawRegisterAsync.</summary>
        public (KeyPair Kp, byte[] ServerPub, string Network) Mint(string name = "trace-pc")
        {
            var cfg = Clients.CreateClient(name, serverHost: "127.0.0.1");
            return (KeyPair.FromPrivate(Convert.FromHexString(cfg.NodeKeyHex)), Convert.FromHexString(cfg.ServerPubHex), cfg.Network);
        }

        public ValueTask DisposeAsync() => Server.DisposeAsync();
    }

    /// <summary>AC#2 half one: a client that accepts TCP and then sends nothing must not hold an open socket forever. With the bound shrunk to 2 s it is closed by ~that time, and all three lifecycle lines — accept / no-first-frame / close with its (never registered) suffix — arrive at Info through the injected channel in order, and NOTHING else does: a silent client is benign, so no Warn/Error may appear for this scenario.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Silent_Client_Is_Closed_After_First_Frame_Bound_With_Info_Lines()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45)); // generous: the 2 s bound + margin — never let our own budget be what fails this test. Issue #628: 20 s → 45 s so the widened close wait below (25 s) fits inside it on a loaded run
        await using var fx = Fixture.Create(TimeSpan.FromSeconds(2));

        using var conn = NewV4Client(); // InterNetwork on purpose: a default-family client dials through a dual-stack socket whose local endpoint renders [::ffff:127.0.0.1]:X — the server (v4 listener) sees plain 127.0.0.1:X, and our exact-equality assertions need both sides to agree
        await conn.ConnectAsync(new IPEndPoint(IPAddress.Loopback, fx.Server.TcpPort), cts.Token); // connect and then send NOTHING — the incident shape (socket open, no answer)
        string remote = EndpointOf(conn); // what the server's lines will call us

        // Issue #628: 35 s instead of 10 s — the server's 2 s first-frame bound is a thread-pool continuation, and a
        // full-suite run's contention held its close past the old 10 s budget once, and a worse storm held it past the
        // 25 s re-width too (observed: Assert.True false). The budget only bounds how long the bound taking effect may
        // take to surface; the scenario (closed at ~the bound) is unchanged. 35 s carries the stall class with margin,
        // matching the first-frame-close wait in PerClientKeyTests.Silent_First_Frame.
        Assert.True(await WaitClosedAsync(conn, 35_000)); // our side sees EOF/RST within ~2 s of connecting: the bound fired and closed US from their end

        var lines = fx.Log.Lines();
        int acceptIdx = IndexOf(lines, l => l.Level == LogLevel.Info && l.Message == $"tcp: connection from {remote}");
        Assert.True(acceptIdx >= 0, "missing the always-on accept line; captured:\n" + Dump(lines));

        // TotalSeconds with :0 formatting → "2"; em dash is part of the pinned shape (CoordinationServer's timeout line)
        int timeoutIdx = IndexOf(lines, l => l.Level == LogLevel.Info && l.Message == $"tcp: {remote} no first frame within 2s — closing");
        Assert.True(timeoutIdx >= 0, "missing the no-first-frame Info line; captured:\n" + Dump(lines));

        // The close suffix carries WHY this connection ended — (never registered) for a client that sent nothing
        int closeIdx = IndexOf(lines, l => l.Level == LogLevel.Info && l.Message == $"tcp: {remote} closed (never registered)");
        Assert.True(closeIdx >= 0, "missing the always-on close line with its suffix; captured:\n" + Dump(lines));

        Assert.True(acceptIdx < timeoutIdx && timeoutIdx < closeIdx, $"lifecycle lines out of order in:\n{Dump(lines)}"); // one task logs them sequentially — order is part of the forensic value
        Assert.Equal(3, lines.Count); // exactly those three and nothing else: no reaper/UDP/stats noise on a fixture that saw only this connection (diag null → StatsLoop never starts)
    }

    /// <summary>AC#2 half two + AC#1 registered suffix: with the bound shrunk HARDER (1 s) than any real first-frame latency here, a minted-record registration still round-trips to Registered — and after an idle gap LONGER than that same bound, a ping still gets its pong. That second part is what pins "subsequent reads stay unbounded": if the bound were applied past the first read, the session would have been closed during the 2.5 s silence before our ping ever arrived.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Register_Succeeds_Under_A_Shrunken_Bound_And_Session_Outlives_It()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30)); // the 2.5 s deliberate idle gap dominates this budget
        await using var fx = Fixture.Create(TimeSpan.FromSeconds(1));

        (KeyPair kp, byte[] serverPub, string network) = fx.Mint();
        string nodeId = Identity.Display(kp.Id);
        (RawControlConn conn, Registered? reg, RegisterRefusal? rej) = await ControlClient.RawRegisterAsync(fx.Server, kp, serverPub, network, "trace-pc", cts.Token);

        using (conn) // keep the session open across the idle gap below; disposal at block end is what triggers the close line asserted afterwards
        {
            Assert.Null(rej);
            Assert.NotNull(reg); // a healthy round-trip under an aggressive 1 s first-frame bound — it must not have clipped anything

            await Task.Delay(2_500, cts.Token); // longer than the 1 s bound: if ANY read past the first were bounded too, this silence would already have closed us (a "no first frame" line) and our ping below could never get an answer

            var stream = conn.GetStream();
            await ControlFraming.WriteAsync(stream, new ControlPing(), cts.Token); // a LATER read on the same connection: unbounded by design
            Assert.IsType<ControlPong>(await ControlFraming.ReadAsync(stream, cts.Token)); // the session outlived 2.5× its first-frame bound — subsequent reads are still open

        }

        // What the server calls us: taken from ITS OWN accept line rather than our socket's LocalEndPoint — RawRegisterAsync dials with a default-family TcpClient (shared helper), whose local endpoint may render v4-mapped-v6 ([::ffff:127.0.0.1]:X) on dual-stack stacks while the server logs plain 127.0.0.1:X. Single-connection fixture ⇒ whatever address that line carries is ours by construction
        string remote = await RemoteFromAcceptLineAsync(fx.Log, cts.Token);

        // The close line is logged by the fire-and-forget handler AFTER it processes our FIN — poll for it instead of racing a snapshot (tests 1/3 don't need this: their WaitClosedAsync only returns once that same FIN has landed, which happens after every log call)
        string expectedClose = $"tcp: {remote} closed node={nodeId[..Math.Min(8, nodeId.Length)]}"; // the REGISTERED branch of the suffix (not "(never registered)") — same channel, different reason for ending; [..Min(8,…)] mirrors the server's own truncation
        await ControlClient.WaitUntilAsync(() => fx.Log.Lines().Any(l => l.Message == expectedClose), cts.Token, 5_000);

        var lines = fx.Log.Lines();
        int acceptIdx = IndexOf(lines, l => l.Level == LogLevel.Info && l.Message == $"tcp: connection from {remote}");
        Assert.True(acceptIdx >= 0, "missing the always-on accept line; captured:\n" + Dump(lines));

        int closeIdx = IndexOf(lines, l => l.Level == LogLevel.Info && l.Message == expectedClose);
        Assert.True(closeIdx >= 0, "missing the always-on close line with its registered suffix; captured:\n" + Dump(lines));

        Assert.Equal(2, lines.Count); // accept + close: a successful register emits no lifecycle line of its own (refusals would — via Program's separate RegistrationRefused wiring, not this channel)
    }

    /// <summary>AC#1 + AC#3: garbage that is neither a session m1 nor a sealed data-link hello — exactly what a tampered or foreign client
    /// sends — is refused SILENTLY (plan per-client-keys): an Info line with our remote endpoint and the handshake failure, then a clean close
    /// ((never registered) suffix), no Warn (a probe is expected traffic, not a handler fault) and no unobserved-task noise.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Garbage_First_Frame_Logs_Handshake_Failure_With_Remote_Endpoint_Closes_Cleanly_No_Unobserved_Task()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45)); // #628: outlasts the widened close wait below on a loaded run
        await using var fx = Fixture.Create(null); // the production default (30 s bound): irrelevant here — we send bytes immediately, so this also exercises the null→default ctor path

        var unobserved = new ConcurrentQueue<Exception>();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e) { foreach (var ex in e.Exception.InnerExceptions) { unobserved.Enqueue(ex); } e.SetObserved(); /* we are the observer — keep it from resurfacing as suite noise */ }
        TaskScheduler.UnobservedTaskException += OnUnobserved; // subscribe BEFORE connecting: any escape must be captured from t0 of this scenario

        try
        {
            using var conn = NewV4Client(); // InterNetwork on purpose — same rendering reason as the silent-client test above
            await conn.ConnectAsync(new IPEndPoint(IPAddress.Loopback, fx.Server.TcpPort), cts.Token);
            string remote = EndpointOf(conn);

            // [4-byte BE length][body] — a VALID frame length whose body is neither a data-link hello box nor a session m1. Deterministic bytes. 68 B ≥ nonce+17 so the hello box's TryOpen actually attempts decryption and fails on the tag; too short for an m1, so the handshake refuses it on its length
            var garbage = new byte[68]; for (int i = 0; i < garbage.Length; i++) { garbage[i] = (byte)(i * 37 + 5); }
            var frame = new byte[4 + garbage.Length]; BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(), garbage.Length); garbage.CopyTo(frame, 4);
            await conn.GetStream().WriteAsync(frame, cts.Token);

            Assert.True(await WaitClosedAsync(conn, 35_000)); // #628: 10 s → 35 s, same loaded-run stretch as the silent-client test above (same storm-stalled first-frame-close continuation) — the fault must close our side, not leave it dangling (the incident shape: socket open, no answer)

            var lines = fx.Log.Lines();
            int acceptIdx = IndexOf(lines, l => l.Level == LogLevel.Info && l.Message == $"tcp: connection from {remote}");
            Assert.True(acceptIdx >= 0, "missing the always-on accept line; captured:\n" + Dump(lines));

            // The full refusal shape pinned — remote endpoint AND the handshake failure are what make this forensically useful with debug lines filtered out (em dash included)
            string expectedRefusal = $"tcp: {remote} handshake failed (session handshake: bad message length 68) — closing silently";
            int warnIdx = IndexOf(lines, l => l.Level == LogLevel.Info && l.Message == expectedRefusal);
            Assert.True(warnIdx >= 0, "missing the handshake-failure Info line; captured:\n" + Dump(lines));

            // The finally block still ran: same close shape as every other unregistered connection end
            int closeIdx = IndexOf(lines, l => l.Level == LogLevel.Info && l.Message == $"tcp: {remote} closed (never registered)");
            Assert.True(closeIdx >= 0, "missing the always-on close line with its suffix; captured:\n" + Dump(lines));

            Assert.True(acceptIdx < warnIdx && warnIdx < closeIdx, $"lines out of order in:\n{Dump(lines)}");
            Assert.Equal(3, lines.Count); // accept / refusal / close — nothing else on a fixture that saw only this connection (diag null → the verbose sink stays silent by design)
            Assert.DoesNotContain(lines, l => l.Level >= LogLevel.Warn); // a probe is expected traffic: refused quietly, never a handler fault

            // Belt-and-braces for AC#3: force finalization so any faulted-task holder a regression would leave behind reports within THIS window, then assert nothing did. Filter to the handshake's failure types — other parallel test classes' tasks are not this scenario's concern; the full-suite run covers global noise (AC#3's second half)
            GC.Collect(); GC.WaitForPendingFinalizers(); await Task.Delay(500, cts.Token);

            Assert.DoesNotContain(unobserved, ex => ex is CryptographicFailure or InvalidDataException); // a regression that lets the refusal escape would fault this connection task — it must not be left unobserved
        }
        finally { TaskScheduler.UnobservedTaskException -= OnUnobserved; }
    }

    /// <summary>Waits until the server closes OUR side of the connection (the read completes) or times out; returns whether it did in time. A clean FIN yields 0, an RST surfaces as IOException — both mean "closed", which is what every scenario here asserts. The read runs with NO token so its outcome can always be observed below even after a timeout: abandoning a pending/faulted task would itself create the unobserved-task noise this class exists to prove absent.</summary>
    private static async Task<bool> WaitClosedAsync(TcpClient conn, int timeoutMs)
    {
        var stream = conn.GetStream();
        // ValueTask → Task (the DnsQuery pattern in ControlClient.cs): we must race it against a budget AND observe its outcome either way
        var readTask = stream.ReadAsync(new byte[1], CancellationToken.None).AsTask();

        if (await Task.WhenAny(readTask, Task.Delay(timeoutMs)) != readTask) { conn.Dispose(); await ObserveReadAsync(readTask); return false; } // our own dispose completes the abandoned read deterministically
        await ObserveReadAsync(readTask);
        return true;
    }

    /// <summary>Observes an abandoned/finished read so no faulted task is left unobserved (the noise this class exists to prove absent): both completion shapes mean "closed".</summary>
    private static async Task ObserveReadAsync(Task read) { try { await read; } catch (IOException) { /* RST instead of FIN — the socket is gone either way */ } catch (ObjectDisposedException) { /* our own teardown completed it first — same meaning: closed */ } }

    /// <summary>The endpoint as CoordinationServer's lifecycle lines will render it: the server logs OUR address (its RemoteEndPoint), which is our LOCAL end of this socket — not `conn`'s RemoteEndPoint, that one points at the SERVER. Rendered exactly like the server does (`?.ToString() ?? "?"`) so expected line shapes match byte-for-byte; can only be "?" if the connection never established, which would fail every assertion here anyway.</summary>
    private static string EndpointOf(TcpClient conn) => conn.Client.LocalEndPoint?.ToString() ?? "?";

    /// <summary>A pure IPv4 client socket: a default-family TcpClient dials through a dual-stack socket whose local endpoint renders [::ffff:127.0.0.1]:X, while the v4-listening server logs plain 127.0.0.1:X — InterNetwork keeps both renderings identical for the exact-equality assertions.</summary>
    private static TcpClient NewV4Client() => new(AddressFamily.InterNetwork);

    /// <summary>The remote the SERVER uses for us, read from its own always-on accept line (waits up to 5 s). For scenarios where we can't control our socket's address family — RawRegisterAsync dials with a default-family TcpClient and is shared by many test classes.</summary>
    private static async Task<string> RemoteFromAcceptLineAsync(ChannelSink log, CancellationToken ct)
    {
        const string prefix = "tcp: connection from ";
        await ControlClient.WaitUntilAsync(() => log.Lines().Any(l => l.Message.StartsWith(prefix, StringComparison.Ordinal)), ct, 5_000);
        return log.Lines().First(l => l.Message.StartsWith(prefix, StringComparison.Ordinal)).Message[prefix.Length..];
    }

    private static int IndexOf(IReadOnlyList<(LogLevel Level, string Message)> lines, Func<(LogLevel Level, string Message), bool> match)
    { for (int i = 0; i < lines.Count; i++) { if (match(lines[i])) { return i; } } return -1; } // braces on the single-line body — IDE0011 is an error in this repo (.editorconfig)

    private static string Dump(IReadOnlyList<(LogLevel Level, string Message)> lines) => string.Join("\n", lines.Select(l => $"[{l.Level}] {l.Message}"));
}
