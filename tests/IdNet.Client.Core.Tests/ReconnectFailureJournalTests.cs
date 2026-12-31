using System.Net;
using IdNet.Client;
using IdNet.Client.Platform;
using IdNet.Client.Tunnel;
using IdNet.Core.Logging;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #379 defect 3: the journal alone could not tell the redial story — the loss is Warn
/// ("control link lost (…)"), the restore is Info ("control link restored after Xs down"), but the attempt FAILURES
/// lived only in the debug-level diag ("tcp: reconnect attempt #N failed — …"): at the info level the journal read
/// lost … silence … restored, with the failures invisible — the #379 incident's shape (its host ran at warn and the
/// store held two rows all day). The new <c>ControlPlaneLink.ReconnectFailed</c> event rides the loop's existing
/// per-attempt catch; Engine turns it into an Info line, completing the sandwich. Driven end to end through a real
/// Engine on a recording platform and an in-process server that is killed and comes back on the same ports — the
/// ControlLinkLossOverlayTests discipline.</summary>
[Collection("engine-shared")] // shares process-wide client statics (AppLog surface / ConfigPaths override / Console capture / ClientHost hook-store / ACL seams) — serialized with the other shared-statics classes (spec #617 split; xUnit allows one collection per class and these states are transitively connected)
public sealed class ReconnectFailureJournalTests
{
    /// <summary>AC3: a simulated outage failing attempt #1 and restoring on a later one produces, in order — Warn
    /// "control link lost (…)", Info "control reconnect attempt #1 failed — &lt;reason&gt;; retrying in &lt;backoff&gt;s",
    /// Info "control link restored after Xs down" — and the failure line is Info, never Debug: the sandwich survives a
    /// journal that keeps nothing below info ("without debug").</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Failed_Redial_Attempt_Lands_In_The_Journal_Between_Lost_And_Restored()
    {
        var fx = MeshServerFixture.Create();
        var (cfg, _) = fx.Mint("journal");
        int tcp = fx.Server.TcpPort, udp = fx.Server.UdpPort;
        var engine = TestClientApp.CreateEngine(new RecordingPlatform());
        using var journal = new JournalCapture();
        try
        {
            Assert.Null(engine.Connect(new ConnectParams("journal", "127.0.0.1", tcp, udp,
                Convert.FromHexString(cfg.ServerPubHex), cfg.NodeKeyHex, cfg.Network, null)));
            await ControlClient.WaitUntilAsync(() => engine.State == TunnelState.Connected, CancellationToken.None, 60_000);

            // Issue #628: baseline the journal AT the outage. Under a storm the engine's first control dial can blip and
            // retry before the session is up, burning "reconnect attempt #1" (logged at Info with NO preceding "link
            // lost" — the link was never up to be lost) and pushing the outage's failed redial to #2; an IndexOf over the
            // WHOLE journal then matched that pre-outage noise line — which sits BEFORE the outage's "lost" — and broke
            // the order claim. Searching only what landed SINCE the outage (the claim's own scope, "since the outage")
            // and any attempt number keeps the test about the outage's sandwich.
            int sinceOutage = journal.Baseline();

            await fx.DisposeAsync(); // THE incident: the server dies inside the live session — the ladder redials the dead port

            // The failure line lands ~1-2 s after the loss (1 s backoff, then the refused dial). Wait for it, then heal.
            await ControlClient.WaitUntilAsync(() => journal.IndexOf(LogLevel.Info, "control reconnect attempt #", sinceOutage) >= 0, CancellationToken.None, 60_000);

            await using var revived = MeshServerFixture.Create(fx.Networks, fx.Clients, fx.ServerKey, tcp, udp); // the environment heals on the SAME ports; the standing ladder walks into it
            await ControlClient.WaitUntilAsync(() => journal.IndexOf(LogLevel.Info, "control link restored after", sinceOutage) >= 0, CancellationToken.None, 60_000);

            // AC3: the journal alone tells the story, in order — and the failure line is Info (a journal keeping nothing
            // below info still carries it; the old debug-only line would not).
            int lost = journal.IndexOf(LogLevel.Warn, "control link lost (", sinceOutage);
            int failed = journal.IndexOf(LogLevel.Info, "control reconnect attempt #", sinceOutage);
            int restored = journal.IndexOf(LogLevel.Info, "control link restored after", sinceOutage);
            Assert.True(lost >= 0, "no Warn 'control link lost (' in the journal since the outage");
            Assert.True(failed >= 0, "no Info 'control reconnect attempt #N failed —' in the journal since the outage — the failures are still debug-only");
            Assert.True(restored >= 0, "no Info 'control link restored after' in the journal");
            Assert.True(lost < failed && failed < restored, $"journal order: lost({lost}) → failed({failed}) → restored({restored})");

            // The reason and the armed backoff ride the line — the journal names why the attempt failed and when the next comes.
            Assert.Contains("; retrying in ", journal.EntryAt(failed).Message, StringComparison.Ordinal);
        }
        finally
        {
            engine.Shutdown();
        }
    }

