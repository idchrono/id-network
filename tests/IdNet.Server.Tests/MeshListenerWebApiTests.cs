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
/// tun IP, which runs unprivileged like every other web test — except on macOS, where binding needs each exact address as an
/// explicit lo0 alias (<see cref="LoopAliasAvailable"/>). The primary host's own bind is covered here too (the
/// <c>--web-host</c> opt-in): an explicit address serves directly, and a wildcard primary bind COVERS the mesh endpoint so no
/// second socket is opened — the one place this suite binds 0.0.0.0 deliberately.</summary>
public class MeshListenerWebApiTests
{
    private const string Token = "mesh-test-token";

    /// <summary>Escape clause: Linux owns all of 127/8 and binds any 127.0.0.x unprivileged; macOS only binds addresses
    /// explicitly aliased on lo0 (<c>sudo ifconfig lo0 alias 127.0.0.2</c>) — probe once per address, skip when absent.</summary>
    private static bool LoopAliasAvailable(string ip)
    {
        try
        {
            var probe = new TcpListener(IPAddress.Parse(ip), 0);
            probe.Start();
            probe.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false; // EADDRNOTAVAIL — the host has no such lo0 alias
        }
    }

    // ---- the SPIKE result (fallback decision), pinned as behavior ------------------------------------

    /// <summary>SPIKE evidence for task 03: ASP.NET Core 10 rejects adding a listen address to a STARTED app — which is why WebServer
    /// carries its mesh bind on a dedicated second Kestrel host reusing the route table instead of _app.Urls.Add.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Mesh_Bind_Serves_The_Spa_And_Api_With_Token_Parity()
    {
        if (!LoopAliasAvailable("127.0.0.2"))
        {
            return; // macOS host without lo0 aliases — see LoopAliasAvailable
        }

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

    // ---- /api/server/mesh reports the merged single-node view -----------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Mesh_Status_Endpoint_Reports_The_Merged_Exit_Node_View()
    {
        if (!LoopAliasAvailable("127.0.0.2"))
        {
            return; // macOS host without lo0 aliases — see LoopAliasAvailable
        }

        var node = new ServerNodeState();
        var approved = false; // spec #334: the approval probe is read per request — flipping this flag is the Devices toggle
        await using var web = Serve(node, approved: () => approved);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client(web.BaseUrl).GetAsync("/api/server/mesh")).StatusCode); // token gate like every /api route

        node.SetUp(IPAddress.Parse("100.64.0.7")); // simulated registration completion — the merged view renders exactly this holder
        web.StartMeshListener(IPAddress.Parse("127.0.0.2"), 0);
        var boundPort = new Uri(web.MeshUrl!).Port;

        using (var doc = JsonDocument.Parse(await Client(web.BaseUrl, Token).GetStringAsync("/api/server/mesh"))) // loopback reports it...
        {
            Assert.Equal("up", doc.RootElement.GetProperty("state").GetString());
            Assert.Equal("100.64.0.7", doc.RootElement.GetProperty("overlayIp").GetString());
            Assert.Equal(boundPort, doc.RootElement.GetProperty("port").GetInt32());
            Assert.False(doc.RootElement.TryGetProperty("reason", out _)); // nothing to say while up
            Assert.False(doc.RootElement.TryGetProperty("exit", out _));   // the old two-node shape is gone — one node, top level
            Assert.False(doc.RootElement.GetProperty("gateway").GetBoolean()); // spec #334: up but UNAPPROVED — the claim is advertised, the exit role is not
            Assert.False(doc.RootElement.TryGetProperty("exitNat", out _));    // the NAT setup has not run — omitted, never a null/ok placeholder
        }

        // The approval half is live (#213/#334): an approve in Devices makes the SAME up node the mesh exit, no restart.
        approved = true;
        node.SetExitNat(true, null); // the recording-NAT seam succeeding (EmbeddedServerNode's production path)
        using (var doc = JsonDocument.Parse(await Client(web.BaseUrl, Token).GetStringAsync("/api/server/mesh")))
        {
            Assert.True(doc.RootElement.GetProperty("gateway").GetBoolean());
            var nat = doc.RootElement.GetProperty("exitNat");
            Assert.True(nat.GetProperty("ok").GetBoolean());
            Assert.False(nat.TryGetProperty("reason", out _)); // success carries no reason
        }

