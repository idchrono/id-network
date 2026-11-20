using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using IdNet.Core.Coordination;
using IdNet.Server;
using IdNet.Server.Proxy;
using Xunit;

namespace IdNet.Tests;

/// <summary>ProxyService (plan server-socks5-proxy step 3): proxy.json persistence (hash only, 0600), config
/// validation, the verified-credential cache, the device gate, and the live listener lifecycle driven through the
/// server-node seam on loopback — no TUN.</summary>
public class ProxyServiceTests
{
    private const int FastIterations = 1_000; // production is 210_000 — the tests only need the code path
    private const string Password = "correct-horse-battery";
    private const string NodeA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string NodeB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string NodeSelf = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";
    private const string NodeGhost = "cccccccccccccccccccccccccccccccc";

    private sealed class TempDataDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"idnet-proxy-{Guid.NewGuid():N}");
        public TempDataDir() => Directory.CreateDirectory(Path);
        public void Dispose() { try { Directory.Delete(Path, recursive: true); } catch { } }
    }

    /// <summary>A controllable stand-in for the embedded server node.</summary>
    private sealed class FakeNode
    {
        private Action<IPAddress>? _changed;
        public ServerNodeState.View View { get; set; } = new(ServerNodeStatus.Up, IPAddress.Loopback, null);
        public TaskCompletionSource StartupTcs { get; } = new();
        public string? NodeIdHex { get; set; } = NodeSelf;
        public ProxyNodeSource Source => new(StartupTcs.Task, () => View, () => NodeIdHex, h => _changed += h);
        public void RaiseOverlayIpChanged(IPAddress ip) => _changed?.Invoke(ip);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public TempDataDir Dir { get; } = new();
        public ClientStore Clients { get; } = new(null, new byte[32]);
        public List<MemberSnapshot> Members { get; } = [];
        public List<string> Logs { get; } = [];
        public ProxyService Service { get; private set; } = null!;

        public Fixture(IEnumerable<int>? reserved = null)
        {
            Clients.EnsureClient("laptop", NodeA, "00");
            Clients.EnsureClient("phone", NodeB, "00");
            Clients.EnsureClient("server", NodeSelf, "00");
            Clients.SetAssignedIp(NodeA, "100.64.0.2");
            Clients.SetAssignedIp(NodeB, "100.64.0.3");
            Clients.SetAssignedIp(NodeSelf, "100.64.0.1");
            Members.Add(new MemberSnapshot(NodeA, "laptop", "100.64.0.2", DateTime.UtcNow, null, false, "1.0"));
            Members.Add(new MemberSnapshot(NodeSelf, "server", "100.64.0.1", DateTime.UtcNow, null, true, "1.0"));
            Service = Create(reserved);
        }

        public ProxyService Create(IEnumerable<int>? reserved = null) =>
            new(Dir.Path, () => [.. Members], Clients, reservedPorts: reserved,
                log: (_, m) => { lock (Logs) { Logs.Add(m); } },
                pbkdf2Iterations: FastIterations, allowLoopbackTests: true);

        public async ValueTask DisposeAsync()
        {
            await Service.DisposeAsync();
            Dir.Dispose();
        }
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    /// <summary>The endpoint of one protocol's bound listener (null when it is not listening).</summary>
    private static string? EndpointOf(ProxyStatus st, string protocol) =>
        st.Listeners.FirstOrDefault(l => l.Protocol == protocol)?.Endpoint;

    private static async Task<bool> CanConnect(int port)
    {
        using var c = new TcpClient();
        try
        {
            await c.ConnectAsync(IPAddress.Loopback, port).WaitAsync(TimeSpan.FromSeconds(5));
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    // ---- persistence ------------------------------------------------------------------------

    [Fact]
    public async Task Defaults_When_No_File_Disabled_1080_All()
    {
        await using var f = new Fixture();
        var c = f.Service.Config;
        Assert.False(c.Enabled);
        Assert.Equal(1080, c.Port);
        Assert.False(c.HttpEnabled); // the HTTP side is an independent toggle — off on a fresh install (plan server-http-proxy)
        Assert.Equal(3128, c.HttpPort);
        Assert.Equal(ProxyAllowMode.All, c.AllowMode);
        Assert.Empty(c.AllowedDevices);
        Assert.Null(c.Password);
        Assert.Equal(ProxyStatus.Stopped, f.Service.Status.State);
    }

    [Fact]
    public async Task Round_Trip_Persists_The_Hash_Only()
    {
        await using var f = new Fixture();
        f.Service.UpdateConfig(port: 20_000, username: "proxyuser", password: Password, allowMode: ProxyAllowMode.Selected, allowedDevices: [NodeA.ToUpperInvariant()]);

        var json = File.ReadAllText(Path.Combine(f.Dir.Path, "proxy.json"));
        Assert.DoesNotContain(Password, json);
        using (var doc = JsonDocument.Parse(json))
        {
            Assert.Equal(FastIterations, doc.RootElement.GetProperty("password").GetProperty("iterations").GetInt32());
            Assert.Equal("selected", doc.RootElement.GetProperty("allowMode").GetString());
        }

        await using var reloaded = f.Create();
        var c = reloaded.Config;
        Assert.Equal(20_000, c.Port);
        Assert.Equal("proxyuser", c.Username);
        Assert.Equal(ProxyAllowMode.Selected, c.AllowMode);
        Assert.Equal([NodeA], c.AllowedDevices);
        Assert.Equal(32, Convert.FromBase64String(c.Password!.HashB64).Length);
        Assert.Equal(16, Convert.FromBase64String(c.Password.SaltB64).Length);
        Assert.True(reloaded.VerifyCredentials("proxyuser", Password));
    }

    [Fact]
    public async Task Invalid_File_Falls_Back_To_Defaults_With_A_Warning()
    {
        await using var f = new Fixture();
        File.WriteAllText(Path.Combine(f.Dir.Path, "proxy.json"), "{ not json");
        await using var s = f.Create();
        Assert.False(s.Config.Enabled);
        Assert.Contains(f.Logs, l => l.Contains("proxy.json is unreadable"));
    }

    [Fact]
    public async Task File_Is_0600_On_Unix()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // POSIX modes only
        }

        await using var f = new Fixture();
        f.Service.UpdateConfig(username: "proxyuser", password: Password);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(f.Dir.Path, "proxy.json")));
    }

    // ---- validation -------------------------------------------------------------------------

    [Theory]
    [InlineData(80)]
    [InlineData(1023)]
    [InlineData(65536)]
    [InlineData(7443)] // coordination
    [InlineData(8787)] // web
    [InlineData(8789)] // downloads
    public async Task Bad_Ports_Are_Rejected(int port)
    {
        await using var f = new Fixture(reserved: [7443, 8787, 8789]);
        Assert.Throws<ArgumentException>(() => f.Service.UpdateConfig(port: port));
        Assert.False(File.Exists(Path.Combine(f.Dir.Path, "proxy.json"))); // nothing persisted
    }

    [Fact]
    public async Task Short_Password_Is_Rejected()
    {
        await using var f = new Fixture();
        var ex = Assert.Throws<ArgumentException>(() => f.Service.UpdateConfig(username: "u", password: "elevenchars"));
        Assert.Contains("12", ex.Message);
    }

    [Fact]
    public async Task Enable_Without_Credentials_Is_Rejected()
    {
        await using var f = new Fixture();
        Assert.Throws<ArgumentException>(() => f.Service.UpdateConfig(enabled: true));
        Assert.Throws<ArgumentException>(() => f.Service.UpdateConfig(enabled: true, username: "proxyuser"));
        Assert.False(f.Service.Config.Enabled);
        f.Service.UpdateConfig(enabled: true, username: "proxyuser", password: Password);
        Assert.True(f.Service.Config.Enabled);
    }

    // ---- credentials ------------------------------------------------------------------------

    [Fact]
    public async Task Verify_Caches_The_Accepted_Password_And_A_Change_Clears_It()
    {
        await using var f = new Fixture();
        f.Service.UpdateConfig(username: "proxyuser", password: Password);

        Assert.True(f.Service.VerifyCredentials("proxyuser", Password));
        Assert.Equal(1, f.Service.Pbkdf2Derivations);
        Assert.True(f.Service.VerifyCredentials("proxyuser", Password)); // served from the cache
        Assert.Equal(1, f.Service.Pbkdf2Derivations);

        Assert.False(f.Service.VerifyCredentials("proxyuser", "wrong-password-123"));
        Assert.False(f.Service.VerifyCredentials("someoneelse", Password)); // cache hit, username still checked

        f.Service.UpdateConfig(password: "another-long-password");
        var before = f.Service.Pbkdf2Derivations;
        Assert.False(f.Service.VerifyCredentials("proxyuser", Password)); // the old one is gone, cache included
        Assert.Equal(before + 1, f.Service.Pbkdf2Derivations);
        Assert.True(f.Service.VerifyCredentials("proxyuser", "another-long-password"));
        Assert.Equal(before + 2, f.Service.Pbkdf2Derivations);
    }

    [Fact]
    public async Task Verify_Without_Credentials_Fails()
    {
        await using var f = new Fixture();
        Assert.False(f.Service.VerifyCredentials("", ""));
    }

    // ---- device gate ------------------------------------------------------------------------

    [Fact]
    public async Task Authorizer_All_Mode_Admits_Members_And_Persisted_Assignments()
    {
        await using var f = new Fixture();
        Assert.Equal(new("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "laptop"), f.Service.AuthorizeSource(IPAddress.Parse("100.64.0.2")));
        Assert.Equal("phone", f.Service.AuthorizeSource(IPAddress.Parse("100.64.0.3"))?.Name); // not live — the persisted IP
    }

    [Fact]
    public async Task Authorizer_Selected_Mode_Requires_Membership()
    {
        await using var f = new Fixture();
        f.Service.UpdateConfig(allowMode: ProxyAllowMode.Selected, allowedDevices: [NodeB]);
        Assert.Null(f.Service.AuthorizeSource(IPAddress.Parse("100.64.0.2")));
        Assert.NotNull(f.Service.AuthorizeSource(IPAddress.Parse("100.64.0.3")));
    }

    [Fact]

    public async Task ReplaceAllowedDeviceNodeId_Moves_The_Entry_And_Persists()
    {
        // #197: a join-link re-issue rotates the node id; the selected-mode allow-list must follow it, or the device
        // silently loses proxy access while keeping its overlay IP.
        await using var f = new Fixture();
        f.Service.UpdateConfig(allowMode: ProxyAllowMode.Selected, allowedDevices: [NodeA.ToUpperInvariant(), NodeB]);
        const string NodeNew = "11111111111111111111111111111111";

        Assert.True(f.Service.ReplaceAllowedDeviceNodeId(NodeA, NodeNew));

        Assert.Equal(new[] { NodeNew, NodeB }, f.Service.Config.AllowedDevices); // position kept, casing normalized
        Assert.DoesNotContain(NodeA, f.Service.Config.AllowedDevices);

        await using var reloaded = new ProxyService(f.Dir.Path, () => [.. f.Members], f.Clients); // the file is the truth
        Assert.Equal(new[] { NodeNew, NodeB }, reloaded.Config.AllowedDevices);
    }

    [Fact]
    public async Task ReplaceAllowedDeviceNodeId_Is_A_No_Op_When_The_Old_Id_Is_Not_Listed()
    {
        await using var f = new Fixture();
        f.Service.UpdateConfig(allowMode: ProxyAllowMode.Selected, allowedDevices: [NodeB]);
        var path = System.IO.Path.Combine(f.Dir.Path, "proxy.json");
        var before = File.ReadAllText(path);

        Assert.False(f.Service.ReplaceAllowedDeviceNodeId(NodeA, "11111111111111111111111111111111"));

        Assert.Equal(before, File.ReadAllText(path)); // a no-op must not rewrite the file
        Assert.Equal(new[] { NodeB }, f.Service.Config.AllowedDevices);
    }

    [Fact]
    public async Task Authorizer_Accepts_The_Rotated_Node_Id_Once_The_Allow_List_Moved()
    {
        await using var f = new Fixture();
        f.Service.UpdateConfig(allowMode: ProxyAllowMode.Selected, allowedDevices: [NodeA]);
        var laptop = f.Clients.GetClients().Single(c => c.Name == "laptop");

        var cfg = f.Clients.RotateClientIdentity(laptop.ClientId, "vps.example.com"); // keeps the overlay IP
        Assert.NotNull(cfg.NodeKeyHex);
        var rotated = f.Clients.GetClients().Single(c => c.ClientId == laptop.ClientId);
        f.Members.RemoveAll(m => m.NodeIdHex == NodeA); // the host's rotation wiring evicts the old identity

        Assert.Null(f.Service.AuthorizeSource(IPAddress.Parse("100.64.0.2"))); // the stale allow-list still names the old id
        f.Service.ReplaceAllowedDeviceNodeId(NodeA, rotated.NodeIdHex);
        var peer = f.Service.AuthorizeSource(IPAddress.Parse("100.64.0.2"));
        Assert.NotNull(peer);
        Assert.Equal((rotated.NodeIdHex, "laptop"), (peer!.DeviceId, peer.Name));
    }

    [Fact]
    public async Task Authorizer_Rejects_Unknown_Revoked_And_The_Server_Node()
    {
        await using var f = new Fixture();
        Assert.Null(f.Service.AuthorizeSource(IPAddress.Parse("100.64.0.99")));                // unknown ip
        f.Members.Add(new MemberSnapshot(NodeGhost, "ghost", "100.64.0.50", DateTime.UtcNow, null, false, "1.0"));
        Assert.Null(f.Service.AuthorizeSource(IPAddress.Parse("100.64.0.50")));                // live but no record
        Assert.Null(f.Service.AuthorizeSource(IPAddress.Parse("100.64.0.1")));                 // the server's own node (by name)

        var laptop = f.Clients.GetClients().Single(c => c.Name == "laptop");
        f.Clients.RevokeClient(laptop.ClientId);
        Assert.Null(f.Service.AuthorizeSource(IPAddress.Parse("100.64.0.2")));                 // revoked — immediately
    }

    [Fact]
    public async Task Authorizer_Rejects_The_Server_Node_By_Its_Node_Id_Too()
    {
        await using var f = new Fixture();
        var node = new FakeNode { NodeIdHex = NodeB };
        node.StartupTcs.SetResult();
        await f.Service.AttachServerNode(node.Source);
        Assert.Null(f.Service.AuthorizeSource(IPAddress.Parse("100.64.0.3")));
    }

    [Fact]
    public async Task Authorizer_Hides_Only_The_Self_Name_Forms_And_Serves_Prefixed_User_Devices()
    {
        // The #189 self-gate: exact "server", the suffixed self-name "server-<8 hex>" and the attached node id are the
        // server's own; a user device merely STARTING with "server-" is served — the old prefix match would have eaten it.
        await using var f = new Fixture();
        const string NodeRoom = "ffffffffffffffffffffffffffffffff";
        const string NodeSuffix = "fefefefefefefefefefefefefefefefe";
        f.Clients.EnsureClient("server-room", NodeRoom, "00");
        f.Clients.EnsureClient("server-12345678", NodeSuffix, "00");
        f.Clients.SetAssignedIp(NodeRoom, "100.64.0.60");
        f.Clients.SetAssignedIp(NodeSuffix, "100.64.0.61");
        f.Members.Add(new MemberSnapshot(NodeRoom, "server-room", "100.64.0.60", DateTime.UtcNow, null, false, "1.0"));
        f.Members.Add(new MemberSnapshot(NodeSuffix, "server-12345678", "100.64.0.61", DateTime.UtcNow, null, false, "1.0"));

        var node = new FakeNode { NodeIdHex = NodeSelf }; // attached identity = the fixture's own "server" device
        node.StartupTcs.SetResult();
        await f.Service.AttachServerNode(node.Source);

        Assert.NotNull(f.Service.AuthorizeSource(IPAddress.Parse("100.64.0.60"))); // server-room — a user device, served
        Assert.Null(f.Service.AuthorizeSource(IPAddress.Parse("100.64.0.61")));     // server-12345678 — the suffixed self-name, hidden
        Assert.Null(f.Service.AuthorizeSource(IPAddress.Parse("100.64.0.1")));      // the "server" row (node id match), hidden
    }

    // ---- lifecycle --------------------------------------------------------------------------

    [Fact]
    public async Task Enable_Listens_Port_Change_Rebinds_Disable_Stops()
    {
        await using var f = new Fixture();
        var node = new FakeNode();
        node.StartupTcs.SetResult();
        await f.Service.AttachServerNode(node.Source);
        Assert.Equal(ProxyStatus.Stopped, f.Service.Status.State);

        var p1 = FreePort();
        f.Service.UpdateConfig(enabled: true, port: p1, username: "proxyuser", password: Password);
        var st = f.Service.Status;
        Assert.Equal(ProxyStatus.Listening, st.State);
        Assert.Equal($"127.0.0.1:{p1}", EndpointOf(st, "socks5"));
        Assert.True(await CanConnect(p1));

        var p2 = FreePort();
        f.Service.UpdateConfig(port: p2);
        Assert.Equal($"127.0.0.1:{p2}", EndpointOf(f.Service.Status, "socks5"));
        Assert.True(await CanConnect(p2));
        Assert.False(await CanConnect(p1));

        f.Service.UpdateConfig(enabled: false);
        Assert.Equal(ProxyStatus.Stopped, f.Service.Status.State);
        Assert.Null(EndpointOf(f.Service.Status, "socks5"));
        Assert.False(await CanConnect(p2));
        Assert.Contains(f.Logs, l => l.Contains("[proxy] enabled"));
        Assert.Contains(f.Logs, l => l.Contains("[proxy] disabled"));
    }

    [Fact]
    public async Task Binds_After_Startup_When_Already_Enabled_And_Follows_Overlay_Ip_Changes()
    {
        await using var f = new Fixture();
        var port = FreePort();
        f.Service.UpdateConfig(enabled: true, port: port, username: "proxyuser", password: Password);
        Assert.Equal(ProxyStatus.Unavailable, f.Service.Status.State); // no server node attached yet

        var node = new FakeNode { View = new(ServerNodeStatus.Starting, null, null) };
        var attached = f.Service.AttachServerNode(node.Source);
        node.View = new(ServerNodeStatus.Up, IPAddress.Loopback, null);
        node.StartupTcs.SetResult();
        await attached;
        Assert.Equal($"127.0.0.1:{port}", EndpointOf(f.Service.Status, "socks5"));

        // a reassignment rebinds on the new address (stand-in: the IPv6 loopback)
        node.View = new(ServerNodeStatus.Up, IPAddress.IPv6Loopback, null);
        node.RaiseOverlayIpChanged(IPAddress.IPv6Loopback);
        Assert.Equal(new IPEndPoint(IPAddress.IPv6Loopback, port).ToString(), EndpointOf(f.Service.Status, "socks5"));
    }

    [Fact]
    public async Task Server_Node_Not_Up_Reports_Unavailable_With_Reason()
    {
        await using var f = new Fixture();
        var node = new FakeNode { View = new(ServerNodeStatus.Disabled, null, "no /dev/net/tun") };
        node.StartupTcs.SetResult();
        await f.Service.AttachServerNode(node.Source);

        f.Service.UpdateConfig(enabled: true, port: FreePort(), username: "proxyuser", password: Password);
        var st = f.Service.Status;
        Assert.Equal(ProxyStatus.Unavailable, st.State);
        Assert.Null(EndpointOf(st, "socks5"));
        Assert.Contains("no /dev/net/tun", st.Reason);
    }

    [Fact]
    public async Task Http_Toggle_Binds_Only_Http_And_Joins_Socks_For_A_Two_Listener_Status()
    {
        await using var f = new Fixture();
        var node = new FakeNode();
        node.StartupTcs.SetResult();
        await f.Service.AttachServerNode(node.Source);

        var hp = FreePort();
        f.Service.UpdateConfig(httpEnabled: true, httpPort: hp, username: "proxyuser", password: Password); // socks stays off — independent toggle
        var st = f.Service.Status;
        Assert.Equal(ProxyStatus.Listening, st.State);
        Assert.Null(EndpointOf(st, "socks5"));
        Assert.Equal($"127.0.0.1:{hp}", EndpointOf(st, "http"));
        Assert.True(await CanConnect(hp));

        var sp = FreePort();
        f.Service.UpdateConfig(enabled: true, port: sp); // enabling socks adds a second listener without touching the http one
        st = f.Service.Status;
        Assert.Equal(2, st.Listeners.Count);
        Assert.Equal($"127.0.0.1:{sp}", EndpointOf(st, "socks5"));
        Assert.Equal($"127.0.0.1:{hp}", EndpointOf(st, "http"));

        f.Service.UpdateConfig(httpEnabled: false); // and the http side stops on its own again
        st = f.Service.Status;
        Assert.Single(st.Listeners);
        Assert.Null(EndpointOf(st, "http"));
        Assert.True(await CanConnect(sp));
    }

    [Fact]
    public async Task Http_Only_Config_Unavailable_Without_A_Server_Node()
    {
        await using var f = new Fixture(); // no server node attached at all
        f.Service.UpdateConfig(httpEnabled: true, httpPort: FreePort(), username: "proxyuser", password: Password);
        var st = f.Service.Status;
        Assert.Equal(ProxyStatus.Unavailable, st.State);
        Assert.Empty(st.Listeners);
        Assert.Contains("waiting for the embedded server node", st.Reason!);
    }

    [Fact]
    public async Task Old_Format_Proxy_Json_Loads_Http_Defaults()
    {
        await using var f = new Fixture(); // a proxy.json with no httpEnabled / httpPort keys at all
        File.WriteAllText(Path.Combine(f.Dir.Path, "proxy.json"),
            "{\"enabled\":false,\"port\":2080,\"username\":\"old\",\"password\":{\"saltB64\":\"AAAAAAAAAAAAAAAAAAAAAA==\",\"hashB64\":\"AQEBAQEBAQEBAQEBAQEBAQ==\",\"iterations\":1000},\"allowMode\":\"all\",\"allowedDevices\":[]}");
        await using var s = f.Create();
        Assert.Equal(2080, s.Config.Port); // the old fields still load…
        Assert.False(s.Config.HttpEnabled); // …and the new ones fall back to defaults (off, 3128)
        Assert.Equal(ProxyConfig.DefaultHttpPort, s.Config.HttpPort);
    }

    [Fact]
    public async Task Http_Port_Validation_Matches_The_Socks_Rules()
    {
        await using var f = new Fixture(reserved: [7443]);
        Assert.Throws<ArgumentException>(() => f.Service.UpdateConfig(httpPort: 80)); // range…
        Assert.Throws<ArgumentException>(() => f.Service.UpdateConfig(httpPort: 65_536)); // …range…
        Assert.Throws<ArgumentException>(() => f.Service.UpdateConfig(httpPort: 7443)); // …and reserved server ports

        var ex = Assert.Throws<ArgumentException>(() => f.Service.UpdateConfig(port: 2080, httpPort: 2080)); // and the two protocols never share one
        Assert.Contains("share a port", ex.Message);
    }

    [Fact]
    public async Task Enabling_Http_Without_Credentials_Is_Rejected()
    {
        await using var f = new Fixture();
        Assert.Throws<ArgumentException>(() => f.Service.UpdateConfig(httpEnabled: true)); // the credential rule covers both toggles…
        Assert.False(f.Service.Config.HttpEnabled);

        File.WriteAllText(Path.Combine(f.Dir.Path, "proxy.json"), "{\"httpEnabled\":true,\"port\":1080}");
        await using var s = f.Create(); // …and a hand-edited file cannot boot the http listener without credentials either
        Assert.False(s.Config.HttpEnabled);
    }

    [Fact]
    public async Task Bind_Failure_Is_Unavailable_Not_Fatal()
    {
        await using var f = new Fixture();
        var node = new FakeNode();
        node.StartupTcs.SetResult();
        await f.Service.AttachServerNode(node.Source);

        var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        try
        {
            var port = ((IPEndPoint)blocker.LocalEndpoint).Port;
            f.Service.UpdateConfig(enabled: true, port: port, username: "proxyuser", password: Password);
            var st = f.Service.Status;
            Assert.Equal(ProxyStatus.Unavailable, st.State);
            Assert.Contains("cannot bind", st.Reason);
        }
        finally
        {
            blocker.Stop();
        }
    }

    [Fact]
    public async Task Planted_Loose_Tmp_Cannot_Keep_Its_Mode()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // POSIX modes only
        }

        await using var f = new Fixture();
        var path = Path.Combine(f.Dir.Path, "proxy.json");
        File.WriteAllText(path + ".tmp", "planted"); // #211: a pre-existing tmp would keep its mode until the late chmod
        File.SetUnixFileMode(path + ".tmp", UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        f.Service.UpdateConfig(username: "proxyuser", password: Password);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        Assert.False(File.Exists(path + ".tmp")); // deleted by the writer, never adopted
    }

    // ---- the credential-shape gate (#277) ---------------------------------------------------------------------

    private static string ValidSaltB64() => Convert.ToBase64String(Enumerable.Repeat((byte)5, 16).ToArray());

    private static string ValidHashB64() => Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray());

    private static string ShapeJson(string saltB64, string hashB64, int iterations, int port) =>
        JsonSerializer.Serialize(new
        {
            enabled = true,
            port,
            httpEnabled = false,
            username = "proxyuser",
            password = new { saltB64, hashB64, iterations },
        });

    /// <summary>Writes the given credential shape as proxy.json and loads a service over it (the same file the
    /// web layer persisted, as if hand-edited while the server slept).</summary>
    private static (ProxyService Service, Fixture Fx) LoadShape(string saltB64, string hashB64, int iterations)
    {
        var f = new Fixture();
        File.WriteAllText(Path.Combine(f.Dir.Path, "proxy.json"), ShapeJson(saltB64, hashB64, iterations, FreePort()));
        return (f.Create(), f);
    }

    [Theory]
    [InlineData("", "empty hash decoded to zero bytes — FixedTimeEquals(empty, empty) was the fail-open (#277)")]
    [InlineData("   ", "whitespace-only base64 decodes to empty too")]
    public async Task Empty_Or_Blank_Hash_Turns_The_Proxy_Off_And_Never_Verifies(string hashB64, string why)
    {
        _ = why;
        var (svc, f) = LoadShape(ValidSaltB64(), hashB64, FastIterations);
        await using (f)
        await using (svc)
        {
            Assert.False(svc.Config.Enabled); // proxy off at load — not a credential to verify against
            Assert.Contains(f.Logs, l => l.Contains("credential shape invalid", StringComparison.Ordinal) && l.Contains("proxy off", StringComparison.Ordinal));
            Assert.False(svc.VerifyCredentials("proxyuser", Password)); // username alone must never pass
            Assert.Equal(0, svc.Pbkdf2Derivations); // and never burn CPU verifying
        }
    }

    [Theory]
    [InlineData("AAAAAAAA", null, "8-byte salt")]                                        // 6 bytes decoded
    [InlineData(null, "AAAAAAAAAAAAAAAA", "16-byte hash")]                                // 6 bytes decoded
    [InlineData("!!not base64!!", null, "non-base64 salt")]
    public async Task Wrong_Salt_Or_Hash_Shape_Turns_The_Proxy_Off(string? saltB64, string? hashB64, string why)
    {
        _ = why;
        var (svc, f) = LoadShape(saltB64 ?? ValidSaltB64(), hashB64 ?? ValidHashB64(), FastIterations);
        await using (f)
        await using (svc)
        {
            Assert.False(svc.Config.Enabled);
            Assert.Contains(f.Logs, l => l.Contains("proxy off", StringComparison.Ordinal));
            Assert.False(svc.VerifyCredentials("proxyuser", Password));
        }
    }

    [Theory]
    [InlineData(999, false)]      // below the inclusive lower bound
    [InlineData(5_000_001, false)] // a synchronous verify would burn minutes of CPU per attempt
    [InlineData(1_000, true)]     // inclusive bounds: the FastIterations fixtures stay verifiable
    [InlineData(5_000_000, true)]
    public async Task Iterations_Outside_The_Bounds_Turn_The_Proxy_Off(int iterations, bool expectEnabled)
    {
        var (svc, f) = LoadShape(ValidSaltB64(), ValidHashB64(), iterations);
        await using (f)
        await using (svc)
        {
            Assert.Equal(expectEnabled, svc.Config.Enabled);
            if (!expectEnabled)
            {
                Assert.Contains(f.Logs, l => l.Contains("proxy off", StringComparison.Ordinal));
                Assert.False(svc.VerifyCredentials("proxyuser", Password));
                Assert.Equal(0, svc.Pbkdf2Derivations);
            }
        }
    }

    [Fact]
    public async Task Verify_Ignores_A_Corrupt_Shape_Even_When_The_File_Only_Carries_It()
    {
        // The load gate already disables; this pins the depth guard: even reached directly, a corrupt shape
        // returns false without ever starting a PBKDF2 derivation.
        var (svc, f) = LoadShape(ValidSaltB64(), "", FastIterations);
        await using (f)
        await using (svc)
        {
            Assert.False(svc.VerifyCredentials("proxyuser", Password));
            Assert.False(svc.VerifyCredentials("proxyuser", "any"));
            Assert.Equal(0, svc.Pbkdf2Derivations);
        }
    }
}
