using System.IO;
using System.Net;
using System.Security.Cryptography;
using IdNet.Client.Updates;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;

namespace IdNet.Tests;

/// <summary>Client self-update (plan client-auto-update, task 08): the UpdateService state machine + verified download
/// pipeline against a local HttpListener fixture on an ephemeral port, and the MeshNode-side plumbing of the registration
/// announcement — property + change event only on actual content change (mirrors DnsPolicyTests' "MeshNode side" pattern).</summary>
public class UpdateServiceTests
{
    private const string Current = "2026.01.01.000000"; // pinned current stamp: the newer/equal/older matrix is deterministic no matter how this build was stamped
    private const string Newer = "2099.12.31.235959";   // strictly newer than any real stamp (and than a dev build's "dev")
    private const string Older = "2025.12.31.235959";

    private static UpdateAnnouncement MakeAnnouncement(string version, params (string Rid, string Sha)[] artifacts) => new()
    {
        Version = version,
        BaseUrl = "http://203.0.113.7:8789/downloads/", // the server's endpoint always ends with /downloads/ — BuildDownloadUrl appends <version>/<file> after it
        Artifacts = artifacts.ToDictionary(a => a.Rid, a => a.Sha),
    };

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    // ---- RID → artifact contract (shared with the deploy layout — task 04 / scripts/build.sh) -------------------

    [Fact]
    public void Rid_To_File_Name_Matches_The_Deploy_Layout()
    {
        Assert.Equal("idnet-client-linux-x64", UpdateService.FileNameForRid("linux-x64"));
        Assert.Equal("idnet-client-linux-arm64", UpdateService.FileNameForRid("linux-arm64"));
        Assert.Equal("idnet-client-mac", UpdateService.FileNameForRid("osx-arm64"));
        Assert.Equal("idnet-client-win.exe", UpdateService.FileNameForRid("win-x64"));

        // The announcement's BaseUrl already ends with /downloads/ — the url is <base>/<version>/<file>, and a base WITHOUT the trailing slash must not produce a doubled or missing separator.
        Assert.Equal("http://203.0.113.7:8789/downloads/2026.10.09.143005/idnet-client-linux-x64", UpdateService.BuildDownloadUrl("http://203.0.113.7:8789/downloads/", "2026.10.09.143005", "linux-x64"));
        Assert.Equal("http://203.0.113.7:8789/downloads/2026.10.09.143005/idnet-client-win.exe", UpdateService.BuildDownloadUrl("http://203.0.113.7:8789/downloads", "2026.10.09.143005", "win-x64"));
    }

    [Fact]
    public void This_Machine_Rids_Are_Published_Platforms_Or_Null()
    {
        var rid = UpdateService.RidForThisMachine(); // null on machines with no published artifact (e.g. an Intel Mac) — silently up-to-date there
        if (rid is not null)
        {
            Assert.Contains(rid, new[] { "linux-x64", "linux-arm64", "osx-arm64", "win-x64" }); // FileNameForRid must know it
            _ = UpdateService.FileNameForRid(rid);
        }
    }

    // ---- state machine (no network) ------------------------------------------------------------------------

