using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.RegularExpressions;
using Xunit;

namespace IdNet.Tests;

/// <summary>End-to-end <c>--web-host</c> on the real server binary (the flag's parsing seam is <see cref="WebHostArgTests"/>;
/// the bind itself is <see cref="MeshListenerWebApiTests"/>): a missing or unparsable value exits 2 with the usage echo, and a
/// valid value actually binds the admin UI there — the acceptance "port 8787 reachable on that network" — with the one startup
/// Warn that the UI is beyond loopback and the ssh -L hint gone. Runs like AdminTokenLogTests: ephemeral control/web ports, a
/// temp data dir, the child's web-related IDNET_* env scrubbed so a developer's shell cannot decide the outcome.</summary>
public sealed class ServerWebHostCliTests
{
    private const string Token = "web-host-cli-test-token-0123456789";

    [Fact]
    public async Task An_Invalid_Value_Exits_2_With_Usage()
    {
        var (code, stdout, stderr) = await RunToExit(["--web-host", "nope"]);
        Assert.Equal(2, code);
        Assert.Contains("--web-host 'nope' is not an IP address", stderr);
        Assert.Contains("--web [PORT]", stderr); // the usage body is echoed, not just the one error line
        Assert.Equal("", stdout);
    }

    [Fact]
    public async Task A_Missing_Value_Exits_2()
    {
        var (code, _, stderr) = await RunToExit(["--web-host"]);
        Assert.Equal(2, code);
        Assert.Contains("--web-host needs a HOST argument", stderr);
    }

    [Fact]
    public async Task A_Wildcard_Bind_Serves_The_Admin_UI_And_Warns()
    {
        var data = Directory.CreateTempSubdirectory("idnet-web-host-").FullName;
        try
        {
            await using var run = await ServerRun.Start(["--data", data, "--tcp", "0", "--udp", "0", "--web", "0",
                "--web-host", "0.0.0.0", "--web-token", Token]);

            Assert.True(await run.WaitOut(l => l.Contains("web ui    : http://0.0.0.0:"), 45_000), run.Dump());
            Assert.True(await run.WaitOut(l => l.Contains("reachable beyond loopback"), 10_000), run.Dump()); // the Warn lands right after the banner
            var banner = run.OutSnapshot().First(l => l.Contains("web ui    : http://0.0.0.0:"));
            var port = int.Parse(Regex.Match(banner, @"http://0\.0\.0\.0:(\d+)").Groups[1].Value);

            Assert.Contains(run.OutSnapshot(), l => l.Contains("--web-host: the admin ui is reachable beyond loopback (bound to all interfaces)"));
            Assert.DoesNotContain(run.OutSnapshot(), l => l.Contains("(remote access: ssh -L")); // the tunnel hint is loopback-only

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var resp = await http.GetAsync($"http://127.0.0.1:{port}/"); // the wildcard really covers loopback too
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Contains("mesh control", await resp.Content.ReadAsStringAsync()); // real SPA bytes, not an error page
        }
        finally
        {
            try { Directory.Delete(data, true); } catch { /* temp cleanup */ }
        }
    }

    // ---- helpers ------------------------------------------------------------------------------------------

    private static async Task<(int Code, string Stdout, string Stderr)> RunToExit(string[] args)
    {
        var psi = ServerStartInfo(args);
        using var proc = Process.Start(psi)!;
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60)); // bounded: argument validation must exit immediately
        return (proc.ExitCode, stdout, stderr);
    }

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

        foreach (var name in new[] { "IDNET_WEB", "IDNET_WEB_PORT", "IDNET_WEB_HOST", "IDNET_WEB_TOKEN", "IDNET_DATA_DIR", "IDNET_LOG_LEVEL", "IDNET_TCP_PORT", "IDNET_UDP_PORT" })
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

        public static Task<ServerRun> Start(string[] args)
        {
            var proc = Process.Start(ServerStartInfo(args))!;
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
