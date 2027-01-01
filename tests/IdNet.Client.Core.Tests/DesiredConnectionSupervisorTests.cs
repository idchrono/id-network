using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan startup-connect-self-heal, the DesktopApp half: one long-lived desired-state supervisor keeps retrying a standing
/// desire while failures are transient — no busy polling. It acts ONLY when the engine is Idle and not owned by an in-session
/// auto-reconnect loop (which keeps owning mid-budget deaths), takes over exactly where that bounded loop gives up, stops on fatal
/// rejection / explicit disconnect / desired-profile replacement (#351: a different-device import replaces the profile and clears
/// the desire keyed to it), re-targets naturally to a newer connect request because it reads current
/// state at every wake-up, and dies silently with the process. Driven end-to-end through real DesktopApp + Engine instances: dead control
/// ports for deterministic transient failures (refused dial), an in-process CoordinationServer that "comes back" on reserved ports for the
/// self-heal-until-Connected proof, and a live server rejecting an unregistered identity for the fatal class. The injected ~ms-to-2 s
/// backoff schedules keep every test off production's capped-30 s curve.</summary>
[Collection("engine-shared")] // shares process-wide client statics (AppLog surface / ConfigPaths override / Console capture / ClientHost hook-store / ACL seams) — serialized with the other shared-statics classes (spec #617 split; xUnit allows one collection per class and these states are transitively connected)
public sealed class DesiredConnectionSupervisorTests
{
    /// <summary>The incident scenario end-to-end: a start-up restore whose registration fails transiently against a dead port self-heals by itself.
    /// The only thing that changes afterwards is the ENVIRONMENT — an in-process server comes up on exactly those ports; no human touches the app.
    /// Repeated backoff attempts land in the log until Connected.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Start_Up_Restore_With_A_Transient_Failure_Self_Heals_Until_Connected()
    {
        int tcpPort = FreeLoopbackPort(); // reserved, then released: a DEAD control port (deterministic refused dial) that the server can re-bind later
        int udpPort = FreeLoopbackPort();

        using var fx = new Fixture(n => TimeSpan.FromMilliseconds(2)); // constant ~ms schedule — production's curve caps at 30 s per attempt; this test must not wait for it. Several attempts are near-certain to land before the in-process server binds, which is what "repeated" asserts below
        var networks = new NetworkStore(null); // minted BEFORE any server exists — the record outlives it (the production case: clients.json on disk)
        var serverKey = KeyPair.Generate(); // the server static key whose public half the store stamps into configs (production: server-key.json)
        var clients = new ClientStore(null, serverKey.Public);
        var cfg = clients.CreateClient("self-heal", serverHost: "127.0.0.1");

        var p = fx.App.AddProfile(new Profile { Name = "tunnel", Host = "127.0.0.1", TcpPort = tcpPort, UdpPort = udpPort, ServerPubHex = cfg.ServerPubHex, NodeKeyHex = cfg.NodeKeyHex, Network = cfg.Network });

        int transientFailures = 0;
        fx.App.Engine.ConnectFailed += i => { if (!i.Fatal) { Interlocked.Increment(ref transientFailures); } };

        // The desire from the previous process's life + ClientHost's start-up decision. After this line returns, NOTHING in this test touches the app — no human action
        fx.App.ConnectionState.MarkConnected(p.Id);
        Assert.Null(fx.App.TryRestoreConnection(connectAlreadyRequested: false)); // request accepted (validation passed) — registration dies asynchronously against the dead port

        await Wait.UntilAsync(() => Volatile.Read(ref transientFailures) >= 1 && fx.App.Engine.State == TunnelState.Idle, TimingBudget.Beat(1000)); // the initial restore attempt died on the refused dial (a failure event implies its TUN was created — no separate count assertion: at a constant 2 ms schedule a first retry may already be in flight by now)

        var retryLinesBefore = RetryLineCount();
        await Wait.UntilAsync(() => RetryLineCount() - retryLinesBefore >= 2, TimingBudget.Beat(500)); // the repeated backoff attempts really land against the still-dead port FIRST (constant 2 ms schedule ⇒ many fit) — "repeated" below is then a deterministic lower bound, not a race with server bind time

        var server = MeshServerFixture.Create(networks, clients, serverKey, tcpPort, udpPort); // THE environment change: the coordination server comes back on exactly those ports (the 2026-10-20 incident's "server returns" moment)
        try
        {
            await Wait.UntilAsync(() => fx.App.Engine.State == TunnelState.Connected, TimingBudget.Beat(1500)); // a supervisor retry registered against it — no human in between

            Assert.True(fx.Platform.TunCreations >= 2); // at least one attempt beyond the initial restore
            var retries = RetryLineCount() - retryLinesBefore;
            Assert.True(retries >= 2, $"expected repeated backoff attempts in the log before Connected, saw {retries}"); // "log shows backoff attempts until success" (AC) — several failed ones landed during the dead-port window above, then one connected
        }
        finally { await server.DisposeAsync(); }
    }

