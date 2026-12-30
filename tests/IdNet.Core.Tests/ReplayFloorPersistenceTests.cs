using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Install;
using IdNet.Core.Logging;
using IdNet.Core.Protocol;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #637: the per-node handshake replay table survives a server restart — <c>replay-floor.json</c>
/// under the data dir (0600, atomic via <see cref="ServiceFiles.WriteSecretFile"/>), loaded before the control port
/// accepts, throttled flush (dirty flag + periodic pass, plus one on clean shutdown), pruned on save, self-healing
/// load (missing = empty; corrupt/unreadable = quarantined to <c>.corrupt</c> + one Warn, never a refusal). The
/// restart cases run the real stack (raw control clients against a production-wired <see cref="CoordinationServer"/>),
/// the file contracts go through the store directly with the write-counter seam.</summary>
public class ReplayFloorPersistenceTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(15);
    private static readonly KeyPair ServerKey = KeyPair.Generate(); // one server key across every restart generation — the recorded m1 must stay decryptable

    private static (CoordinationServer Server, ConcurrentQueue<(LogLevel Level, string Message)> Log) MakeServer(
        ClientStore clients, ReplayFloorStore? store, TimeSpan? flushInterval = null)
    {
        var log = new ConcurrentQueue<(LogLevel, string)>();
        var server = new CoordinationServer(new NetworkStore(null).Snapshot(), ServerKey, tcpPort: 0, udpPort: 0,
            clientLookup: clients.FindByNodeId, replayFloor: store, log: (level, message) => log.Enqueue((level, message)));
        if (flushInterval is { } interval)
        {
            server.ReplayFlushInterval = interval; // the #637 throttle seam — set before Start
        }

        server.Start();
        return (server, log);
    }

    private static async Task<bool> WaitForLogAsync(ConcurrentQueue<(LogLevel Level, string Message)> log, string fragment)
    {
        try
        {
            await ControlClient.WaitUntilAsync(() => log.Any(e => e.Message.Contains(fragment, StringComparison.Ordinal)), CancellationToken.None);
            return true;
        }
        catch (TimeoutException) { return false; }
    }

    private static string Hex(ReadOnlySpan<byte> stamp) => Convert.ToHexString(stamp).ToLowerInvariant();

    /// <summary>How many node tables the document on disk carries — the atomic writer means a read never sees a
    /// half-written document, only the previous or the new one.</summary>
    private static int NodeCount(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.EnumerateObject().Count();
    }

    /// <summary>The registration frame a test node carries, and the identity it implies.</summary>
    private static (byte[] Frame, KeyPair Kp, byte[] ServerPub, string Network) RegisterOf(ClientConfig cfg)
    {
        var kp = KeyPair.FromPrivate(Convert.FromHexString(cfg.NodeKeyHex));
        var frame = ControlFraming.Serialize(new Register { NodeIdHex = Identity.Display(kp.Id), PubKeyHex = kp.Public.ToHex(), Hostname = "roamer", Network = cfg.Network });
        return (frame, kp, Convert.FromHexString(cfg.ServerPubHex), cfg.Network);
    }

    // ---- acceptance: the restart cases -------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Stamp_Accepted_Before_A_Restart_Is_Refused_After_It()
    {
        using var cts = new CancellationTokenSource(Budget);
        var path = Path.Combine(TestTempDir.Create("replay-floor"), ReplayFloorStore.FileName);
        var clients = new ClientStore(null, ServerKey.Public);
        var cfg = clients.CreateClient("laptop", serverHost: "vps");
        var (frame, kp, serverPub, _) = RegisterOf(cfg);
        var nodeId = Identity.Display(kp.Id);

        var (server1, _) = MakeServer(clients, ReplayFloorStore.Open(path));
        byte[] recordedM1;
        await using (server1)
        {
            // The genuine registration, recorded on the wire.
            using var conn = new TcpClient();
            await conn.ConnectAsync(new IPEndPoint(IPAddress.Loopback, server1.TcpPort), cts.Token);
            var tap = new TapStream(conn.GetStream());
            var (session, reply) = await ControlSession.ConnectAsync(tap, kp.Private, serverPub, frame, cts.Token);
            using (session)
            {
                Assert.IsType<Registered>(ControlFraming.Deserialize(reply));
                recordedM1 = tap.Written.ToArray();
            }
        } // clean shutdown: the flush wrote the accepted floor to disk

        Assert.True(File.Exists(path));

        var (server2, log) = MakeServer(clients, ReplayFloorStore.Open(path));
        await using (server2)
        {
            // The recorded m1, replayed against the restarted server: refused silently — the persisted floor
            // remembers the stamp exactly as the in-memory table would have.
            using var replay = await ControlClient.SendRawAsync(server2, recordedM1, cts.Token);
            Assert.Equal(0, await ControlClient.ReadUntilClosedAsync(replay)); // no session: the socket closes without a byte
            Assert.DoesNotContain(server2.SnapshotMembers(), m => m.NodeIdHex == nodeId);
            Assert.True(await WaitForLogAsync(log, "refused silently — replayed or stale handshake"), "the refusal reason lands in the log only");
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task An_Unseen_In_Window_Stamp_Is_Admitted_After_A_Restart_And_Becomes_Persisted()
    {
        using var cts = new CancellationTokenSource(Budget);
        var path = Path.Combine(TestTempDir.Create("replay-floor"), ReplayFloorStore.FileName);
        var clients = new ClientStore(null, ServerKey.Public);
        var cfg = clients.CreateClient("snapshot", serverHost: "vps");
        var (frame, kp, serverPub, _) = RegisterOf(cfg);
        var nodeId = Identity.Display(kp.Id);
        var t0Utc = DateTime.UtcNow;
        var t0 = Tai64N.Encode(t0Utc);

        var (server1, _) = MakeServer(clients, ReplayFloorStore.Open(path));
        await using (server1)
        {
            // The registration at stamp T0, on the record.
            using var conn = new TcpClient();
            await conn.ConnectAsync(new IPEndPoint(IPAddress.Loopback, server1.TcpPort), cts.Token);
            var (session, reply) = await ControlSession.ConnectAsync(conn.GetStream(), kp.Private, serverPub, frame,
                new ControlSession.HandshakeSeams(Timestamp: t0), cts.Token);
            using (session)
            {
                Assert.IsType<Registered>(ControlFraming.Deserialize(reply));
            }
        }

        var (server2, _) = MakeServer(clients, ReplayFloorStore.Open(path));
        var stepBack = Tai64N.Encode(t0Utc.AddMinutes(-4));
        await using (server2)
        {
            // T0 − 4 min: unseen, strictly inside the past window — the restarted server admits it and binds the
            // session, exactly as the pre-restart table would.
            using var conn = new TcpClient();
            await conn.ConnectAsync(new IPEndPoint(IPAddress.Loopback, server2.TcpPort), cts.Token);
            var (session, reply) = await ControlSession.ConnectAsync(conn.GetStream(), kp.Private, serverPub, frame,
                new ControlSession.HandshakeSeams(Timestamp: stepBack), cts.Token);
            using (session)
            {
                Assert.IsType<Registered>(ControlFraming.Deserialize(reply));
            }
        } // clean shutdown: the in-window stamp is persisted with the floor

        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var seen = doc.RootElement.GetProperty(nodeId).GetProperty("seen").EnumerateArray().Select(e => e.GetString()!).ToList();
        Assert.Contains(Hex(t0), seen); // the floor survived
        Assert.Contains(Hex(stepBack), seen); // …and so did the stamp just admitted
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Stamp_At_The_Window_Edge_Stays_Refused_Across_Restarts()
    {
        using var cts = new CancellationTokenSource(Budget);
        var path = Path.Combine(TestTempDir.Create("replay-floor"), ReplayFloorStore.FileName);
        var clients = new ClientStore(null, ServerKey.Public);
        var cfg = clients.CreateClient("edge", serverHost: "vps");
        var (frame, kp, serverPub, _) = RegisterOf(cfg);
        var t0 = DateTime.UtcNow;

        var (server1, _) = MakeServer(clients, ReplayFloorStore.Open(path));
        await using (server1)
        {
            using var conn = new TcpClient();
            await conn.ConnectAsync(new IPEndPoint(IPAddress.Loopback, server1.TcpPort), cts.Token);
            var (session, reply) = await ControlSession.ConnectAsync(conn.GetStream(), kp.Private, serverPub, frame,
                new ControlSession.HandshakeSeams(Timestamp: Tai64N.Encode(t0)), cts.Token);
            using (session)
            {
                Assert.IsType<Registered>(ControlFraming.Deserialize(reply));
            }
        }

        var (server2, log) = MakeServer(clients, ReplayFloorStore.Open(path));
        await using (server2)
        {
            // Exactly floor − 5 min — the window edge: refused before the restart by the window rule, and still
            // refused after it (the persisted floor keeps the window anchored at T0).
            var edge = Tai64N.Encode(t0.AddMinutes(-5));
            using var stale = new TcpClient();
            await stale.ConnectAsync(new IPEndPoint(IPAddress.Loopback, server2.TcpPort), cts.Token);
            var counted = new ReadCountingStream(stale.GetStream());
            var seams = new ControlSession.HandshakeSeams(Timestamp: edge);
            await Assert.ThrowsAsync<EndOfStreamException>(() => ControlSession.ConnectAsync(counted, kp.Private, serverPub, frame, seams, cts.Token));
            Assert.Equal(0, counted.BytesRead); // refused silently — one refusal class with the replay
            Assert.True(await WaitForLogAsync(log, "refused silently — replayed or stale handshake"));
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Corrupt_Replay_Floor_File_Is_Quarantined_With_One_Warn_And_The_Server_Serves()
    {
        using var cts = new CancellationTokenSource(Budget);
        var path = Path.Combine(TestTempDir.Create("replay-floor"), ReplayFloorStore.FileName);
        var garbage = Encoding.ASCII.GetBytes("{ not json at all"); // invalid JSON: the class the SettingsStore #412 pattern names
        File.WriteAllBytes(path, garbage);

        var store = ReplayFloorStore.Open(path); // no throw — the self-heal stance
        Assert.True(store.RecoveredFromCorruptFile);
        Assert.Equal(garbage, File.ReadAllBytes(path + ".corrupt")); // the bad bytes moved aside verbatim, not destroyed
        Assert.False(File.Exists(path)); // "no file" reads as an empty table too, so the next save lands cleanly

        var clients = new ClientStore(null, ServerKey.Public);
        var (server, log) = MakeServer(clients, store);
        await using (server)
        {
            Assert.True(await WaitForLogAsync(log, "replay floor store"), "the recovery is surfaced once, at startup");
            var warns = log.Where(e => e.Level == LogLevel.Warn).ToList();
            Assert.Single(warns); // ONE warn — naming the class, the server keeps running
            Assert.Contains("corrupt", warns[0].Message, StringComparison.OrdinalIgnoreCase);

            // The server serves with the empty table: a fresh node registers normally, no refusal.
            var cfg = clients.CreateClient("fresh", serverHost: "vps");
            var (conn, reg, _) = await ControlClient.RawRegisterAsync(server, KeyPair.FromPrivate(Convert.FromHexString(cfg.NodeKeyHex)),
                Convert.FromHexString(cfg.ServerPubHex), cfg.Network, "fresh", cts.Token);
            using (conn)
            {
                Assert.NotNull(reg); // an m2 — the empty table admitted the first stamp
            }
        }
    }

    // ---- acceptance: the file contracts ------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Many_Admissions_Within_The_Flush_Interval_Produce_One_Write_Plus_One_On_Shutdown()
    {
        // Issue #628: the throttle premise is kept by construction — the five admissions open CONCURRENTLY (their
        // server-side span is the MAX per-connection latency, the shape a burst always had — not the SUM of
        // storm-stalled ones) and the flush interval carries the storm's observed stall class (16–26 s) with margin,
        // so no tick can fire inside the admission phase: every write is provably a flush pass, never a per-admission
        // write. The waits below ride outcome budgets, not wall-clock phase boundaries.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120)); // #628: the budget stack (concurrent admissions + the first-write wait + the late admission's storm latency) must fit inside it at storm latencies
        var path = Path.Combine(TestTempDir.Create("replay-floor"), ReplayFloorStore.FileName);
        var writes = 0;
        var store = ReplayFloorStore.Open(path, writer: (p, content) => { Interlocked.Increment(ref writes); ServiceFiles.WriteSecretFile(p, content); });
        var clients = new ClientStore(null, ServerKey.Public);
        var (server, _) = MakeServer(clients, store, flushInterval: TimeSpan.FromSeconds(30));
        await using (server)
        {
            // Five admissions inside the flush interval — the dirty flag marks, the handshake path never writes.
            var admissions = Enumerable.Range(0, 5).Select(async i =>
            {
                var cfg = clients.CreateClient("throttled-" + i, serverHost: "vps");
                var (conn, reg, _) = await ControlClient.RawRegisterAsync(server, KeyPair.FromPrivate(Convert.FromHexString(cfg.NodeKeyHex)),
                    Convert.FromHexString(cfg.ServerPubHex), cfg.Network, "throttled", cts.Token);
                using (conn)
                {
                    Assert.NotNull(reg);
                }
            }).ToArray();
            await Task.WhenAll(admissions);

            Assert.Equal(0, Volatile.Read(ref writes)); // no per-admission write — and no tick could have fired inside the concurrent admissions (premise above)

            // #628: outcome waits — the first interval pass lands (the budget only bounds how long a broken throttle
            // takes to surface), and the document on disk carries every dirty admission: ONE write per flush interval
            // carries the whole dirty set.
            await ControlClient.WaitUntilAsync(() => Volatile.Read(ref writes) >= 1, cts.Token, 45_000);
            await ControlClient.WaitUntilAsync(() => File.Exists(path) && NodeCount(path) >= 5, cts.Token, 45_000);

            // One more admission AFTER the tick: the dirty flag marks it, the handshake path still never writes…
            var late = clients.CreateClient("late", serverHost: "vps");
            var (lateConn, lateReg, _) = await ControlClient.RawRegisterAsync(server, KeyPair.FromPrivate(Convert.FromHexString(late.NodeKeyHex)),
                Convert.FromHexString(late.ServerPubHex), late.Network, "late", cts.Token);
            using (lateConn)
            {
                Assert.NotNull(lateReg);
            }
        } // clean shutdown: the flush loop is awaited, then the shutdown flush writes whatever is still dirty

        // …until a flush pass or the shutdown flush picks it up: exactly one write per dirty batch — the first
        // interval's write plus the one that carried the late admission (a tick or the exit; either way the count
        // grew by one) — and the final document carries all six nodes.
        Assert.Equal(2, Volatile.Read(ref writes));
        using (var doc = JsonDocument.Parse(File.ReadAllText(path)))
        {
            Assert.Equal(6, doc.RootElement.EnumerateObject().Count());
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_File_Is_Born_0600_And_Written_Atomic()
    {
        using var cts = new CancellationTokenSource(Budget);
        var dir = TestTempDir.Create("replay-floor");
        var path = Path.Combine(dir, ReplayFloorStore.FileName);
        var clients = new ClientStore(null, ServerKey.Public);
        var (server, _) = MakeServer(clients, ReplayFloorStore.Open(path));
        await using (server)
        {
            var cfg = clients.CreateClient("atomic", serverHost: "vps");
            var (conn, reg, _) = await ControlClient.RawRegisterAsync(server, KeyPair.FromPrivate(Convert.FromHexString(cfg.NodeKeyHex)),
                Convert.FromHexString(cfg.ServerPubHex), cfg.Network, "atomic", cts.Token);
            using (conn)
            {
                Assert.NotNull(reg);
            }
        } // the shutdown flush performs the first write

        Assert.True(File.Exists(path));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path)); // born 0600 — the WriteSecretFile contract
        }

        using (var doc = JsonDocument.Parse(File.ReadAllText(path)))
        {
            Assert.Single(doc.RootElement.EnumerateObject()); // a complete document: a crash mid-write leaves the previous or the new file, never a partial one
        }

        Assert.Empty(Directory.GetFiles(dir, "*.tmp")); // the atomic move left no temp debris behind
    }

    // ---- the store itself ---------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void An_Absent_File_Loads_As_An_Empty_Table_Without_Touching_The_Disk()
    {
        var path = Path.Combine(TestTempDir.Create("replay-floor"), ReplayFloorStore.FileName);
        var store = ReplayFloorStore.Open(path);

        Assert.False(store.RecoveredFromCorruptFile); // fresh machine: nothing to preserve, nothing to warn
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(path + ".corrupt"));

        var live = new Dictionary<string, Tai64NReplayFloor>();
        store.Seed(live);
        Assert.Empty(live);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Wrong_Shaped_Document_Quarantines_Just_Like_Garbage()
    {
        var path = Path.Combine(TestTempDir.Create("replay-floor"), ReplayFloorStore.FileName);
        File.WriteAllText(path, "[1, 2, 3]"); // valid JSON, wrong shape — a partially trusted table would reopen windows the file claims are closed

        var store = ReplayFloorStore.Open(path);
        Assert.True(store.RecoveredFromCorruptFile);
        Assert.Equal("[1, 2, 3]", File.ReadAllText(path + ".corrupt")); // the evidence survives verbatim
        Assert.False(File.Exists(path));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void An_Unreadable_File_Falls_Back_To_An_Empty_Table_Just_Like_Corruption()
    {
        var path = Path.Combine(TestTempDir.Create("replay-floor"), ReplayFloorStore.FileName);
        var stamp = Convert.ToHexString(Tai64N.Encode(new DateTime(2026, 11, 19, 12, 0, 0, DateTimeKind.Utc))).ToLowerInvariant();
        File.WriteAllText(path, $$"""{ "node-a": { "floor": "{{stamp}}", "seen": ["{{stamp}}"] } }"""); // a document that would load fine — the READ is what is denied, the other corrupt class the AC names
        DenyRead(path); // e.g. the file left owned by another account
        try
        {
            File.ReadAllText(path);
            return; // the OS still lets this process read it (running as root) — the denied read cannot be produced here
        }
        catch (UnauthorizedAccessException) { /* precondition holds: the read is refused */ }

        var store = ReplayFloorStore.Open(path); // no throw — the restart is never bricked over this file
        Assert.True(store.RecoveredFromCorruptFile);
        Assert.True(File.Exists(path + ".corrupt")); // same path as corruption: the bytes are moved aside, not destroyed

        var live = new Dictionary<string, Tai64NReplayFloor>();
        store.Seed(live);
        Assert.Empty(live); // the empty table the server starts with
    }

    private static void DenyRead(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var info = new FileInfo(path);
            var acl = info.GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData, AccessControlType.Deny));
            info.SetAccessControl(acl);
        }
        else
        {
            File.SetUnixFileMode(path, UnixFileMode.None);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Flushed_Table_Round_Trips_Through_Open_And_Seed()
    {
        var path = Path.Combine(TestTempDir.Create("replay-floor"), ReplayFloorStore.FileName);
        var t = new DateTime(2026, 11, 19, 12, 0, 0, DateTimeKind.Utc);
        var table = new Tai64NReplayFloor(Tai64N.Encode(t));
        Assert.True(table.TryAdmit(Tai64N.Encode(t.AddSeconds(1)), Tai64N.MaxFutureSkew)); // the floor advances
        Assert.True(table.TryAdmit(Tai64N.Encode(t.AddMinutes(-4)), Tai64N.MaxFutureSkew)); // an unseen in-window stamp joins

        var live = new Dictionary<string, Tai64NReplayFloor> { ["node-a"] = table };
        var store1 = ReplayFloorStore.Open(path);
        store1.MarkDirty("node-a");
        store1.WriteSnapshot(store1.SnapshotIfDirty(live));

        using (var doc = JsonDocument.Parse(File.ReadAllText(path)))
        {
            var entry = doc.RootElement.GetProperty("node-a");
            Assert.Equal(Hex(Tai64N.Encode(t.AddSeconds(1))), entry.GetProperty("floor").GetString()); // the pinned shape: hex stamps
            Assert.Equal(3, entry.GetProperty("seen").GetArrayLength());
        }

        var store2 = ReplayFloorStore.Open(path); // a fresh process reads what the old one wrote
        Assert.False(store2.RecoveredFromCorruptFile);
        var reloaded = new Dictionary<string, Tai64NReplayFloor>();
        store2.Seed(reloaded);
        var reTable = reloaded["node-a"];
        Assert.Equal(table.Floor.ToArray(), reTable.Floor.ToArray());
        Assert.Equal(table.SeenCount, reTable.SeenCount);

        // The admission semantics survive the round trip exactly: every accepted stamp is still a replay…
        Assert.False(reTable.TryAdmit(Tai64N.Encode(t), Tai64N.MaxFutureSkew)); // the original floor
        Assert.False(reTable.TryAdmit(Tai64N.Encode(t.AddSeconds(1)), Tai64N.MaxFutureSkew)); // the floor now
        Assert.False(reTable.TryAdmit(Tai64N.Encode(t.AddMinutes(-4)), Tai64N.MaxFutureSkew)); // the in-window stamp
        // …and the window still admits a fresh, unseen stamp inside it.
        Assert.True(reTable.TryAdmit(Tai64N.Encode(t.AddMinutes(-3)), Tai64N.MaxFutureSkew));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Saved_Document_Stays_Bounded_And_Is_Pruned_At_The_Window_Edge()
    {
        var path = Path.Combine(TestTempDir.Create("replay-floor"), ReplayFloorStore.FileName);
        var store = ReplayFloorStore.Open(path);
        var live = new Dictionary<string, Tai64NReplayFloor>();

        // node-a: the table filled to the cap the way admissions do it — floor + 63 older in-window stamps.
        var t = new DateTime(2026, 11, 19, 12, 0, 0, DateTimeKind.Utc);
        var full = new Tai64NReplayFloor(Tai64N.Encode(t));
        for (var i = 1; i < Tai64NReplayFloor.MaxSeen; i++)
        {
            Assert.True(full.TryAdmit(Tai64N.Encode(t.AddSeconds(-i)), Tai64N.MaxFutureSkew));
        }

        Assert.Equal(Tai64NReplayFloor.MaxSeen, full.SeenCount);
        live["node-a"] = full;
        store.MarkDirty("node-a");
        store.WriteSnapshot(store.SnapshotIfDirty(live));

        using (var doc = JsonDocument.Parse(File.ReadAllText(path)))
        {
            Assert.Equal(Tai64NReplayFloor.MaxSeen, doc.RootElement.GetProperty("node-a").GetProperty("seen").GetArrayLength()); // the cap holds in the file
        }

        // node-b: an older-version or hand-edited document may carry stamps that left the window — the save prunes them.
        var stale = new Tai64NReplayFloor(Tai64N.Encode(t), [Tai64N.Encode(t), Tai64N.Encode(t.AddMinutes(-10)), Tai64N.Encode(t.AddMinutes(-4))]);
        live["node-b"] = stale;
        store.MarkDirty("node-b");
        store.WriteSnapshot(store.SnapshotIfDirty(live));

        using var doc2 = JsonDocument.Parse(File.ReadAllText(path));
        var b = doc2.RootElement.GetProperty("node-b").GetProperty("seen").EnumerateArray().Select(e => e.GetString()!).ToList();
        Assert.Equal(new[] { Hex(Tai64N.Encode(t)), Hex(Tai64N.Encode(t.AddMinutes(-4))) }, b); // the −10 min stamp dropped, the in-window one kept
        Assert.Equal(Tai64NReplayFloor.MaxSeen, doc2.RootElement.GetProperty("node-a").GetProperty("seen").GetArrayLength()); // node-a rode along unchanged
    }
}
