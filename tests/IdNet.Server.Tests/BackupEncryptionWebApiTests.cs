using System.Net;
using System.Text;
using System.Text.Json;
using IdNet.Core.Coordination;
using IdNet.Server.Backup;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #638 over real HTTP: the encryption block of GET/PATCH /api/backups (the config's opt-in
/// setting), the pinned iteration floor (a below-floor PATCH is a 400 that leaves backups.json untouched), the
/// create request's passphrase field (201 with a sealed .idnetenc archive, served back as octet-stream), the
/// missing-passphrase 400, and the opt-in semantics (a passphrase while encryption is off is inert). The
/// plaintext download route keeps answering application/gzip — pinned by the untouched BackupWebApiTests.</summary>
public class BackupEncryptionWebApiTests : IAsyncLifetime
{
    private const string Token = "backups-encryption-web-test-token";

    private readonly InMemoryNetworkRegistry _registry = new();
    private readonly StubClientAdmin _clients = new();
    private string _dataDir = null!;
    private BackupService _svc = null!;
    private WebServer _web = null!;
    private HttpClient _http = null!;

    public ValueTask InitializeAsync()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), $"idnet-bkencweb-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataDir);
        File.WriteAllText(Path.Combine(_dataDir, "networks.json"), """{"networks":[]}""");
        _svc = new BackupService(_dataDir, passphraseProvider: () => null); // encryption off by default — the env is never a source here
        _web = new WebServer(new WebOptions(0, Token, _registry, _clients, Backups: _svc));
        _web.Start();
        _http = new HttpClient { BaseAddress = new Uri(_web.BaseUrl), Timeout = TimeSpan.FromSeconds(60) };
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _web.DisposeAsync();
        try { Directory.Delete(_dataDir, recursive: true); } catch { }
    }

    private HttpRequestMessage Req(HttpMethod m, string path, string? json = null) =>
        new(m, path)
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
            Content = json is null ? null : new StringContent(json, Encoding.UTF8, "application/json"),
        };

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Get_Answers_The_Encryption_Config_And_A_Patch_Persists_It()
    {
        using var get = await _http.SendAsync(Req(HttpMethod.Get, "/api/backups"));
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        var enc = JsonDocument.Parse(await get.Content.ReadAsStringAsync()).RootElement.GetProperty("config").GetProperty("encryption");
        Assert.False(enc.GetProperty("enabled").GetBoolean()); // the default: off
        Assert.Equal(600_000, enc.GetProperty("iterations").GetInt32());

        // a partial encryption patch keeps the other half — enabled flips, iterations stay at the floor
        using var on = await _http.SendAsync(Req(HttpMethod.Patch, "/api/backups/config", """{"encryption":{"enabled":true}}"""));
        Assert.Equal(HttpStatusCode.OK, on.StatusCode);
        var cfg = JsonDocument.Parse(await on.Content.ReadAsStringAsync()).RootElement.GetProperty("config").GetProperty("encryption");
        Assert.True(cfg.GetProperty("enabled").GetBoolean());
        Assert.Equal(600_000, cfg.GetProperty("iterations").GetInt32());

        // …and it is persisted: a fresh service on the same data dir reads it back
        Assert.True(new BackupService(_dataDir, passphraseProvider: () => null).Config.Encryption.Enabled);

        using var it = await _http.SendAsync(Req(HttpMethod.Patch, "/api/backups/config", """{"encryption":{"iterations":700000}}"""));
        Assert.Equal(HttpStatusCode.OK, it.StatusCode);
        cfg = JsonDocument.Parse(await it.Content.ReadAsStringAsync()).RootElement.GetProperty("config").GetProperty("encryption");
        Assert.True(cfg.GetProperty("enabled").GetBoolean()); // the partial kept the flip
        Assert.Equal(700_000, cfg.GetProperty("iterations").GetInt32());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Patch_Config_Below_The_Iteration_Floor_Is_400_And_Leaves_The_Store_Untouched()
    {
        // spec #638 AC: the config refuses < 600 000 (the OWASP 2023 PBKDF2-HMAC-SHA256 floor) with a 400 —
        // the settings route refuses, the store untouched.
        var manifest = Path.Combine(_dataDir, "backups.json");
        var before = File.ReadAllBytes(manifest);
        foreach (var body in new[] { """{"encryption":{"enabled":true,"iterations":599999}}""", """{"encryption":{"iterations":1}}""", """{"encryption":{"iterations":0}}""", """{"encryption":{"iterations":-5}}""" })
        {
            using var res = await _http.SendAsync(Req(HttpMethod.Patch, "/api/backups/config", body));
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            var err = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString();
            Assert.Contains("600000", err!, StringComparison.Ordinal); // the floor is named in the reason
            Assert.Equal(before, File.ReadAllBytes(manifest)); // the refused PATCH wrote nothing — enabled included
        }

        // the floor itself passes
        using var ok = await _http.SendAsync(Req(HttpMethod.Patch, "/api/backups/config", """{"encryption":{"enabled":true,"iterations":600000}}"""));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Post_With_Encryption_On_And_No_Passphrase_Is_400_And_Writes_Nothing()
    {
        // a service whose env seam is null too: neither channel carries a passphrase
        var svc = new BackupService(_dataDir, passphraseProvider: () => null);
        svc.UpdateConfig(encryption: new BackupEncryptionPatch(true, null));
        var web = new WebServer(new WebOptions(0, Token, _registry, _clients, Backups: svc));
        web.Start();
        using var http = new HttpClient { BaseAddress = new Uri(web.BaseUrl), Timeout = TimeSpan.FromSeconds(60) };
        try
        {
            using var bare = await http.SendAsync(Req(HttpMethod.Post, "/api/backups"));
            Assert.Equal(HttpStatusCode.BadRequest, bare.StatusCode);
            var err = JsonDocument.Parse(await bare.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString();
            Assert.Contains("passphrase", err!, StringComparison.Ordinal);
            Assert.Contains(BackupService.PassphraseEnvVar, err!, StringComparison.Ordinal); // the refusal names the env seam

            // a malformed body reads as "no passphrase" — the same 400, never a 500
            using var malformed = await http.SendAsync(Req(HttpMethod.Post, "/api/backups", "not-json"));
            Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);

            Assert.Empty(Directory.EnumerateFiles(svc.BackupDirectory)); // no archive, no .part — nothing was written
            Assert.Empty(svc.List());
        }
        finally { await web.DisposeAsync(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Post_With_A_Passphrase_Field_Creates_The_Sealed_Archive_201_And_The_Download_Serves_It()
    {
        var svc = new BackupService(_dataDir, passphraseProvider: () => null);
        svc.UpdateConfig(encryption: new BackupEncryptionPatch(true, null));
        var web = new WebServer(new WebOptions(0, Token, _registry, _clients, Backups: svc));
        web.Start();
        using var http = new HttpClient { BaseAddress = new Uri(web.BaseUrl), Timeout = TimeSpan.FromSeconds(60) };
        try
        {
            using var res = await http.SendAsync(Req(HttpMethod.Post, "/api/backups", """{"passphrase":"web-field-passphrase-638"}"""));
            Assert.Equal(HttpStatusCode.Created, res.StatusCode);
            var b = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("backup");
            var fileName = b.GetProperty("fileName").GetString()!;
            Assert.EndsWith(".tar.gz.idnetenc", fileName);
            Assert.True(b.GetProperty("encrypted").GetBoolean()); // the row records the format
            Assert.True(b.GetProperty("sizeBytes").GetInt64() > 0);

            // the manifest sha-256 is the sealed file's actual hash (the tee sees the ciphertext)
            var path = Path.Combine(svc.BackupDirectory, fileName);
            var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
            Assert.Equal(sha, b.GetProperty("sha256").GetString());

            // the download route serves whatever the archive is: octet-stream for the sealed format, the
            // file's bytes verbatim, still Bearer-gated + no-store
            using var dl = await http.SendAsync(Req(HttpMethod.Get, $"/api/backups/{fileName}"));
            Assert.Equal(HttpStatusCode.OK, dl.StatusCode);
            Assert.Equal("application/octet-stream", dl.Content.Headers.ContentType!.MediaType);
            Assert.Equal($"attachment; filename=\"{fileName}\"", dl.Content.Headers.ContentDisposition!.ToString());
            Assert.Equal("no-store", dl.Headers.CacheControl!.ToString());
            Assert.Equal(File.ReadAllBytes(path), await dl.Content.ReadAsByteArrayAsync());

            // and the list answers it back
            using var list = await http.SendAsync(Req(HttpMethod.Get, "/api/backups"));
            var row = JsonDocument.Parse(await list.Content.ReadAsStringAsync()).RootElement.GetProperty("backups").EnumerateArray().Single();
            Assert.Equal(fileName, row.GetProperty("fileName").GetString());
            Assert.True(row.GetProperty("encrypted").GetBoolean());
        }
        finally { await web.DisposeAsync(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Post_A_Passphrase_Field_While_Encryption_Off_Is_Inert()
    {
        // opt-in: the field rides the request, but with encryption off the archive stays today's plaintext
        using var res = await _http.SendAsync(Req(HttpMethod.Post, "/api/backups", """{"passphrase":"inert-passphrase-638"}"""));
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var b = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("backup");
        var fileName = b.GetProperty("fileName").GetString()!;
        Assert.EndsWith(".tar.gz", fileName);
        Assert.False(fileName.EndsWith(EncryptedBackupArchive.FileSuffix, StringComparison.Ordinal));
        Assert.False(b.GetProperty("encrypted").GetBoolean());
    }

    // Stubs: the backups tests only need the registry for auth plumbing; the admin surfaces are never hit.
    private sealed class StubClientAdmin : IClientAdmin
    {
        public ClientConfig CreateClient(string name, string serverHost) => throw new NotSupportedException();
        public IReadOnlyList<ClientRecord> GetClients() => [];
        public bool RevokeClient(string clientId) => false;
    }
}