    /// <summary>A fatal rejection stops retrying after exactly ONE attempt per desire generation, the reason visible in status and log once; a subsequent user Connect starts a fresh generation that is allowed to try again.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Fatal_Rejection_Stops_Retrying_For_The_Generation_And_A_Fresh_Connect_Starts_A_New_One()
    {
        await using var server = MeshServerFixture.Create(); // real server; the profile below is NOT one of its records → "unknown client" (the fatal class)

        int transientFailures = 0, fatalFailures = 0;
        using var fx = new Fixture(n => TimeSpan.FromMilliseconds(5));
        fx.App.Engine.ConnectFailed += i => { if (!i.Fatal) { Interlocked.Increment(ref transientFailures); } else { Interlocked.Increment(ref fatalFailures); } };

        var (cfg, _) = server.Mint(); // a REAL record exists — the identity below is deliberately NOT one of them (the server finds no record for this static key, so it drops the handshake silently — an unknown client)
        var p = fx.App.AddProfile(new Profile { Name = "unknown", Host = "127.0.0.1", TcpPort = server.Server.TcpPort, UdpPort = server.Server.UdpPort, ServerPubHex = cfg.ServerPubHex, NodeKeyHex = new string('a', 64), Network = cfg.Network });

        Assert.Null(fx.App.RequestConnect(p)); // a NON-restore entry point: the request passes validation and is handed to the engine — the rejection arrives asynchronously
        await Wait.UntilAsync(() => Volatile.Read(ref fatalFailures) >= 1 && fx.App.Engine.State == TunnelState.Idle, TimingBudget.Beat(1000));

        Assert.Equal($"error: {IdNet.Core.Mesh.MeshNode.HandshakeRefusedMessage}", fx.App.Engine.Status); // the server drops an unknown key's handshake silently (plan per-client-keys) — the status line carries MeshNode's refusal text verbatim
        var stopLines = () => AppLog.Snapshot().Split('\n').Count(l => l.Contains("desired connect will not retry (fatal):"));
        await Wait.UntilAsync(() => stopLines() >= 1, TimingBudget.Beat(1000)); // the supervisor's evaluation runs on its own task after this wake-up — wait for it before counting (AC "reason visible in log")
        Assert.Equal(1, stopLines()); // logged ONCE for this generation — the reason rides along verbatim
        Assert.Contains(AppLog.Entries(), e => e.Message.StartsWith("desired connect will not retry (fatal):", StringComparison.Ordinal) && e.Level == IdNet.Core.Logging.LogLevel.Error); // a fatal stop does not heal by itself

        await Wait.SettleAsync(TimingBudget.Beat(15), () => fx.Platform.TunCreations == 1); // well past several backoff periods (5 ms schedule): a would-be retry had ample opportunity to fire if fatal did not stop it — the settle fails at once if one does
        Assert.Equal(1, fx.Platform.TunCreations); // exactly ONE attempt per desire generation (AC) — nothing retried the rejection

        Assert.Null(fx.App.RequestConnect(p)); // fixing-then-connecting works again: a NEW user Connect starts a fresh generation…
        await Wait.UntilAsync(() => fx.Platform.TunCreations == 2 && fx.App.Engine.State == TunnelState.Idle, TimingBudget.Beat(1000)); // …and it is allowed to attempt (this one rejects too — the point is that nothing blocked user intent)
        await Wait.UntilAsync(() => stopLines() >= 2, TimingBudget.Beat(1000)); // its rejection's evaluation lands on the supervisor's task after this wake-up — wait for it before counting
        Assert.Equal(2, stopLines()); // exactly once PER generation: gen-1's rejection logged its line when it landed; this fresh connect's own rejection logs a second one for ITS generation — "one per desire" not "one ever" (AC)
    }

    /// <summary>An explicit Disconnect during a backoff wait cancels immediately and synchronously: no retry fires after it, whatever events still arrive.
    /// The 2 s schedule parks the next attempt a full two seconds out, so the snapshot and the press ride within microseconds of the first failure
    /// settling with NO attempt in flight — the 40 ms schedule this replaces let a full-suite-load delay land the press inside a retry's flight (or
    /// inside the supervisor's act, whose stale mark used to resurrect the desire — #589), and the no-post-Disconnect-attempt assertion then raced
    /// the count instead of pinning the cancellation.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Explicit_Disconnect_During_A_Backoff_Wait_Cancels_The_Pending_Retry()
    {
        using var fx = new Fixture(n => TimeSpan.FromSeconds(2)); // the parked-retry schedule: after the first failure settles the next attempt is 2 s out, so the press below lands with no attempt in flight whatever the load (the 40 ms schedule it replaces flaked under full-suite load — #589)

        int transientFailures = 0, fatalFailures = 0;
        fx.App.Engine.ConnectFailed += i => { if (!i.Fatal) { Interlocked.Increment(ref transientFailures); } else { Interlocked.Increment(ref fatalFailures); } };

        var p = fx.AddDeadProfile("tunnel", FreeLoopbackPort()); // a refused dial — the transient class
        Assert.Null(fx.App.RequestConnect(p));
        await Wait.UntilAsync(() => Volatile.Read(ref transientFailures) >= 1 && fx.App.Engine.State == TunnelState.Idle, TimingBudget.Beat(1000)); // first attempt failed; the next one is now parked a full 2 s out (or is being scheduled by this very wake-up — either way it cannot be in flight yet)

        int attemptsAtDisconnect = fx.Platform.TunCreations; // == 1: the user's attempt — the parked retry's deadline is 2 s out, and the snapshot-to-press span below is microseconds, so no attempt can fire inside it
        fx.App.RequestDisconnect(); // the user's explicit "no longer wanted" — synchronous desire clear + generation bump kills whatever is pending
        Assert.False(fx.App.ConnectionState.ConnectOnStart); // the desire is gone at the press itself: next start stays idle

        await Wait.SettleAsync(TimingBudget.Beat(125), () => fx.Platform.TunCreations == attemptsAtDisconnect && !fx.App.ConnectionState.ConnectOnStart); // past the parked retry's 2 s deadline + headroom (2 s schedule × 1.25): a would-be retry had ample opportunity to fire if it were not cancelled — the settle fails at the first attempt or resurrected desire
        Assert.Equal(attemptsAtDisconnect, fx.Platform.TunCreations); // no attempt fired AFTER the disconnect (AC) — and none can from here on until a new user Connect
        Assert.False(fx.App.ConnectionState.ConnectOnStart); // and the desire never came back during the window — a superseded act must not resurrect it (#589)
    }

