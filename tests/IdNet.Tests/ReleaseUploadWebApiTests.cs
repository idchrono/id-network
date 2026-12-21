using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using IdNet.Core.Coordination;
using IdNet.Core.Updates;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>The /api/downloads write surface (plan release-upload-web-ui task 02) over real HTTP against a fixture
/// downloads dir with a real <see cref="ReleasePublisher"/> wired via WebOptions.DownloadsPublisher: all three routes
/// are Bearer-gated (401 before the 503-wiring check), PUT streams the raw body and echoes the real sha256/size,
/// hostile version/name inputs answer 400 with nothing on disk (the kernel whitelist rejects before Path.Combine),
/// publish finalizes a staged release with the artifact table and 409s on re-publish and concurrent runs, the
/// optional manifest cross-check aborts a mismatched publish with 400 naming the artifact, DELETE rolls back with
/// 404/409/204, and the routes answer 503 while no publisher is wired. The public read surface and the GET stay
/// covered by DownloadsWebApiTests / DownloadEndpointTests.</summary>
public class ReleaseUploadWebApiTests : IAsyncLifetime
{
    private const string Token = "release-upload-web-test-token";

    // Stamps are lexicographically sortable — these order old → new regardless of insertion order.
    private const string OldVersion = "2026.10.08.153000";
    private const string NewVersion = "2026.10.09.090000";

    private readonly InMemoryNetworkRegistry _registry = new();
    private readonly StubClientAdmin _clients = new();
    private string _dlDir = null!;
    private readonly string _keyFile = Path.Combine(Path.GetTempPath(), $"idnet-relup-keys-{Guid.NewGuid():N}", "update-sign-key.json"); // #210: publishers sign — every publish through the admin UI must carry the signature
    private DownloadsState _state = null!;
    private ReleasePublisher _publisher = null!;
    private WebServer _web = null!;
    private HttpClient _http = null!;

    public Task InitializeAsync()
    {
        _dlDir = Path.Combine(Path.GetTempPath(), $"idnet-relup-{Guid.NewGuid():N}");
        _state = new DownloadsState(_dlDir); // the dir does not exist yet — Load degrades to empty, the publisher creates it
        _publisher = new ReleasePublisher(_dlDir, onChanged: _state.Reload, signingKeyPath: _keyFile);
        _web = Wire(_dlDir, _publisher, _state);
        _web.Start();
        _http = Client(_web);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _web.DisposeAsync();
        try { Directory.Delete(_dlDir, recursive: true); } catch { }
        try { Directory.Delete(Path.GetDirectoryName(_keyFile)!, recursive: true); } catch { }
    }

    // ---- auth -----------------------------------------------------------------------------

    [Fact]
    public async Task All_Three_Write_Routes_Without_A_Valid_Token_Are_401()
    {
        foreach (var auth in new string?[] { null, "nope" }) // missing bearer, then a wrong one
        {
            using var put = await _http.SendAsync(Req(HttpMethod.Put, $"/api/downloads/artifact/{NewVersion}/idnet-client-linux-x64",
                new ByteArrayContent(Content("x")), auth));
            Assert.Equal(HttpStatusCode.Unauthorized, put.StatusCode);

            using var post = await _http.SendAsync(Req(HttpMethod.Post, "/api/downloads/publish", Json(new { version = NewVersion }), auth));
            Assert.Equal(HttpStatusCode.Unauthorized, post.StatusCode);

            using var del = await _http.SendAsync(Req(HttpMethod.Delete, $"/api/downloads/{NewVersion}", null, auth));
            Assert.Equal(HttpStatusCode.Unauthorized, del.StatusCode);
        }

        Assert.Empty(Directory.GetFileSystemEntries(_dlDir)); // the 401 path never touches the publisher — nothing on disk
    }

    [Fact]
    public async Task Write_Routes_Without_A_Publisher_Wired_Are_503_And_Auth_Wins_First()
    {
        var dir = TempDir();
        try
        {
            // the routes exist always (same route table) but answer 503 once authenticated — the backups convention
            var web = Wire(dir, publisher: null);
            web.Start();
            using var http = Client(web);
            try
            {
                using var put = await http.SendAsync(Req(HttpMethod.Put, $"/api/downloads/artifact/{NewVersion}/idnet-client-linux-x64", new ByteArrayContent(Content("x"))));
                await Assert503Async(put);

                using var post = await http.SendAsync(Req(HttpMethod.Post, "/api/downloads/publish", Json(new { version = NewVersion })));
                await Assert503Async(post);

                using var del = await http.SendAsync(Req(HttpMethod.Delete, $"/api/downloads/{NewVersion}"));
                await Assert503Async(del);

                // 401 before 503: an unauthenticated caller cannot even learn whether publishing is wired
                using var anon = await http.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/downloads/{NewVersion}"));
                Assert.Equal(HttpStatusCode.Unauthorized, anon.StatusCode);
            }
            finally { await web.DisposeAsync(); }
        }
        finally { Directory.Delete(dir, true); }
    }

