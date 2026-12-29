using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using IdNet.Core.Logging;
using IdNet.Storage;
using Xunit;

namespace IdNet.Tests;

/// <summary>Admin-code log hygiene (plan admin-public-exposure-hardening task 01) after the spec #236 slim-down: every line that
/// mentions the web-admin code carries only the masked shape, and an operator-supplied short code earns exactly one leveled Warn at
/// startup. The masking edges pin <see cref="AdminToken.MaskToken"/> directly; the live half runs the REAL idnet-server binary as a
/// child process (same harness style as LogLevelConfigTests / DownloadEndpointTests) with `--web-port 0` on ephemeral ports + a temp
/// data dir, then asserts over BOTH captured console output AND the flushed `<data>/idnet.db` rows (plan sqlite-storage-and-server-dashboard
/// task 05): no line — stdout or stored row — ever contains the full token, the masked form is present, the weak-token warn appears
/// exactly once at level Warn for a short IDNET_WEB_TOKEN, and NOT AT ALL when the token is generated. Plan server-ux-silent-state-traps
/// task 01 extends the live half: a generated code is persisted 0600 to <data>/web-token (never printed), one Warn names that path, the
/// code authenticates the web API, and a supplied code never touches disk. Spec #236 added the precedence: env IDNET_WEB_TOKEN beats
/// the file (argv is no longer a token source at all — the --web-token flag is gone), and a pre-existing file code is used as-is.</summary>
public class AdminTokenLogTests
{
    private const string WeakMarker = "operator-supplied admin code is only"; // ASCII head of the Program.cs weak-token Warn line.
    private const string TokenFileMarker = "generated admin code stored here"; // ASCII head of the Program.cs token-file Warn line.

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("SuperSecretAdminCode", "Supe…")] // long token → first 4 chars + ellipsis.
    [InlineData("abcde", "abcd…")]                // boundary: exactly 5 chars keeps its 4-char prefix.
    [InlineData("abcd", "…")]                     // ≤4 chars leaks too much of a hand-picked code → ellipsis alone.
    [InlineData("a", "…")]
    [InlineData("", "(none)")]                    // empty has nothing to mask beyond the absence itself.
    [InlineData(null, "(none)")]
    public void MaskToken_Keeps_Four_Chars_Max_And_Never_Repeats_A_Short_Code(string? token, string expected)
    {
        var masked = AdminToken.MaskToken(token);

        Assert.Equal(expected, masked);
        if (!string.IsNullOrEmpty(token))
        {
            Assert.DoesNotContain(masked, token!); // the mask never contains the full value for any non-empty shape (token.Length ≥ 1 ⇒ mask strictly shorter).
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Server_Start_With_Short_Env_Token_Warns_Once_And_Never_Logs_The_Full_Code()
    {
        const string token = "short1"; // operator-supplied via env, < 16 chars: warns once; masked display is "shor…".
        var data = TempDir();
        var run = await ServerRun.Start(["--data", data, "--tcp", "0", "--udp", "0", "--web-port", "0", "--log-level", "info"],
            new Dictionary<string, string> { ["IDNET_WEB_TOKEN"] = token });
        try
        {
            Assert.True(await run.WaitOut(l => l.Contains("admin code:"), 60_000), "server did not print the web-ui line:\n" + run.Dump());

            // The console mirror shows the masked prefix and nowhere the full code — stdout AND stderr.
            Assert.Contains(run.OutSnapshot(), l => l.Contains("admin code: shor") && !l.Contains(token));
            Assert.DoesNotContain(run.All(), l => l.Contains(token));

            // Exactly one leveled Warn for the weak code (mirror ⇒ it is on the console exactly once).
            Assert.Single(run.All(), l => l.Contains(WeakMarker));

            // Persisted store (per-commit writes; bounded re-read covers the async writer's last in-flight line): same contract, plus the Warn level.
            var dbPath = Path.Combine(data, "idnet.db");
            var entries = await ReadEntriesAsync(dbPath, mustContain: "admin code:");
            Assert.DoesNotContain(entries, e => e.Message.Contains(token, StringComparison.Ordinal)); // no stored row carries the full token → GET /api/logs can never serve it back.
            Assert.Contains(entries, e => e.Level == LogLevel.Info && e.Message.Contains("admin code: shor"));
            Assert.Single(entries, e => e.Level == LogLevel.Warn && e.Message.Contains(WeakMarker)); // ONE warn line, correctly leveled into the ring/store too.
        }
        finally
        {
            await run.DisposeAsync();
            TryDelete(data);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Server_Start_With_Generated_Token_Emits_No_Weak_Code_Warn()
    {
        var data = TempDir();
        var run = await ServerRun.Start(["--data", data, "--tcp", "0", "--udp", "0", "--web-port", "0", "--log-level", "info"]); // no token anywhere: IDNET_WEB_TOKEN scrubbed from the child env, empty data dir ⇒ generated 128-bit hex. (info: the banner tests read the Info lines off the mirror — the default level is warn.)
        try
        {
            Assert.True(await run.WaitOut(l => l.Contains("admin code:"), 60_000), "server did not print the web-ui line:\n" + run.Dump());

            Assert.DoesNotContain(run.All(), l => l.Contains(WeakMarker)); // a generated token never trips the warning…
            Assert.Contains(run.OutSnapshot(), l => l.Contains("admin code:")); // …while the masked startup line still shows (the generator's 32-char hex is likewise never printed in full — proven by the sibling test's absence check).
        }
        finally
        {
            await run.DisposeAsync();
            TryDelete(data);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Server_Start_With_Generated_Token_Persists_Authenticating_Token_File_And_Leaks_Nothing()
    {
        var data = TempDir();
        var run = await ServerRun.Start(["--data", data, "--tcp", "0", "--udp", "0", "--web-port", "0", "--log-level", "info"]); // no token anywhere ⇒ generated 128-bit hex, persisted to <data>/web-token. (info: these tests read the Info banner lines.)
        try
        {
            Assert.True(await run.WaitOut(l => l.Contains("admin code:"), 60_000), "server did not print the web-ui line:\n" + run.Dump());
            Assert.True(await run.WaitOut(l => l.Contains(TokenFileMarker), 60_000), "server did not name the token file:\n" + run.Dump());

            // Exactly one Warn (the console mirror prints raw lines ⇒ the unique marker pins it) and it names the file's full path.
            var warn = Assert.Single(run.All(), l => l.Contains(TokenFileMarker));
            var tokenPath = Path.Combine(data, "web-token");
            Assert.Contains(Path.GetFullPath(tokenPath), warn, StringComparison.Ordinal);

            // The file itself (written before the banner ⇒ already present once the Warn mirrored): 32-hex code, mode 0600.
            var token = (await File.ReadAllTextAsync(tokenPath)).Trim();
            Assert.Matches("^[0-9a-f]{32}$", token);
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(tokenPath));
                // #211: the data dir itself is created 0700 — it holds this credential and every backup.
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(data));
            }

            // That exact token authenticates GET /api/clients on the SAME run (fresh data dir ⇒ 2FA off, the bare code is the Bearer credential).
            var baseUrl = Regex.Match(run.OutSnapshot().First(l => l.Contains("admin code:")), @"http://127\.0\.0\.1:\d+").Value;
            Assert.NotEmpty(baseUrl);
            using var http = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(30) };
            using (var anon = await http.GetAsync("/api/clients"))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, anon.StatusCode); // the gate is live — it is the file's code that opens it below
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, "/api/clients");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using (var auth = await http.SendAsync(req))
            {
                Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
            }

            // No captured line — console (stdout AND stderr) nor stored rows — ever carries the full token; the Warn is the only one, leveled so in the store.
            Assert.DoesNotContain(run.All(), l => l.Contains(token, StringComparison.Ordinal));
            var dbPath = Path.Combine(data, "idnet.db");
            var entries = await ReadEntriesAsync(dbPath, mustContain: TokenFileMarker); // bounded poll: the async store writer lags the mirror
            Assert.DoesNotContain(entries, e => e.Message.Contains(token, StringComparison.Ordinal)); // GET /api/logs can never serve the code back
            Assert.Single(entries, e => e.Level == LogLevel.Warn && e.Message.Contains(TokenFileMarker));
        }
        finally
        {
            await run.DisposeAsync();
            TryDelete(data);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Server_Start_With_Env_Token_Authenticates_And_Writes_No_Token_File()
    {
        const string token = "env-supplied-long-enough-admin-code"; // IDNET_WEB_TOKEN is the operator channel of the slim-down; argv is not a source anymore.
        var data = TempDir();
        var run = await ServerRun.Start(["--data", data, "--tcp", "0", "--udp", "0", "--web-port", "0", "--log-level", "info"],
            new Dictionary<string, string> { ["IDNET_WEB_TOKEN"] = token });
        try
        {
            Assert.True(await run.WaitOut(l => l.Contains("Ctrl+C to stop"), 60_000), "server did not finish startup:\n" + run.Dump());

            Assert.DoesNotContain(run.All(), l => l.Contains(token, StringComparison.Ordinal)); // env supply authenticates silently (and leaks nothing either)
            Assert.False(File.Exists(Path.Combine(data, "web-token"))); // an operator-supplied code never touches disk…
            Assert.DoesNotContain(run.All(), l => l.Contains(TokenFileMarker)); // …and the token-file Warn fires only for a generated code.
        }
        finally
        {
            await run.DisposeAsync();
            TryDelete(data);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Server_Start_Reads_A_Preexisting_Token_File_And_Authenticates_With_It()
    {
        const string token = "stored-file-admin-code-0123456789"; // a previous run's persisted code, pre-placed as a fresh install would have.
        var data = TempDir();
        Directory.CreateDirectory(data);
        var tokenPath = Path.Combine(data, "web-token");
        await File.WriteAllTextAsync(tokenPath, token + "\n");
        var run = await ServerRun.Start(["--data", data, "--tcp", "0", "--udp", "0", "--web-port", "0", "--log-level", "info"]); // IDNET_WEB_TOKEN scrubbed ⇒ the file is the source. (info: the banner lines are under test.)
        try
        {
            Assert.True(await run.WaitOut(l => l.Contains("Ctrl+C to stop"), 60_000), "server did not finish startup:\n" + run.Dump());

            Assert.DoesNotContain(run.All(), l => l.Contains(TokenFileMarker)); // the file existed — nothing was generated, nothing to name
            Assert.DoesNotContain(run.All(), l => l.Contains(token, StringComparison.Ordinal)); // the stored code is never printed either
            Assert.Equal(token + "\n", await File.ReadAllTextAsync(tokenPath)); // read, not rotated

            var baseUrl = Regex.Match(run.OutSnapshot().First(l => l.Contains("admin code:")), @"http://127\.0\.0\.1:\d+").Value;
            using var http = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(30) };
            using var req = new HttpRequestMessage(HttpMethod.Get, "/api/clients");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var auth = await http.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, auth.StatusCode); // the file's code is the live credential
        }
        finally
        {
            await run.DisposeAsync();
            TryDelete(data);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Env_Token_Beats_A_Preexisting_Token_File()
    {
        const string stored = "file-supplied-admin-code-0123456789ab"; // present, but the env wins (spec #236 precedence: env > file > generated).
        const string envToken = "env-supplied-admin-code-0123456789ab"; // the effective credential.
        var data = TempDir();
        Directory.CreateDirectory(data);
        var tokenPath = Path.Combine(data, "web-token");
        await File.WriteAllTextAsync(tokenPath, stored + "\n");
        var run = await ServerRun.Start(["--data", data, "--tcp", "0", "--udp", "0", "--web-port", "0", "--log-level", "info"],
            new Dictionary<string, string> { ["IDNET_WEB_TOKEN"] = envToken });
        try
        {
            Assert.True(await run.WaitOut(l => l.Contains("Ctrl+C to stop"), 60_000), "server did not finish startup:\n" + run.Dump());

            var baseUrl = Regex.Match(run.OutSnapshot().First(l => l.Contains("admin code:")), @"http://127\.0\.0\.1:\d+").Value;
            using var http = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(30) };

            using (var fromFile = await SendAsync(http, "/api/clients", stored))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, fromFile.StatusCode); // the file's code lost the precedence
            }

            using (var fromEnv = await SendAsync(http, "/api/clients", envToken))
            {
                Assert.Equal(HttpStatusCode.OK, fromEnv.StatusCode); // the env token is the effective one
            }

            Assert.Equal(stored + "\n", await File.ReadAllTextAsync(tokenPath)); // the env never rewrites the file
        }
        finally
        {
            await run.DisposeAsync();
            TryDelete(data);
        }
    }

    // ---- harness -------------------------------------------------------------------------------

    private static async Task<HttpResponseMessage> SendAsync(HttpClient http, string path, string bearer)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return await http.SendAsync(req);
    }

    private static string TempDir() => Path.Combine(Path.GetTempPath(), $"idnet-admtoken-{Guid.NewGuid():N}");

    private static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
    }

    /// <summary>Reads the child server's SQLite log rows until one contains <paramref name="mustContain"/> (bounded): ServerLog writes through
    /// an async channel, so right after Kill the last accepted lines may lag their console mirror by milliseconds. A read-only store handle
    /// over the same file shares the WAL with the child (per-op pooled connections + busy timeout), so committed inserts show up live.</summary>
    private static async Task<List<LogEntry>> ReadEntriesAsync(string dbPath, string mustContain, int timeoutMs = 10_000)
    {
        SqliteLogStore? store = null;
        List<LogEntry> entries = [];
        try
        {
            // Spec #617: the old poll-until-match-or-deadline loop now rides the shared Wait helper — the
            // condition polls the child's log store (collecting what it has so far) and the budget is the old
            // timeout as a ratio of the 20 ms sampling beat.
            await Wait.UntilAsync(() =>
            {
                if (File.Exists(dbPath))
                {
                    try
                    {
                        store ??= new SqliteLogStore(dbPath); // opens once the child has created the file; a momentary lock just retries below.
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

    /// <summary>Runs the built idnet-server binary as a child process and captures its console output line by line (LogLevelConfigTests'
    /// StartInfo discipline: dev-shell IDNET_* values never leak into the assertions).</summary>
    private sealed class ServerRun : IAsyncDisposable
    {
        private readonly Process _proc;

        private readonly ConcurrentQueue<string> _out = [];
        private readonly ConcurrentQueue<string> _err = [];

        private ServerRun(Process proc) => _proc = proc;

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

            foreach (var name in new[] { "IDNET_LOG_LEVEL", "IDNET_WEB_TOKEN", "IDNET_WEB", "IDNET_WEB_PORT" })
            {
                psi.Environment.Remove(name); // e.g. a developer's own token or level must not decide these outcomes.
            }

            if (env is not null)
            {
                foreach (var (name, value) in env)
                {
                    psi.Environment[name] = value; // deliberate per-test env (spec #236: the env var is the operator's only supply channel)
                }
            }

            var proc = Process.Start(psi)!;
            var run = new ServerRun(proc);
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
