using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using IdNet.Core.Coordination;
using IdNet.Server;
using IdNet.Server.Backup;
using IdNet.Server.Maintenance;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>The /api/temp surface on the server (spec #237 S4) over real HTTP: the backup-<c>.part</c> and data-dir
/// <c>*.tmp</c> windows, the 401/503 posture shared with /api/backups, and (spec #461) no release-hosting rows any more —
/// the server keeps no downloads dir, so a leftover <c>.staging-*</c> or <c>manifest.json.tmp</c> from an older build is
/// never the card's. The wire is byte-identical to the client's S3 shape — both render the one kit panel.</summary>
public class ServerTempWebApiTests
{
    private const string Token = "server-temp-web-test-token";

    private sealed class Harness : IAsyncDisposable
    {
        public readonly string Root;
        public readonly string DataDir;
        public readonly BackupService Backups;
        private readonly WebServer _web;

        public HttpClient Http { get; }

        public Harness(bool wireTemp = true)
        {
            Root = Path.Combine(Path.GetTempPath(), $"idnet-tempweb-{Guid.NewGuid():N}");
            DataDir = Path.Combine(Root, "data");
            Directory.CreateDirectory(DataDir);
            File.WriteAllText(Path.Combine(DataDir, "networks.json"), """{"networks":[]}""");
            Backups = new BackupService(DataDir);
            _web = new WebServer(new WebOptions(
                0, Token, new InMemoryNetworkRegistry(), new StubClientAdmin(),
                Backups: Backups,
                Temp: wireTemp ? new TempFilesService(DataDir, Backups) : null));
            _web.Start();
            Http = new HttpClient { BaseAddress = new Uri(_web.BaseUrl), Timeout = TimeSpan.FromSeconds(30) };
        }

        public HttpRequestMessage Req(HttpMethod method, string path, bool auth = true) => new(method, path)
        {
            Headers = { Authorization = auth ? new AuthenticationHeaderValue("Bearer", Token) : null },
        };

        public async Task<(HttpStatusCode Status, JsonElement Body)> CallAsync(HttpMethod method, string path, bool auth = true)
        {
            using var res = await Http.SendAsync(Req(method, path, auth));
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            return (res.StatusCode, doc.RootElement.Clone());
        }

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await _web.DisposeAsync();
            try { Directory.Delete(Root, recursive: true); } catch (IOException) { }
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Backup_Part_And_Tmp_Windows_Clean_The_Cold_And_Leave_The_Live()
    {
        await using var h = new Harness();
        var backupDir = h.Backups.BackupDirectory;
        File.WriteAllBytes(Path.Combine(backupDir, "idnet-backup-2026.tar.gz.part"), new byte[4096]);
        File.SetLastWriteTimeUtc(Path.Combine(backupDir, "idnet-backup-2026.tar.gz.part"), DateTime.UtcNow - TimeSpan.FromHours(1)); // a crash survivor
        File.WriteAllBytes(Path.Combine(backupDir, "idnet-backup-now.tar.gz.part"), new byte[10]); // seconds old — could be the stream in flight
        File.WriteAllBytes(Path.Combine(h.DataDir, "clients.json.tmp"), new byte[30]);
        File.SetLastWriteTimeUtc(Path.Combine(h.DataDir, "clients.json.tmp"), DateTime.UtcNow - TimeSpan.FromMinutes(10));
        File.WriteAllBytes(Path.Combine(h.DataDir, "settings.json.tmp"), new byte[7]); // fresh atomic-save sibling

        var (_, report) = await h.CallAsync(HttpMethod.Get, "/api/temp");
        var rows = report.GetProperty("items").EnumerateArray()
            .ToDictionary(i => i.GetProperty("id").GetString()!, i => (Bytes: i.GetProperty("bytes").GetInt64(), Count: i.GetProperty("count").GetInt32()));
        Assert.Equal(4096, rows["backup-part"].Bytes);
        Assert.Equal(1, rows["backup-part"].Count);
        Assert.Equal(30, rows["data-tmp"].Bytes);
        Assert.Equal(1, rows["data-tmp"].Count);

        var (_, clean) = await h.CallAsync(HttpMethod.Post, "/api/temp/clean");
        Assert.Equal(4096 + 30, clean.GetProperty("freedBytes").GetInt64());
        Assert.Equal(2, clean.GetProperty("removed").GetInt32());
        Assert.False(File.Exists(Path.Combine(backupDir, "idnet-backup-2026.tar.gz.part")));
        Assert.True(File.Exists(Path.Combine(backupDir, "idnet-backup-now.tar.gz.part")), "a seconds-old .part must survive");
        Assert.False(File.Exists(Path.Combine(h.DataDir, "clients.json.tmp")));
        Assert.True(File.Exists(Path.Combine(h.DataDir, "settings.json.tmp")), "a fresh .tmp must survive");

        var (_, again) = await h.CallAsync(HttpMethod.Get, "/api/temp");
        Assert.Equal(0, again.GetProperty("totalCount").GetInt32());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Release_Hosting_Leftovers_Are_Never_Listed_Or_Removed()
    {
        // Spec #461: the server keeps no downloads dir — an older build's staging dir or manifest temp under the data
        // dir's neighbourhood is neither a row nor a clean target (existing data is never deleted by the upgrade).
        await using var h = new Harness();
        var oldDl = Path.Combine(h.Root, "dl");
        var staging = Path.Combine(oldDl, ".staging-2030.01.01.000000");
        Directory.CreateDirectory(staging);
        File.WriteAllBytes(Path.Combine(staging, "artifact"), new byte[1234]);
        Directory.SetLastWriteTimeUtc(staging, DateTime.UtcNow - TimeSpan.FromHours(1));
        File.WriteAllBytes(Path.Combine(oldDl, "manifest.json.tmp"), new byte[50]);
        File.SetLastWriteTimeUtc(Path.Combine(oldDl, "manifest.json.tmp"), DateTime.UtcNow - TimeSpan.FromMinutes(10));

        var (_, report) = await h.CallAsync(HttpMethod.Get, "/api/temp");
        var ids = report.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()).ToList();
        Assert.DoesNotContain("release-staging", ids);
        Assert.DoesNotContain("downloads-tmp", ids);

        var (_, clean) = await h.CallAsync(HttpMethod.Post, "/api/temp/clean");
        Assert.Equal(0, clean.GetProperty("removed").GetInt32());
        Assert.True(Directory.Exists(staging));
        Assert.True(File.Exists(Path.Combine(oldDl, "manifest.json.tmp")));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Routes_Are_401_Without_The_Token_And_503_Without_The_Service()
    {
        await using var h = new Harness();
        var (getNoAuth, _) = await h.CallAsync(HttpMethod.Get, "/api/temp", auth: false);
        Assert.Equal(HttpStatusCode.Unauthorized, getNoAuth);
        var (postNoAuth, _) = await h.CallAsync(HttpMethod.Post, "/api/temp/clean", auth: false);
        Assert.Equal(HttpStatusCode.Unauthorized, postNoAuth);

        await using var bare = new Harness(wireTemp: false);
        var (getStatus, getBody) = await bare.CallAsync(HttpMethod.Get, "/api/temp");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, getStatus);
        Assert.Contains("not wired", getBody.GetProperty("error").GetString());
        var (postStatus, _) = await bare.CallAsync(HttpMethod.Post, "/api/temp/clean");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, postStatus);
    }

    private sealed class StubClientAdmin : IClientAdmin
    {
        public ClientConfig CreateClient(string name, string serverHost) => throw new NotSupportedException();
        public IReadOnlyList<ClientRecord> GetClients() => [];
        public bool RevokeClient(string clientId) => false;
    }
}