    /// <summary>#589: the supervisor's act carries the desire generation it acted on. When a superseding intent
    /// (#351 import of a different device here — synchronous, no engine teardown to race; the explicit-Disconnect
    /// shape of the same guard is pinned end-to-end in the test above) bumped the generation before the act's own
    /// RequestConnect ran, the act's success branch must NOT re-mark the cleared desire — before #589 the mark was
    /// unconditional, so a stop landing between the act's final generation re-check and the mark was overwritten and
    /// the supervisor kept retrying after the user said stop (the product race behind this issue's count flake:
    /// attempts kept landing after the disconnect). The act's own in-flight attempt is harmless — it dies against the
    /// dead port and nothing re-arms behind it.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Superseded_Act_Does_Not_Resurrect_A_Replaced_Desire()
    {
        using var fx = new Fixture(n => TimeSpan.FromMilliseconds(40)); // the retry cadence a resurrected desire would pace on — the window below catches several of those periods

        int transientFailures = 0;
        fx.App.Engine.ConnectFailed += i => { if (!i.Fatal) { Interlocked.Increment(ref transientFailures); } };

        var p = fx.AddDeadProfile("tunnel", FreeLoopbackPort());
        Assert.Null(fx.App.RequestConnect(p)); // generation 1 — the desire marks
        await Wait.UntilAsync(() => Volatile.Read(ref transientFailures) >= 1 && fx.App.Engine.State == TunnelState.Idle, TimingBudget.Beat(1000));

        // #351: a different-device import REPLACES the profile — the desire dies with it and the generation bumps,
        // synchronously and with no engine involvement (an explicit Disconnect's async teardown would race the
        // stale-actor call below at the engine's stop epoch, which is not what this pin is about).
        var replaced = fx.App.ImportConfig(new ClientConfig
        {
            Server = "127.0.0.1",
            TcpPort = FreeLoopbackPort(),
            UdpPort = FreeLoopbackPort(),
            ServerPubHex = ControlClient.ServerPubHexPlaceholder,
            Name = "laptop",
            Network = "default",
            ClientId = "c-laptop",
            NodeKeyHex = new string('d', 64),
        }.ToJson());
        Assert.NotEqual(p.Id, replaced.Id);
        Assert.False(fx.App.ConnectionState.ConnectOnStart); // the replaced desire is gone; the generation is now 2

        // The act's request carries the generation it acted on (1) — now stale. Its dial still rides (the engine is
        // Idle and nothing supersedes it), but the success branch must not re-mark the desire for a superseded intent.
        Assert.Null(fx.App.RequestConnect(p, expectedDesireGeneration: 1));
        Assert.False(fx.App.ConnectionState.ConnectOnStart); // the guard skipped the mark — synchronously, at the call itself

        await Wait.UntilAsync(() => Volatile.Read(ref transientFailures) >= 2 && fx.App.Engine.State == TunnelState.Idle, TimingBudget.Beat(1000)); // the act's own attempt died on the dead port and settled

        int tunCreations = fx.Platform.TunCreations;
        await Wait.SettleAsync(TimingBudget.Beat(15), () => fx.Platform.TunCreations == tunCreations && !fx.App.ConnectionState.ConnectOnStart); // 7× the 40 ms backoff: a resurrected desire would pace several retries by now — the settle fails at the first one
        Assert.Equal(tunCreations, fx.Platform.TunCreations); // no attempt followed the act — the replaced desire stays dead (AC)
        Assert.False(fx.App.ConnectionState.ConnectOnStart); // the desire never came back
    }

    /// <summary>Process teardown cancels the supervisor before its next backoff fires: ClientHost's exact order (Engine.Shutdown, then app.Dispose) leaves no live task and no attempt after it.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Process_Dispose_Cancels_The_Supervisor_Before_Its_Next_Backoff()
    {
        var fx = new Fixture(n => TimeSpan.FromSeconds(1)); // 1 s backoff: the failure is observed within tens of ms, so teardown lands inside its wait window with a >900 ms margin — deterministic on any CI. (No `using`: this test disposes manually mid-flight.)

        int transientFailures = 0;
        fx.App.Engine.ConnectFailed += i => { if (!i.Fatal) { Interlocked.Increment(ref transientFailures); } };

        var p = fx.AddDeadProfile("tunnel", FreeLoopbackPort());
        Assert.Null(fx.App.RequestConnect(p));
        await Wait.UntilAsync(() => Volatile.Read(ref transientFailures) >= 1 && fx.App.Engine.State == TunnelState.Idle, TimingBudget.Beat(1000)); // a retry is now pending at +1 s

        int attemptsAtTeardown = fx.Platform.TunCreations;
        fx.App.Engine.Shutdown(); // ClientHost's teardown order: engine first…
        fx.App.Dispose();         // …app second — the supervisor's token cancels silently, race-free against that shutdown (any racing wake-up dies on its own cancellation checks)

        Assert.True(fx.App.DesiredSupervisorStopped); // test seam: from here on no retry can fire, whatever events still arrive
        await Wait.SettleAsync(TimingBudget.Beat(60), () => fx.Platform.TunCreations == attemptsAtTeardown); // past the pending backoff deadline (1 s schedule + 200 ms headroom) — nothing may have fired after teardown (AC "Dispose likewise leaves no live task"); the settle fails at once if something does
        Assert.Equal(attemptsAtTeardown, fx.Platform.TunCreations);

        try { Directory.Delete(fx.Dir, true); } catch { /* temp cleanup */ }
    }

