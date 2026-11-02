using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IdNet.Core.Updates;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>The public /downloads endpoint (plan client-auto-update task 02) over real HTTP against a temp downloads dir — the server's ONE public surface on its own port. Pins what may and may not exist there: static index shell (catalog-independent since task 05), manifest.json bytes straight off disk, artifact bytes + exact Content-Length,
/// 404s for unknown versions/files and traversal attempts (nothing outside &lt;dl-dir&gt; is ever served), no admin route leaking onto the port. The disabled-by-default criterion is checked with a real process: a server started without --dl/IDNET_DL opens no listener on the default dl port, an enabled one binds its requested port.</summary>
public class DownloadEndpointTests : IAsyncLifetime
{
    private const string VOld = "2026.10.07-120000";
    private const string VNew = "2026.10.08-153000";

    /// <summary>Marker content of the file that lives OUTSIDE the downloads dir — a traversal success would serve it.</summary>
    private const string SiblingMarker = "SIBLING-SECRET-MUST-NOT-BE-SERVED";

    private byte[] _newArtifact = null!;  // deterministic pattern for <VNew>/idnet-client-linux-x64 (crosses buffer boundaries)
    private byte[] _oldArtifact = null!;  // distinct content, so a cross-version mix-up is caught
    private string _root = null!;         // temp root: downloads/ (the dl dir) + sibling-secret.txt OUTSIDE it
    private string _dlDir = null!;
    private int _port;                    // the resolved ephemeral port — dial loopback with it (AnyIP includes 127.0.0.1)
    private DownloadsServer? _server;
    private HttpClient? _http;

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

