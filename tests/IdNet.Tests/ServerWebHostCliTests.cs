using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace IdNet.Tests;

/// <summary>End-to-end web-UI boot on the real server binary after the spec #236 slim-down: the UI is started by
/// <c>--web-port [PORT]</c> (or env IDNET_WEB/IDNET_WEB_PORT), binds loopback by default (the --web-host flag/env is gone),
/// a bare flag defaults to 8787, and the loopback banner keeps its ssh -L hint with no beyond-loopback Warn. The settings-driven
/// BOOT application of task 02 is pinned below: a saved webHost moves the real bind (127.0.0.2 binds there NOT 127.0.0.1,
/// 0.0.0.0 earns the plain-HTTP-beyond-loopback Warn, a non-literal is ignored with its Warn and the boot stays on loopback)
/// and a saved trustProxy[] seeds the live ProxyTrustState, reported by the authed GET /api/settings/trust-proxy.
/// Runs like AdminTokenLogTests: ephemeral control/web ports, a temp data dir, the child's web-related
/// IDNET_* env scrubbed so a developer's shell cannot decide the outcome.</summary>
public sealed class ServerWebHostCliTests
{
    private const string Token = "web-bind-cli-test-token-012345678";

    [Fact]
    public async Task Web_Port_Zero_Serves_The_Admin_UI_On_Loopback_With_The_Tunnel_Hint()
    {
        var data = Directory.CreateTempSubdirectory("idnet-web-bind-").FullName;
        try
        {
            await using var run = await ServerRun.Start(["--data", data, "--tcp", "0", "--udp", "0", "--web-port", "0"],
                ("IDNET_WEB_TOKEN", Token));

            Assert.True(await run.WaitOut(l => l.Contains("web ui    : http://127.0.0.1:"), 45_000), run.Dump());
            var banner = run.OutSnapshot().First(l => l.Contains("web ui    : http://127.0.0.1:"));
            var port = int.Parse(Regex.Match(banner, @"http://127\.0\.0\.1:(\d+)").Groups[1].Value);

            Assert.Contains(run.OutSnapshot(), l => l.Contains("(remote access: ssh -L")); // loopback ⇒ the tunnel hint stays
            Assert.DoesNotContain(run.OutSnapshot(), l => l.Contains("reachable beyond loopback")); // no Warn on the default bind

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var resp = await http.GetAsync($"http://127.0.0.1:{port}/");
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Contains("mesh control", await resp.Content.ReadAsStringAsync()); // real SPA bytes, not an error page
        }
        finally
        {
            try { Directory.Delete(data, true); } catch { /* temp cleanup */ }
        }
    }

    [Fact]
    public async Task A_Bare_Web_Port_Flag_Defaults_To_8787()
    {
        var data = Directory.CreateTempSubdirectory("idnet-web-bind-").FullName;
        try
        {
            // 8787 is the host-GLOBAL default and several worktrees share this machine: probe bindability first, and
            // when another process holds the port fall back to the usage text, which pins the same default (Program.cs
            // "--web-port [PORT] … (default port 8787)"). Both branches assert something real — the test never passes
            // vacuously; it only swaps WHAT it asserts when the boot would fail on someone else's socket.
            if (!PortBindable("127.0.0.1", 8787))
            {
                await using var help = await ServerRun.Start(["--help"], ("IDNET_WEB_TOKEN", Token));
                Assert.True(
                    await help.WaitOut(l => l.Contains("--web-port") && l.Contains("default port 8787"), 20_000),
                    help.Dump());
                return;
            }

            await using var run = await ServerRun.Start(["--data", data, "--tcp", "0", "--udp", "0", "--web-port"],
                ("IDNET_WEB_TOKEN", Token));

            Assert.True(await run.WaitOut(l => l.Contains("web ui    : http://127.0.0.1:8787"), 45_000), run.Dump());
        }
        finally
        {
            try { Directory.Delete(data, true); } catch { /* temp cleanup */ }
        }
    }

    [Fact]
    public async Task Env_IDNET_WEB_And_IDNET_WEB_PORT_Start_The_Ui_Without_Any_Flag()
    {
        var data = Directory.CreateTempSubdirectory("idnet-web-bind-").FullName;
        try
        {
            await using var run = await ServerRun.Start(["--data", data, "--tcp", "0", "--udp", "0"],
                ("IDNET_WEB", "1"), ("IDNET_WEB_PORT", "0"), ("IDNET_WEB_TOKEN", Token));

            Assert.True(await run.WaitOut(l => l.Contains("web ui    : http://127.0.0.1:") && !l.Contains(":0 "), 45_000), run.Dump());
        }
        finally
        {
            try { Directory.Delete(data, true); } catch { /* temp cleanup */ }
        }
    }

