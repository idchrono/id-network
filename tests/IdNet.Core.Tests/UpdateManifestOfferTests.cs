using System.Security.Cryptography;
using System.Text;
using IdNet.Core.Protocol;
using IdNet.Core.Updates;

namespace IdNet.Tests;

/// <summary>The shared update-manifest model + client-side offer selection in IdNet.Core.Updates (plan #28 off-mesh updates task 01; per-platform selection per plan #132): the relocated wire shape still parses/serializes byte-compatibly from the client side, and UpdateOffers turns a fetched manifest.json into an offer for one platform — the newer/equal/older × platform present/missing matrix (the newest entry CARRYING THIS PLATFORM wins, the latest marker plays no part), URL building and garbage degradation. Pure strings over the real Core API, no HTTP, no disk.
/// <para>Spec #278 (update-fetch caps) adds the shared <see cref="BoundedRead"/>: it must abort at the cap having
/// materialized nothing over it — an endless body proves the abort comes from the cap, never from the stream ending —
/// and the manifest's artifact <c>Size</c> must ride the selected offer down to the download cap (desktop
/// <c>UpdateService</c> and Android <c>ApkUpdate</c> share this selection). The end-to-end pair of these — the
/// production fetcher against a 3 MiB body and the capped artifact stream — lives in UpdateServiceTests.</para></summary>
public class UpdateManifestOfferTests
{
    private const string Current = "2026.01.01.000000"; // pinned current stamp: the newer/equal/older matrix is deterministic no matter how this build was stamped
    private const string Newer = "2099.12.31.235959";   // strictly newer than any real stamp (and than a dev build's "dev")
    private const string Middle = "2098.12.31.235959";  // newer than Current, older than Newer — the retained-older entry of the plan #132 shape
    private const string Older = "2025.12.31.235959";
    private const string BaseUrl = "https://dl.example.com/downloads"; // trailing slash intentionally absent — the selector adds it