    // ---- PUT artifact -----------------------------------------------------------------------

    [Fact]
    public async Task Put_Artifact_Streams_The_Body_And_Returns_Its_Real_Sha256_And_Size()
    {
        var bytes = Content("streamed artifact bytes");
        using var res = await _http.SendAsync(Req(HttpMethod.Put, $"/api/downloads/artifact/{NewVersion}/idnet-client-linux-x64", new ByteArrayContent(bytes)));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var d = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(4, d.EnumerateObject().Count());
        Assert.Equal(NewVersion, d.GetProperty("version").GetString());
        Assert.Equal("idnet-client-linux-x64", d.GetProperty("name").GetString());
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant(), d.GetProperty("sha256").GetString());
        Assert.Equal(bytes.LongLength, d.GetProperty("size").GetInt64());

        // the bytes went to the staging dir — nothing published yet, no manifest, no version dir
        var staged = Path.Combine(_dlDir, $".staging-{NewVersion}", "idnet-client-linux-x64");
        Assert.True(File.Exists(staged));
        Assert.Equal(bytes, File.ReadAllBytes(staged));
        Assert.False(Directory.Exists(Path.Combine(_dlDir, NewVersion)));
        Assert.False(File.Exists(Path.Combine(_dlDir, "manifest.json")));
    }

    [Fact]
    public async Task Put_Artifact_Rejects_Hostile_And_Unknown_Inputs_With_400_And_Nothing_On_Disk()
    {
        // Plain rejections over the normal client: bad stamp shape, name outside the whitelist.
        foreach (var path in new[]
        {
            "/api/downloads/artifact/not-a-stamp/idnet-client-linux-x64", // stamp shape
            $"/api/downloads/artifact/{NewVersion}/evil-binary", // name outside the whitelist
        })
        {
            using var res = await _http.SendAsync(Req(HttpMethod.Put, path, new ByteArrayContent(Content("must never reach disk"))));
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.False(string.IsNullOrEmpty(doc.RootElement.GetProperty("error").GetString()));
        }

        // The traversal cases go over a raw socket so the wire really carries %2E%2E (HttpClient's Uri stack
        // normalizes it client-side). Kestrel applies RFC-3986 dot-segment removal to the DECODED path — the
        // encoded form collapses before routing, so ".." can never become a route value at all (a transport-level
        // front defense; 405 here, the collapsed path matches another verb's route). The decoded form is what the
        // whitelist itself rejects with 400 before any Path.Combine — pinned directly on Stage in
        // ReleasePublisherTests; through this server both layers answer failure with nothing written to disk.
        foreach (var target in new[]
        {
            "/api/downloads/artifact/%2E%2E/idnet-client-linux-x64", // traversal version (encoded on the wire)
            $"/api/downloads/artifact/{NewVersion}/%2E%2E", // traversal name (encoded on the wire)
        })
        {
            var raw = await PutRawAsync(target, "must never reach disk");
            Assert.Matches(@"HTTP/1\.1 4\d\d ", raw); // collapsed before the handler — a transport 4xx, never a 2xx/5xx
        }

        // The same segments un-double-encodable — a literal "%2E%2E" string survives normalization and IS delivered
        // as a route value: the whitelist answers 400 (and "." / ".." shaped values can only arrive this encoded
        // way, which the collapse above already refuses).
        foreach (var path in new[]
        {
            $"/api/downloads/artifact/{Uri.EscapeDataString("../x")}/idnet-client-linux-x64", // traversal-shaped version, double-escaped
            $"/api/downloads/artifact/{NewVersion}/{Uri.EscapeDataString("idnet-client-win.exe/..")}", // traversal-shaped name
        })
        {
            using var res = await _http.SendAsync(Req(HttpMethod.Put, path, new ByteArrayContent(Content("must never reach disk"))));
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode); // never a Path.Combine, never a 500
        }

        Assert.Empty(Directory.GetFileSystemEntries(_dlDir)); // every rejection happens before any disk touch
    }

    // Spec #387: the OpenWrt x64 publish is gone — the dropped name is now a stray (400, nothing on disk) while the
    // arm64 artifact still rides the same stage + publish path.
    [Fact]
    public async Task The_Dropped_OpenWrt_X64_Name_Is_Rejected_While_Arm64_Still_Stages_And_Publishes()
    {
        using var bad = await Put(NewVersion, "idnet-client-openwrt-x64", Content("must never reach disk"));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Empty(Directory.GetFileSystemEntries(_dlDir)); // rejected before any disk touch — no staging dir, no bytes

        var arm = Content("openwrt arm64 bytes");
        using var put = await Put(NewVersion, "idnet-client-openwrt-arm64", arm);
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.True(File.Exists(Path.Combine(_dlDir, $".staging-{NewVersion}", "idnet-client-openwrt-arm64"))); // staged

        using var pub = await Publish(NewVersion);
        Assert.Equal(HttpStatusCode.OK, pub.StatusCode);
        var d = JsonDocument.Parse(await pub.Content.ReadAsStringAsync()).RootElement;
        var arts = d.GetProperty("artifacts");
        Assert.Equal(1, arts.GetArrayLength());
        Assert.Equal("openwrt-arm64", arts[0].GetProperty("platform").GetString()); // the platform_of mapping, not the file stem
        Assert.Equal("idnet-client-openwrt-arm64", arts[0].GetProperty("file").GetString());
        Assert.True(File.Exists(Path.Combine(_dlDir, NewVersion, "idnet-client-openwrt-arm64"))); // published
    }

    // ---- POST publish -----------------------------------------------------------------------

    [Fact]
    public async Task Publish_After_Staged_Puts_Returns_The_Table_And_Get_Reflects_The_New_Latest()
    {
        var linux = Content("linux bytes");
        var mac = Content("mac bytes");
        Assert.Equal(HttpStatusCode.OK, (await Put(NewVersion, "idnet-client-linux-x64", linux)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Put(NewVersion, "idnet-client-mac", mac)).StatusCode);

        // manifest field omitted entirely — tolerated, the cross-check simply does not run
        using var res = await _http.SendAsync(Req(HttpMethod.Post, "/api/downloads/publish", Json(new { version = NewVersion })));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var d = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;

        // the published artifact table — same row shapes as the GET's versions[] entries, whitelist order
        Assert.Equal(3, d.EnumerateObject().Count());
        Assert.Equal(NewVersion, d.GetProperty("version").GetString());
        Assert.True(d.GetProperty("latest").GetBoolean());
        var arts = d.GetProperty("artifacts");
        Assert.Equal(2, arts.GetArrayLength());
        Assert.Equal("linux-x64", arts[0].GetProperty("platform").GetString()); // the platform_of mapping, not the file stem
        Assert.Equal("idnet-client-linux-x64", arts[0].GetProperty("file").GetString());
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(linux)).ToLowerInvariant(), arts[0].GetProperty("sha256").GetString());
        Assert.Equal(linux.LongLength, arts[0].GetProperty("size").GetInt64());
        Assert.Equal("osx-arm64", arts[1].GetProperty("platform").GetString());

        // disk truth: the staging dir moved into the version dir, the root manifest says latest = NewVersion
        Assert.False(Directory.Exists(Path.Combine(_dlDir, $".staging-{NewVersion}")));
        Assert.True(File.Exists(Path.Combine(_dlDir, NewVersion, "idnet-client-linux-x64")));
        var published = DownloadsManifest.Parse(File.ReadAllText(Path.Combine(_dlDir, "manifest.json")));
        Assert.Equal(NewVersion, published.Latest);

        // spec #210: the admin-UI publish flow produces a manifest.json with a signature — signed at the single write
        // point, the same key the clients pin, minted on this first publish.
        Assert.NotNull(published.Signature);
        Assert.True(UpdateSigning.TryVerify(published, UpdateSigningKeyStore.LoadOrMint(_keyFile, out _).PublicHex));

        // GET /api/downloads reflects it WITHOUT a restart or a re-wire: the shared holder was reloaded by the
        // publisher (plan task 03) and the card reads its Current per request.
        using (var get = await _http.SendAsync(Req(HttpMethod.Get, "/api/downloads")))
        {
            Assert.Equal(HttpStatusCode.OK, get.StatusCode);
            var versions = JsonDocument.Parse(await get.Content.ReadAsStringAsync()).RootElement.GetProperty("versions");
            Assert.Equal(1, versions.GetArrayLength());
            Assert.Equal(NewVersion, versions[0].GetProperty("version").GetString());
            Assert.True(versions[0].GetProperty("latest").GetBoolean());
        }
    }

    [Fact]
    public async Task Publish_A_Second_Time_For_The_Same_Version_Is_409()
    {
        Assert.Equal(HttpStatusCode.OK, (await Put(NewVersion, "idnet-client-linux-x64", Content("bytes"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Publish(NewVersion)).StatusCode);

        using var again = await Publish(NewVersion); // the table is cleared, the dir is there — the kernel still answers 409, not "nothing staged"
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        using var doc = JsonDocument.Parse(await again.Content.ReadAsStringAsync());
        Assert.Contains("already published", doc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Publish_Bad_Requests_Answer_400()
    {
        // nothing staged for a well-shaped stamp → 400 (the kernel's "nothing staged" rejection)
        using (var nothing = await Publish(NewVersion))
        {
            Assert.Equal(HttpStatusCode.BadRequest, nothing.StatusCode);
        }

        // bad stamp → 400 before anything else is consulted
        using (var stamp = await Publish("bogus"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, stamp.StatusCode);
            Assert.Contains("release stamp", JsonDocument.Parse(await stamp.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
        }

        // missing / empty / malformed JSON body → 400, not a 500
        using (var empty = await _http.SendAsync(Req(HttpMethod.Post, "/api/downloads/publish", new StringContent(""))))
        {
            Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        }

        using (var bad = await _http.SendAsync(Req(HttpMethod.Post, "/api/downloads/publish", new StringContent("{oops", Encoding.UTF8, "application/json"))))
        {
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        }

        Assert.Empty(Directory.GetFileSystemEntries(_dlDir)); // no rejection above wrote a byte
    }

    [Fact]
    public async Task Publish_Cross_Check_Mismatch_Is_400_Naming_The_Artifact_And_Leaves_Nothing()
    {
        var bytes = Content("the real artifact bytes");
        Assert.Equal(HttpStatusCode.OK, (await Put(NewVersion, "idnet-client-linux-x64", bytes)).StatusCode);

        // the expected manifest carries a sha256 the staged bytes will never match
        var expected = new DownloadsManifest
        {
            Latest = NewVersion,
            Versions =
            {
                new DownloadVersionEntry
                {
                    Version = NewVersion,
                    Artifacts = { new DownloadArtifact { Platform = "linux-x64", File = "idnet-client-linux-x64", Sha256 = new string('0', 64), Size = bytes.LongLength } },
                },
            },
        };
        using var mismatch = await _http.SendAsync(Req(HttpMethod.Post, "/api/downloads/publish", Json(new { version = NewVersion, manifest = expected.ToJson() })));
        Assert.Equal(HttpStatusCode.BadRequest, mismatch.StatusCode);
        var err = JsonDocument.Parse(await mismatch.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString();
        Assert.Contains("idnet-client-linux-x64", err); // the message names the offending artifact
        Assert.Empty(Directory.GetFileSystemEntries(_dlDir)); // aborted before the move, and the abort cleaned the staging too

        // the same release with a CORRECT manifest now publishes fine
        var realSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
        expected.Versions[0].Artifacts[0] = new DownloadArtifact { Platform = "linux-x64", File = "idnet-client-linux-x64", Sha256 = realSha, Size = bytes.LongLength };
        Assert.Equal(HttpStatusCode.OK, (await Put(NewVersion, "idnet-client-linux-x64", bytes)).StatusCode); // re-stage: the abort dropped the old staging
        using var good = await _http.SendAsync(Req(HttpMethod.Post, "/api/downloads/publish", Json(new { version = NewVersion, manifest = expected.ToJson() })));
        Assert.Equal(HttpStatusCode.OK, good.StatusCode);
    }

    [Fact]
    public async Task Publish_Identical_Bytes_Against_The_Retained_Latest_Is_409_Nothing_Changed()
    {
        var bytes = Content("the same artifact bytes both times");
        await StageAndPublishAsync(OldVersion, ("idnet-client-linux-x64", bytes));

        // A newer stamp over byte-identical bytes for the platform: nothing changed → no publish (plan #132).
        Assert.Equal(HttpStatusCode.OK, (await Put(NewVersion, "idnet-client-linux-x64", bytes)).StatusCode);
        using (var again = await Publish(NewVersion))
        {
            Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
            Assert.Contains("nothing to publish", JsonDocument.Parse(await again.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
        }

        Assert.False(Directory.Exists(Path.Combine(_dlDir, NewVersion))); // no version dir was minted
        Assert.Equal(OldVersion, DownloadsManifest.Parse(File.ReadAllText(Path.Combine(_dlDir, "manifest.json"))).Latest); // manifest untouched
        Assert.True(Directory.Exists(Path.Combine(_dlDir, $".staging-{NewVersion}"))); // staging preserved for the retry

        // The retry: change a byte, publish again under the same stamp — it goes through.
        Assert.Equal(HttpStatusCode.OK, (await Put(NewVersion, "idnet-client-linux-x64", Content("changed bytes"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Publish(NewVersion)).StatusCode);
    }

    [Fact]
    public async Task Publish_A_Stamp_Older_Than_The_Newest_Published_Is_409()
    {
        await StageAndPublishAsync(NewVersion, ("idnet-client-linux-x64", Content("the newest release")));

        Assert.Equal(HttpStatusCode.OK, (await Put(OldVersion, "idnet-client-android.apk", Content("an older stamp"))).StatusCode);
        using var stale = await Publish(OldVersion);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Contains("older than", JsonDocument.Parse(await stale.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());

        Assert.False(Directory.Exists(Path.Combine(_dlDir, OldVersion))); // disk and manifest untouched
        Assert.Equal(NewVersion, DownloadsManifest.Parse(File.ReadAllText(Path.Combine(_dlDir, "manifest.json"))).Latest);
    }

    [Fact]
    public async Task Concurrent_Publish_Is_409_While_The_Gate_Is_Held()
    {
        var dir = TempDir();
        var gated = new GatedReleasePublisher(dir, _keyFile);
        var web = Wire(dir, gated);
        web.Start();
        using var http = Client(web);
        try
        {
            Assert.Equal(HttpStatusCode.OK, (await PutOn(http, NewVersion, "idnet-client-linux-x64", Content("bytes"))).StatusCode);

            var first = http.SendAsync(Req(HttpMethod.Post, "/api/downloads/publish", Json(new { version = NewVersion })));
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!gated.Running && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            Assert.True(gated.Running, "the gated publish should be holding the single-flight slot");

            using var second = await http.SendAsync(Req(HttpMethod.Post, "/api/downloads/publish", Json(new { version = OldVersion })));
            Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);

            gated.ReleaseGate();
            using var firstRes = await first;
            Assert.Equal(HttpStatusCode.OK, firstRes.StatusCode);
            Assert.True(Directory.Exists(Path.Combine(dir, NewVersion))); // and the first publish really completed
        }
        finally
        {
            await web.DisposeAsync();
            Directory.Delete(dir, true);
        }
    }

    // ---- DELETE version ---------------------------------------------------------------------

    [Fact]
    public async Task Delete_Unknown_Version_Is_404_And_Bad_Stamp_Is_400()
    {
        using var unknown = await _http.SendAsync(Req(HttpMethod.Delete, $"/api/downloads/{NewVersion}"));
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        using var stamp = await _http.SendAsync(Req(HttpMethod.Delete, "/api/downloads/not-a-stamp"));
        Assert.Equal(HttpStatusCode.BadRequest, stamp.StatusCode);
    }

    [Fact]
    public async Task Delete_The_Only_Published_Version_Is_409_And_It_Survives()
    {
        await StageAndPublishAsync(NewVersion, ("idnet-client-linux-x64", Content("only release")));

        using var del = await _http.SendAsync(Req(HttpMethod.Delete, $"/api/downloads/{NewVersion}"));
        Assert.Equal(HttpStatusCode.Conflict, del.StatusCode);
        Assert.True(Directory.Exists(Path.Combine(_dlDir, NewVersion))); // the refusal left the release untouched
    }

    [Fact]
    public async Task Delete_With_Two_Versions_Is_204_And_Get_Reflects_The_Removal()
    {
        // Distinct platforms: under per-platform retention (plan #132) a v2 publishing the SAME artifact would replace
        // v1's copy entirely, leaving one release — the DELETE-under-test needs two coexisting ones.
        await StageAndPublishAsync(OldVersion, ("idnet-client-android.apk", Content("old bytes")));
        await StageAndPublishAsync(NewVersion, ("idnet-client-linux-x64", Content("new bytes")));

        using var del = await _http.SendAsync(Req(HttpMethod.Delete, $"/api/downloads/{NewVersion}"));
        Assert.Equal(HttpStatusCode.NoContent, del.StatusCode);
        Assert.False(Directory.Exists(Path.Combine(_dlDir, NewVersion)));

        // the still-running server's GET shows only the old version — the holder reload fired by the delete, and the
        // latest-fallback marks it (manifest.Latest still names the deleted release; DownloadsCatalog falls back to the
        // newest survivor). No restart, no second web wiring (plan task 03).
        using (var get = await _http.SendAsync(Req(HttpMethod.Get, "/api/downloads")))
        {
            var versions = JsonDocument.Parse(await get.Content.ReadAsStringAsync()).RootElement.GetProperty("versions");
            Assert.Equal(1, versions.GetArrayLength());
            Assert.Equal(OldVersion, versions[0].GetProperty("version").GetString());
            Assert.True(versions[0].GetProperty("latest").GetBoolean());
        }
    }

    [Fact]
    public async Task Delete_When_Manifest_Rewrite_Fails_Answers_500_JSON_Naming_The_Reason()
    {
        // Distinct platforms so both releases coexist under per-platform retention (plan #132) — the delete must reach the manifest rewrite.
        await StageAndPublishAsync(OldVersion, ("idnet-client-android.apk", Content("old bytes")));
        await StageAndPublishAsync(NewVersion, ("idnet-client-linux-x64", Content("new bytes")));

        // Sabotage the manifest rewrite deterministically on every platform: a DIRECTORY named manifest.json makes the
        // atomic temp move throw — standing in for a real storage failure (the live shape was an rsync-published tree
        // owned by another user than the service account; that must answer 500 WITH the OS reason, never a bare 500).
        var manifest = Path.Combine(_dlDir, "manifest.json");
        File.Delete(manifest);
        Directory.CreateDirectory(manifest);
        try
        {
            using var del = await _http.SendAsync(Req(HttpMethod.Delete, $"/api/downloads/{NewVersion}"));
            Assert.Equal(HttpStatusCode.InternalServerError, del.StatusCode);
            using var doc = JsonDocument.Parse(await del.Content.ReadAsStringAsync());
            Assert.Contains("could not rewrite manifest.json", doc.RootElement.GetProperty("error").GetString());
        }
        finally
        {
            Directory.Delete(manifest); // so the fixture teardown can reclaim the dir
        }
    }

    // ---- SSE downloads event (plan task 03) ---------------------------------------------------

    [Fact]
    public async Task The_Sse_Stream_Fires_A_Downloads_Event_When_A_Release_Is_Published()
    {
        // open the stream first: the subscription happens before the ": connected" flush the
        // ResponseHeadersRead await observes, so the event below cannot be missed (the backup-event pattern)
        var res = await _http.SendAsync(Req(HttpMethod.Get, "/api/events"), HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var reader = new StreamReader(await res.Content.ReadAsStreamAsync());
        Assert.Equal(HttpStatusCode.OK, (await Put(NewVersion, "idnet-client-linux-x64", Content("sse bytes"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Publish(NewVersion)).StatusCode); // the publisher reloads the shared holder → Changed → SSE

        var sb = new StringBuilder();
        string? line;
        var gotEvent = false;
        while ((line = await reader.ReadLineAsync()) is not null)
        {
            sb.AppendLine(line);
            if (line == "event: downloads")
            {
                gotEvent = true;
                continue; // its data line is the next one
            }

            if (gotEvent && line.StartsWith("data: ", StringComparison.Ordinal))
            {
                break;
            }
        }

        Assert.True(gotEvent, "the stream should have carried a downloads event:\n" + sb);
        var ev = JsonDocument.Parse(line!["data: ".Length..]).RootElement;
        Assert.Equal(1, ev.GetProperty("versions").GetInt32()); // cache-invalidation ping: counts, the UI refetches
        Assert.Equal(NewVersion, ev.GetProperty("latest").GetString());
        res.Dispose();
    }

    // ---- fixture helpers ----------------------------------------------------------------------

    /// <summary>A web server wired for the downloads trio: with the mutable holder (plan task 03) a wired server's GET
    /// reads the CURRENT catalog, so publishing through the wired publisher hot-swaps the card without a re-Load.
    /// Tests that pass no state never read the card; the publisher may be null for the 503 case.</summary>
    private WebServer Wire(string dir, ReleasePublisher? publisher, DownloadsState? state = null) =>
        new(new WebOptions(0, Token, _registry, _clients, DownloadsEnabled: true, DownloadsDir: dir,
            DownloadsPublisher: publisher, DownloadsState: state));

    private static HttpClient Client(WebServer web) =>
        new() { BaseAddress = new Uri(web.BaseUrl), Timeout = TimeSpan.FromSeconds(30) };

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"idnet-relup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static byte[] Content(string s) => Encoding.UTF8.GetBytes(s);

    private static System.Net.Http.Headers.AuthenticationHeaderValue Bearer(string? token = null) =>
        new("Bearer", token ?? Token);

    private HttpRequestMessage Req(HttpMethod m, string path, HttpContent? content = null, string? token = Token)
    {
        var req = new HttpRequestMessage(m, path);
        if (token is not null)
        {
            req.Headers.Authorization = Bearer(token);
        }

        if (content is not null)
        {
            req.Content = content;
        }

        return req;
    }

    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private Task<HttpResponseMessage> PutOn(HttpClient http, string version, string name, byte[] bytes) =>
        http.SendAsync(Req(HttpMethod.Put, $"/api/downloads/artifact/{version}/{name}", new ByteArrayContent(bytes)));

    /// <summary>A PUT written straight onto the socket so the request target keeps its %2E%2E escapes verbatim
    /// (Uri/HttpClient would normalize the dot segment before the wire). Returns the full response text.</summary>
    private async Task<string> PutRawAsync(string rawTarget, string body)
    {
        var host = new Uri(_web.BaseUrl);
        using var socket = new TcpClient();
        await socket.ConnectAsync(host.Host, host.Port);
        var stream = socket.GetStream();
        var payload = Encoding.UTF8.GetBytes(body);
        var head = $"PUT {rawTarget} HTTP/1.1\r\nHost: {host.Authority}\r\nAuthorization: Bearer {Token}\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
        await stream.WriteAsync(payload);
        var response = new MemoryStream();
        await stream.CopyToAsync(response); // Connection: close — EOF is the end of the response
        return Encoding.ASCII.GetString(response.ToArray());
    }

    private Task<HttpResponseMessage> Put(string version, string name, byte[] bytes) => PutOn(_http, version, name, bytes);

    private Task<HttpResponseMessage> Publish(string version) =>
        _http.SendAsync(Req(HttpMethod.Post, "/api/downloads/publish", Json(new { version })));

    /// <summary>PUT one artifact and POST publish it, asserting both succeeded — the setup for the DELETE tests.</summary>
    private async Task StageAndPublishAsync(string version, params (string Name, byte[] Bytes)[] artifacts)
    {
        foreach (var (name, bytes) in artifacts)
        {
            using var put = await Put(version, name, bytes);
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        }

        using var pub = await Publish(version);
        Assert.Equal(HttpStatusCode.OK, pub.StatusCode);
    }

    private static async Task Assert503Async(HttpResponseMessage res)
    {
        Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Equal("publishing is not wired on this server", doc.RootElement.GetProperty("error").GetString());
    }

    /// <summary>A publisher whose publish parks inside the single-flight slot (the virtual PublishCore seam, same
    /// trick as GatedBackupService) — lets the concurrent-409 test observe it through HTTP, not a 150 MB artifact.</summary>
    private sealed class GatedReleasePublisher : ReleasePublisher
    {
        private readonly ManualResetEventSlim _release = new(false);
        public GatedReleasePublisher(string downloadsDir, string keyFile) : base(downloadsDir, null, keyFile) { }
        public void ReleaseGate() => _release.Set();

        protected override DownloadsManifest PublishCore(string version, string? expectedManifestJson)
        {
            _release.Wait(TimeSpan.FromSeconds(10)); // parked while the gate is held
            return base.PublishCore(version, expectedManifestJson);
        }
    }

    // Stubs: the write routes never hit the admin surfaces — plumbing for WebOptions only.
    private sealed class StubClientAdmin : IClientAdmin
    {
        public ClientConfig CreateClient(string name, string serverHost) => throw new NotSupportedException();
        public IReadOnlyList<ClientRecord> GetClients() => [];
        public bool RevokeClient(string clientId) => false;
    }
}