    // ---- settings-driven BOOT application (spec #236 task 02) ---------------------------------------------

    [Fact]
    public async Task Settings_WebHost_Binds_The_Saved_Address_At_Boot_Not_Loopback()
    {
        var data = Directory.CreateTempSubdirectory("idnet-web-bind-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(data, "settings.json"), """{"settings":{"webHost":"127.0.0.2"}}""");
            await using var run = await ServerRun.Start(["--data", data, "--tcp", "0", "--udp", "0", "--web-port", "0"],
                ("IDNET_WEB_TOKEN", Token));

            Assert.True(await run.WaitOut(l => l.Contains("web ui    : http://127.0.0.2:"), 45_000), run.Dump()); // the banner names the SAVED bind
            var port = BannerPort(run.OutSnapshot().First(l => l.Contains("web ui    : http://127.0.0.2:")));

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var resp = await http.GetAsync($"http://127.0.0.2:{port}/"); // the admin UI really serves on the saved address…
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Contains("mesh control", await resp.Content.ReadAsStringAsync());

            // …and the default bind MOVED: nothing listens on 127.0.0.1 at that port (connection refused).
            await Assert.ThrowsAsync<HttpRequestException>(async () => await http.GetAsync($"http://127.0.0.1:{port}/"));
        }
        finally
        {
            try { Directory.Delete(data, true); } catch { /* temp cleanup */ }
        }
    }

    [Fact]
    public async Task Settings_Wildcard_Boot_Starts_And_Warns_Plain_Http_Beyond_Loopback()
    {
        var data = Directory.CreateTempSubdirectory("idnet-web-bind-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(data, "settings.json"), """{"settings":{"webHost":"0.0.0.0"}}""");
            await using var run = await ServerRun.Start(["--data", data, "--tcp", "0", "--udp", "0", "--web-port", "0"],
                ("IDNET_WEB_TOKEN", Token)); // ephemeral port only — the wildcard bind never gets a fixed one

            Assert.True(await run.WaitOut(l => l.StartsWith("web ui    : http://", StringComparison.Ordinal), 45_000), run.Dump());
            var port = BannerPort(run.OutSnapshot().First(l => l.StartsWith("web ui    : http://", StringComparison.Ordinal)));

            // Pinned Program.cs wording: the wildcard bind is the "all interfaces" scope, plain HTTP, unencrypted codes.
            Assert.True(await run.WaitOut(l => l.Contains(
                "web bind: the admin ui is reachable beyond loopback (bound to all interfaces) over plain HTTP — the admin code and any TOTP code travel unencrypted; put TLS in front (IDNET_WEB_TRUST_PROXY) and keep 2FA + a strong admin code on"), 10_000), run.Dump());

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"http://127.0.0.1:{port}/")).StatusCode); // up on loopback too — the Warn never gated the UI
        }
        finally
        {
            try { Directory.Delete(data, true); } catch { /* temp cleanup */ }
        }
    }

    [Fact]
    public async Task Settings_Garbage_WebHost_Is_Ignored_With_Warn_And_Boot_Stays_On_Loopback()
    {
        var data = Directory.CreateTempSubdirectory("idnet-web-bind-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(data, "settings.json"), """{"settings":{"webHost":"not-an-ip"}}""");
            await using var run = await ServerRun.Start(["--data", data, "--tcp", "0", "--udp", "0", "--web-port", "0"],
                ("IDNET_WEB_TOKEN", Token));

            Assert.True(await run.WaitOut(l => l.Contains("web ui    : http://127.0.0.1:"), 45_000), run.Dump()); // a typo never bricks the boot — default loopback

            // Pinned Program.cs wording (warned once the log sink is up, before the banner — the same stdout stream).
            Assert.Contains(run.OutSnapshot(), l => l.Contains(
                "settings.json: webHost is not an IP literal — ignored, the admin UI binds 127.0.0.1 until PUT /api/settings/bind fixes it"));

            var port = BannerPort(run.OutSnapshot().First(l => l.Contains("web ui    : http://127.0.0.1:")));
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var resp = await http.GetAsync($"http://127.0.0.1:{port}/");
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Contains("mesh control", await resp.Content.ReadAsStringAsync());
        }
        finally
        {
            try { Directory.Delete(data, true); } catch { /* temp cleanup */ }
        }
    }

    [Fact]
    public async Task Settings_Trust_Proxy_Seed_Reaches_The_Live_Api_After_Boot()
    {
        var data = Directory.CreateTempSubdirectory("idnet-web-bind-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(data, "settings.json"), """{"settings":{"trustProxy":["10.9.9.0/24"]}}""");
            await using var run = await ServerRun.Start(["--data", data, "--tcp", "0", "--udp", "0", "--web-port", "0"],
                ("IDNET_WEB_TOKEN", Token));

            Assert.True(await run.WaitOut(l => l.Contains("web ui    : http://127.0.0.1:"), 45_000), run.Dump());
            Assert.DoesNotContain(run.OutSnapshot(), l => l.Contains("trustProxy ignored")); // the entry parsed — the garbage-only Warn stayed silent
            var port = BannerPort(run.OutSnapshot().First(l => l.Contains("web ui    : http://127.0.0.1:")));

            // The Bearer gate of ServerSettingsWebApiTests over the REAL binary (the session gate is inert with TOTP off).
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/api/settings/trust-proxy");
            req.Headers.Authorization = new("Bearer", Token);
            using var resp = await http.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.Equal("settings", doc.RootElement.GetProperty("source").GetString()); // no IDNET_WEB_TRUST_PROXY env (scrubbed) ⇒ the settings list is effective
            Assert.Contains("10.9.9.0/24", doc.RootElement.GetProperty("entries").EnumerateArray().Select(e => e.GetString())); // the boot seed reached the card
        }
        finally
        {
            try { Directory.Delete(data, true); } catch { /* temp cleanup */ }
        }
    }

    // ---- helpers ------------------------------------------------------------------------------------------

    /// <summary>True when the exact endpoint can be bound right now — a TcpListener bind+release probe. A third process
    /// can still win the port between the probe and the child's bind; that residual race then fails the boot assertion
    /// loudly (the honest posture — degrading is only taken when the port is observably taken).</summary>
    private static bool PortBindable(string host, int port)
    {
        try
        {
            var probe = new TcpListener(IPAddress.Parse(host), port);
            probe.Start();
            probe.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false; // AddressAlreadyInUse (or a refused bind) — someone else holds 8787
        }
    }

    /// <summary>The TCP port of the banner's resolved URL (wildcard/IPv6 forms tolerated).</summary>
    private static int BannerPort(string bannerLine) =>
        int.Parse(Regex.Match(bannerLine, @"http://(?:\[[^\]]*\]|[^:/\s]+):(\d+)").Groups[1].Value);

    private static ProcessStartInfo ServerStartInfo(string[] args)
    {
        var dll = Path.Combine(AppContext.BaseDirectory, "idnet-server.dll");
        Assert.True(File.Exists(dll), $"idnet-server.dll not found next to the tests ({dll})");

        var psi = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add(dll);
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        psi.ArgumentList.Add("--log-level"); // the banner is Info — visible only at an explicit info floor (the boot default is warn, spec #236)
        psi.ArgumentList.Add("info");

        foreach (var name in new[] { "IDNET_WEB", "IDNET_WEB_PORT", "IDNET_WEB_TOKEN", "IDNET_DATA_DIR", "IDNET_LOG_LEVEL", "IDNET_TCP_PORT", "IDNET_UDP_PORT", "IDNET_DL", "IDNET_DL_DIR", "IDNET_DL_PORT", "IDNET_PUBLIC_URL", "IDNET_WEB_TRUST_PROXY" }) // the trust-proxy env hard-override would otherwise decide the boot-seed test's source token
        {
            psi.Environment.Remove(name); // a developer's shell must not decide these outcomes
        }

        return psi;
    }

    /// <summary>Runs the built server binary and captures its console output line by line.</summary>
    private sealed class ServerRun : IAsyncDisposable
    {
        private readonly Process _proc;
        private readonly ConcurrentQueue<string> _out = [];

        private ServerRun(Process proc) => _proc = proc;

        public static Task<ServerRun> Start(string[] args, params (string Name, string Value)[] env)
        {
            var psi = ServerStartInfo(args);
            foreach (var (name, value) in env)
            {
                psi.Environment[name] = value;
            }

            var proc = Process.Start(psi)!;
            var run = new ServerRun(proc);
            proc.OutputDataReceived += (_, e) => { if (e.Data is not null) { run._out.Enqueue(e.Data); } };
            proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) { run._out.Enqueue(e.Data); } };
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            return Task.FromResult(run);
        }

        public async Task<bool> WaitOut(Func<string, bool> match, int timeoutMs)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                if (_out.Any(match))
                {
                    return true;
                }

                await Task.Delay(50);
            }

            return false;
        }

        public List<string> OutSnapshot() => [.. _out];

        public string Dump() => "output:\n" + string.Join("\n", _out);

        public async ValueTask DisposeAsync()
        {
            try { if (!_proc.HasExited) { _proc.Kill(entireProcessTree: true); } } catch { /* already gone */ }
            try { await _proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch { /* killed anyway */ }
            _proc.Dispose();
        }
    }
}
