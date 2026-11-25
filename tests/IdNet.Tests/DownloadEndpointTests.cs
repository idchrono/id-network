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
using IdNet.Core.Settings;
using IdNet.Core.Updates;
using IdNet.Server;
using IdNet.Server.Logging;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>The public /downloads surface (plan client-auto-update task 02; served by the web host since issue #40) over real HTTP against a temp downloads
/// dir. The routes are mapped by <see cref="WebServer"/> itself, so every request is driven against BOTH the loopback host and a mesh listener (bound on a
/// loopback alias standing in for the overlay IP, as in <see cref="MeshListenerWebApiTests"/>) and must answer identically on each, with no token and no
/// session: the static index shell, manifest.json bytes straight off disk, artifact bytes + exact Content-Length + Content-Disposition, 404 for unknown
/// versions/files and traversal attempts (nothing outside &lt;dl-dir&gt; is ever served). With 2FA on the routes stay public while /api/downloads stays
/// gated; with downloads off the paths fall into the SPA catch-all (404). The process-level cases start the real binary (the --dl flag is gone —
/// downloads switch on env-only IDNET_DL, spec #236): no download surface without it, with IDNET_DL=1 + the web ui the index answers on the web
/// port the startup line names, a legacy IDNET_DL_PORT is ignored with one warning and stays unbound, and env-only IDNET_DL=1 without the web host
/// warns and runs with downloads off.</summary>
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

    // ---- only published artifacts are public (spec #315) -------------------------------------------

    [Fact]
    public async Task Only_Catalog_Listed_Artifacts_Are_Served_Whatever_Else_Sits_On_Disk()
    {
        // Files that exist two levels under the dl dir but are NOT published: an unfinished upload's staging dir, a backup
        // archive dropped under the dir, and an extra file inside a published version folder.
        var staging = Path.Combine(_dlDir, ".staging-2026.11.25.120000");
        Directory.CreateDirectory(staging);
        File.WriteAllBytes(Path.Combine(staging, "idnet-client-linux-x64"), [9, 9, 9]);
        var backups = Path.Combine(_dlDir, "backups");
        Directory.CreateDirectory(backups);
        File.WriteAllBytes(Path.Combine(backups, "idnet-backup-2026.11.25-120000.tar.gz"), [7, 7, 7]);
        File.WriteAllBytes(Path.Combine(_dlDir, VNew, "unlisted.bin"), [5, 5, 5]);

        foreach (var (name, _, http) in _hosts)
        {
            using var listed = await http.GetAsync($"/downloads/{VNew}/idnet-client-linux-x64");
            Assert.True(listed.StatusCode == HttpStatusCode.OK, $"{name}: listed artifact → {(int)listed.StatusCode}");
            Assert.Equal(_newArtifact, await listed.Content.ReadAsByteArrayAsync());

            foreach (var path in new[]
            {
                "/downloads/.staging-2026.11.25.120000/idnet-client-linux-x64",
                "/downloads/backups/idnet-backup-2026.11.25-120000.tar.gz",
                $"/downloads/{VNew}/unlisted.bin",
            })
            {
                using var res = await http.GetAsync(path);
                Assert.True(res.StatusCode == HttpStatusCode.NotFound, $"{name}: {path} → {(int)res.StatusCode}");
            }
        }
    }

    [Fact]
    public async Task An_External_Publish_Is_Served_Before_The_In_Memory_Catalog_Reloads()
    {
        // The holder is built while the dir does not exist yet, so it is never watched and its catalog stays empty: the
        // artifact can only answer 200 through the fresh on-miss catalog load — the deterministic shape of "the file
        // watcher has not reloaded yet".
        const string VExt = "2026.11.25.120000";
        var dir = Path.Combine(_root, "external-" + Guid.NewGuid().ToString("N"));
        await using var web = StartWeb(downloadsEnabled: true, dir);
        using var http = Client(web.BaseUrl);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/downloads/{VExt}/idnet-client-linux-x64")).StatusCode);

        byte[] bytes = [4, 2, 4, 2];
        Directory.CreateDirectory(Path.Combine(dir, VExt));
        File.WriteAllBytes(Path.Combine(dir, VExt, "idnet-client-linux-x64"), bytes);
        File.WriteAllText(Path.Combine(dir, "manifest.json"), new DownloadsManifest { Latest = VExt, Versions = [Entry(VExt, bytes)] }.ToJson());

        using var res = await http.GetAsync($"/downloads/{VExt}/idnet-client-linux-x64");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(bytes, await res.Content.ReadAsByteArrayAsync());

        // The same holds on a WATCHED dir: a version written straight to disk answers at once, inside the watcher's debounce.
        const string VNext = "2026.11.26.090000";
        Directory.CreateDirectory(Path.Combine(_dlDir, VNext));
        File.WriteAllBytes(Path.Combine(_dlDir, VNext, "idnet-client-linux-x64"), bytes);
        File.WriteAllText(Path.Combine(_dlDir, "manifest.json"), new DownloadsManifest
        {
            Latest = VNext,
            Versions = [Entry(VOld, _oldArtifact), Entry(VNew, _newArtifact), Entry(VNext, bytes)],
        }.ToJson());
        foreach (var (name, _, h) in _hosts)
        {
            using var next = await h.GetAsync($"/downloads/{VNext}/idnet-client-linux-x64");
            Assert.True(next.StatusCode == HttpStatusCode.OK, $"{name}: externally published artifact → {(int)next.StatusCode}");
        }
    }

    [Fact]
    public async Task Repeated_Unlisted_Requests_Against_An_Unreadable_Manifest_Do_Not_Flood_The_Log()
    {
        // Every unlisted anonymous request takes the fresh-load fallback; with a manifest.json the process cannot read, that
        // fallback must not write a warning per request (a scanner would flood the log). The dir is created after the
        // holder, so it is never watched and the in-memory catalog stays empty — every request below takes the fallback.
        var marker = "unreadable-" + Guid.NewGuid().ToString("N");
        var dir = Path.Combine(_root, marker);
        await using var web = StartWeb(downloadsEnabled: true, dir);
        using var http = Client(web.BaseUrl);
        Directory.CreateDirectory(dir);
        var manifest = Path.Combine(dir, "manifest.json");
        File.WriteAllText(manifest, new DownloadsManifest().ToJson());

        var undo = DenyRead(manifest);
        try
        {
            try
            {
                File.ReadAllText(manifest);
                return; // escape clause: the deny did not bite (root on Unix) — nothing to provoke
            }
            catch (UnauthorizedAccessException)
            {
                // the condition under test: reading manifest.json throws past the catalog's own IO/JSON catches
            }

            for (int i = 0; i < 5; i++)
            {
                using var res = await http.GetAsync("/downloads/2026.11.25.120000/idnet-client-linux-x64");
                Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
            }

            Assert.True(ServerLog.Recent().Count(e => e.Message.Contains(marker, StringComparison.Ordinal)) <= 1,
                "an unreadable manifest must not log a warning per anonymous request");
        }
        finally
        {
            undo();
        }
    }

    /// <summary>Makes <paramref name="path"/> unreadable to this process (Windows: a deny-ReadData ACE for the current user,
    /// which keeps File.Exists true; Unix: mode 000) and returns the undo.</summary>
    private static Action DenyRead(string path) => OperatingSystem.IsWindows() ? DenyReadWindows(path) : DenyReadUnix(path);

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static Action DenyReadWindows(string path)
    {
        var file = new FileInfo(path);
        var rule = new System.Security.AccessControl.FileSystemAccessRule(
            System.Security.Principal.WindowsIdentity.GetCurrent().User!,
            System.Security.AccessControl.FileSystemRights.ReadData,
            System.Security.AccessControl.AccessControlType.Deny);
        var acl = file.GetAccessControl();
        acl.AddAccessRule(rule);
        file.SetAccessControl(acl);
        return () =>
        {
            var restored = file.GetAccessControl();
            restored.RemoveAccessRule(rule);
            file.SetAccessControl(restored);
        };
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static Action DenyReadUnix(string path)
    {
        File.SetUnixFileMode(path, UnixFileMode.None);
        return () => File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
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
        // Program.cs always passes the dir; only IDNET_DL flips DownloadsEnabled — off must serve none of the files sitting in it.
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
        // Process check (the deterministic way to observe "no listener at all"): start the real binary WITHOUT IDNET_DL, wait for it to be up, then probe the old default dl port.
        var dll = ServerDll();
        Assert.True(File.Exists(dll), $"idnet-server.dll not found next to the tests ({dll})");

        var run = await ServerRun.Start(dll, ["--data", TempDir(), "--tcp", FreePort().ToString(), "--udp", FreePort().ToString(), "--log-level", "info"]);
        try
        {
            Assert.True(await run.WaitOut(l => l.Contains("Ctrl+C to stop."), 60_000), $"server did not start:\n{run.Dump()}");
            Assert.False(run.Out.Any(l => l.StartsWith("downloads")), "a downloads surface was announced although IDNET_DL was not set: " + run.Dump()); // no listener, no echo line

            using var probe = new TcpClient();
            bool connected;
            try { await probe.ConnectAsync("127.0.0.1", 8789).WaitAsync(TimeSpan.FromSeconds(5)); connected = true; } catch (Exception) { connected = false; } // refused/timeout — nothing listens on the old default dl port
            Assert.False(connected, "something IS listening on the old default download port 8789 although IDNET_DL was not set");
        }
        finally { await run.DisposeAsync(); }
    }

    [Fact]
    public async Task Enabled_The_Web_Port_Serves_The_Downloads_Index_The_Startup_Line_Names()
    {
        var dll = ServerDll();
        Assert.True(File.Exists(dll), $"idnet-server.dll not found next to the tests ({dll})");

        int tcp = FreePort(), udp = FreePort();
        var run = await ServerRun.Start(dll, ["--data", TempDir(), "--tcp", tcp.ToString(), "--udp", udp.ToString(), "--web-port", "0", "--log-level", "info"],
            new Dictionary<string, string> { ["IDNET_DL"] = "1" }); // the slim-down shape: IDNET_DL is the only switch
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

    // ---- the IDNET_DL switch (issue #40; env-only since spec #236): on/off only, needs the web host ---------------------------------------------------------------

    private const string DlPortIgnoredWarning = "IDNET_DL_PORT is ignored: /downloads is served on the web port";

    [Fact]
    public async Task A_Legacy_Dl_Port_Is_Ignored_With_One_Warning_And_Downloads_Answer_On_The_Web_Port()
    {
        // An existing unit carries IDNET_DL=1 IDNET_DL_PORT=8789: it must keep starting, say once that the port is ignored, bind
        // nothing on it and serve /downloads from the web host instead. A free port stands in for 8789 so a stray listener is observable.
        var dll = ServerDll();
        Assert.True(File.Exists(dll), $"idnet-server.dll not found next to the tests ({dll})");

        int legacy = FreePort();
        string[] args = ["--data", TempDir(), "--tcp", FreePort().ToString(), "--udp", FreePort().ToString(), "--web-port", "0", "--log-level", "info"];
        var env = new Dictionary<string, string>
        {
            ["IDNET_DL"] = "1",
            ["IDNET_DL_PORT"] = legacy.ToString(),
            ["IDNET_DL_DIR"] = _dlDir,
        };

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
            Assert.False(connected, $"something IS listening on the ignored IDNET_DL_PORT {legacy}");
        }
        finally { await run.DisposeAsync(); }
    }

    [Fact]
    public async Task Env_Only_Dl_Without_The_Web_Host_Warns_And_Runs_With_Downloads_Off()
    {
        // IDNET_DL=1 alone (an installed unit without the web ui) must NOT exit — systemd would restart-loop it — it warns and serves nothing.
        var dll = ServerDll();
        Assert.True(File.Exists(dll), $"idnet-server.dll not found next to the tests ({dll})");

        var run = await ServerRun.Start(dll, ["--data", TempDir(), "--tcp", FreePort().ToString(), "--udp", FreePort().ToString(), "--log-level", "info"],
            new Dictionary<string, string> { ["IDNET_DL"] = "1" });
        try
        {
            Assert.True(await run.WaitOut(l => l.Contains("Ctrl+C to stop."), 60_000), $"server did not start:\n{run.Dump()}");
            Assert.Single(run.Out, l => l.Contains("downloads are on") && l.Contains("web port") && l.Contains("running with downloads off")); // spec #236 task 02: one warning naming both switch sources and the answer
            Assert.False(run.Out.Any(l => l.StartsWith("downloads :") || l.StartsWith("updates")), "downloads were announced although the web host is off: " + run.Dump()); // the banner lines only — the warning itself starts with "downloads are on"
        }
        finally { await run.DisposeAsync(); }
    }

    private static string TempDir() => Path.Combine(Path.GetTempPath(), $"idnet-dl-proc-{Guid.NewGuid():N}");

    /// <summary>Runs the built idnet-server binary as a child process and captures its console output line by line.</summary>
    // ---- live enable/dir switch (spec #236 task 02): /api/downloads/config, no restart ---------------------

    /// <summary>A web host wired the way Program.cs wires the <see cref="DownloadsRuntime"/> — shared holder + source +
    /// settings.json on a fresh temp data dir (the update-sign-key file lives there). <paramref name="keyJson"/> pre-seeds
    /// that key file (foreign valid key or corruption), <paramref name="enabledAtBoot"/> takes the Program.cs boot path
    /// (<c>ActivateAtBoot</c> with a loaded key) instead of starting off.</summary>
    private (WebServer Web, HttpClient Http, DownloadsRuntime Rt, SettingsStore Settings, string KeyPath) StartLive(
        string? keyJson = null, bool enabledAtBoot = false, string? dlDir = null)
    {
        var dataDir = Path.Combine(_root, "live-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        var keyPath = Path.Combine(dataDir, UpdateSigningKeyStore.FileName);
        if (keyJson is not null)
        {
            File.WriteAllText(keyPath, keyJson);
        }

        var settings = SettingsStore.Open(Path.Combine(dataDir, "settings.json"));
        var dir = dlDir ?? _dlDir;
        var rt = new DownloadsRuntime(dir, dataDir);
        rt.Source = new PublicDownloadsSource(null, settings, () => "http://100.64.0.1:8787/downloads/"); // the mesh-root shape Program.cs passes
        if (enabledAtBoot)
        {
            rt.ActivateAtBoot(UpdateSigningKeyStore.LoadOrMint(keyPath, out _));
        }

        var web = new WebServer(new WebOptions(0, Token, new InMemoryNetworkRegistry(), new ClientStore(null, new byte[32]),
            DownloadsEnabled: enabledAtBoot, DownloadsDir: dir, DownloadsState: rt.State, Downloads: rt, Settings: settings));
        web.Start();
        var http = new HttpClient { BaseAddress = new Uri(web.BaseUrl), Timeout = TimeSpan.FromSeconds(10) };
        _cleanup.Add(async () => { http.Dispose(); await web.DisposeAsync(); rt.Dispose(); });
        return (web, http, rt, settings, keyPath);
    }

    /// <summary>An authenticated (or deliberately tokenless, <paramref name="token"/> = null) call against /api/*.</summary>
    private static async Task<(int Status, string Body)> ApiAsync(HttpClient http, HttpMethod method, string path, string? json = null, string? token = Token)
    {
        using var req = new HttpRequestMessage(method, path)
        {
            Content = json is null ? null : new StringContent(json, Encoding.UTF8, "application/json"),
        };
        if (token is not null)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        using var res = await http.SendAsync(req);
        return ((int)res.StatusCode, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Live_Toggle_Off_Then_On_Off_Switches_Everything_Without_A_Restart()
    {
        var (_, http, rt, settings, keyPath) = StartLive(); // boots OFF (no IDNET_DL, no settings) — but the web host serves
        Assert.False(rt.Enabled);

        Assert.Equal(401, (await ApiAsync(http, HttpMethod.Get, "/api/downloads/config", token: null)).Status);

        // Off: the public surface answers 404 everywhere, the card shows an empty disabled view, writes and the update
        // source explain WHY (503) instead of pretending to work.
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/downloads/")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/downloads/manifest.json")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/downloads/{VNew}/idnet-client-linux-x64")).StatusCode);
        Assert.Equal(503, (await ApiAsync(http, HttpMethod.Put, $"/api/downloads/artifact/{VNew}/idnet-client-linux-x64", "")).Status);
        var (srcStatus, srcBody) = await ApiAsync(http, HttpMethod.Get, "/api/downloads/source");
        Assert.Equal(503, srcStatus);
        Assert.Contains("disabled", srcBody);
        var (cardStatus, cardBody) = await ApiAsync(http, HttpMethod.Get, "/api/downloads");
        Assert.Equal(200, cardStatus);
        Assert.Contains("\"enabled\":false", cardBody);

        var (cfgStatus, cfgBody) = await ApiAsync(http, HttpMethod.Get, "/api/downloads/config");
        Assert.Equal(200, cfgStatus);
        Assert.Contains("\"enabled\":false", cfgBody);
        Assert.Contains(Path.GetFullPath(_dlDir), cfgBody);
        Assert.False(File.Exists(keyPath)); // disabled at boot → the sign key is NOT minted behind the operator's back

        // Enable — LIVE: the very next request serves the catalog sitting in the dir, the key is minted, settings.json
        // records the state for the next start (where env IDNET_DL/IDNET_DL_DIR still override).
        Assert.Equal(200, (await ApiAsync(http, HttpMethod.Put, "/api/downloads/config", """{"enabled":true}""")).Status);
        Assert.True(rt.Enabled);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/downloads/manifest.json")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"/downloads/{VNew}/idnet-client-linux-x64")).StatusCode);
        Assert.Equal(200, (await ApiAsync(http, HttpMethod.Get, "/api/downloads/source")).Status);
        Assert.Contains("\"enabled\":true", (await ApiAsync(http, HttpMethod.Get, "/api/downloads")).Body);
        Assert.True(File.Exists(keyPath)); // minted on enable, since absent
        Assert.True(settings.Get(SettingsStore.DownloadsEnabledKey, false));

        // Disable — LIVE again, same process, same sockets: 404/503/empty-card come back on the next request.
        Assert.Equal(200, (await ApiAsync(http, HttpMethod.Put, "/api/downloads/config", """{"enabled":false}""")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/downloads/manifest.json")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/downloads/{VNew}/idnet-client-linux-x64")).StatusCode);
        Assert.Equal(503, (await ApiAsync(http, HttpMethod.Get, "/api/downloads/source")).Status);
        Assert.Contains("\"enabled\":false", (await ApiAsync(http, HttpMethod.Get, "/api/downloads")).Body);
        Assert.False(settings.Get(SettingsStore.DownloadsEnabledKey, true));
    }

    [Fact]
    public async Task Enable_Mints_The_Sign_Key_If_Absent_But_Never_Overwrites_What_Exists()
    {
        var (_, http, rt, _, keyPath) = StartLive();
        Assert.Equal(200, (await ApiAsync(http, HttpMethod.Put, "/api/downloads/config", """{"enabled":true}""")).Status);
        var minted = File.ReadAllBytes(keyPath);
        var store = UpdateSigningKeyStore.LoadOrMint(keyPath, out var reminted);
        Assert.False(reminted); // a valid file loads, never silently re-mints (a re-mint would un-pin every client)
        Assert.Equal(store.PublicHex, rt.SignPublicKey);

        Assert.Equal(200, (await ApiAsync(http, HttpMethod.Put, "/api/downloads/config", """{"enabled":false}""")).Status);
        Assert.Equal(200, (await ApiAsync(http, HttpMethod.Put, "/api/downloads/config", """{"enabled":true}""")).Status);
        Assert.Equal(minted, File.ReadAllBytes(keyPath)); // re-enable keeps the SAME key bytes
        Assert.Equal(store.PublicHex, rt.SignPublicKey);

        // A foreign key planted before enable (the operator restored/rotated it deliberately): used as-is, byte-for-byte.
        var (web2, http2, rt2, _, keyPath2) = StartLive(keyJson: File.ReadAllText(keyPath));
        Assert.Equal(200, (await ApiAsync(http2, HttpMethod.Put, "/api/downloads/config", """{"enabled":true}""")).Status);
        Assert.Equal(File.ReadAllText(keyPath), File.ReadAllText(keyPath2));
        Assert.Equal(store.PublicHex, rt2.SignPublicKey);
    }

    [Fact]
    public async Task Enable_With_A_Corrupt_Sign_Key_Answers_500_And_Leaves_Everything_Off()
    {
        var corrupt = "{ not json at all";
        var (_, http, rt, settings, keyPath) = StartLive(keyJson: corrupt);
        var (status, body) = await ApiAsync(http, HttpMethod.Put, "/api/downloads/config", """{"enabled":true}""");
        Assert.Equal(500, status);
        Assert.Contains("cannot enable downloads", body); // a clear answer, not a silent re-mint (that would un-pin every client)

        Assert.False(rt.Enabled); // the failed enable moved NOTHING
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/downloads/manifest.json")).StatusCode);
        Assert.Equal(corrupt, File.ReadAllText(keyPath)); // the key file is never overwritten — restoring it is the operator's call
        Assert.False(settings.Get(SettingsStore.DownloadsEnabledKey, false)); // and the persisted state was not touched either

        var (_, cfgBody) = await ApiAsync(http, HttpMethod.Get, "/api/downloads/config");
        Assert.Contains("\"enabled\":false", cfgBody); // the card still reads off — the admin can go fix the file and retry

        // The documented partial application (dir-before-enable): with the SAME corrupt key a two-field body 500s on
        // the enable, yet the dir field it carried HAS already been applied AND persisted — no undo, the retry of the
        // toggle after fixing the key starts on the new dir.
        var dirB = Path.Combine(_root, "dl-partial-" + Guid.NewGuid().ToString("N"));
        var (_, http2, rt2, settings2, _) = StartLive(keyJson: corrupt);
        var (dStatus, _) = await ApiAsync(http2, HttpMethod.Put, "/api/downloads/config", $$"""{"dir":"{{dirB}}","enabled":true}""");
        Assert.Equal(500, dStatus);
        Assert.False(rt2.Enabled); // the enable failed — downloads stay off…
        Assert.Equal(dirB, rt2.Dir); // …but the dir switch stands
        Assert.Equal(dirB, settings2.Get<string?>(SettingsStore.DownloadsDirKey, null)); // …and is persisted for the next boot
    }

    [Fact]
    public async Task Live_Dir_Switch_Reloads_The_Catalog_On_The_Next_Request()
    {
        const string VDirB = "2026.11.01-101010";
        var dirB = Path.Combine(_root, "dl-b-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dirB, VDirB));
        File.WriteAllBytes(Path.Combine(dirB, VDirB, "idnet-client-linux-x64"), [1, 2, 3]);
        var manifestB = new DownloadsManifest { Latest = VDirB, Versions = [Entry(VDirB, [1, 2, 3])] };
        File.WriteAllText(Path.Combine(dirB, "manifest.json"), manifestB.ToJson());

        var (_, http, rt, settings, _) = StartLive(enabledAtBoot: true); // ON on the fixture dir (VNew/VOld)
        Assert.Contains(VNew, await http.GetStringAsync("/downloads/manifest.json"));

        Assert.Equal(200, (await ApiAsync(http, HttpMethod.Put, "/api/downloads/config", $$"""{"dir":"{{dirB}}"}""")).Status);
        Assert.Equal(dirB, rt.Dir); // the same holder instance re-read the NEW dir in place — SSE subscriptions survive
        var body = await http.GetStringAsync("/downloads/manifest.json");
        Assert.Contains(VDirB, body);
        Assert.DoesNotContain(VNew, body);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"/downloads/{VDirB}/idnet-client-linux-x64")).StatusCode); // artifacts serve from the new dir
        Assert.Contains(Path.GetFullPath(dirB), (await ApiAsync(http, HttpMethod.Get, "/api/downloads")).Body); // the card follows
        Assert.Equal(dirB, settings.Get<string?>(SettingsStore.DownloadsDirKey, null)); // and the next boot starts there

        // A two-field body while OFF applies the dir FIRST, so enabling loads the NEW dir's catalog, never the old one.
        var (web2, http2, rt2, _, _) = StartLive();
        Assert.Equal(200, (await ApiAsync(http2, HttpMethod.Put, "/api/downloads/config", $$"""{"dir":"{{dirB}}","enabled":true}""")).Status);
        Assert.Contains(VDirB, await http2.GetStringAsync("/downloads/manifest.json"));
        Assert.True(rt2.Enabled);
    }

    [Fact]
    public async Task Config_Validation_Rejects_Garbage_And_A_Bare_Host_Without_Runtime_Answers_503()
    {
        var (_, http, rt, settings, _) = StartLive();
        foreach (var bad in new[] { "{}", """{"enabled":"yes"}""", """{"enabled":1}""", """{"dir":""}""", """{"dir":null}""", "true", """{"dir":42}""" })
        {
            Assert.Equal(400, (await ApiAsync(http, HttpMethod.Put, "/api/downloads/config", bad)).Status);
        }

        // A dir the OS cannot name at all (a NUL riding in the JSON string) used to escape Path.GetFullPath as an
        // unstyled 500 — it answers the same 400 family, store and live dir untouched.
        var (nulStatus, nulBody) = await ApiAsync(http, HttpMethod.Put, "/api/downloads/config", """{"dir":"x\u0000y"}""");
        Assert.Equal(400, nulStatus);
        Assert.Contains("bad 'dir'", nulBody);
        Assert.Equal(_dlDir, rt.Dir);
        Assert.True(settings.Get<string?>(SettingsStore.DownloadsDirKey, null) is null);

        Assert.Equal(400, (await ApiAsync(http, HttpMethod.Put, "/api/downloads/config")).Status); // no body at all
        Assert.False(rt.Enabled); // none of the rejects moved the state
        Assert.Equal(401, (await ApiAsync(http, HttpMethod.Get, "/api/downloads/config", token: null)).Status);

        await using var bare = StartWeb(downloadsEnabled: true, _dlDir); // a test host with the legacy trio, no runtime
        using var bareHttp = Client(bare.BaseUrl);
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/downloads/config");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await bareHttp.SendAsync(req)).StatusCode);
    }

    [Fact]
    public async Task Registration_Announcement_Follows_The_Live_Switch()
    {
        var (_, http, rt, _, _) = StartLive();
        Assert.Null(rt.Announcement()); // OFF → the Registered reply carries no update field at all

        int fired = 0;
        rt.Changed += () => fired++; // Program.cs hangs the UpdateNotify push on exactly this event

        Assert.Equal(200, (await ApiAsync(http, HttpMethod.Put, "/api/downloads/config", """{"enabled":true}""")).Status);
        var announcement = rt.Announcement();
        Assert.NotNull(announcement); // ON → announced from the wired root + loaded catalog
        Assert.Equal(VNew, announcement.Version);
        Assert.Equal("http://100.64.0.1:8787/downloads/", announcement.BaseUrl);
        Assert.NotNull(rt.SignPublicKey); // and the clients' pin travels with it

        Assert.Equal(200, (await ApiAsync(http, HttpMethod.Put, "/api/downloads/config", """{"enabled":false}""")).Status);
        Assert.Null(rt.Announcement());
        Assert.Null(rt.SignPublicKey);
        Assert.True(fired >= 2); // enable AND disable each pushed the (new / null) announcement to live members
    }

    // ---- staging-only DELETE + undeleted surfacing (spec #236 task 03) ------------------------------

    /// <summary>A host with a <see cref="ReleasePublisher"/> wired the legacy way (<see cref="WebOptions.DownloadsPublisher"/>)
    /// on a private temp dir — the write routes and the publisher's per-request reports need one; the factory builds the
    /// publisher against the host's catalog holder (so publishes hot-reload the card, the Program.cs shape) and may inject
    /// the undeletable-file seam. Key lives OUTSIDE the served dir.</summary>
    private (WebServer Web, HttpClient Http) StartPublisherHost(string dlDir, Func<DownloadsState, ReleasePublisher> publisherFactory)
    {
        var state = new DownloadsState(dlDir);
        var web = new WebServer(new WebOptions(0, Token, new InMemoryNetworkRegistry(), new ClientStore(null, new byte[32]),
            DownloadsEnabled: true, DownloadsDir: dlDir, DownloadsState: state, DownloadsPublisher: publisherFactory(state)));
        web.Start();
        var http = new HttpClient { BaseAddress = new Uri(web.BaseUrl), Timeout = TimeSpan.FromSeconds(10) };
        _cleanup.Add(async () => { http.Dispose(); await web.DisposeAsync(); });
        return (web, http);
    }

    private static string TempKeyFile(string name) => Path.Combine(Path.GetTempPath(), $"idnet-dl-e2e-keys-{name}", "update-sign-key.json");

    private static async Task<(int Status, string Body)> PutArtifactAsync(HttpClient http, string version, string name, byte[] body)
    {
        using var req = new HttpRequestMessage(HttpMethod.Put, $"/api/downloads/artifact/{version}/{name}") { Content = new ByteArrayContent(body) };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        using var res = await http.SendAsync(req);
        return ((int)res.StatusCode, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Delete_Staging_Only_Version_Is_204_And_The_Dir_Is_Gone_Unknown_Stay_404()
    {
        // Spec #236: the interrupted upload the admin aborts mid-publish used to be undeletable — the version is unknown to the
        // catalog (404) while its .staging-<version>/ holds the bytes. The route now removes it and answers 204 like any rollback.
        const string Staged = "2026.10.09.090000";
        var dir = Path.Combine(_root, "staging-only-" + Guid.NewGuid().ToString("N"));
        var (_, http) = StartPublisherHost(dir, state => new ReleasePublisher(dir, onChanged: state.Reload, signingKeyPath: TempKeyFile("staging-only")));

        var staging = Path.Combine(dir, ".staging-" + Staged); // the interrupted-upload shape: bytes, no version dir
        Directory.CreateDirectory(staging);
        File.WriteAllBytes(Path.Combine(staging, "idnet-client-linux-x64"), [1, 2, 3]);

        Assert.Equal(204, (await ApiAsync(http, HttpMethod.Delete, $"/api/downloads/{Staged}")).Status);
        Assert.False(Directory.Exists(staging));
        Assert.Equal(404, (await ApiAsync(http, HttpMethod.Delete, $"/api/downloads/{Staged}")).Status); // gone now — the unknown version is 404 again, as before
        Assert.Equal(404, (await ApiAsync(http, HttpMethod.Delete, "/api/downloads/2099.01.01.000000")).Status);
        Assert.Equal(400, (await ApiAsync(http, HttpMethod.Delete, "/api/downloads/not-a-stamp")).Status);

        var (cardStatus, cardBody) = await ApiAsync(http, HttpMethod.Get, "/api/downloads");
        Assert.Equal(200, cardStatus);
        Assert.Contains("\"staging\":[]", cardBody); // the inventory the card showed the leftover in follows the delete…
        Assert.Contains("\"undeleted\":[]", cardBody); // …and nothing failed to delete on this dir
    }

    [Fact]
    public async Task Undeletable_Superseded_Copy_Is_Listed_On_Get_Downloads_While_Publishing_Keeps_Working()
    {
        const string V1 = "2026.10.09.090000";
        const string V2 = "2026.10.10.100000";
        const string V3 = "2026.10.11.110000";
        var dir = Path.Combine(_root, "undeleted-" + Guid.NewGuid().ToString("N"));
        UndeletablePublisher publisher = null!; // captured by the host wiring below
        var (_, http) = StartPublisherHost(dir, state => publisher = new UndeletablePublisher(dir, state, TempKeyFile("undeleted"), Path.Combine(dir, V1))); // v1's copies refuse deletion (foreign owner)

        Assert.Equal(200, (await PutArtifactAsync(http, V1, "idnet-client-linux-x64", [1, 1, 1])).Status);
        Assert.Equal(200, (await ApiAsync(http, HttpMethod.Post, "/api/downloads/publish", $$"""{"version":"{{V1}}"}""")).Status);

        // V2 supersedes V1's only platform copy: retention names the path, cannot remove it — and the publish stays 200.
        Assert.Equal(200, (await PutArtifactAsync(http, V2, "idnet-client-linux-x64", [2, 2, 2])).Status);
        Assert.Equal(200, (await ApiAsync(http, HttpMethod.Post, "/api/downloads/publish", $$"""{"version":"{{V2}}"}""")).Status);
        Assert.True(File.Exists(Path.Combine(dir, V1, "idnet-client-linux-x64"))); // the superseded bytes linger for the operator…

        var (cardStatus, cardBody) = await ApiAsync(http, HttpMethod.Get, "/api/downloads");
        Assert.Equal(200, cardStatus);
        using (var doc = JsonDocument.Parse(cardBody))
        {
            var undeleted = doc.RootElement.GetProperty("undeleted").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert.Contains(Path.Combine(dir, V1, "idnet-client-linux-x64"), undeleted); // …and are NAMED on the card
            var versions = doc.RootElement.GetProperty("versions").EnumerateArray().ToList();
            Assert.Equal(V2, versions[0].GetProperty("version").GetString()); // the catalog stayed the truth while publishing kept working
            Assert.Contains(V1, versions.Select(v => v.GetProperty("version").GetString())); // V1 survives while its file does
        }

        // The same path is retried by the next pass: with the obstacle gone the entry disappears from the report.
        publisher.Blocking = false;
        Assert.Equal(200, (await PutArtifactAsync(http, V3, "idnet-client-linux-x64", [3, 3, 3])).Status);
        Assert.Equal(200, (await ApiAsync(http, HttpMethod.Post, "/api/downloads/publish", $$"""{"version":"{{V3}}"}""")).Status);
        Assert.False(File.Exists(Path.Combine(dir, V1, "idnet-client-linux-x64")));
        using (var doc = JsonDocument.Parse((await ApiAsync(http, HttpMethod.Get, "/api/downloads")).Body))
        {
            Assert.Empty(doc.RootElement.GetProperty("undeleted").EnumerateArray());
        }
    }

    [Fact]
    public async Task Delete_Of_A_Staging_Dir_With_An_In_Flight_Publish_Is_409_And_The_Dir_Survives()
    {
        // Spec #236 review: the rollback route must not rip .staging-<version>/ out from under this server's OWN running
        // publish — the sweep's ownership posture now answers 409 while the write is in flight, and the publish lands.
        const string Staged = "2026.10.09.090000";
        var dir = Path.Combine(_root, "staging-busy-" + Guid.NewGuid().ToString("N"));
        GatedPublisher publisher = null!; // captured by the host wiring below
        var (_, http) = StartPublisherHost(dir, state => publisher = new GatedPublisher(dir, state, TempKeyFile("staging-busy")));

        Assert.Equal(200, (await PutArtifactAsync(http, Staged, "idnet-client-linux-x64", [1, 2, 3])).Status);
        var publish = Task.Run(() => ApiAsync(http, HttpMethod.Post, "/api/downloads/publish", $$"""{"version":"{{Staged}}"}"""));
        Assert.True(publisher.Entered.Wait(TimeSpan.FromSeconds(10)), "the gated publish never started"); // held between the checks and the atomic move

        var staging = Path.Combine(dir, ".staging-" + Staged);
        var (status, body) = await ApiAsync(http, HttpMethod.Delete, $"/api/downloads/{Staged}");
        Assert.Equal(409, status);
        Assert.Contains("in progress", body);
        Assert.True(Directory.Exists(staging)); // the refused delete left the running publish's bytes alone
        Assert.Contains("\"staging\":[{", (await ApiAsync(http, HttpMethod.Get, "/api/downloads")).Body); // still inventory-able on the card

        publisher.Release.Set();
        Assert.Equal(200, (await publish).Status); // the publish completes on the very dir the DELETE tried to take
        Assert.True(File.Exists(Path.Combine(dir, Staged, "idnet-client-linux-x64")));
    }

    /// <summary>The delete seam of spec #236: the production shape is an artifact tree rsynced in by another user — the service
    /// user names the path but cannot remove it. Deterministic whatever user runs the suite (root ignores a chmod seam).</summary>
    private sealed class UndeletablePublisher(string downloadsDir, DownloadsState state, string signingKeyPath, string blockedPrefix)
        : ReleasePublisher(downloadsDir, onChanged: state.Reload, signingKeyPath: signingKeyPath)
    {
        public bool Blocking = true;

        protected override void DeleteFileBestEffort(string file)
        {
            if (Blocking && file.Contains(blockedPrefix, StringComparison.Ordinal))
            {
                throw new UnauthorizedAccessException($"access to '{file}' denied (foreign owner)");
            }

            base.DeleteFileBestEffort(file);
        }

        protected override void DeleteDirBestEffort(string dir)
        {
            if (Blocking && dir.Contains(blockedPrefix, StringComparison.Ordinal))
            {
                throw new UnauthorizedAccessException($"access to '{dir}' denied (foreign owner)");
            }

            base.DeleteDirBestEffort(dir);
        }
    }

    /// <summary>The ReleasePublisherTests single-flight gate seam (its pattern, not its code): holds <c>PublishCore</c> on a
    /// signal so the endpoint test lands the DELETE deterministically while the publish owns its staging dir.</summary>
    private sealed class GatedPublisher(string downloadsDir, DownloadsState state, string signingKeyPath)
        : ReleasePublisher(downloadsDir, onChanged: state.Reload, signingKeyPath: signingKeyPath)
    {
        public ManualResetEventSlim Entered { get; } = new(false);
        public ManualResetEventSlim Release { get; } = new(false);

        protected override DownloadsManifest PublishCore(string version, string? expectedManifestJson)
        {
            Entered.Set();
            if (!Release.Wait(TimeSpan.FromSeconds(10)))
            {
                throw new TimeoutException("test gate never released");
            }

            return base.PublishCore(version, expectedManifestJson);
        }
    }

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
