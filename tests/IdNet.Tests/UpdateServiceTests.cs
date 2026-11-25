using System.IO;
using System.Net;
using System.Security.Cryptography;
using IdNet.Client.Updates;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using IdNet.Core.Updates;

namespace IdNet.Tests;

/// <summary>Client self-update (plan client-auto-update, task 08): the UpdateService verified download pipeline against a local
/// HttpListener fixture on an ephemeral port (offers seeded the production way — a check of the selected source's manifest, plan
/// #38), StateChanged discipline, and the MeshNode-side plumbing of the registration announcement — property + change event only
/// on actual content change.</summary>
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

    /// <summary>Lands an offer the production way (plan #38): <paramref name="sourceRoot"/> is the selected source and its manifest lists
    /// <paramref name="version"/> (default <see cref="Newer"/>) for linux-x64 with <paramref name="sha256"/>.</summary>
    private static async Task SeedOfferAsync(UpdateService svc, string sourceRoot, string sha256, string version = Newer)
    {
        svc.SourceProvider = () => sourceRoot;
        svc.PinnedKeyProvider = () => TestManifests.PinnedHex; // #210: the manifest must vouch — the signature layer with the shared test key
        svc.ManifestFetcher = _ => Task.FromResult<string?>(TestManifests.SignedJson(version, ("linux-x64", UpdateService.FileNameForRid("linux-x64"), sha256)));
        await svc.CheckAsync();
    }

    // ---- the #210 strict-binding gate on a connected source (AC1) ---------------------------------------------------

    [Fact]
    public async Task Announcement_Vouching_For_The_Source_Rejects_A_Version_It_Does_Not_Speak_Of()
    {
        var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", SourceProvider = () => "http://203.0.113.7:8789/downloads/" };
        svc.OnAnnouncement(MakeAnnouncement("2098.01.01.000000", ("linux-x64", "aa"))); // the server's word (authenticated channel) names another release for this root…
        svc.ManifestFetcher = _ => Task.FromResult<string?>(TestManifests.Json(Newer, ("linux-x64", "idnet-client-linux-x64", "aa"))); // …than the manifest now offers — #38 kept silent here, #210 rejects

        await svc.CheckAsync();

        Assert.Equal(UpdateService.Status.Error, svc.State); // strict binding: contradiction is an Error, never silence
        Assert.Null(svc.Update);                             // no offer, nothing staged, nothing downloadable
        Assert.Contains("announced v2098.01.01.000000", svc.Error);
    }

    [Fact]
    public async Task Announcement_Vouching_For_The_Source_Rejects_A_Hash_It_Does_Not_Carry()
    {
        var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", SourceProvider = () => "http://203.0.113.7:8789/downloads/" };
        svc.OnAnnouncement(MakeAnnouncement(Newer, ("linux-x64", "deadbeef"))); // same version, different artifact hash for this RID — a swapped artifact under the same stamp
        svc.ManifestFetcher = _ => Task.FromResult<string?>(TestManifests.Json(Newer, ("linux-x64", "idnet-client-linux-x64", "aa")));

        await svc.CheckAsync();

        Assert.Equal(UpdateService.Status.Error, svc.State);
        Assert.Null(svc.Update);
        Assert.Contains("sha256 mismatch between the manifest at", svc.Error); // the #38 rejection wording survives unchanged for this arm…
        Assert.Contains("(deadbeef)", svc.Error);                              // …naming the announced hash the manifest contradicts
    }

    [Fact]
    public async Task Announcement_Vouching_For_The_Source_And_Agreeing_Lands_The_Offer_As_Usual()
    {
        var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", SourceProvider = () => "http://203.0.113.7:8789/downloads/" }; // no pin, no signature: the announcement alone vouches
        svc.OnAnnouncement(MakeAnnouncement(Newer, ("linux-x64", "aa")));
        svc.ManifestFetcher = _ => Task.FromResult<string?>(TestManifests.Json(Newer, ("linux-x64", "idnet-client-linux-x64", "aa")));

        await svc.CheckAsync();

        Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State); // the connected happy path keeps working untouched
        Assert.Equal("aa", svc.Update!.Sha256);
    }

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

    // ---- spec #278: bounded manifest read + sized artifact download -------------------------------------------

    [Fact]
    public async Task An_Over_Cap_Manifest_Body_Aborts_At_The_Limit_And_Errors_Naming_The_Cap()
    {
        // 3 MiB answering manifest.json against the 2 MiB cap — the production GET + shared bounded reader under test
        // (no ManifestFetcher seam). Before #278 this was a silent ReadAsStringAsync of the whole body.
        using var server = new DownloadServer(p => p == "/downloads/manifest.json" ? (200, new byte[3 * 1024 * 1024]) : (404, null));
        var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", SourceProvider = () => server.BaseUrl };

        await svc.CheckAsync();

        Assert.Equal(UpdateService.Status.Error, svc.State); // not the documented silence — an over-cap body is an invalid manifest
        Assert.Null(svc.Update);
        Assert.Contains("2048 KiB cap", svc.Error);
    }

    [Fact]
    public async Task The_Landed_Offer_Carries_The_Manifest_Artifact_Size()
    {
        var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", SourceProvider = () => "http://203.0.113.7:8789/downloads/" };
        svc.OnAnnouncement(MakeAnnouncement(Newer, ("linux-x64", "aa")));
        var manifest = TestManifests.Build(Newer, ("linux-x64", "idnet-client-linux-x64", "aa"));
        manifest.Versions[0].Artifacts[0] = manifest.Versions[0].Artifacts[0] with { Size = 9_876_543 };
        svc.ManifestFetcher = _ => Task.FromResult<string?>(manifest.ToJson());

        await svc.CheckAsync();

        Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State);
        Assert.Equal(9_876_543, svc.Update!.Size); // Size rides the offer into DownloadAsync's cap (spec #278)
    }

    [Fact]
    public async Task An_Artifact_Stream_Beyond_Size_Plus_Margin_Aborts_And_Discards()
    {
        var file = UpdateService.FileNameForRid("linux-x64");
        var payload = new byte[BoundedRead.ArtifactMarginBytes + 64 * 1024]; // the manifest claims 7 bytes — the stream overshoots Size + 1 MiB margin by ~64 KiB
        using var server = new DownloadServer(p => p == $"/downloads/{Newer}/{file}" ? (200, payload) : (404, null));
        var tempDir = Path.Combine(Path.GetTempPath(), $"idnet-dlcap-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", TempDirectory = tempDir };
            var manifest = TestManifests.Build(Newer, ("linux-x64", file, Sha(payload)));
            manifest.Versions[0].Artifacts[0] = manifest.Versions[0].Artifacts[0] with { Size = 7 };
            svc.SourceProvider = () => server.BaseUrl;
            svc.PinnedKeyProvider = () => TestManifests.PinnedHex;
            svc.ManifestFetcher = _ => Task.FromResult<string?>(TestManifests.SignedJson(manifest)); // signed — the pinned-key layer must vouch for this source (no announcement in play)
            await svc.CheckAsync();
            Assert.Equal(7, svc.Update!.Size);

            var staged = await svc.DownloadAsync();

            Assert.Null(staged);
            Assert.Equal(UpdateService.Status.Error, svc.State);
            Assert.Contains("manifest-declared size", svc.Error); // the failure names the cap
            Assert.Empty(Directory.GetFiles(tempDir));            // and leaves no partial artifact behind
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    // ---- download pipeline against a local HttpListener on an ephemeral port ---------------------------------

    private static byte[] Payload(int seed = 42) // 300 KB of deterministic pseudo-random bytes — larger than the read buffer, so several chunks flow through; another seed = another artifact
    {
        var p = new byte[300_000];
        new Random(seed).NextBytes(p);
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

    /// <summary>Loopback HttpListener serving the /downloads layout — stands in for the server's public endpoint (plan client-auto-update).
    /// With <paramref name="hold"/> (spec #316) a 200 response waits for that task before anything (headers included) is written, and
    /// <see cref="BodyHeld"/> completes once a request has reached that point — a deterministic "download in flight" window.</summary>
    private sealed class DownloadServer : IDisposable
    {
        private readonly System.Net.HttpListener _listener = new();
        private readonly Func<string, (int Status, byte[]? Body)> _handler;
        private readonly Task? _hold;
        private readonly TaskCompletionSource _bodyHeld = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The announcement-shaped root: http://127.0.0.1:&lt;port&gt;/downloads/ — the server's endpoint always ends with /downloads/.</summary>
        public string BaseUrl { get; }

        /// <summary>Completes when a request has reached the hold point (only with a hold).</summary>
        public Task BodyHeld => _bodyHeld.Task;

        public DownloadServer(Func<string, (int Status, byte[]? Body)> handler, Task? hold = null)
        {
            _handler = handler;
            _hold = hold;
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
                        if (_hold is not null)
                        {
                            _bodyHeld.TrySetResult();
                            try { await _hold.WaitAsync(TimeSpan.FromSeconds(30)); }
                            catch (TimeoutException) { /* a failed test never released — serve anyway rather than hang the listener */ }
                        }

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
            await SeedOfferAsync(svc, server.BaseUrl, Sha(payload));
            Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State); // state before the run…

            var staged = await svc.DownloadAsync(); // …after a successful run: the method returns the path (success)…
            try
            {
                Assert.True(staged is not null, $"download failed — state={svc.State}, error={svc.Error}");
                Assert.Equal(payload, File.ReadAllBytes(staged!)); // …and the staged bytes are exactly what was served — verified against the offer's (manifest) hash…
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
            await SeedOfferAsync(svc, server.BaseUrl, bogus);

            var staged = await svc.DownloadAsync(); // the download completes… and is rejected by the hash check
            Assert.Null(staged);                    // …nothing usable comes back
            Assert.Equal(UpdateService.Status.Error, svc.State);
            Assert.Contains("mismatch", svc.Error!); // a clear message naming what happened (expected vs got)
            Assert.Empty(Directory.GetFiles(tempDir)); // the temp file was deleted — an unverified artifact must not survive on disk
            Assert.NotNull(svc.Update);               // but the offer itself survives, so a retry is possible without a fresh check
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
            await SeedOfferAsync(svc, server.BaseUrl, Sha(Payload()));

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
    public async Task StateChanged_Fires_On_Offer_Landing_Reset_And_On_Each_Check_But_Not_On_Announcements()
    {
        var svc = new UpdateService(Current) { RidProvider = () => "linux-x64" };
        int fired = 0; // subscribe BEFORE acting — the event is raised synchronously on the calling thread, outside _gate (subscribers push SSE frames from it)
        svc.StateChanged += () => fired++;

        await SeedOfferAsync(svc, "http://203.0.113.7:8789/downloads/", "aa"); // offer lands — a real transition…
        Assert.Equal(1, fired);                                                // …exactly once, however many things it changed
        Assert.Equal(UpdateService.OutcomeOk, svc.LastCheck?.Outcome);         // spec #301: the landing records `ok`…
        Assert.Equal(Newer, svc.LastCheck?.Detail);                            // …naming the offered version

        await SeedOfferAsync(svc, "http://203.0.113.7:8789/downloads/", "aa"); // a repeat check re-lands the SAME offer…
        Assert.Equal(2, fired);                                               // …so only the fresh check stamp moved: one frame per check (spec #301)
        Assert.Equal("aa", svc.Update!.Sha256);

        svc.OnAnnouncement(MakeAnnouncement(Newer, ("linux-x64", "bb"))); // an announcement is recorded only (plan #38) — never a transition
        Assert.Equal(2, fired);

        svc.Reset();                                                      // the selected source changed — clearing the offer AND the recorded outcome is a real transition…
        Assert.Equal(3, fired);
        Assert.Null(svc.Update);
        Assert.Null(svc.LatestVersion);
        Assert.Null(svc.LastCheck);

        svc.Reset();                                                      // …but repeated resets from the initial state are silent
        Assert.Equal(3, fired);
    }

    [Fact]
    public async Task Reset_Clears_The_Recorded_Outcome_And_Only_A_Real_Clear_Notifies()
    {
        // Spec #301: the outcome is part of the snapshot — a reset drops it (it described the replaced source), and a
        // reset of an already-idle service stays silent even though LastCheck was the last thing recorded.
        var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", SourceProvider = () => "http://203.0.113.7:8789/downloads/" };
        svc.ManifestFetcher = _ => Task.FromResult<string?>(null); // an unreachable source: silence, but a recorded outcome
        int fired = 0;
        svc.StateChanged += () => fired++;

        await svc.CheckAsync();
        Assert.Equal(1, fired);
        Assert.Equal(UpdateService.OutcomeUnreachable, svc.LastCheck?.Outcome);

        svc.Reset();                    // the recorded outcome belonged to the replaced source…
        Assert.Null(svc.LastCheck);     // …so it goes with the offer…
        Assert.Equal(2, fired);         // …which is a real change (this is what the UI refetches on)

        svc.Reset();                    // an idle reset changes nothing at all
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

            await SeedOfferAsync(svc, server.BaseUrl, Sha(payload)); // offer lands → 1…
            Assert.Equal(1, fired);

            Assert.Null(await svc.DownloadAsync());                       // the fetch starts (downloading flip → 2) and 404s — Error state is a real transition → 3…
            Assert.Equal(UpdateService.Status.Error, svc.State);          // (sanity: the run really failed)
            Assert.Equal(3, fired);

            serve = true;                                                 // …the retry starts (→ 4), verifies and lands, staging the artifact + clearing the error line → 5…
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
            Assert.Equal(5, fired);

            svc.Reset();                                                  // …and a source switch resets → 6; a repeat stays silent
            svc.Reset();
            Assert.Equal(6, fired);
        }
        finally { Directory.Delete(tempDir, true); }
    }

    // ---- the spec #237 S1 two-step flow: single-flight download + the staged/downloading flips -------------------

    [Fact]
    public async Task Download_Twice_Serves_The_Staged_Artifact_Without_A_Second_Fetch()
    {
        var payload = Payload();
        var hits = 0;
        using var server = new DownloadServer(_ =>
        {
            Interlocked.Increment(ref hits);
            return (200, payload);
        });

        var tempDir = Directory.CreateTempSubdirectory("idnet-update-test").FullName;
        try
        {
            var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", TempDirectory = tempDir };
            await SeedOfferAsync(svc, server.BaseUrl, Sha(payload));

            var first = await svc.DownloadAsync(); // the Download press…
            Assert.NotNull(first);
            var second = await svc.DownloadAsync(); // …and a repeat press…
            Assert.Equal(first, second);            // …answers the SAME staged artifact…
            Assert.Equal(1, Volatile.Read(ref hits)); // …from disk — the origin was contacted exactly once (spec #237 S1)…
            Assert.Single(Directory.GetFiles(tempDir)); // …and exactly one artifact stands
        }
        finally { Directory.Delete(tempDir, true); }
    }

    [Fact]
    public async Task Concurrent_Downloads_Share_One_Fetch()
    {
        var payload = Payload();
        var hits = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = new DownloadServer(_ =>
        {
            Interlocked.Increment(ref hits);
            release.Task.Wait(TimeSpan.FromSeconds(15)); // hold the one honest fetch open while any other caller queues on the single-flight gate
            return (200, payload);
        });

        var tempDir = Directory.CreateTempSubdirectory("idnet-update-test").FullName;
        try
        {
            var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", TempDirectory = tempDir };
            await SeedOfferAsync(svc, server.BaseUrl, Sha(payload));

            var first = svc.DownloadAsync(); // the caller that got there first…
            using (var settle = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            {
                while (!svc.IsDownloading)
                {
                    await Task.Delay(25, settle.Token); // …is mid-flight…
                }
            }

            var second = svc.DownloadAsync(); // …so this one (an auto-run racing a press) must NOT re-fetch
            await Task.Delay(100);
            Assert.Equal(1, Volatile.Read(ref hits)); // proven: the queue never reached the origin

            release.SetResult();
            Assert.Equal(await first, await second); // both callers read back the ONE staged artifact
            Assert.Equal(1, Volatile.Read(ref hits));
            Assert.Single(Directory.GetFiles(tempDir));
        }
        finally { Directory.Delete(tempDir, true); }
    }

    [Fact]
    public async Task Download_Flips_Downloading_Then_Staged_In_StateChanged()
    {
        var payload = Payload();
        using var server = new DownloadServer(_ => (200, payload));

        var tempDir = Directory.CreateTempSubdirectory("idnet-update-test").FullName;
        try
        {
            var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", TempDirectory = tempDir };
            var seen = new List<(bool Downloading, bool Staged)>(); // the observable phases as each StateChanged fired — what the SSE frame carries
            svc.StateChanged += () => seen.Add((svc.IsDownloading, svc.StagedFile is not null));

            await SeedOfferAsync(svc, server.BaseUrl, Sha(payload));
            Assert.Equal(new[] { (false, false) }, seen); // the offer alone is neither phase (repeat-offer silence: test above)

            var staged = await svc.DownloadAsync();
            Assert.NotNull(staged);
            Assert.Equal(
                new[] { (false, false), (true, false), (false, true) }, // offer → downloading flip → staged flip (spec #237 S1)
                seen);

            Assert.NotNull(await svc.DownloadAsync()); // the repeat press answers from disk — no flip, no event
            Assert.Equal(3, seen.Count);

            svc.Reset(); // staged invalidated with the source → the flip fires again, back to no phases
            Assert.Equal(4, seen.Count);
            Assert.Equal((false, false), seen[^1]);
        }
        finally { Directory.Delete(tempDir, true); }
    }

    // ---- spec #316: the staged artifact belongs to exactly one offer ------------------------------------------------

    private const string V1 = "2098.06.01.120000"; // newer than Current, older than Newer — the "v1 then v2" pair is V1 → Newer

    private static string ArtifactPath(string version) => $"/downloads/{version}/{UpdateService.FileNameForRid("linux-x64")}";

    [Fact]
    public async Task A_Re_Check_Of_The_Same_Offer_Keeps_The_Staged_File()
    {
        // The field case: Download pressed, then a reconnect/timer check re-lands the unchanged manifest before Install.
        var payload = Payload();
        using var server = new DownloadServer(p => p == ArtifactPath(V1) ? (200, payload) : (404, null));
        var tempDir = Directory.CreateTempSubdirectory("idnet-update-test").FullName;
        try
        {
            var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", TempDirectory = tempDir };
            await SeedOfferAsync(svc, server.BaseUrl, Sha(payload), V1);
            var staged = await svc.DownloadAsync();
            Assert.NotNull(staged);

            await svc.CheckAsync(); // same manifest — the same artifact lands again

            Assert.Equal(staged, svc.StagedFile);
            Assert.True(File.Exists(staged));
            Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State);
        }
        finally { Directory.Delete(tempDir, true); }
    }

    [Theory]
    [InlineData(true)]  // a newer version lands
    [InlineData(false)] // the same version re-published with another sha256
    public async Task A_Re_Check_Landing_A_Different_Artifact_Drops_The_Staged_File(bool newerVersion)
    {
        var payload = Payload();
        using var server = new DownloadServer(p => p == ArtifactPath(V1) ? (200, payload) : (404, null));
        var tempDir = Directory.CreateTempSubdirectory("idnet-update-test").FullName;
        try
        {
            var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", TempDirectory = tempDir };
            await SeedOfferAsync(svc, server.BaseUrl, Sha(payload), V1);
            var staged = await svc.DownloadAsync();
            Assert.NotNull(staged);

            if (newerVersion)
            {
                await SeedOfferAsync(svc, server.BaseUrl, Sha(payload), Newer);
            }
            else
            {
                await SeedOfferAsync(svc, server.BaseUrl, Sha(Payload(7)), V1);
            }

            Assert.Null(svc.StagedFile);         // the file no longer matches the standing offer…
            Assert.False(File.Exists(staged));   // …so it is gone from disk, not just forgotten
            Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State);
        }
        finally { Directory.Delete(tempDir, true); }
    }

    [Fact]
    public async Task A_Download_Whose_Offer_Is_Rejected_Mid_Flight_Is_Discarded_And_The_Rejection_Stands()
    {
        var payload = Payload();
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = new DownloadServer(p => p == ArtifactPath(Newer) ? (200, payload) : (404, null), hold.Task);
        var tempDir = Directory.CreateTempSubdirectory("idnet-update-test").FullName;
        try
        {
            var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", TempDirectory = tempDir };
            await SeedOfferAsync(svc, server.BaseUrl, Sha(payload));
            var download = svc.DownloadAsync();
            await server.BodyHeld.WaitAsync(TimeSpan.FromSeconds(15)); // the fetch is in flight

            svc.ManifestFetcher = _ => Task.FromResult<string?>(TestManifests.Json(Newer, ("linux-x64", UpdateService.FileNameForRid("linux-x64"), Sha(payload)))); // unsigned under a pin: the #210 gate rejects it
            await svc.CheckAsync();
            Assert.Equal(UpdateService.Status.Error, svc.State);
            var rejection = svc.Error;
            Assert.Contains("rejected", rejection);

            hold.SetResult();
            Assert.Null(await download);                // the verified bytes belong to a distrusted source — never staged

            Assert.Null(svc.StagedFile);
            Assert.Empty(Directory.GetFiles(tempDir, UpdateService.ArtifactPrefix + "*"));
            Assert.Equal(UpdateService.Status.Error, svc.State); // a late commit must not flip the rejection back to UpdateAvailable…
            Assert.Equal(rejection, svc.Error);                  // …nor replace its message
        }
        finally
        {
            hold.TrySetResult();
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task A_Download_In_Flight_During_A_Reset_Is_Discarded()
    {
        var payload = Payload();
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = new DownloadServer(p => p == ArtifactPath(Newer) ? (200, payload) : (404, null), hold.Task);
        var tempDir = Directory.CreateTempSubdirectory("idnet-update-test").FullName;
        try
        {
            var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", TempDirectory = tempDir };
            await SeedOfferAsync(svc, server.BaseUrl, Sha(payload));
            var download = svc.DownloadAsync();
            await server.BodyHeld.WaitAsync(TimeSpan.FromSeconds(15));

            svc.Reset(); // the operator switched the update source mid-download

            hold.SetResult();
            Assert.Null(await download);
            Assert.Equal(UpdateService.Status.UpToDate, svc.State);
            Assert.Null(svc.StagedFile);
            Assert.Null(svc.Error);                  // a discard is not a failure — no error replaces the reset state
            Assert.True(svc.LastDownloadDiscarded);  // what the download route maps to its "withdrawn or replaced" answer
            Assert.False(svc.IsDownloading);
            Assert.Empty(Directory.GetFiles(tempDir, UpdateService.ArtifactPrefix + "*"));
        }
        finally
        {
            hold.TrySetResult();
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task A_Download_Overtaken_By_A_Newer_Offer_Is_Discarded_And_The_Next_Download_Fetches_The_New_One()
    {
        var v1Payload = Payload();
        var v2Payload = Payload(7);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = new DownloadServer(
            p => p == ArtifactPath(V1) ? (200, v1Payload) : p == ArtifactPath(Newer) ? (200, v2Payload) : (404, null), hold.Task);
        var tempDir = Directory.CreateTempSubdirectory("idnet-update-test").FullName;
        try
        {
            var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", TempDirectory = tempDir };
            await SeedOfferAsync(svc, server.BaseUrl, Sha(v1Payload), V1);
            var download = svc.DownloadAsync();
            await server.BodyHeld.WaitAsync(TimeSpan.FromSeconds(15));

            await SeedOfferAsync(svc, server.BaseUrl, Sha(v2Payload), Newer); // v2 is published while v1 streams

            hold.SetResult();
            Assert.Null(await download);           // v1 would make the card show v2 while Install applies v1 — discarded
            Assert.Null(svc.StagedFile);
            Assert.Equal(Newer, svc.Update!.Version);
            Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State);

            var staged = await svc.DownloadAsync(); // the next press fetches the standing offer
            Assert.NotNull(staged);
            Assert.Equal(v2Payload, File.ReadAllBytes(staged!));
            Assert.Equal(staged, svc.StagedFile);
            Assert.False(svc.LastDownloadDiscarded);
            Assert.Single(Directory.GetFiles(tempDir, UpdateService.ArtifactPrefix + "*")); // v1's file did not survive next to it
        }
        finally
        {
            hold.TrySetResult();
            Directory.Delete(tempDir, true);
        }
    }
}
