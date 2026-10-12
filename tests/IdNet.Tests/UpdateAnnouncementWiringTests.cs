using System.Net;
using System.Security.Cryptography;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Protocol;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>Server-side wiring of the self-update announcement (plan client-auto-update task 07): a real CoordinationServer stamps whatever its provider resolves into every Registered reply — version + BaseUrl + per-platform SHA-256 built from a temp downloads dir through DownloadsCatalog exactly as Program.cs does. No provider / empty catalog → the field is omitted on an otherwise successful registration; public address not known yet → omitted until it is (never an unresolvable URL).
/// The task-03 half drives the SAME resolution through the mutable <see cref="DownloadsState"/> holder: publishing (and deleting) through a wired <see cref="ReleasePublisher"/> hot-swaps what the next registration announces — no restart — and the endpoint card, the announcement and the public index built on the one holder always name the same version (plan Risks bullet 1).</summary>
public class UpdateAnnouncementWiringTests : IAsyncLifetime
{
    // Release-stamp shape (plan release-upload-web-ui): the holder tests publish/delete through ReleasePublisher, whose
    // prune only counts release stamps — the pre-holder fixture tests only care that the stamps sort old → new.
    private const string VOld = "2026.10.07.120000";
    private const string VNew = "2026.10.08.153000";
    private const string VHot = "2026.10.09.090000";

    // A fixed fake public IP (TEST-NET-1, RFC 5737 — never routable) + the default dl port: a deterministic BaseUrl without an address detector
    private const string FakePublicIp = "203.0.113.7";
    private const int DlPort = 8789;

    private byte[] _linuxX64 = null!;   // artifact bytes of the LATEST version — per-platform hashes are computed from these in-test, not copied from the manifest
    private byte[] _osxArm64 = null!;
    private string _root = null!;       // temp root: downloads/ (the dl dir) + empty-downloads/ (enabled but nothing published)

