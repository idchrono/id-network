using System.Net;
using System.Net.Http.Headers;
using System.Net.Mime;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using IdNet.Core;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>AppVersion.Compare — the ordering the whole self-update feature stands on: the server offers a build
/// only when Compare(uploaded, client) > 0, and the client re-checks the same comparison before showing a button.</summary>
public class AppVersionCompareTests
{
    [Theory]
    [InlineData("1.10", "1.2", true)]    // numeric segments: ten > two (lexicographic would say "1.10" < "1.2")
    [InlineData("2026.09.18.120000", "2026.09.18.115959", true)] // build-stamp shape
    [InlineData("1.2.3", "1.2", true)]  // a longer stamp with the same prefix is newer
    [InlineData("1.0", "2.0", false)]
    public void Ordering(string a, string b, bool aIsNewer)
    {
        var c = AppVersion.Compare(a, b);
        Assert.Equal(aIsNewer, c > 0);
    }

    [Theory]
    [InlineData("1.2", "1.2")]
    [InlineData("2026.01.01.000000", "2026.01.01.000000")]
    public void Equal_Strings_Compare_Zero(string a, string b) => Assert.Equal(0, AppVersion.Compare(a, b));

    [Theory]
    [InlineData(null, "1.0")]
    [InlineData("", "1.0")]
    [InlineData("  ", "1.0")]
    public void Empty_Version_Is_Oldest(string a, string b)
    {
        Assert.True(AppVersion.Compare(a, b) < 0);
        Assert.True(AppVersion.Compare(b, a) > 0);
    }

    [Fact]
    public void Both_Empty_Are_Equal()
    {
        Assert.Equal(0, AppVersion.Compare(null, ""));
        Assert.Equal(0, AppVersion.Compare(null, null));
    }

    [Fact]
    public void NonNumeric_Segments_Compare_Ordinal()
    {
        Assert.True(AppVersion.Compare("1.a", "1.b") < 0);
        // digits still sort before letters ordinally — "dev" is NEWER than any numeric stamp, so dev builds never update
        Assert.True(AppVersion.Compare("dev", "2026.09.18.120000") > 0);
    }
}

/// <summary>UpdateStore — the server-side artifact registry (updates.json + files). In-memory mode (null data
/// dir) for the pure-logic tests; a temp-dir pair for the persistence semantics.</summary>
public class UpdateStoreTests
{
    private static byte[] Artifact(int kb = 100)
    {
        var data = new byte[kb * 1024];
        RandomNumberGenerator.Fill(data);
        return data;
    }

