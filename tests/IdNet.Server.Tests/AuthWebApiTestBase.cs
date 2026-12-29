using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using IdNet.Core;
using IdNet.Core.Coordination;
using IdNet.Core.Logging;
using IdNet.Core.Security;
using IdNet.Server;
using IdNet.Server.Web;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #617 step 4: the shared harness of the (split) AuthWebApi suite — the per-test temp root, the
/// cleanup list, the fresh loopback WebServer + SecurityService factory and the TOTP/JSON/SSE helpers the two
/// AuthWebApi* classes ride. Split out so the gate tests and the security-management tests run in their own
/// xUnit collections (the former single class was one serial chain).</summary>
public abstract class AuthWebApiTestBase : IAsyncLifetime
{
    protected const string Token = "auth-gate-test-token";

    private readonly List<Func<Task>> _cleanup = [];
    private string _root = null!;

    public ValueTask InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), $"idnet-authweb-{Guid.NewGuid():N}");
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

    /// <summary>A fresh loopback WebServer + SecurityService pair with an injectable clock. Pass wireSecurity:false for the
    /// no-service shape (login 503, legacy behavior); <paramref name="trust"/> installs forwarded-headers processing (see
    /// <see cref="TrustLoopbackProxy"/>); <paramref name="log"/> receives the service's log lines; <paramref name="uptime"/>
    /// wires the process clock behind /api/auth/status's uptimeSeconds (#437) — null keeps the host's construction fallback;
    /// <paramref name="seedSecurity"/> writes content to security.json before the service is built (for testing corrupt-file
    /// fail-closed, #439). The returned HttpClient targets that server only.</summary>
    protected (SecurityService? Svc, WebServer Web, HttpClient Http) StartServer(Func<DateTimeOffset>? clock = null, bool wireSecurity = true, JoinLinkStore? joinLinks = null,
        ProxyTrustState? trust = null, Action<LogLevel, string>? log = null, Func<TimeSpan>? uptime = null, string? seedSecurity = null)
    {
        var dir = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var securityPath = Path.Combine(dir, "security.json");
        if (seedSecurity is not null)
        {
            File.WriteAllText(securityPath, seedSecurity);
        }

        var svc = new SecurityService(securityPath, clock: clock, log: log);
        var web = new WebServer(new WebOptions(0, Token, new InMemoryNetworkRegistry(), new ClientStore(null, new byte[32]),
            joinLinks, Security: wireSecurity ? svc : null, TrustProxy: trust, Uptime: uptime));
        web.Start();
        var http = new HttpClient { BaseAddress = new Uri(web.BaseUrl), Timeout = TimeSpan.FromSeconds(30) };
        _cleanup.Add(() => { http.Dispose(); return Task.CompletedTask; });
        _cleanup.Add(async () => await web.DisposeAsync());
        _cleanup.Add(() => { svc.Dispose(); return Task.CompletedTask; });
        return (svc, web, http);
    }

    /// <summary>Drives setup→confirm against the directly-held service and returns the decoded active secret so tests can
    /// mint valid codes for their (possibly fake) clock. The web layer sees the flip through the shared instance.</summary>
    protected static byte[] EnableTotp(SecurityService svc, Func<DateTimeOffset> clock)
    {
        var (secretB32, _) = svc.Setup();
        Assert.True(Totp.TryBase32Decode(secretB32, out var secret));
        Assert.True(svc.Confirm(Totp.Code(secret, clock().ToUnixTimeSeconds())));
        Assert.True(svc.Enabled);
        return secret;
    }

    protected static string OtherCode(string code) => // a code guaranteed different from `code` itself
        ((int.Parse(code, System.Globalization.CultureInfo.InvariantCulture) + 123_457) % 1_000_000).ToString("D6");

    protected static async Task<(HttpStatusCode Status, JsonElement Json, string Raw)> SendJsonAsync(
        HttpClient http, HttpMethod method, string path, object? body = null, string? bearer = null)
    {
        using var req = new HttpRequestMessage(method, path)
        {
            Headers = { Authorization = bearer is null ? null! : new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer) },
            Content = body is null ? null : new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        using var res = await http.SendAsync(req);
        var raw = await res.Content.ReadAsStringAsync();
        return (res.StatusCode, JsonDocument.Parse(raw).RootElement.Clone(), raw);
    }

    /// <summary>Opens the SSE stream with the given query suffix and asserts it came up as an event-stream delivering the
    /// pinned ": connected" first line; disposes the response afterwards. Caller's HttpClient must have a finite timeout —
    /// this only ever reads the immediate connect banner.</summary>
    protected static async Task OpenSseStreamAsync(HttpClient http, string query)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/events" + query);
        using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("text/event-stream", res.Content.Headers.ContentType?.MediaType);
        using var reader = new StreamReader(await res.Content.ReadAsStreamAsync());
        Assert.Equal(": connected", await reader.ReadLineAsync()); // the endpoint's flush-on-connect marker
    }
}