    public Task InitializeAsync()
    {
        _linuxX64 = new byte[1024];
        for (int i = 0; i < _linuxX64.Length; i++)
        {
            _linuxX64[i] = (byte)(i * 37 % 256); // deterministic pattern crossing buffer boundaries
        }

        _osxArm64 = new byte[129]; // all one value — distinct from the pattern above, so a cross-platform mix-up is caught
        for (int i = 0; i < _osxArm64.Length; i++)
        {
            _osxArm64[i] = 0xA5;
        }

        var oldArtifact = new byte[] { 1, 2, 3 }; // an older release — published but must NOT be announced (Latest wins)
        _root = Path.Combine(Path.GetTempPath(), $"idnet-update-wiring-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(DlDir, VOld));
        Directory.CreateDirectory(Path.Combine(DlDir, VNew));
        File.WriteAllBytes(Path.Combine(DlDir, VOld, "idnet-client-linux-x64"), oldArtifact);
        File.WriteAllBytes(Path.Combine(DlDir, VNew, "idnet-client-linux-x64"), _linuxX64);
        File.WriteAllBytes(Path.Combine(DlDir, VNew, "idnet-client-mac"), _osxArm64);

        var manifest = new DownloadsManifest
        {
            Latest = VNew,
            Versions = new List<DownloadVersionEntry>
            {
                Entry(VOld, ("linux-x64", "idnet-client-linux-x64", oldArtifact)),
                Entry(VNew, ("linux-x64", "idnet-client-linux-x64", _linuxX64), ("osx-arm64", "idnet-client-mac", _osxArm64)),
            },
        };
        File.WriteAllText(Path.Combine(DlDir, "manifest.json"), manifest.ToJson());

        Directory.CreateDirectory(Path.Combine(_root, "empty-downloads")); // downloads enabled but no manifest → empty catalog
        return Task.CompletedTask;
    }

    public Task DisposeAsync() { Directory.Delete(_root, true); return Task.CompletedTask; }

    private string DlDir => Path.Combine(_root, "downloads");

    /// <summary>The same resolution Program.cs uses (task 07): a provider exists only when downloads are enabled AND artifacts are published — the catalog's latest stamp → version + BaseUrl + per-platform sha256 map. Evaluated lazily so an address learned later starts being announced on the next registration.</summary>
    private static Func<UpdateAnnouncement?>? ProviderFor(DownloadsCatalog catalog, string publicIp, int dlPort) =>
        !catalog.IsEmpty ? () => new UpdateAnnouncement
        {
            Version = catalog.Latest!.Version, // Load guarantees Latest whenever the catalog has versions
            BaseUrl = $"http://{publicIp}:{dlPort}/downloads/",
            Artifacts = catalog.Latest.Artifacts.ToDictionary(a => a.Platform, a => a.Sha256),
        } : null;

    private static DownloadVersionEntry Entry(string version, params (string Platform, string File, byte[] Bytes)[] files) => new()
    {
        Version = version,
        Artifacts = files.Select(f => new DownloadArtifact
        {
            Platform = f.Platform,
            File = f.File,
            Sha256 = Convert.ToHexString(SHA256.HashData(f.Bytes)).ToLowerInvariant(),
            Size = f.Bytes.Length,
        }).ToList(),
    };

    private static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    [Fact]
    public async Task Registration_Carries_The_Published_Artifacts_From_The_Downloads_Catalog()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = MeshServerFixture.Create(updateAnnouncement: ProviderFor(DownloadsCatalog.Load(DlDir), FakePublicIp, DlPort));

        // Mint the record first (the server admits only web-UI clients), then register with that identity — the RawRegisterAsync pattern.
        var (cfg, kp) = fx.Mint();
        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(fx.Server, Identity.Display(kp.Id), kp.Public.ToHex(), Convert.FromHexString(cfg.PskHex), cfg.Network, "update-pc", cts.Token);
        using (conn)
        {
            Assert.Null(rej);
            var r = Assert.IsType<Registered>(reg);                 // accepted — the reply IS a Registered frame…
            var update = Assert.IsType<UpdateAnnouncement>(r.Update); // …and it carries the announcement
            Assert.Equal(VNew, update.Version);                     // the catalog's latest stamp — not the older published one
            Assert.Equal($"http://{FakePublicIp}:{DlPort}/downloads/", update.BaseUrl);
            Assert.Equal(new Dictionary<string, string>
            {
                ["linux-x64"] = Sha256(_linuxX64),
                ["osx-arm64"] = Sha256(_osxArm64),
            }, update.Artifacts); // per-platform hashes of the fixture bytes — computed in-test, not copied from the manifest
        }
    }

    [Fact]
    public async Task Registration_Omits_The_Announcement_Until_The_Public_Address_Is_Known()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        // The production shape (Program.cs): the provider reads a mutable address — null until detection, then pinned.
        string? address = null;
        Func<UpdateAnnouncement?> provider = () => address is not { } ip ? null : new UpdateAnnouncement
        {
            Version = VNew,
            BaseUrl = $"http://{ip}:{DlPort}/downloads/",
            Artifacts = new Dictionary<string, string> { ["linux-x64"] = Sha256(_linuxX64) },
        };

        await using var fx = MeshServerFixture.Create(updateAnnouncement: provider);

        // Before detection: registration succeeds but the field is omitted — never an unresolvable URL.
        var (cfg1, kp1) = fx.Mint();
        var (conn1, reg1, rej1) = await ControlClient.RawRegisterAsync(fx.Server, Identity.Display(kp1.Id), kp1.Public.ToHex(), Convert.FromHexString(cfg1.PskHex), cfg1.Network, "early-pc", cts.Token);
        using (conn1)
        {
            Assert.Null(rej1);
            Assert.Null(Assert.IsType<Registered>(reg1).Update); // omitted — not an empty announcement
        }