    /// <summary>#351: replacing the desired profile with a different device's import stops a pending retry: the desire
    /// dies with its target (the replaced profile can no longer be the restore target) and no attempt fires after it.
    /// The 2 s schedule parks the next attempt a full two seconds out, so the snapshot and the import ride within
    /// microseconds of the first failure settling with NO attempt in flight — the 40 ms schedule this replaces let a
    /// full-suite-load delay land the import inside a retry's flight, and the no-post-replace-attempt assertion then
    /// raced the count instead of pinning the replacement (#604, the same shape #589 fixed in the Disconnect sibling).</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Replacing_The_Desired_Profile_Stops_A_Pending_Retry()
    {
        using var fx = new Fixture(n => TimeSpan.FromSeconds(2)); // the parked-retry schedule: after the first failure settles the next attempt is 2 s out, so the import below lands with no attempt in flight whatever the load

        int transientFailures = 0;
        fx.App.Engine.ConnectFailed += i => { if (!i.Fatal) { Interlocked.Increment(ref transientFailures); } };

        var desired = fx.AddDeadProfile("wanted", FreeLoopbackPort());
        Assert.Null(fx.App.RequestConnect(desired)); // desire now names it…
        await Wait.UntilAsync(() => Volatile.Read(ref transientFailures) >= 1 && fx.App.Engine.State == TunnelState.Idle, TimingBudget.Beat(1000)); // first attempt failed; the next one is now parked a full 2 s out (or is being scheduled by this very wake-up — either way it cannot be in flight yet)

        int attemptsAtReplace = fx.Platform.TunCreations; // == 1: the user's attempt — the parked retry's deadline is 2 s out, and the snapshot-to-import span below is microseconds, so no attempt can fire inside it
        // …and the user imports a DIFFERENT device — #351 replaces the one profile: the desire keyed to the replaced
        // identity is cleared and the generation bump kills whatever is pending (the import runs OUTSIDE its profile lock
        // so no deadlock with the supervisor's nested read).
        var replaced = fx.App.ImportConfig(new ClientConfig
        {
            Server = "127.0.0.1",
            TcpPort = FreeLoopbackPort(),
            UdpPort = FreeLoopbackPort(),
            ServerPubHex = ControlClient.ServerPubHexPlaceholder,
            Name = "laptop",
            Network = "default",
            ClientId = "c-laptop",
            NodeKeyHex = new string('d', 64),
        }.ToJson());
        Assert.NotEqual(desired.Id, replaced.Id);
        Assert.False(fx.App.ConnectionState.ConnectOnStart); // the desire is gone at the import itself: synchronously cleared, before any window below can race it

        await Wait.SettleAsync(TimingBudget.Beat(125), () => fx.Platform.TunCreations == attemptsAtReplace && !fx.App.ConnectionState.ConnectOnStart); // past the parked retry's 2 s deadline + headroom (2 s schedule × 1.25): a would-be retry had ample opportunity to fire if it were not stopped — the settle fails at the first attempt or resurrected desire
        Assert.Equal(attemptsAtReplace, fx.Platform.TunCreations); // nothing fired AFTER the replacement (AC) — an in-place re-import would have kept the desire; this one replaced its target
        Assert.False(fx.App.ConnectionState.ConnectOnStart); // and the desire never came back during the window — a superseded act must not resurrect it (#589's guard, product side)
    }

