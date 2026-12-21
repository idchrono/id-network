using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using IdNet.Client.App;
using IdNet.Client.Updates;
using IdNet.Core;
using IdNet.Core.Updates;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #378 on desktop: the built-in official feed as an update source end to end. The release-signing seed
/// is never committed, so every test swaps <see cref="UpdateFeeds.ReleasePublicKeyHexOverride"/> for the shared test
/// key pair — the same value the whole suite stands up — and signs the official-feed manifests with its seed; the
/// verification path exercised here (PinFor → VerifyOffer layer 2) is byte-for-byte the one the built-in key runs.
/// Covers: the fresh-install offer landing + unattended install through the carried URL (AC2), the broken/foreign/
/// unsigned-signature reject (AC4), the pre-change settings migration into the feed (AC5, the app half) and the
/// linux-arm64 no-artifact outcome (AC9).</summary>
public class OfficialFeedUpdateTests
{
    private const string Current = "2026.01.01.000000"; // pinned current stamp: the newer/equal/older matrix is deterministic no matter how this build was stamped
    private const string Newer = "2099.12.31.235959";   // strictly newer than any real stamp (and than a dev build's "dev")

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>An official-feed manifest in the shape the CI tool signs it: one release entry whose artifacts carry
    /// absolute <c>{repoBase}/releases/download/&lt;version&gt;/&lt;file&gt;</c> URLs, signed with the shared test seed.</summary>
    private static string OfficialManifestJson(string version, string repoBase, params (string Platform, string File, string Sha, long Size)[] artifacts) =>
        UpdateSigning.Sign(new DownloadsManifest
        {
            Latest = version,
            Versions =
            [
                new DownloadVersionEntry
                {
                    Version = version,
                    Artifacts = artifacts.Select(a => new DownloadArtifact
                    {
                        Platform = a.Platform,
                        File = a.File,
                        Sha256 = a.Sha,
                        Size = a.Size,
                        Url = $"{repoBase}/releases/download/{version}/{a.File}",
                    }).ToList(),
                },
            ],
        }, TestManifests.Seed).ToJson();

    /// <summary>A loopback HttpListener standing in for GitHub's release CDN: serves bytes at the exact
    /// <c>/releases/download/&lt;tag&gt;/&lt;file&gt;</c> path the manifest carries and RECORDS every request — a
    /// rejected feed must fetch nothing at all.</summary>
    private sealed class ReleaseStub : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Dictionary<string, byte[]> _files;
        public readonly ConcurrentQueue<string> Served = new();
        public string RepoBase { get; }

