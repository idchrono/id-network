using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using IdNet.Core.Logging;
using IdNet.Storage;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #638 AC: the passphrase never appears in argv, logs or the log store — the live half runs the
/// REAL idnet-server binary as a child process (AdminTokenLogTests' harness style) with the passphrase on the
/// <c>IDNET_BACKUP_PASSPHRASE</c> seam and encryption enabled in a pre-placed backups.json, then creates two
/// archives over the web API — a bodyless one (the env seam's channel, the scheduled path's) and one carrying
/// the request's passphrase field (the web UI's channel) — and scans the child's argv, BOTH console streams and
/// the flushed <c>&lt;data&gt;/idnet.db</c> rows: no line ever carries passphrase material. The service-level
/// half (the log sink + the manifest) rides <see cref="BackupEncryptionTests"/>.</summary>
public class BackupPassphraseLogTests
{
    private const string Passphrase = "child-process-backup-passphrase-638";
    private const string RequestPassphrase = "child-process-request-passphrase-638";
    private const string Token = "backup-log-test-admin-code-0123456789abcdef"; // >= 32 chars — no weak-token warn

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_Backup_Passphrase_Never_Reaches_Argv_Console_Or_The_Log_Store()
    {
        var data = TempDir();
        Directory.CreateDirectory(data);
        // encryption on, schedule off (this test drives the runs): what a saved encrypted-backup config looks
        // like on disk before the server boots.
        await File.WriteAllTextAsync(Path.Combine(data, "backups.json"),
            """{"enabled":false,"intervalHours":24,"keep":14,"directory":"","encryption":{"enabled":true,"iterations":600000},"entries":[]}""");
        var run = await ServerRun.Start(["--data", data, "--tcp", "0", "--udp", "0", "--web-port", "0", "--log-level", "info"],
            new Dictionary<string, string> { ["IDNET_WEB_TOKEN"] = Token, ["IDNET_BACKUP_PASSPHRASE"] = Passphrase });
        try
        {
            Assert.True(await run.WaitOut(l => l.Contains("Ctrl+C to stop"), 60_000), "server did not finish startup:\n" + run.Dump());
            var baseUrl = Regex.Match(run.OutSnapshot().First(l => l.Contains("admin code:")), @"http://127\.0\.0\.1:\d+").Value;
            Assert.NotEmpty(baseUrl);
            using var http = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(60) };

            // a bodyless create — the env seam answers (the channel a scheduled run lives on)
            string fileName1;
            using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/backups"))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
                using var res = await http.SendAsync(req);
                Assert.Equal(HttpStatusCode.Created, res.StatusCode);
                fileName1 = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("backup").GetProperty("fileName").GetString()!;
            }