        // A failed setup is reported honestly (ok:false + the reason) while the node itself stays up and approved.
        node.SetExitNat(false, "iptables not found — forwarding + MASQUERADE could not be installed");
        using (var doc = JsonDocument.Parse(await Client(web.BaseUrl, Token).GetStringAsync("/api/server/mesh")))
        {
            Assert.Equal("up", doc.RootElement.GetProperty("state").GetString());
            Assert.True(doc.RootElement.GetProperty("gateway").GetBoolean());
            var nat = doc.RootElement.GetProperty("exitNat");
            Assert.False(nat.GetProperty("ok").GetBoolean());
            Assert.Equal("iptables not found — forwarding + MASQUERADE could not be installed", nat.GetProperty("reason").GetString());
        }

        using (var doc = JsonDocument.Parse(await Client(web.MeshUrl!, Token).GetStringAsync("/api/server/mesh"))) // ...and so does the mesh host itself
        {
            Assert.Equal("up", doc.RootElement.GetProperty("state").GetString());
            Assert.Equal(boundPort, doc.RootElement.GetProperty("port").GetInt32());
            Assert.True(doc.RootElement.GetProperty("gateway").GetBoolean()); // byte-identical routes: both hosts see the same approval
        }

        node.SetDisabled("no /dev/net/tun (need root/CAP_NET_ADMIN?)"); // disabled with the listener STILL bound: the ip is gone, the port stays truthful, the reason IS the payload
        using (var doc = JsonDocument.Parse(await Client(web.BaseUrl, Token).GetStringAsync("/api/server/mesh")))
        {
            Assert.Equal("disabled", doc.RootElement.GetProperty("state").GetString());
            Assert.Equal("no /dev/net/tun (need root/CAP_NET_ADMIN?)", doc.RootElement.GetProperty("reason").GetString());
            Assert.False(doc.RootElement.TryGetProperty("overlayIp", out _)); // no address while disabled — nothing to point at
            Assert.Equal(boundPort, doc.RootElement.GetProperty("port").GetInt32());
            Assert.False(doc.RootElement.GetProperty("gateway").GetBoolean()); // an approval never makes a down node an exit
        }

        web.StopMeshListener(); // nothing bound anymore → the port disappears with it
        using (var doc = JsonDocument.Parse(await Client(web.BaseUrl, Token).GetStringAsync("/api/server/mesh")))
        {
            Assert.False(doc.RootElement.TryGetProperty("port", out _));
        }

        node.SetStarting(); // the in-flight state renders too (the holder's three states)
        using var starting = JsonDocument.Parse(await Client(web.BaseUrl, Token).GetStringAsync("/api/server/mesh"));
        Assert.Equal("starting", starting.RootElement.GetProperty("state").GetString());
        Assert.False(starting.RootElement.TryGetProperty("overlayIp", out _));
        Assert.False(starting.RootElement.TryGetProperty("reason", out _));
        Assert.False(starting.RootElement.TryGetProperty("port", out _));
        Assert.False(starting.RootElement.GetProperty("gateway").GetBoolean());
        Assert.False(starting.RootElement.TryGetProperty("exitNat", out _)); // a (re)start clears the previous setup outcome
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Mesh_Status_Endpoint_Without_A_Wired_State_Is_Disabled()
    {
        await using var web = Serve(); // WebOptions.ServerNode unwired — the shape still answers, honestly disabled
        using var doc = JsonDocument.Parse(await Client(web.BaseUrl, Token).GetStringAsync("/api/server/mesh"));
        Assert.Equal("disabled", doc.RootElement.GetProperty("state").GetString());
        Assert.False(doc.RootElement.TryGetProperty("exit", out _)); // the exit sub-object is gone from the wire shape
        Assert.False(doc.RootElement.TryGetProperty("overlayIp", out _));
        Assert.False(doc.RootElement.TryGetProperty("port", out _));
        Assert.False(doc.RootElement.TryGetProperty("reason", out _));
        Assert.False(doc.RootElement.GetProperty("gateway").GetBoolean()); // spec #334: no node, no exit role — never a bare probe answer
        Assert.False(doc.RootElement.TryGetProperty("exitNat", out _));
    }

