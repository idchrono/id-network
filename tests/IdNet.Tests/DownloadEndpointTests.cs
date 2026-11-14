using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using IdNet.Core.Coordination;
using IdNet.Core.Security;
using IdNet.Core.Updates;
using IdNet.Server;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>The public /downloads surface (plan client-auto-update task 02; served by the web host since issue #40) over real HTTP against a temp downloads
/// dir. The routes are mapped by <see cref="WebServer"/> itself, so every request is driven against BOTH the loopback host and a mesh listener (bound on a
/// loopback alias standing in for the overlay IP, as in <see cref="MeshListenerWebApiTests"/>) and must answer identically on each, with no token and no
/// session: the static index shell, manifest.json bytes straight off disk, artifact bytes + exact Content-Length + Content-Disposition, 404 for unknown
/// versions/files and traversal attempts (nothing outside &lt;dl-dir&gt; is ever served). With 2FA on the routes stay public while /api/downloads stays
/// gated; with downloads off the paths fall into the SPA catch-all (404). The process-level cases start the real binary: no download surface without --dl,
/// with --web --dl the index answers on the web port the startup line names, --dl without --web exits 2, a legacy port (--dl PORT, IDNET_DL_PORT) is
/// ignored with one warning and stays unbound, and env-only IDNET_DL=1 without the web host warns and runs with downloads off.</summary>
public class DownloadEndpointTests : IAsyncLifetime
{
    private const string VOld = "2026.10.07-120000";
    private const string VNew = "2026.10.08-153000";
    private const string Token = "dl-endpoint-test-token";
    private const string MeshAlias = "127.0.0.2"; // stands in for the server node's overlay IP (an explicit address — never a wildcard)

    /// <summary>Marker content of the file that lives OUTSIDE the downloads dir — a traversal success would serve it.</summary>
    private const string SiblingMarker = "SIBLING-SECRET-MUST-NOT-BE-SERVED";

    private byte[] _newArtifact = null!;  // deterministic pattern for <VNew>/idnet-client-linux-x64 (crosses buffer boundaries)
    private byte[] _oldArtifact = null!;  // distinct content, so a cross-version mix-up is caught
    private string _root = null!;         // temp root: downloads/ (the dl dir) + sibling-secret.txt OUTSIDE it
    private string _dlDir = null!;
    private WebServer? _web;
    private readonly List<(string Name, Uri Base, HttpClient Http)> _hosts = new(); // loopback, then the mesh listener where the alias binds
    private readonly List<Func<Task>> _cleanup = new();

    public Task InitializeAsync()
    {
        _newArtifact = new byte[4096];
        for (int i = 0; i < _newArtifact.Length; i++)
        {
            _newArtifact[i] = (byte)(i * 31 % 256);
        }

        _oldArtifact = new byte[257]; // all one value — distinct from the pattern above
        for (int i = 0; i < _oldArtifact.Length; i++)
        {
            _oldArtifact[i] = 0x5A;
        }

        _root = Path.Combine(Path.GetTempPath(), $"idnet-dl-e2e-{Guid.NewGuid():N}");
        _dlDir = Path.Combine(_root, "downloads");
        Directory.CreateDirectory(Path.Combine(_dlDir, VOld));
        Directory.CreateDirectory(Path.Combine(_dlDir, VNew));
        File.WriteAllBytes(Path.Combine(_dlDir, VOld, "idnet-client-linux-x64"), _oldArtifact);
        File.WriteAllBytes(Path.Combine(_dlDir, VNew, "idnet-client-linux-x64"), _newArtifact);

        var manifest = new DownloadsManifest
        {
            Latest = VNew,
            Versions = new List<DownloadVersionEntry>
            {
                Entry(VOld, _oldArtifact),
                Entry(VNew, _newArtifact),
            },
        };
        File.WriteAllText(Path.Combine(_dlDir, "manifest.json"), manifest.ToJson());

        // The traversal target: a sibling of the downloads dir that no request may ever reach.
        File.WriteAllText(Path.Combine(_root, "sibling-secret.txt"), SiblingMarker);

        // The production shape: Program.cs hands the dir + enabled flag to WebOptions and the web host maps /downloads on every listener.
        _web = StartWeb(downloadsEnabled: true, _dlDir);
        _hosts.Add(("loopback", new Uri(_web.BaseUrl), Client(_web.BaseUrl)));
        if (LoopAliasAvailable(MeshAlias))
        {
            _web.StartMeshListener(IPAddress.Parse(MeshAlias), 0);
            _hosts.Add(("mesh", new Uri(_web.MeshUrl!), Client(_web.MeshUrl!)));
        }

        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var (_, _, http) in _hosts)
        {
            http.Dispose();
        }

        if (_web is not null)
        {
            await _web.DisposeAsync();
        }

        foreach (var f in _cleanup)
        {
            try { await f(); } catch { /* best effort */ }
        }

        Directory.Delete(_root, true);
    }

    private static WebServer StartWeb(bool downloadsEnabled, string dlDir, SecurityService? security = null)
    {
        var web = new WebServer(new WebOptions(0, Token, new InMemoryNetworkRegistry(), new ClientStore(null, new byte[32]),
            DownloadsEnabled: downloadsEnabled, DownloadsDir: dlDir, DownloadsState: new DownloadsState(dlDir), Security: security));
        web.Start();
        return web;
    }

    private static HttpClient Client(string baseUrl) => new() { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(5) };

    /// <summary>Escape clause (as in MeshListenerWebApiTests): Linux and Windows bind any 127.0.0.x unprivileged; macOS only explicitly aliased lo0
    /// addresses — without the alias the mesh half is skipped and only loopback is asserted.</summary>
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

    private static DownloadVersionEntry Entry(string version, byte[] artifactBytes) => new()
    {
        Version = version,
        Artifacts = new List<DownloadArtifact>
        {
            new() { Platform = "linux-x64", File = "idnet-client-linux-x64", Sha256 = Convert.ToHexString(SHA256.HashData(artifactBytes)).ToLowerInvariant(), Size = artifactBytes.Length },
        },
    };

    // ---- index page ---------------------------------------------------------------------------

    [Fact]
    public async Task Index_Page_Is_A_Static_Shell_The_Catalog_Never_Touches()
    {
        Assert.Equal(LoopAliasAvailable(MeshAlias) ? 2 : 1, _hosts.Count); // the mesh listener is under test wherever its alias binds — no silent loopback-only run

        var emptyDir = Path.Combine(_root, "empty-dl"); // under _root — DisposeAsync removes it with everything else
        Directory.CreateDirectory(emptyDir);
        await using var emptyWeb = StartWeb(downloadsEnabled: true, emptyDir);
        using var emptyHttp = Client(emptyWeb.BaseUrl);
        using var emptyRes = await emptyHttp.GetAsync("/downloads/");
        Assert.Equal(HttpStatusCode.OK, emptyRes.StatusCode);
        var emptyHtml = await emptyRes.Content.ReadAsStringAsync();

        foreach (var (name, _, http) in _hosts)
        {
            using var res = await http.GetAsync("/downloads/"); // no token, no session
            Assert.True(res.StatusCode == HttpStatusCode.OK, $"{name}: GET /downloads/ → {(int)res.StatusCode}");
            Assert.Contains("text/html", res.Content.Headers.ContentType?.ToString());

            // The index is the embedded single-file shell (task 05 swap): identical bytes whatever the catalog holds, on every listener.
            var html = await res.Content.ReadAsStringAsync();
            Assert.DoesNotContain(VNew, html);
            Assert.DoesNotContain(VOld, html);
            Assert.Equal(emptyHtml, html); // same bytes as for an empty catalog
            Assert.DoesNotContain("mesh control", html); // the downloads shell, not the admin SPA the catch-all would serve

            // The versions/latest/sha256 data the old server-rendered page carried now lives on manifest.json (verbatim serving: Manifest_Json_Serves_The_On_Disk_Bytes_Verbatim).
            using var man = await http.GetAsync("/downloads/manifest.json");
            Assert.Equal(HttpStatusCode.OK, man.StatusCode);
            var manText = await man.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(manText);
            Assert.Equal(VNew, doc.RootElement.GetProperty("latest").GetString()); // the manifest's latest marker survives
            var versions = doc.RootElement.GetProperty("versions").EnumerateArray().Select(v => v.GetProperty("version").GetString()).ToArray();
            Assert.Contains(VOld, versions);
            Assert.Contains(VNew, versions);
            Assert.Contains(Convert.ToHexString(SHA256.HashData(_newArtifact)).ToLowerInvariant(), manText); // sha256 clients verify against
        }
    }

    // ---- manifest + artifacts -------------------------------------------------------------------

    [Fact]
    public async Task Manifest_Json_Serves_The_On_Disk_Bytes_Verbatim()
    {
        var onDisk = await File.ReadAllBytesAsync(Path.Combine(_dlDir, "manifest.json"));
        foreach (var (name, _, http) in _hosts)
        {
            using var res = await http.GetAsync("/downloads/manifest.json"); // no token, no session
            Assert.True(res.StatusCode == HttpStatusCode.OK, $"{name}: GET /downloads/manifest.json → {(int)res.StatusCode}");
            Assert.Contains("application/json", res.Content.Headers.ContentType?.ToString());
            Assert.Equal(onDisk, await res.Content.ReadAsByteArrayAsync()); // exact bytes — served straight from disk, not re-serialized
            Assert.Equal("manifest.json", res.Content.Headers.ContentDisposition?.FileName); // the same disposition rule applies uniformly (the page fetches this via JS, which ignores Content-Disposition)
        }
    }

    [Fact]
    public async Task Artifact_Serves_Exact_Bytes_And_Content_Length()
    {
        foreach (var (name, _, http) in _hosts)
        {
            using var res = await http.GetAsync($"/downloads/{VNew}/idnet-client-linux-x64"); // no token, no session
            Assert.True(res.StatusCode == HttpStatusCode.OK, $"{name}: artifact → {(int)res.StatusCode}");
            Assert.Equal("application/octet-stream", res.Content.Headers.ContentType?.MediaType);
            Assert.Equal(_newArtifact, await res.Content.ReadAsByteArrayAsync()); // exact bytes
            Assert.Equal((long)_newArtifact.Length, res.Content.Headers.ContentLength); // Content-Length set and correct

            // issue #27: an explicit download name makes ASP.NET emit Content-Disposition — without it browsers save extensionless artifacts as <name>.txt.
            Assert.True(res.Content.Headers.TryGetValues("Content-Disposition", out var cd));
            Assert.Single(cd!);
            Assert.Equal("attachment; filename=idnet-client-linux-x64; filename*=UTF-8''idnet-client-linux-x64", cd.First()); // attachment (not inline), named after the artifact — plain-token filename plus its RFC 5987 filename* twin, both as ASP.NET emits them

            using var old = await http.GetAsync($"/downloads/{VOld}/idnet-client-linux-x64");
            Assert.Equal(HttpStatusCode.OK, old.StatusCode);
            Assert.Equal(_oldArtifact, await old.Content.ReadAsByteArrayAsync()); // no cross-version mix-up
        }
    }

    [Fact]
    public async Task Unknown_Version_Or_File_Is_404_Not_500()
    {
        foreach (var (name, _, http) in _hosts)
        {
            using var unknownVersion = await http.GetAsync("/downloads/2099.01.01-000000/idnet-client-linux-x64");
            Assert.True(unknownVersion.StatusCode == HttpStatusCode.NotFound, $"{name}: unknown version → {(int)unknownVersion.StatusCode}");
            using var unknownFile = await http.GetAsync($"/downloads/{VNew}/nope.bin"); // unknown file in an existing version
            Assert.True(unknownFile.StatusCode == HttpStatusCode.NotFound, $"{name}: unknown file → {(int)unknownFile.StatusCode}");
        }
    }

    // ---- path traversal --------------------------------------------------------------------------

    [Fact]
    public async Task Traversal_Attempts_Cannot_Read_Outside_The_Downloads_Dir()
    {
        // Raw-socket requests: HttpClient would normalize "/../" away client-side, so the attempts must reach the router exactly as written.
        var attempts = new[]
        {
            "/downloads/../sibling-secret.txt",                        // literal dot segment in the version slot
            $"/downloads/{VNew}/..%2f..%2fsibling-secret.txt",         // encoded traversal ("..%2f") in the file slot
            "/downloads/..%2f/sibling-secret.txt",                     // encoded traversal in the version slot
            "/downloads/%2Fetc%2Fpasswd",                              // absolute path
        };

        foreach (var (name, baseUri, _) in _hosts)
        {
            foreach (var p in attempts)
            {
                var (status, body) = await RawGetAsync(baseUri, p);
                Assert.True(status is >= 400 and <= 499, $"{name}: {p} → {status}"); // rejected — never a 5xx crash on the public surface
                Assert.DoesNotContain(SiblingMarker, Encoding.Latin1.GetString(body)); // and nothing outside <dl-dir> is served
            }
        }
    }

    /// <summary>A raw HTTP GET (no client-side path normalization) so traversal attempts reach the router exactly as written.</summary>
    private static async Task<(int Status, byte[] Body)> RawGetAsync(Uri host, string rawPath)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(host.Host, host.Port);
        var stream = tcp.GetStream();

        const byte Cr = (byte)'\r', Lf = (byte)'\n';
        var req = Encoding.ASCII.GetBytes($"GET {rawPath} HTTP/1.1\r\nHost: {host.Authority}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(req);

        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms);
        var raw = ms.ToArray();

        int sep = -1; // end of headers (\r\n\r\n)
        for (int i = 0; i + 3 < raw.Length; i++)
        {
            if (raw[i] == Cr && raw[i + 1] == Lf && raw[i + 2] == Cr && raw[i + 3] == Lf)
            {
                sep = i;
                break;
            }
        }

        Assert.True(sep >= 0, "no HTTP response headers received");
        var statusLine = Encoding.ASCII.GetString(raw, 0, Array.IndexOf(raw, Cr));
        return (int.Parse(statusLine[9..12]), raw[(sep + 4)..]);
    }

    // ---- outside the 2FA session gate ---------------------------------------------------------------

    [Fact]
    public async Task With_Two_Factor_On_Downloads_Stay_Public_While_The_Api_Stays_Gated()
    {
        var now = DateTimeOffset.UtcNow;
        var secDir = Path.Combine(_root, "security");
        Directory.CreateDirectory(secDir);
        var security = new SecurityService(Path.Combine(secDir, "security.json"), clock: () => now);
        _cleanup.Add(() => { security.Dispose(); return Task.CompletedTask; });
        var (secretB32, _) = security.Setup(); // enroll TOTP the way the web ui's setup → confirm does
        Assert.True(Totp.TryBase32Decode(secretB32, out var secret));
        Assert.True(security.Confirm(Totp.Code(secret, now.ToUnixTimeSeconds())));
        Assert.True(security.Enabled);

        await using var web = StartWeb(downloadsEnabled: true, _dlDir, security);
        var hosts = new List<(string Name, HttpClient Http)> { ("loopback", Client(web.BaseUrl)) };
        if (LoopAliasAvailable(MeshAlias))
        {
            web.StartMeshListener(IPAddress.Parse(MeshAlias), 0);
            hosts.Add(("mesh", Client(web.MeshUrl!)));
        }

        try
        {
            var onDisk = await File.ReadAllBytesAsync(Path.Combine(_dlDir, "manifest.json"));
            foreach (var (name, http) in hosts)
            {
                using var man = await http.GetAsync("/downloads/manifest.json"); // no session, no token — what a client's update check sends
                Assert.True(man.StatusCode == HttpStatusCode.OK, $"{name}: manifest under 2FA → {(int)man.StatusCode}");
                Assert.Equal(onDisk, await man.Content.ReadAsByteArrayAsync());

                using var art = await http.GetAsync($"/downloads/{VNew}/idnet-client-linux-x64");
                Assert.Equal(HttpStatusCode.OK, art.StatusCode);
                Assert.Equal(_newArtifact, await art.Content.ReadAsByteArrayAsync());

                using var idx = await http.GetAsync("/downloads/");
                Assert.Equal(HttpStatusCode.OK, idx.StatusCode);

                using var anon = await http.GetAsync("/api/downloads"); // the admin card stays behind the gate…
                Assert.True(anon.StatusCode == HttpStatusCode.Unauthorized, $"{name}: /api/downloads without credentials → {(int)anon.StatusCode}");
                using var req = new HttpRequestMessage(HttpMethod.Get, "/api/downloads");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
                using var tokenOnly = await http.SendAsync(req); // …and the bare admin token is no session while TOTP is on
                Assert.True(tokenOnly.StatusCode == HttpStatusCode.Unauthorized, $"{name}: /api/downloads with the bare token → {(int)tokenOnly.StatusCode}");
            }
        }
        finally
        {
            foreach (var (_, http) in hosts)
            {
                http.Dispose();
            }
        }
    }

    // ---- downloads off: nothing mapped ---------------------------------------------------------------

    [Fact]
    public async Task With_Downloads_Off_The_Paths_Fall_Into_The_Catch_All_404()
    {
        // Program.cs always passes the dir; only --dl flips DownloadsEnabled — off must serve none of the files sitting in it.
        await using var web = StartWeb(downloadsEnabled: false, _dlDir);
        using var http = Client(web.BaseUrl);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/downloads/manifest.json")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/downloads/{VNew}/idnet-client-linux-x64")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/downloads/")).StatusCode);
    }

    // ---- enabled/disabled at process level -----------------------------------------------------------

    private static string ServerDll() => Path.Combine(AppContext.BaseDirectory, "idnet-server.dll");

    /// <summary>A free TCP port (probe-and-release; the race window is tiny and a collision fails loudly rather than silently).</summary>
    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    [Fact]
    public async Task Disabled_By_Default_The_Server_Opens_No_Download_Listener()
    {
        // Process check (the deterministic way to observe "no listener at all"): start the real binary WITHOUT --dl/IDNET_DL, wait for it to be up, then probe the old default dl port.
        var dll = ServerDll();
        Assert.True(File.Exists(dll), $"idnet-server.dll not found next to the tests ({dll})");

        var run = await ServerRun.Start(dll, ["--data", TempDir(), "--tcp", FreePort().ToString(), "--udp", FreePort().ToString()]);
        try
        {
            Assert.True(await run.WaitOut(l => l.Contains("Ctrl+C to stop."), 60_000), $"server did not start:\n{run.Dump()}");
            Assert.False(run.Out.Any(l => l.StartsWith("downloads")), "a downloads surface was announced although --dl was not given: " + run.Dump()); // no listener, no echo line

            using var probe = new TcpClient();
            bool connected;
            try { await probe.ConnectAsync("127.0.0.1", 8789).WaitAsync(TimeSpan.FromSeconds(5)); connected = true; } catch (Exception) { connected = false; } // refused/timeout — nothing listens on the old default dl port
            Assert.False(connected, "something IS listening on the old default download port 8789 although --dl was not given");
        }
        finally { await run.DisposeAsync(); }
    }

    [Fact]
    public async Task Enabled_The_Web_Port_Serves_The_Downloads_Index_The_Startup_Line_Names()
    {
        var dll = ServerDll();
        Assert.True(File.Exists(dll), $"idnet-server.dll not found next to the tests ({dll})");

        int tcp = FreePort(), udp = FreePort();
        var run = await ServerRun.Start(dll, ["--data", TempDir(), "--tcp", tcp.ToString(), "--udp", udp.ToString(), "--web", "0", "--dl"]);
        try
        {
            Assert.True(await run.WaitOut(l => l.StartsWith("downloads"), 60_000), $"download surface was not announced:\n{run.Dump()}");

            // The startup line names the web host's own /downloads/ root (issue #40) — no separate listener.
            var line = run.Out.First(l => l.StartsWith("downloads"));
            var m = Regex.Match(line, @"(http://127\.0\.0\.1:\d+)/downloads/");
            Assert.True(m.Success, $"the downloads line does not name the web url: {line}");
            var webLine = run.Out.First(l => l.StartsWith("web ui"));
            Assert.Contains(m.Groups[1].Value + " ", webLine); // the same origin as the web ui line

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            using var res = await http.GetAsync(m.Value); // over a real socket on the web port, no token
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Contains("idnet", await res.Content.ReadAsStringAsync()); // empty catalog → still the (empty-state) index page
        }
        finally { await run.DisposeAsync(); }
    }

    // ---- the --dl switch (issue #40): on/off only, needs the web host ---------------------------------------------------------------

    private const string DlPortIgnoredWarning = "--dl PORT is ignored: /downloads is served on the web port";

    [Fact]
    public async Task Dl_Flag_Without_Web_Exits_2_Naming_Web_Before_Anything_Starts()
    {
        var data = TempDir();
        var (exit, _, stderr) = await LogLevelConfigTests.RunToExit("idnet-server.dll", ["--data", data, "--dl"]);

        Assert.Equal(2, exit);
        Assert.Contains("error: --dl needs --web", stderr);
        Assert.Contains("self-hosted Home Lab Network, server side", stderr); // usage echo, like other bad options
        Assert.False(Directory.Exists(Path.Combine(data, "logs")), "a rejected option must fail before the server starts");
    }

    public static TheoryData<string> LegacyDlPortForms => new() { "flag", "env" };

    [Theory]
    [MemberData(nameof(LegacyDlPortForms))]
    public async Task A_Legacy_Dl_Port_Is_Ignored_With_One_Warning_And_Downloads_Answer_On_The_Web_Port(string form)
    {
        // Existing units pass `--dl 8789` or IDNET_DL=1 IDNET_DL_PORT=8789: they must keep starting, say once that the port is ignored, bind
        // nothing on it and serve /downloads from the web host instead. A free port stands in for 8789 so a stray listener is observable.
        var dll = ServerDll();
        Assert.True(File.Exists(dll), $"idnet-server.dll not found next to the tests ({dll})");

        int legacy = FreePort();
        string[] args = ["--data", TempDir(), "--tcp", FreePort().ToString(), "--udp", FreePort().ToString(), "--dl-dir", _dlDir, "--web", "0"];
        var env = new Dictionary<string, string>();
        if (form == "flag")
        {
            args = [.. args, "--dl", legacy.ToString()];
        }
        else
        {
            env["IDNET_DL"] = "1";
            env["IDNET_DL_PORT"] = legacy.ToString();
        }

        var run = await ServerRun.Start(dll, args, env);
        try
        {
            Assert.True(await run.WaitOut(l => l.Contains("Ctrl+C to stop."), 60_000), $"server did not start:\n{run.Dump()}");
            Assert.Single(run.Out, l => l.Contains(DlPortIgnoredWarning));

            var m = Regex.Match(run.Out.First(l => l.StartsWith("downloads")), @"(http://127\.0\.0\.1:\d+)/downloads/");
            Assert.True(m.Success, $"the downloads line does not name the web url:\n{run.Dump()}");
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            using var res = await http.GetAsync(m.Value + "manifest.json"); // no token, over the real web port
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Equal(File.ReadAllBytes(Path.Combine(_dlDir, "manifest.json")), await res.Content.ReadAsByteArrayAsync());

            // Nothing listens on the legacy port. A connect probe, not a re-bind: the released ephemeral port may meanwhile be the local end of
            // some unrelated outbound socket, which would fail a bind without anything listening there.
            using var probe = new TcpClient();
            bool connected;
            try { await probe.ConnectAsync("127.0.0.1", legacy).WaitAsync(TimeSpan.FromSeconds(5)); connected = true; } catch (Exception) { connected = false; }
            Assert.False(connected, $"something IS listening on the ignored --dl port {legacy}");
        }
        finally { await run.DisposeAsync(); }
    }

    [Fact]
    public async Task Env_Only_Dl_Without_The_Web_Host_Warns_And_Runs_With_Downloads_Off()
    {
        // IDNET_DL=1 alone (an installed unit without the web ui) must NOT exit — systemd would restart-loop it — it warns and serves nothing.
        var dll = ServerDll();
        Assert.True(File.Exists(dll), $"idnet-server.dll not found next to the tests ({dll})");

        var run = await ServerRun.Start(dll, ["--data", TempDir(), "--tcp", FreePort().ToString(), "--udp", FreePort().ToString()],
            new Dictionary<string, string> { ["IDNET_DL"] = "1" });
        try
        {
            Assert.True(await run.WaitOut(l => l.Contains("Ctrl+C to stop."), 60_000), $"server did not start:\n{run.Dump()}");
            Assert.Single(run.Out, l => l.Contains("IDNET_DL: downloads are off") && l.Contains("web port"));
            Assert.False(run.Out.Any(l => l.StartsWith("downloads") || l.StartsWith("updates")), "downloads were announced although the web host is off: " + run.Dump());
        }
        finally { await run.DisposeAsync(); }
    }

    private static string TempDir() => Path.Combine(Path.GetTempPath(), $"idnet-dl-proc-{Guid.NewGuid():N}");

    /// <summary>Runs the built idnet-server binary as a child process and captures its console output line by line.</summary>
    private sealed class ServerRun : IAsyncDisposable
    {
        private readonly Process _proc;

        public ConcurrentQueue<string> Out { get; } = new();
        public ConcurrentQueue<string> Err { get; } = new();

        private ServerRun(Process proc) => _proc = proc;

        public static Task<ServerRun> Start(string dll, string[] args, IReadOnlyDictionary<string, string>? env = null)
        {
            var psi = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            psi.ArgumentList.Add(dll);
            foreach (var a in args)
            {
                psi.ArgumentList.Add(a);
            }

            foreach (var (name, value) in env ?? new Dictionary<string, string>())
            {
                psi.Environment[name] = value;
            }

            var proc = Process.Start(psi)!;
            var run = new ServerRun(proc);
            proc.OutputDataReceived += (_, e) => { if (e.Data is not null) { run.Out.Enqueue(e.Data); } };
            proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) { run.Err.Enqueue(e.Data); } };
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            return Task.FromResult(run);
        }

        public async Task<bool> WaitOut(Func<string, bool> match, int timeoutMs)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                if (Out.Any(match))
                {
                    return true;
                }

                await Task.Delay(50);
            }

            return false;
        }

        public string Dump() => "stdout: " + string.Join("\n", Out) + "\nstderr: " + string.Join("\n", Err);

        public void Kill()
        {
            try { if (!_proc.HasExited) { _proc.Kill(entireProcessTree: true); } } catch { /* already gone */ }
        }

        public async ValueTask DisposeAsync()
        {
            Kill();
            try { await _proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* give up — the process is killed anyway */ }
            _proc.Dispose();
        }
    }
}
