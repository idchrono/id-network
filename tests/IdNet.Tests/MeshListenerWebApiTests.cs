using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using IdNet.Core.Coordination;
using IdNet.Server;
using IdNet.Server.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace IdNet.Tests;

/// <summary>The mesh listener (plan server-mesh-web-ui task 03): the admin surface additionally on an explicit overlay-style
/// address, byte-identical routes and token parity with loopback. Extra loopback aliases (127.0.0.x — all local) stand in for a real
/// tun IP; no wildcard bind anywhere, so this runs unprivileged like every other web test.</summary>
public class MeshListenerWebApiTests
{
    private const string Token = "mesh-test-token";

    // ---- the SPIKE result (fallback decision), pinned as behavior ------------------------------------

    /// <summary>SPIKE evidence for task 03: ASP.NET Core 10 rejects adding a listen address to a STARTED app — which is why WebServer
    /// carries its mesh bind on a dedicated second Kestrel host reusing the route table instead of _app.Urls.Add.</summary>
    [Fact]
    public async Task Runtime_Url_Add_After_Start_Is_Rejected_On_This_AspNet_Version()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();

        await app.StartAsync(); // started with only the loopback listener — exactly like WebServer today

        var ex = Assert.Throws<InvalidOperationException>(() => app.Urls.Add("http://127.0.0.2:0"));
        Assert.Contains("cannot be modified after the server has started", ex.Message);