    private static string Sha(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static byte[] ReadAllBytes(Stream s)
    {
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    [Fact]
    public void Add_Computes_Size_Hash_And_Unique_Id()
    {
        var store = new UpdateStore(null);
        var data = Artifact(100);
        var info = store.Add("linux", "1.0.0", "idnet-desktop.bin", new MemoryStream(data));

        Assert.Equal("linux", info.Platform);
        Assert.Equal("1.0.0", info.Version);
        Assert.Equal("idnet-desktop.bin", info.FileName);
        Assert.Equal(data.Length, info.Size);
        Assert.Equal(Sha(data), info.Sha256);
        Assert.Matches("^u-[0-9a-f]{6}$", info.Id);

        var second = store.Add("linux", "1.0.1", "other.bin", new MemoryStream(Artifact(10)));
        Assert.NotEqual(info.Id, second.Id);
    }

    [Fact]
    public void Latest_Picks_Highest_Version_By_Numeric_Order()
    {
        var store = new UpdateStore(null);
        store.Add("android", "1.2", "a.apk", new MemoryStream(Artifact(10)));
        store.Add("android", "1.10", "b.apk", new MemoryStream(Artifact(10))); // 1.10 > 1.2 numerically
        store.Add("linux", "9.9", "l.bin", new MemoryStream(Artifact(10)));   // other platform: ignored

        var latest = store.Latest("android");
        Assert.NotNull(latest);
        Assert.Equal("1.10", latest!.Version);
        Assert.Null(store.Latest("windows")); // never uploaded
    }

    [Fact]
    public void LatestNewer_Only_Strictly_Newer()
    {
        var store = new UpdateStore(null);
        store.Add("linux", "2.0.0", "x.bin", new MemoryStream(Artifact(10)));

        Assert.NotNull(store.LatestNewer("linux", "1.9.9"));   // older client
        Assert.NotNull(store.LatestNewer("linux", null));      // client that never reported a version
        Assert.Null(store.LatestNewer("linux", "2.0.0"));     // already current
        Assert.Null(store.LatestNewer("linux", "3.0.0"));     // newer than the server's build (downgrade refused)
    }

    [Fact]
    public void Find_And_OpenRead_Roundtrip()
    {
        var store = new UpdateStore(null);
        var data = Artifact(50);
        var info = store.Add("darwin", "0.9", "idnet.dmg", new MemoryStream(data));

        Assert.Equal(info, store.Find(info.Id)); // record value equality — Find projects a fresh row each call
        Assert.Null(store.Find("u-deadbe"));

        using var s = store.OpenRead(info.Id);
        var back = ReadAllBytes(s);
        Assert.Equal(data, back);
        Assert.Throws<KeyNotFoundException>(() => store.OpenRead("u-deadbe"));
    }

    [Fact]
    public void Duplicate_Platform_Version_Is_Rejected()
    {
        var store = new UpdateStore(null);
        store.Add("linux", "1.0", "a.bin", new MemoryStream(Artifact(10)));
        Assert.Throws<ArgumentException>(() => store.Add("linux", "1.0", "b.bin", new MemoryStream(Artifact(10))));
        // same version, different platform: fine
        Assert.NotNull(store.Add("darwin", "1.0", "a.dmg", new MemoryStream(Artifact(10))));
    }

    [Theory]
    [InlineData("solaris")]
    [InlineData("")]
    [InlineData("LINUX")] // case is normalized, so this is actually ACCEPTED — see the Fact below
    public void Bad_Platform_Is_Rejected(string platform)
    {
        var store = new UpdateStore(null);
        if (platform == "LINUX")
        {
            Assert.NotNull(store.Add(platform, "1.0", "x", new MemoryStream(Artifact(1)))); // "linux" after trim+lower
            return;
        }
        Assert.Throws<ArgumentException>(() => store.Add(platform, "1.0", "x", new MemoryStream(Artifact(1))));
    }

    [Fact]
    public void Platform_Is_Normalized_To_Lowercase()
    {
        var store = new UpdateStore(null);
        var info = store.Add("Linux", "1.0", "x", new MemoryStream(Artifact(1)));
        Assert.Equal("linux", info.Platform);
        Assert.NotNull(store.Latest("linux")); // lookup is case-insensitive too
    }

    [Theory]
    [InlineData("")]
    [InlineData("1.0; rm -rf")]
    [InlineData("has/slash")]
    public void Bad_Version_Is_Rejected(string version)
    {
        var store = new UpdateStore(null);
        Assert.Throws<ArgumentException>(() => store.Add("linux", version, "x", new MemoryStream(Artifact(1))));
    }

    [Fact]
    public void FileName_Path_Components_Are_Stripped()
    {
        var store = new UpdateStore(null);
        var info = store.Add("linux", "1.0", "../../etc/passwd", new MemoryStream(Artifact(1)));
        Assert.Equal("passwd", info.FileName); // display name only — never a path
    }

    [Fact]
    public void Remove_Deletes_Row()
    {
        var store = new UpdateStore(null);
        var info = store.Add("linux", "1.0", "x.bin", new MemoryStream(Artifact(10)));
        Assert.True(store.Remove(info.Id));
        Assert.Empty(store.List());
        Assert.False(store.Remove(info.Id)); // twice is false, not an exception
        Assert.Throws<KeyNotFoundException>(() => store.OpenRead(info.Id));
    }

    // ---- persistence ------------------------------------------------------------------

    private sealed class TempDir : IDisposable
    {
        public string Dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "idnet-updates-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Dir);
        public void Dispose() { try { Directory.Delete(Dir, recursive: true); } catch { /* best effort */ } }
    }

    [Fact]
    public void Persisted_Store_Survives_Reload_And_Remove_Deletes_The_File()
    {
        using var dir = new TempDir();
        var data = Artifact(64);
        string id;
        {
            var store = new UpdateStore(dir.Dir);
            var info = store.Add("android", "5.0", "idnet.apk", new MemoryStream(data));
            id = info.Id;
            Assert.True(File.Exists(Path.Combine(dir.Dir, "updates.json")));
            Assert.True(File.Exists(Path.Combine(dir.Dir, "updates", id + "_idnet.apk")));
        }

        var reloaded = new UpdateStore(dir.Dir);
        var row = reloaded.Find(id);
        Assert.NotNull(row);
        Assert.Equal(Sha(data), row!.Sha256);
        using (var s = reloaded.OpenRead(id))
            Assert.Equal(data, ReadAllBytes(s)); // bytes, not just the manifest row, survive

        Assert.True(reloaded.Remove(id));
        Assert.False(File.Exists(Path.Combine(dir.Dir, "updates", id + "_idnet.apk")));
        var after = new UpdateStore(dir.Dir);
        Assert.Null(after.Find(id)); // manifest row gone too
    }

    [Fact]
    public void Corrupt_Manifest_Is_Rejected_At_Load()
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Dir, "updates.json"),
            """{"updates":[{"id":"u-000000","platform":"solaris","version":"1.0","fileName":"x","size":1,"sha256":"ab","uploadedAtUtc":"2026-01-01T00:00:00Z"}]}""");
        Assert.Throws<InvalidDataException>(() => new UpdateStore(dir.Dir));
    }
}

