using System.Net;
using System.Security.Cryptography;
using IdNet.Client;
using IdNet.Client.Updates;
using IdNet.Core.Logging;
using IdNet.Core.Updates;

namespace IdNet.Tests;

/// <summary>Shared manifest builder for the update tests: one release marked latest with the given artifacts, serialized through the
/// shared wire model — exactly what the server publishes at manifest.json. Spec #210 added the verification gate: manifests whose
/// offers must LAND either match a recorded announcement (strict binding) or carry a signature over a pinned key — <see cref="Seed"/>/
/// <see cref="PinnedHex"/> + <see cref="SignedJson"/> are the shared test key pair for the signature layer.</summary>
internal static class TestManifests
{
    /// <summary>Spec #461: every manifest verifies against the release key only, and the release seed never ships — so the
    /// whole suite stands the shared test pair up as the release key once, before any test runs (the same value every
    /// official-feed test assigned by hand before; a foreign-key case signs with another seed instead of moving the seam). Every
    /// app the suite builds now checks the official feed from its first start, so the same initializer keeps the default fetch
    /// off the real feed (a test that wants a feed answers through its fetcher seam or a loopback stand-in).</summary>
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void UseTestReleaseKey()
    {
        UpdateFeeds.ReleasePublicKeyHexOverride = PinnedHex;
        UpdateHttp.FetchGuard = url => url.StartsWith(UpdateFeeds.OfficialRoot, StringComparison.Ordinal)
            ? "the test suite never fetches the real official feed"
            : null;
    }

    public static readonly byte[] Seed = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray(); // fixed 32-byte Ed25519 seed — tests only
    public static string PinnedHex => UpdateSigning.PublicHex(Seed);                             // the public half every signed test manifest signs with

    public static DownloadsManifest Build(string version, params (string Platform, string File, string Sha)[] artifacts) => new DownloadsManifest
    {
        Latest = version,
        Versions =
        [
            new DownloadVersionEntry
            {
                Version = version,
                Artifacts = artifacts.Select(a => new DownloadArtifact { Platform = a.Platform, File = a.File, Sha256 = a.Sha, Size = 7 }).ToList(),
            },
        ],
    };

    public static string Json(string version, params (string Platform, string File, string Sha)[] artifacts) => Build(version, artifacts).ToJson();

    /// <summary>The same manifest signed (via <see cref="UpdateSigning.Sign"/>) with <see cref="Seed"/> — passes the signature layer of
    /// <see cref="UpdateOffers.VerifyOffer"/> against the suite's stand-in release key <see cref="PinnedHex"/>.</summary>
    public static string SignedJson(string version, params (string Platform, string File, string Sha)[] artifacts) => UpdateSigning.Sign(Build(version, artifacts), Seed).ToJson();
    public static string SignedJson(DownloadsManifest manifest) => UpdateSigning.Sign(manifest, Seed).ToJson();
}

/// <summary>A loopback TCP endpoint that hangs up on every connection mid-handshake — an https source whose TLS layer
/// fails, reproducible with no certificate fixtures and identically on every OS. Shared by the two TLS test classes.</summary>
internal sealed class NoTlsEndpoint : IDisposable
{
    private readonly System.Net.Sockets.TcpListener _listener;

    public string SourceUrl { get; } // https://127.0.0.1:<port>/downloads/ — a source that can never complete a TLS handshake

    public NoTlsEndpoint()
    {
        _listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        SourceUrl = $"https://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/downloads/";
        _ = Task.Run(async () =>
        {
            while (true)
            {
                System.Net.Sockets.TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(); }
                catch { return; } // disposed mid-wait
                client.Close();   // drop it before any TLS record flows — the client's handshake dies here
            }
        });
    }

    public void Dispose()
    {
        try { _listener.Stop(); } catch { /* already stopped */ }
        try { _listener.Dispose(); } catch { /* already disposed */ }
    }
}

