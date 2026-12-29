using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using IdNet.Core.Coordination;
using IdNet.Core.Security;
using IdNet.Server;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #278: the /api/events SSE stream revalidates its TOTP session on every keepalive tick. A stream
/// opened before <c>POST /api/security/totp/disable</c> (which drops every session) or before the session expires
/// terminates within one keepalive interval and stops delivering events; a still-valid session streams uninterrupted.
/// Follows the AuthWebApiTests harness: a real <see cref="WebServer"/> on port 0 over a directly-constructed
/// <see cref="SecurityService"/> with an injectable clock; <c>EventsKeepaliveMs: 200</c> keeps the ticks test-fast
/// (production stays at the pinned 15 s ping).</summary>
public sealed class EventsSseRevocationTests : IAsyncLifetime
{
    private const string Token = "sse-revocation-test-token";

    private readonly List<Func<Task>> _cleanup = [];
    private string _root = null!;

    public ValueTask InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), $"idnet-sserev-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var f in _cleanup)
        {
            try { await f(); } catch { /* best effort */ }
        }

        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    // ---- harness -------------------------------------------------------------------------------

    private sealed record Fixture(SecurityService Svc, WebServer Web, InMemoryNetworkRegistry Registry, HttpClient Http);

    private Fixture StartServer(Func<DateTimeOffset> clock)
    {
        var dir = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var svc = new SecurityService(Path.Combine(dir, "security.json"), clock: clock);
        var registry = new InMemoryNetworkRegistry();
        var web = new WebServer(new WebOptions(0, Token, registry, new ClientStore(null, new byte[32]),
            Security: svc, EventsKeepaliveMs: 200));
        web.Start();
        var http = new HttpClient { BaseAddress = new Uri(web.BaseUrl), Timeout = TimeSpan.FromSeconds(30) };
        _cleanup.Add(() => { http.Dispose(); return Task.CompletedTask; });
        _cleanup.Add(async () => await web.DisposeAsync());
        _cleanup.Add(() => { svc.Dispose(); return Task.CompletedTask; });
        return new Fixture(svc, web, registry, http);
    }

    /// <summary>Setup→confirm on the shared service, then a web login with a code for the test clock — returns the
    /// session token the stream and the disable call authenticate with, plus the active secret for minting more codes.</summary>
    private static async Task<(string Session, byte[] Secret)> LoginAsync(Fixture f, Func<DateTimeOffset> clock)
    {
        var (secretB32, _) = f.Svc.Setup();
        Assert.True(Totp.TryBase32Decode(secretB32, out var secret));
        Assert.True(f.Svc.Confirm(Totp.Code(secret, clock().ToUnixTimeSeconds())));
        var body = new StringContent(JsonSerializer.Serialize(new { token = Token, code = Totp.Code(secret, clock().ToUnixTimeSeconds()) }), Encoding.UTF8, "application/json");
        using var res = await f.Http.PostAsync("/api/auth/login", body);
        var raw = await res.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return (JsonDocument.Parse(raw).RootElement.GetProperty("session").GetString()!, secret);
    }

    /// <summary>Opens the SSE stream over its own infinite-timeout client (query credential, as EventSource must) and
    /// waits for the connect banner. The response and reader are registered for cleanup.</summary>
    private async Task<(HttpClient Sse, StreamReader Reader)> OpenSseAsync(Fixture f, string query)
    {
        var sse = new HttpClient { BaseAddress = f.Http.BaseAddress, Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/events" + query);
        var res = await sse.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("text/event-stream", res.Content.Headers.ContentType?.MediaType);
        var reader = new StreamReader(await res.Content.ReadAsStreamAsync());
        _cleanup.Add(() => { res.Dispose(); reader.Dispose(); sse.Dispose(); return Task.CompletedTask; });
        Assert.Equal(": connected", await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5))); // the endpoint's flush-on-connect marker
        return (sse, reader);
    }

    // ---- revocation closes the stream ------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Disable_During_An_Open_Stream_Terminates_It_Within_One_Keepalive()
    {
        var now = new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
        var f = StartServer(() => now);
        var (session, secret) = await LoginAsync(f, () => now);
        var (_, reader) = await OpenSseAsync(f, "?session=" + Uri.EscapeDataString(session));

        // the stream is alive: a presence event rides it
        f.Registry.UpsertDevice(new DeviceStatus("cafe00000000", "phone", "100.64.1.9", Online: true, LastSeenUtc: DateTime.UtcNow));
        Assert.Contains("event: presence", await ReadUntilAsync(reader, "data:"));

        // the operator turns 2FA off — the endpoint that clears every session, this one included. The login spent the
        // current step's code (#314 replay guard), so disable uses the next step's, still inside the ±1 window.
        using (var res = await f.Http.SendAsync(SignedPost("/api/security/totp/disable", session, new { code = Totp.Code(secret, now.ToUnixTimeSeconds() + Totp.PeriodSeconds) })))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }

        // within one keepalive tick the revalidation fails and the response completes — draining the trailing record
        // separator and at most one in-flight ping, the stream ends (null). It never ends while a session lives.
        Assert.Null(await ReadToCloseAsync(reader));
        // …and no further event can reach this stream (it is closed; the handlers unsubscribed)
        f.Registry.UpsertDevice(new DeviceStatus("cafe00000001", "phone", "100.64.1.10", Online: false, LastSeenUtc: DateTime.UtcNow));
        Assert.Null(await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(1))); // closed stays closed — no new data line
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Session_Expiry_Closes_The_Stream_Even_Though_It_Keeps_Reading_It()
    {
        var now = new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
        var f = StartServer(() => now);
        var (session, _) = await LoginAsync(f, () => now);
        var (_, reader) = await OpenSseAsync(f, "?session=" + Uri.EscapeDataString(session));

        // the clock passes the session TTL *while the stream streams* — reading it must not immortalize the session
        now = now + SecurityService.SessionTtl + TimeSpan.FromMinutes(1);

        Assert.Null(await ReadToCloseAsync(reader)); // closed within a tick or two (a ping already in flight is drained first)
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Valid_Session_Streams_Uninterrupted_Across_Several_Ticks()
    {
        var now = new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
        var f = StartServer(() => now);
        var (session, _) = await LoginAsync(f, () => now);
        var (_, reader) = await OpenSseAsync(f, "?session=" + Uri.EscapeDataString(session));

        f.Registry.UpsertDevice(new DeviceStatus("cafe00000002", "phone", "100.64.1.9", Online: true, LastSeenUtc: DateTime.UtcNow));
        Assert.Contains("event: presence", await ReadUntilAsync(reader, "data:"));

        var pings = 0;
        // #617 follow-up: outcome-based instead of a fixed 700 ms window — a contended box (cap=8 on a small
        // runner) can space the 200 ms keepalive pings out past a fixed window (the 4-core sim saw 1 ping in
        // 700 ms). Read until the 2nd ping lands: healthy runs exit after ~400 ms; the budget below is load-safe
        // slack for a starved box; a stream that closes still fails Assert.NotNull inside the loop.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(8);
        while (pings < 2 && DateTime.UtcNow < deadline)
        {
            var line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(line); // the stream stays open across every tick
            if (line == ": ping")
            {
                pings++;
            }
        }

        Assert.True(pings >= 2, $"expected repeated keepalives, saw {pings}");
    }

    // ---- helpers ---------------------------------------------------------------------------------

    /// <summary>Reads until end-of-stream (null) or timeout, skipping the trailing record separator and any ping that
    /// raced ahead of the revocation — the close signal is the null, whatever arrived before it.</summary>
    private static async Task<string?> ReadToCloseAsync(StreamReader reader)
    {
        while (true)
        {
            var line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3));
            if (line is null || line.StartsWith("data:"))
            {
                return line; // null = closed; a data line after revocation would be the bug
            }
        }
    }

    private static async Task<string> ReadUntilAsync(StreamReader reader, string needle)
    {
        var buf = "";
        string? line;
        do
        {
            line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(line); // the stream must stay open while we wait for the event
            buf += line + "\n";
        }
        while (!line.Contains(needle));

        return buf;
    }

    private static HttpRequestMessage SignedPost(string path, string session, object body)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session);
        return req;
    }
}
