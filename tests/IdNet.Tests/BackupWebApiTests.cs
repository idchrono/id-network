using System.Net;
using System.Text;
using IdNet.Core.Coordination;
using System.Text.Json;
using IdNet.Server.Backup;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>The /api/backups* surface (plan container-deploy) over real HTTP, against a real
/// <see cref="BackupService"/> in a temp data dir: response shapes, validation 400s, create-now
/// 201 / 409 (gated run), the download (bytes + Content-Disposition + no-store + the ?token= link
/// form), traversal refusal, delete 204/404, the 503 not-wired convention, and the SSE `backup`
/// event bridge.</summary>
public class BackupWebApiTests : IAsyncLifetime
{
    private const string Token = "backups-web-test-token";

    private readonly InMemoryNetworkRegistry _registry = new();
    private readonly StubAdmin _admin = new();
    private readonly StubClientAdmin _clients = new();
    private string _dataDir = null!;
    private BackupService _svc = null!;
    private WebServer _web = null!;
    private HttpClient _http = null!;

    public Task InitializeAsync()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), $"idnet-backupweb-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataDir);
        File.WriteAllText(Path.Combine(_dataDir, "networks.json"), """{"networks":[]}""");
        _registry.AddNetwork(new NetworkInfo(NetworkInfo.DefaultNetworkId, "Default", "100.64.0.0/16"));
        _svc = new BackupService(_dataDir);
        _web = new WebServer(new WebOptions(0, Token, _registry, _admin, _clients, Backups: _svc));
        _web.Start();
        _http = new HttpClient { BaseAddress = new Uri(_web.BaseUrl), Timeout = TimeSpan.FromSeconds(30) };
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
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

    private async Task<JsonElement> GetJsonAsync(string path)
    {
        using var res = await _http.SendAsync(Req(HttpMethod.Get, path));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    /// <summary>Creates one archive through the service and returns its row (the HTTP create tests
    /// start from a known archive instead of racing their own POST).</summary>
    private Task<BackupInfo> CreateViaServiceAsync() => _svc.CreateAsync();

    [Fact]
    public async Task Get_Without_A_Token_Is_401()
    {
        using var res = await _http.GetAsync("/api/backups");
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task Routes_Are_503_When_The_Service_Is_Not_Wired()
    {
        var bare = new WebServer(new WebOptions(0, Token, _registry, _admin, _clients));
        bare.Start();
        using var http = new HttpClient { BaseAddress = new Uri(bare.BaseUrl), Timeout = TimeSpan.FromSeconds(10) };
        try
        {
            var reqs = new[]
            {
                (HttpMethod.Get, "/api/backups"),
                (HttpMethod.Patch, "/api/backups/config"),
                (HttpMethod.Post, "/api/backups"),
                (HttpMethod.Get, "/api/backups/idnet-backup-x.tar.gz"),
                (HttpMethod.Delete, "/api/backups/idnet-backup-x.tar.gz"),
            };
            foreach (var (m, p) in reqs)
            {
                using var res = await http.SendAsync(Req(m, p));
                Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
            }
        }
        finally { await bare.DisposeAsync(); }
    }

    [Fact]
    public async Task Get_Returns_The_Default_Config_And_An_Empty_List()
    {
        var d = await GetJsonAsync("/api/backups");
        var c = d.GetProperty("config");
        Assert.True(c.GetProperty("enabled").GetBoolean());
        Assert.Equal(24, c.GetProperty("intervalHours").GetInt32());
        Assert.Equal(14, c.GetProperty("keep").GetInt32());
        Assert.Equal("", c.GetProperty("directory").GetString());
        Assert.False(d.GetProperty("running").GetBoolean());
        Assert.Empty(d.GetProperty("backups").EnumerateArray());
    }

    [Fact]
    public async Task Patch_Config_Saves_And_Validates_The_Bounds()
    {
        // a partial update keeps the other values
        using (var ok = await _http.SendAsync(Req(HttpMethod.Patch, "/api/backups/config", """{"keep":3}""")))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            var c = JsonDocument.Parse(await ok.Content.ReadAsStringAsync()).RootElement.GetProperty("config");
            Assert.Equal(3, c.GetProperty("keep").GetInt32());
            Assert.Equal(24, c.GetProperty("intervalHours").GetInt32());
            Assert.True(c.GetProperty("enabled").GetBoolean());
        }
        // and it is persisted: a fresh service on the same data dir reads it back
        var reloaded = new BackupService(_dataDir);
        Assert.Equal(3, reloaded.Config.Keep);

        await Assert400Async("""{"intervalHours":0}""");
        await Assert400Async("""{"intervalHours":8761}""");
        await Assert400Async("""{"keep":0}""");
        await Assert400Async("""{"keep":101}""");
        await Assert400Async("""{"directory":"relative/dir"}""");
    }

    private async Task Assert400Async(string body)
    {
        using var res = await _http.SendAsync(Req(HttpMethod.Patch, "/api/backups/config", body));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        var err = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString();
        Assert.False(string.IsNullOrEmpty(err), "the 400 carries the reason");
    }

    [Fact]
    public async Task Post_Creates_An_Archive_201_And_It_Appears_In_The_List()
    {
        using var res = await _http.SendAsync(Req(HttpMethod.Post, "/api/backups"));
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var b = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("backup");
        var fileName = b.GetProperty("fileName").GetString()!;
        Assert.StartsWith(BackupService.DefaultFileNamePrefix, fileName);

        // the file is on disk, and the list + its sha agree with it
        Assert.True(File.Exists(Path.Combine(_svc.BackupDirectory, fileName)));
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            File.ReadAllBytes(Path.Combine(_svc.BackupDirectory, fileName)))).ToLowerInvariant();
        Assert.Equal(sha, b.GetProperty("sha256").GetString());
        Assert.True(b.GetProperty("sizeBytes").GetInt64() > 0);

        var d = await GetJsonAsync("/api/backups");
        var rows = d.GetProperty("backups").EnumerateArray().Select(r => r.GetProperty("fileName").GetString()!).ToArray();
        Assert.Equal([fileName], rows);
    }

    /// <summary>A backup whose run the test parks (and releases) — the single-flight 409, observed
    /// through the HTTP surface rather than a 1.5 GB artifact.</summary>
    private sealed class GatedBackupService : BackupService
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public GatedBackupService(string dataDir) : base(dataDir) { }
        public void Release() => _gate.TrySetResult();
        protected override async Task<BackupInfo> CreateCoreAsync(CancellationToken ct)
        {
            await _gate.Task; // parked while the single-flight slot is held
            return await base.CreateCoreAsync(ct);
        }
    }

    [Fact]
    public async Task Post_While_A_Run_Is_In_Flight_Is_409()
    {
        var gated = new GatedBackupService(_dataDir);
        var web = new WebServer(new WebOptions(0, Token, _registry, _admin, _clients, Backups: gated));
        web.Start();
        using var http = new HttpClient { BaseAddress = new Uri(web.BaseUrl), Timeout = TimeSpan.FromSeconds(30) };
        try
        {
            var first = http.SendAsync(Req(HttpMethod.Post, "/api/backups"));
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!gated.Running && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            Assert.True(gated.Running, "the gated run should be in flight");

            using var second = await http.SendAsync(Req(HttpMethod.Post, "/api/backups"));
            Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);

            gated.Release();
            using var done = await first;
            Assert.Equal(HttpStatusCode.Created, done.StatusCode);
        }
        finally { await web.DisposeAsync(); }
    }

    [Fact]
    public async Task Download_Returns_The_Archive_Bytes_And_Headers()
    {
        var info = await CreateViaServiceAsync();
        using var res = await _http.SendAsync(Req(HttpMethod.Get, $"/api/backups/{info.FileName}"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("application/gzip", res.Content.Headers.ContentType!.MediaType);
        Assert.Equal($"attachment; filename=\"{info.FileName}\"", res.Content.Headers.ContentDisposition!.ToString());
        Assert.Equal("no-store", res.Headers.CacheControl!.ToString());
        var bytes = await res.Content.ReadAsByteArrayAsync();
        Assert.Equal(File.ReadAllBytes(Path.Combine(_svc.BackupDirectory, info.FileName)), bytes);
    }

    [Fact]
    public async Task Download_Works_With_The_Query_Token_The_Download_Link_Uses()
    {
        var info = await CreateViaServiceAsync();
        using var res = await _http.GetAsync($"/api/backups/{info.FileName}?token={Token}"); // no Bearer header
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.True((await res.Content.ReadAsByteArrayAsync()).Length > 0);
    }

    [Fact]
    public async Task Download_Unknown_And_Traversal_Shaped_Names_Are_404()
    {
        using var unknown = await _http.SendAsync(Req(HttpMethod.Get, "/api/backups/idnet-backup-nope.tar.gz"));
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        using var traversal = await _http.SendAsync(Req(HttpMethod.Get, "/api/backups/..%2Fnetworks.json"));
        Assert.Equal(HttpStatusCode.NotFound, traversal.StatusCode);
        using var dotdot = await _http.SendAsync(Req(HttpMethod.Get, "/api/backups/.."));
        Assert.Equal(HttpStatusCode.NotFound, dotdot.StatusCode);
    }

    [Fact]
    public async Task Delete_Removes_The_Row_And_The_File_204_Then_404()
    {
        var info = await CreateViaServiceAsync();
        var path = Path.Combine(_svc.BackupDirectory, info.FileName);
        using var del = await _http.SendAsync(Req(HttpMethod.Delete, $"/api/backups/{info.FileName}"));
        Assert.Equal(HttpStatusCode.NoContent, del.StatusCode);
        Assert.False(File.Exists(path));
        var d = await GetJsonAsync("/api/backups");
        Assert.Empty(d.GetProperty("backups").EnumerateArray());

        using var again = await _http.SendAsync(Req(HttpMethod.Delete, $"/api/backups/{info.FileName}"));
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
    }

    [Fact]
    public async Task The_Sse_Stream_Fires_A_Backup_Event_When_A_Run_Finishes()
    {
        // open the stream first: the subscription happens before the ": connected" flush the
        // ResponseHeadersRead await observes, so the event below cannot be missed
        var res = await _http.SendAsync(Req(HttpMethod.Get, "/api/events"), HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var reader = new StreamReader(await res.Content.ReadAsStreamAsync());
        _ = _svc.CreateAsync(); // scheduled-or-manual alike fire the Completed event

        var sb = new StringBuilder();
        var got = false;
        string? line;
        while ((line = await reader.ReadLineAsync()) is not null)
        {
            sb.AppendLine(line);
            if (line == "event: backup")
            {
                continue; // its data line is the next one
            }

            if (line.StartsWith("data: ", StringComparison.Ordinal)) { got = true; break; }
        }
        Assert.True(got, "the stream should have carried a backup event:\n" + sb);
        var ev = JsonDocument.Parse(line!["data: ".Length..]).RootElement;
        Assert.Equal("completed", ev.GetProperty("status").GetString());
        Assert.StartsWith(BackupService.DefaultFileNamePrefix, ev.GetProperty("fileName").GetString());
    }

    // Stubs: the backups tests only need the registry for auth plumbing; the admin surfaces are never hit.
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