    /// <summary>#351: the retarget path is a different-device IMPORT — it replaces the one profile, clears the desire keyed
    /// to the abandoned identity and bumps the generation, so the pending retry for it dies; the next user Connect for the
    /// new profile starts a fresh generation the supervisor retries until its home comes up (proven by reaching Connected
    /// against B's live server after only supervisor actions).</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task An_Import_Retarget_Retires_A_Pending_Retry_And_A_New_Connect_Heals_Its_Own_Profile()
    {
        using var fx = new Fixture(n => TimeSpan.FromSeconds(1)); // 1 s backoff: the user's actions deterministically land INSIDE A's first-retry wait window (>900 ms margin), so no attempt for A can fire after it

        int transientFailures = 0;
        fx.App.Engine.ConnectFailed += i => { if (!i.Fatal) { Interlocked.Increment(ref transientFailures); } };

        // B's identity is minted BEFORE any server exists (the record outlives it, like clients.json on disk). B's ports
        // sit dead for now — the in-process server re-binds them later, and B's config already points at them.
        var networks = new NetworkStore(null);
        var serverKey = KeyPair.Generate(); // the server static key whose public half the store stamps into configs (production: server-key.json)
        var clients = new ClientStore(null, serverKey.Public);
        var cfgB = clients.CreateClient("beta", serverHost: "127.0.0.1");
        int bTcp = FreeLoopbackPort(), bUdp = FreeLoopbackPort(); // reserved now (dead), re-bound by the in-process server later

        var a = fx.App.AddProfile(new Profile { Name = "alpha", Host = "127.0.0.1", TcpPort = FreeLoopbackPort(), UdpPort = FreeLoopbackPort(), ServerPubHex = ControlClient.ServerPubHexPlaceholder, NodeKeyHex = new string('b', 64), Network = NetworkInfo.DefaultNetworkId });

        Assert.Null(fx.App.RequestConnect(a)); // desire names A; its registration dies on the refused dial
        await Wait.UntilAsync(() => Volatile.Read(ref transientFailures) >= 1 && fx.App.Engine.State == TunnelState.Idle, TimingBudget.Beat(1000));

        // #351: the user imports B's config — a DIFFERENT device replaces the one profile: A's desire dies with its
        // identity (cleared, not re-keyed) and the generation bump kills A's pending retry.
        var b = fx.App.ImportConfig((cfgB with { TcpPort = bTcp, UdpPort = bUdp }).ToJson());
        Assert.NotEqual(a.Id, b.Id);
        Assert.False(fx.App.ConnectionState.ConnectOnStart);

        // …and the user connects with the new profile: a fresh generation retries B until its home comes up.
        Assert.Null(fx.App.RequestConnect(b)); // B dials its still-dead port and fails transiently too…
        await Wait.UntilAsync(() => Volatile.Read(ref transientFailures) >= 2 && fx.App.Engine.State == TunnelState.Idle, TimingBudget.Beat(1000));

        var server = MeshServerFixture.Create(networks, clients, serverKey, bTcp, bUdp); // …then the environment changes: B's home comes up. From here on NOTHING in this test touches the app — only a supervisor retry for desire=B can reach Connected
        try
        {
            await Wait.UntilAsync(() => fx.App.Engine.State == TunnelState.Connected, TimingBudget.Beat(1500));

            Assert.Equal("beta", fx.App.Engine.ProfileLabel); // the session that came up is B's — the retargeted desire (AC), reached by a supervisor attempt: A's pending retry died with its generation and no user action followed the switch
            Assert.Equal(3, fx.Platform.TunCreations);        // exactly A#1 + the user's B#2 + ONE supervisor retry for B that connected — nothing retried the abandoned profile after the switch (no stale attempt could even fire: every post-switch decision resolves desire=B)
        }
        finally { await server.DisposeAsync(); }
    }

    /// <summary>No double-retry: while the engine is Connecting/Connected the supervisor performs ZERO actions even though wake-ups flow constantly then — a pending retry dies with its generation when the user's own connect lands, and every state transition through Connected no-ops on the State gate.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_Supervisor_Stays_Idle_Through_Another_Connections_Life_Even_As_Events_Flow()
    {
        using var fx = new Fixture(n => TimeSpan.FromSeconds(1)); // 1 s backoff on A's first retry, so the user's connect deterministically lands INSIDE its wait window (>900 ms margin) — no interleaving can let a supervisor attempt for A fire before it

        int transientFailures = 0;
        fx.App.Engine.ConnectFailed += i => { if (!i.Fatal) { Interlocked.Increment(ref transientFailures); } };

        var networks = new NetworkStore(null); // B's identity is minted BEFORE the server exists (same pattern as the self-heal test)
        var serverKey = KeyPair.Generate(); // the server static key whose public half the store stamps into configs (production: server-key.json)
        var clients = new ClientStore(null, serverKey.Public);
        var cfgB = clients.CreateClient("guard-b", serverHost: "127.0.0.1");

        // A points at a dead port (transient class — its credentials never matter because registration is never reached)
        int aPort = FreeLoopbackPort();
        var a = fx.App.AddProfile(new Profile { Name = "alpha", Host = "127.0.0.1", TcpPort = aPort, UdpPort = aPort, ServerPubHex = ControlClient.ServerPubHexPlaceholder, NodeKeyHex = new string('a', 64), Network = NetworkInfo.DefaultNetworkId });

        Assert.Null(fx.App.RequestConnect(a));
        await Wait.UntilAsync(() => Volatile.Read(ref transientFailures) >= 1 && fx.App.Engine.State == TunnelState.Idle, TimingBudget.Beat(1000)); // A's retry is now pending at +1 s

        var server = MeshServerFixture.Create(networks, clients, serverKey, FreeLoopbackPort(), FreeLoopbackPort()); // B's live home — ephemeral ports are fine here: the profile reads them from the fixture
        try
        {
            int retriesBefore = RetryLineCount(); // AppLog is process-wide and earlier tests in this class left retry lines in its ring — assert on what THIS test adds, not an absolute zero
            var b = fx.App.ImportConfig((cfgB with { TcpPort = server.Server.TcpPort, UdpPort = server.Server.UdpPort }).ToJson()); // #351: the user's new-device import REPLACES A — A's desire dies with it and the generation bump kills A's pending retry…
            Assert.Null(fx.App.RequestConnect(b)); // …then the user's own connect goes Connecting…

            await Wait.UntilAsync(() => fx.App.Engine.State == TunnelState.Connected, TimingBudget.Beat(1500)); // …and settles Connected. Every StateChanged frame in between was a wake-up for the supervisor — all of them no-ops on the State gate (AC "zero actions while State ∈ {Connecting, Connected}")

            await Wait.SettleAsync(TimingBudget.Beat(20), () => fx.Platform.TunCreations == 2 && RetryLineCount() - retriesBefore == 0); // let any stale events drain through the loop after Connected too (400 ms) — the settle fails at once if an attempt or a retry line lands
            Assert.Equal(2, fx.Platform.TunCreations); // exactly A#1 + the user's B — NO supervisor attempt fired during or after that Connecting/Connected life (AC "no double-retry")
            var retries = RetryLineCount() - retriesBefore;
            Assert.Equal(0, retries); // …and none was even attempted: the one pending schedule died with its generation before it could fire
        }
        finally { await server.DisposeAsync(); }
    }

