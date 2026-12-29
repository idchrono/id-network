using System.Text.Json;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Client.Platform;
using IdNet.Core.Mesh;
using Xunit;

namespace IdNet.Tests;

/// <summary>The desktop client's StatsStore, driven with a fake clock and a fake counter source (no engine, no
/// network): the 6-second speed window, delta-once cumulative accounting, session records, control-link drops,
/// and the on-disk persistence/roundtrip.</summary>
public class StatsTests : IDisposable
{
    private readonly string _dir;

    public StatsTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "idnet-stats-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp cleanup */ }
    }

    private static string PathIn(string dir, string name) => Path.Combine(dir, name);

    private static TrafficStats Ts(long txBytes = 0, long rxBytes = 0, long txPkts = 0, long rxPkts = 0,
        long udpTx = 0, long udpRx = 0, long noPeer = 0, long noExit = 0, long unroutable = 0,
        long queueOverflow = 0, long authFailed = 0, long stale = 0, long spoofed = 0) => // #361: accessBlocked left the record with the per-peer access rules
        new(txBytes, rxBytes, txPkts, rxPkts, udpTx, udpRx, noPeer, noExit, unroutable, queueOverflow, authFailed, stale, spoofed);

    private static Engine.SessionInfo Session(DateTime at = default) =>
        new(at == default ? DateTime.UtcNow : at, "office", "192.0.2.10", "work", FullTunnel: true);

    // ---- speed window ----------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Speed_Is_Average_Over_Six_Seconds()
    {
        var now = 0L;
        long tx = 0, rx = 0;
        using var store = new StatsStore(PathIn(_dir, "s.json"), tickInterval: TimeSpan.Zero, nowMs: () => now);
        store.SetCounterSource(() => Ts(tx, rx));
        store.BeginSession(Session());

        for (var i = 1; i <= 7; i++) { tx = i * 1000; rx = i * 2000; now = i * 1000; store.Tick(); }

        var snap = store.Snapshot();
        Assert.Equal(1000, snap.TxBps); // (7000-1000) bytes over 6 s
        Assert.Equal(2000, snap.RxBps); // (14000-2000) bytes over 6 s
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Speed_Uses_The_Available_Span_Before_The_Window_Fills()
    {
        var now = 0L;
        long tx = 0;
        using var store = new StatsStore(PathIn(_dir, "s.json"), tickInterval: TimeSpan.Zero, nowMs: () => now);
        store.SetCounterSource(() => Ts(tx));
        store.BeginSession(Session());

        tx = 1000; now = 1000; store.Tick();
        Assert.Equal(0, store.Snapshot().TxBps); // zero-span window: no number rather than a noisy one

        tx = 3000; now = 2000; store.Tick();
        Assert.Equal(2000, store.Snapshot().TxBps); // 2000 bytes over 1 s
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Speed_Is_Zero_When_Idle_After_Session_Ends()
    {
        var now = 0L;
        long tx = 0;
        using var store = new StatsStore(PathIn(_dir, "s.json"), tickInterval: TimeSpan.Zero, nowMs: () => now);
        store.SetCounterSource(() => Ts(tx));
        store.BeginSession(Session());
        tx = 5000; now = 1000; store.Tick();
        store.EndSession("disconnected", Ts(5000));
        now = 7000; store.Tick();

        var snap = store.Snapshot();
        Assert.Equal(0, snap.TxBps);
        Assert.Equal(0, snap.RxBps);
        Assert.Null(snap.Session);
    }

    // ---- cumulative accounting ---------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Cumulative_Adds_Each_Delta_Exactly_Once()
    {
        var now = 0L;
        using var store = new StatsStore(PathIn(_dir, "s.json"), tickInterval: TimeSpan.Zero, nowMs: () => now);
        store.SetCounterSource(() => Ts(txBytes: 5000, rxBytes: 4000, txPkts: 7, noPeer: 2));
        store.BeginSession(Session());
        now = 1000; store.Tick();
        now = 2000; store.Tick(); // counters unchanged: the delta is 0, not 5000 again
        now = 3000; store.Tick();

        var c = store.Snapshot().Cumulative;
        Assert.Equal(5000, c.TxBytes);
        Assert.Equal(4000, c.RxBytes);
        Assert.Equal(7, c.TxPackets);
        Assert.Equal(2, c.Drops.NoPeer);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void EndSession_Picks_Up_The_Final_Delta_Since_The_Last_Tick()
    {
        var now = 0L;
        long tx = 0;
        using var store = new StatsStore(PathIn(_dir, "s.json"), tickInterval: TimeSpan.Zero, nowMs: () => now);
        store.SetCounterSource(() => Ts(tx));
        store.BeginSession(Session());
        tx = 1000; now = 1000; store.Tick();
        tx = 2500; // traffic after the last tick must not be lost at teardown
        store.EndSession("error: boom", Ts(2500, rxPkts: 3));

        var snap = store.Snapshot();
        Assert.Equal(2500, snap.Cumulative.TxBytes);
        Assert.Single(snap.Sessions);
        var rec = snap.Sessions[0];
        Assert.Equal(2500, rec.TxBytes);
        Assert.Equal(3, rec.RxPackets);
        Assert.Equal("error: boom", rec.EndReason);
        Assert.True(rec.UptimeSec >= 0);
    }

    // ---- drops -------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void LinkLost_Then_Restored_Fills_The_Downtime_Of_The_Pending_Drop()
    {
        using var store = new StatsStore(PathIn(_dir, "s.json"), tickInterval: TimeSpan.Zero, nowMs: () => 0);
        var t = DateTime.UtcNow;
        store.RecordLinkLost(t, "server-closed", "clean EOF", 42.5, 1);
        Assert.Null(store.Snapshot().Drops[0].DowntimeSec);

        store.RecordLinkRestored(t.AddSeconds(3), 3.2);
        var d = store.Snapshot().Drops[0];
        Assert.Equal(3.2, d.DowntimeSec!.Value, 6);
        Assert.Equal("server-closed", d.Reason);
        Assert.Equal(42.5, d.LinkUptimeSec, 6);
        Assert.Equal(1, d.ReconnectAttempt);
        Assert.Equal(1, store.Snapshot().Cumulative.ControlDrops);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Drop_List_Is_Capped_But_The_Cumulative_Count_Is_Not()
    {
        using var store = new StatsStore(PathIn(_dir, "s.json"), tickInterval: TimeSpan.Zero, nowMs: () => 0);
        var t = DateTime.UtcNow;
        for (var i = 0; i < 250; i++)
        {
            store.RecordLinkLost(t, "no-reply", null, 1, i + 1);
        }

        var snap = store.Snapshot();
        Assert.Equal(StatsStoreMaxListed, snap.Drops.Count);
        Assert.Equal(250, snap.Cumulative.ControlDrops);
    }

    private const int StatsStoreMaxListed = 200; // mirrors StatsStore.MaxListed — keep the cap visible in the test

    // ---- clearing ------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Clear_Resets_The_Journal_And_Counting_Starts_Fresh_From_Now()
    {
        var now = 0L;
        long tx = 0, rx = 0;
        using var store = new StatsStore(PathIn(_dir, "clear.json"), tickInterval: TimeSpan.Zero, nowMs: () => now);
        store.SetCounterSource(() => Ts(txBytes: tx, rxBytes: rx));
        store.BeginSession(Session());
        tx = 1000; rx = 500; now = 1000; store.Tick();

        var t = DateTime.UtcNow;
        store.RecordLinkLost(t, "no-reply", null, 2.0, 1);
        Assert.Equal(1000, store.Snapshot().Cumulative.TxBytes);
        Assert.Single(store.Snapshot().Drops);

        tx = 2500; rx = 900; now = 2000; store.Tick(); // pre-clear traffic lands in the journal first…
        var fired = 0;
        store.Updated += _ => Interlocked.Increment(ref fired);
        store.Clear();

        Assert.Equal(1, fired); // pushes a frame right away so the UI zeroes without waiting for the next tick
        var snap = store.Snapshot();
        Assert.Equal(0, snap.Cumulative.TxBytes);
        Assert.Equal(0, snap.Cumulative.RxBytes);
        Assert.Equal(0, snap.Cumulative.ControlDrops);
        Assert.Empty(snap.Drops);

        tx = 3500; rx = 1400; now = 3000; store.Tick(); // only post-clear deltas count from here on
        var c = store.Snapshot().Cumulative;
        Assert.Equal(1000, c.TxBytes); // 3500 - 2500 — the pre-clear traffic is gone for good
        Assert.Equal(500, c.RxBytes);

        store.EndSession("disconnected", Ts(3500, 1400));
        var rec = store.Snapshot().Sessions[0]; // a live session keeps its since-session-start counters — clear does not re-baseline it
        Assert.Single(store.Snapshot().Sessions);
        Assert.Equal(3500, rec.TxBytes);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Clear_Persists_The_Reset_To_Disk()
    {
        var path = PathIn(_dir, "clear-persist.json");
        using (var store = new StatsStore(path, tickInterval: TimeSpan.Zero, nowMs: () => 0))
        {
            store.SetCounterSource(() => Ts(txBytes: 1000));
            store.BeginSession(Session());
            store.EndSession("disconnected", Ts(1000));
            Assert.Equal(1000, store.Snapshot().Cumulative.TxBytes);

            store.Clear(); // flushes the zeroed journal itself — no FinalFlush needed for it to stick
        }

        using var reloaded = new StatsStore(path, tickInterval: TimeSpan.Zero, nowMs: () => 0);
        var c = reloaded.Snapshot().Cumulative;
        Assert.Equal(0, c.TxBytes);
        Assert.Equal(0, c.ControlDrops);
        Assert.Empty(reloaded.Snapshot().Sessions);
        Assert.Empty(reloaded.Snapshot().Drops);
    }

    // ---- persistence --------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Stats_Survive_A_Restart_Via_The_File()
    {
        var path = PathIn(_dir, "persist.json");
        var t = DateTime.UtcNow;
        using (var store = new StatsStore(path, tickInterval: TimeSpan.Zero, nowMs: () => 0))
        {
            store.SetCounterSource(() => Ts(txBytes: 1000, rxBytes: 2000, txPkts: 3, rxPkts: 4, udpTx: 5, udpRx: 6));
            store.BeginSession(Session());
            store.RecordLinkLost(t, "link-dead", "ping write failed", 9.5, 1);
            store.RecordLinkRestored(t.AddSeconds(2), 2.1);
            store.EndSession("disconnected", Ts(1000, 2000, 3, 4, 5, 6));
        }
        Assert.True(File.Exists(path)); // the session-end flush happened without an explicit FinalFlush

        using var reloaded = new StatsStore(path, tickInterval: TimeSpan.Zero, nowMs: () => 0);
        var snap = reloaded.Snapshot();
        Assert.Equal(1000, snap.Cumulative.TxBytes);
        Assert.Equal(2000, snap.Cumulative.RxBytes);
        Assert.Equal(1, snap.Cumulative.Sessions);
        Assert.Equal(1, snap.Cumulative.ControlDrops);
        Assert.Single(snap.Sessions);
        Assert.Equal("office", snap.Sessions[0].Profile);
        Assert.Equal("work", snap.Sessions[0].Network);
        Assert.Single(snap.Drops);
        Assert.Equal(2.1, snap.Drops[0].DowntimeSec!.Value, 6);
    }

    /// <summary>Regression: the sampler accumulates traffic between event-driven flushes (session end, drops) —
    /// the periodic flush must still write it, so the journal lags at most one flush interval, not one session.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Periodic_Flush_Writes_Traffic_Accumulated_Between_Events()
    {
        var now = 0L;
        var path = PathIn(_dir, "periodic.json");
        using var store = new StatsStore(path, tickInterval: TimeSpan.Zero, flushInterval: TimeSpan.FromSeconds(10), nowMs: () => now);
        long tx = 0;
        store.SetCounterSource(() => Ts(txBytes: tx));
        store.BeginSession(Session()); // writes the baseline file

        for (var i = 1; i <= 10; i++)
        {
            tx = i * 100; now = i * 1000;
            store.Tick();
            if (i == 10)
            {
                store.Flush(); // the timer's periodic flush — no session/drop event since BeginSession
            }
        }

        var file = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(path));
        Assert.Equal(1000, file.GetProperty("cumulative").GetProperty("txBytes").GetInt64());
    }

    /// <summary>A stats.json written before the inbound anti-spoofing counter existed has no "spoofedSource" in its
    /// drop breakdown: it must still load (the counter reads 0) with every other cumulative drop restored. #361: the
    /// file's "accessBlocked" key is inert the same way — the counter left with the per-peer access rules.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void An_Old_Stats_File_Without_SpoofedSource_Still_Loads()
    {
        var path = PathIn(_dir, "old.json");
        File.WriteAllText(path, """
            {"version":1,
             "cumulative":{"txBytes":10,"rxBytes":20,"txPackets":1,"rxPackets":2,"udpTxBytes":30,"udpRxBytes":40,"controlDrops":3,"sessions":4,
               "drops":{"noPeer":5,"noExit":6,"unroutable":7,"queueOverflow":8,"rxAuthFailed":9,"staleSessions":10,"accessBlocked":11}},
             "sessions":[],"drops":[]}
            """);

        using var store = new StatsStore(path, tickInterval: TimeSpan.Zero, nowMs: () => 0);
        var c = store.Snapshot().Cumulative;
        Assert.Equal(10, c.TxBytes);
        Assert.Equal(4, c.Sessions);
        Assert.Equal(new StatsDrops(5, 6, 7, 8, 9, 10, SpoofedSource: 0), c.Drops); // the stale accessBlocked key is ignored, not restored
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void SpoofedSource_Drops_Accumulate_And_Survive_A_Restart()
    {
        var path = PathIn(_dir, "spoofed.json");
        using (var store = new StatsStore(path, tickInterval: TimeSpan.Zero, nowMs: () => 0))
        {
            long spoofed = 0;
            store.SetCounterSource(() => Ts(spoofed: spoofed));
            store.BeginSession(Session());
            spoofed = 3;
            store.Tick();
            Assert.Equal(3, store.Snapshot().Session!.Drops.SpoofedSource);
            store.EndSession("disconnected", Ts(spoofed: 3));
            Assert.Equal(3, store.Snapshot().Cumulative.Drops.SpoofedSource);
        }

        using var reloaded = new StatsStore(path, tickInterval: TimeSpan.Zero, nowMs: () => 0);
        Assert.Equal(3, reloaded.Snapshot().Cumulative.Drops.SpoofedSource);
        var file = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(path));
        Assert.Equal(3, file.GetProperty("cumulative").GetProperty("drops").GetProperty("spoofedSource").GetInt64()); // additive camelCase field on disk
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Corrupt_Stats_File_Reseeds_Fresh_Instead_Of_Throwing()
    {
        var path = PathIn(_dir, "corrupt.json");
        File.WriteAllText(path, "{ this is not json");
        using var store = new StatsStore(path, tickInterval: TimeSpan.Zero, nowMs: () => 0);
        var c = store.Snapshot().Cumulative;
        Assert.Equal(0, c.TxBytes);
        Assert.Equal(0, c.ControlDrops);
        Assert.Empty(store.Snapshot().Sessions);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Updated_Fires_On_Sessions_Drops_And_Live_Ticks_Only()
    {
        var now = 0L;
        using var store = new StatsStore(PathIn(_dir, "s.json"), tickInterval: TimeSpan.Zero, nowMs: () => now);
        var fired = 0;
        store.Updated += _ => Interlocked.Increment(ref fired);

        store.Tick(); // idle tick: nothing to show
        Assert.Equal(0, fired);

        store.BeginSession(Session()); // session start pushes the baseline
        Assert.Equal(1, fired);

        store.Tick(); // live tick while the session runs
        Assert.Equal(2, fired);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Snapshot_Carries_The_Dns_Observation_Status_From_Its_Source()
    {
        using var store = new StatsStore(PathIn(_dir, "s.json"), tickInterval: TimeSpan.Zero);
        Assert.Null(store.Snapshot().Dns); // no source wired — nothing to show

        Engine.DnsObservationStatus? status = null;
        store.SetDnsSource(() => status);
        Assert.Null(store.Snapshot().Dns); // a session whose resolver is not running reports nothing either

        status = new(15353, "doh", true, 42, 0, 7, 3, [], 9, "dns-forwarding", ["cloudflare"], [["9.9.9.9", "149.112.112.112"]], // the capture badge rides along too (plan exit-node-domain-capture)
            CacheHits: 7, StaleHits: 2, ProviderForwards: [5, 1]); // plan dns-doh-failover-cache: cache + per-provider counters ride the same source
        var snap = store.Snapshot(); // the verification indicators ride every snapshot (the SSE frame pushes them at 1 Hz)
        Assert.NotNull(snap.Dns);
        Assert.Equal("doh", snap.Dns!.Mode);
        Assert.True(snap.Dns.RedirectInstalled);
        Assert.Equal(42, snap.Dns.ForwardedQueries);
        Assert.Equal(9, snap.Dns.CapturedDomainCount); // the UI's "captured domains N" needs no list fetch for it
        Assert.Equal("dns-forwarding", snap.Dns.DnsMode);  // the session's effective mode rides along (plan dns-two-mode-unification)
        Assert.Equal(["9.9.9.9", "149.112.112.112"], Assert.Single(snap.Dns.DnsPinned!)); // per-provider pins, equal-length with the provider list
        Assert.Equal(7, snap.Dns.CacheHits); // the 1 Hz frame carries the forwarder's cache counters (plan dns-doh-failover-cache)
        Assert.Equal(2, snap.Dns.StaleHits);
        Assert.Equal([5, 1], snap.Dns.ProviderForwards);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Snapshot_Carries_The_Ping_From_Its_Source()
    {
        using var store = new StatsStore(PathIn(_dir, "s.json"), tickInterval: TimeSpan.Zero);
        Assert.Null(store.Snapshot().Ping); // no source wired — nothing to show

        Engine.ControlRttStatus? status = null;
        store.SetPingSource(() => status);
        Assert.Null(store.Snapshot().Ping); // an idle engine reports nothing: no session, no heartbeat, no round trip

        status = new(42, 45, 3, new DateTime(2026, 10, 16, 12, 0, 0, DateTimeKind.Utc));
        var snap = store.Snapshot(); // the ping rides every snapshot (the SSE frame pushes them at 1 Hz)
        Assert.NotNull(snap.Ping);
        Assert.Equal(42, snap.Ping!.LastMs);
        Assert.Equal(45, snap.Ping.AvgMs);
        Assert.Equal(3, snap.Ping.JitterMs);
        Assert.Equal(new DateTime(2026, 10, 16, 12, 0, 0, DateTimeKind.Utc), snap.Ping.AtUtc);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Engine_ControlRtt_Is_Null_While_Idle()
    {
        Assert.Null(TestClientApp.CreateEngine(NoClientPlatform.Instance).ControlRtt); // no session: nothing to measure, nothing to show
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Snapshot_Carries_The_Exit_Ping_From_Its_Source()
    {
        using var store = new StatsStore(PathIn(_dir, "s.json"), tickInterval: TimeSpan.Zero);
        Assert.Null(store.Snapshot().ExitPing); // no source wired — nothing to show

        Engine.ExitRttStatus? status = null;
        store.SetExitPingSource(() => status);
        Assert.Null(store.Snapshot().ExitPing); // an idle engine reports nothing: no session, no gateway, no probe answer

        status = new(18, 16, 2, new DateTime(2026, 10, 16, 12, 0, 0, DateTimeKind.Utc), "aabbccddeeff00112233445566778899");
        var snap = store.Snapshot(); // the exit ping rides every snapshot (the SSE frame pushes them at 1 Hz)
        Assert.NotNull(snap.ExitPing);
        Assert.Equal(18, snap.ExitPing!.LastMs);
        Assert.Equal(16, snap.ExitPing.AvgMs);
        Assert.Equal(2, snap.ExitPing.JitterMs);
        Assert.Equal(new DateTime(2026, 10, 16, 12, 0, 0, DateTimeKind.Utc), snap.ExitPing.AtUtc);
        Assert.Equal("aabbccddeeff00112233445566778899", snap.ExitPing.NodeId); // the UI names the measured node from it
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Engine_ExitRtt_Is_Null_While_Idle()
    {
        Assert.Null(TestClientApp.CreateEngine(NoClientPlatform.Instance).ExitRtt); // no session: nothing to measure, nothing to show
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Stats_File_Is_Born_0600()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // mode bits are a Unix concept
        }

        var path = PathIn(_dir, "secret-mode.json");
        using (var store = new StatsStore(path, tickInterval: TimeSpan.Zero, nowMs: () => 0))
        {
            store.FinalFlush(); // force the journal write
        }

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path)); // #211: born 0600
    }
}