        _server = new DownloadsServer(new DownloadsOptions(0, _dlDir));
        _server.Start();
        _port = new Uri(_server.BaseUrl).Port; // BaseUrl is http://[::]:<port> for an AnyIP bind — resolve the ephemeral port from it
        _http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_port}/"), Timeout = TimeSpan.FromSeconds(5) };
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _http?.Dispose();
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        Directory.Delete(_root, true);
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
        using var res = await _http!.GetAsync("/downloads/");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Contains("text/html", res.Content.Headers.ContentType?.ToString());

        // The index is the embedded single-file shell (task 05 swap): identical bytes whatever the catalog holds.
        var html = await res.Content.ReadAsStringAsync();
        Assert.DoesNotContain(VNew, html);
        Assert.DoesNotContain(VOld, html);

        var emptyDir = Path.Combine(_root, "empty-dl"); // under _root — DisposeAsync removes it with everything else
        Directory.CreateDirectory(emptyDir);
        await using var emptyServer = new DownloadsServer(new DownloadsOptions(0, emptyDir));
        emptyServer.Start();
        int emptyPort = new Uri(emptyServer.BaseUrl).Port; // AnyIP bind — dial loopback like InitializeAsync does
        using var emptyHttp = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{emptyPort}/"), Timeout = TimeSpan.FromSeconds(5) };
        using var emptyRes = await emptyHttp.GetAsync("/downloads/");
        Assert.Equal(HttpStatusCode.OK, emptyRes.StatusCode);
        Assert.Contains("text/html", emptyRes.Content.Headers.ContentType?.ToString());
        Assert.Equal(html, await emptyRes.Content.ReadAsStringAsync()); // same bytes for an empty catalog

        // The versions/latest/sha256 data the old server-rendered page carried now lives on manifest.json (verbatim serving: Manifest_Json_Serves_The_On_Disk_Bytes_Verbatim).
        using var man = await _http.GetAsync("/downloads/manifest.json");
        Assert.Equal(HttpStatusCode.OK, man.StatusCode);
        using var doc = JsonDocument.Parse(await man.Content.ReadAsStringAsync());
        Assert.Equal(VNew, doc.RootElement.GetProperty("latest").GetString()); // the manifest's latest marker survives
        var versions = doc.RootElement.GetProperty("versions").EnumerateArray().Select(v => v.GetProperty("version").GetString()).ToArray();
        Assert.Contains(VOld, versions);
        Assert.Contains(VNew, versions);
        Assert.Contains(Convert.ToHexString(SHA256.HashData(_newArtifact)).ToLowerInvariant(), await man.Content.ReadAsStringAsync()); // sha256 clients verify against
    }

    // ---- manifest + artifacts -------------------------------------------------------------------

    [Fact]
    public async Task Manifest_Json_Serves_The_On_Disk_Bytes_Verbatim()
    {
        using var res = await _http!.GetAsync("/downloads/manifest.json");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        // Exact bytes — served straight from disk, not re-serialized.
        Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(_dlDir, "manifest.json")), await res.Content.ReadAsByteArrayAsync());
        Assert.Equal("manifest.json", res.Content.Headers.ContentDisposition?.FileName); // the same disposition rule applies uniformly (the page fetches this via JS, which ignores Content-Disposition)
    }

    [Fact]
    public async Task Artifact_Serves_Exact_Bytes_And_Content_Length()
    {
        using var res = await _http!.GetAsync($"/downloads/{VNew}/idnet-client-linux-x64");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = await res.Content.ReadAsByteArrayAsync();
        Assert.Equal(_newArtifact, body); // exact bytes
        Assert.Equal((long)_newArtifact.Length, res.Content.Headers.ContentLength); // Content-Length set and correct

        // issue #27: an explicit download name makes ASP.NET emit Content-Disposition — without it browsers save extensionless artifacts as <name>.txt.
        Assert.True(res.Content.Headers.TryGetValues("Content-Disposition", out var cd));
        Assert.Single(cd!);
        Assert.Equal("attachment; filename=idnet-client-linux-x64; filename*=UTF-8''idnet-client-linux-x64", cd.First()); // attachment (not inline), named after the artifact — plain-token filename plus its RFC 5987 filename* twin, both as ASP.NET emits them

        using var old = await _http.GetAsync($"/downloads/{VOld}/idnet-client-linux-x64");
        Assert.Equal(HttpStatusCode.OK, old.StatusCode);
        Assert.Equal(_oldArtifact, await old.Content.ReadAsByteArrayAsync()); // no cross-version mix-up
    }

    [Fact]
    public async Task Unknown_Version_Or_File_Is_404_Not_500()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _http!.GetAsync("/downloads/2099.01.01-000000/idnet-client-linux-x64")).StatusCode); // unknown version
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync($"/downloads/{VNew}/nope.bin")).StatusCode); // unknown file in an existing version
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
            "/downloads/%2Fetc%2Fpasswd",                              // absolute path
        };

        foreach (var p in attempts)
        {
            var (status, body) = await RawGetAsync(_port, p);
            Assert.InRange(status, 400, 499); // rejected — never a 5xx crash on the public surface
            Assert.DoesNotContain(SiblingMarker, Encoding.Latin1.GetString(body)); // and nothing outside <dl-dir> is served
        }
    }

    /// <summary>A raw HTTP GET (no client-side path normalization) so traversal attempts reach the router exactly as written.</summary>
    private static async Task<(int Status, byte[] Body)> RawGetAsync(int port, string rawPath)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", port);
        var stream = tcp.GetStream();

        const byte Cr = (byte)'\r', Lf = (byte)'\n';
        var req = Encoding.ASCII.GetBytes($"GET {rawPath} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nConnection: close\r\n\r\n");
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

    // ---- no admin surface on this port -------------------------------------------------------------

    [Fact]
    public async Task No_Admin_Route_Leaks_Onto_The_Download_Port()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _http!.GetAsync("/api/networks")).StatusCode);  // the admin API is a different app entirely
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync("/join/x")).StatusCode);         // join links live on the loopback plane too
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync("/")).StatusCode);               // no catch-all static UI here either — only /downloads/* exists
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
        // Process check (the deterministic way to observe "no listener at all"): start the real binary WITHOUT --dl/IDNET_DL, wait for it to be up, then probe the default dl port.
        var dll = ServerDll();
        Assert.True(File.Exists(dll), $"idnet-server.dll not found next to the tests ({dll})");

        var run = await ServerRun.Start(dll, ["--data", TempDir(), "--tcp", FreePort().ToString(), "--udp", FreePort().ToString()]);
        try
        {
            Assert.True(await run.WaitOut(l => l.Contains("Ctrl+C to stop."), 60_000), $"server did not start:\n{run.Dump()}");
            Assert.False(run.Out.Any(l => l.StartsWith("downloads")), "a downloads surface was announced although --dl was not given: " + run.Dump()); // no listener, no echo line

            using var probe = new TcpClient();
            bool connected;
            try { await probe.ConnectAsync("127.0.0.1", 8789).WaitAsync(TimeSpan.FromSeconds(5)); connected = true; } catch (Exception) { connected = false; } // refused/timeout — nothing listens on the default dl port
            Assert.False(connected, "something IS listening on the default download port 8789 although --dl was not given");
        }
        finally { await run.DisposeAsync(); }
    }

    [Fact]
    public async Task Enabled_The_Server_Binds_And_Serves_On_The_Requested_Port()
    {
        var dll = ServerDll();
        Assert.True(File.Exists(dll), $"idnet-server.dll not found next to the tests ({dll})");

        int dlPort = FreePort(), tcp = FreePort(), udp = FreePort();
        var run = await ServerRun.Start(dll, ["--data", TempDir(), "--tcp", tcp.ToString(), "--udp", udp.ToString(), "--dl", dlPort.ToString()]);
        try
        {
            Assert.True(await run.WaitOut(l => l.StartsWith("downloads"), 60_000), $"download endpoint did not start:\n{run.Dump()}");

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{dlPort}/"), Timeout = TimeSpan.FromSeconds(5) };
            using var res = await http.GetAsync("/downloads/"); // bound to the requested port and serving — over a real socket, not in-process
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Contains("idnet", await res.Content.ReadAsStringAsync()); // empty catalog → still the (empty-state) index page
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

        public static Task<ServerRun> Start(string dll, string[] args)
        {
            var psi = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            psi.ArgumentList.Add(dll);
            foreach (var a in args)
            {
                psi.ArgumentList.Add(a);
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