    /// <summary>Plan exit-node-role honesty (#181, AC 8), role direction ONE: a standing desire + the launch line carrying the exit role
    /// (the process flag ClientHost stamps before start-up restore) auto-establishes the session IN THE EXIT ROLE — engine session params
    /// carry ExitNode=true and the platform NAT path fires for it. The role flip needs no code: the desire survives, the new launch line decides.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Start_Up_Restore_With_The_Exit_Role_Reconnects_As_Exit_Node()
    {
        await using var server = MeshServerFixture.Create();
        using var fx = new Fixture(n => TimeSpan.FromMilliseconds(5));
        var (cfg, _) = server.Mint();
        var p = fx.App.AddProfile(new Profile { Name = "exit-role", Host = "127.0.0.1", TcpPort = server.Server.TcpPort, UdpPort = server.Server.UdpPort, ServerPubHex = cfg.ServerPubHex, NodeKeyHex = cfg.NodeKeyHex, Network = cfg.Network });

        fx.App.ExitNode = true; // the process role of THIS (re)start — set before the restore, as ClientHost does from --exit-node
        fx.App.ConnectionState.MarkConnected(p.Id);
        Assert.Null(fx.App.TryRestoreConnection(connectAlreadyRequested: false));

        await Wait.UntilAsync(() => fx.App.Engine.State == TunnelState.Connected && fx.Platform.NatSetups >= 1, TimingBudget.Beat(1500)); // the NAT seam rides the same session-start pump that lands Connected — wait for both, then assert exactness
        Assert.True(fx.App.Engine.ExitNode, "the restored session must carry the exit role baked from the process flag");
        Assert.Equal(1, fx.Platform.NatSetups); // the exit session ran the NAT path…
        Assert.Equal(0, fx.Platform.FullTunnels); // …and not the full-tunnel one
    }

    /// <summary>Plan exit-node-role honesty (#181, AC 8), role direction TWO: the same standing desire WITHOUT the role flag
    /// auto-establishes an ordinary FULL-TUNNEL session — exit role off, no NAT path, the platform full tunnel wired instead.
    /// The pages return to active because /api/state's process-role field reads false (ExitRoleStateTests).</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Start_Up_Restore_Without_The_Role_Reconnects_Full_Tunnel()
    {
        await using var server = MeshServerFixture.Create();
        using var fx = new Fixture(n => TimeSpan.FromMilliseconds(5));
        var (cfg, _) = server.Mint();
        var p = fx.App.AddProfile(new Profile { Name = "consumer", Host = "127.0.0.1", TcpPort = server.Server.TcpPort, UdpPort = server.Server.UdpPort, ServerPubHex = cfg.ServerPubHex, NodeKeyHex = cfg.NodeKeyHex, Network = cfg.Network });

        fx.App.ConnectionState.MarkConnected(p.Id); // no role flag this time — the desire is all the process carries
        Assert.Null(fx.App.TryRestoreConnection(connectAlreadyRequested: false));

        await Wait.UntilAsync(() => fx.App.Engine.State == TunnelState.Connected && fx.Platform.FullTunnels >= 1, TimingBudget.Beat(1500)); // same pump-order discipline as the exit-role sibling
        Assert.False(fx.App.Engine.ExitNode); // every desktop connection is full tunnel unless the launch line says otherwise
        Assert.Equal(0, fx.Platform.NatSetups);
        Assert.Equal(1, fx.Platform.FullTunnels);
    }