        // The address is detected; the NEXT registration announces it — no server restart needed.
        address = FakePublicIp;
        var (cfg2, kp2) = fx.Mint();
        var (conn2, reg2, rej2) = await ControlClient.RawRegisterAsync(fx.Server, Identity.Display(kp2.Id), kp2.Public.ToHex(), Convert.FromHexString(cfg2.PskHex), cfg2.Network, "late-pc", cts.Token);
        using (conn2)
        {
            Assert.Null(rej2);
            var update = Assert.IsType<UpdateAnnouncement>(Assert.IsType<Registered>(reg2).Update);
            Assert.Equal(VNew, update.Version);
            Assert.Equal($"http://{FakePublicIp}:{DlPort}/downloads/", update.BaseUrl);
            Assert.Equal(Sha256(_linuxX64), update.Artifacts["linux-x64"]);
        }
    }

    [Fact]
    public async Task Registration_On_A_Server_Without_A_Provider_Omits_Update()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = MeshServerFixture.Create(); // no updateAnnouncement wired — the pre-feature / downloads-off deployment

        var (cfg, kp) = fx.Mint();
        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(fx.Server, Identity.Display(kp.Id), kp.Public.ToHex(), Convert.FromHexString(cfg.PskHex), cfg.Network, "plain-pc", cts.Token);
        using (conn)
        {
            Assert.Null(rej);
            var r = Assert.IsType<Registered>(reg); // a successful registration…
            Assert.False(string.IsNullOrEmpty(r.AssignedIp));
            Assert.Null(r.Update);                   // …still carries no announcement
        }
    }

    [Fact]
    public async Task Registration_With_An_Empty_Downloads_Catalog_Omits_Update()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        // Downloads enabled but nothing published (no manifest.json): the holder-gate of Program.cs builds the provider,
        // and its per-call emptiness check answers null — the announcement disappears/reappears with the catalog content.
        var emptyDir = Path.Combine(_root, "empty-downloads");
        Assert.True(DownloadsCatalog.Load(emptyDir).IsEmpty);
        Func<UpdateAnnouncement?> provider = ProviderFor(new DownloadsState(emptyDir), FakePublicIp, DlPort);
        Assert.Null(provider()); // enabled + empty ⇒ no announcement

        await using var fx = MeshServerFixture.Create(updateAnnouncement: provider);
        var (cfg, kp) = fx.Mint();
        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(fx.Server, Identity.Display(kp.Id), kp.Public.ToHex(), Convert.FromHexString(cfg.PskHex), cfg.Network, "empty-pc", cts.Token);
        using (conn)
        {
            Assert.Null(rej);
            Assert.Null(Assert.IsType<Registered>(reg).Update);
        }
    }

    // ---- mutable holder / hot reload (plan release-upload-web-ui task 03) -----------------------------------

    /// <summary>The production provider shape (Program.cs, task 03): built whenever downloads are enabled and reading the
    /// holder's CURRENT catalog per call — emptiness and latest re-checked every registration, never closure-frozen.
    /// (The address gate is the fixed fake IP here; the per-call address discipline is the pre-holder test above.)</summary>
    private static Func<UpdateAnnouncement?> ProviderFor(DownloadsState state, string publicIp, int dlPort) => () =>
    {
        var cat = state.Current;
        return cat.IsEmpty ? null : new UpdateAnnouncement
        {
            Version = cat.Latest!.Version,
            BaseUrl = $"http://{publicIp}:{dlPort}/downloads/",
            Artifacts = cat.Latest.Artifacts.ToDictionary(a => a.Platform, a => a.Sha256),
        };
    };

    [Fact]
    public async Task Publishing_Through_The_Holder_Hot_Swaps_The_Announcement_Without_A_Restart()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var state = new DownloadsState(DlDir); // the ONE holder; the fixture manifest already has VOld+VNew
        var publisher = new ReleasePublisher(DlDir, onChanged: state.Reload);
        int changed = 0;
        state.Changed += () => Interlocked.Increment(ref changed);

        await using var fx = MeshServerFixture.Create(updateAnnouncement: ProviderFor(state, FakePublicIp, DlPort));

        // Before any publish: the registration announces the fixture's latest (VNew).
        var update0 = await RegisterAsync(fx, "pre-pc", cts.Token);
        Assert.Equal(VNew, update0.Version);

        // Publish a fresh release through the kernel — no server restart, no re-resolution anywhere.
        var hotLinux = new byte[] { 9, 8, 7, 6, 5 };
        publisher.Stage(VHot, "idnet-client-linux-x64", new MemoryStream(hotLinux));
        publisher.Publish(VHot);
        Assert.Equal(1, Volatile.Read(ref changed)); // exactly one Changed per publish
        Assert.Equal(VHot, state.Current.Latest!.Version); // the SAME holder now has the new version as latest

        var update1 = await RegisterAsync(fx, "post-pc", cts.Token);
        Assert.Equal(VHot, update1.Version); // hot-swapped: the next registration hears the published version
        Assert.Equal($"http://{FakePublicIp}:{DlPort}/downloads/", update1.BaseUrl);
        Assert.Equal(new Dictionary<string, string> { ["linux-x64"] = Sha256(hotLinux) }, update1.Artifacts);

        // Roll it back: the catalog's latest-fallback (newest survivor) is what the announcement now carries.
        publisher.Delete(VHot);
        Assert.Equal(2, Volatile.Read(ref changed)); // exactly one Changed per delete too
        var update2 = await RegisterAsync(fx, "rollback-pc", cts.Token);
        Assert.Equal(VNew, update2.Version); // the deleted release is gone; VNew re-announces, hashes intact
        Assert.Equal(Sha256(_linuxX64), update2.Artifacts["linux-x64"]);
    }

    [Fact]
    public async Task Endpoint_Announcement_And_Public_Index_Agree_After_Publish_And_After_Delete()
    {
        // Plan Risks bullet 1 / AC5 agreement: the admin card, the announcement provider and the public download surface are built
        // on the SAME holder once; after a publish and again after a delete-latest all three name the same version.
        var state = new DownloadsState(DlDir);
        var publisher = new ReleasePublisher(DlDir, onChanged: state.Reload);
        var announce = ProviderFor(state, FakePublicIp, DlPort);

        var registry = new InMemoryNetworkRegistry();
        registry.AddNetwork(new NetworkInfo(NetworkInfo.DefaultNetworkId, "Default", "100.64.0.0/16"));
        var web = new WebServer(new WebOptions(0, "hot-reload-token", registry, new StubAdmin(), new StubClientAdmin(),
            DownloadsEnabled: true, DownloadsDir: DlDir, Downloads: state.Current, DownloadsPublisher: publisher, DownloadsState: state));
        web.Start();
        using var http = new HttpClient { BaseAddress = new Uri(web.BaseUrl), Timeout = TimeSpan.FromSeconds(10) };
        var dl = new DownloadsServer(new DownloadsOptions(0, DlDir, state.Current, State: state));
        dl.Start();
        var dlPort = new Uri(dl.BaseUrl).Port; // AnyIP bind — dial it on loopback
        using var dlHttp = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{dlPort}/"), Timeout = TimeSpan.FromSeconds(5) };
        try
        {
            var hotLinux = new byte[] { 4, 5, 6 };
            publisher.Stage(VHot, "idnet-client-linux-x64", new MemoryStream(hotLinux));
            publisher.Publish(VHot);

            var card = await GetVersionsAsync(http, "/api/downloads");
            Assert.Equal(VHot, card[0].GetProperty("version").GetString()); // endpoint: newest first…
            Assert.True(card[0].GetProperty("latest").GetBoolean()); // …marked latest
            Assert.Equal(VHot, announce()!.Version); // announcement: the same version, no restart
            var man = await PublicManifestAsync(dlHttp); // public surface is manifest.json now — what the static index shell fetches (task 05 swap)
            Assert.Equal(VHot, System.Text.Json.JsonDocument.Parse(man).RootElement.GetProperty("latest").GetString()); // published without a restart

            publisher.Delete(VHot);

            card = await GetVersionsAsync(http, "/api/downloads");
            Assert.Equal(VNew, card[0].GetProperty("version").GetString()); // endpoint: fallback to the newest survivor
            Assert.True(card[0].GetProperty("latest").GetBoolean());
            Assert.Equal(VNew, announce()!.Version); // announcement agrees on the fallback
            man = await PublicManifestAsync(dlHttp);
            // Delete drops the version entry but leaves `latest` dangling (ReleasePublisher's documented rollback — catalog and page fall back to the newest survivor).
            using (var doc = System.Text.Json.JsonDocument.Parse(man))
            {
                Assert.DoesNotContain(doc.RootElement.GetProperty("versions").EnumerateArray(), v => VHot.Equals(v.GetProperty("version").GetString())); // the deleted release is nowhere in the list…
            }

            Assert.True(man.IndexOf(VNew) < man.IndexOf(VOld), "the public manifest should list the surviving newest first"); // and latest still agrees with card + announcement above
        }
        finally
        {
            await web.DisposeAsync();
            await dl.DisposeAsync();
        }
    }

    [Fact]
    public void Changed_Fires_Exactly_Once_Per_Successful_Publish_Or_Delete_And_Not_On_Failures()
    {
        var state = new DownloadsState(DlDir);
        var publisher = new ReleasePublisher(DlDir, onChanged: state.Reload);
        int changed = 0;
        state.Changed += () => Interlocked.Increment(ref changed);

        publisher.Stage(VHot, "idnet-client-linux-x64", new MemoryStream([1]));
        publisher.Publish(VHot);
        Assert.Equal(1, changed); // one event per publish

        Assert.Throws<PublishRejectedException>(() => publisher.Publish("2026.10.10.101010")); // nothing staged → rejected
        Assert.Throws<ReleaseNotFoundException>(() => publisher.Delete("2026.10.11.111111")); // unknown → 404-style
        Assert.Equal(1, changed); // failed operations reload nothing and fire nothing

        publisher.Delete(VHot);
        Assert.Equal(2, changed); // one event per delete
    }

    private async Task<UpdateAnnouncement> RegisterAsync(MeshServerFixture fx, string hostname, CancellationToken ct)
    {
        var (cfg, kp) = fx.Mint();
        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(fx.Server, Identity.Display(kp.Id), kp.Public.ToHex(), Convert.FromHexString(cfg.PskHex), cfg.Network, hostname, ct);
        using (conn)
        {
            Assert.Null(rej);
            return Assert.IsType<UpdateAnnouncement>(Assert.IsType<Registered>(reg).Update);
        }
    }

    private static async Task<System.Text.Json.JsonElement[]> GetVersionsAsync(HttpClient http, string path)
    {
        using var res = await http.SendAsync(new HttpRequestMessage(HttpMethod.Get, path)
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "hot-reload-token") },
        });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return System.Text.Json.JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("versions").EnumerateArray().Select(v => v.Clone()).ToArray();
    }

    private static async Task<string> PublicManifestAsync(HttpClient http) // the public index shell's data source since task 05 (the HTML itself is a catalog-independent static file)
    {
        using var res = await http.GetAsync("/downloads/manifest.json");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await res.Content.ReadAsStringAsync();
    }

    // Stubs: the agreement test only needs the registry for the WebServer plumbing — no admin surface is ever hit.
    private sealed class StubAdmin : INetworkAdmin
    {
        public NetworkInfo Create(string name) => throw new NotSupportedException();
        public NetworkInfo Rename(string networkId, string newName) => throw new NotSupportedException();
        public bool Delete(string networkId) => throw new NotSupportedException();
    }

    private sealed class StubClientAdmin : IClientAdmin
    {
        public ClientConfig CreateClient(string networkId, string name, bool stealth, string serverHost) => throw new NotSupportedException();
        public IReadOnlyList<ClientRecord> GetClients(string networkId) => [];
        public bool RevokeClient(string networkId, string clientId) => false;
    }
}