    // ---- rebind / stop semantics ------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Rebind_To_A_New_Address_Moves_The_Single_Listener()
    {
        if (!LoopAliasAvailable("127.0.0.2") || !LoopAliasAvailable("127.0.0.3"))
        {
            return; // macOS host without lo0 aliases — see LoopAliasAvailable
        }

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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Stop_Mesh_Listener_Releases_The_Address_And_Is_Idempotent()
    {
        if (!LoopAliasAvailable("127.0.0.4"))
        {
            return; // macOS host without lo0 aliases — see LoopAliasAvailable
        }

        await using var web = Serve();
        var port = FreePortOn(IPAddress.Loopback);

        Assert.False(await TcpConnectsAsync(IPAddress.Parse("127.0.0.4"), port), "fixture: the test port must be free before we bind it"); // sanity for the release assertion below
        web.StartMeshListener(IPAddress.Parse("127.0.0.4"), port);
        Assert.True(await TcpConnectsAsync(IPAddress.Parse("127.0.0.4"), port));

        web.StopMeshListener(); // releases the bind...
        await Task.Delay(150); // margin beat — ...give Kestrel a beat to close its socket before probing again
        Assert.False(await TcpConnectsAsync(IPAddress.Parse("127.0.0.4"), port), "the mesh listener still accepts connections after StopMeshListener");

        web.StopMeshListener(); // idempotent — stopping nothing is not an error
        Assert.Null(web.MeshUrl);

        using var loop = Client(web.BaseUrl); // and the admin surface stays fully alive on loopback (AC)
        Assert.Contains("mesh control", await loop.GetStringAsync("/"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Wildcard_Bind_Is_Rejected_By_Design()
    {
        await using var web = Serve(); // the invariant "never bind a public or mesh interface" enforced in code, not just by convention
        Assert.Throws<ArgumentException>(() => web.StartMeshListener(IPAddress.Any, 8787));
        Assert.Null(web.MeshUrl);
    }

    // ---- no wildcard listener for our ports (AC: ss -ltnp equivalent via /proc) --------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task No_Wildcard_Listener_Appears_For_Loopback_Or_Mesh_Ports()
    {
        if (!LoopAliasAvailable("127.0.0.5"))
        {
            return; // macOS host without lo0 aliases — see LoopAliasAvailable
        }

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

    // ---- the primary bind address (--web-host opt-in) -----------------------------------------------------

    /// <summary>An explicit primary host (what <c>--web-host</c> produces) serves the full admin surface there — the
    /// SSH-tunnel-shaped loopback assumption is no longer the only bind, and the token gate is unchanged.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task An_Explicit_Primary_Host_Serves_The_Admin_Surface()
    {
        if (!LoopAliasAvailable("127.0.0.6"))
        {
            return; // macOS host without lo0 aliases — see LoopAliasAvailable
        }

        await using var web = Serve(host: IPAddress.Parse("127.0.0.6"));
        Assert.StartsWith("http://127.0.0.6:", web.BaseUrl, StringComparison.Ordinal);

        using var http = Client(web.BaseUrl);
        Assert.Contains("mesh control", await http.GetStringAsync("/")); // real SPA bytes on the configured address
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/clients")).StatusCode); // token gate unchanged
    }

    /// <summary>A wildcard primary bind already answers every local address, so the mesh endpoint must be RECORDED, not
    /// bound a second time (two sockets on one endpoint would fight for the port). MeshUrl / /api/server/mesh keep their
    /// shape, a member can reach the overlay-style address, and stopping only forgets the record — the primary listener
    /// keeps serving.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Wildcard_Primary_Bind_Covers_The_Mesh_Endpoint_Without_A_Second_Listener()
    {
        if (!LoopAliasAvailable("127.0.0.2"))
        {
            return; // macOS host without lo0 aliases — see LoopAliasAvailable
        }

        await using var web = Serve(host: IPAddress.Any);
        var port = new Uri(web.BaseUrl).Port;

        web.StartMeshListener(IPAddress.Parse("127.0.0.2"), port); // would throw/bind-fail if a second socket were attempted
        Assert.Equal($"http://127.0.0.2:{port}", web.MeshUrl);
        Assert.Equal(port, web.MeshPortSnapshot);
        using (var mesh = Client(web.MeshUrl!))
        {
            Assert.Contains("mesh control", await mesh.GetStringAsync("/")); // the wildcard really covers the address
        }

        web.StopMeshListener();
        Assert.Null(web.MeshUrl);
        Assert.Null(web.MeshPortSnapshot);
        using var still = Client($"http://127.0.0.1:{port}");
        Assert.Contains("mesh control", await still.GetStringAsync("/")); // the primary bind was never touched
    }

    /// <summary>The same explicit address on the primary port is coverage too: no second Kestrel may race the primary bind
    /// for its own endpoint. The recorded URL is the primary one, and it serves.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_Same_Explicit_Primary_Host_Is_Covered()
    {
        if (!LoopAliasAvailable("127.0.0.6"))
        {
            return; // macOS host without lo0 aliases — see LoopAliasAvailable
        }

        await using var web = Serve(host: IPAddress.Parse("127.0.0.6"));
        var port = new Uri(web.BaseUrl).Port;

        web.StartMeshListener(IPAddress.Parse("127.0.0.6"), port);
        Assert.Equal($"http://127.0.0.6:{port}", web.MeshUrl);
        Assert.Equal(port, web.MeshPortSnapshot);
        using var http = Client(web.MeshUrl!);
        Assert.Contains("mesh control", await http.GetStringAsync("/"));
    }

    /// <summary>Coverage is per endpoint: a different explicit address still gets its own second host, so the mesh
    /// listener feature is intact for the non-wildcard bind (the default loopback shape).</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Different_Mesh_Address_Still_Binds_A_Second_Listener()
    {
        if (!LoopAliasAvailable("127.0.0.6") || !LoopAliasAvailable("127.0.0.2"))
        {
            return; // macOS host without lo0 aliases — see LoopAliasAvailable
        }

        await using var web = Serve(host: IPAddress.Parse("127.0.0.6"));
        var port = new Uri(web.BaseUrl).Port;

        web.StartMeshListener(IPAddress.Parse("127.0.0.2"), port);
        Assert.Equal($"http://127.0.0.2:{port}", web.MeshUrl);
        using (var mesh = Client(web.MeshUrl!))
        {
            Assert.Contains("mesh control", await mesh.GetStringAsync("/"));
        }

        using var primary = Client(web.BaseUrl);
        Assert.Contains("mesh control", await primary.GetStringAsync("/"));
    }

    // ---- helpers ------------------------------------------------------------------------------------------

    /// <summary>A WebServer on an ephemeral loopback port with the test token, already started; <paramref name="node"/>
    /// wires the /api/server/mesh holder, <paramref name="approved"/> its live approval probe (spec #334).</summary>
    private static WebServer Serve(ServerNodeState? node = null, Func<bool>? approved = null, IPAddress? host = null)
    {
        var registry = new InMemoryNetworkRegistry(); // same stand-in as WebApiTests — one default network is enough for the parity reads
        var web = new WebServer(new WebOptions(0, Token, registry, new StubClientAdmin(), ServerNode: node, ServerNodeGatewayApproved: approved) { Host = host ?? IPAddress.Loopback });
        web.Start(); // the primary listener is up — the mesh host (or its recorded coverage) is what these tests add on top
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
        public ClientConfig CreateClient(string name, string serverHost) => throw new NotSupportedException();
        public IReadOnlyList<ClientRecord> GetClients() => Array.Empty<ClientRecord>();
        public bool RevokeClient(string clientId) => false;
    }
}