    /// <summary>#339 (the retry storm): every self-initiated <c>RequestConnect</c> lands "successful" for milliseconds — the dial only
    /// fails later in the pump — and its success branch zeroes the supervisor's attempt counter. Before #339 that stole the backoff on
    /// every retry: the curve was re-armed at step 1 forever, so the whole OS sequence (leak-guard rebuild, TUN recreate, DNS) ran once
    /// per second for as long as the server stayed down. The injected curve is the supervisor's clock here: the attempt numbers it is
    /// asked to pace must walk 1,2,3,… and the real gaps between attempts must grow with them.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Supervisor_Backoff_Doubles_Across_Its_Own_Retries_And_Never_Sticks_At_The_First_Step()
    {
        var steps = new List<(int Attempt, DateTime At)>();   // the supervisor's own scheduling trace: attempt number + when that wait was armed
        Func<int, TimeSpan> curve = n =>
        {
            lock (steps) { steps.Add((n, DateTime.UtcNow)); }
            return TimeSpan.FromMilliseconds(100 * n);        // an honest doubling schedule: the gaps below measure it back
        };

        using var fx = new Fixture(curve);
        int transientFailures = 0;
        fx.App.Engine.ConnectFailed += i => { if (!i.Fatal) { Interlocked.Increment(ref transientFailures); } };

        var p = fx.AddDeadProfile("storm", FreeLoopbackPort());
        Assert.Null(fx.App.RequestConnect(p)); // the first attempt is the user's — the supervisor only paces from the failure on
        await Wait.UntilAsync(() => steps.Count >= 10, TimingBudget.Beat(1000)); // ten scheduled steps ⇒ nine supervisor attempts have already fired

        lock (steps)
        {
            Assert.Equal([1, 2, 3, 4, 5], steps.Take(5).Select(s => s.Attempt).ToArray()); // storm regression guard: pre-#339 this read [1, 1, 1, 1, 1] forever
            Assert.Equal([1, 2, 3, 4, 5, 6], steps.Take(6).Select(s => s.Attempt).ToArray()); // …and it never falls back to the first step on its own
            for (int i = 1; i < 6; i++) // the storm's other half: the WALL-CLOCK distance between consecutive connect attempts is the backoff and grows (AC "storm shape") — at 1 Hz it never did
            {
                var gap = steps[i].At - steps[i - 1].At;
                var armed = TimeSpan.FromMilliseconds(100 * steps[i - 1].Attempt); // the wait armed at the earlier step
                Assert.True(gap >= armed * 0.9, $"attempt {steps[i].Attempt} was scheduled {gap.TotalMilliseconds:F0} ms after attempt {steps[i - 1].Attempt}, below its armed {armed.TotalMilliseconds:F0} ms wait");
            }

            // Growth is measured where it dwarfs the jitter. Every gap carries a whole connect attempt (TUN recreate + the
            // refused dial) on top of its wait, and under a loaded CI runner that attempt varies by more than the 100 ms step
            // between neighbouring waits — comparing each gap with the previous one failed a release gate once (the gap before
            // attempt 4, 302 ms, trailed a predecessor whose attempt ran long), and a full-suite storm flattened this very
            // differential once too: the early gaps' attempts inflated ~520 ms and the first two gaps read 828 ms against the
            // last two's 904 ms (#663's gate run, the #686 hardening). So the growth window is widened past the observed
            // stall class: the last two gaps (armed 800 + 900 ms) must exceed the first two (armed 100 + 200 ms) by at least
            // 300 ms of the designed 1400 ms — the widened window tolerates ~1.1 s of adverse attempt-duration jitter, ~2×
            // the observed class, while a pacer that waits a fixed delay whatever the step (constant gaps) reads ~0 and
            // still fails this by far.
            var firstTwo = steps[2].At - steps[0].At; // armed 100 + 200 ms
            var lastTwo = steps[9].At - steps[7].At;  // armed 800 + 900 ms
            Assert.True(lastTwo - firstTwo >= TimeSpan.FromMilliseconds(300),
                $"the backoff did not grow across the sequence: the first two gaps took {firstTwo.TotalMilliseconds:F0} ms, the last two {lastTwo.TotalMilliseconds:F0} ms");
        }

        Assert.True(fx.Platform.TunCreations >= 10, $"expected the user's attempt plus nine supervisor attempts to have run the connect path, saw {fx.Platform.TunCreations}");
        Assert.True(Volatile.Read(ref transientFailures) >= 9);
    }

    /// <summary>#339 AC: intent still wins over backoff — a user Connect press during a growing backoff sequence restarts the pacing at
    /// the first step (the desire generation bumps and the attempt counter goes with it), so the very next retry waits one step again.
    /// The pacing tail is observed ATOMICALLY with the outcome wait (#605): the wait's condition captures the tail it saw at the moment
    /// the condition turns true, so the new generation's next retry — armed one full 150 ms step after its own failure — cannot enqueue
    /// pace 2 between the wait's exit and the assert's read when the test thread is starved across that margin (the re-read race that
    /// flaked this test under fleet load). The failure semantics are unchanged: a pacer that never resets on the press (the pre-#339
    /// storm shape) never re-enqueues 1 and still times out, and a pacer that sticks at the first step still fails the pre-press climb
    /// check below.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_User_Connect_Inside_A_Backoff_Sequence_Resets_Pacing_To_The_First_Step()
    {
        var attempts = new ConcurrentQueue<int>(); // the attempt numbers the supervisor asks to pace, in order
        using var fx = new Fixture(n => { attempts.Enqueue(n); return TimeSpan.FromMilliseconds(150); });

        var p = fx.AddDeadProfile("pacer", FreeLoopbackPort());
        Assert.Null(fx.App.RequestConnect(p));
        await Wait.UntilAsync(() => attempts.Count >= 3, TimingBudget.Beat(1000));
        Assert.Equal([1, 2, 3], attempts.ToArray().Take(3).ToArray()); // pacing really climbed before the press

        Assert.Null(fx.App.RequestConnect(p)); // the user's press = fresh generation: any pending wait dies and the counter resets
        int tailAtReset = 0; // the pacing tail the wait's condition pinned at the moment it turned true (#605: no fixed re-read window can race the next enqueue)
        await Wait.UntilAsync(() =>
        {
            var seen = attempts.ToArray();
            if (seen.Length <= 3 || seen[^1] != 1) { return false; }
            tailAtReset = seen[^1];
            return true;
        }, TimingBudget.Beat(1000));
        Assert.Equal(1, tailAtReset); // pacing restarted at the first step for the new generation (AC) — the value the wait itself observed, not a later re-read
    }

