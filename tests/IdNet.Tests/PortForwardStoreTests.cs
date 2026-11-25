using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using IdNet.Client.Cli;
using IdNet.Client.Storage;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>Serializes watcher-heavy test classes with every other collection (this suite's shared FileSystemWatcher
/// budget is per-user and tight in this sandbox — see TestAssemblyConfig), and keeps the console-redirecting CLI
/// facts safe from concurrent Console.SetOut/SetError swaps.</summary>
[CollectionDefinition("WatcherSerial", DisableParallelization = true)]
public sealed class WatcherSerialCollection { }

/// <summary>The desktop client's PortForwardStore (plan port-forwarding): persistence round-trip, duplicate listen
/// port rejection, target-IP canonicalization, the PUT-style partial merge with its NotFound/Duplicate outcomes,
/// every validation rejection, hot-reload of a hand-written file edit, the Changed event surface, and the CLI
/// round-trip over a redirected store path.</summary>
[Collection("WatcherSerial")]
public class PortForwardStoreTests : IDisposable
{
    private readonly string _dir;

    public PortForwardStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "idnet-forwards-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp cleanup */ }
    }

    private PortForwardStore NewStore(string? name = null) => new(Path.Combine(_dir, name ?? "port-forwards.json"));

    private static string PathFor(string dir, string name) => Path.Combine(dir, name);

    [Fact]
    public void Add_Persists_And_A_New_Store_Instance_Reads_It_Back()
    {
        var path = PathFor(_dir, "persist.json");
        using (var s1 = new PortForwardStore(path))
        {
            Assert.NotNull(s1.Add(8080, "192.168.1.5", 80));
        }

        using var s2 = new PortForwardStore(path); // a fresh process reads the same file back in
        var r = Assert.Single(s2.Forwards);
        Assert.Equal(8080, r.ListenPort);
        Assert.Equal("192.168.1.5", r.TargetIp);
        Assert.Equal(80, r.TargetPort);
    }

    [Fact]
    public void Duplicate_Listen_Port_Is_Rejected()
    {
        using var s = NewStore();
        Assert.NotNull(s.Add(7000, "192.168.1.5", 80));
        Assert.Null(s.Add(7000, "10.0.0.2", 90)); // same listen port, different target — still rejected
        Assert.Single(s.Forwards);
    }

    [Fact]
    public void Target_Ip_Is_Canonicalized_Before_Storing()
    {
        using var s = NewStore();
        var r = s.Add(7001, "192.168.001.005", 80)!;
        Assert.Equal("192.168.1.5", r.TargetIp); // parse → canonical dotted string: zero-padded spellings collapse onto the same value
    }

    [Fact]
    public void Update_Partial_Merges_And_Reports_Unknown_Ids()
    {
        using var s = NewStore();
        var r = s.Add(7002, "192.168.1.5", 80)!;

        var (updated, result) = s.Update(r.Id, null, "10.0.0.9", null);
        Assert.Equal(PortForwardUpdateResult.Updated, result);
        Assert.Equal(7002, updated!.ListenPort); // nulls keep — the PUT contract
        Assert.Equal("10.0.0.9", updated.TargetIp);
        Assert.Equal(80, updated.TargetPort);
        Assert.Equal(updated, s.Forwards.Single(f => f.Id == r.Id)); // the merged rule is the stored one

        var (missing, missingResult) = s.Update("nope", 7003, null, null);
        Assert.Null(missing);
        Assert.Equal(PortForwardUpdateResult.NotFound, missingResult);
    }

    [Fact]
    public void Update_Onto_Another_Rules_Listen_Port_Reports_Duplicate_And_Keeps_The_Original()
    {
        using var s = NewStore();
        var a = s.Add(7003, "192.168.1.5", 80)!;
        var b = s.Add(7004, "10.0.0.2", 90)!;

        var (rule, result) = s.Update(b.Id, 7003, null, null);
        Assert.Null(rule);
        Assert.Equal(PortForwardUpdateResult.Duplicate, result);
        Assert.Equal(7004, s.Forwards.Single(f => f.Id == b.Id).ListenPort); // the merge was discarded — nothing changed
        Assert.Equal(7003, s.Forwards.Single(f => f.Id == a.Id).ListenPort);
    }

    [Fact]
    public void Every_Validation_Rejection_Throws_And_Writes_Nothing()
    {
        using var s = NewStore();
        Assert.Throws<ArgumentException>(() => s.Add(0, "192.168.1.5", 80));         // listen port below range
        Assert.Throws<ArgumentException>(() => s.Add(65536, "192.168.1.5", 80));     // listen port above range
        Assert.Throws<ArgumentException>(() => s.Add(7005, "192.168.1.5", 0));       // target port below range
        Assert.Throws<ArgumentException>(() => s.Add(7005, "192.168.1.5", 65536));   // target port above range
        Assert.Throws<ArgumentException>(() => s.Add(7005, "not-an-ip", 80));        // unparseable
        var v6 = Assert.Throws<ArgumentException>(() => s.Add(7005, "fe80::1", 80)); // IPv6
        Assert.Equal("target IP must be IPv4", v6.Message);
        Assert.Throws<ArgumentException>(() => s.Add(7005, "0.0.0.0", 80));          // unspecified
        Assert.Throws<ArgumentException>(() => s.Add(7005, "224.0.0.1", 80));        // multicast 224/4 low edge
        Assert.Throws<ArgumentException>(() => s.Add(7005, "239.1.2.3", 80));        // multicast 224/4 high edge
        Assert.Throws<ArgumentException>(() => s.Add(7005, "255.255.255.255", 80));  // broadcast
        Assert.Empty(s.Forwards); // nothing partial leaked into memory

        // Update runs the same validation on the PRESENT args and must not touch the rule on failure.
        var r = s.Add(7006, "192.168.1.5", 80)!;
        Assert.Throws<ArgumentException>(() => s.Update(r.Id, 0, null, null));
        Assert.Throws<ArgumentException>(() => s.Update(r.Id, null, "::1", null));
        Assert.Throws<ArgumentException>(() => s.Update(r.Id, null, null, 65536));
        var kept = s.Forwards.Single();
        Assert.Equal(7006, kept.ListenPort); // the failed merges left the original intact
        Assert.Equal("192.168.1.5", kept.TargetIp);
        Assert.Equal(80, kept.TargetPort);
    }

    [Fact]
    public void Loopback_Targets_Are_Accepted_And_Canonicalized()
    {
        using var s = NewStore();
        var rule = s.Add(7007, "127.0.0.1", 8788);
        Assert.NotNull(rule);
        Assert.Equal("127.0.0.1", rule.TargetIp);

        // the whole 127/8 range is a valid local target, not just .1 — and Update validates the same way
        var (updated, result) = s.Update(rule.Id, null, "127.254.9.9", null);
        Assert.Equal(PortForwardUpdateResult.Updated, result);
        Assert.NotNull(updated);
        Assert.Equal("127.254.9.9", updated.TargetIp);
        Assert.Equal(7007, updated.ListenPort); // the untouched fields survive the merge
        Assert.Single(s.Forwards);
    }

    [Fact]
    public void External_File_Edit_Is_Hot_Reloaded_Without_A_Restart()
    {
        var path = PathFor(_dir, "hot.json");
        var fired = 0;
        using var s = new PortForwardStore(path);
        s.Changed += () => Interlocked.Increment(ref fired);
        Assert.Empty(s.Forwards);

        // What the CLI's `port-forwards add` writes — and what a hand edit looks like: a plain JSON array over the file.
        File.WriteAllText(path, JsonSerializer.Serialize(new List<PortForwardRule>
        {
            new("r1", 7007, "192.168.1.20", 88),
        }));

        var deadline = DateTime.UtcNow.AddSeconds(5); // watcher debounce is ~150 ms; allow CI slowness
        while ((s.Forwards.Count == 0 || fired == 0) && DateTime.UtcNow < deadline) // the event fires on the watcher thread after the swap — wait for both
        {
            Thread.Sleep(25);
        }

        var r = Assert.Single(s.Forwards);
        Assert.Equal(7007, r.ListenPort);
        Assert.Equal("192.168.1.20", r.TargetIp);
        Assert.True(fired > 0); // the reload reached the live consumers through Changed (the relay subscribes in task 03)
    }

    [Fact]
    public void Mutators_Raise_Changed_Only_When_Something_Changed()
    {
        using var s = NewStore();
        var fired = 0;
        s.Changed += () => fired++;

        var r = s.Add(7009, "192.168.1.5", 80)!;
        Assert.Equal(1, fired);
        Assert.Null(s.Add(7009, "10.0.0.2", 90)); // duplicate listen port — no swap, no event
        Assert.Equal(1, fired);

        s.Update(r.Id, null, null, 81);
        Assert.Equal(2, fired);
        s.Remove(r.Id);
        Assert.Equal(3, fired);

        Assert.False(s.Remove("nope")); // unknown id — no event
        Assert.Equal(3, fired);
    }

    [Fact]
    public void A_Corrupt_File_Keeps_The_Last_Good_List()
    {
        var path = PathFor(_dir, "corrupt.json");
        using var s = new PortForwardStore(path);
        Assert.NotNull(s.Add(7010, "192.168.1.5", 80));

        File.WriteAllText(path, "{ not json"); // a half-written / hand-broken file must not wipe memory
        Thread.Sleep(400); // let the watcher's debounce fire and fail to parse (AccessRuleStoreTests' approach)
        var r = Assert.Single(s.Forwards);
        Assert.Equal(7010, r.ListenPort);
    }

    [Fact]
    public void A_Hand_Edited_File_With_Invalid_Entries_Loads_Only_The_Valid_Ones()
    {
        var path = PathFor(_dir, "mixed.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new List<PortForwardRule>
        {
            new("good", 7011, "192.168.1.5", 80),
            new("v6", 7012, "fe80::1", 80),        // invalid — skipped, never reaches the relay
            new("loop", 7013, "127.0.0.1", 8788),  // valid — a local-only service (the client web UI)
            new("dup", 7011, "10.0.0.2", 90),      // duplicate listen port — skipped
            new("badport", 0, "192.168.1.6", 80),  // invalid — skipped
        }));
        using var s = new PortForwardStore(path);
        Assert.Equal(2, s.Forwards.Count); // the watcher path never surfaces invalid data, and loopback is no longer invalid
        Assert.Contains(s.Forwards, f => f.Id == "good");
        Assert.Contains(s.Forwards, f => f.Id == "loop" && f.TargetIp == "127.0.0.1" && f.TargetPort == 8788);
    }

    // ---- CLI ------------------------------------------------------------------------------

    [Fact]
    public void Changed_Event_Drives_A_PortForwarder_Apply_Delegation()
    {
        // The Engine's session wiring (plan port-forwarding): the relay reconciles through the store's Changed event —
        // a store add applies (the listen port becomes occupied on the bind IP), a store remove closes it (the port
        // binds again). Loopback stands in for the overlay IP; nothing ever connects, so the source check never runs.
        var path = PathFor(_dir, "wired.json");
        using var store = new PortForwardStore(path);
        using var relay = new PortForwarder(() => store.Forwards, () => IPAddress.Loopback, _ => { }, allowLoopbackTests: true);
        store.Changed += relay.Apply; // the exact delegation Engine subscribes per session

        var rule = store.Add(7099, "192.168.1.5", 80);
        Assert.NotNull(rule); // Changed → Apply → the listener binds
        var busy = Assert.Throws<SocketException>(() => new TcpListener(IPAddress.Loopback, 7099).Start());
        Assert.Equal(SocketError.AddressAlreadyInUse, busy.SocketErrorCode);

        Assert.True(store.Remove(rule!.Id)); // Changed → Apply → the listener closes, the port frees up
        using var probe = new TcpListener(IPAddress.Loopback, 7099);
        probe.Start(); // must not throw — the removal reconciled
    }


    private static (string Out, string Error, int Code) RunCli(string[] args, string storePath)
    {
        var @out = new StringWriter();
        var err = new StringWriter();
        var prevOut = Console.Out;
        var prevErr = Console.Error;
        try
        {
            Console.SetOut(@out);
            Console.SetError(err);
            var code = PortForwardsCommand.Run(args, "idnet-client-test", storePath);
            return (@out.ToString(), err.ToString(), code);
        }
        finally
        {
            Console.SetOut(prevOut);
            Console.SetError(prevErr);
        }
    }

    [Fact]
    public void Cli_List_Add_Remove_Roundtrip_Over_A_Redirected_Store_Path()
    {
        var path = PathFor(_dir, "cli.json");

        var (_, addErr, addCode) = RunCli(["port-forwards", "add", "7013", "192.168.001.005", "80"], path);
        Assert.Equal(0, addCode);
        Assert.Equal("", addErr);

        using (var check = new PortForwardStore(path)) // what the CLI wrote is what the running instance would reload
        {
            var stored = Assert.Single(check.Forwards);
            Assert.Equal("192.168.1.5", stored.TargetIp); // the CLI path canonicalizes too
            var id = stored.Id;

            var (listOut, _, listCode) = RunCli(["port-forwards", "list"], path);
            Assert.Equal(0, listCode);
            Assert.Contains("7013", listOut);
            Assert.Contains("192.168.1.5:80", listOut);
            Assert.Contains(id[..8], listOut);

            var (_, _, dupCode) = RunCli(["port-forwards", "add", "7013", "10.0.0.2", "90"], path);
            Assert.Equal(1, dupCode); // duplicate listen port

            var (_, _, updateCode) = RunCli(["port-forwards", "update", id, "--ip", "10.0.0.9", "--port", "81"], path);
            Assert.Equal(0, updateCode);
            var (listOut2, _, _) = RunCli(["port-forwards", "list"], path);
            Assert.Contains("10.0.0.9:81", listOut2); // partial merge kept listen 7013
            Assert.Contains("7013", listOut2);

            var (_, _, byPortCode) = RunCli(["port-forwards", "remove", "7013"], path);
            Assert.Equal(0, byPortCode); // removal by listen port works

            var (_, _, byIdCode) = RunCli(["port-forwards", "add", "7014", "10.0.0.3", "80"], path);
            Assert.Equal(0, byIdCode);
            var byId = new PortForwardStore(path).Forwards.Single().Id;
            var (_, _, idRemoveCode) = RunCli(["port-forwards", "remove", byId], path);
            Assert.Equal(0, idRemoveCode); // removal by full id works
            Assert.Empty(new PortForwardStore(path).Forwards);

            var (_, loopErr, loopCode) = RunCli(["port-forwards", "add", "9000", "127.0.0.1", "8788"], path);
            Assert.Equal(0, loopCode); // a loopback target is a valid forward — the local web UI recipe
            Assert.Equal("", loopErr);
            var (loopList, _, _) = RunCli(["port-forwards", "list"], path);
            Assert.Contains("127.0.0.1:8788", loopList);

            var (rmOut, _, rmMissingCode) = RunCli(["port-forwards", "remove", "7013"], path);
            Assert.Equal(1, rmMissingCode); // unknown → error exit 1
            Assert.Contains("no forward matches", rmOut); // not-found note rides stdout (same style as access-rules remove)

            var (_, _, usageCode) = RunCli(["port-forwards"], path);
            Assert.Equal(2, usageCode); // bare command prints usage

            var (_, badErr, badCode) = RunCli(["port-forwards", "add", "7015", "fe80::1", "80"], path);
            Assert.Equal(1, badCode); // store validation surfaces verbatim
            Assert.Contains("target IP must be IPv4", badErr);
        }
    }

    [Fact]
    public void Saved_Forwards_File_Is_Born_0600()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // mode bits are a Unix concept
        }

        var store = NewStore("secret-mode.json");
        store.Add(25565, "127.0.0.1", 25565);
        var path = Path.Combine(_dir, "secret-mode.json");
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path)); // #211: born 0600
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(_dir)); // state dir 0700
    }
}