/// <summary>The in-band update protocol end to end (plan SELF-UPDATE): a real CoordinationServer wired to a real
/// UpdateStore, raw control clients (no MeshNode) so the assertions pin the WIRE: offer placement in Registered,
/// its gating on platform+version, and the UpdateRequest -> UpdateData* -> UpdateEnd chunking (bytes + hash).</summary>
public class UpdateProtocolTests : IAsyncLifetime
{
    private const string Build = "2026.09.18.120000";
    private static readonly byte[] ArtifactBytes = [];

    private NetworkStore _networks = null!;
    private UpdateStore _store = null!;
    private CoordinationServer _server = null!;

    static UpdateProtocolTests()
    {
        // ~300 KiB: more than one 128 KiB wire chunk, small enough to stay snappy.
        ArtifactBytes = new byte[300 * 1024];
        RandomNumberGenerator.Fill(ArtifactBytes);
    }

    public Task InitializeAsync()
    {
        _networks = new NetworkStore(null, ControlClient.PskDefault);
        _store = new UpdateStore(null);
        _store.Add("linux", Build, "idnet-desktop.bin", new MemoryStream(ArtifactBytes));
        _store.Add("android", Build, "idnet.apk", new MemoryStream(ArtifactBytes));
        _server = new CoordinationServer(_networks.Snapshot(), tcpPort: 0, udpPort: 0, updates: _store);
        _server.Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _server.DisposeAsync();

    private async Task<Registered?> Register(string? platform = null, string? version = null)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var (conn, reg, rej, _) = await ControlClient.RegisterAsync(_server, ControlClient.PskDefault, null, "upd-test",
            cts.Token, platform: platform, clientVersion: version);
        using (conn)
            Assert.Null(rej);
        return reg;
    }

    [Fact]
    public async Task Offer_Included_For_Older_Client_With_Platform()
    {
        var reg = await Register(platform: "linux", version: "1.0.0");
        Assert.NotNull(reg);
        var offer = reg!.LatestUpdate;
        Assert.NotNull(offer);
        Assert.Equal("linux", offer!.Platform);
        Assert.Equal(Build, offer.Version);
        Assert.Equal(ArtifactBytes.Length, offer.Size);
        Assert.Equal(ExpectedSha(), offer.Sha256); // the store's hash — what the client will verify against
    }

    [Theory]
    [InlineData(null, "1.0.0")]   // old client: no platform field
    [InlineData("linux", null)]  // no version field
    [InlineData(null, null)]     // both absent (pre-self-update client)
    public async Task No_Offer_When_Either_Field_Is_Missing(string? platform, string? version)
    {
        var reg = await Register(platform, version);
        Assert.NotNull(reg);
        Assert.Null(reg!.LatestUpdate);
    }

