using System.Collections.Concurrent;
using System.Diagnostics;
using IdNet.Core.Logging;
using IdNet.Storage;
using Xunit;

namespace IdNet.Tests;

/// <summary>Admin-code log hygiene (plan admin-public-exposure-hardening task 01): every line that mentions the web-admin code carries only
/// the masked shape, and an operator-supplied short code earns exactly one leveled Warn at startup. The masking edges pin
/// <see cref="AdminToken.MaskToken"/> directly; the live half runs the REAL idnet-server binary as a child process (same harness style as
/// LogLevelConfigTests / DownloadEndpointTests) with `--web 0` on ephemeral ports + a temp data dir, then asserts over BOTH captured console
/// output AND the flushed `<data>/idnet.db` rows (plan sqlite-storage-and-server-dashboard task 05): no line — stdout or stored row — ever
/// contains the full token, the masked form is present, the weak-token warn appears exactly once at level Warn for `--web-token short1`,
/// and NOT AT ALL when the token is generated.</summary>
public class AdminTokenLogTests
{
    private const string WeakMarker = "operator-supplied admin code is only"; // ASCII head of the Program.cs weak-token Warn line.

    [Theory]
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

    [Fact]
    public async Task Server_Start_With_Short_Operator_Token_Warns_Once_And_Never_Logs_The_Full_Code()
    {
        const string token = "short1"; // operator-supplied, < 16 chars: warns once; masked display is "shor…".
        var data = TempDir();
        var run = await ServerRun.Start(["--data", data, "--psk-hex", "0123456789abcdef", "--tcp", "0", "--udp", "0", "--web", "0", "--web-token", token]);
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

    [Fact]
    public async Task Server_Start_With_Generated_Token_Emits_No_Weak_Code_Warn()
    {
        var data = TempDir();
        var run = await ServerRun.Start(["--data", data, "--psk-hex", "0123456789abcdef", "--tcp", "0", "--udp", "0", "--web", "0"]); // no --web-token, IDNET_WEB_TOKEN scrubbed from the child env ⇒ generated 128-bit hex.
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

    // ---- harness -------------------------------------------------------------------------------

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
        var deadline = Environment.TickCount64 + timeoutMs;
        SqliteLogStore? store = null;
        List<LogEntry> entries = [];
        while (true)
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
                    return entries;
                }
            }

            if (Environment.TickCount64 >= deadline)
            {
                return entries; // let the caller's assertions report what was missing.
            }

            await Task.Delay(100);
        }
    }

    /// <summary>Runs the built idnet-server binary as a child process and captures its console output line by line (LogLevelConfigTests'
    /// StartInfo discipline: dev-shell IDNET_* values never leak into the assertions).</summary>
    private sealed class ServerRun : IAsyncDisposable
    {
        private readonly Process _proc;

        private readonly ConcurrentQueue<string> _out = [];
        private readonly ConcurrentQueue<string> _err = [];

        private ServerRun(Process proc) => _proc = proc;

        public static Task<ServerRun> Start(string[] args)
        {
            var dll = Path.Combine(AppContext.BaseDirectory, "idnet-server.dll");
            Assert.True(File.Exists(dll), $"idnet-server.dll not found next to the tests ({dll})");

            var psi = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            psi.ArgumentList.Add(dll);
            foreach (var a in args)
            {
                psi.ArgumentList.Add(a);
            }

            foreach (var name in new[] { "IDNET_LOG_LEVEL", "IDNET_WEB_TOKEN", "IDNET_PSK_HEX", "IDNET_PSK_FILE" })
            {
                psi.Environment.Remove(name); // e.g. a developer's own token or level must not decide these outcomes.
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
