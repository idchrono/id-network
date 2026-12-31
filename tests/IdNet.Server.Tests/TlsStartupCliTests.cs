using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using IdNet.Core.Logging;
using Xunit;

namespace IdNet.Tests;

/// <summary>The built-in TLS boot path end to end on the real server binary (spec #640): with <c>tls.enabled</c> on,
/// a pair that is missing, unparseable or expired FAILS the start closed — one Error naming the class, a non-zero
/// exit, and never a silent plain-http fallback (no web banner, no listening port) — the security.json fail-closed
/// pattern. A healthy pair serves https on the existing web port (the <c>web ui : https://…</c> banner, and the port
/// answers https). A pair inside the 14-day expiry window serves the same, but the daily recheck's boot pass Warns
/// while it does. Runs like <see cref="ServerWebHostCliTests"/>: ephemeral control/web ports, a temp data dir, the
/// child's web-related IDNET_* env scrubbed so a developer's shell cannot decide the outcome.</summary>
public class TlsStartupCliTests
{
    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("missing")]
    [InlineData("unparseable")]
    [InlineData("expired")]
    public async Task Bad_Tls_Pair_Fails_The_Start_Closed_With_One_Error_Naming_The_Class(string cls)
    {
        var data = NewDataDir();
        WriteSettings(data, tlsEnabled: true);
        SeedPair(data, cls); // missing → nothing written; unparseable → garbage; expired → a past window

        var (exit, stdout, stderr) = await LogLevelConfigTests.RunToExit("idnet-server.dll",
            ["--data", data, "--tcp", "0", "--udp", "0", "--web-port", "0", "--log-level", "info"]);
        var output = stdout + stderr;

        Assert.Equal(1, exit); // fail closed — the server refuses to start
        Assert.Contains($"tls: {cls}", output); // the one Error names the failure class
        Assert.DoesNotContain("web ui    :", output); // never a silent fallback — no web banner, nothing listening
        Assert.DoesNotContain("Ctrl+C to stop.", output); // the boot never reached the serving point
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Healthy_Tls_Pair_Serves_Https_On_The_Existing_Web_Port_End_To_End()
    {
        var data = NewDataDir();
        WriteSettings(data, tlsEnabled: true);
        var (certPath, _) = SeedPair(data, "healthy");

        await using var run = await TlsRun.Start(["--data", data, "--tcp", "0", "--udp", "0", "--web-port", "0", "--log-level", "info"]);
        Assert.True(await run.WaitOut(l => l.Contains("web ui    : https://127.0.0.1:"), 45_000), run.Dump());
        var banner = run.OutSnapshot().First(l => l.Contains("web ui    : https://127.0.0.1:"));
        var port = int.Parse(Regex.Match(banner, @"https://127\.0\.0\.1:(\d+)").Groups[1].Value);

        // The port answers https with the real SPA bytes, pinned to this boot's throwaway certificate.
        using var cert = X509Certificate2.CreateFromPem(File.ReadAllText(certPath), File.ReadAllText(Path.Combine(data, "tls", "key.pem")));
        using var http = new HttpClient(new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, presented, _, _) => presented?.GetCertHashString() == cert.GetCertHashString(),
            },
        })
        {
            BaseAddress = new Uri($"https://127.0.0.1:{port}"),
            Timeout = TimeSpan.FromSeconds(10),
        };

        using var resp = await http.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Contains("mesh control", await resp.Content.ReadAsStringAsync());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Certificate_Expiring_Inside_The_Window_Warns_At_Boot_Through_The_Entry_Point()
    {
        // Spec #640: the daily expiry recheck (Program.cs) runs its FIRST pass immediately at boot — a served
        // certificate inside the 14-day window Warns through ServerLog while the boot completes and keeps serving.
        // The 24 h loop is the same pass on a fixed timer (no clock seam to fast-forward it — the boot pass is the
        // one the entry point wires, and the one this covers end to end on the real binary).
        var data = NewDataDir();
        WriteSettings(data, tlsEnabled: true);
        var now = DateTimeOffset.UtcNow;
        var (certPath, _) = TlsTestCertificates.WritePair(Path.Combine(data, "tls"), notBefore: now.AddDays(-1), notAfter: now.AddDays(5)); // inside the window

        await using var run = await TlsRun.Start(["--data", data, "--tcp", "0", "--udp", "0", "--web-port", "0", "--log-level", "info"]);
        Assert.True(await run.WaitOut(l => l.Contains($"tls: certificate '{certPath}' expires in"), 45_000), run.Dump());
        Assert.True(await run.WaitOut(l => l.Contains("web ui    : https://127.0.0.1:"), 10_000), run.Dump()); // the Warn is advisory — the boot finishes and keeps serving

        var output = string.Join("\n", run.OutSnapshot());
        Assert.Contains($"tls: certificate '{certPath}' expires in 5 day(s)", output); // 5 days out — the Warn names the runway
        Assert.Contains("renew it and restart the server", output); // and the recovery with it — there is no auto-renewal
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Tls_Enabled_With_The_Web_UI_Off_Is_One_Warn_And_Never_Fails_Closed()
    {
        // tls.enabled on but no --web-port / IDNET_WEB: TLS has nothing to serve — one Warn, the boot continues
        // (coordination only), and never a fail-closed exit over a pair that was never read. The server keeps
        // running, so this uses the run-then-kill shape, not the wait-for-exit one.
        var data = NewDataDir();
        WriteSettings(data, tlsEnabled: true);
        SeedPair(data, "missing"); // the pair is absent, but with the web ui off it is never validated

        await using var run = await TlsRun.Start(["--data", data, "--tcp", "0", "--udp", "0", "--log-level", "info"]);
        Assert.True(await run.WaitOut(l => l.Contains("tls.enabled is on but the web ui is off"), 45_000), run.Dump());
        var output = string.Join("\n", run.OutSnapshot());

        Assert.Contains("tls.enabled is on but the web ui is off", output);
        Assert.DoesNotContain("tls: missing", output); // the absent pair was never validated — no fail-closed Error
        Assert.DoesNotContain("web ui    :", output); // and no web host came up (the ui is off)
    }

    // ---- helpers -------------------------------------------------------------------------------------

    private static string NewDataDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"idnet-tlsboot-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void WriteSettings(string dataDir, bool tlsEnabled)
    {
        var enabledToken = tlsEnabled ? "true" : "false";
        File.WriteAllText(Path.Combine(dataDir, "settings.json"),
            $"{{ \"version\": 1, \"settings\": {{ \"tls.enabled\": {enabledToken} }} }}");
    }

    /// <summary>Writes the pair the case needs under <paramref name="dataDir"/>/tls/ (the convention): nothing for
    /// "missing", garbage for "unparseable", a past-window pair for "expired", a healthy pair otherwise.</summary>
    private static (string CertPath, string KeyPath) SeedPair(string dataDir, string cls)
    {
        var tlsDir = Path.Combine(dataDir, "tls");
        Directory.CreateDirectory(tlsDir);
        var certPath = Path.Combine(tlsDir, "cert.pem");
        var keyPath = Path.Combine(tlsDir, "key.pem");
        switch (cls)
        {
            case "missing":
                return (certPath, keyPath); // neither file written
            case "unparseable":
                File.WriteAllText(certPath, "not a certificate");
                File.WriteAllText(keyPath, "not a key");
                return (certPath, keyPath);
            case "expired":
                var now = DateTimeOffset.UtcNow;
                return TlsTestCertificates.WritePair(tlsDir, notBefore: now.AddDays(-30), notAfter: now.AddDays(-1));
            default:
                return TlsTestCertificates.WritePair(tlsDir);
        }
    }

    /// <summary>Runs the built server binary, captures its console line by line, and waits for a match — the
    /// run-then-kill shape <see cref="ServerWebHostCliTests"/> uses for a server that keeps serving (it never exits
    /// on its own, so <see cref="LogLevelConfigTests.RunToExit"/>'s wait-for-exit does not fit the healthy-pair case).</summary>
    private sealed class TlsRun : IAsyncDisposable
    {
        private readonly Process _proc;
        private readonly ConcurrentQueue<string> _out = [];

        private TlsRun(Process proc) => _proc = proc;

        public static Task<TlsRun> Start(string[] args)
        {
            var dll = Path.Combine(AppContext.BaseDirectory, "idnet-server.dll");
            Assert.True(File.Exists(dll), $"idnet-server.dll not found next to the tests ({dll})");

            var psi = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            psi.ArgumentList.Add(dll);
            foreach (var a in args)
            {
                psi.ArgumentList.Add(a);
            }

            foreach (var name in new[] { "IDNET_WEB", "IDNET_WEB_PORT", "IDNET_WEB_TOKEN", "IDNET_DATA_DIR", IdNetLogging.LevelEnvVar, "IDNET_TCP_PORT", "IDNET_UDP_PORT", "IDNET_WEB_TRUST_PROXY", "IDNET_PUBLIC_IP" })
            {
                psi.Environment.Remove(name); // a developer's shell must not decide the outcome
            }

            var proc = Process.Start(psi)!;
            var run = new TlsRun(proc);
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
                return _out.Any(match); // a line landing at the ceiling still counts; the caller's Assert prints the dump for what never arrived
            }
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