    [Theory]
    [InlineData("1.0.0")]  // older
    [InlineData(Build)]    // exactly current: no pointless re-download
    [InlineData("9999.01.01.000000")] // newer than anything on the server: a downgrade must never be offered
    public async Task Offer_Gated_On_Version_Comparison(string version)
    {
        var reg = await Register(platform: "linux", version: version);
        Assert.NotNull(reg);
        if (version == "1.0.0")
            Assert.NotNull(reg!.LatestUpdate);
        else
            Assert.Null(reg!.LatestUpdate);
    }

    [Fact]
    public async Task Offer_Matches_The_Platform_S_Build_Not_Others()
    {
        var android = await Register(platform: "android", version: "1.0.0");
        Assert.NotNull(android);
        Assert.Equal("android", android!.LatestUpdate!.Platform);
        var linux = await Register(platform: "linux", version: "1.0.0");
        Assert.Equal("linux", linux!.LatestUpdate!.Platform);
    }

    [Fact]
    public async Task Download_Roundtrips_Bytes_And_Verification_Data()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var (conn, reg, rej, _) = await ControlClient.RegisterAsync(_server, ControlClient.PskDefault, null, "upd-dl",
            cts.Token, platform: "linux", clientVersion: "1.0.0");
        using (conn)
        {
            Assert.Null(rej);
            var offer = reg!.LatestUpdate;
            Assert.NotNull(offer);

            var (bytes, end, error) = await ControlClient.FetchUpdateAsync(conn, offer!.UpdateId, cts.Token);
            Assert.Null(error);
            Assert.NotNull(end);
            Assert.Equal(offer.UpdateId, end!.UpdateId);
            Assert.Equal(ArtifactBytes.Length, end.Size);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(ArtifactBytes)).ToLowerInvariant(), end.Sha256);
            Assert.Equal(ArtifactBytes, bytes); // every chunk, in offset order, reassembles to the upload
        }
    }

    [Fact]
    public async Task Unknown_Id_Gets_UpdateError_Not_Data()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var (conn, reg, rej, _) = await ControlClient.RegisterAsync(_server, ControlClient.PskDefault, null, "upd-err",
            cts.Token, platform: "linux", clientVersion: "1.0.0");
        using (conn)
        {
            Assert.Null(rej);
            var (bytes, end, error) = await ControlClient.FetchUpdateAsync(conn, "u-deadbe", cts.Token);
            Assert.Equal(0, bytes.Length);
            Assert.Null(end);
            Assert.NotNull(error);
            Assert.Equal("u-deadbe", error!.UpdateId);
            Assert.False(string.IsNullOrEmpty(error.Reason));
        }
    }

    [Fact]
    public async Task Server_Without_Update_Store_Never_Offers()
    {
        await using var plain = new CoordinationServer(new NetworkStore(null, ControlClient.PskDefault).Snapshot(), tcpPort: 0, udpPort: 0);
        plain.Start();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var (conn, reg, rej, _) = await ControlClient.RegisterAsync(plain, ControlClient.PskDefault, null, "upd-none",
            cts.Token, platform: "linux", clientVersion: "1.0.0");
        using (conn)
        {
            Assert.Null(rej);
            Assert.NotNull(reg);
            Assert.Null(reg!.LatestUpdate);
        }
    }

    private static string ExpectedSha() =>
        Convert.ToHexString(SHA256.HashData(ArtifactBytes)).ToLowerInvariant();
}

/// <summary>The server admin API for update artifacts (multipart upload / list / delete) — pins the shapes the
/// admin UI's "client updates" section talks in, including the auth and error classes.</summary>
public class UpdateWebApiTests : IAsyncLifetime
{
    private const string Token = "test-admin-token";
    private const string Build = "2026.09.18.120000";

    private NetworkStore _networks = null!;
    private ClientStore _clients = null!;
    private UpdateStore _store = null!;
    private CoordinationServer _server = null!;
    private WebServer _web = null!;
    private HttpClient _http = null!;

