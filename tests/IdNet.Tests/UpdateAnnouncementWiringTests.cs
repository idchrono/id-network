using System.Net;
using System.Security.Cryptography;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Protocol;
using IdNet.Core.Settings;
using IdNet.Core.Updates;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>Server-side wiring of the self-update announcement (plan client-auto-update task 07): a real CoordinationServer stamps whatever its provider resolves into every Registered reply — version + BaseUrl + per-platform SHA-256 built from a temp downloads dir through DownloadsCatalog exactly as Program.cs does. No provider / empty catalog → the field is omitted on an otherwise successful registration; no pin, no stored source and no mesh listener (exit node down) → omitted until the listener binds (never an unreachable URL, issue #40).
/// The task-03 half drives the SAME resolution through the mutable <see cref="DownloadsState"/> holder: publishing (and deleting) through a wired <see cref="ReleasePublisher"/> hot-swaps what the next registration announces — no restart — and the endpoint card, the announcement and the public index built on the one holder always name the same version (plan Risks bullet 1).</summary>
public class UpdateAnnouncementWiringTests : IAsyncLifetime
{
    // Release-stamp shape (plan release-upload-web-ui): the holder tests publish/delete through ReleasePublisher, whose
    // per-platform retention runs only at publish — the pre-holder fixture tests only care that the stamps sort old → new.
    private const string VOld = "2026.10.07.120000";
    private const string VNew = "2026.10.08.153000";
    private const string VHot = "2026.10.09.090000";

    // A fixed fake public IP (TEST-NET-1, RFC 5737 — never routable) + the default dl port: a deterministic BaseUrl without an address detector
    private const string FakePublicIp = "203.0.113.7";
    private const int DlPort = 8789;

    private byte[] _linuxX64 = null!;   // artifact bytes of the LATEST version — per-platform hashes are computed from these in-test, not copied from the manifest
    private byte[] _osxArm64 = null!;
    private string _root = null!;       // temp root: downloads/ (the dl dir) + empty-downloads/ (enabled but nothing published)

    private string SigningKeyFile => Path.Combine(_root, "update-sign-key.json"); // spec #210: the publisher signs — key lives in the temp root, never in the served downloads dir; disposed with it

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
        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(fx.Server, kp, Convert.FromHexString(cfg.ServerPubHex), cfg.Network, "update-pc", cts.Token);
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
    public async Task Registration_On_A_Server_Without_A_Provider_Omits_Update()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = MeshServerFixture.Create(); // no updateAnnouncement wired — the pre-feature / downloads-off deployment

        var (cfg, kp) = fx.Mint();
        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(fx.Server, kp, Convert.FromHexString(cfg.ServerPubHex), cfg.Network, "plain-pc", cts.Token);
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
        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(fx.Server, kp, Convert.FromHexString(cfg.ServerPubHex), cfg.Network, "empty-pc", cts.Token);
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
        var publisher = new ReleasePublisher(DlDir, onChanged: state.Reload, signingKeyPath: SigningKeyFile);
        int changed = 0;
        state.Changed += () => Interlocked.Increment(ref changed);

        await using var fx = MeshServerFixture.Create(updateAnnouncement: ProviderFor(state, FakePublicIp, DlPort));

        // Before any publish: the registration announces the fixture's latest (VNew).
        var update0 = await RegisterAsync(fx, "pre-pc", cts.Token);
        Assert.Equal(VNew, update0.Version);

        // Publish a fresh release through the kernel — no server restart, no re-resolution anywhere. It replaces the mac
        // artifact (VNew keeps its untouched linux bytes), so rollback after the delete below has a survivor to fall back to.
        var hotMac = new byte[] { 9, 8, 7, 6, 5 };
        publisher.Stage(VHot, "idnet-client-mac", new MemoryStream(hotMac));
        publisher.Publish(VHot);
        Assert.Equal(1, Volatile.Read(ref changed)); // exactly one Changed per publish
        Assert.Equal(VHot, state.Current.Latest!.Version); // the SAME holder now has the new version as latest

        var update1 = await RegisterAsync(fx, "post-pc", cts.Token);
        Assert.Equal(VHot, update1.Version); // hot-swapped: the next registration hears the published version
        Assert.Equal($"http://{FakePublicIp}:{DlPort}/downloads/", update1.BaseUrl);
        Assert.Equal(new Dictionary<string, string> { ["osx-arm64"] = Sha256(hotMac) }, update1.Artifacts);

        // Roll it back: the catalog's latest-fallback (newest survivor) is what the announcement now carries.
        publisher.Delete(VHot);
        Assert.Equal(2, Volatile.Read(ref changed)); // exactly one Changed per delete too
        var update2 = await RegisterAsync(fx, "rollback-pc", cts.Token);
        Assert.Equal(VNew, update2.Version); // the deleted release is gone; VNew re-announces, hashes intact
        Assert.Equal(Sha256(_linuxX64), update2.Artifacts["linux-x64"]); // VNew's linux was never replaced — retention only superseded the mac copy
    }

    [Fact]
    public async Task Endpoint_Announcement_And_Public_Index_Agree_After_Publish_And_After_Delete()
    {
        // Plan Risks bullet 1 / AC5 agreement: the admin card, the announcement provider and the public download surface are built
        // on the SAME holder once; after a publish and again after a delete-latest all three name the same version.
        var state = new DownloadsState(DlDir);
        var publisher = new ReleasePublisher(DlDir, onChanged: state.Reload, signingKeyPath: SigningKeyFile);
        var announce = ProviderFor(state, FakePublicIp, DlPort);

        var registry = new InMemoryNetworkRegistry();
        var web = new WebServer(new WebOptions(0, "hot-reload-token", registry, new StubClientAdmin(),
            DownloadsEnabled: true, DownloadsDir: DlDir, DownloadsPublisher: publisher, DownloadsState: state));
        web.Start();
        using var http = new HttpClient { BaseAddress = new Uri(web.BaseUrl), Timeout = TimeSpan.FromSeconds(10) };
        using var dlHttp = new HttpClient { BaseAddress = new Uri(web.BaseUrl), Timeout = TimeSpan.FromSeconds(5) }; // the public /downloads surface lives on the same web host (issue #40), no token
        try
        {
            var hotMac = new byte[] { 4, 5, 6 };
            publisher.Stage(VHot, "idnet-client-mac", new MemoryStream(hotMac)); // replaces VNew's mac copy; its linux stays the newest linux (VOld's retires under it — plan #132)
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
                // …and the publish's retention retired the superseded older copies: VOld's only artifact was the linux build VNew already carried, so its entry dropped to zero survivors and left the manifest too (plan #132).
                Assert.DoesNotContain(doc.RootElement.GetProperty("versions").EnumerateArray(), v => VOld.Equals(v.GetProperty("version").GetString()));
            }

            Assert.True(man.Contains(VNew), "the public manifest lists the surviving newest"); // VNew is the sole survivor — latest agrees with card + announcement above
        }
        finally
        {
            await web.DisposeAsync();
        }
    }

    [Fact]
    public void Changed_Fires_Exactly_Once_Per_Successful_Publish_Or_Delete_And_Not_On_Failures()
    {
        var state = new DownloadsState(DlDir);
        var publisher = new ReleasePublisher(DlDir, onChanged: state.Reload, signingKeyPath: SigningKeyFile);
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

    // ---- live push on announcement change (plan update-push-on-publish task 02) ------------------------------
    // The production wiring of Program.cs replayed here: the holder reload pushes an UpdateNotify carrying whatever the provider resolves, broadcast to every live member — publish hot-swaps the offer in session, delete-latest falls back (or goes null when nothing remains); a mesh listener rebind re-stamps BaseUrl (the mesh-root tests below).

    /// <summary>Reads frames until an <see cref="UpdateNotify"/> arrives — directory chatter like PeerJoined may precede it, exactly as in the DnsPolicy push tests.</summary>
    private static async Task<UpdateNotify> ReadUpdateNotifyAsync(Stream stream, CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        while (true)
        {
            var msg = await ControlFraming.ReadAsync(stream, linked.Token); // directory chatter (PeerJoined…) may precede the push
            Assert.NotNull(msg);                                            // stream closed before a push arrived
            if (msg is UpdateNotify un)
            {
                return un;
            }
        }
    }

    /// <summary>Drains frames for a short quiet window, collecting every <see cref="UpdateNotify"/> — an empty result proves no duplicate or spurious pushes trailed the asserted ones.</summary>
    private static async Task<List<UpdateNotify>> DrainQuietAsync(Stream stream)
    {
        var got = new List<UpdateNotify>();
        using var quiet = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        while (true)
        {
            ControlMessage? msg;
            try
            {
                msg = await ControlFraming.ReadAsync(stream, quiet.Token);
            }
            catch (OperationCanceledException)
            {
                return got; // the stream stayed silent for the whole window — nothing more is coming
            }

            Assert.NotNull(msg);
            if (msg is UpdateNotify un)
            {
                got.Add(un);
            }
        }
    }

    /// <summary>Absorbs the FS-watcher tail of a direct publish/delete. The publisher's own Reload cancels the pending
    /// debounce, but a top-level event that lands AFTER it re-arms it, and its debounced reload ~500 ms later pushes
    /// the SAME announcement again — a legitimate safety-net repeat (plan #132's retention churns exactly the watched
    /// top level: retired version dirs + manifest rewrites, so the tail is normal after a publish), unlike the
    /// duplicate or spurious pushes the final drain must not see.</summary>
    private static async Task AbsorbWatcherTailAsync(Stream stream)
    {
        await Task.Delay(750); // past the 500 ms DownloadsState watcher debounce
        await DrainQuietAsync(stream);
    }

    [Fact]
    public async Task Publish_And_Delete_Through_The_Holder_Push_Update_Notify_To_Live_Members()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        // The production trio (Program.cs): holder + publisher that reloads it, and the announcement provider built on top — one catalog lineage.
        var state = new DownloadsState(DlDir); // fixture manifest: VOld + VNew
        var publisher = new ReleasePublisher(DlDir, onChanged: state.Reload, signingKeyPath: SigningKeyFile);

        await using var fx = MeshServerFixture.Create(updateAnnouncement: ProviderFor(state, FakePublicIp, DlPort));
        var server = fx.Server;

        // The production wiring verbatim (Program.cs): every holder reload pushes the current announcement to all live members.
        void PushUpdate() => server.SendToAll(new UpdateNotify { Announcement = ProviderFor(state, FakePublicIp, DlPort)() });
        state.Changed += PushUpdate;

        var (connA, regA, rejA, _) = await ControlClient.RegisterAsync(fx, "watcher", cts.Token); // registers BEFORE any publish — the in-session observer
        using (connA)
        {
            Assert.Null(rejA);
            Assert.Equal(VNew, Assert.IsType<UpdateAnnouncement>(regA!.Update).Version); // registration seeding untouched

            var hotMac = new byte[] { 9, 8, 7, 6 };
            publisher.Stage(VHot, "idnet-client-mac", new MemoryStream(hotMac));
            publisher.Publish(VHot); // → Reload → Changed → broadcast

            var pushed = Assert.IsType<UpdateAnnouncement>((await ReadUpdateNotifyAsync(connA.GetStream(), cts.Token)).Announcement);
            Assert.Equal(VHot, pushed.Version); // the freshly published version — not what registration seeded
            Assert.Equal($"http://{FakePublicIp}:{DlPort}/downloads/", pushed.BaseUrl);
            Assert.Equal(new Dictionary<string, string> { ["osx-arm64"] = Sha256(hotMac) }, pushed.Artifacts); // per-platform hashes of the new bytes
            await AbsorbWatcherTailAsync(connA.GetStream()); // the publish's debounced watcher repeat is not a spurious push

            // Delete latest during session → the push falls back to the surviving version.
            publisher.Delete(VHot);
            var fallback = Assert.IsType<UpdateAnnouncement>((await ReadUpdateNotifyAsync(connA.GetStream(), cts.Token)).Announcement);
            Assert.Equal(VNew, fallback.Version);
            Assert.Equal(Sha256(_linuxX64), fallback.Artifacts["linux-x64"]); // untouched by VHot's mac publish — retention only superseded the mac copy

            // And silence after — no duplicate or spurious pushes trailed the two reloads (watcher tails absorbed).
            await AbsorbWatcherTailAsync(connA.GetStream());
            Assert.Empty(await DrainQuietAsync(connA.GetStream()));
        }
    }

    [Fact]
    public async Task Reload_Of_An_Empty_Catalog_Pushes_A_Null_Announcement()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        // The "nothing remains" half of the delete criterion: ReleasePublisher refuses to delete the last release on disk (LastReleaseDeleteException), so an empty catalog is reached by other means — a dir with no releases, reloaded. Downloads stay ENABLED then: PushUpdate passes the guard and pushes, announcing nothing (the same null as registration omits).
        var state = new DownloadsState(Path.Combine(_root, "empty-downloads")); // enabled + empty from the start

        await using var fx = MeshServerFixture.Create(updateAnnouncement: ProviderFor(state, FakePublicIp, DlPort));
        var server = fx.Server;
        void PushUpdate() => server.SendToAll(new UpdateNotify { Announcement = ProviderFor(state, FakePublicIp, DlPort)() });
        state.Changed += PushUpdate;

        var (connA, regA, rejA, _) = await ControlClient.RegisterAsync(fx, "empty-watcher", cts.Token);
        using (connA)
        {
            Assert.Null(rejA);
            Assert.Null(regA!.Update); // enabled + empty catalog ⇒ registration omits the field as always

            state.Reload(); // a reload with nothing on disk — switch-off shape: Changed fires, announcement resolves to null

            var notify = await ReadUpdateNotifyAsync(connA.GetStream(), cts.Token);
            Assert.Null(notify.Announcement); // pushed, announcing nothing (clients clear/reset their offer via SetUpdate(null))
        }
    }

    // ---- public update source (plan client-update-sources #38 task 07) + mesh root (issue #40) ---------------------
    // The announced BaseUrl is resolved by PublicDownloadsSource — the production provider Program.cs builds: pin
    // (--public-downloads-url / IDNET_PUBLIC_DOWNLOADS_URL) > settings.json `publicDownloadsUrl` (the admin web ui) >
    // http://{overlayIp}:{web}/downloads/ while the web host's mesh listener is bound > nothing. StartWired replays Program.cs's
    // wiring over real parts: a CoordinationServer whose provider is the source, a WebServer serving /downloads whose MeshUrl feeds
    // the source's mesh root and whose MeshListenerChanged re-announces it, and PushUpdate's one-line body on the source's Changed.
    // A loopback alias (127.0.0.x) stands in for the server node's overlay IP, bound with port 0.

    private const string MeshAlias = "127.0.0.2";
    private const string MovedMeshAlias = "127.0.0.3"; // the overlay IP after a reassignment (a server restart resets the allocator)

    /// <summary>Escape clause (as in MeshListenerWebApiTests): Linux and Windows bind any 127.0.0.x unprivileged; macOS only
    /// explicitly aliased lo0 addresses — probe once, skip the mesh-root tests when absent.</summary>
    private static bool LoopAliasAvailable(string ip)
    {
        try
        {
            var probe = new System.Net.Sockets.TcpListener(IPAddress.Parse(ip), 0);
            probe.Start();
            probe.Stop();
            return true;
        }
        catch (System.Net.Sockets.SocketException)
        {
            return false;
        }
    }

    /// <summary>The Program.cs trio with <c>--web --dl</c>: settings + holder + source over the real web host and coordination server.</summary>
    private sealed class WiredUpdates : IAsyncDisposable
    {
        public required MeshServerFixture Fx { get; init; }
        public required WebServer Web { get; init; }
        public required SettingsStore Settings { get; init; }
        public required DownloadsState State { get; init; }
        public required string SettingsPath { get; init; }
        public required PublicDownloadsSource Source { get; set; } // the provider reads it per call — a test may swap in a pinned one (the next boot)

        /// <summary>The mesh root the source must announce for the currently bound listener.</summary>
        public string MeshRoot => $"{Web.MeshUrl}/downloads/";

        public async ValueTask DisposeAsync()
        {
            await Web.DisposeAsync();
            await Fx.DisposeAsync();
            State.Dispose();
        }
    }

    private WiredUpdates StartWired()
    {
        var settingsPath = Path.Combine(_root, "data", "settings.json");
        var settings = SettingsStore.Open(settingsPath);
        var state = new DownloadsState(DlDir);
        WebServer? web = null;
        WiredUpdates? wired = null;
        var source = new PublicDownloadsSource(pin: null, settings, () => web?.MeshUrl is { } meshUrl ? $"{meshUrl}/downloads/" : null); // Program.cs verbatim
        Func<UpdateAnnouncement?> provider = () => wired?.Source.Announcement(state); // Program.cs's provider
        var fx = MeshServerFixture.Create(updateAnnouncement: provider);
        web = new WebServer(new WebOptions(0, "wired-token", fx.Server, new StubClientAdmin(),
            DownloadsEnabled: true, DownloadsDir: DlDir, DownloadsState: state, Settings: settings, DownloadsSource: source));
        web.Start();
        wired = new WiredUpdates { Fx = fx, Web = web, Settings = settings, State = state, SettingsPath = settingsPath, Source = source };
        source.Changed += () => fx.Server.SendToAll(new UpdateNotify { Announcement = provider() }); // Program.cs PushUpdate on this trigger
        web.MeshListenerChanged += source.MeshRootChanged; // Program.cs: the mesh root follows the listener
        return wired;
    }

    [Fact]
    public async Task Without_A_Public_Source_Registration_Announces_The_Mesh_Root_Only_While_The_Mesh_Listener_Is_Up()
    {
        if (!LoopAliasAvailable(MeshAlias))
        {
            return; // macOS host without lo0 aliases — see LoopAliasAvailable
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var w = StartWired();

        // Exit node not up yet → no mesh listener → nothing pinned/stored/bound: registration succeeds without an announcement.
        Assert.Null(await RegisterOptionalAsync(w.Fx, "early-pc", cts.Token));

        // The exit node registers and the mesh listener binds its overlay IP → the next registration announces that root.
        w.Web.StartMeshListener(IPAddress.Parse(MeshAlias), 0);
        var port = new Uri(w.Web.MeshUrl!).Port;
        var update = Assert.IsType<UpdateAnnouncement>(await RegisterOptionalAsync(w.Fx, "mesh-pc", cts.Token));
        Assert.Equal($"http://{MeshAlias}:{port}/downloads/", update.BaseUrl);
        Assert.Equal(VNew, update.Version);
        Assert.Equal(Sha256(_linuxX64), update.Artifacts["linux-x64"]);

        // The announced root serves what it announces — a client fetches {BaseUrl}manifest.json and the artifact, no token.
        using var dl = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        using (var man = System.Text.Json.JsonDocument.Parse(await dl.GetStringAsync($"{update.BaseUrl}manifest.json", cts.Token)))
        {
            Assert.Equal(VNew, man.RootElement.GetProperty("latest").GetString());
        }

        Assert.Equal(_linuxX64, await dl.GetByteArrayAsync($"{update.BaseUrl}{VNew}/idnet-client-linux-x64", cts.Token));

        // The listener goes down (exit node gone) → back to no announcement, never a dead URL.
        w.Web.StopMeshListener();
        Assert.Null(await RegisterOptionalAsync(w.Fx, "down-pc", cts.Token));
    }

    [Fact]
    public async Task Mesh_Listener_Rebind_Pushes_Update_Notify_With_The_New_Mesh_Root_To_Live_Members()
    {
        if (!LoopAliasAvailable(MeshAlias) || !LoopAliasAvailable(MovedMeshAlias))
        {
            return; // macOS host without lo0 aliases — see LoopAliasAvailable
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var w = StartWired();
        w.Web.StartMeshListener(IPAddress.Parse(MeshAlias), 0);
        var firstRoot = w.MeshRoot;

        var (conn, reg, rej, _) = await ControlClient.RegisterAsync(w.Fx, "rebind-watcher", cts.Token);
        using (conn)
        {
            Assert.Null(rej);
            Assert.Equal(firstRoot, Assert.IsType<UpdateAnnouncement>(reg!.Update).BaseUrl); // registration: the first overlay IP

            // Overlay IP reassigned → Program.cs's OverlayIpChanged handler rebinds → the live member hears the new root.
            w.Web.StartMeshListener(IPAddress.Parse(MovedMeshAlias), 0);
            var movedPort = new Uri(w.Web.MeshUrl!).Port;
            var pushed = Assert.IsType<UpdateAnnouncement>((await ReadUpdateNotifyAsync(conn.GetStream(), cts.Token)).Announcement);
            Assert.Equal($"http://{MovedMeshAlias}:{movedPort}/downloads/", pushed.BaseUrl);
            Assert.Equal(VNew, pushed.Version);

            // The same endpoint again (a repeated OverlayIpChanged) is a no-op: nothing moved, nothing pushed — and the rebind above pushed once.
            w.Web.StartMeshListener(IPAddress.Parse(MovedMeshAlias), movedPort);
            Assert.Empty(await DrainQuietAsync(conn.GetStream()));
        }
    }

    [Fact]
    public async Task Announced_BaseUrl_Is_Pin_Over_Stored_Value_Over_The_Mesh_Root()
    {
        if (!LoopAliasAvailable(MeshAlias))
        {
            return; // macOS host without lo0 aliases — see LoopAliasAvailable
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var w = StartWired();
        w.Web.StartMeshListener(IPAddress.Parse(MeshAlias), 0);

        // Nothing pinned, nothing stored → the mesh root.
        Assert.Equal(w.MeshRoot, (await RegisterOptionalAsync(w.Fx, "mesh-pc", cts.Token))!.BaseUrl);

        // The operator stores the NPM root (any case / no trailing slash) → it wins over the mesh root at once.
        w.Settings.Set(PublicDownloadsSource.SettingsKey, "HTTPS://Vpn.Example.com/downloads");
        var stored = Assert.IsType<UpdateAnnouncement>(await RegisterOptionalAsync(w.Fx, "stored-pc", cts.Token));
        Assert.Equal("https://vpn.example.com/downloads/", stored.BaseUrl);
        Assert.Equal(VNew, stored.Version);
        Assert.Equal(Sha256(_linuxX64), stored.Artifacts["linux-x64"]); // hashes still come from the catalog

        // The value survives a restart: a fresh store over the same file announces it too — even with no mesh listener yet.
        Assert.Equal("https://vpn.example.com/downloads/", new PublicDownloadsSource(null, SettingsStore.Open(w.SettingsPath), () => null).EffectiveBaseUrl);

        // Cleared → back to the mesh root.
        w.Settings.Set<string?>(PublicDownloadsSource.SettingsKey, null);
        Assert.Equal(w.MeshRoot, (await RegisterOptionalAsync(w.Fx, "default-pc", cts.Token))!.BaseUrl);

        // A deploy-time pin wins over a stored value and the mesh root (the next boot's source, same settings file).
        w.Settings.Set(PublicDownloadsSource.SettingsKey, "https://vpn.example.com/downloads/");
        var (pin, error) = PublicDownloadsSource.ResolvePin("https://Pin.Example.com/dl", envValue: "https://env.example.com/downloads/"); // the flag beats the env
        Assert.Null(error);
        w.Source = new PublicDownloadsSource(pin, w.Settings, () => w.MeshRoot);
        Assert.True(w.Source.Pinned);
        Assert.Equal("https://pin.example.com/dl/", (await RegisterOptionalAsync(w.Fx, "pinned-pc", cts.Token))!.BaseUrl);
    }

    [Fact]
    public async Task Changing_The_Stored_Source_Pushes_Update_Notify_With_The_New_BaseUrl_To_Live_Members()
    {
        if (!LoopAliasAvailable(MeshAlias))
        {
            return; // macOS host without lo0 aliases — see LoopAliasAvailable
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var w = StartWired();
        w.Web.StartMeshListener(IPAddress.Parse(MeshAlias), 0);

        var (conn, reg, rej, _) = await ControlClient.RegisterAsync(w.Fx, "source-watcher", cts.Token);
        using (conn)
        {
            Assert.Null(rej);
            Assert.Equal(w.MeshRoot, Assert.IsType<UpdateAnnouncement>(reg!.Update).BaseUrl); // registration: the mesh root

            w.Settings.Set(PublicDownloadsSource.SettingsKey, "https://vpn.example.com/downloads/"); // the web ui saves the NPM root
            var pushed = Assert.IsType<UpdateAnnouncement>((await ReadUpdateNotifyAsync(conn.GetStream(), cts.Token)).Announcement);
            Assert.Equal("https://vpn.example.com/downloads/", pushed.BaseUrl);
            Assert.Equal(VNew, pushed.Version);

            w.Settings.Set<string?>(PublicDownloadsSource.SettingsKey, null); // cleared → the push reverts to the mesh root
            var reverted = Assert.IsType<UpdateAnnouncement>((await ReadUpdateNotifyAsync(conn.GetStream(), cts.Token)).Announcement);
            Assert.Equal(w.MeshRoot, reverted.BaseUrl);

            w.Settings.LogLevel = IdNet.Core.Logging.LogLevel.Warn; // another settings key changing is not an update-source change
            Assert.Empty(await DrainQuietAsync(conn.GetStream()));
        }
    }

    [Theory]
    [InlineData("HTTPS://Vpn.Example.com/downloads", "https://vpn.example.com/downloads/")]
    [InlineData("https://vpn.example.com:443/downloads/", "https://vpn.example.com/downloads/")]
    [InlineData("http://203.0.113.7:8789/downloads", "http://203.0.113.7:8789/downloads/")]
    [InlineData(" https://vpn.example.com/ ", "https://vpn.example.com/")]
    public void Server_And_Client_Normalize_A_Source_Url_To_The_Same_Root(string raw, string expected)
    {
        // The client keys its server entry by the announced BaseUrl: both sides must agree on the canonical form.
        Assert.Equal(expected, PublicDownloadsSource.TryNormalize(raw));
        Assert.Equal(expected, IdNet.Client.Storage.UpdateSettings.NormalizeSourceUrl(raw));
    }

    [Theory]
    [InlineData("ftp://vpn.example.com/downloads/")]
    [InlineData("vpn.example.com/downloads/")]
    [InlineData("https://user:pw@vpn.example.com/downloads/")]
    [InlineData("https://vpn.example.com/downloads/?v=1")]
    public async Task Server_Rejects_A_Malformed_Public_Downloads_Url_From_Flag_Or_Env_With_Exit_2_And_Usage(string bad)
    {
        var data = Path.Combine(_root, $"data-{Guid.NewGuid():N}");
        var (flagExit, _, flagErr) = await LogLevelConfigTests.RunToExit("idnet-server.dll", ["--data", data, PublicDownloadsSource.Flag, bad]);
        var (envExit, _, envErr) = await LogLevelConfigTests.RunToExit("idnet-server.dll", ["--data", data], env: (PublicDownloadsSource.EnvVar, bad));

        Assert.Equal(2, flagExit);
        Assert.Contains($"error: {PublicDownloadsSource.Flag} '{bad}' is not an absolute http(s) URL", flagErr);
        Assert.Contains("self-hosted Home Lab Network, server side", flagErr); // usage echo, like other bad options
        Assert.Equal(2, envExit);
        Assert.Contains($"error: {PublicDownloadsSource.EnvVar} '{bad}' is not an absolute http(s) URL", envErr);
        Assert.False(Directory.Exists(Path.Combine(data, "logs")), "a rejected option must fail before the server starts");
    }

    [Fact]
    public async Task Server_Rejects_A_Loopback_Public_Downloads_Url_From_Flag_Or_Env_With_Exit_2_Naming_The_Host()
    {
        const string loopback = "http://localhost/downloads/";
        var data = Path.Combine(_root, $"data-{Guid.NewGuid():N}");
        var (flagExit, _, flagErr) = await LogLevelConfigTests.RunToExit("idnet-server.dll", ["--data", data, PublicDownloadsSource.Flag, loopback]);
        var (envExit, _, envErr) = await LogLevelConfigTests.RunToExit("idnet-server.dll", ["--data", data], env: (PublicDownloadsSource.EnvVar, loopback));

        Assert.Equal(2, flagExit);
        Assert.Contains($"error: {PublicDownloadsSource.Flag} '{loopback}' points at the loopback host localhost", flagErr);
        Assert.Equal(2, envExit);
        Assert.Contains($"error: {PublicDownloadsSource.EnvVar} '{loopback}' points at the loopback host localhost", envErr);
        Assert.False(Directory.Exists(Path.Combine(data, "logs")), "a rejected option must fail before the server starts");
    }

    [Fact]
    public async Task Server_Rejects_The_Public_Downloads_Url_Flag_Without_A_Value()
    {
        var (exit, _, stderr) = await LogLevelConfigTests.RunToExit("idnet-server.dll", ["--data", Path.Combine(_root, "data-missing"), PublicDownloadsSource.Flag]);

        Assert.Equal(2, exit);
        Assert.Contains($"error: {PublicDownloadsSource.Flag} needs a URL", stderr);
    }

    private static async Task<UpdateAnnouncement?> RegisterOptionalAsync(MeshServerFixture fx, string hostname, CancellationToken ct)
    {
        var (cfg, kp) = fx.Mint();
        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(fx.Server, kp, Convert.FromHexString(cfg.ServerPubHex), cfg.Network, hostname, ct);
        using (conn)
        {
            Assert.Null(rej);
            return Assert.IsType<Registered>(reg).Update;
        }
    }

    private async Task<UpdateAnnouncement> RegisterAsync(MeshServerFixture fx, string hostname, CancellationToken ct)
    {
        var (cfg, kp) = fx.Mint();
        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(fx.Server, kp, Convert.FromHexString(cfg.ServerPubHex), cfg.Network, hostname, ct);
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
    private sealed class StubClientAdmin : IClientAdmin
    {
        public ClientConfig CreateClient(string name, string serverHost) => throw new NotSupportedException();
        public IReadOnlyList<ClientRecord> GetClients() => [];
        public bool RevokeClient(string clientId) => false;
    }
}
