using System.Security.Cryptography;
using IdNet.Core.Crypto;
using IdNet.Core.Protocol;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>Server-side wiring of the self-update announcement (plan client-auto-update task 07): a real CoordinationServer stamps whatever its provider resolves into every Registered reply — version + BaseUrl + per-platform SHA-256 built from a temp downloads dir through DownloadsCatalog exactly as Program.cs does. No provider / empty catalog → the field is omitted on an otherwise successful registration; public address not known yet → omitted until it is (never an unresolvable URL).</summary>
public class UpdateAnnouncementWiringTests : IAsyncLifetime
{
    private const string VOld = "2026.10.07-120000";
    private const string VNew = "2026.10.08-153000";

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
        // Downloads enabled but nothing published (no manifest.json): the same Program.cs gate builds no provider at all.
        var emptyDir = Path.Combine(_root, "empty-downloads");
        Assert.True(DownloadsCatalog.Load(emptyDir).IsEmpty);
        Func<UpdateAnnouncement?>? provider = ProviderFor(DownloadsCatalog.Load(emptyDir), FakePublicIp, DlPort);
        Assert.Null(provider); // enabled + empty ⇒ no announcements

        await using var fx = MeshServerFixture.Create(updateAnnouncement: provider);
        var (cfg, kp) = fx.Mint();
        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(fx.Server, Identity.Display(kp.Id), kp.Public.ToHex(), Convert.FromHexString(cfg.PskHex), cfg.Network, "empty-pc", cts.Token);
        using (conn)
        {
            Assert.Null(rej);
            Assert.Null(Assert.IsType<Registered>(reg).Update);
        }
    }
}