    public Task InitializeAsync()
    {
        _networks = new NetworkStore(null, ControlClient.PskDefault);
        _clients = new ClientStore(null, 7443, 7443, id => _networks.Snapshot().First(n => n.Id == id).Psk);
        _store = new UpdateStore(null);
        _server = new CoordinationServer(_networks.Snapshot(), tcpPort: 0, udpPort: 0, updates: _store);
        _server.Start();
        _web = new WebServer(new WebOptions("127.0.0.1", 0, Token, _server, _networks, _clients, _store));
        _web.Start();
        _http = new HttpClient { BaseAddress = new Uri(_web.BaseUrl), Timeout = TimeSpan.FromSeconds(10) };
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _web.DisposeAsync();
        await _server.DisposeAsync();
    }

    private Task<HttpResponseMessage> AuthAsync(HttpMethod m, string path, HttpContent? body = null)
    {
        var req = new HttpRequestMessage(m, path)
        {
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", Token) },
        };
        if (body is not null) req.Content = body;
        return _http.SendAsync(req);
    }

    private static MultipartFormDataContent Upload(string platform, string version, byte[] file, string fileName)
    {
        var form = new MultipartFormDataContent();
        form.Add(new StringContent(platform), "platform");
        form.Add(new StringContent(version), "version");
        var fileContent = new ByteArrayContent(file);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(fileContent, "file", fileName);
        return form;
    }

    [Fact]
    public async Task List_Without_Token_Is_401()
        => Assert.Equal(HttpStatusCode.Unauthorized, (await _http.GetAsync("/api/updates")).StatusCode);

    [Fact]
    public async Task List_Empty_At_First()
    {
        using var res = await AuthAsync(HttpMethod.Get, "/api/updates");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var doc = System.Text.Json.JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Equal(0, doc.RootElement.GetProperty("updates").GetArrayLength());
    }

    [Fact]
    public async Task Upload_List_Delete_Lifecycle()
    {
        var bytes = new byte[1024];
        RandomNumberGenerator.Fill(bytes);

        using var up = await AuthAsync(HttpMethod.Post, "/api/updates", Upload("linux", Build, bytes, "idnet-desktop.bin"));
        Assert.Equal(HttpStatusCode.Created, up.StatusCode);
        var body = await up.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        var info = doc.RootElement.GetProperty("update");
        var id = info.GetProperty("id").GetString()!;
        Assert.Equal(Build, info.GetProperty("version").GetString());
        Assert.Equal(bytes.Length, info.GetProperty("size").GetInt64());
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), info.GetProperty("sha256").GetString());

        using var list = await AuthAsync(HttpMethod.Get, "/api/updates");
        var listBody = await list.Content.ReadAsStringAsync();
        Assert.Contains(id, listBody);

        using var del = await AuthAsync(HttpMethod.Delete, $"/api/updates/{id}");
        Assert.Equal(HttpStatusCode.NoContent, del.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await AuthAsync(HttpMethod.Delete, $"/api/updates/{id}")).StatusCode);
    }

    [Theory]
    [InlineData("solaris", Build, "bad platform")]
    [InlineData("linux", "bad; version", "bad version")]
    public async Task Upload_Validation_Errors_Are_400(string platform, string version, string _)
    {
        using var res = await AuthAsync(HttpMethod.Post, "/api/updates", Upload(platform, version, [1, 2, 3], "x.bin"));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        var msg = await res.Content.ReadAsStringAsync();
        Assert.Contains("error", msg);
    }

    [Fact]
    public async Task Upload_Without_File_Is_400()
    {
        var form = new MultipartFormDataContent();
        form.Add(new StringContent("linux"), "platform");
        form.Add(new StringContent(Build), "version");
        using var res = await AuthAsync(HttpMethod.Post, "/api/updates", form);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Upload_Duplicate_Platform_Version_Is_400()
    {
        using var first = await AuthAsync(HttpMethod.Post, "/api/updates", Upload("darwin", "9.9.9", [1, 2, 3], "x.dmg"));
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        using var second = await AuthAsync(HttpMethod.Post, "/api/updates", Upload("darwin", "9.9.9", [4, 5, 6], "y.dmg"));
        Assert.Equal(HttpStatusCode.BadRequest, second.StatusCode);
    }
}