        await app.StopAsync();
        await app.DisposeAsync();
    }

    // ---- mesh bind serves SPA + API with token parity vs loopback -------------------------------------

    [Fact]
    public async Task Mesh_Bind_Serves_The_Spa_And_Api_With_Token_Parity()
    {
        await using var web = Serve();

        web.StartMeshListener(IPAddress.Parse("127.0.0.2"), 0);
        Assert.NotNull(web.MeshUrl);
        Assert.StartsWith("http://127.0.0.2:", web.MeshUrl, StringComparison.Ordinal); // explicit alias — never a wildcard bind

        using var loop = Client(web.BaseUrl);
        using var mesh = Client(web.MeshUrl!);

        // SPA bytes: the same page on both hosts (embedded static trio served identically by construction)
        var loopPage = await loop.GetStringAsync("/");
        var meshPage = await mesh.GetStringAsync("/");
        Assert.Equal(loopPage, meshPage);
        Assert.Contains("mesh control", meshPage); // real SPA shell bytes, not an error page

        // unauthenticated API answers EXACTLY like loopback (same 401 + {error} shape) on both hosts
        var loopUnauth = await loop.GetAsync("/api/clients");
        var meshUnauth = await mesh.GetAsync("/api/clients");
        Assert.Equal(loopUnauth.StatusCode, meshUnauth.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, meshUnauth.StatusCode);
        using (var doc = JsonDocument.Parse(await meshUnauth.Content.ReadAsStringAsync()))
        {
            Assert.False(string.IsNullOrEmpty(doc.RootElement.GetProperty("error").GetString()));
        }

        // wrong token rejected identically on both hosts
        using var loopBad = Client(web.BaseUrl, "nope");
        using var meshBad = Client(web.MeshUrl!, "nope");
        Assert.Equal(HttpStatusCode.Unauthorized, (await loopBad.GetAsync("/api/clients")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await meshBad.GetAsync("/api/clients")).StatusCode);

        // with the Bearer token: same routes, same bytes on both hosts
        using var loopAuth = Client(web.BaseUrl, Token);
        using var meshAuth = Client(web.MeshUrl!, Token);
        Assert.Equal(await loopAuth.GetStringAsync("/api/clients"), await meshAuth.GetStringAsync("/api/clients"));

    }

    // ---- /api/server/mesh reports SelfNodeState --------------------------------------------------------

    [Fact]
    public async Task Mesh_Status_Endpoint_Reports_Up_Ip_And_Port_After_Registration()
    {
        var self = new SelfNodeState();
        await using var web = Serve(self);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client(web.BaseUrl).GetAsync("/api/server/mesh")).StatusCode); // token gate like every /api route

        self.SetUp(IPAddress.Parse("127.0.0.9")); // simulated registration completion — task 03 renders exactly this holder
        web.StartMeshListener(IPAddress.Parse("127.0.0.2"), 0);
        var boundPort = new Uri(web.MeshUrl!).Port;

        using (var doc = JsonDocument.Parse(await Client(web.BaseUrl, Token).GetStringAsync("/api/server/mesh"))) // loopback reports it...
        {
            Assert.Equal("up", doc.RootElement.GetProperty("state").GetString());
            Assert.Equal("127.0.0.9", doc.RootElement.GetProperty("overlayIp").GetString());
            Assert.Equal(boundPort, doc.RootElement.GetProperty("port").GetInt32());
        }

        using (var doc = JsonDocument.Parse(await Client(web.MeshUrl!, Token).GetStringAsync("/api/server/mesh"))) // ...and so does the mesh host itself
        {
            Assert.Equal("up", doc.RootElement.GetProperty("state").GetString());
            Assert.Equal(boundPort, doc.RootElement.GetProperty("port").GetInt32());
        }

        self.SetDisabled("device revoked"); // permanent failure flips both hosts to disabled with ip/port omitted (null-omission contract)
        foreach (var url in new[] { web.BaseUrl, web.MeshUrl! })
        {
            using var doc = JsonDocument.Parse(await Client(url, Token).GetStringAsync("/api/server/mesh"));
            Assert.Equal("disabled", doc.RootElement.GetProperty("state").GetString());
            Assert.False(doc.RootElement.TryGetProperty("overlayIp", out _));
            Assert.False(doc.RootElement.TryGetProperty("port", out _));
        }

        self.SetStarting(); // the in-flight state renders too (task 02's holder has three states)
        using var starting = JsonDocument.Parse(await Client(web.BaseUrl, Token).GetStringAsync("/api/server/mesh"));
        Assert.Equal("starting", starting.RootElement.GetProperty("state").GetString());
    }

    [Fact]
    public async Task Mesh_Status_Endpoint_Carries_The_Exit_Node_View()
    {
        // The embedded exit node's view (plan server-embedded-exit-node step 2.3): a sibling object under `exit` with
        // the task-04 ExitNodeState's three fields — state always, overlayIp only while up, reason only while disabled
        // (null-omission like every other field on this endpoint).
        var exit = new ExitNodeState();
        await using var web = Serve(exit: exit);
        var url = web.BaseUrl;

        exit.SetDisabled("no /dev/net/tun (need root/CAP_NET_ADMIN?)"); // the degrade shape — the reason IS the payload
        using (var doc = JsonDocument.Parse(await Client(url, Token).GetStringAsync("/api/server/mesh")))
        {
            var ex = doc.RootElement.GetProperty("exit");
            Assert.Equal("disabled", ex.GetProperty("state").GetString());
            Assert.Equal("no /dev/net/tun (need root/CAP_NET_ADMIN?)", ex.GetProperty("reason").GetString());
            Assert.False(ex.TryGetProperty("overlayIp", out _)); // no address while disabled — nothing to point at
        }

        exit.SetStarting(); // bootstrap in flight — reason omitted, no address yet
        using (var doc = JsonDocument.Parse(await Client(url, Token).GetStringAsync("/api/server/mesh")))
        {
            var ex = doc.RootElement.GetProperty("exit");
            Assert.Equal("starting", ex.GetProperty("state").GetString());
            Assert.False(ex.TryGetProperty("overlayIp", out _));
            Assert.False(ex.TryGetProperty("reason", out _));
        }

        exit.SetUp(IPAddress.Parse("100.64.0.7")); // registered — the overlay IP its :53 answers on
        using (var doc = JsonDocument.Parse(await Client(url, Token).GetStringAsync("/api/server/mesh")))
        {
            var ex = doc.RootElement.GetProperty("exit");
            Assert.Equal("up", ex.GetProperty("state").GetString());
            Assert.Equal("100.64.0.7", ex.GetProperty("overlayIp").GetString());
            Assert.False(ex.TryGetProperty("reason", out _));
        }
    }

    [Fact]
    public async Task Mesh_Status_Endpoint_Without_A_Wired_State_Is_Disabled()
    {
        await using var web = Serve(); // WebOptions.Self/Exit unwired — the shape still answers, honestly disabled
        using var doc = JsonDocument.Parse(await Client(web.BaseUrl, Token).GetStringAsync("/api/server/mesh"));
        Assert.Equal("disabled", doc.RootElement.GetProperty("state").GetString());
        Assert.Equal("disabled", doc.RootElement.GetProperty("exit").GetProperty("state").GetString()); // same for the exit node's view
    }

    // ---- rebind / stop semantics ------------------------------------------------------------------------

    [Fact]
    public async Task Rebind_To_A_New_Address_Moves_The_Single_Listener()
    {
        await using var web = Serve();
        var port = FreePortOn(IPAddress.Loopback); // same explicit endpoint on both aliases — proves the old bind is released before the new one takes it

        web.StartMeshListener(IPAddress.Parse("127.0.0.2"), port);
        using (var first = Client($"http://127.0.0.2:{port}"))
        {
            Assert.Contains("mesh control", await first.GetStringAsync("/"));
        }

        web.StartMeshListener(IPAddress.Parse("127.0.0.3"), port); // idempotent-rebind semantics: stop-then-start, one listener at most
        Assert.StartsWith("http://127.0.0.3:", web.MeshUrl, StringComparison.Ordinal);
        using (var moved = Client($"http://127.0.0.3:{port}"))
        {
            Assert.Contains("mesh control", await moved.GetStringAsync("/")); // new address serves...
        }

        Assert.False(await TcpConnectsAsync(IPAddress.Parse("127.0.0.2"), port), "the old mesh bind still accepts connections after a rebind"); // ...old one is gone (same port proves the release)

        web.StartMeshListener(IPAddress.Parse("127.0.0.3"), port); // identical address again — idempotent no-op, nothing moves
        Assert.StartsWith("http://127.0.0.3:", web.MeshUrl, StringComparison.Ordinal);
        using var still = Client($"http://127.0.0.3:{port}");
        Assert.Contains("mesh control", await still.GetStringAsync("/"));

        // the loopback host never moved through any of this (AC: loopback behavior unchanged)
        using var loop = Client(web.BaseUrl);
        Assert.Contains("mesh control", await loop.GetStringAsync("/"));
    }

    [Fact]
    public async Task Stop_Mesh_Listener_Releases_The_Address_And_Is_Idempotent()
    {
        await using var web = Serve();
        var port = FreePortOn(IPAddress.Loopback);

        Assert.False(await TcpConnectsAsync(IPAddress.Parse("127.0.0.4"), port), "fixture: the test port must be free before we bind it"); // sanity for the release assertion below
        web.StartMeshListener(IPAddress.Parse("127.0.0.4"), port);
        Assert.True(await TcpConnectsAsync(IPAddress.Parse("127.0.0.4"), port));

        web.StopMeshListener(); // releases the bind...
        await Task.Delay(150); // ...give Kestrel a beat to close its socket before probing again
        Assert.False(await TcpConnectsAsync(IPAddress.Parse("127.0.0.4"), port), "the mesh listener still accepts connections after StopMeshListener");

        web.StopMeshListener(); // idempotent — stopping nothing is not an error
        Assert.Null(web.MeshUrl);

        using var loop = Client(web.BaseUrl); // and the admin surface stays fully alive on loopback (AC)
        Assert.Contains("mesh control", await loop.GetStringAsync("/"));
    }

    [Fact]
    public async Task Wildcard_Bind_Is_Rejected_By_Design()
    {
        await using var web = Serve(); // the invariant "never bind a public or mesh interface" enforced in code, not just by convention
        Assert.Throws<ArgumentException>(() => web.StartMeshListener(IPAddress.Any, 8787));
        Assert.Null(web.MeshUrl);
    }

    // ---- no wildcard listener for our ports (AC: ss -ltnp equivalent via /proc) --------------------------

    [Fact]
    public async Task No_Wildcard_Listener_Appears_For_Loopback_Or_Mesh_Ports()
    {
        await using var web = Serve(); // loopback host up...
        Assert.True(await LoopbackUp(web.BaseUrl));
        web.StartMeshListener(IPAddress.Parse("127.0.0.5"), 0); // ...plus the mesh listener — both explicit addresses

        var ports = new HashSet<int> { PortOf(web.BaseUrl), PortOf(web.MeshUrl!) };
        foreach (var line in ListenLines()) // every LISTEN socket on this box, from /proc/net/tcp{,6}
        {
            if (!ports.Contains(ListenPort(line)))
            {
                continue;
            }

            var local = LocalAddressHex(line);
            Assert.False(IsWildcardV4(local), $"wildcard v4 listener for our port: {line.Trim()}"); // 0.0.0.0:p must never appear
            Assert.False(IsWildcardV6(local), $"wildcard v6 listener for our port: {line.Trim()}");   // [::]:p likewise
        }

        web.StopMeshListener();
    }

    // ---- helpers ------------------------------------------------------------------------------------------

    /// <summary>A WebServer on an ephemeral loopback port with the test token, already started; <paramref name="self"/> and
    /// <paramref name="exit"/> wire the /api/server/mesh holders.</summary>
    private static WebServer Serve(SelfNodeState? self = null, ExitNodeState? exit = null)
    {
        var registry = new InMemoryNetworkRegistry(); // same stand-in as WebApiTests — one default network is enough for the parity reads
        var web = new WebServer(new WebOptions(0, Token, registry, new StubClientAdmin(), Self: self, Exit: exit));
        web.Start(); // loopback listener up — the mesh host is what these tests add on top
        return web;
    }

    private static HttpClient Client(string baseUrl, string? token = null)
    {
        var http = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(5) };
        if (token is not null)
        {
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        }

        return http;
    }

    /// <summary>An unused port on the loopback interface: bind-then-close. Ports are per-address, so a free 127.0.0.1 port is used for an alias too.</summary>
    private static int FreePortOn(IPAddress ip)
    {
        var probe = new TcpListener(ip, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    /// <summary>True when a TCP connect to ip:port completes (listener present), false on refused/timeout.</summary>
    private static async Task<bool> TcpConnectsAsync(IPAddress ip, int port)
    {
        using var tcp = new TcpClient();
        try
        {
            var connect = tcp.ConnectAsync(ip, port);
            if (await Task.WhenAny(connect, Task.Delay(2000)) != connect)
            {
                return false; // timeout → treat as not serving
            }

            await connect; // surface a refused-connection SocketException below
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static async Task<bool> LoopbackUp(string baseUrl)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        try
        {
            _ = await http.GetAsync($"{baseUrl}/"); // any response (even 401) proves the host is up — we only need it bound here
            return true;
        }
        catch (HttpRequestException)
        {
            return false;
        }
    }

    private static int PortOf(string url) => new Uri(url).Port;

    /// <summary>Every LISTEN-state socket line from /proc/net/tcp and /proc/net/tcp6 (the `ss -ltn` data source).</summary>
    private static IEnumerable<string> ListenLines()
    {
        foreach (var file in new[] { "/proc/net/tcp", "/proc/net/tcp6" })
        {
            if (!File.Exists(file))
            {
                continue; // escape clause: non-Linux CI has no /proc — the wildcard invariant is then enforced by Wildcard_Bind_Is_Rejected_By_Design instead
            }

            foreach (var line in File.ReadLines(file).Skip(1)) // skip the column header
            {
                var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length >= 4 && fields[3] == "0A")
                {
                    yield return line; // state 0x0A = TCP_LISTEN
                }
            }
        }
    }

    private static string LocalAddressHex(string listenLine) => listenLine.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1].Split(':')[0];

    private static int ListenPort(string listenLine) =>
        int.Parse(listenLine.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1].Split(':')[1], NumberStyles.HexNumber);

    /// <summary>IPv4 wildcard in /proc hex form: 00000000 (little-endian all-zero).</summary>
    private static bool IsWildcardV4(string localHex) => localHex.Length == 8 && long.Parse(localHex, NumberStyles.HexNumber) == 0;

    /// <summary>IPv6 wildcard in /proc hex form: sixteen zero nibbles.</summary>
    /// <summary>IPv6 wildcard in /proc hex form: all 128 bits zero (pure-hex field, no colons).</summary>
    private static bool IsWildcardV6(string localHex) => localHex.Length == 32 && localHex.All(c => c is '0');

    /// <summary>Minimal IClientAdmin — the mesh tests never add or revoke clients.</summary>
    private sealed class StubClientAdmin : IClientAdmin
    {
        public ClientConfig CreateClient(string name, bool stealth, string serverHost) => throw new NotSupportedException();
        public IReadOnlyList<ClientRecord> GetClients() => Array.Empty<ClientRecord>();
        public bool RevokeClient(string clientId) => false;
    }
}
