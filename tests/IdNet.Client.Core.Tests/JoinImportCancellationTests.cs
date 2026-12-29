using System.Net;
using System.Net.Sockets;
using System.Text;
using IdNet.Client.App;
using IdNet.Core.Coordination;
using Xunit;

namespace IdNet.Tests;

/// <summary>#106 — the cancellable join-link import (the seam JoinActivity uses for Back): the token passes through to
/// ClientConfig.FetchAsync, so cancelling mid-fetch throws OperationCanceledException and leaves the one-time link
/// unconsumed — nothing is stored and nothing is activated, which is exactly what makes "tap the link again" the
/// honest retry. A ready answer behaves like the single-argument form: the profile imports and activates.</summary>
public sealed class JoinImportCancellationTests
{
    private const string Key32 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"; // 32 bytes hex
    private const string ServerPub = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";

    private static string CfgJson() => new ClientConfig
    {
        Server = "203.0.113.7",
        ServerPubHex = ServerPub,
        Name = "phone",
        Network = "default",
        ClientId = "c-abc123",
        NodeKeyHex = Key32,
    }.ToJson();

    // The "Android's shape" bare ctor (ClientLogLevelCleanArchiveTests): temp paths, no Settings wired, nothing long-lived started.
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"idnet-joincancel-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Cancelling_Mid_Fetch_Throws_And_Consumes_Nothing()
    {
        var dir = TempDir();
        using var slow = new LoopbackServer(async _ =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10)); // the server stalls; the caller walks away first
            return (200, CfgJson());
        });
        var app = TestClientApp.Create(profilesPath: Path.Combine(dir, "profiles.json"));
        Assert.Null(app.ActiveProfile);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => app.ImportFromUrlAsync(slow.Prefix + "join/tok", cts.Token));
        Assert.Null(app.ActiveProfile); // the cancelled fetch stored nothing…
        Assert.False(File.Exists(Path.Combine(dir, "profiles.json"))); // …and no profile store was even written
        // The link was never redeemed: the server thread is still sleeping, no response was ever sent — a second caller
        // with the same URL still gets the config (the burn happens on a successful /config response only).
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Ready_Answer_Through_The_Overload_Imports_And_Activates()
    {
        var dir = TempDir();
        using var s = new LoopbackServer(_ => Task.FromResult((200, CfgJson())));
        var app = TestClientApp.Create(profilesPath: Path.Combine(dir, "profiles.json"));
        var profile = await app.ImportFromUrlAsync(s.Prefix + "join/tok", CancellationToken.None);
        Assert.Equal("phone", profile.Name);
        Assert.Equal("c-abc123", profile.ClientId);
        Assert.Equal(profile, app.ActiveProfile); // imported AND activated — same semantics as the single-argument form
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    /// <summary>Loopback HttpListener with an async path handler (ClientConfigTests' pattern, awaited so a stall parks
    /// no pool thread); the response write swallows the shutdown race — Dispose mid-stall is the normal test teardown.</summary>
    private sealed class LoopbackServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Func<string, Task<(int Status, string Body)>> _handler;

        public string Prefix { get; }

        public LoopbackServer(Func<string, Task<(int Status, string Body)>> handler)
        {
            _handler = handler;
            Prefix = $"http://127.0.0.1:{FreePort()}/";
            _listener.Prefixes.Add(Prefix);
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync(); }
                    catch { break; } // Stop() mid-wait
                    var (status, body) = await _handler(ctx.Request.Url!.AbsolutePath);
                    try
                    {
                        var bytes = Encoding.UTF8.GetBytes(body);
                        ctx.Response.StatusCode = status;
                        await ctx.Response.OutputStream.WriteAsync(bytes);
                        ctx.Response.Close();
                    }
                    catch { /* disposed mid-stall — the expected teardown of the stall test */ }
                }
            });
        }

        public void Dispose()
        {
            try { _listener.Stop(); } catch { /* already stopped */ }
            try { _listener.Close(); } catch { /* already closed */ }
        }
    }
}