            // a create WITH the request's field — the web UI's Backups-card channel
            string fileName2;
            using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/backups"))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
                req.Content = new StringContent(JsonSerializer.Serialize(new { passphrase = RequestPassphrase }), Encoding.UTF8, "application/json");
                using var res = await http.SendAsync(req);
                Assert.Equal(HttpStatusCode.Created, res.StatusCode);
                fileName2 = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("backup").GetProperty("fileName").GetString()!;
            }

            // both runs sealed the archive — the seams worked
            Assert.EndsWith(".tar.gz.idnetenc", fileName1);
            Assert.EndsWith(".tar.gz.idnetenc", fileName2);
            Assert.True(File.Exists(Path.Combine(data, "backups", fileName1)));
            Assert.True(File.Exists(Path.Combine(data, "backups", fileName2)));

            // argv: the passphrase was never an argument — env and the POST body are the only channels
            Assert.DoesNotContain(run.Arguments, a => a.Contains(Passphrase, StringComparison.Ordinal));
            Assert.DoesNotContain(run.Arguments, a => a.Contains(RequestPassphrase, StringComparison.Ordinal));

            // console (stdout AND stderr): no line carries either passphrase …
            Assert.DoesNotContain(run.All(), l => l.Contains(Passphrase, StringComparison.Ordinal));
            Assert.DoesNotContain(run.All(), l => l.Contains(RequestPassphrase, StringComparison.Ordinal));
            // … and the scan is over real output — the runs logged
            Assert.Contains(run.All(), l => l.Contains("[backup] created", StringComparison.Ordinal));

            // the log store (the rows GET /api/logs serves): same contract, plus the level check below
            var entries = await ReadEntriesAsync(Path.Combine(data, "idnet.db"), mustContain: "[backup] created");
            Assert.DoesNotContain(entries, e => e.Message.Contains(Passphrase, StringComparison.Ordinal));
            Assert.DoesNotContain(entries, e => e.Message.Contains(RequestPassphrase, StringComparison.Ordinal));
            Assert.Contains(entries, e => e.Level == LogLevel.Info && e.Message.Contains("[backup] created"));

            // the manifest on disk never stores a passphrase either
            Assert.DoesNotContain(Passphrase, await File.ReadAllTextAsync(Path.Combine(data, "backups.json")), StringComparison.Ordinal);
            Assert.DoesNotContain(RequestPassphrase, await File.ReadAllTextAsync(Path.Combine(data, "backups.json")), StringComparison.Ordinal);
        }
        finally
        {
            await run.DisposeAsync();
            TryDelete(data);
        }
    }

    // ---- harness (AdminTokenLogTests.ServerRun's shape, plus the argv surface the AC scans) ----------------

    private static string TempDir() => Path.Combine(Path.GetTempPath(), $"idnet-bkpass-{Guid.NewGuid():N}");

    private static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
    }

    /// <summary>Reads the child server's SQLite log rows until one contains <paramref name="mustContain"/>
    /// (bounded): ServerLog writes through an async channel, so right after the runs the last accepted lines may
    /// lag their console mirror by milliseconds. A read-only store handle over the same file shares the WAL.</summary>
    private static async Task<List<LogEntry>> ReadEntriesAsync(string dbPath, string mustContain, int timeoutMs = 10_000)
    {
        SqliteLogStore? store = null;
        List<LogEntry> entries = [];
        try
        {
            await Wait.UntilAsync(() =>
            {
                if (File.Exists(dbPath))
                {
                    try
                    {
                        store ??= new SqliteLogStore(dbPath);
                        entries = [.. store.Query()];
                    }
                    catch (Exception)
                    {
                        // The child is still attaching its own store: poll again.
                    }

                    if (entries.Any(en => en.Message.Contains(mustContain, StringComparison.Ordinal)))
                    {
                        return true;
                    }
                }

                return false;
            }, TimingBudget.Beat((timeoutMs + Wait.PollMs - 1) / Wait.PollMs));
        }
        catch (TimeoutException)
        {
            // fall through: let the caller's assertions report what was missing.
        }

        return entries;
    }

    /// <summary>Runs the built idnet-server binary as a child process and captures its console output line by
    /// line; <see cref="Arguments"/> exposes the argv surface the AC's argv-scan reads.</summary>
    private sealed class ServerRun : IAsyncDisposable
    {
        private readonly Process _proc;
        private readonly ConcurrentQueue<string> _out = [];
        private readonly ConcurrentQueue<string> _err = [];

        public IReadOnlyList<string> Arguments { get; }

        private ServerRun(Process proc, IReadOnlyList<string> args)
        {
            _proc = proc;
            Arguments = args;
        }

        public static Task<ServerRun> Start(string[] args, IReadOnlyDictionary<string, string>? env = null)
        {
            var dll = Path.Combine(AppContext.BaseDirectory, "idnet-server.dll");
            Assert.True(File.Exists(dll), $"idnet-server.dll not found next to the tests ({dll})");

            var psi = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            psi.ArgumentList.Add(dll);
            foreach (var a in args)
            {
                psi.ArgumentList.Add(a);
            }

            foreach (var name in new[] { "IDNET_LOG_LEVEL", "IDNET_WEB_TOKEN", "IDNET_WEB", "IDNET_WEB_PORT", "IDNET_BACKUP_PASSPHRASE" })
            {
                psi.Environment.Remove(name); // e.g. a developer's own passphrase or token must not decide these outcomes.
            }

            if (env is not null)
            {
                foreach (var (name, value) in env)
                {
                    psi.Environment[name] = value; // the deliberate per-test supply channels (spec #638: env + the POST body, never argv)
                }
            }

            var proc = Process.Start(psi)!;
            var run = new ServerRun(proc, [.. psi.ArgumentList]);
            proc.OutputDataReceived += (_, e) => { if (e.Data is not null) { run._out.Enqueue(e.Data); } };
            proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) { run._err.Enqueue(e.Data); } };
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

        public List<string> OutSnapshot() => [.. _out];
        public List<string> All() => [.. _out, .. _err];
        public string Dump() => "stdout: " + string.Join("\n", _out) + "\nstderr: " + string.Join("\n", _err);

        public async ValueTask DisposeAsync()
        {
            try { if (!_proc.HasExited) { _proc.Kill(entireProcessTree: true); } } catch { /* already gone */ }
            try { await _proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch { /* killed anyway */ }
            _proc.Dispose();
        }
    }
}
