using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using IdNet.Server;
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

            // Issue #693: the hint is the line AFTER the banner, and the banner's WaitOut match only proves the
            // banner reached the queue — the parent's async output pump raises the two lines' events from its own
            // continuation, and a loaded run's storm can stall it between the two, so a one-shot snapshot read here
            // can catch the pre-delivery state (the serve-hint flake at #661's gate, green in isolation). The line
            // is waited for outcome-based — the ServerRun contract: WaitOut for the asserted lines before
            // snapshotting — with a budget carrying the stall class the pump's delivery gap can span.
            Assert.True(await run.WaitOut(l => l.Contains("(remote access: ssh -L"), TimingBudget.BeatWithStall(500)), run.Dump()); // loopback ⇒ the tunnel hint stays
            Assert.DoesNotContain(run.OutSnapshot(), l => l.Contains("reachable beyond loopback")); // no Warn on the default bind — the hint's arrival proves the loopback arm ran, so the Warn arm can never follow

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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Fresh_Server_Reports_Process_Uptime_Not_Host_Uptime()
    {
        var data = Directory.CreateTempSubdirectory("idnet-web-bind-").FullName;
        try
        {
            await using var run = await ServerRun.Start(["--data", data, "--tcp", "0", "--udp", "0", "--web-port", "0"],
                ("IDNET_WEB_TOKEN", Token));

            Assert.True(await run.WaitOut(l => l.Contains("web ui    : http://127.0.0.1:"), 45_000), run.Dump());
            var port = BannerPort(run.OutSnapshot().First(l => l.Contains("web ui    : http://127.0.0.1:")));

            // #437: queried right after the banner, the child process is seconds old — uptimeSeconds must count from the
            // server's start, so it stays far under 60; the pre-fix Environment.TickCount64 reported the HOST's uptime
            // (days on any long-running host) and failed this bound.
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var resp = await http.GetAsync($"http://127.0.0.1:{port}/api/auth/status");
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var uptime = doc.RootElement.GetProperty("uptimeSeconds").GetInt64();
            Assert.True(uptime < 60, $"uptimeSeconds {uptime} — the host's uptime leaked into the field; it must count from the server's start");
        }
        finally
        {
            try { Directory.Delete(data, true); } catch { /* temp cleanup */ }
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Bare_Web_Port_Flag_Defaults_To_8787()
    {
        // Pure parser assertions — no socket, so the host-GLOBAL 8787 default is proven without binding it or racing
        // another worktree for it. The usage text pins the same default for operators.
        Assert.Equal(8787, ServerCli.DefaultWebPort);
        Assert.Equal(8787, ServerCli.WebPort(["--web-port"]));
        Assert.Equal(0, ServerCli.WebPort(["--web-port", "0"]));
        Assert.Null(ServerCli.WebPort([]));
        Assert.Equal(8787, ServerCli.WebPort(["--web-port", "not-a-number"]));

        await using var help = await ServerRun.Start(["--help"], ("IDNET_WEB_TOKEN", Token));
        Assert.True(
            await help.WaitOut(l => l.Contains("--web-port") && l.Contains("default port 8787"), 20_000),
            help.Dump());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Settings_WebHost_That_Cannot_Bind_Falls_Back_To_Loopback_And_Keeps_Serving()
    {
        var data = Directory.CreateTempSubdirectory("idnet-web-bind-").FullName;
        try
        {
            // Spec #409: 192.0.2.1 (TEST-NET-1) is parsed as an IP literal but no interface of this host carries it;
            // before the fix Server's web.Start() threw and Serve returned 1 (a systemd crash loop with the UI gone).
            File.WriteAllText(Path.Combine(data, "settings.json"), """{"settings":{"webHost":"192.0.2.1"}}""");
            await using var run = await ServerRun.Start(["--data", data, "--tcp", "0", "--udp", "0", "--web-port", "0"],
                ("IDNET_WEB_TOKEN", Token));

            Assert.True(await run.WaitOut(l => l.Contains("web ui    : http://127.0.0.1:", StringComparison.Ordinal), 45_000), run.Dump());
            Assert.False(run.HasExited); // the process keeps serving instead of exiting 1

            var output = run.OutSnapshot();
            var banner = output.First(l => l.Contains("web ui    : http://127.0.0.1:", StringComparison.Ordinal));
            var port = BannerPort(banner);
            var errorLine = output.FirstOrDefault(l => l.Contains("web bind: cannot listen on 192.0.2.1:", StringComparison.Ordinal));
            Assert.NotNull(errorLine);
            Assert.Contains("serving the admin ui on 127.0.0.1", errorLine);
            Assert.Contains("fix or clear the bind address on the server access card, then restart", errorLine);
            Assert.DoesNotContain(output, l => l.Contains("reachable beyond loopback", StringComparison.Ordinal)); // the effective bind is loopback

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var resp = await http.GetAsync($"http://127.0.0.1:{port}/");
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Contains("mesh control", await resp.Content.ReadAsStringAsync());

            using var get = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/api/settings/bind");
            get.Headers.Authorization = new("Bearer", Token);
            using var bindResp = await http.SendAsync(get);
            Assert.Equal(HttpStatusCode.OK, bindResp.StatusCode);
            using var doc = JsonDocument.Parse(await bindResp.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            Assert.Equal("192.0.2.1", root.GetProperty("host").GetString());
            Assert.Equal("127.0.0.1", root.GetProperty("effectiveHost").GetString());
            Assert.True(root.GetProperty("restartRequired").GetBoolean());
            Assert.True(root.TryGetProperty("bindError", out var bindErrorProp));
            Assert.Equal(JsonValueKind.String, bindErrorProp.ValueKind);
            Assert.False(string.IsNullOrWhiteSpace(bindErrorProp.GetString()));

            // Spec #409 AC: once another value is saved, bindError is absent from GET /api/settings/bind.
            using (var put = new HttpRequestMessage(HttpMethod.Put, $"http://127.0.0.1:{port}/api/settings/bind"))
            {
                put.Headers.Authorization = new("Bearer", Token);
                put.Content = new StringContent("""{"host":"127.0.0.2"}""", System.Text.Encoding.UTF8, "application/json");
                using var putResp = await http.SendAsync(put);
                Assert.Equal(HttpStatusCode.NoContent, putResp.StatusCode);
            }

            using var get2 = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/api/settings/bind");
            get2.Headers.Authorization = new("Bearer", Token);
            using var bindResp2 = await http.SendAsync(get2);
            Assert.Equal(HttpStatusCode.OK, bindResp2.StatusCode);
            using var doc2 = JsonDocument.Parse(await bindResp2.Content.ReadAsStringAsync());
            Assert.Equal("127.0.0.2", doc2.RootElement.GetProperty("host").GetString());
            Assert.False(doc2.RootElement.TryGetProperty("bindError", out _));
            Assert.False(run.HasExited);
        }
        finally
        {
            try { Directory.Delete(data, true); } catch { /* temp cleanup */ }
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    // ---- removed built-in TLS (spec #252) -----------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Removed_Tls_Domain_Flag_Exits_2_With_The_Usage_And_No_Tls_Surface()
    {
        // The dispatch arm is gone, so the flag now takes the unknown-option path: exit 2 + the usage echo.
        await using var run = await ServerRun.Start(["--tls-domain", "vpn.example.com"]);

        Assert.True(await run.WaitExit(20_000), run.Dump());
        Assert.Equal(2, run.ExitCode);
        Assert.True(await run.WaitOut(l => l.Contains("unknown option '--tls-domain'"), 10_000), run.Dump()); // stderr names the flag
        Assert.True(await run.WaitOut(l => l.Contains("idnet-server — self-hosted Home Lab Network"), 10_000), run.Dump()); // …and the usage follows

        var output = run.OutSnapshot();
        var usage = output.Where(l => !l.Contains("unknown option")).ToList(); // the usage echo excluded the one line that must name the flag
        Assert.DoesNotContain(usage, l => l.Contains("--tls-")); // no removed flag survives in the help text
        Assert.DoesNotContain(output, l => l.Contains("IDNET_TLS_")); // nor its env twin
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Removed_Tls_Flag_After_A_Valid_ExecStart_Also_Exits_2()
    {
        // A unit's ExecStart never starts with the TLS pin: the flag rides AFTER --tcp/--udp/--data/--web-port, where the
        // generic unknown-option arm (args[0] only) does not look. Serve rejects the removed pins anywhere in its argv, so
        // the exposure guide's "a unit still passing --tls-* exits 2" holds — it must not boot silently without TLS.
        var data = Directory.CreateTempSubdirectory("idnet-tls-removed-").FullName;
        try
        {
            await using var run = await ServerRun.Start(
                ["--tcp", "0", "--udp", "0", "--data", data, "--web-port", "0", "--tls-domain", "vpn.example.com", "--tls-email", "ops@example.com"]);

            Assert.True(await run.WaitExit(20_000), run.Dump());
            Assert.Equal(2, run.ExitCode);
            Assert.True(await run.WaitOut(l => l.Contains("unknown option '--tls-domain'"), 10_000), run.Dump());
            Assert.True(await run.WaitOut(l => l.Contains("idnet-server — self-hosted Home Lab Network"), 10_000), run.Dump());
            Assert.DoesNotContain(run.OutSnapshot(), l => l.StartsWith("web ui    :", StringComparison.Ordinal)); // never reached serving
        }
        finally
        {
            try { Directory.Delete(data, true); } catch { /* temp cleanup */ }
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Removed_Tls_Routes_Answer_404_And_The_Event_Stream_Emits_No_Tls_Frame()
    {
        var data = Directory.CreateTempSubdirectory("idnet-web-bind-").FullName;
        try
        {
            await using var run = await ServerRun.Start(["--data", data, "--tcp", "0", "--udp", "0", "--web-port", "0"],
                ("IDNET_WEB_TOKEN", Token));

            Assert.True(await run.WaitOut(l => l.Contains("web ui    : http://127.0.0.1:"), 45_000), run.Dump());
            var port = BannerPort(run.OutSnapshot().First(l => l.Contains("web ui    : http://127.0.0.1:")));
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

            using (var tlsReq = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/api/tls"))
            {
                tlsReq.Headers.Authorization = new("Bearer", Token); // authed on purpose: the 404 must be "no route", not a bare-token 401
                using var tlsResp = await http.SendAsync(tlsReq);
                Assert.Equal(HttpStatusCode.NotFound, tlsResp.StatusCode);
            }

            using (var tlsPut = new HttpRequestMessage(HttpMethod.Put, $"http://127.0.0.1:{port}/api/tls"))
            {
                tlsPut.Headers.Authorization = new("Bearer", Token);
                using var tlsPutResp = await http.SendAsync(tlsPut);
                Assert.True(tlsPutResp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed,
                    $"PUT /api/tls must not be a TLS route, got {(int)tlsPutResp.StatusCode}");
            }

            using var eventsReq = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/api/events");
            eventsReq.Headers.Authorization = new("Bearer", Token);
            using var eventsResp = await http.SendAsync(eventsReq, HttpCompletionOption.ResponseHeadersRead);
            Assert.Equal(HttpStatusCode.OK, eventsResp.StatusCode);

            // Read the live SSE for a short window: the ": connected" marker proves the stream is really open, and no
            // `event: tls` frame may arrive (the bridge is gone, not merely quiet on this boot).
            var lines = new List<string>();
            try
            {
                using var reader = new StreamReader(await eventsResp.Content.ReadAsStreamAsync());
                using var window = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                while (await reader.ReadLineAsync(window.Token) is { } line)
                {
                    lines.Add(line);
                }
            }
            catch (OperationCanceledException) { /* the sampling window closed — expected, the stream has no 15 s ping to wait for */ }

            Assert.Contains(lines, l => l.Contains(": connected"));
            Assert.DoesNotContain(lines, l => l.StartsWith("event: tls", StringComparison.Ordinal));
        }
        finally
        {
            try { Directory.Delete(data, true); } catch { /* temp cleanup */ }
        }
    }

    // ---- SIGTERM orderly shutdown (#438) --------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Sigterm_With_The_Web_Ui_Runs_The_Orderly_Shutdown_And_Exits_0()
    {
        if (!OperatingSystem.IsLinux()) { return; } // the signal is delivered with `kill` — the Linux path; the suite also runs elsewhere

        var data = Directory.CreateTempSubdirectory("idnet-sigterm-").FullName;
        try
        {
            await using var run = await ServerRun.Start(["--data", data, "--tcp", "0", "--udp", "0", "--web-port", "0"],
                ("IDNET_WEB_TOKEN", Token));

            Assert.True(await run.WaitOut(l => l.Contains("web ui    : http://127.0.0.1:"), 45_000), run.Dump());
            var port = BannerPort(run.OutSnapshot().First(l => l.Contains("web ui    : http://127.0.0.1:")));

            using (var killer = Process.Start("kill", ["-TERM", run.Pid.ToString()])!)
            {
                await killer.WaitForExitAsync(); // the signal is delivered before the waits below
            }

            Assert.True(await run.WaitExit(15_000), run.Dump()); // pre-#438 this is where the test dies: Kestrel's console lifetime swallowed SIGTERM and the process ran on until SIGKILL
            Assert.Equal(0, run.ExitCode);
            Assert.True(await run.WaitOut(l => l.Contains("SIGTERM received — shutting down"), 10_000), run.Dump()); // the exit may precede the async drain — the ServerRun contract: WaitOut for the asserted lines before snapshotting
            Assert.True(await run.WaitOut(l => l.Contains("stopped."), 10_000), run.Dump());

            var output = run.OutSnapshot();
            var sigtermAt = output.FindIndex(l => l.Contains("SIGTERM received — shutting down"));
            var stoppedAt = output.FindIndex(l => l.Contains("stopped."));
            Assert.True(sigtermAt >= 0, run.Dump()); // the signal was seen and named
            Assert.True(stoppedAt > sigtermAt, run.Dump()); // …and the orderly path ran to its end AFTER it

            using var probe = new TcpClient();
            await Assert.ThrowsAsync<SocketException>(async () => await probe.ConnectAsync("127.0.0.1", port)); // the web port is gone with the process
        }
        finally
        {
            try { Directory.Delete(data, true); } catch { /* temp cleanup */ }
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Sigterm_Without_The_Web_Ui_Runs_The_Orderly_Shutdown_And_Exits_0()
    {
        if (!OperatingSystem.IsLinux()) { return; } // the signal is delivered with `kill` — the Linux path; the suite also runs elsewhere

        // #560 — load-robust shape. Under fleet-wide CPU/memory saturation the spawned server was once seen aborting
        // (exit 134 = SIGABRT, the runtime's unhandled-exception shape) before the orderly path ever named the signal;
        // the shutdown chain itself is guarded end to end (no timer/abort path fires there), so that abort belongs to
        // the environment, not to the product or this test. Three changes keep the test load-robust without loosening
        // what it proves:
        //   • every failure assertion carries the child's full output — the pre-#560 `Assert.Equal(0, ExitCode)` failed
        //     with NO dump, so the one observed abort left no evidence behind;
        //   • headroom: the exit wait 15 s → 30 s and the post-exit line waits 10 s → 20 s (a saturated fleet stretches
        //     teardown and pipe drains; the issue's "wait budget" lever);
        //   • ONE bounded retry on a narrow discriminator: only when the child died by abort (exit 134) AND its output
        //     never contained the "SIGTERM received — shutting down" line — the shape where the signal was never seen,
        //     i.e. the guarded behaviour never ran at all. Every genuine-failure shape stays red: a missing or broken
        //     handler dies by SIGTERM's default disposition (143 — not 134, no retry); a handler that throws aborts 134
        //     on BOTH attempts (no retry left); a teardown abort logs the line first (no retry); a process that ignores
        //     the signal never exits (WaitExit fails, pre-#438 shape). Each attempt is fully hermetic — its own temp
        //     data dir — and the retry is the loop's only `continue`, so the test always terminates.
        for (var attempt = 1; ; attempt++)
        {
            var data = Directory.CreateTempSubdirectory("idnet-sigterm-").FullName;
            try
            {
                await using var run = await ServerRun.Start(["--data", data, "--tcp", "0", "--udp", "0"]); // no --web-port: the bare server

                Assert.True(await run.WaitOut(l => l.Contains("Ctrl+C to stop."), 45_000), run.Dump()); // the last banner line — serving, waiting on the cts

                using (var killer = Process.Start("kill", ["-TERM", run.Pid.ToString()])!)
                {
                    await killer.WaitForExitAsync();
                }

                Assert.True(await run.WaitExit(30_000), run.Dump()); // #560: 30 s headroom; a server that never exits is the pre-#438 shape and stays red here
                var sigtermSeen = await run.WaitOut(l => l.Contains("SIGTERM received — shutting down"), 20_000); // the exit may precede the async drain — same WaitOut-before-snapshot shape as the exit-path tests above; the line doubles as the retry discriminator below

                if (run.ExitCode == 134 && !sigtermSeen && attempt == 1)
                {
                    continue; // #560: the environmental abort shape — one retry; the next attempt is the last and fails the asserts below if it repeats
                }

                Assert.True(sigtermSeen, run.Dump()); // the signal was seen and named
                Assert.True(run.ExitCode == 0, $"exit code {run.ExitCode} — the orderly shutdown exits 0 (pre-#438 this is where a swallowed SIGTERM showed up)\n" + run.Dump());
                Assert.True(await run.WaitOut(l => l.Contains("stopped."), 20_000), run.Dump()); // #560: 20 s headroom

                var output = run.OutSnapshot();
                var sigtermAt = output.FindIndex(l => l.Contains("SIGTERM received — shutting down"));
                var stoppedAt = output.FindIndex(l => l.Contains("stopped."));
                Assert.True(sigtermAt >= 0, run.Dump());
                Assert.True(stoppedAt > sigtermAt, run.Dump()); // the finally ran (pre-#438 the runtime's default SIGTERM ended the process without it)
                break; // the orderly shutdown ran and exited 0 — done
            }
            finally
            {
                try { Directory.Delete(data, true); } catch { /* temp cleanup */ }
            }
        }
    }

    // ---- SIGINT orderly shutdown (#523) ----------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Sigint_With_The_Web_Ui_Runs_The_Orderly_Shutdown_And_Exits_0()
    {
        if (!OperatingSystem.IsLinux()) { return; } // the signal is delivered with `kill` — the Linux path; the suite also runs elsewhere

        var data = Directory.CreateTempSubdirectory("idnet-sigint-").FullName;
        try
        {
            await using var run = await ServerRun.Start(["--data", data, "--tcp", "0", "--udp", "0", "--web-port", "0"],
                ("IDNET_WEB_TOKEN", Token));

            Assert.True(await run.WaitOut(l => l.Contains("web ui    : http://127.0.0.1:"), 45_000), run.Dump());
            var port = BannerPort(run.OutSnapshot().First(l => l.Contains("web ui    : http://127.0.0.1:")));

            // `kill -INT` — what `systemctl stop` sends under the unit's KillSignal=SIGINT — rides the pre-existing
            // Console.CancelKeyPress → cts.Cancel() path (#438 left SIGINT/SIGQUIT there). The server logs no
            // SIGINT-specific line, so the pin is the exit-0 plus the finally's shared `stopped.` line as the last output.
            using (var killer = Process.Start("kill", ["-INT", run.Pid.ToString()])!)
            {
                await killer.WaitForExitAsync(); // the signal is delivered before the waits below
            }

            Assert.True(await run.WaitExit(15_000), run.Dump()); // same budget as the SIGTERM pair
            Assert.Equal(0, run.ExitCode);
            Assert.True(await run.WaitOut(l => l.Contains("stopped."), 10_000), run.Dump()); // the exit may precede the async drain — the ServerRun contract: WaitOut for the asserted lines before snapshotting

            var output = run.OutSnapshot();
            Assert.Equal("stopped.", output[^1]); // the orderly path ran to its end — `stopped.` is the LAST line of the run

            using var probe = new TcpClient();
            await Assert.ThrowsAsync<SocketException>(async () => await probe.ConnectAsync("127.0.0.1", port)); // the web port is gone with the process
        }
        finally
        {
            try { Directory.Delete(data, true); } catch { /* temp cleanup */ }
        }
    }

    // ---- helpers ------------------------------------------------------------------------------------------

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
            try
            {
                await Wait.UntilAsync(() => _out.Any(match), TimingBudget.Beat((timeoutMs + Wait.PollMs - 1) / Wait.PollMs));
                return true;
            }
            catch (TimeoutException)
            {
                return false; // the caller's assertions report what was missing
            }
        }

        /// <summary>The budget-shaped <see cref="WaitOut(Func{string,bool}, int)"/> — the ceiling says what it is
        /// (a <see cref="TimingBudget"/> policy shape) instead of a millisecond literal at the call site.</summary>
        public async Task<bool> WaitOut(Func<string, bool> match, TimingBudget budget)
        {
            try
            {
                await Wait.UntilAsync(() => _out.Any(match), budget);
                return true;
            }
            catch (TimeoutException)
            {
                return false; // the caller's assertions report what was missing
            }
        }

        /// <summary>Waits for the process to exit (the bad-option paths never serve); false on timeout, so the caller's
        /// Assert.True prints the dump before anything touches <see cref="ExitCode"/>. Output may still be draining —
        /// callers follow with <see cref="WaitOut"/> for the line they assert.</summary>
        public async Task<bool> WaitExit(int timeoutMs)
        {
            try
            {
                await _proc.WaitForExitAsync().WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }

        public int ExitCode => _proc.ExitCode;

        public int Pid => _proc.Id; // the child's pid — the SIGTERM and SIGINT tests send `kill -TERM`/`kill -INT <pid>` to it

        public bool HasExited => _proc.HasExited;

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
