using System.Net;
using System.Net.Sockets;
using IdNet.Client;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core.Dns;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan exit-node-domain-capture, end-to-end at the engine level: a real CoordinationServer + LoopbackTun behind a
/// recording platform (no root needed) drives an actual Engine session. Observe-only with ZERO rules installs the forwarding
/// resolver + system-DNS redirection and captures resolved names into registry+file; zero-rules-without-observe leaves the
/// kernel untouched exactly as before this feature; mid-session flag flips re-apply within ~200 ms without reconnect. Also
/// covers the inert diagnostics (plan windows-exit-rules-dns-observation): rules that cannot match anything because
/// observation is not running say so once per apply — in the log and on <c>DnsStatus</c> — and stay quiet when nothing
/// asked to observe.</summary>
[Collection("engine-session")] // AppLog is process-wide and this class COUNTS its lines (NewLines diffs) — every Engine-constructing test class shares the collection so no concurrent engine can log "exit-rules inert" into a count window
public sealed class DnsCaptureIntegrationTests : IAsyncDisposable
{
    // One class on purpose: xunit serializes methods of a single test class, and these share Engine.LocalDnsPort.

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct, int timeoutMs = 5_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("condition not met in time");
            }

            await Task.Delay(20).WaitAsync(ct);
        }
    }

    /// <summary>A free loopback UDP port for this test's engine (a running client on this machine may hold LocalDnsPort).</summary>
    private static int TakeFreeUdpPort()
    {
        using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.Client.LocalEndPoint!)!.Port; // released here — the engine binds it moments later (test-only race window)
    }

    /// <summary>A raw A query against a bare endpoint port — the local resolver, as redirected system DNS would ask it.</summary>
    private static async Task<(int Rcode, List<(ushort Type, int Ttl, IPAddress? A, string? CnameTarget)> Answers)> QueryAsync(int port, string name)
    {
        using var udp = new UdpClient();
        var id = (ushort)(Environment.TickCount & 0xFFFF);
        await udp.SendAsync(DnsWire.BuildQuery(id, name, DnsWire.TypeA), new IPEndPoint(IPAddress.Loopback, port));
        var recv = await udp.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(DnsWire.TryParseResponse(recv.Buffer, out _, out var rcode, out _, out var answers), $"unparseable DNS response for '{name}'");
        return (rcode, answers);
    }

    /// <summary>The OS layer under test: records every kernel-facing call and hands the engine a loopback TUN pair end —
    /// nothing here touches this machine's real routing or DNS.</summary>
    private sealed class RecordingPlatform : IClientPlatform
    {
        private readonly object _gate = new();
        private readonly List<string> _calls = [];

        /// <summary>Test hook: the first N SetupDnsRedirect calls throw — a transient kernel fault (nft not ready at boot).</summary>
        public int FailFirstNDnsRedirects;
        private int _redirectAttempts; // every call, failures included: what one apply's retry budget actually spent

        public string Name => "recording";
        public ITun CreateTun() { Log("create-tun"); return LoopbackTun.CreatePair().A; } // the engine owns (and disposes) its end
        public void ConfigureInterface(string iface, IPAddress ip, string subnet) => Log($"configure-interface {ip}");
        public void SetupFullTunnel(TunnelRouting r) => Log("setup-full-tunnel");
        public void TeardownFullTunnel(TunnelRouting r) => Log("teardown-full-tunnel");
        public string? ExitNodeUnsupported => "not needed in this test"; // never an exit node here — the NAT path stays off-limits
        public void SetupExitNodeNat() => throw new NotSupportedException();

        public void SetupDnsRedirect(int localPort, bool escapeNonLocal = false, IPAddress? serverAddress = null)
        {
            lock (_gate)
            {
                _redirectAttempts++;
                if (FailFirstNDnsRedirects > 0)
                {
                    FailFirstNDnsRedirects--;
                    throw new Exception("simulated transient iptables fault"); // the kernel is not ready yet — it will be on a later attempt
                }
                Log($"dns-redirect :{localPort}");
            }
        }
        public void TeardownDnsRedirect() => Log("teardown-dns-redirect");

        // The per-destination machinery is out of scope for a DNS-plumbing test — refuse by name so the engine degrades to plain routing.
        public string? LocalExitUnsupported => "not needed in this test";
        public void SetupLocalExitBase(TunnelRouting r) => throw new NotSupportedException();
        public void InstallGlobalTunnelDefault() { }
        public void RemoveGlobalTunnelDefault() { }
        public void AddDirectRoute(IPAddress destination) { }
        public void AddTunnelRoute(IPAddress destination) { }
        public void AddTunnelSubnet(string cidr) { } // plan exit-node-lan-access: out of scope for a DNS-plumbing test — the router never gets subnets here (no advertised routes in this fixture)
        public void RemoveDirectRoute(IPAddress destination) { }
        public void RemoveTunnelRoute(IPAddress destination) { }
        public void RemoveTunnelSubnet(string cidr) { }
        public void CleanupRouting() => Log("cleanup-routing");
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) { Log("install-self-update"); return Task.FromResult<string?>(null); } // plan client-auto-update: present for the interface — this test never installs anything

        private void Log(string what)
        {
            lock (_gate)
            {
                _calls.Add(what);
            }
        }
        public int Count(string prefix)
        {
            lock (_gate)
            {
                return _calls.Count(c => c.StartsWith(prefix, StringComparison.Ordinal));
            }
        }

        /// <summary>Every SetupDnsRedirect call so far, failures included — the retry budget an apply spent
        /// (plan windows-exit-rules-dns-observation: one inert verdict per apply, three install attempts per apply).</summary>
        public int RedirectAttempts()
        {
            lock (_gate)
            {
                return _redirectAttempts;
            }
        }
    }

    /// <summary>A scripted upstream resolver: NOERROR/A for every query — the forwarding target our override points at.</summary>
    private sealed class FakeUpstream : IAsyncDisposable
    {
        private readonly UdpClient _udp;
        public int Port { get; }
        public long Queries => Interlocked.CompareExchange(ref _queries, 0, 0);
        private int _queries;

        public FakeUpstream(IPAddress answerIp)
        {
            _udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            Port = ((IPEndPoint)_udp.Client.LocalEndPoint!)!.Port;
            _loop = Task.Run(() => ListenAsync(answerIp)); // the parameter is immutable — safe to capture
        }

        private readonly Task _loop;

        private async Task ListenAsync(IPAddress answerIp)
        {
            while (true)
            {
                UdpReceiveResult r;
                try { r = await _udp.ReceiveAsync(); } catch { return; } // disposed
                Interlocked.Increment(ref _queries);
                if (DnsWire.TryParseQuery(r.Buffer, out var id, out var name, out var qtype, out var rd))
                {
                    try { await _udp.SendAsync(DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNoError, rd, 60, answerIp), r.RemoteEndPoint); }
                    catch { /* listener going away */ }
                }
            }
        }

        public ValueTask DisposeAsync()
        {
            try { _udp.Dispose(); } catch { /* already gone */ }
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Connect a full Engine session against the fixture with observe-only routing (zero rules + flag on) and the
    /// capture file pointed at <c>&lt;dir&gt;/captured-domains.json</c>. The caller owns all returns — dispose settings, Shutdown() the engine.</summary>
    private static async Task<(Engine Engine, RecordingPlatform Platform, RoutingSettings Settings, int DnsPort)> ConnectObserveOnlyAsync(
        MeshServerFixture fx, string dir, CancellationToken ct)
    {
        var platform = new RecordingPlatform();
        var settings = new RoutingSettings(Path.Combine(dir, "routing.json"));
        try
        {
            Assert.Null(settings.SetObserveDns(true)); // observe on + ZERO rules: the fresh-machine state this feature exists for

            var dnsPort = TakeFreeUdpPort(); // never fight a running client over LocalDnsPort — production keeps 15353, tests take their own
            var engine = new Engine(platform) { CapturedDomainsPath = Path.Combine(dir, "captured-domains.json"), DnsBindPort = dnsPort };
            try
            {
                engine.ExitRouting = settings.Policy; // the shared policy object — hot reloads reach the live session through it

                var (cfg, _) = fx.Mint(name: "capture-client");
                // ConnectParams(ProfileLabel, Host, TcpPort, UdpPort, Psk, NodeKeyHex, NetworkId, DeviceName, Stealth) — positional on purpose
                var err = engine.Connect(new ConnectParams("test", "127.0.0.1", fx.Server.TcpPort, fx.Server.UdpPort, Convert.FromHexString(cfg.PskHex), cfg.NodeKeyHex, cfg.Network, null, false));
                Assert.Null(err);

                await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { Mode: "forwarding", RedirectInstalled: true }, ct, 15_000); // observe-only with zero rules still installs the full plumbing (acceptance #1)
                return (engine, platform, settings, dnsPort);
            }
            catch
            {
                try { engine.Shutdown(); } catch { /* best effort */ }
                throw;
            }
        }
        catch
        {
            settings.Dispose(); // the caller never got them — stop its file watcher before rethrowing
            throw;
        }
    }

    [Fact]
    public async Task Observe_Only_Zero_Rules_Captures_End_To_End()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        await using var upstream = new FakeUpstream(IPAddress.Parse("203.0.113.9"));

        SystemNameservers.UpstreamSourceOverride = () => [new IPEndPoint(IPAddress.Loopback, upstream.Port)]; // deterministic: the session forwards into our scripted resolver instead of this machine's resolv.conf
        var dir = Path.Combine(Path.GetTempPath(), $"idnet-capture-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var captureFile = Path.Combine(dir, "captured-domains.json");
            File.WriteAllText(captureFile, """{"Domains":[{"Domain":"stale.example","Count":7,"FirstSeenUtc":"2026-01-01T00:00:00Z","LastSeenUtc":"2026-01-01T00:05:00Z"}],"WrittenAtUtc":"2026-01-01T00:05:00Z"}"""); // a previous round's file — the new session must clear it

            var (engine, platform, settings, dnsPort) = await ConnectObserveOnlyAsync(fx, dir, cts.Token);
            try
            {
                Assert.Equal(dnsPort, engine.DnsStatus!.Port); // the loopback resolver bound exactly where we asked…
                Assert.True(platform.Count("dns-redirect") >= 1);         // …with system DNS redirected through it — with ZERO rules (acceptance #1)

                Assert.Empty(CapturedDomainsFile.Read(captureFile));      // a fresh round: the previous connect's list is gone before anything resolves here (acceptance #4)
                Assert.Equal(0, engine.DnsStatus!.CapturedDomainCount);   // …and nothing has resolved yet in this one

                var (rcode, answers) = await QueryAsync(engine.DnsStatus.Port, "captured.example"); // resolve a name through the local resolver — it forwards to our scripted upstream…
                Assert.Equal(DnsWire.RcodeNoError, rcode);
                Assert.Equal(IPAddress.Parse("203.0.113.9"), Assert.Single(answers).A);

                await WaitUntilAsync(() => engine.CapturedDomains.Any(d => d.Domain == "captured.example" && d.Count >= 1), cts.Token, 5_000); // …and the registry saw it (acceptance #4: list non-empty after resolution)
                var snap = engine.CapturedDomains.Single(d => d.Domain == "captured.example");
                Assert.True(snap.FirstSeenUtc <= snap.LastSeenUtc && snap.Count >= 1, "first/last-seen must be sane UTC timestamps with a count");

                await WaitUntilAsync(() => CapturedDomainsFile.Read(captureFile).Any(d => d.Domain == "captured.example"), cts.Token, 5_000); // …and the debounced mirror (≤1 write/s) landed it on disk for CLI readers
                Assert.DoesNotContain(CapturedDomainsFile.Read(captureFile), d => d.Domain == "stale.example"); // and only this round's names

                engine.ClearCapturedDomains();                            // Clear empties BOTH live registry and file without reconnect…
                Assert.Empty(engine.CapturedDomains);                    // …immediately (FlushNow is not debounced)…
                Assert.Empty(CapturedDomainsFile.Read(captureFile));      // …for CLI readers too — a fresh round starts now
                Assert.Equal(TunnelState.Connected, engine.State);        // and the session never dropped: no reconnect anywhere in this test

                await engine.DisconnectAsync();                           // teardown removes what it installed…
                Assert.True(platform.Count("teardown-dns-redirect") >= 1);
            }
            finally { try { engine.Shutdown(); } catch { /* best effort */ } settings.Dispose(); }
        }
        finally
        {
            SystemNameservers.UpstreamSourceOverride = null; // never leak the override into other tests' sessions
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task Zero_Rules_No_Observe_Installs_No_Redirection()
    {
        // The zero-kernel-changes guard (acceptance #1): with the flag OFF and no rules, nothing new touches this machine —
        // exactly today's behavior: a zone-only local resolver for mesh DNS, NO system-DNS redirection.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var fx = MeshServerFixture.Create();

        var dir = Path.Combine(Path.GetTempPath(), $"idnet-capture-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var baseline = LogBaseline();
        try
        {
            var platform = new RecordingPlatform();
            var settings = new RoutingSettings(Path.Combine(dir, "routing.json")); // fresh file: flag off by default…
            Assert.False(settings.ObserveDns);                                    // …and zero rules — the pre-feature state

            var engine = new Engine(platform) { CapturedDomainsPath = Path.Combine(dir, "captured-domains.json"), DnsBindPort = TakeFreeUdpPort() }; // same port discipline as the helper above
            try
            {
                engine.ExitRouting = settings.Policy;
                var (cfg, _) = fx.Mint(name: "capture-client");
                Assert.Null(engine.Connect(new ConnectParams("test", "127.0.0.1", fx.Server.TcpPort, fx.Server.UdpPort, Convert.FromHexString(cfg.PskHex), cfg.NodeKeyHex, cfg.Network, null, false))); // positional — see the helper above for the shape

                await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is not null, cts.Token, 15_000);
                Assert.Equal("zone-only", engine.DnsStatus!.Mode);        // the local resolver runs for mesh DNS…
                Assert.False(engine.DnsStatus.RedirectInstalled);         // …but system DNS was NOT redirected — no observation without a wish (acceptance #1)
                Assert.Equal(0, platform.Count("dns-redirect"));          // and the kernel-facing call never happened at all
                Assert.False(engine.DnsStatus.ObservationActive);         // plan windows-exit-rules-dns-observation: nothing observes…
                Assert.Null(engine.DnsStatus.ObservationInertReason);     // …but that is no fault — no rule asked for observation…
                Assert.DoesNotContain(NewLines(baseline), l => l.Contains("exit-rules inert")); // …so the log stays quiet about it

                await engine.DisconnectAsync();
            }
            finally { try { engine.Shutdown(); } catch { /* best effort */ } }
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ } }
    }

    [Fact]
    public async Task Failed_Redirect_Install_Retries_On_Next_Policy_Change()
    {
        // Regression (live incident): the resolver was forwarding but system DNS stayed unredirected for the whole session —
        // one transient iptables fault at install time looked "converged" and was never retried. A failed install must be a
        // pending state: it retries on the next policy change WITHOUT reconnecting (and without tearing down the healthy resolver).
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var fx = MeshServerFixture.Create();
        await using var upstream = new FakeUpstream(IPAddress.Parse("203.0.113.9"));

        SystemNameservers.UpstreamSourceOverride = () => [new IPEndPoint(IPAddress.Loopback, upstream.Port)]; // deterministic: forwarding has a target
        var dir = Path.Combine(Path.GetTempPath(), $"idnet-capture-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var platform = new RecordingPlatform { FailFirstNDnsRedirects = 5 }; // more than the in-place retry budget — every attempt at session start fails
            var settings = new RoutingSettings(Path.Combine(dir, "routing.json"));
            Assert.Null(settings.SetObserveDns(true));                            // observe-on + zero rules: forwarding resolver wanted from the first packet

            var engine = new Engine(platform) { CapturedDomainsPath = Path.Combine(dir, "captured-domains.json"), DnsBindPort = TakeFreeUdpPort() };
            try
            {
                engine.ExitRouting = settings.Policy;
                var (cfg, _) = fx.Mint(name: "capture-client");
                Assert.Null(engine.Connect(new ConnectParams("test", "127.0.0.1", fx.Server.TcpPort, fx.Server.UdpPort, Convert.FromHexString(cfg.PskHex), cfg.NodeKeyHex, cfg.Network, null, false)));

                // Session start: the resolver IS forwarding…
                await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { Mode: "forwarding" }, cts.Token, 20_000); // headroom for the in-place retry backoff (3 attempts × 2 s)
                Assert.False(engine.DnsStatus!.RedirectInstalled);                 // …but every install attempt hit the simulated fault — the UI's exact warning state

                // The next policy change that keeps forwarding wanted (a rule added while observe stays on) must trigger a RETRY…
                var t0 = DateTime.UtcNow;
                Assert.Null(settings.AddExitRule("a1b2c3d4e5f6a7b8c9d0e1f2a3b4c5d6", "retry.example")); // wantForward stays true — no resolver rebuild, just the install again

                await WaitUntilAsync(() => engine.DnsStatus is { Mode: "forwarding", RedirectInstalled: true }, cts.Token, 5_000);
                Assert.True((DateTime.UtcNow - t0).TotalMilliseconds < 5_000, $"recovery took too long: {(DateTime.UtcNow - t0).TotalMilliseconds} ms");

                Assert.Equal(TunnelState.Connected, engine.State);   // …without dropping the session…
                Assert.Equal(1, platform.Count("create-tun"));       // …proven by exactly ONE TUN for the whole test — no reconnect happened
                Assert.True(platform.Count("dns-redirect") >= 1);    // and the kernel-facing call finally succeeded
            }
            finally { try { engine.Shutdown(); } catch { /* best effort */ } settings.Dispose(); }
        }
        finally
        {
            SystemNameservers.UpstreamSourceOverride = null;
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task Mid_Session_Flag_Flip_Hot_Applies_Without_Reconnect()
    {
        // Acceptance #2/#3 at the engine level: flipping observe off/on mid-session re-applies the DNS plumbing in place —
        // no reconnect, and it lands well inside the ~200 ms contract (a generous 3 s here for CI).
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        await using var upstream = new FakeUpstream(IPAddress.Parse("203.0.113.9"));

        SystemNameservers.UpstreamSourceOverride = () => [new IPEndPoint(IPAddress.Loopback, upstream.Port)];
        var dir = Path.Combine(Path.GetTempPath(), $"idnet-capture-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var (engine, platform, settings, _) = await ConnectObserveOnlyAsync(fx, dir, cts.Token); // observe ON: forwarding + redirect live
            try
            {
                Assert.True(engine.DnsStatus!.RedirectInstalled);

                var t0 = DateTime.UtcNow;
                Assert.Null(settings.SetObserveDns(false)); // off mid-session…
                await WaitUntilAsync(() => engine.DnsStatus is { Mode: "zone-only", RedirectInstalled: false }, cts.Token, 3_000); // …the plumbing comes down in place (acceptance #2)
                Assert.True((DateTime.UtcNow - t0).TotalMilliseconds < 3_000, $"teardown took too long: {(DateTime.UtcNow - t0).TotalMilliseconds} ms");

                var t1 = DateTime.UtcNow;
                Assert.Null(settings.SetObserveDns(true));  // and back on…
                await WaitUntilAsync(() => engine.DnsStatus is { Mode: "forwarding", RedirectInstalled: true }, cts.Token, 3_000); // …it comes right back up (acceptance #2)
                Assert.True((DateTime.UtcNow - t1).TotalMilliseconds < 3_000, $"re-apply took too long: {(DateTime.UtcNow - t1).TotalMilliseconds} ms");

                Assert.Equal(TunnelState.Connected, engine.State);   // the session never dropped…
                Assert.Equal(1, platform.Count("create-tun"));       // …proven by exactly ONE TUN for the whole test — no reconnect happened
            }
            finally { try { engine.Shutdown(); } catch { /* best effort */ } settings.Dispose(); }
        }
        finally
        {
            SystemNameservers.UpstreamSourceOverride = null;
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    // ---- inert diagnostics (plan windows-exit-rules-dns-observation, step 5) ---------------------------------------------------
    // "Rules enabled but observation dead" used to be silent: the pick path simply never matched anything, and nothing said
    // why. These pin the loud side — one plain line per apply naming the reason, and the same words on DnsStatus for API/UI.

    [Fact]
    public async Task Rules_Without_Upstreams_Log_Exit_Rules_Inert_And_Report_Inactive_Observation()
    {
        // The incident shape: a rule is active, but this machine's upstream capture came back empty (DHCP-assigned servers
        // the v1 capture could not read) ⇒ the resolver stays zone-only, no answer is ever observed, the rule can never match.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        SystemNameservers.UpstreamSourceOverride = () => []; // faked capture: not one upstream on this machine
        var dir = Path.Combine(Path.GetTempPath(), $"idnet-capture-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var baseline = LogBaseline();
        try
        {
            var (engine, platform, settings) = await ConnectWithRuleAsync(fx, dir, failRedirects: 0, cts.Token);
            try
            {
                await WaitUntilAsync(() => engine.DnsStatus is { Mode: "zone-only", ObservationActive: false, ObservationInertReason: not null }, cts.Token, 15_000);
                Assert.False(engine.DnsStatus!.ObservationActive);                                       // nothing observes…
                Assert.Contains("no upstream DNS servers were captured", engine.DnsStatus.ObservationInertReason); // …and the status carries why
                Assert.Equal(0, platform.Count("dns-redirect"));                                          // a zone-only resolver is never redirected to

                Assert.Contains(NewLines(baseline), l => l.Contains("exit-rules inert: DNS observation not running (no upstream DNS servers were captured")
                    && l.Contains("per-domain rules cannot match"));                                       // …and the log says it plainly
            }
            finally { try { engine.Shutdown(); } catch { /* best effort */ } settings.Dispose(); }
        }
        finally
        {
            SystemNameservers.UpstreamSourceOverride = null;
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task Rules_With_A_Failed_Redirect_Install_Log_Inert_Once_Per_Apply_Not_Per_Retry()
    {
        // The resolver forwards, but the platform cannot install the redirection (a kernel fault that never heals here), so
        // observation is inert all the same and the install error is quoted. The retry loop logs every attempt — the inert
        // verdict belongs to the APPLY, so one apply spending its three attempts says it exactly once.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(180)); // headroom for the two 60 s condition-waits below under full-suite starvation (they return as soon as satisfied)
        await using var fx = MeshServerFixture.Create();
        await using var upstream = new FakeUpstream(IPAddress.Parse("203.0.113.9"));

        SystemNameservers.UpstreamSourceOverride = () => [new IPEndPoint(IPAddress.Loopback, upstream.Port)];
        var dir = Path.Combine(Path.GetTempPath(), $"idnet-capture-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var baseline = LogBaseline();
        try
        {
            var (engine, platform, settings) = await ConnectWithRuleAsync(fx, dir, failRedirects: 100, cts.Token); // more than any retry budget — every attempt faults
            try
            {
                await WaitUntilAsync(() => engine.DnsStatus is { Mode: "forwarding", RedirectInstalled: false, ObservationInertReason: not null }, cts.Token, 60_000); // the install burns its whole in-place retry budget — generous ceiling under parallel load; verdict assertions unchanged
                Assert.False(engine.DnsStatus!.ObservationActive);                                              // forwarding, but nothing is sent to it
                Assert.Contains("system DNS redirection could not be installed after 3 attempts", engine.DnsStatus.ObservationInertReason);
                Assert.Contains("simulated transient iptables fault", engine.DnsStatus.ObservationInertReason);   // the platform's own error, quoted
                Assert.Contains(NewLines(baseline), l => l.Contains("exit-rules inert") && l.Contains("simulated transient iptables fault"));

                // One controlled apply (a second rule keeps forwarding wanted ⇒ no resolver rebuild, just the install retried).
                var applyBaseline = LogBaseline();
                var attemptsBefore = platform.RedirectAttempts();
                Assert.Null(settings.AddExitRule("a1b2c3d4e5f6a7b8c9d0e1f2a3b4c5d6", @"second\.example"));
                await WaitUntilAsync(() => platform.RedirectAttempts() >= attemptsBefore + 3 && NewLines(applyBaseline).Any(l => l.Contains("exit-rules inert")), cts.Token, 60_000); // same starvation headroom; the exact-3 / once-per-apply assertions below are unchanged

                var apply = NewLines(applyBaseline);
                Assert.Equal(3, platform.RedirectAttempts() - attemptsBefore);                                  // the whole retry budget spent…
                Assert.Equal(2, apply.Count(l => l.Contains("could not install system-DNS redirection (attempt "))); // …one line per failed attempt but the last…
                Assert.Equal(1, apply.Count(l => l.Contains("exit-rules inert")));                              // …and ONE inert verdict for the apply
            }
            finally { try { engine.Shutdown(); } catch { /* best effort */ } settings.Dispose(); }
        }
        finally
        {
            SystemNameservers.UpstreamSourceOverride = null;
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task Rules_With_A_Live_Redirect_Report_Active_Observation_And_Log_No_Inert_Line()
    {
        // The healthy control: the same rule and the same faked capture, but the platform installs the redirection — so
        // observation IS active, no reason is stashed, and the session never logged an inert line at all.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        await using var upstream = new FakeUpstream(IPAddress.Parse("203.0.113.9"));

        SystemNameservers.UpstreamSourceOverride = () => [new IPEndPoint(IPAddress.Loopback, upstream.Port)];
        var dir = Path.Combine(Path.GetTempPath(), $"idnet-capture-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var baseline = LogBaseline();
        try
        {
            var (engine, platform, settings) = await ConnectWithRuleAsync(fx, dir, failRedirects: 0, cts.Token);
            try
            {
                await WaitUntilAsync(() => engine.DnsStatus is { Mode: "forwarding", RedirectInstalled: true, ObservationActive: true }, cts.Token, 20_000);
                Assert.True(engine.DnsStatus!.ObservationActive);
                Assert.Null(engine.DnsStatus.ObservationInertReason);
                Assert.True(platform.Count("dns-redirect") >= 1);
                Assert.DoesNotContain(NewLines(baseline), l => l.Contains("exit-rules inert"));
            }
            finally { try { engine.Shutdown(); } catch { /* best effort */ } settings.Dispose(); }
        }
        finally
        {
            SystemNameservers.UpstreamSourceOverride = null;
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task Observe_Only_Zero_Rules_Zone_Only_Never_Logs_Inert()
    {
        // Nothing asked to steer traffic: observe-only capture with ZERO rules and an empty upstream capture leaves the
        // resolver zone-only — the intended state, so it must not be reported (or logged) as a fault. (The observe flag OFF
        // with zero rules is the same verdict — see Zero_Rules_No_Observe_Installs_No_Redirection.)
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        SystemNameservers.UpstreamSourceOverride = () => []; // the same empty capture the rules-active test above warns about
        var dir = Path.Combine(Path.GetTempPath(), $"idnet-capture-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var baseline = LogBaseline();
        try
        {
            var platform = new RecordingPlatform();
            var settings = new RoutingSettings(Path.Combine(dir, "routing.json"));
            Assert.Null(settings.SetObserveDns(true)); // observe on, zero rules ⇒ WantsObservation without RuleCount
            var engine = new Engine(platform) { CapturedDomainsPath = Path.Combine(dir, "captured-domains.json"), DnsBindPort = TakeFreeUdpPort() };
            try
            {
                engine.ExitRouting = settings.Policy;
                Assert.Equal(0, settings.Policy.RuleCount);
                var (cfg, _) = fx.Mint(name: "capture-client");
                Assert.Null(engine.Connect(new ConnectParams("test", "127.0.0.1", fx.Server.TcpPort, fx.Server.UdpPort, Convert.FromHexString(cfg.PskHex), cfg.NodeKeyHex, cfg.Network, null, false)));

                await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { Mode: "zone-only" }, cts.Token, 20_000);
                Assert.False(engine.DnsStatus!.ObservationActive);       // inactive, but…
                Assert.Null(engine.DnsStatus.ObservationInertReason);    // …not a fault: no rule wanted observation
                Assert.DoesNotContain(NewLines(baseline), l => l.Contains("exit-rules inert"));

                await engine.DisconnectAsync();
            }
            finally { try { engine.Shutdown(); } catch { /* best effort */ } settings.Dispose(); }
        }
        finally
        {
            SystemNameservers.UpstreamSourceOverride = null;
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    /// <summary>Connects a session with ONE exit rule already stored, so the policy wishes observation because a rule needs
    /// it (the shape the inert diagnostics exist for). <paramref name="failRedirects"/> SetupDnsRedirect attempts throw
    /// first. The caller owns all returns — Shutdown() the engine, dispose the settings.</summary>
    private static async Task<(Engine Engine, RecordingPlatform Platform, RoutingSettings Settings)> ConnectWithRuleAsync(
        MeshServerFixture fx, string dir, int failRedirects, CancellationToken ct)
    {
        var platform = new RecordingPlatform { FailFirstNDnsRedirects = failRedirects };
        var settings = new RoutingSettings(Path.Combine(dir, "routing.json"));
        try
        {
            Assert.Null(settings.AddExitRule("a1b2c3d4e5f6a7b8c9d0e1f2a3b4c5d6", @"inert\.example"));
            Assert.Equal(1, settings.Policy.RuleCount); // ≥1 rule ⇒ WantsObservation, without the observe-only flag

            var engine = new Engine(platform) { CapturedDomainsPath = Path.Combine(dir, "captured-domains.json"), DnsBindPort = TakeFreeUdpPort() };
            try
            {
                engine.ExitRouting = settings.Policy; // the shared policy object — hot reloads reach the live session through it
                var (cfg, _) = fx.Mint(name: "capture-client");
                Assert.Null(engine.Connect(new ConnectParams("test", "127.0.0.1", fx.Server.TcpPort, fx.Server.UdpPort, Convert.FromHexString(cfg.PskHex), cfg.NodeKeyHex, cfg.Network, null, false)));
                await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is not null, ct, 25_000); // headroom for the 3-attempt redirect backoff
                return (engine, platform, settings);
            }
            catch
            {
                try { engine.Shutdown(); } catch { /* best effort */ }
                throw;
            }
        }
        catch
        {
            settings.Dispose(); // the caller never got them — stop the file watcher before rethrowing
            throw;
        }
    }

    /// <summary>AppLog is process-wide and other test classes run in parallel, so every log assertion here is scoped to the
    /// lines this test added (the house pattern from AutoUpdatePathTests).</summary>
    private static string[] LogBaseline() => AppLog.Snapshot().Split('\n');

    private static List<string> NewLines(string[] baseline)
    {
        var seen = new HashSet<string>(baseline);
        return [.. AppLog.Snapshot().Split('\n').Where(l => !seen.Contains(l))];
    }

    [Fact]
    public async Task Observe_Only_Policy_Selects_Gateways_Exactly_Like_Today()
    {
        // Acceptance #1 at the mesh level: an observe-only policy (zero rules + a persisted default) must steer egress EXACTLY as
        // today's zero-rule state does — unmapped traffic to the default gateway, nothing else. The wish never touches the pick path.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create();

        static async Task<(MeshNode Node, ITun Obs, EgressCollector Col)> StartGatewayAsync(MeshServerFixture f, CancellationToken ct)
        {
            var (tunGw, obsGw) = LoopbackTun.CreatePair();
            var col = new EgressCollector();
            _ = obsGw.RunAsync((pkt, len, _) => { col.Record(System.Text.Encoding.UTF8.GetString(pkt.AsSpan(20, Math.Max(0, len - 20)))); return ValueTask.CompletedTask; }, ct); // the FakeIpv4 payload marker
            var node = f.Node(tunGw, with: o => o with { AdvertiseGateway = true });
            await node.StartAsync(ct);
            return (node, obsGw, col);
        }

        var (gw1, _, col1) = await StartGatewayAsync(fx, cts.Token); // the default exit…
        var (gw2, _, col2) = await StartGatewayAsync(fx, cts.Token); // …and a second one that must receive NOTHING here

        var policy = new ExitRoutingPolicy();
        policy.Set(gw1.NodeIdHex, [], wantsObservation: true);      // observe-only + the persisted default — the realistic fresh-machine state
        Assert.True(policy.WantsObservation);                        // it WISHES observation…
        Assert.Equal(0, policy.RuleCount);                           // …while expressing no per-destination opinion at all

        var domains = new IpDomainMap();                             // nothing observed yet (capture records history; with zero rules there is nothing to match)
        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            GatewayCandidatesFor = ip => policy.Candidates(ip is null ? null : domains.DomainsFor(ip)), // the Engine's closure shape — byte-identical to today's zero-rule wiring
        });

        await client.StartAsync(cts.Token);
        await WaitUntilAsync(() => client.GetPeers().Count(p => p.Gateway) == 2, cts.Token, 8_000); // both gateways in the directory before any pick can resolve them

        obsC.Write(FakeIpv4(IPAddress.Parse("203.0.113.9"), "unmapped-observe-only"));
        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (!col1.Has("unmapped-observe-only") && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50).WaitAsync(cts.Token);
        }

        Assert.True(col1.Has("unmapped-observe-only"), "the default gateway must receive unmapped egress exactly as today"); // the wish changed nothing about selection
        Assert.False(col2.Has("unmapped-observe-only"));                                                            // …and it leaked nowhere else
    }

    private static byte[] FakeIpv4(IPAddress dst, string payload)
    {
        var pkt = new byte[20 + payload.Length];
        pkt[0] = 0x45; // version 4, IHL 5 (no options) — enough for MeshNode to read the destination
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));
        System.Text.Encoding.UTF8.GetBytes(payload).CopyTo(pkt.AsSpan(20));
        return pkt;
    }

    private sealed class EgressCollector // per-gateway egress accounting (the payload markers a gateway's TUN sees)
    {
        private readonly object _gate = new();
        private readonly List<string> _markers = [];
        public void Record(string marker)
        {
            lock (_gate)
            {
                _markers.Add(marker);
            }
        }
        public bool Has(string marker)
        {
            lock (_gate)
            {
                return _markers.Contains(marker);
            }
        }
    }

    public async ValueTask DisposeAsync() => await Task.CompletedTask; // per-test fixtures are disposed inside each test — nothing class-level to release
}