    [Fact]
    public void Newer_Stamp_And_Matching_Rid_Become_Update_Available()
    {
        var svc = new UpdateService(Current) { RidProvider = () => "linux-x64" };
        const string sha = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
        svc.OnAnnouncement(MakeAnnouncement(Newer, ("linux-x64", sha), ("osx-arm64", "ff")));

        Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State);
        var u = svc.Update!;
        Assert.Equal(Newer, u.Version);
        Assert.Equal(sha, u.Sha256); // THIS machine's RID entry — not another platform's hash
        Assert.Equal($"http://203.0.113.7:8789/downloads/{Newer}/idnet-client-linux-x64", u.Url);
        Assert.Null(svc.Error);
        Assert.Equal(Newer, svc.LatestVersion); // the UI's "server latest"
    }

    [Fact]
    public void Equal_Or_Older_Stamps_Stay_Up_To_Date()
    {
        var svc = new UpdateService(Current) { RidProvider = () => "linux-x64" };

        svc.OnAnnouncement(MakeAnnouncement(Newer, ("linux-x64", "aa"))); // first: a real offer…
        Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State);

        svc.OnAnnouncement(MakeAnnouncement(Current, ("linux-x64", "bb"))); // …then an EQUAL stamp arrives — no downgrade offers (plan) → silently up-to-date again
        Assert.Equal(UpdateService.Status.UpToDate, svc.State);
        Assert.Null(svc.Update);
        Assert.Null(svc.Error);

        svc.OnAnnouncement(MakeAnnouncement(Newer, ("linux-x64", "aa"))); // re-offered…
        Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State);
        svc.OnAnnouncement(MakeAnnouncement(Older, ("linux-x64", "cc"))); // …then an OLDER one — same: silently up-to-date
        Assert.Equal(UpdateService.Status.UpToDate, svc.State);
        Assert.Null(svc.Update);

        Assert.Equal(Newer, svc.LatestVersion); // the monotonic max of what was announced is kept for display
    }

    [Fact]
    public void No_Artifact_For_This_Rid_Stays_Silently_Up_To_Date()
    {
        var svc = new UpdateService(Current) { RidProvider = () => "osx-arm64" }; // this machine wants osx-arm64…
        svc.OnAnnouncement(MakeAnnouncement(Newer, ("linux-x64", "aa"), ("win-x64", "bb"))); // …but the server published none for it

        Assert.Equal(UpdateService.Status.UpToDate, svc.State); // silently — no error state, nothing to show as broken
        Assert.Null(svc.Update);
        Assert.Null(svc.Error);
        Assert.Equal(Newer, svc.LatestVersion); // but "server latest" is still known for the UI

        var none = new UpdateService(Current) { RidProvider = () => null }; // and a machine with no published RID at all (e.g. an Intel Mac): same silence
        none.OnAnnouncement(MakeAnnouncement(Newer, ("linux-x64", "aa")));
        Assert.Equal(UpdateService.Status.UpToDate, none.State);
    }

    [Fact]
    public void Reset_And_Null_Announcements_Clear_Back_To_Up_To_Date()
    {
        var svc = new UpdateService(Current) { RidProvider = () => "linux-x64" };
        svc.OnAnnouncement(MakeAnnouncement(Newer, ("linux-x64", "aa")));
        Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State);

        svc.Reset(); // session ended / disconnected — no stale offer may survive an idle client
        Assert.Equal(UpdateService.Status.UpToDate, svc.State);
        Assert.Null(svc.Update);
        Assert.Null(svc.Error);
        Assert.Null(svc.LatestVersion);
        Assert.Null(svc.StagedFile);

        svc.OnAnnouncement(MakeAnnouncement(Newer, ("linux-x64", "aa"))); // a live session offers again…
        Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State);
        svc.OnAnnouncement(null); // …then the server stops publishing (downloads switched off / old server) — same as reset
        Assert.Equal(UpdateService.Status.UpToDate, svc.State);
        Assert.Null(svc.Update);
    }

    // ---- download pipeline against a local HttpListener on an ephemeral port ---------------------------------

    private static byte[] Payload() // 300 KB of deterministic pseudo-random bytes — larger than the read buffer, so several chunks flow through
    {
        var p = new byte[300_000];
        new Random(42).NextBytes(p);
        return p;
    }

    private static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    /// <summary>Loopback HttpListener serving the /downloads layout — stands in for the server's public endpoint (plan client-auto-update).</summary>
    private sealed class DownloadServer : IDisposable
    {
        private readonly System.Net.HttpListener _listener = new();
        private readonly Func<string, (int Status, byte[]? Body)> _handler;

        /// <summary>The announcement-shaped root: http://127.0.0.1:&lt;port&gt;/downloads/ — the server's endpoint always ends with /downloads/.</summary>
        public string BaseUrl { get; }

        public DownloadServer(Func<string, (int Status, byte[]? Body)> handler)
        {
            _handler = handler;
            var port = FreePort();
            BaseUrl = $"http://127.0.0.1:{port}/downloads/";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    System.Net.HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync(); }
                    catch { break; } // Stop() mid-wait
                    var (status, body) = _handler(ctx.Request.Url!.AbsolutePath);
                    if (body is not null && status == 200)
                    {
                        ctx.Response.StatusCode = status;
                        await ctx.Response.OutputStream.WriteAsync(body);
                    }
                    else
                    {
                        ctx.Response.StatusCode = status; // unknown path / version dir pruned: a bare error response, like the real endpoint's 404s
                    }

                    ctx.Response.Close();
                }
            });
        }

        public void Dispose()
        {
            try { _listener.Stop(); } catch { /* already stopped */ }
            try { _listener.Close(); } catch { /* already closed */ }
        }
    }

    [Fact]
    public async Task Download_Correct_Hash_Stages_A_File_Whose_Bytes_Match()
    {
        var payload = Payload();
        var file = UpdateService.FileNameForRid("linux-x64");
        using var server = new DownloadServer(p => p == $"/downloads/{Newer}/{file}" ? (200, payload) : (404, null));

        var tempDir = Directory.CreateTempSubdirectory("idnet-update-test").FullName;
        try
        {
            var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", TempDirectory = tempDir };
            svc.OnAnnouncement(new UpdateAnnouncement { Version = Newer, BaseUrl = server.BaseUrl, Artifacts = new Dictionary<string, string> { ["linux-x64"] = Sha(payload) } });
            Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State); // state before the run…

            var staged = await svc.DownloadAsync(); // …after a successful run: the method returns the path (success)…
            try
            {
                Assert.True(staged is not null, $"download failed — state={svc.State}, error={svc.Error}");
                Assert.Equal(payload, File.ReadAllBytes(staged!)); // …and the staged bytes are exactly what was served — verified against the ANNOUNCEMENT hash…
                Assert.Equal(staged!, svc.StagedFile);             // …recorded for the install step (task 09)…
                Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State); // …with the offer still live: downloading does not consume it
                Assert.Null(svc.Error);
            }
            finally
            {
                if (staged is not null && File.Exists(staged))
                {
                    File.Delete(staged);
                }
            }
        }
        finally { Directory.Delete(tempDir, true); }
    }

    [Fact]
    public async Task Download_Wrong_Hash_Aborts_Deletes_The_Temp_File_And_Sets_Error()
    {
        var payload = Payload();
        var file = UpdateService.FileNameForRid("linux-x64");
        using var server = new DownloadServer(p => p == $"/downloads/{Newer}/{file}" ? (200, payload) : (404, null));

        const string bogus = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff"; // not the payload's hash — a MITM swap or a corrupt upload
        var tempDir = Directory.CreateTempSubdirectory("idnet-update-test").FullName;
        try
        {
            var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", TempDirectory = tempDir };
            svc.OnAnnouncement(new UpdateAnnouncement { Version = Newer, BaseUrl = server.BaseUrl, Artifacts = new Dictionary<string, string> { ["linux-x64"] = bogus } });

            var staged = await svc.DownloadAsync(); // the download completes… and is rejected by the hash check
            Assert.Null(staged);                    // …nothing usable comes back
            Assert.Equal(UpdateService.Status.Error, svc.State);
            Assert.Contains("mismatch", svc.Error!); // a clear message naming what happened (expected vs got)
            Assert.Empty(Directory.GetFiles(tempDir)); // the temp file was deleted — an unverified artifact must not survive on disk
            Assert.NotNull(svc.Update);               // but the offer itself survives, so a retry is possible without a fresh announcement
        }
        finally { Directory.Delete(tempDir, true); }
    }

    [Fact]
    public async Task Download_Missing_Artifact_Fails_With_The_Http_Error()
    {
        using var server = new DownloadServer(_ => (404, null)); // the version dir is gone — e.g. pruned beyond 3 by a re-deploy

        var tempDir = Directory.CreateTempSubdirectory("idnet-update-test").FullName;
        try
        {
            var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", TempDirectory = tempDir };
            svc.OnAnnouncement(new UpdateAnnouncement { Version = Newer, BaseUrl = server.BaseUrl, Artifacts = new Dictionary<string, string> { ["linux-x64"] = Sha(Payload()) } });

            Assert.Null(await svc.DownloadAsync());
            Assert.Equal(UpdateService.Status.Error, svc.State);
            Assert.Contains("HTTP 404", svc.Error!); // actionable: the manual /downloads fallback is named in the message too
        }
        finally { Directory.Delete(tempDir, true); }
    }

    // ---- MeshNode-side plumbing (registration seed + change event only on actual content change) --------------

    private static readonly UpdateAnnouncement Announcement = new()
    {
        Version = "2099.12.31.235959",
        BaseUrl = "http://203.0.113.7:8789/downloads/",
        Artifacts = new Dictionary<string, string> { ["linux-x64"] = "aabbccdd", ["osx-arm64"] = "ddeeff00" },
    };

    /// <summary>Content equality — the record's synthesized Equals compares its Dictionary property by reference (fresh instances per registration), so tests compare fields.</summary>
    private static bool SameAnnouncement(UpdateAnnouncement? a, UpdateAnnouncement b) =>
        a is not null && a.Version == b.Version && a.BaseUrl == b.BaseUrl
        && a.Artifacts.Count == b.Artifacts.Count && b.Artifacts.All(kv => a.Artifacts.TryGetValue(kv.Key, out var v) && v == kv.Value);

    [Fact]
    public async Task MeshNode_Exposes_The_Update_Announcement_From_Registration()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create(updateAnnouncement: () => Announcement); // the server stamps it into every registration (tasks 05/07)

        var (tun, _) = LoopbackTun.CreatePair();
        await using var node = fx.Node(tun);
        var seen = new List<UpdateAnnouncement?>();
        node.UpdateChanged += a => { lock (seen) { seen.Add(a); } };
        await node.StartAsync(cts.Token);

        // The registration seeds the announcement — null -> value IS a change, so the event fires once.
        await ControlClient.WaitUntilAsync(() => SameAnnouncement(node.Update, Announcement), cts.Token);
        Assert.True(SameAnnouncement(node.Update, Announcement));
        lock (seen)
        {
            Assert.Single(seen);
            Assert.True(SameAnnouncement(seen[0], Announcement));
        }

        // A re-registration repeats the same announcement — content-equal, so no second event fires.
        var restored = new TaskCompletionSource<ControlLinkRestored>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.LinkRestored += r => _ = restored.TrySetResult(r);
        node.ForceReconnect(); // drop the control socket — the supervisor re-registers (the announcement is applied again, same content)
        await restored.Task.WaitAsync(cts.Token);
        await Task.Delay(200, cts.Token); // quiet window: a no-op must not fire an event

        lock (seen) { Assert.Single(seen); }
    }

    [Fact]
    public async Task MeshNode_Applies_UpdateNotify_Pushes_With_Change_Only_Events()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create(updateAnnouncement: () => Announcement); // seed the registration like a downloads-on server (plan update-push-on-publish)

        var (tun, _) = LoopbackTun.CreatePair();
        await using var node = fx.Node(tun);
        var seen = new List<UpdateAnnouncement?>();
        node.UpdateChanged += a => { lock (seen) { seen.Add(a); } };
        await node.StartAsync(cts.Token);

        // The registration seeds the announcement — one event.
        await ControlClient.WaitUntilAsync(() => SameAnnouncement(node.Update, Announcement), cts.Token);
        lock (seen) { Assert.Single(seen); }

        // A live push of a new version moves Update and fires exactly once more…
        var v2 = MakeAnnouncement("2098.06.01.120000", ("linux-x64", "11223344"), ("osx-arm64", "55667788")); // distinct content: different stamp AND hashes
        fx.Server.SendToAll(new UpdateNotify { Announcement = v2 });
        await ControlClient.WaitUntilAsync(() => SameAnnouncement(node.Update, v2), cts.Token);

        // …a content-equal repeat (freshly deserialized instance — dedup is by content, not reference) stays silent…
        fx.Server.SendToAll(new UpdateNotify { Announcement = MakeAnnouncement("2098.06.01.120000", ("linux-x64", "11223344"), ("osx-arm64", "55667788")) });
        await Task.Delay(200, cts.Token); // quiet window: a no-op must not fire an event

        // …and null (downloads switched off / latest deleted with nothing left) resets — exactly one more event.
        fx.Server.SendToAll(new UpdateNotify());
        await ControlClient.WaitUntilAsync(() => node.Update is null, cts.Token);

        lock (seen)
        {
            Assert.Equal(3, seen.Count); // seed → v2 → null; the equal repeat contributed nothing
            Assert.True(SameAnnouncement(seen[0], Announcement));
            Assert.True(SameAnnouncement(seen[1], v2));
            Assert.Null(seen[2]);
        }
    }

    [Fact]
    public async Task MeshNode_Without_Announcements_Stays_Null_And_Silent()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create(); // no updateAnnouncement wired — the pre-feature / downloads-off deployment

        var (tun, _) = LoopbackTun.CreatePair();
        await using var node = fx.Node(tun);
        var seen = new List<UpdateAnnouncement?>();
        node.UpdateChanged += a => { lock (seen) { seen.Add(a); } };
        await node.StartAsync(cts.Token);

        // Registered — and still nothing announced: the property stays null, no event at all.
        await ControlClient.WaitUntilAsync(() => node.OverlayIp is not null, cts.Token);
        Assert.Null(node.Update);
        lock (seen) { Assert.Empty(seen); }
    }

    // ---- StateChanged (plan update-push-on-publish task 03): fires exactly on real snapshot transitions --------------

    [Fact]
    public void StateChanged_Fires_On_Offer_Landing_And_Reset_But_Not_On_No_Ops()
    {
        var svc = new UpdateService(Current) { RidProvider = () => "linux-x64" };
        int fired = 0; // subscribe BEFORE acting — the event is raised synchronously on the calling thread, outside _gate (subscribers push SSE frames from it)
        svc.StateChanged += () => fired++;

        svc.OnAnnouncement(MakeAnnouncement(Newer, ("linux-x64", "aa"))); // offer lands — a real transition…
        Assert.Equal(1, fired);

        svc.OnAnnouncement(MakeAnnouncement(Newer, ("linux-x64", "aa"))); // …content-equal repeat (fresh instance): silent, cf. MeshNode.SetUpdate's dedup discipline
        Assert.Equal(1, fired);

        svc.Reset();                                                      // an offer stood — clearing it is a real transition…
        Assert.Equal(2, fired);

        svc.OnAnnouncement(null);                                         // …but repeated nulls over an idle service are silent…
        svc.Reset();                                                      // …and so are repeated resets from the initial state
        Assert.Equal(2, fired);
    }

    [Fact]
    public void StateChanged_Silent_For_Equal_Stamp_And_Missing_Rid_From_Idle_But_Not_When_An_Offer_Is_Cleared()
    {
        var svc = new UpdateService(Current) { RidProvider = () => "linux-x64" };
        int fired = 0; // subscribe BEFORE acting (cf. above): the event is raised synchronously on the calling thread, outside _gate
        svc.StateChanged += () => fired++;

        svc.OnAnnouncement(MakeAnnouncement(Current, ("linux-x64", "bb"))); // equal stamp from idle: the observable snapshot never moves — no event…
        svc.OnAnnouncement(MakeAnnouncement(Newer, ("osx-arm64", "cc")));   // …same for an announcement with nothing for THIS RID (the monotonic LatestVersion is not part of the card's state line)
        Assert.Equal(0, fired);

        svc.OnAnnouncement(MakeAnnouncement(Newer, ("linux-x64", "aa")));   // a real offer lands → one event…
        Assert.Equal(1, fired);
        svc.OnAnnouncement(MakeAnnouncement(Current, ("linux-x64", "bb"))); // …then the equal stamp arrives: UpdateAvailable → silently up-to-date IS a visible transition (the card's line changes) → one more
        Assert.Equal(2, fired);
    }

    [Fact]
    public async Task StateChanged_Fires_When_An_Error_Lands_And_A_Recovering_Download_Clears_It()
    {
        var payload = Payload();
        bool serve = false; // flipped after the first failed run so the retry succeeds — both directions of an Error transition are exercised… (the server 404s until then)
        using var server = new DownloadServer(_ => serve ? (200, payload) : (404, null));

        var tempDir = Directory.CreateTempSubdirectory("idnet-update-test").FullName;
        try
        {
            var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", TempDirectory = tempDir };
            int fired = 0; // subscribe BEFORE acting (cf. above): the event is raised synchronously on the calling thread, outside _gate
            svc.StateChanged += () => fired++;

            svc.OnAnnouncement(new UpdateAnnouncement { Version = Newer, BaseUrl = server.BaseUrl, Artifacts = new Dictionary<string, string> { ["linux-x64"] = Sha(payload) } }); // offer lands → 1…
            Assert.Equal(1, fired);

            Assert.Null(await svc.DownloadAsync());                       // the fetch 404s — Error state is a real transition → 2…
            Assert.Equal(UpdateService.Status.Error, svc.State);          // (sanity: the run really failed)
            Assert.Equal(2, fired);

            serve = true;                                                 // …the retry verifies and lands, clearing the error line → 3…
            var staged = await svc.DownloadAsync();
            try { Assert.NotNull(staged); }
            finally
            {
                if (staged is not null && File.Exists(staged))
                {
                    File.Delete(staged);
                }
            }

            Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State); // …the offer stands again with the artifact staged…
            Assert.Equal(3, fired);

            svc.OnAnnouncement(null);                                     // …and switching downloads off resets → 4; a repeat of that null stays silent
            svc.OnAnnouncement(null);
            Assert.Equal(4, fired);
        }
        finally { Directory.Delete(tempDir, true); }
    }
}
