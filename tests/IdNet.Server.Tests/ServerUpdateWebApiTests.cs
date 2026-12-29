using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IdNet.Core.Coordination;
using IdNet.Core.Updates;
using IdNet.Server.Updates;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>The /api/server/update surface (spec #461) over real HTTP against a real <see cref="ServerUpdateService"/> whose
/// feed, host conditions and shutdown are seams: the snapshot shape, check-now answering the fresh snapshot, run's 202 / 409 /
/// 502, the 401 / 503 conventions and the <c>server-update</c> SSE record — plus the release-hosting routes the spec removed,
/// which now answer 404 like any unknown path, even with a valid token.</summary>
public class ServerUpdateWebApiTests : IAsyncLifetime
{
    private const string Token = "server-update-web-test-token";
    private const string Current = "2026.01.01.000000";
    private const string Newer = "2099.12.31.235959";

    private readonly InMemoryNetworkRegistry _registry = new();
    private readonly StubClientAdmin _clients = new();
    private string _dir = null!;
    private ServerUpdateService _svc = null!;
    private WebServer _web = null!;
    private HttpClient _http = null!;
    private string? _manifest;
    private int _shutdowns;

    private string Exe => Path.Combine(_dir, "bin", "idnet-server");

    public ValueTask InitializeAsync()
    {
        _dir = Directory.CreateTempSubdirectory("idnet-server-update-web-").FullName;
        Directory.CreateDirectory(Path.Combine(_dir, "bin"));
        File.WriteAllText(Exe, "old-server");
        _svc = new ServerUpdateService(Path.Combine(_dir, "data"), Current)
        {
            RequestShutdown = () => Interlocked.Increment(ref _shutdowns),
            ShutdownDelay = TimeSpan.Zero,
            PlatformKeyProvider = () => "server-linux-x64",
            ManifestFetcher = (_, _, _) => Task.FromResult(_manifest),
            IsRootProbe = () => true,
            UserNameProvider = () => "root",
            InvocationIdProvider = () => "0123456789abcdef",
            ExecutablePathProvider = () => Exe,
            DirectoryWritableProbe = _ => true,
        };
        _web = new WebServer(new WebOptions(0, Token, _registry, _clients, ServerUpdate: _svc));
        _web.Start();
        _http = new HttpClient { BaseAddress = new Uri(_web.BaseUrl), Timeout = TimeSpan.FromSeconds(30) };
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _web.DisposeAsync();
        _svc.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp cleanup */ }
    }

    private HttpRequestMessage Req(HttpMethod m, string path, string? body = null) =>
        new(m, path)
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
            Content = body is null ? null : new StringContent(body, Encoding.UTF8, "application/json"),
        };

    private async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpMethod m, string path)
    {
        using var res = await _http.SendAsync(Req(m, path));
        var text = await res.Content.ReadAsStringAsync();
        return (res.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private static string SignedManifest(string version, string url, byte[] payload) => UpdateSigning.Sign(new DownloadsManifest
    {
        Latest = version,
        Versions =
        [
            new DownloadVersionEntry
            {
                Version = version,
                Artifacts =
                [
                    new DownloadArtifact
                    {
                        Platform = "server-linux-x64", File = "idnet-server-linux-x64", Size = payload.Length, Url = url,
                        Sha256 = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant(),
                    },
                ],
            },
        ],
    }, TestManifests.Seed).ToJson();

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Get_Answers_The_Snapshot_Shape_Before_Any_Check()
    {
        var (status, body) = await SendAsync(HttpMethod.Get, "/api/server/update");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(Current, body.GetProperty("currentVersion").GetString());
        Assert.Equal("up-to-date", body.GetProperty("state").GetString());
        Assert.True(body.GetProperty("canInstall").GetBoolean());
        foreach (var absent in new[] { "latestVersion", "version", "error", "lastCheck", "installUnavailable" })
        {
            Assert.False(body.TryGetProperty(absent, out _), $"{absent} should be omitted while null");
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Check_Runs_At_Once_And_Answers_The_Fresh_Snapshot()
    {
        _manifest = SignedManifest(Newer, "https://example.invalid/idnet-server-linux-x64", [1, 2, 3]);

        var (status, body) = await SendAsync(HttpMethod.Post, "/api/server/update/check");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("update-available", body.GetProperty("state").GetString());
        Assert.Equal(Newer, body.GetProperty("version").GetString());
        Assert.Equal(Newer, body.GetProperty("latestVersion").GetString());
        var last = body.GetProperty("lastCheck");
        Assert.Equal("ok", last.GetProperty("outcome").GetString());
        Assert.Equal(Newer, last.GetProperty("detail").GetString());
        Assert.True(last.TryGetProperty("atUtc", out _));

        _manifest = null; // the feed goes away: unreachable is silence, never an error
        var (_, again) = await SendAsync(HttpMethod.Post, "/api/server/update/check");
        Assert.Equal("unreachable", again.GetProperty("lastCheck").GetProperty("outcome").GetString());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Run_Without_An_Offer_Is_409_With_The_Reason()
    {
        var (status, body) = await SendAsync(HttpMethod.Post, "/api/server/update/run");

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("no server update available", body.GetProperty("error").GetString());
        Assert.Equal("old-server", File.ReadAllText(Exe));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Run_Without_Install_Capability_Is_409_With_The_Idnet_Reason_And_Get_Carries_It()
    {
        _svc.IsRootProbe = () => false;
        _svc.UserNameProvider = () => "idnet";
        _manifest = SignedManifest(Newer, "https://example.invalid/idnet-server-linux-x64", [1, 2, 3]);
        await SendAsync(HttpMethod.Post, "/api/server/update/check");

        var (status, body) = await SendAsync(HttpMethod.Post, "/api/server/update/run");

        const string reason = "the service runs as `idnet` — re-run `install-service --force` with your install flags (it now runs as root by default) to enable updates from this page";
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal(reason, body.GetProperty("error").GetString());
        var (_, snap) = await SendAsync(HttpMethod.Get, "/api/server/update");
        Assert.False(snap.GetProperty("canInstall").GetBoolean());
        Assert.Equal(reason, snap.GetProperty("installUnavailable").GetString());
        Assert.Equal("old-server", File.ReadAllText(Exe));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Run_Installs_The_Offer_With_202_Updating_Then_A_Second_Run_Is_409()
    {
        var payload = Encoding.UTF8.GetBytes("new-server-binary");
        using var cdn = new ServerUpdateServiceTests.ReleaseCdn(new() { [$"/releases/download/{Newer}/idnet-server-linux-x64"] = payload });
        _manifest = SignedManifest(Newer, cdn.Url(Newer), payload);
        await SendAsync(HttpMethod.Post, "/api/server/update/check");

        var (status, body) = await SendAsync(HttpMethod.Post, "/api/server/update/run");

        Assert.Equal(HttpStatusCode.Accepted, status);
        Assert.Equal("updating", body.GetProperty("state").GetString());
        Assert.Equal(payload, File.ReadAllBytes(Exe));
        await ControlClient.WaitUntilAsync(() => Volatile.Read(ref _shutdowns) == 1, CancellationToken.None, 10_000);

        var (second, error) = await SendAsync(HttpMethod.Post, "/api/server/update/run");
        Assert.Equal(HttpStatusCode.Conflict, second);
        Assert.Equal("an update is already being applied", error.GetProperty("error").GetString());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Failed_Download_Is_502_And_The_Binary_Is_Untouched()
    {
        using var cdn = new ServerUpdateServiceTests.ReleaseCdn([]);
        _manifest = SignedManifest(Newer, cdn.Url(Newer), [9, 9, 9]);
        await SendAsync(HttpMethod.Post, "/api/server/update/check");

        var (status, body) = await SendAsync(HttpMethod.Post, "/api/server/update/run");

        Assert.Equal(HttpStatusCode.BadGateway, status);
        Assert.Contains("HTTP 404", body.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Equal("old-server", File.ReadAllText(Exe));
        var (_, snap) = await SendAsync(HttpMethod.Get, "/api/server/update");
        Assert.Equal("error", snap.GetProperty("state").GetString());
        Assert.Equal(0, Volatile.Read(ref _shutdowns));
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("GET", "/api/server/update")]
    [InlineData("POST", "/api/server/update/check")]
    [InlineData("POST", "/api/server/update/run")]
    public async Task Routes_Are_401_Without_A_Token(string method, string path)
    {
        using var res = await _http.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("GET", "/api/server/update")]
    [InlineData("POST", "/api/server/update/check")]
    [InlineData("POST", "/api/server/update/run")]
    public async Task Routes_Are_503_When_The_Service_Is_Not_Wired(string method, string path)
    {
        await using var bare = new WebServer(new WebOptions(0, Token, _registry, _clients));
        bare.Start();
        using var http = new HttpClient { BaseAddress = new Uri(bare.BaseUrl), Timeout = TimeSpan.FromSeconds(10) };

        using var res = await http.SendAsync(Req(new HttpMethod(method), path));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Check_Pushes_A_Server_Update_Event()
    {
        using var res = await _http.SendAsync(Req(HttpMethod.Get, "/api/events"), HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var reader = new StreamReader(await res.Content.ReadAsStreamAsync());
        Assert.Equal(": connected", await reader.ReadLineAsync()); // subscribed — the check below cannot race the handler
        _manifest = SignedManifest(Newer, "https://example.invalid/idnet-server-linux-x64", [1]);
        _ = _svc.CheckAsync();

        var sb = new StringBuilder();
        string? data = null;
        var inServerUpdate = false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        string? line;
        while ((line = await reader.ReadLineAsync(timeout.Token)) is not null)
        {
            sb.AppendLine(line);
            if (line == "event: server-update")
            {
                inServerUpdate = true;
                continue;
            }

            if (inServerUpdate && line.StartsWith("data: ", StringComparison.Ordinal))
            {
                data = line["data: ".Length..];
                break;
            }
        }

        Assert.True(data is not null, "the stream should have carried a server-update event:\n" + sb);
        Assert.Equal("update-available", JsonDocument.Parse(data!).RootElement.GetProperty("state").GetString());
    }

    /// <summary>Spec #461 AC: the release-hosting routes are gone — public and admin alike answer 404, a valid token included.</summary>
    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("GET", "/downloads/")]
    [InlineData("GET", "/downloads")]
    [InlineData("GET", "/downloads/manifest.json")]
    [InlineData("GET", "/downloads/install.sh")]
    [InlineData("GET", "/downloads/2026.01.01.0000/idnet-client-linux-x64")]
    [InlineData("GET", "/downloads.html")]
    [InlineData("GET", "/api/downloads")]
    [InlineData("PUT", "/api/downloads/artifact/2026.01.01.0000/idnet-client-linux-x64")]
    [InlineData("POST", "/api/downloads/publish")]
    [InlineData("DELETE", "/api/downloads/2026.01.01.0000")]
    [InlineData("GET", "/api/downloads/source")]
    [InlineData("PUT", "/api/downloads/source")]
    [InlineData("GET", "/api/downloads/config")]
    [InlineData("PUT", "/api/downloads/config")]
    public async Task The_Release_Hosting_Routes_Answer_404(string method, string path)
    {
        using var res = await _http.SendAsync(Req(new HttpMethod(method), path, method is "PUT" or "POST" ? "{}" : null));

        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    private sealed class StubClientAdmin : IClientAdmin
    {
        public ClientConfig CreateClient(string name, string serverHost) => throw new NotSupportedException();

        public IReadOnlyList<ClientRecord> GetClients() => [];

        public bool RevokeClient(string clientId) => false;
    }
}
