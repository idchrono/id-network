using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using IdNet.Core.Coordination;
using IdNet.Server;
using IdNet.Server.Backup;
using IdNet.Server.Maintenance;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>The /api/temp surface on the server (spec #237 S4) over real HTTP: the junk-only staging rules (a stale
/// unregistered <c>.staging-*</c> is listed with its recursive bytes and removed; a registered one — the live set from
/// <c>_staged</c> — and a young one are invisible to both passes), the backup-<c>.part</c> and <c>*.tmp</c> windows,
/// the never-touched published dir + <c>bundle-extract/</c>, the 401/503 posture shared with /api/backups, and the
/// LIVE #236 runtime the card follows (a disable hides the staging row, an enable + dir switch moves it). The wire is
/// byte-identical to the client's S3 shape — both render the one kit panel.</summary>
public class ServerTempWebApiTests
{
    private const string Token = "server-temp-web-test-token";
    private const string StaleStamp = "2030.01.01.000000"; // a future-shaped but valid release stamp — staging names never need to be past

    private sealed class Harness : IAsyncDisposable
    {
        public readonly string Root;
        public readonly string DataDir;
        public readonly string DlDir;
        public readonly DownloadsRuntime Runtime;
        public readonly BackupService Backups;
        private readonly WebServer _web;

        public HttpClient Http { get; }

        public Harness(bool wireTemp = true)
        {
            Root = Path.Combine(Path.GetTempPath(), $"idnet-tempweb-{Guid.NewGuid():N}");
            DataDir = Path.Combine(Root, "data");
            DlDir = Path.Combine(Root, "dl");
            Directory.CreateDirectory(DataDir);
            Directory.CreateDirectory(DlDir);
            File.WriteAllText(Path.Combine(DataDir, "networks.json"), """{"networks":[]}""");
            Runtime = new DownloadsRuntime(DlDir, DataDir);
            Runtime.Enable(); // mints the dev key in the temp data dir — the same publisher lineage Program wires
            Backups = new BackupService(DataDir);
            _web = new WebServer(new WebOptions(
                0, Token, new InMemoryNetworkRegistry(), new StubClientAdmin(),
                Backups: Backups,
                Temp: wireTemp ? new TempFilesService(DataDir, Runtime, Backups) : null));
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
            Runtime.Dispose();
            try { Directory.Delete(Root, recursive: true); } catch (IOException) { }
        }
    }

    private static void MakeStagingDir(string dlDir, string suffix, int bytes, TimeSpan age)
    {
        var dir = Path.Combine(dlDir, ".staging-" + suffix);
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "artifact.part-body"), new byte[bytes]);
        Directory.SetLastWriteTimeUtc(dir, DateTime.UtcNow - age); // the scan measures the DIR's write time
    }

    [Fact]
    public async Task Stale_Unregistered_Staging_Is_Listed_With_Size_And_Clean_Removes_It()
    {
        await using var h = new Harness();
        MakeStagingDir(h.DlDir, StaleStamp, 1234, TimeSpan.FromHours(1)); // 1 h old, no _staged record → debris

        var (status, report) = await h.CallAsync(HttpMethod.Get, "/api/temp");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(1234, report.GetProperty("totalBytes").GetInt64());
        Assert.Equal(1, report.GetProperty("totalCount").GetInt32());
        var row = Assert.Single(report.GetProperty("items").EnumerateArray());
        Assert.Equal("release-staging", row.GetProperty("id").GetString());
        Assert.Equal(h.DlDir, row.GetProperty("root").GetString());
        Assert.Equal(1234, row.GetProperty("bytes").GetInt64()); // RECURSIVE: the byte lives inside the dir
        Assert.Equal(1, row.GetProperty("count").GetInt32());

        var (cleanStatus, clean) = await h.CallAsync(HttpMethod.Post, "/api/temp/clean");
        Assert.Equal(HttpStatusCode.OK, cleanStatus);
        Assert.Equal(1234, clean.GetProperty("freedBytes").GetInt64());
        Assert.Equal(1, clean.GetProperty("removed").GetInt32());
        Assert.Empty(clean.GetProperty("failed").EnumerateArray());
        Assert.False(Directory.Exists(Path.Combine(h.DlDir, ".staging-" + StaleStamp)));

        var (_, again) = await h.CallAsync(HttpMethod.Get, "/api/temp");
        Assert.Equal(0, again.GetProperty("totalBytes").GetInt64());
        Assert.Equal(0, again.GetProperty("totalCount").GetInt64());
        Assert.Empty(again.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task Registered_And_Recent_Staging_Are_Neither_Listed_Nor_Removed()
    {
        await using var h = new Harness();
        var publisher = h.Runtime.Publisher!;
        publisher.Stage(StaleStamp, "idnet-server-linux-x64", new MemoryStream(new byte[5000])); // registered — a promised publish retry
        Directory.SetLastWriteTimeUtc(Path.Combine(h.DlDir, ".staging-" + StaleStamp), DateTime.UtcNow - TimeSpan.FromHours(1)); // aged: only the live set saves it now
        MakeStagingDir(h.DlDir, "2030.01.02.000000", 700, TimeSpan.FromSeconds(30)); // young — may still be streaming

        var (_, report) = await h.CallAsync(HttpMethod.Get, "/api/temp");
        Assert.Equal(0, report.GetProperty("totalBytes").GetInt64());
        Assert.Empty(report.GetProperty("items").EnumerateArray());

        var (_, clean) = await h.CallAsync(HttpMethod.Post, "/api/temp/clean");
        Assert.Equal(0, clean.GetProperty("removed").GetInt32());
        Assert.True(Directory.Exists(Path.Combine(h.DlDir, ".staging-" + StaleStamp)), "the registered staging dir must survive a clean");
        Assert.True(Directory.Exists(Path.Combine(h.DlDir, ".staging-2030.01.02.000000")), "a 30 s-old staging dir must survive a clean");
    }

    [Fact]
    public async Task InFlight_Staging_Is_Neither_Listed_Nor_Removed()
    {
        // The writer's other half of the live set (spec #236 review, #237 S4): a Stage body still streaming owns its
        // .staging dir the same way Delete's 409 refuses it — and a streaming upload does NOT advance the dir's own
        // mtime, so the first artifact upload of a stamp older than the 10-min window must be invisible to the card
        // through the _activeWrites live set alone, never through the stale window.
        await using var h = new Harness();
        var publisher = h.Runtime.Publisher!;
        using var body = new GatedUploadStream(new byte[4096]);
        var upload = Task.Run(() => publisher.Stage(StaleStamp, "idnet-server-linux-x64", body));
        var stagingDir = Path.Combine(h.DlDir, ".staging-" + StaleStamp);
        Assert.True(WaitUntil(() => File.Exists(Path.Combine(stagingDir, "idnet-server-linux-x64")), 10_000), "the upload never opened its staging file");
        Directory.SetLastWriteTimeUtc(stagingDir, DateTime.UtcNow - TimeSpan.FromHours(1)); // aged past the window — only the active-write live set saves it now

        var (_, report) = await h.CallAsync(HttpMethod.Get, "/api/temp");
        Assert.Equal(0, report.GetProperty("totalBytes").GetInt64());
        Assert.Empty(report.GetProperty("items").EnumerateArray());

        var (_, clean) = await h.CallAsync(HttpMethod.Post, "/api/temp/clean");
        Assert.Equal(0, clean.GetProperty("removed").GetInt32());
        Assert.True(Directory.Exists(stagingDir), "an in-flight staging dir must survive a clean");

        body.Release.Set();
        await upload.WaitAsync(TimeSpan.FromSeconds(10)); // same bounded wait, awaited (xUnit1031): the refused write completes its integrity record
    }

    [Fact]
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
        File.WriteAllBytes(Path.Combine(h.DlDir, "manifest.json.tmp"), new byte[50]);
        File.SetLastWriteTimeUtc(Path.Combine(h.DlDir, "manifest.json.tmp"), DateTime.UtcNow - TimeSpan.FromMinutes(10));

        // Never-debris: bundle-extract/ (runtime cache) and a published version dir — the card must not even see them.
        Directory.CreateDirectory(Path.Combine(h.DlDir, "bundle-extract"));
        File.WriteAllText(Path.Combine(h.DlDir, "bundle-extract", "cache.bin"), "cached");
        var published = Path.Combine(h.DlDir, "2029.12.31.235959");
        Directory.CreateDirectory(published);
        File.WriteAllText(Path.Combine(published, "manifest.json"), "{}");

        var (_, report) = await h.CallAsync(HttpMethod.Get, "/api/temp");
        var rows = report.GetProperty("items").EnumerateArray()
            .ToDictionary(i => i.GetProperty("id").GetString()!, i => (Bytes: i.GetProperty("bytes").GetInt64(), Count: i.GetProperty("count").GetInt32()));
        Assert.Equal(4096, rows["backup-part"].Bytes);
        Assert.Equal(1, rows["backup-part"].Count);
        Assert.Equal(30, rows["data-tmp"].Bytes);
        Assert.Equal(1, rows["data-tmp"].Count);
        Assert.Equal(50, rows["downloads-tmp"].Bytes);
        Assert.Equal(1, rows["downloads-tmp"].Count);

        var (_, clean) = await h.CallAsync(HttpMethod.Post, "/api/temp/clean");
        Assert.Equal(4096 + 30 + 50, clean.GetProperty("freedBytes").GetInt64());
        Assert.Equal(3, clean.GetProperty("removed").GetInt32());
        Assert.False(File.Exists(Path.Combine(backupDir, "idnet-backup-2026.tar.gz.part")));
        Assert.True(File.Exists(Path.Combine(backupDir, "idnet-backup-now.tar.gz.part")), "a seconds-old .part must survive");
        Assert.False(File.Exists(Path.Combine(h.DataDir, "clients.json.tmp")));
        Assert.True(File.Exists(Path.Combine(h.DataDir, "settings.json.tmp")), "a fresh .tmp must survive");
        Assert.False(File.Exists(Path.Combine(h.DlDir, "manifest.json.tmp")));
        Assert.True(Directory.Exists(Path.Combine(h.DlDir, "bundle-extract")), "bundle-extract is never the card's");
        Assert.True(File.Exists(Path.Combine(published, "manifest.json")), "published dirs are never the card's");

        var (_, again) = await h.CallAsync(HttpMethod.Get, "/api/temp");
        Assert.Equal(0, again.GetProperty("totalCount").GetInt32());
    }

    [Fact]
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

    [Fact]
    public async Task Staging_Row_Follows_The_Live_Runtime_Disable_Enable_And_Dir_Switch()
    {
        await using var h = new Harness();
        MakeStagingDir(h.DlDir, StaleStamp, 800, TimeSpan.FromHours(1));

        var (_, on) = await h.CallAsync(HttpMethod.Get, "/api/temp");
        Assert.Contains(on.GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetString() == "release-staging");

        h.Runtime.Disable(); // the publisher retires — the staging class disappears with it (nothing can name the live set)
        var (_, off) = await h.CallAsync(HttpMethod.Get, "/api/temp");
        Assert.DoesNotContain(off.GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetString() == "release-staging");
        var (_, clean) = await h.CallAsync(HttpMethod.Post, "/api/temp/clean");
        Assert.Equal(0, clean.GetProperty("removed").GetInt32());
        Assert.True(Directory.Exists(Path.Combine(h.DlDir, ".staging-" + StaleStamp)), "disabled downloads must not make the card delete staging bytes");

        var other = Path.Combine(h.Root, "dl2");
        h.Runtime.Enable();
        h.Runtime.SetDir(other); // the runtime moves; the card follows without a restart
        MakeStagingDir(other, "2030.01.03.000000", 300, TimeSpan.FromHours(1));
        var (_, moved) = await h.CallAsync(HttpMethod.Get, "/api/temp");
        var row = Assert.Single(moved.GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetString() == "release-staging");
        Assert.Equal(other, row.GetProperty("root").GetString());
        Assert.Equal(300, row.GetProperty("bytes").GetInt64());
    }

    private static bool WaitUntil(Func<bool> condition, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition())
            {
                return true;
            }

            Thread.Sleep(25);
        }

        return false;
    }

    /// <summary>An upload body that parks inside <see cref="Read"/> until released — the deterministic mid-stream upload
    /// shape the temp card must not touch (the production one is just a slow artifact PUT; the ReleasePublisherTests
    /// gate of the same name, reused for the /api/temp route).</summary>
    private sealed class GatedUploadStream(byte[] data) : Stream
    {
        private int _pos;

        public ManualResetEventSlim Release { get; } = new(false);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.LongLength;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (!Release.Wait(TimeSpan.FromSeconds(10)))
            {
                throw new TimeoutException("upload gate never released");
            }

            var n = Math.Min(count, data.Length - _pos);
            Array.Copy(data, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class StubClientAdmin : IClientAdmin
    {
        public ClientConfig CreateClient(string name, string serverHost) => throw new NotSupportedException();
        public IReadOnlyList<ClientRecord> GetClients() => [];
        public bool RevokeClient(string clientId) => false;
    }
}