    private static string HashFor(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    private static DownloadArtifact Artifact(string platform, string file) => new() { Platform = platform, File = file, Sha256 = HashFor(file), Size = 7 };

    private static DownloadVersionEntry Entry(string version, params DownloadArtifact[] artifacts) => new() { Version = version, Artifacts = artifacts.ToList() };

    private static DownloadsManifest Manifest(string? latest, params DownloadVersionEntry[] versions) => new() { Latest = latest, Versions = versions.ToList() };

    /// <summary>One release published for one RID, marked latest — the shape every selection test varies.</summary>
    private static DownloadsManifest Release(string version, params string[] platforms) =>
        Manifest(version, Entry(version, platforms.Select(p => Artifact(p, $"idnet-client-{p}")).ToArray()));

    // ---- wire-shape round trip through the relocated model (client side) ----------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Manifest_Round_Trips_Through_CamelCase_Wire_Shape()
    {
        var manifest = Manifest(Newer, Entry(Newer, Artifact("linux-x64", "idnet-client-linux-x64"), Artifact("android", "idnet-client-android.apk")));

        // camelCase keys pinned exactly — byte-compatibility with what the release workflow (tools/IdNet.ReleaseManifest) writes is the whole point of sharing this type.
        var expected = "{\"latest\":\"" + Newer + "\",\"versions\":[{\"version\":\"" + Newer + "\",\"artifacts\":[" +
            $"{{\"platform\":\"linux-x64\",\"file\":\"idnet-client-linux-x64\",\"sha256\":\"{HashFor("idnet-client-linux-x64")}\",\"size\":7}}," +
            $"{{\"platform\":\"android\",\"file\":\"idnet-client-android.apk\",\"sha256\":\"{HashFor("idnet-client-android.apk")}\",\"size\":7}}]}}]}}";
        Assert.Equal(expected, manifest.ToJson());

        var back = DownloadsManifest.Parse(manifest.ToJson());
        Assert.Equal(manifest.Latest, back.Latest);
        Assert.Single(back.Versions);
        Assert.Equal(Newer, back.Versions[0].Version);
        for (var i = 0; i < manifest.Versions[0].Artifacts.Count; i++)
        {
            var a = manifest.Versions[0].Artifacts[i];
            var b = back.Versions[0].Artifacts[i];
            Assert.Equal((a.Platform, a.File, a.Sha256, a.Size), (b.Platform, b.File, b.Sha256, b.Size)); // sha256/size verbatim through the round trip
        }

        Assert.DoesNotContain("\"latest\"", Manifest(null, Entry(Newer)).ToJson()); // nulls omitted, as served
    }

    // ---- offer selection: newer/equal/older × platform present/missing (plan #132) --------------------------------

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(Newer, "linux-x64", true)]   // strictly newer + this platform published → an offer
    [InlineData(Current, "linux-x64", false)] // equal stamp: never reinstall the same build
    [InlineData(Older, "linux-x64", false)]   // older stamp: never downgrade
    [InlineData(Newer, "win-x64", false)]     // newer but NO release publishes THIS platform — silently up-to-date
    public void Single_Release_Selects_By_Stamp_And_Platform(string version, string platformKey, bool expectsOffer)
    {
        var offer = UpdateOffers.SelectOffer(Release(version, "linux-x64"), BaseUrl, platformKey, Current);
        if (!expectsOffer)
        {
            Assert.Null(offer);
            return;
        }

        Assert.NotNull(offer);
        Assert.Equal(version, offer.Version);
        Assert.Equal(HashFor($"idnet-client-{platformKey}"), offer.Sha256); // THIS artifact's hash — not another platform's
        Assert.Equal($"{BaseUrl}/{version}/idnet-client-{platformKey}", offer.Url);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Newest_Entry_With_This_Platform_Wins_Regardless_Of_Order()
    {
        var manifest = Manifest(null, Entry(Older, Artifact("linux-x64", "old")), Entry(Newer, Artifact("linux-x64", "new"))); // deliberately out of order, no marker
        var offer = UpdateOffers.SelectOffer(manifest, BaseUrl, "linux-x64", Current);

        Assert.NotNull(offer);
        Assert.Equal(Newer, offer.Version); // newest stamp wins (stamps sort chronologically by ordinal name order)
        Assert.Equal(HashFor("new"), offer.Sha256);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("")]           // empty marker
    [InlineData("1999.01.01-000000")] // marker naming NO existing entry
    [InlineData(Older)]        // marker naming an OLDER existing entry
    public void Marker_Takes_No_Part_In_Offer_Selection(string latestMarker)
    {
        // Plan #132: offers resolve per platform from the versions list; the latest marker is the catalog's/announcement's notion, not the client's.
        var manifest = Manifest(latestMarker, Entry(Newer, Artifact("linux-x64", "new")), Entry(Older, Artifact("linux-x64", "old")));
        var offer = UpdateOffers.SelectOffer(manifest, BaseUrl, "linux-x64", Current);

        Assert.NotNull(offer);
        Assert.Equal(Newer, offer.Version);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Platform_Skipped_By_The_Newest_Release_Is_Offered_From_The_Older_One()
    {
        // The plan #132 case: the newest release carries another platform, the retained older one still carries this client's → the older artifact IS the offer.
        var manifest = Manifest(Newer, Entry(Newer, Artifact("win-x64", "w")), Entry(Middle, Artifact("linux-x64", "l")));
        var offer = UpdateOffers.SelectOffer(manifest, BaseUrl, "linux-x64", Current);

        Assert.NotNull(offer);
        Assert.Equal(Middle, offer.Version);
        Assert.Equal(HashFor("l"), offer.Sha256);
        Assert.Equal($"{BaseUrl}/{Middle}/l", offer.Url);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Per_Platform_Matrix_Offers_Resolve_Independently_And_Stay_Strictly_Newer()
    {
        // The AC-5 matrix: latest = v2 carrying linux only, v1 retains android (the retention shape plan #132 produces).
        var v1 = "2098.12.31.235959"; // newer than Current, older than Newer
        var manifest = Manifest(Newer,
            Entry(Newer, Artifact("linux-x64", "idnet-client-linux-x64")),
            Entry(v1, Artifact("android", "idnet-client-android.apk")));

        var android = UpdateOffers.SelectOffer(manifest, BaseUrl, "android", Current);
        Assert.NotNull(android);
        Assert.Equal(v1, android.Version); // the retained v1 APK, not "silently up-to-date behind v2"
        Assert.Equal(HashFor("idnet-client-android.apk"), android.Sha256);
        Assert.Equal($"{BaseUrl}/{v1}/idnet-client-android.apk", android.Url);

        Assert.Null(UpdateOffers.SelectOffer(manifest, BaseUrl, "android", v1)); // equal stamp: never reinstall
        Assert.Null(UpdateOffers.SelectOffer(manifest, BaseUrl, "android", "2099.01.01.000000")); // current > v1: never downgrade, no cross-platform rescue

        var linux = UpdateOffers.SelectOffer(manifest, BaseUrl, "linux-x64", Current);
        Assert.NotNull(linux);
        Assert.Equal(Newer, linux.Version); // the linux client sees v2
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Server_Artifacts_Never_Shadow_The_Client_Offer()
    {
        // Spec #234: the server binaries ride the same version entry under server-* platform keys — selection is keyed by
        // platform, so they must never shadow the client's offer (whatever their order in the entry) and never substitute
        // for a missing client artifact.
        var manifest = Manifest(Newer,
            Entry(Newer,
                Artifact("server-linux-x64", "idnet-server-linux-x64"), // first on purpose: order must not matter
                Artifact("linux-x64", "idnet-client-linux-x64")));

        var linux = UpdateOffers.SelectOffer(manifest, BaseUrl, "linux-x64", Current);
        Assert.NotNull(linux);
        Assert.Equal(Newer, linux.Version);
        Assert.Equal(HashFor("idnet-client-linux-x64"), linux.Sha256); // the client artifact, not the leading server one
        Assert.Equal($"{BaseUrl}/{Newer}/idnet-client-linux-x64", linux.Url);

        Assert.Null(UpdateOffers.SelectOffer(manifest, BaseUrl, "win-x64", Current)); // a server artifact is not a client artifact: a platform with no client artifact gets nothing
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Blank_Hash_On_The_Newest_Artifact_Falls_To_The_Older_One()
    {
        // An artifact with nothing verifiable in it does not count for the platform pick — the newest USABLE copy is offered.
        var manifest = Manifest(Newer,
            Entry(Newer, new DownloadArtifact { Platform = "linux-x64", File = "f", Sha256 = "", Size = 1 }),
            Entry(Middle, Artifact("linux-x64", "idnet-client-linux-x64")));
        var offer = UpdateOffers.SelectOffer(manifest, BaseUrl, "linux-x64", Current);

        Assert.Equal(Middle, offer?.Version);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Empty_Hash_Or_Missing_DownloadsUrl_Is_No_Offer()
    {
        var noHash = Manifest(Newer, Entry(Newer, new DownloadArtifact { Platform = "linux-x64", File = "f", Sha256 = "", Size = 1 }));
        Assert.Null(UpdateOffers.SelectOffer(noHash, BaseUrl, "linux-x64", Current)); // present-but-empty hash: nothing to verify against

        var ok = Release(Newer, "linux-x64");
        Assert.Null(UpdateOffers.SelectOffer(ok, null, "linux-x64", Current));   // nowhere to download from
        Assert.Null(UpdateOffers.SelectOffer(ok, "  ", "linux-x64", Current));
        Assert.Null(UpdateOffers.SelectOffer((DownloadsManifest?)null, BaseUrl, "linux-x64", Current)); // nothing published → silently up-to-date
        Assert.Null(UpdateOffers.SelectOffer(Manifest(null), BaseUrl, "linux-x64", Current));           // manifest with zero versions

        var dev = UpdateOffers.SelectOffer(Release(Newer, "android"), BaseUrl, "android", "dev"); // unstamped dev build: always offered a real stamp (AppVersion rule)
        Assert.NotNull(dev);
    }

    // ---- spec #301: the newest per-platform artifact ignoring the stamp gate (the check's not-newer vs no-artifact) ------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void NewestForPlatform_Ignores_The_Stamp_Gate_That_SelectOffer_Enforces()
    {
        var manifest = Release(Newer, "linux-x64");

        Assert.Null(UpdateOffers.SelectOffer(manifest, BaseUrl, "linux-x64", Newer)); // equal stamp: never an offer…
        var newest = UpdateOffers.NewestForPlatform(manifest, BaseUrl, "linux-x64");
        Assert.NotNull(newest);                                                       // …but the source DOES publish this platform…
        Assert.Equal(Newer, newest!.Version);                                         // …which is what a check reports as "not newer"…
        Assert.Equal(HashFor("idnet-client-linux-x64"), newest.Sha256);                // …with the same artifact data…
        Assert.Equal($"{BaseUrl}/{Newer}/idnet-client-linux-x64", newest.Url);         // …and the same URL/size construction as SelectOffer
        Assert.Equal(7, newest.Size);

        Assert.Null(UpdateOffers.NewestForPlatform(Release(Newer, "win-x64"), BaseUrl, "linux-x64")); // no artifact for this platform → the check's "no artifact" arm
        Assert.Null(UpdateOffers.NewestForPlatform(manifest, null, "linux-x64"));                     // nowhere to download from…
        Assert.Null(UpdateOffers.NewestForPlatform(manifest, "  ", "linux-x64"));
        Assert.Null(UpdateOffers.NewestForPlatform(null, BaseUrl, "linux-x64"));                      // nothing published at all
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void NewestForPlatform_Resolves_The_Retained_Older_Entry_While_Selection_Keeps_Its_Gate()
    {
        // The plan #132 retention shape: the newest release skipped this platform, the retained older one carries it.
        var manifest = Manifest(Newer, Entry(Newer, Artifact("win-x64", "w")), Entry(Middle, Artifact("linux-x64", "l")));

        var newest = UpdateOffers.NewestForPlatform(manifest, BaseUrl, "linux-x64");
        Assert.Equal(Middle, newest?.Version);                       // the retained v1 is this platform's newest copy…
        Assert.Equal($"{BaseUrl}/{Middle}/l", newest?.Url);          // …and that is the version the check would name
        Assert.Null(UpdateOffers.SelectOffer(manifest, BaseUrl, "linux-x64", Middle)); // selection still refuses an equal stamp
    }

    // ---- URL building ------------------------------------------------------------------------------------------

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("https://dl.example.com/downloads")]     // no trailing slash
    [InlineData("https://dl.example.com/downloads/")]    // trailing slash — must not double the separator
    public void Url_Normalizes_Trailing_Slash_On_Both_Sides_Of_The_Join(string downloadsUrl)
    {
        var offer = UpdateOffers.SelectOffer(Release(Newer, "linux-x64"), downloadsUrl, "linux-x64", Current);

        Assert.NotNull(offer);
        Assert.Equal($"https://dl.example.com/downloads/{Newer}/idnet-client-linux-x64", offer.Url);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Leading_Slash_In_File_Name_Is_Too()
    {
        var manifest = Manifest(Newer, Entry(Newer, new DownloadArtifact { Platform = "linux-x64", File = "/idnet-client-linux-x64", Sha256 = "aa", Size = 1 }));
        var offer = UpdateOffers.SelectOffer(manifest, BaseUrl + "/", "linux-x64", Current);

        Assert.NotNull(offer);
        Assert.Equal($"https://dl.example.com/downloads/{Newer}/idnet-client-linux-x64", offer.Url); // no "//" segment whatever the file name looks like
    }

    // ---- spec #378: the artifact's own absolute Url wins over the join (the official GitHub-release feed) ------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void An_Artifact_Carrying_A_Url_Is_Offered_At_That_Url_Not_The_Join()
    {
        // The official feed's manifests carry absolute releases/download/<tag>/<file> URLs (GitHub serves no joinable
        // tree): the artifact's own Url wins, whatever the root it was fetched from looks like.
        const string absUrl = "https://github.com/idchrono/id-network/releases/download/2099.12.31.235959/idnet-client-linux-x64";
        var manifest = Manifest(Newer, Entry(Newer, new DownloadArtifact { Platform = "linux-x64", File = "idnet-client-linux-x64", Sha256 = HashFor("idnet-client-linux-x64"), Size = 7, Url = absUrl }));

        var offer = UpdateOffers.SelectOffer(manifest, BaseUrl, "linux-x64", Current);
        Assert.NotNull(offer);
        Assert.Equal(absUrl, offer.Url); // the manifest's word — not {root}/{version}/{file}

        var newest = UpdateOffers.NewestForPlatform(manifest, BaseUrl, "linux-x64"); // the diagnostic pick follows the SAME rule
        Assert.Equal(absUrl, newest?.Url);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Blank_Url_Falls_Back_To_The_Join_For_Old_Server_Manifests()
    {
        // AC6: a new client reading an old server manifest (no Url fields at all, or blank ones) offers exactly as
        // before — the join {root}/{version}/{file}.
        var noUrl = Manifest(Newer, Entry(Newer, Artifact("linux-x64", "idnet-client-linux-x64")));                                   // the field absent entirely
        var blank = Manifest(Newer, Entry(Newer, new DownloadArtifact { Platform = "linux-x64", File = "idnet-client-linux-x64", Sha256 = HashFor("idnet-client-linux-x64"), Size = 7, Url = "   " }));

        Assert.Equal($"{BaseUrl}/{Newer}/idnet-client-linux-x64", UpdateOffers.SelectOffer(noUrl, BaseUrl, "linux-x64", Current)?.Url);
        Assert.Equal($"{BaseUrl}/{Newer}/idnet-client-linux-x64", UpdateOffers.SelectOffer(blank, BaseUrl, "linux-x64", Current)?.Url);
        Assert.Equal($"{BaseUrl}/{Newer}/idnet-client-linux-x64", UpdateOffers.NewestForPlatform(noUrl, BaseUrl, "linux-x64")?.Url);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Carried_Url_Is_Trimmed_But_Never_Rewritten()
    {
        var padded = "  https://github.com/idchrono/id-network/releases/download/2099.12.31.235959/idnet-client-linux-x64  ";
        var manifest = Manifest(Newer, Entry(Newer, new DownloadArtifact { Platform = "linux-x64", File = "idnet-client-linux-x64", Sha256 = "aa", Size = 1, Url = padded }));

        Assert.Equal(padded.Trim(), UpdateOffers.SelectOffer(manifest, BaseUrl, "linux-x64", Current)?.Url); // whitespace trimmed, URL otherwise verbatim
    }

    // ---- malformed input: no offer, no throw --------------------------------------------------------------------

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json at all")]
    [InlineData("{")]
    [InlineData("{\"latest\":")]           // truncated body (a cut-off HTTP response)
    [InlineData("[1,2,3]")]                                 // right shape of JSON, wrong type for the document
    [InlineData("null")]                                    // bare null parses to an empty manifest → nothing published
    [InlineData("{\"versions\":[{\"version\":\"x\",\"artifacts\":[{\"platform\":\"linux-x64\"}]}]}")] // artifact missing required file/sha256 fields
    [InlineData("{\"versions\":null}")]                     // explicit null where a list is expected
    [InlineData("{\"versions\":[null]}")]                   // null element smuggled into the list
    public void Garbage_Manifest_Is_Silently_No_Offer(string? json)
    {
        var offer = UpdateOffers.SelectOffer(json, BaseUrl, "linux-x64", Current); // must not throw across this surface — a proxy error page is just "no offer"
        Assert.Null(offer);
    }

    // ---- the #210 gate: strict announcement binding + signature layer + fail closed (AC1–AC3 decision table) ------------

    private static UpdateAnnouncement Announcement(string version, string baseUrl, params (string Rid, string Sha)[] artifacts) => new()
    {
        Version = version,
        BaseUrl = baseUrl,
        Artifacts = artifacts.ToDictionary(a => a.Rid, a => a.Sha),
    };

    private static UpdateOffer Offer(string version, string sha) => new(version, sha, $"{BaseUrl}/{version}/idnet-client-linux-x64");

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Announcement_Binds_Its_Own_Root_Strictly_All_Arms()
    {
        const string realSha = "f00d";
        var announced = Announcement(Newer, BaseUrl + "/", ("linux-x64", realSha));

        Assert.Null(UpdateOffers.AnnouncedHashConflict(announced, BaseUrl, "linux-x64", Offer(Newer, realSha))); // version + hash agree → vouched for
        Assert.Contains($"announced v{Newer}", UpdateOffers.AnnouncedHashConflict(announced, BaseUrl, "linux-x64", Offer(Middle, realSha))); // version differs → strict reject (the flipped #38 blind spot)
        Assert.Equal(realSha, UpdateOffers.AnnouncedHashConflict(announced, BaseUrl, "linux-x64", Offer(Newer, "deadbeef"))); // same version, swapped hash → the ANNOUNCED hash (legacy return shape)
        Assert.Contains("carries no artifact", UpdateOffers.AnnouncedHashConflict(announced, BaseUrl, "android", Offer(Newer, realSha))); // platform the announcement does not carry → reject
        Assert.Null(UpdateOffers.AnnouncedHashConflict(announced, "https://other.example.com/downloads", "linux-x64", Offer(Middle, "deadbeef"))); // another root: the announcement is silent — the signature layer decides there
        Assert.Null(UpdateOffers.AnnouncedHashConflict(null, BaseUrl, "linux-x64", Offer(Middle, "deadbeef"))); // no announcement recorded: nothing to bind against
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void VerifyOffer_Layers_Announcement_Then_Signature_Then_Fail_Closed()
    {
        var manifest = Release(Newer, "linux-x64"); // the offer the manifest selects, hash = the artifact's own
        var offer = Offer(Newer, HashFor("idnet-client-linux-x64"));
        var signed = UpdateSigning.Sign(manifest, TestManifests.Seed);

        // Layer 1 — the announcement vouches for the root and agrees: the offer lands, no signature needed (connected happy path).
        Assert.Null(UpdateOffers.VerifyOffer(manifest, offer, BaseUrl, "linux-x64", Announcement(Newer, BaseUrl + "/", ("linux-x64", HashFor("idnet-client-linux-x64"))), null));
        // Layer 1 contradiction beats even a valid signature — the authenticated channel outranks the document:
        Assert.NotNull(UpdateOffers.VerifyOffer(signed, offer, BaseUrl, "linux-x64", Announcement(Middle, BaseUrl + "/", ("linux-x64", HashFor("idnet-client-linux-x64"))), TestManifests.PinnedHex));
        // Layer 2 — the announcement does not vouch for this root: the pinned signature decides.
        Assert.Null(UpdateOffers.VerifyOffer(signed, offer, BaseUrl, "linux-x64", null, TestManifests.PinnedHex)); // signed with the pinned key → offer
        Assert.Contains("carries no update signature", UpdateOffers.VerifyOffer(manifest, offer, BaseUrl, "linux-x64", null, TestManifests.PinnedHex)); // unsigned → named signature failure
        Assert.Contains("does not verify", UpdateOffers.VerifyOffer(UpdateSigning.Sign(manifest, Convert.FromHexString(new string('f', 64))), offer, BaseUrl, "linux-x64", null, TestManifests.PinnedHex)); // foreign key → named
        // Layer 3 — no announcement, no key: fail closed naming the missing release key (a valid signature proves nothing without a trusted key).
        Assert.Contains("no release key is built into this build", UpdateOffers.VerifyOffer(signed, offer, BaseUrl, "linux-x64", null, null));
    }

    // ---- spec #278: the bounded manifest read + the artifact Size riding the offer -------------------------------

    /// <summary>An endless stream of zero bytes: every read answers a full chunk, forever. Only a reader that
    /// enforces a cap can terminate it.</summary>
    private sealed class EndlessStream : Stream
    {
        public long Fed;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var n = Math.Min(buffer.Length, 81_920); // full chunks — the reader's own buffer size
            buffer[..n].Clear();
            Fed += n;
            return n;
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task BoundedRead_Aborts_At_The_Cap_And_Materializes_Nothing_Above_It()
    {
        using var body = new EndlessStream();
        var cap = 1024 * 1024;

        var ex = await Assert.ThrowsAsync<ManifestTooLargeException>(() => BoundedRead.ReadUtf8CappedAsync(body, cap));

        Assert.Equal(cap, ex.CapBytes);
        Assert.Contains("1024 KiB cap", ex.Message); // the error names the cap, as the check reports it
        Assert.True(body.Fed <= cap + 81_920, $"the reader pulled {body.Fed} bytes — the cap must stop it within one chunk of the limit");
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task BoundedRead_Passes_Everything_At_Or_Under_The_Cap()
    {
        var text = new string('x', BoundedRead.ManifestCapBytes - 1);
        using var body = new MemoryStream(Encoding.UTF8.GetBytes(text));
        Assert.Equal(text, await BoundedRead.ReadUtf8CappedAsync(body, BoundedRead.ManifestCapBytes));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void SelectOffer_Carries_The_Manifest_Artifact_Size_Onto_The_Offer()
    {
        var manifest = TestManifests.Build("2099.12.31.235959", ("linux-x64", "idnet-client-linux-x64", "aa"));
        manifest.Versions[0].Artifacts[0] = manifest.Versions[0].Artifacts[0] with { Size = 9_876_543 };

        var offer = UpdateOffers.SelectOffer(manifest.ToJson(), "http://dl.test/downloads/", "linux-x64", "2026.01.01.000000");

        Assert.Equal(9_876_543, offer!.Size); // spec #278: the download cap has the manifest's own number to hold it to
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void SelectOffer_Size_Defaults_To_Zero_When_The_Manifest_Omits_It()
    {
        var manifest = TestManifests.Build("2099.12.31.235959", ("linux-x64", "idnet-client-linux-x64", "aa"));
        manifest.Versions[0].Artifacts[0] = manifest.Versions[0].Artifacts[0] with { Size = 0 }; // a manifest predating the field

        var offer = UpdateOffers.SelectOffer(manifest.ToJson(), "http://dl.test/downloads/", "linux-x64", "2026.01.01.000000");

        Assert.Equal(0, offer!.Size); // 0 = unknown → no artifact cap applies (the hash check still runs)
    }
}