        public ReleaseStub(Dictionary<string, byte[]> files)
        {
            _files = files;
            var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); // ephemeral port reservation
            l.Start();
            var port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            RepoBase = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync(); }
                    catch { break; } // Stop() mid-wait
                    Served.Enqueue(ctx.Request.Url!.AbsolutePath);
                    if (_files.TryGetValue(ctx.Request.Url!.AbsolutePath, out var body))
                    {
                        await ctx.Response.OutputStream.WriteAsync(body);
                    }
                    else
                    {
                        ctx.Response.StatusCode = 404; // unknown path: a bare error response, like the real endpoint's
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

    // ---- AC2: the fresh-install offer lands through the built-in key and installs unattended --------------------------

    [Fact]
    public async Task The_Official_Feed_Offer_Lands_Verifies_Against_The_Feed_Key_And_Installs_Unattended()
    {
        UpdateFeeds.ReleasePublicKeyHexOverride = TestManifests.PinnedHex; // the release seed never ships — the shared test pair stands in for it
        var payload = new byte[300_000]; // larger than one read buffer — the streamed hash crosses chunk boundaries
        new Random(42).NextBytes(payload);

        // The full official-feed artifact set (linux-arm64 out by decision), the linux-x64 bytes served at the carried URL.
        using var stub = new ReleaseStub(new Dictionary<string, byte[]>
        {
            [$"/releases/download/{Newer}/idnet-client-linux-x64"] = payload,
        });
        var manifestJson = OfficialManifestJson(Newer, stub.RepoBase,
            ("linux-x64", "idnet-client-linux-x64", Sha(payload), payload.LongLength),
            ("osx-arm64", "idnet-client-mac", new string('b', 64), 2),
            ("win-x64", "idnet-client-win.exe", new string('c', 64), 3),
            ("android", "idnet-client-android.apk", new string('d', 64), 4));

        var tempDir = Directory.CreateTempSubdirectory("idnet-official-feed-").FullName;
        try
        {
            var installs = new List<string>(); // recorder Installer — CI never replaces a binary or restarts anything
            // NO PinnedKeyProvider and NO announcement: the fresh-install path — the feed key is the only vouch left.
            var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", TempDirectory = tempDir, SourceProvider = () => UpdateFeeds.OfficialRoot };
            svc.ManifestFetcher = _ => Task.FromResult<string?>(manifestJson); // the feed's manifest over the seam; the artifact download rides the real pipeline at the carried URL
            svc.AutoUpdateEnabled = () => false; // keep the fire-and-forget landing out of the check-only assertions below…
            svc.Installer = staged => { installs.Add(staged); return Task.FromResult<string?>(null); };

            await svc.CheckAsync();

            Assert.Equal(UpdateService.Status.UpdateAvailable, svc.State); // the strictly-newer official offer landed through the feed-key layer
            Assert.Equal($"{stub.RepoBase}/releases/download/{Newer}/idnet-client-linux-x64", svc.Update!.Url); // the manifest's absolute URL — not a join of the root
            Assert.Equal(Sha(payload), svc.Update.Sha256);
            Assert.Equal(UpdateService.OutcomeOk, svc.LastCheck?.Outcome);
            Assert.Empty(stub.Served.ToArray()); // the CHECK fetched the manifest through the seam only — nothing downloaded yet

            svc.AutoUpdateEnabled = () => true; // …then turn auto-update ON over the standing offer and drive the unattended pipeline
            svc.TryStartAutoApply();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await ControlClient.WaitUntilAsync(() => installs.Count > 0 || svc.State == UpdateService.Status.Error, cts.Token); // the landing kicks the unattended pipeline — no button…

            Assert.Null(svc.Error);                                  // no failure on this path
            var installed = Assert.Single(installs);                 // …which downloads the artifact from the carried releases/download URL…
            Assert.Equal(payload, File.ReadAllBytes(installed));     // …verifies its sha256 against the manifest's own hash…
            Assert.Equal(installed, svc.StagedFile);                 // …and stages it for the install step
            Assert.Equal([$"/releases/download/{Newer}/idnet-client-linux-x64"], stub.Served.ToArray()); // exactly one artifact fetch, at the URL the manifest carried
        }
        finally { Directory.Delete(tempDir, true); }
    }

    // ---- AC4: a broken, foreign or absent signature rejects the official feed, naming the cause -----------------------

    [Theory]
    [InlineData("unsigned", "carries no update signature")]
    [InlineData("broken", "does not verify")]
    [InlineData("foreign", "does not verify")]
    public async Task The_Official_Feed_Rejects_A_Broken_Or_Foreign_Signature_Naming_The_Cause_And_Downloads_Nothing(string kind, string needle)
    {
        UpdateFeeds.ReleasePublicKeyHexOverride = TestManifests.PinnedHex;
        var payload = new byte[1024];
        new Random(7).NextBytes(payload);
        using var stub = new ReleaseStub(new Dictionary<string, byte[]>
        {
            [$"/releases/download/{Newer}/idnet-client-linux-x64"] = payload,
        });

        var manifest = new DownloadsManifest
        {
            Latest = Newer,
            Versions = [new DownloadVersionEntry { Version = Newer, Artifacts = [new DownloadArtifact { Platform = "linux-x64", File = "idnet-client-linux-x64", Sha256 = Sha(payload), Size = payload.LongLength, Url = $"{stub.RepoBase}/releases/download/{Newer}/idnet-client-linux-x64" }] }],
        };
        var json = kind switch
        {
            "unsigned" => manifest.ToJson(), // the CI tool always signs — an unsigned document is a broken feed, not a release
            "broken" => FlipOneSignatureDigit(UpdateSigning.Sign(manifest, TestManifests.Seed).ToJson()),
            _ => UpdateSigning.Sign(manifest, Convert.FromHexString(new string('f', 64))).ToJson(), // signed, but by another key
        };

        var tempDir = Directory.CreateTempSubdirectory("idnet-official-feed-").FullName;
        try
        {
            var svc = new UpdateService(Current) { RidProvider = () => "linux-x64", TempDirectory = tempDir, SourceProvider = () => UpdateFeeds.OfficialRoot };
            svc.ManifestFetcher = _ => Task.FromResult<string?>(json);

            await svc.CheckAsync();

            Assert.Equal(UpdateService.Status.Error, svc.State); // the reject lands as Error — the #210 gate's one loud exception to silence…
            Assert.Contains(needle, svc.Error, StringComparison.Ordinal); // …naming the signature failure specifically
            Assert.Contains("nothing was downloaded", svc.Error, StringComparison.Ordinal);
            Assert.Null(svc.Update);                             // no offer…
            Assert.Null(svc.StagedFile);                         // …no staged artifact…
            Assert.Empty(Directory.GetFiles(tempDir));           // …and nothing unverified on disk
            Assert.Empty(stub.Served.ToArray());                // …and not even the artifact URL was touched
            Assert.Equal(UpdateService.OutcomeRejected, svc.LastCheck?.Outcome); // the reject is recorded too (spec #301)
        }
        finally { Directory.Delete(tempDir, true); }
    }

    private static string FlipOneSignatureDigit(string signedJson)
    {
        const string marker = "\"signature\":\"";
        var i = signedJson.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        return signedJson[..i] + (signedJson[i] == 'a' ? 'b' : 'a') + signedJson[(i + 1)..]; // one hex digit of the signature off
    }

    // ---- AC5 (the app half): the pre-change settings file migrates into the official feed ------------------------------

    [Fact]
    public async Task A_Pre_Change_Settings_File_Migrates_To_The_Official_Feed_And_An_Announcement_Re_Sets_The_Source()
    {
        var dir = Directory.CreateTempSubdirectory("idnet-official-feed-").FullName;
        DesktopApp? app = null;
        try
        {
            var settingsPath = Path.Combine(dir, "update-settings.json");
            File.WriteAllText(settingsPath, """{ "autoUpdate": false, "source": "https://old-vps.example.com/downloads/" }"""); // the pre-#378 shape: a source, no feedEpoch

            var fetched = new ConcurrentQueue<string>();
            app = new DesktopApp(Path.Combine(dir, "profiles.json"), Path.Combine(dir, "stats.json"), Path.Combine(dir, "routing.json"),
                updateSettingsPath: settingsPath, connectionStatePath: Path.Combine(dir, "connection-state.json"),
                updateCheckInterval: TimeSpan.FromHours(6), // only the start-of-life check and the announcement's wake fire here
                manifestFetcher: url => { fetched.Enqueue(url); return Task.FromResult<string?>(TestManifests.Json(AppVersion.Current, ("linux-x64", "idnet-client-linux-x64", "aa"))); }); // every answer not-newer: nothing lands, nothing rejects

            await ControlClient.WaitUntilAsync(() => fetched.Contains(UpdateFeeds.OfficialRoot + "manifest.json"), CancellationToken.None, 10_000); // the migration dropped the source → the FIRST check hit the official feed…
            Assert.DoesNotContain("https://old-vps.example.com/downloads/manifest.json", fetched.ToArray()); // …and the pre-feed source was never checked again

            using (var doc = JsonDocument.Parse(File.ReadAllText(settingsPath)))
            {
                Assert.False(doc.RootElement.TryGetProperty("source", out _));                        // dropped once, observable on disk…
                Assert.Equal(1, doc.RootElement.GetProperty("feedEpoch").GetInt32());                 // …the epoch stamped without waiting for a save
            }

            app.UpdateSettings.SetSource("https://new-server.example.com/downloads/"); // the next server announcement's path re-sets the source through the existing SetSource…
            await ControlClient.WaitUntilAsync(() => fetched.Contains("https://new-server.example.com/downloads/manifest.json"), CancellationToken.None, 10_000); // …and the new root is checked at once
            Assert.Equal("https://new-server.example.com/downloads/", app.UpdateSettings.Source);
        }
        finally { app?.Dispose(); Directory.Delete(dir, true); }
    }

    // ---- AC9: linux-arm64 is out of the release — the feed simply publishes nothing for it ------------------------------

    [Fact]
    public async Task A_Linux_Arm64_Machine_Finds_No_Artifact_On_The_Official_Feed_And_Records_The_No_Artifact_Outcome()
    {
        UpdateFeeds.ReleasePublicKeyHexOverride = TestManifests.PinnedHex;
        // The four canonical artifacts the CI tool signs — linux-arm64 is out of the release by decision (#378).
        var manifestJson = OfficialManifestJson(Newer, "https://github.com/idchrono/id-network",
            ("linux-x64", "idnet-client-linux-x64", new string('a', 64), 1),
            ("osx-arm64", "idnet-client-mac", new string('b', 64), 2),
            ("win-x64", "idnet-client-win.exe", new string('c', 64), 3),
            ("android", "idnet-client-android.apk", new string('d', 64), 4));

        var svc = new UpdateService(Current) { RidProvider = () => "linux-arm64", SourceProvider = () => UpdateFeeds.OfficialRoot };
        svc.ManifestFetcher = _ => Task.FromResult<string?>(manifestJson);

        await svc.CheckAsync();

        Assert.Equal(UpdateService.Status.UpToDate, svc.State); // silently up-to-date — the recorded #301 outcome carries the reason, never an Error
        Assert.Null(svc.Update);
        Assert.Null(svc.Error);
        Assert.Equal(UpdateService.OutcomeNoArtifact, svc.LastCheck?.Outcome);
        // The RID-named detail: linux-arm64 IS a known RID, the source just publishes no artifact under it (the
        // "no client build is published for this machine's platform" wording belongs to the null-RID arm).
        Assert.Equal("the selected source publishes no client artifact for linux-arm64", svc.LastCheck?.Detail);
    }
}
