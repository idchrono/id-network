using System.Net;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>JoinLinkStore (plan join-links): the token IS the credential (it hands over the device's private
/// key), so the store pins the protections — single-use with atomic redemption, TTL expiry, revocation check
/// at redeem, sweep, pending cap, 128-bit base64url tokens. In-memory only: nothing here may persist.</summary>
public class JoinLinkTests
{
    private const string Key32 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string ServerPub = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";

    private static ClientConfig Cfg(string clientId = "c-abc123", string network = "default") => new()
    {
        Server = "203.0.113.7",
        ServerPubHex = ServerPub,
        Network = network,
        ClientId = clientId,
        NodeKeyHex = Key32,
    };

    private static bool AlwaysUsable(string clientId) => true;

    [Fact]
    public void Create_Redeems_Once_With_The_Stored_Config()
    {
        var store = new JoinLinkStore();
        var (token, expires) = store.Create(Cfg());
        Assert.Matches("^[A-Za-z0-9_-]{22}$", token); // 128 bits, base64url, no padding
        Assert.InRange(expires - DateTime.UtcNow, TimeSpan.FromSeconds(9 * 60), TimeSpan.FromSeconds(11 * 60)); // default TTL is 10 min

        var (cfg, error) = store.Redeem(token, AlwaysUsable);
        Assert.Null(error);
        Assert.NotNull(cfg);
        Assert.Equal("c-abc123", cfg!.ClientId);
        Assert.Equal(Key32, cfg.NodeKeyHex);
        Assert.Equal(ServerPub, cfg.ServerPubHex); // the redeemed config carries the server's static public key verbatim

        var (again, againError) = store.Redeem(token, AlwaysUsable); // single-use: second redemption is dead
        Assert.Null(again);
        Assert.NotNull(againError);
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void Redeem_Unknown_Token_Fails()
    {
        var store = new JoinLinkStore();
        var (cfg, error) = store.Redeem("nope-nope-nope-1234", AlwaysUsable);
        Assert.Null(cfg);
        Assert.Equal("unknown join link", error);
    }

    [Fact]
    public void Expired_Link_Fails_And_Is_Dropped()
    {
        var store = new JoinLinkStore();
        var (token, _) = store.Create(Cfg(), ttl: TimeSpan.FromMilliseconds(50));
        Thread.Sleep(120);
        var (cfg, error) = store.Redeem(token, AlwaysUsable);
        Assert.Null(cfg);
        Assert.Equal("the join link has expired", error);
        Assert.Equal(0, store.Count); // expiry is consuming, not probe-able
    }

    [Fact]
    public void Revoked_Client_Is_Rejected_And_The_Link_Is_Consumed()
    {
        var store = new JoinLinkStore();
        var (token, _) = store.Create(Cfg(clientId: "c-doomed"));

        var (cfg, error) = store.Redeem(token, _ => false); // the device was revoked in the meantime
        Assert.Null(cfg);
        Assert.Equal("the device was revoked before its join link was used", error);

        var (again, againError) = store.Redeem(token, AlwaysUsable); // burned anyway — revocation is final
        Assert.Null(again);
        Assert.NotNull(againError);
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void Sweep_Drops_Expired_Entries()
    {
        var store = new JoinLinkStore();
        store.Create(Cfg("c-one"), ttl: TimeSpan.FromMilliseconds(30));
        store.Create(Cfg("c-two"), ttl: TimeSpan.FromMinutes(5));
        Thread.Sleep(80);
        store.Sweep();
        Assert.Equal(1, store.Count);
    }

    [Fact]
    public void Cap_Rejects_Create_At_MaxPending_And_Sweep_Frees_A_Slot()
    {
        var store = new JoinLinkStore();
        for (var i = 0; i < JoinLinkStore.MaxPending - 1; i++)
        {
            store.Create(Cfg($"c-{i:x6}"), ttl: TimeSpan.FromHours(1));
        }

        store.Create(Cfg("c-expiring"), ttl: TimeSpan.FromMilliseconds(30)); // brings the table to the cap
        Assert.Equal(JoinLinkStore.MaxPending, store.Count);

        var ex = Assert.Throws<InvalidOperationException>(() => store.Create(Cfg()));
        Assert.Contains("too many pending join links", ex.Message);

        Thread.Sleep(80);
        store.Sweep(); // frees the expired slot
        Assert.Equal(JoinLinkStore.MaxPending - 1, store.Count);
        store.Create(Cfg("c-after-sweep")); // the freed slot is usable again
        Assert.Equal(JoinLinkStore.MaxPending, store.Count);
    }

    [Fact]
    public void Tokens_Are_Unique()
    {
        var store = new JoinLinkStore();
        var tokens = new HashSet<string>();
        for (var i = 0; i < 200; i++)
        {
            var (token, _) = store.Create(Cfg($"c-{i:x6}"), ttl: TimeSpan.FromMinutes(5));
            Assert.Matches("^[A-Za-z0-9_-]{22}$", token);
            Assert.True(tokens.Add(token), "token collision");
        }
    }

    [Fact]
    public async Task Concurrent_Redeems_Deliver_The_Key_Exactly_Once()
    {
        // The token hands over a PRIVATE key — "single-use (atomic)" is a security property, not a nicety:
        // no interleaving may let two importers (phone + desktop, two tabs) both receive the config.
        var store = new JoinLinkStore();
        var (token, _) = store.Create(Cfg());
        var results = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(() => store.Redeem(token, AlwaysUsable))));
        var winners = results.Count(r => r.Cfg is not null);
        Assert.Equal(1, winners);
        Assert.All(results.Where(r => r.Cfg is null), r => Assert.NotNull(r.Error));
        Assert.Equal(0, store.Count); // the key is gone from RAM after the race, whoever won it
    }

    [Fact]
    public void IsLive_Is_Non_Consuming_And_Tracks_Expiry()
    {
        var store = new JoinLinkStore();
        var (token, _) = store.Create(Cfg(), ttl: TimeSpan.FromMilliseconds(80));
        Assert.True(store.IsLive(token));
        Assert.True(store.IsLive(token)); // probing must not burn the link
        var (cfg, error) = store.Redeem(token, AlwaysUsable); // still redeemable after probing
        Assert.NotNull(cfg);
        Assert.Null(error);
        Assert.False(store.IsLive(token)); // redeemed -> dead
        Thread.Sleep(120);
        var (expired, _) = store.Create(Cfg("c-late"), ttl: TimeSpan.FromMilliseconds(10));
        Thread.Sleep(120);
        Assert.False(store.IsLive(expired)); // expired -> dead (without consuming)
    }

    [Fact]
    public void ReplaceFor_Burns_The_Clients_Links_And_Mints_For_The_New_Config()
    {
        // #197: the destructive re-issue. The rotation hands the store a config for the NEW identity, so every pending
        // link of that device must die — including a re-issued, never-redeemed one — and nobody else's link may move.
        var store = new JoinLinkStore();
        var oldA = store.Create(Cfg("c-phone"), ttl: TimeSpan.FromMinutes(5)).Token;
        var oldA2 = store.Create(Cfg("c-phone"), ttl: TimeSpan.FromMinutes(5)).Token; // a re-issue left this one pending
        var other = store.Create(Cfg("c-laptop"), ttl: TimeSpan.FromMinutes(5)).Token;
        var rotated = Cfg("c-phone") with { NodeKeyHex = new string('b', 64) };

        var (token, _) = store.ReplaceFor("c-phone", rotated, TimeSpan.FromMinutes(10));

        Assert.NotEqual(oldA, token);
        Assert.NotEqual(oldA2, token);
        Assert.Equal((false, (string?)JoinLinkStore.ReasonReplaced), store.Status(oldA));
        Assert.Equal((false, (string?)JoinLinkStore.ReasonReplaced), store.Status(oldA2));
        Assert.Null(store.Redeem(oldA, AlwaysUsable).Cfg); // burned, not merely shadowed
        Assert.Equal((true, (string?)null), store.Status(other)); // another device's link is untouched
        Assert.Equal(2, store.Count); // the other client's link + the new one

        var (cfg, error) = store.Redeem(token, AlwaysUsable);
        Assert.Null(error);
        Assert.Equal(rotated.NodeKeyHex, cfg!.NodeKeyHex);
        Assert.Equal(("c-phone", "203.0.113.7", ServerPub), (cfg.ClientId, cfg.Server, cfg.ServerPubHex));
    }

    [Fact]
    public void ReplaceFor_Answers_An_Already_Expired_Link_As_Expired()
    {
        var store = new JoinLinkStore();
        var (expired, _) = store.Create(Cfg("c-phone"), ttl: TimeSpan.FromMilliseconds(20));
        Thread.Sleep(80);

        store.ReplaceFor("c-phone", Cfg("c-phone"));

        Assert.Equal((false, (string?)JoinLinkStore.ReasonExpired), store.Status(expired)); // not "replaced"
    }

    // ---- the redemption endpoint stamps the update-signing key (spec #210) --------------------------------

    /// <summary>A minimal real web host around a live <see cref="JoinLinkStore"/> — the same wiring Program.cs gives
    /// <c>WebOptions.UpdateSignPublicKey</c> (null = downloads off / no key).</summary>
    private sealed class WebHost : IAsyncDisposable
    {
        private readonly WebServer _web;
        public readonly JoinLinkStore Links = new();
        public readonly ClientStore Clients;
        public readonly HttpClient Http;

        public WebHost(Func<string?>? updateSignPublicKey)
        {
            Clients = new ClientStore(path: null, serverPub: KeyPair.Generate().Public);
            _web = new WebServer(new WebOptions(0, "join-210-token", new InMemoryNetworkRegistry(), Clients, Links, UpdateSignPublicKey: updateSignPublicKey));
            _web.Start();
            Http = new HttpClient { BaseAddress = new Uri(_web.BaseUrl) };
        }

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await _web.DisposeAsync();
        }
    }

    [Fact]
    public async Task Config_Redemption_Stamps_The_Current_Update_Sign_Key()
    {
        const string Hex = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";
        await using var ex = new WebHost(() => Hex);
        var kp = KeyPair.Generate();
        var record = ex.Clients.EnsureClient("join-210", Identity.Display(kp.Id), kp.Public.ToHex()); // redemption checks the record against revocation
        var (token, _) = ex.Links.Create(Cfg(record.ClientId));

        using var res = await ex.Http.GetAsync($"/join/{token}/config");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = await res.Content.ReadAsStringAsync();
        Assert.Contains("\"updateSignPublicHex\":\"" + Hex + "\"", body, StringComparison.Ordinal); // camelCase wire name the clients parse
        Assert.Equal(Hex, ClientConfig.Parse(body).UpdateSignPublicHex);                            // and it survives Parse
    }

    [Fact]
    public async Task Config_Redemption_Without_A_Key_Holder_Answers_The_v1_Shape()
    {
        await using var ex = new WebHost(null);
        var kp = KeyPair.Generate();
        var record = ex.Clients.EnsureClient("join-210", Identity.Display(kp.Id), kp.Public.ToHex());
        var (token, _) = ex.Links.Create(Cfg(record.ClientId));

        using var res = await ex.Http.GetAsync($"/join/{token}/config");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = await res.Content.ReadAsStringAsync();
        Assert.DoesNotContain("updateSignPublicHex", body, StringComparison.Ordinal); // field absent — keyless servers emit the old config shape
        Assert.Null(ClientConfig.Parse(body).UpdateSignPublicHex);
    }
}