    /// <summary>AC2: the event is additive and safe — a THROWING handler costs one narrated line and never the loop
    /// (#244's contract, the same <c>SafeInvoke</c> site as <c>ReconnectAttempt</c>). Driven without any dial hook: the
    /// server stays dead, every redial is refused and fires the throwing handler — the loop must still climb to
    /// attempts #2 and #3. The server path (EmbeddedServerNode) never subscribes: the event is strictly additive.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Throwing_ReconnectFailed_Handler_Cannot_End_The_Redial_Loop() // meaningfulness: asserts via ControlClient.WaitUntilAsync over the diag journal (handler-threw line, then attempts #2 and #3 — each wait throws on timeout)
    {
        var fx = MeshServerFixture.Create();
        var (tun, _) = LoopbackTun.CreatePair();
        var diags = new List<string>();
        await using var node = fx.Node(tun, with: o => o with { Diag = d => { lock (diags) { diags.Add(d); } } });
        node.ControlLinkReconnectFailed += (_, _, _) => throw new InvalidOperationException("a throwing handler must cost one narrated line, never the loop");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        try
        {
            await node.StartAsync(cts.Token); // registered — the redial loop is armed
            await fx.DisposeAsync(); // the server dies — every redial is refused and fires the throwing handler

            // #244's contract at the new event's site: the handler threw, SafeInvoke narrated it…
            await ControlClient.WaitUntilAsync(() => { lock (diags) { return diags.Any(d => d.Contains("ReconnectFailed handler threw")); } }, cts.Token, 60_000);
            // …and the loop lives on, climbing the ladder.
            await ControlClient.WaitUntilAsync(() => { lock (diags) { return diags.Any(d => d.Contains("reconnect attempt #2 to")); } }, cts.Token, 60_000);
            await ControlClient.WaitUntilAsync(() => { lock (diags) { return diags.Any(d => d.Contains("reconnect attempt #3 to")); } }, cts.Token, 60_000);
        }
        finally
        {
            await fx.DisposeAsync(); // idempotent — CoordinationServer.DisposeAsync tolerates the second call
        }
    }

    /// <summary>Per-test capture of <see cref="AppLog"/>: baseline-seeds a reference-identity seen-set from the entries
    /// already in the process-wide ring, then records only entries that appear after this instance was created. Prior and
    /// parallel log lines, and ring churn, cannot contaminate or evict this test's view.</summary>
    private sealed class JournalCapture : IDisposable
    {
        private readonly object _gate = new();
        private readonly HashSet<LogEntry> _seen = new(ReferenceEqualityComparer.Instance);
        private readonly List<LogEntry> _captured = new();
        private bool _disposed;

        public JournalCapture()
        {
            lock (_gate)
            {
                AppLog.Changed += OnChanged;
                foreach (var entry in AppLog.Entries())
                {
                    _seen.Add(entry);
                }
            }
        }

        /// <summary>The index in this test's captured sequence of the OLDEST entry whose message starts with
        /// <paramref name="prefix"/> at exactly <paramref name="level"/> — -1 when none was captured.</summary>
        public int IndexOf(LogLevel level, string prefix)
        {
            lock (_gate)
            {
                for (int i = 0; i < _captured.Count; i++)
                {
                    if (_captured[i].Level == level && _captured[i].Message.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        return i;
                    }
                }

                return -1;
            }
        }

        /// <summary>How many entries are captured so far — a baseline to search "since" (the outage), so lines logged
        /// before it (a storm's pre-outage redial noise) never match.</summary>
        public int Baseline()
        {
            lock (_gate)
            {
                return _captured.Count;
            }
        }

        /// <summary>IndexOf restricted to entries captured at or after <paramref name="from"/> — the journal "since" a
        /// baseline. Returns an absolute index (≥ from), or -1.</summary>
        public int IndexOf(LogLevel level, string prefix, int from)
        {
            lock (_gate)
            {
                for (int i = from; i < _captured.Count; i++)
                {
                    if (_captured[i].Level == level && _captured[i].Message.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        return i;
                    }
                }

                return -1;
            }
        }

        public LogEntry EntryAt(int index)
        {
            lock (_gate)
            {
                return _captured[index];
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                AppLog.Changed -= OnChanged;
            }
        }

        private void OnChanged()
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                foreach (var entry in AppLog.Entries())
                {
                    if (_seen.Add(entry))
                    {
                        _captured.Add(entry);
                    }
                }
            }
        }
    }

    /// <summary>Records kernel-facing calls minimally (the EngineConnectFailureTests pattern): a loopback TUN pair so
    /// sessions start, everything else no-op.</summary>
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
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => Task.FromResult<string?>(null);
    }
}