    /// <summary>#339: the supervisor's production curve doubles 2^(n−1) s up to the 300 s ceiling — a dead server is re-dialled at most
    /// once every five minutes instead of every 30 s, while user intent still re-arms the first step.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Supervisor_Production_Curve_Doubles_To_The_300s_Ceiling()
    {
        Assert.Equal([1d, 2d, 4d, 8d, 16d, 32d, 64d, 128d, 256d], Enumerable.Range(1, 9).Select(n => DesktopApp.DesiredReconnectBackoff(n).TotalSeconds).ToArray());
        Assert.Equal(300d, DesktopApp.DesiredReconnectBackoff(10).TotalSeconds); // 2^9 = 512 s clamped at the ceiling
        Assert.Equal(300d, DesktopApp.DesiredReconnectBackoff(40).TotalSeconds); // …and it sticks there, it never falls back to 30 s
    }

    /// <summary>One DesktopApp per test (recording platform counting TUN creations — the probe for "an attempt really happened"), isolated files, and an injected backoff schedule. Dispose mirrors ClientHost's teardown order: engine first, app second.</summary>
    private sealed class Fixture : IDisposable
    {
        public readonly string Dir;
        public readonly DesktopApp App;
        public readonly RecordingPlatform Platform;

        public Fixture(Func<int, TimeSpan> desiredReconnectBackoff)
        {
            Dir = Directory.CreateTempSubdirectory("idnet-desired-supervisor-").FullName;
            Platform = new RecordingPlatform(); // CreateTun records every call — the supervisor's observability of "an attempt really happened" (the DesiredConnectionStateTests probe)
            App = TestClientApp.Create(Path.Combine(Dir, "profiles.json"), Path.Combine(Dir, "stats.json"),
                Path.Combine(Dir, "routing.json"), Platform,
                Path.Combine(Dir, "update-settings.json"), Path.Combine(Dir, "connection-state.json"), desiredReconnectBackoff); // the 9th ctor param: tests never wait on production's capped-30 s curve

            App.Engine.DohProviderRoutesStatePath = Path.Combine(Dir, "doh-routes.json");
            App.Engine.LocalExitStatePath = Path.Combine(Dir, "local-exit.json");
            App.Engine.ProviderHostResolver = _ => []; // failed DoH pre-resolution → gateway-served DNS: no network, no local resolver in this test
        }

        /// <summary>A profile that passes every validation check but points at a dead control port — deterministic transient failure (refused dial) without any server fixture.</summary>
        public Profile AddDeadProfile(string name, int tcpPort) => App.AddProfile(new Profile
        {
            Name = name,
            Host = "127.0.0.1",
            TcpPort = tcpPort, // a deliberately dead control port: the dial is refused before any registration could happen
            UdpPort = tcpPort,
            ServerPubHex = ControlClient.ServerPubHexPlaceholder,
            NodeKeyHex = new string('b', 64),
            Network = "default",
        });

        public void Dispose()
        {
            App.Engine.Shutdown(); // cancel any pump this test started and disarm its reconnect loop — nothing outlives the fixture (ClientHost's teardown order: engine first)
            App.Dispose();         // cancels the supervisor silently + stops the settings-file watchers
            try { Directory.Delete(Dir, true); } catch { /* temp cleanup */ }
        }
    }

    /// <summary>The supervisor's per-attempt log line, counted process-wide (AppLog is a shared ring — callers take baseline deltas so earlier tests' lines in the same window never skew an assertion). The probe skips the attempt number ("retry {n} after backoff") and matches every generation of the wording.</summary>
    private static int RetryLineCount() => AppLog.Snapshot().Split('\n').Count(l => l.Contains("after backoff — attempting"));

    /// <summary>Reserves an ephemeral loopback port and releases it again: deterministic "closed now" without scanning /proc. The tiny probe→rebind window is accepted on loopback CI (the same risk every deferred-bind test carries).</summary>
    private static int FreeLoopbackPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint!).Port; // released when the listener disposes at scope exit — nothing is bound to it afterwards until a test re-binds it deliberately
    }

    /// <summary>Records kernel-facing calls minimally (the DesiredConnectionStateTests pattern): loopback TUN pair so sessions can start, everything else no-op. The creation count IS this class's attempt probe.</summary>
    private sealed class RecordingPlatform : IClientPlatform
    {
        public int TunCreations; // every CreateTun() call = one real connect attempt (engine or supervisor)
        public int NatSetups; // #181: the exit-role NAT path fired (role session started)
        public int FullTunnels; // #181: the full-tunnel path fired instead — role off

        public string Name => "recording";
        public ITun CreateTun() { TunCreations++; return LoopbackTun.CreatePair().A; }
        public void ConfigureInterface(string iface, IPAddress ip, string subnet, IPAddress? ipv6 = null, string? subnetIpv6 = null) { }
        public void SetupFullTunnel(TunnelRouting r) { FullTunnels++; }
        public void TeardownFullTunnel(TunnelRouting r) { }
        public string? ExitNodeUnsupported => null;
        public void SetupExitNodeNat() { NatSetups++; }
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