/// <summary>The update check in UpdateService (plan #28; the official feed only since spec #461): offers land only from the
/// feed's manifest.json, verified against the release key (the suite's stand-in pair) — offer selection via the internal
/// SourceProvider (a loopback stand-in for the official root) + ManifestFetcher + RidProvider seams, the silence matrix
/// (unreachable / malformed / no-RID-artifact / equal / older → silently UpToDate, never Error) with its recorded check outcome
/// (spec #301), one StateChanged per check, and end-to-end flow through the download/auto-apply pipelines against a local
/// cleartext HttpListener.</summary>
public class UpdateServiceOffMeshTests
{
    private const string Current = "2026.01.01.000000"; // pinned current stamp: the newer/equal/older matrix is deterministic no matter how this build was stamped
    private const string Newer = "2099.12.31.235959";   // strictly newer than any real stamp (and than a dev build's "dev")
    private const string Older = "2025.12.31.235959";

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string ManifestJson(string version, params (string Platform, string File, string Sha)[] artifacts) => TestManifests.Json(version, artifacts);

    // ---- landing an offer from the update source's manifest ------------------------------------------------------

    [Fact]
    public async Task Newer_Manifest_Release_Lands_Update_Available_With_The_Manifest_Hash_And_Url()
    {
        const string source = "https://dl.example.test/downloads/"; // the update source (normalized: ends with /)
        const string linuxSha = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
        var fetched = new List<string>();
        var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", SourceProvider = () => source }; // #210: no announcement on this source — the pinned key vouches
        svc.ManifestFetcher = url =>
        {
            fetched.Add(url);
            return Task.FromResult<string?>(TestManifests.SignedJson(Newer, ("win-x64", "idnet-client-win.exe", "ff"), ("linux-x64", "idnet-client-linux-x64", linuxSha)));
        };

        await svc.CheckAsync();

        Assert.Equal(["https://dl.example.test/downloads/manifest.json"], fetched); // exactly one fetch, at <source>manifest.json
        Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State);
        var u = svc.Update!;
        Assert.Equal(Newer, u.Version);
        Assert.Equal(linuxSha, u.Sha256); // THIS machine's RID entry — not another platform's hash
        Assert.Equal($"https://dl.example.test/downloads/{Newer}/idnet-client-linux-x64", u.Url);
        Assert.Null(svc.Error);
        Assert.Equal(Newer, svc.LatestVersion); // the UI's "latest" is what the update source publishes
        Assert.Equal(UpdateService.OutcomeOk, svc.LastCheck?.Outcome); // spec #301: the landing is the check's recorded outcome…
        Assert.Equal(Newer, svc.LastCheck?.Detail);                    // …naming the version it offered
    }

    [Fact]
    public async Task A_Throwing_Fetch_Records_The_Root_Cause_Not_The_Wrapper()
    {
        // #203 + #301: the fetch can fail before any answer exists (TLS/DNS/timeout). The recorded outcome must carry the
        // INNERMOST reason — .NET's "The SSL connection could not be established, see inner exception." is a dead end.
        var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", SourceProvider = () => "https://dl.example.test/downloads/" };
        svc.ManifestFetcher = _ => throw new HttpRequestException(
            "The SSL connection could not be established, see inner exception.", new Exception("The remote certificate was rejected"));
        int fired = 0;
        svc.StateChanged += () => fired++;

        await svc.CheckAsync();

        Assert.Equal(UpdateService.Status.UpToDate, svc.State);           // the silence contract survives: a failed fetch is never Error…
        Assert.Null(svc.Update);
        Assert.Null(svc.Error);
        Assert.Equal(UpdateService.OutcomeUnreachable, svc.LastCheck?.Outcome); // …it becomes an observable outcome instead
        Assert.Equal("The remote certificate was rejected", svc.LastCheck?.Detail); // the root cause, not the wrapper
        Assert.DoesNotContain("see inner exception", svc.LastCheck?.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, fired); // one frame per check (spec #301) — the recorded outcome is the only change
    }

    [Fact]
    public async Task A_Connect_Phase_Timeout_Records_The_Timeout_Not_The_Bare_Cancel()
    {
        // #376: when the TCP connect never completes, HttpClient.Timeout cancels the request and its chain bottoms out at a bare
        // "A task was canceled." — the #203 innermost-message rule would surface exactly that dead end. The timeout is named instead.
        var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", SourceProvider = () => "https://dl.example.test/downloads/" };
        svc.ManifestFetcher = _ => throw new TaskCanceledException(
            "The request was canceled due to the configured HttpClient.Timeout of 15 seconds elapsing.",
            new TimeoutException("A task was canceled."));

        await svc.CheckAsync();

        Assert.Equal(UpdateService.Status.UpToDate, svc.State);                        // the silence contract survives: never Error…
        Assert.Equal(UpdateService.OutcomeUnreachable, svc.LastCheck?.Outcome);        // …an observable unreachable outcome…
        Assert.Contains("timed out", svc.LastCheck?.Detail, StringComparison.Ordinal); // …whose detail names the timeout…
        Assert.DoesNotContain("A task was canceled.", svc.LastCheck?.Detail, StringComparison.Ordinal); // …not the bare cancel it used to show
    }

    [Fact]
    public async Task A_Response_Phase_Timeout_Records_The_Timeout_Not_The_Socket_Cancel()
    {
        // #376's neighbour: a connection that establishes but never answers times out at the response phase. Its chain bottoms out
        // at an unactionable "… Operation canceled." transport error (a SocketException in the wild) — the same timeout naming covers it.
        var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", SourceProvider = () => "https://dl.example.test/downloads/" };
        svc.ManifestFetcher = _ => throw new TaskCanceledException(
            "The request was canceled due to the configured HttpClient.Timeout of 15 seconds elapsing.",
            new IOException("Unable to read data from the transport connection: Operation canceled."));

        await svc.CheckAsync();

        Assert.Equal(UpdateService.Status.UpToDate, svc.State);
        Assert.Equal(UpdateService.OutcomeUnreachable, svc.LastCheck?.Outcome);
        Assert.Contains("timed out", svc.LastCheck?.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("Operation canceled", svc.LastCheck?.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Machine_With_No_Published_Platform_Records_No_Artifact_Naming_The_Platform_Limit()
    {
        // An Intel Mac / ARM Windows machine: no RID at all, whatever the source publishes. The panel must be able to say
        // "your platform has no build" instead of "up to date" (spec #301, the macOS report's neighbour case).
        var svc = new UpdateService(Current) { RidProvider = () => null, SourceProvider = () => "https://dl.example.test/downloads/" };
        svc.ManifestFetcher = _ => Task.FromResult<string?>(ManifestJson(Newer, ("linux-x64", "idnet-client-linux-x64", "aa")));

        await svc.CheckAsync();

        Assert.Equal(UpdateService.Status.UpToDate, svc.State);
        Assert.Null(svc.Error);
        Assert.Equal(UpdateService.OutcomeNoArtifact, svc.LastCheck?.Outcome);
        // The detail names THIS host's actual OS + architecture (spec #301 F3) — never a hard-coded macOS/Windows rule.
        var os = OperatingSystem.IsMacOS() ? "macOS" : OperatingSystem.IsWindows() ? "Windows" : "Linux";
        var arch = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
        Assert.Equal($"no client build is published for this machine's platform ({os} {arch})", svc.LastCheck?.Detail);
    }

    [Fact]
    public async Task Silence_Matrix_Every_Case_Stays_Up_To_Date_Without_Error_And_Records_Its_Outcome()
    {
        // Spec #301: these are the outcomes the panel renders — each stays silent in STATE and readable in LastCheck.
        (string Name, string Outcome, string? DetailNeedle)[] cases =
        [
            ("unreachable", UpdateService.OutcomeUnreachable, "/manifest.json"),   // the fetch answered null (non-success status): the detail names the URL
            ("garbage-json", UpdateService.OutcomeUnreachable, "malformed"),        // it served a document that is no manifest: the parse failure is named
            ("no-artifact-for-rid", UpdateService.OutcomeNoArtifact, "linux-x64"),  // a newer release, but nothing for this machine's RID
            ("equal-stamp", UpdateService.OutcomeNotNewer, Current),                // the platform IS published, just not newer — the newest applicable stamp
            ("older-stamp", UpdateService.OutcomeNotNewer, Older),
        ];
        foreach (var expected in cases)
        {
            var name = expected.Name;
            var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", SourceProvider = () => $"https://{name}.example.test/downloads/" };
            int fired = 0; // subscribe BEFORE acting
            svc.StateChanged += () => fired++;
            svc.ManifestFetcher = _ => name switch
            {
                "unreachable" => Task.FromResult<string?>(null),
                "garbage-json" => Task.FromResult<string?>("this is { not: json"),
                "no-artifact-for-rid" => Task.FromResult<string?>(ManifestJson(Newer, ("win-x64", "idnet-client-win.exe", "aa"))), // newer release, nothing for linux-x64
                "equal-stamp" => Task.FromResult<string?>(ManifestJson(Current, ("linux-x64", "idnet-client-linux-x64", "bb"))),
                _ => Task.FromResult<string?>(ManifestJson(Older, ("linux-x64", "idnet-client-linux-x64", "cc"))),
            };

            await svc.CheckAsync();

            Assert.Equal(UpdateService.Status.UpToDate, svc.State); // every case: silently up-to-date…
            Assert.Null(svc.Update);                                 // …no offer to retry or press a button for…
            Assert.Null(svc.Error);                                  // …and never the Error state…
            Assert.Equal(1, fired);                                  // …exactly one frame: the recorded outcome is the change (spec #301)
            Assert.Equal(expected.Outcome, svc.LastCheck?.Outcome);  // the outcome the panel renders…
            Assert.Contains(expected.DetailNeedle!, svc.LastCheck?.Detail, StringComparison.Ordinal); // …with the reason the user needs
        }

        // Debug-level logging at most: no ERROR-level line anywhere names one of these check hosts (SetErrorLocked's lines would).
        Assert.DoesNotContain(AppLog.Entries(), e => e.Level == LogLevel.Error && cases.Any(c => e.Message.Contains(c.Name)));
    }

    [Fact]
    public async Task Repeated_Identical_Checks_Keep_The_Offer_And_Raise_One_Frame_Each()
    {
        var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", SourceProvider = () => "https://dl.example.test/downloads/" };
        var json = TestManifests.SignedJson(Newer, ("linux-x64", "idnet-client-linux-x64", "aa"));
        svc.ManifestFetcher = _ => Task.FromResult<string?>(json);
        int fired = 0;
        svc.StateChanged += () => fired++;

        await svc.CheckAsync();                          // first check: offer lands — one real transition…
        Assert.Equal(1, fired);

        await svc.CheckAsync();                          // repeated identical checks re-land on the same offer (Available is a record)…
        await svc.CheckAsync();
        Assert.Equal(3, fired);                          // …so the recorded check stamp is the only change: one frame per check (spec #301's accepted risk)

        Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State); // …with the offer standing all along
        Assert.NotNull(svc.Update);
        Assert.Equal(UpdateService.OutcomeOk, svc.LastCheck?.Outcome);
    }

    [Fact]
    public async Task A_Source_Change_While_The_Fetch_Runs_Drops_The_Old_Sources_Offer()
    {
        // The (test-seam) source moves to B while A's manifest is still in flight: A's answer must not land an offer that B never published —
        // the guard that keeps a DesktopApp fixture's real start-of-life check of the official root from landing after the test's seeded one.
        var source = "https://a.example.test/downloads/";
        var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", SourceProvider = () => source };
        svc.ManifestFetcher = _ =>
        {
            source = "https://b.example.test/downloads/"; // the source moves mid-fetch
            return Task.FromResult<string?>(ManifestJson(Newer, ("linux-x64", "idnet-client-linux-x64", "aa")));
        };

        await svc.CheckAsync();

        Assert.Equal(UpdateService.Status.UpToDate, svc.State);
        Assert.Null(svc.Update);
        Assert.Null(svc.LastCheck); // spec #301: nothing is recorded either â€” the outcome belonged to a source that is no longer selected

        // Spec #301 F4: the same supersession on the THROW path â€” a failed fetch of a source that is no longer selected records
        // no outcome at all (the comment above the malformed/landing paths promises this for every failure arm).
        var throwingSource = "https://a.example.test/downloads/";
        var throwing = new UpdateService(Current) { RidProvider = () => "linux-x64", SourceProvider = () => throwingSource };
        throwing.ManifestFetcher = _ =>
        {
            throwingSource = "https://b.example.test/downloads/"; // the source moves mid-fetchâ€¦
            throw new HttpRequestException("connection refused");  // â€¦and the old fetch then fails
        };

        await throwing.CheckAsync();

        Assert.Equal(UpdateService.Status.UpToDate, throwing.State);
        Assert.Null(throwing.LastCheck); // the throw recorded nothing for the replaced source
    }

    // ---- end-to-end through the download + auto-apply pipelines, over a cleartext http source ------------------------

    private static byte[] Payload() // 300 KB of deterministic pseudo-random bytes — larger than the read buffer, so several chunks flow through
    {
        var p = new byte[300_000];
        new Random(42).NextBytes(p);
        return p;
    }

    /// <summary>Loopback HttpListener serving the /downloads layout (manifest.json + version dirs) — stands in for an http update source.</summary>
    private sealed class DownloadServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Func<string, (int Status, byte[]? Body)> _handler;

        public string BaseUrl { get; } // http://127.0.0.1:<port>/downloads/ — what a source entry looks like

        public DownloadServer(Func<string, (int Status, byte[]? Body)> handler)
        {
            _handler = handler;
            var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); // ephemeral port reservation
            l.Start();
            var port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            BaseUrl = $"http://127.0.0.1:{port}/downloads/";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext ctx;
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
                        ctx.Response.StatusCode = status; // unknown path: a bare error response, like the real endpoint's 404s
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

    /// <summary>Serves manifest.json (Newer, linux-x64 with <paramref name="manifestSha"/>) and the artifact bytes at their versioned path.</summary>
    private static DownloadServer SourceServing(byte[] payload, string manifestSha)
    {
        var manifest = System.Text.Encoding.UTF8.GetBytes(TestManifests.SignedJson(Newer, ("linux-x64", "idnet-client-linux-x64", manifestSha))); // #210: the gate verifies this signature against the pinned test key
        return new DownloadServer(p => p switch
        {
            "/downloads/manifest.json" => (200, manifest),
            _ when p == $"/downloads/{Newer}/idnet-client-linux-x64" => (200, payload),
            _ => (404, null),
        });
    }

    [Fact]
    public async Task Http_Source_Offer_Downloads_And_Stages_Verified_Bytes()
    {
        var payload = Payload();
        using var server = SourceServing(payload, Sha(payload));

        var tempDir = Directory.CreateTempSubdirectory("idnet-source-test").FullName;
        try
        {
            // No ManifestFetcher seam: the production fetch reads the manifest over cleartext http (plan #38 accepts http sources).
            var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", TempDirectory = tempDir, SourceProvider = () => server.BaseUrl };

            await svc.CheckAsync();
            Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State);
            Assert.Equal($"{server.BaseUrl}{Newer}/idnet-client-linux-x64", svc.Update!.Url);

            var staged = await svc.DownloadAsync(); // …and flows through the manual download pipeline:
            try
            {
                Assert.True(staged is not null, $"download failed — state={svc.State}, error={svc.Error}");
                Assert.Equal(payload, File.ReadAllBytes(staged!)); // bytes verified against the manifest's own sha256…
                Assert.Equal(staged!, svc.StagedFile);             // …recorded for the install step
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
    public async Task Source_Offer_Hash_Mismatch_Errors_And_Deletes_The_Staged_File()
    {
        var payload = Payload(); // served bytes…
        const string bogus = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff"; // …but the manifest promises a different hash — a swapped artifact on the source
        using var server = SourceServing(payload, bogus);

        var tempDir = Directory.CreateTempSubdirectory("idnet-source-test").FullName;
        try
        {
            var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", TempDirectory = tempDir, SourceProvider = () => server.BaseUrl };

            await svc.CheckAsync();
            Assert.Null(await svc.DownloadAsync());                    // the download completes… and is rejected by the offer-hash check
            Assert.Equal(UpdateService.Status.Error, svc.State);       // the DOWNLOAD pipeline may Error — only CHECK failures are silent
            Assert.Contains("mismatch", svc.Error!);
            Assert.Empty(Directory.GetFiles(tempDir));                 // an unverified artifact must not survive on disk
            Assert.NotNull(svc.Update);                                // the offer survives for a retry
        }
        finally { Directory.Delete(tempDir, true); }
    }

    [Fact]
    public async Task Tls_Failure_Names_The_Real_Reason_And_Url_Not_The_Generic_Wrapper()
    {
        // The 2026-11 macOS report: "download failed: The SSL connection could not be established, see inner exception. — try again…" —
        // .NET buries the actual cause (the rejected certificate, the TLS alert) in an inner exception, and the card showed only that
        // dead-end wrapper. A failed handshake must surface the reason it failed, and the URL it failed on.
        var payload = Payload();
        using var endpoint = new NoTlsEndpoint();

        var tempDir = Directory.CreateTempSubdirectory("idnet-source-test").FullName;
        try
        {
            // The manifest lands through the seam: the subject here is the download's TLS handshake, nothing before it.
            var svc = new UpdateService(Current)
            {
                RidProvider = () => "linux-x64",
                TempDirectory = tempDir,
                SourceProvider = () => endpoint.SourceUrl,
                ManifestFetcher = _ => Task.FromResult<string?>(TestManifests.SignedJson(Newer, ("linux-x64", "idnet-client-linux-x64", Sha(payload)))),
            };

            await svc.CheckAsync();
            Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State); // an offer stands — only the handshake can fail now

            Assert.Null(await svc.DownloadAsync());
            Assert.Equal(UpdateService.Status.Error, svc.State);
            Assert.True(svc.Error is not null && !svc.Error.Contains("see inner exception", StringComparison.OrdinalIgnoreCase),
                $"the wrapper hid the reason again: {svc.Error}");
            Assert.True(svc.Error!.Contains(endpoint.SourceUrl, StringComparison.Ordinal), // …and the message names where it failed
                $"the failing url is missing from: {svc.Error}");
            Assert.Empty(Directory.GetFiles(tempDir)); // the aborted attempt left no partial artifact behind
            Assert.NotNull(svc.Update); // the offer survives for a retry, as for every other download failure
        }
        finally { Directory.Delete(tempDir, true); }
    }

    [Fact]
    public async Task Per_Platform_Source_Offer_Resolves_Per_Client_And_Downloads_The_Owned_Bytes()
    {
        // The plan #132 retention shape over the real /downloads layout: latest v2 (Newer) carries linux-x64 only, v1 (Middle) retains the android APK.
        const string middle = "2098.12.31.235959"; // v1 — newer than Current, older than Newer
        var linux = Payload();
        var apk = new byte[1024];
        new Random(7).NextBytes(apk);
        var manifestBytes = System.Text.Encoding.UTF8.GetBytes(TestManifests.SignedJson(new DownloadsManifest
        {
            Latest = Newer,
            Versions =
            [
                new DownloadVersionEntry { Version = Newer, Artifacts = [new DownloadArtifact { Platform = "linux-x64", File = "idnet-client-linux-x64", Sha256 = Sha(linux), Size = linux.LongLength }] },
                new DownloadVersionEntry { Version = middle, Artifacts = [new DownloadArtifact { Platform = "android", File = "idnet-client-android.apk", Sha256 = Sha(apk), Size = apk.LongLength }] },
            ],
        }));
        using var server = new DownloadServer(p => p switch
        {
            "/downloads/manifest.json" => (200, manifestBytes),
            _ when p == $"/downloads/{Newer}/idnet-client-linux-x64" => (200, linux),
            _ when p == $"/downloads/{middle}/idnet-client-android.apk" => (200, apk),
            _ => (404, null),
        });

        // Desktop (this RID): offered v2 — the newest release, as always.
        var desktop = new UpdateService(Current) { RidProvider = () => "linux-x64", SourceProvider = () => server.BaseUrl };
        await desktop.CheckAsync();
        Assert.Equal(UpdateService.Status.UpdateAvailable, desktop.State);
        Assert.Equal(Newer, desktop.Update!.Version);

        // Android client (same shared selection + download pipeline the Droid app drives): offered the RETAINED v1 APK,
        // not "silently up-to-date" behind a v2 that skipped its platform (plan #132).
        var tempDir = Directory.CreateTempSubdirectory("idnet-source-test").FullName;
        try
        {
            var android = new UpdateService(Current) { RidProvider = () => "android", TempDirectory = tempDir, SourceProvider = () => server.BaseUrl };
            await android.CheckAsync();
            Assert.Equal(UpdateService.Status.UpdateAvailable, android.State);
            Assert.Equal(middle, android.Update!.Version); // the retained v1 entry is the android client's release
            Assert.Equal($"{server.BaseUrl}{middle}/idnet-client-android.apk", android.Update.Url); // URL follows the OFFERED version's dir

            var staged = await android.DownloadAsync();
            try
            {
                Assert.True(staged is not null, $"download failed — state={android.State}, error={android.Error}");
                Assert.Equal(apk, File.ReadAllBytes(staged!)); // bytes verified against the v1 entry's own sha256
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
    public async Task Auto_Update_On_Lands_From_A_Check_Unattended_To_The_Install_Seam()
    {
        var payload = Payload();
        using var server = SourceServing(payload, Sha(payload));

        var tempDir = Directory.CreateTempSubdirectory("idnet-source-test").FullName;
        try
        {
            var installs = new List<string>(); // recorder Installer — CI never replaces a binary or restarts anything
            var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", TempDirectory = tempDir, SourceProvider = () => server.BaseUrl };
            svc.AutoUpdateEnabled = () => true;
            svc.Installer = staged => { installs.Add(staged); return Task.FromResult<string?>(null); };

            await svc.CheckAsync(); // the landing itself kicks the unattended pipeline — no button…

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await ControlClient.WaitUntilAsync(() => installs.Count > 0 || svc.State == UpdateService.Status.Error, cts.Token); // …the run drives itself to the install seam

            Assert.Null(svc.Error);                                     // no failure on this path
            var installed = Assert.Single(installs);                    // exactly one unattended download→verify→install from a manifest offer…
            Assert.Equal(payload, File.ReadAllBytes(installed));        // …with bytes verified against the manifest's hash…
            Assert.Equal(installed, svc.StagedFile);                    // …and the staged-artifact bookkeeping
            Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State); // a successful run leaves the offer standing (the new binary takes over)
        }
        finally { Directory.Delete(tempDir, true); }
    }

    [Fact]
    public async Task Auto_Update_Failure_Line_Names_The_Root_Reason_Not_The_Wrapper()
    {
        // #203: the unattended pipeline's "auto-update failed: …" line follows the same root-cause rule as the manual download failure.
        var payload = Payload();
        using var server = SourceServing(payload, Sha(payload));

        var tempDir = Directory.CreateTempSubdirectory("idnet-source-test").FullName;
        try
        {
            var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", TempDirectory = tempDir, SourceProvider = () => server.BaseUrl };
            svc.AutoUpdateEnabled = () => true;
            svc.Installer = _ => throw new InvalidOperationException("install step outer wrapper", new Exception("the real install cause")); // an exploding install step stands in for any late unattended failure

            await svc.CheckAsync(); // the landing kicks the unattended run…
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await ControlClient.WaitUntilAsync(() => svc.State == UpdateService.Status.Error, cts.Token); // …and the run settles into Error state

            Assert.Contains("auto-update failed: the real install cause", svc.Error); // the innermost message carries the line…
            Assert.DoesNotContain("install step outer wrapper", svc.Error);          // …and the outer wrapper stays buried
        }
        finally { Directory.Delete(tempDir, true); }
    }

    // ---- spec #210 / #461: the release key is the only vouch — every signature failure fails closed ----------------------

    [Fact]
    public async Task The_Release_Key_Rejects_Unsigned_Foreign_And_Corrupt_Manifests_Naming_The_Signature_Failure()
    {
        const string sha = "aa";
        var signed = TestManifests.SignedJson(Newer, ("linux-x64", "idnet-client-linux-x64", sha));
        var i = signed.IndexOf("\"signature\":\"", StringComparison.Ordinal) + "\"signature\":\"".Length;
        var corruptSig = signed[..i] + (signed[i] == 'a' ? 'b' : 'a') + signed[(i + 1)..]; // flip one hex digit of the signature
        var foreign = UpdateSigning.Sign(TestManifests.Build(Newer, ("linux-x64", "idnet-client-linux-x64", sha)), Convert.FromHexString(new string('f', 64))).ToJson(); // signed, but by another key
        var tampered = signed.Replace($"\"sha256\":\"{sha}\"", "\"sha256\":\"bb\"");        // MITM edited the artifact hash under a still-valid-looking signature

        foreach (var (json, needle) in new (string Json, string Needle)[]
                 {
                     (ManifestJson(Newer, ("linux-x64", "idnet-client-linux-x64", sha)), "carries no update signature"),
                     (corruptSig, "does not verify"),
                     (foreign, "does not verify"),
                     (tampered, "does not verify"),
                 })
        {
            var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", SourceProvider = () => "https://dl.example.test/downloads/" };
            svc.ManifestFetcher = _ => Task.FromResult<string?>(json);

            await svc.CheckAsync();

            Assert.Equal(UpdateService.Status.Error, svc.State); // every signature failure lands Error…
            Assert.Null(svc.Update);                             // …and never an offer
            Assert.Contains(needle, svc.Error, StringComparison.Ordinal); // …naming the signature failure specifically
        }
    }

    [Fact]
    public async Task An_Invalid_Pinned_Key_Rejects_The_Offer_Instead_Of_Throwing()
    {
        // #429: the key is valid hex and 32 bytes but NOT a valid Ed25519 point — BouncyCastle throws
        // ArgumentException("invalid public key") when it builds the parameters. That construction used to sit
        // outside UpdateSigning.TryVerify's try, so the throw escaped the check: the trigger loop swallowed it
        // at Debug level and recorded nothing, and the card kept its stale state. The gate must answer the
        // ordinary fail-closed rejection instead — Error naming "does not verify", the recorded rejected outcome.
        var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", SourceProvider = () => "https://dl.example.test/downloads/" };
        svc.ReleaseKeyProvider = () => new string('f', 64); // the invalid pin — ff…ff decodes, but is not an Ed25519 point
        svc.ManifestFetcher = _ => Task.FromResult<string?>(TestManifests.SignedJson(Newer, ("linux-x64", "idnet-client-linux-x64", "aa"))); // a correctly signed manifest — the KEY is what is invalid

        await svc.CheckAsync(); // must not throw

        Assert.Equal(UpdateService.Status.Error, svc.State);
        Assert.Null(svc.Update);
        Assert.Contains("does not verify", svc.Error, StringComparison.Ordinal);
        Assert.Equal(UpdateService.OutcomeRejected, svc.LastCheck?.Outcome);
    }
}

/// <summary>A TLS-failing source seen by the CHECK (the production fetch, no seam): the silence rule survives — the check
/// never Errors on an unreachable/broken source, an offer stays exactly as it was — but the debug line AND the recorded
/// outcome (spec #301) name the real reason, so an operator with debug logging sees the rejected certificate / TLS alert
/// instead of .NET's "see inner exception" wrapper (issue #203, reported on macOS). [Collection("engine-shared")]: this class
/// asserts the PRESENCE of a debug-level line, so it serializes against classes that flip the process-wide AppLog.MinimumLevel
/// (the AppLogFileLoggingTests hygiene).</summary>
[Collection("engine-shared")] // shares process-wide client statics (AppLog surface / ConfigPaths override / Console capture / ClientHost hook-store / ACL seams) — serialized with the other shared-statics classes (spec #617 split; xUnit allows one collection per class and these states are transitively connected)
public class UpdateServiceTlsSilenceTests
{
    [Fact]
    public async Task Check_Over_Tls_Broken_Source_Stays_Silent_But_Logs_The_Real_Reason()
    {
        using var endpoint = new NoTlsEndpoint();
        var authority = new Uri(endpoint.SourceUrl).Authority; // this test's ephemeral port — the needle through the shared ring
        var states = 0;

        var svc = new UpdateService("2026.01.01.000000") { RidProvider = () => "linux-x64", SourceProvider = () => endpoint.SourceUrl }; // no seam: the failing TLS is the point
        svc.StateChanged += () => Interlocked.Increment(ref states);

        await svc.CheckAsync();

        Assert.Equal(UpdateService.Status.UpToDate, svc.State); // silence rule: a broken source is never Error…
        Assert.Null(svc.Update);
        Assert.Null(svc.Error);
        Assert.Equal(1, states);                                // …one frame carries the recorded outcome (spec #301)…
        Assert.Equal(UpdateService.OutcomeUnreachable, svc.LastCheck?.Outcome);
        Assert.True(svc.LastCheck?.Detail is { } cause && !cause.Contains("see inner exception", StringComparison.OrdinalIgnoreCase),
            $"the recorded detail hid the reason: {svc.LastCheck?.Detail}"); // …whose detail is the root cause the production fetch reported

        var lines = AppLog.Entries().Where(e => e.Level == LogLevel.Debug && e.Message.Contains(authority, StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(lines);                                                                                     // the fetch failure was logged…
        Assert.Contains(lines, l => l.Message.Contains("manifest.json", StringComparison.Ordinal));                  // …against the manifest url…
        Assert.All(lines, l => Assert.DoesNotContain("see inner exception", l.Message));                             // …naming the root reason, never the wrapper
    }
}
