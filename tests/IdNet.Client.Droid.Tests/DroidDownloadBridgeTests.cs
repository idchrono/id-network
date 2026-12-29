using System.Collections.Concurrent;
using System.Diagnostics;
using IdNet.Client.Droid;

namespace IdNet.Tests;

/// <summary>Contract tests for the PURE half of the Android blob-download bridge (issue #99 task 05):
/// src/IdNet.Client.Droid/DownloadBridge.cs is linked into this project (Android-free by design — the ApkUpdate.cs
/// pattern) so the session store behind the intercepted <c>/__idnet/dl-open|dl-chunk|dl-commit|dl-abort</c> routes runs
/// on the host test runner. Every test drives the store exactly the way the routes do — open/append/commit/abort with
/// realistic chunk sequences — and asserts observable outcomes: reassembled bytes at the save seam, 400-classified
/// rejections, discarded sessions, sanitize results, stale collection and the loss log when no save handler is wired.
/// The HTTP half (query parsing off the V3 snapshot, base64 decode, JSON answers) lives in ApiDispatcher.Download —
/// Android-typed, pinned by the standalone Droid build.</summary>
public class DroidDownloadBridgeTests
{
    public DroidDownloadBridgeTests() => DownloadBridge.ResetAll(); // xunit gives every test a fresh instance; ResetAll clears the static store + injectable knobs

    private sealed record Saved(string Name, string Mime, byte[] Bytes);

    /// <summary>Wires the save seam to record every commit; the CountdownEvent is the observable "bytes handed to save" signal.</summary>
    private static (ConcurrentBag<Saved> Saved, CountdownEvent Done) WireHook(int expected = 1)
    {
        var saved = new ConcurrentBag<Saved>();
        var done = new CountdownEvent(expected);
        DownloadBridge.CommitHook = (name, mime, bytes) =>
        {
            saved.Add(new Saved(name, mime, bytes));
            done.Signal();
            return Task.CompletedTask;
        };
        return (saved, done);
    }

    private static List<string> CaptureLog()
    {
        var lines = new List<string>();
        DownloadBridge.Logger = m =>
        {
            lock (lines)
            {
                lines.Add(m);
            }
        };
        return lines;
    }

    private static async Task WaitUntilLoggedAsync(List<string> lines, string needle)
    {
        // Spec #617: the old poll-then-assert loop rides the shared Wait helper — the 5 s deadline becomes a
        // TimingBudget.Beat ratio of the 20 ms sampling beat. The wait IS the assertion: it throws when the line
        // never lands (the old trailing Assert.Contains only ever ran on that failure path, so it is gone).
        await Wait.UntilAsync(() => { lock (lines) { return lines.Any(l => l.Contains(needle, StringComparison.Ordinal)); } }, TimingBudget.Beat(250));
    }

    // ---- the happy path: chunked session reassembles byte-exact at the save seam ------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Open_Append_Commit_Reassembles_The_Bytes_Exactly()
    {
        var (saved, done) = WireHook();
        var a = new byte[49152]; // one full contract chunk (≤ 48 KiB raw)
        var b = new byte[777];
        Random.Shared.NextBytes(a);
        Random.Shared.NextBytes(b);

        Assert.Null(DownloadBridge.Open(1, "captured-domains.json", "application/json"));
        Assert.Null(DownloadBridge.Append(1, 0, a));
        Assert.Null(DownloadBridge.Append(1, 1, b));
        Assert.Null(DownloadBridge.Append(1, 2, Array.Empty<byte>())); // an empty tail chunk is a legal chunk
        Assert.True(DownloadBridge.Commit(1, 3));                       // seq = total chunk count

        Assert.True(done.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)), "the commit never reached the save seam");
        var got = Assert.Single(saved);
        Assert.Equal("captured-domains.json", got.Name);
        Assert.Equal("application/json", got.Mime);
        Assert.True(a.Concat(b).SequenceEqual(got.Bytes), "reassembled bytes differ from the chunks sent");

        // A committed session is consumed: late chunks and a second commit are rejected — the page cannot double-save.
        Assert.NotNull(DownloadBridge.Append(1, 3, b));
        Assert.False(DownloadBridge.Commit(1, 3));
    }

    // ---- contract guards: each 400 of the bridge text --------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Out_Of_Order_Chunks_Are_Rejected_And_Never_Double_Applied()
    {
        var (saved, done) = WireHook();
        var x = new byte[] { 1, 2, 3 };
        var y = new byte[] { 4, 5 };

        Assert.Null(DownloadBridge.Open(2, "x", null));
        Assert.NotNull(DownloadBridge.Append(2, 1, x));   // seq must start at 0: a gap is a 400
        Assert.Null(DownloadBridge.Append(2, 0, x));
        Assert.NotNull(DownloadBridge.Append(2, 0, x));   // a replayed chunk is a 400 too — no double-apply
        Assert.NotNull(DownloadBridge.Append(2, -1, x));  // negative seq never matches the received count
        Assert.Null(DownloadBridge.Append(2, 1, y));
        Assert.True(DownloadBridge.Commit(2, 2));

        Assert.True(done.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)));
        Assert.True(new byte[] { 1, 2, 3, 4, 5 }.SequenceEqual(Assert.Single(saved).Bytes));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Unknown_Id_And_Count_Mismatch_Are_Rejected_And_Never_Hand_Bytes_Out()
    {
        var (saved, done) = WireHook();
        Assert.NotNull(DownloadBridge.Append(999, 0, new byte[] { 1 })); // chunk on a never-opened id → 400
        Assert.False(DownloadBridge.Commit(999, 0));                     // commit on a never-opened id → 400

        Assert.Null(DownloadBridge.Open(3, null, null));
        Assert.Null(DownloadBridge.Append(3, 0, new byte[] { 7 }));
        Assert.False(DownloadBridge.Commit(3, 2));  // claims 2 chunks, 1 received → 400, and the session survives…
        Assert.True(DownloadBridge.Commit(3, 1));   // …so the honest retry lands

        Assert.True(done.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)));
        var got = Assert.Single(saved);
        Assert.True(new byte[] { 7 }.SequenceEqual(got.Bytes));
        Assert.Equal("idnet-download", got.Name);        // absent name → contract default
        Assert.Equal("application/octet-stream", got.Mime); // absent mime → contract default
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Abort_Discards_The_Session_And_Later_Commits_Deliver_Nothing()
    {
        var (saved, done) = WireHook();
        Assert.Null(DownloadBridge.Open(4, "gone.log", "text/plain"));
        Assert.Null(DownloadBridge.Append(4, 0, new byte[16]));
        DownloadBridge.Abort(4);
        DownloadBridge.Abort(4); // idempotent — the route answers 200 either way
        Assert.NotNull(DownloadBridge.Append(4, 1, new byte[16]));
        Assert.False(DownloadBridge.Commit(4, 1));
        Assert.Empty(saved);
        Assert.False(done.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(50))); // nothing ever reached the seam
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Over_Cap_Is_Rejected_And_The_Session_Discarded()
    {
        var (saved, done) = WireHook();
        DownloadBridge.MaxTotalBytes = 10; // synthetic cap — the production default stays 256 MiB
        try
        {
            Assert.Null(DownloadBridge.Open(5, null, null));
            Assert.Null(DownloadBridge.Append(5, 0, new byte[6]));
            Assert.Null(DownloadBridge.Append(5, 1, new byte[4]));    // exactly at the cap is accepted
            Assert.NotNull(DownloadBridge.Append(5, 2, new byte[1])); // one over → 400 …
            Assert.NotNull(DownloadBridge.Append(5, 2, new byte[] { 1 })); // …and the session is gone, not half-applied
            Assert.False(DownloadBridge.Commit(5, 2));

            Assert.Null(DownloadBridge.Open(6, null, null));          // the cap stays usable for later sessions
            Assert.Null(DownloadBridge.Append(6, 0, new byte[10]));
            Assert.True(DownloadBridge.Commit(6, 1));
            Assert.True(done.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)));
            Assert.Equal(10, Assert.Single(saved).Bytes.Length);
        }
        finally
        {
            DownloadBridge.MaxTotalBytes = DownloadBridge.DefaultMaxTotalBytes;
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Reopening_An_Id_Replaces_The_Live_Session()
    {
        var (saved, done) = WireHook();
        Assert.Null(DownloadBridge.Open(7, "old.json", "application/json"));
        Assert.Null(DownloadBridge.Append(7, 0, new byte[100]));
        Assert.Null(DownloadBridge.Open(7, "new.json", "application/json")); // a page retry after a lost dl-abort
        Assert.False(DownloadBridge.Commit(7, 1)); // the stale half-buffer is gone: the new session has received zero chunks
        Assert.Null(DownloadBridge.Append(7, 0, new byte[] { 42 }));
        Assert.True(DownloadBridge.Commit(7, 1));
        Assert.True(done.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)));
        Assert.Equal("new.json", Assert.Single(saved).Name);
    }

    // ---- name/mime sanitization at open (contract: strip separators + control chars, trim, cap 200, default) ---------

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("../etc/passwd", "..etcpasswd")]         // '/' stripped — a name is ONE path element, never a traversal
    [InlineData(@"downloads\file.gz", "downloadsfile.gz")] // '\' stripped too
    [InlineData("  padded name.txt  ", "padded name.txt")] // trimmed, inner spaces kept
    [InlineData("report\tfinal.log", "reportfinal.log")]  // a tab is a control char — stripped
    [InlineData("", DownloadBridge.DefaultFileName)]      // empty → default
    [InlineData("   ", DownloadBridge.DefaultFileName)]   // blank → default
    [InlineData("a/b/c/d", "abcd")]                       // every separator stripped, order kept
    public void Names_Are_Sanitized_To_A_Single_Path_Element(string name, string expected)
    {
        var (saved, done) = WireHook();
        Assert.Null(DownloadBridge.Open(1, name, null));
        Assert.Null(DownloadBridge.Append(1, 0, new byte[] { 1 }));
        Assert.True(DownloadBridge.Commit(1, 1));
        Assert.True(done.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)));
        Assert.Equal(expected, Assert.Single(saved).Name);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Control_Chars_Are_Stripped_And_Overlong_Names_Truncated_At_200()
    {
        var (saved, done) = WireHook(2);
        Assert.Null(DownloadBridge.Open(1, "do\0main\u001B\u0007.log\r\n", "application/json"));
        Assert.Null(DownloadBridge.Append(1, 0, new byte[] { 1 }));
        Assert.True(DownloadBridge.Commit(1, 1));
        Assert.Null(DownloadBridge.Open(2, new string('a', 250) + ".log", " text/plain "));
        Assert.Null(DownloadBridge.Append(2, 0, new byte[] { 2 }));
        Assert.True(DownloadBridge.Commit(2, 1));

        Assert.True(done.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)));
        var byName = saved.ToDictionary(s => s.Mime);
        Assert.Equal("domain.log", byName["application/json"].Name);                    // NUL/ESC/BEL/CR/LF all gone
        var overlong = byName[" text/plain "].Name;
        Assert.Equal(200, overlong.Length);                                             // hard cap at MaxNameLength
        Assert.True(overlong.All(c => c == 'a'));
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(null, "application/octet-stream")] // absent mime → contract default
    [InlineData("", "application/octet-stream")]   // empty mime → contract default
    [InlineData("application/x-ndjson", "application/x-ndjson")] // otherwise verbatim
    public void Mime_Falls_Back_To_OctetStream(string? mime, string expected)
    {
        var (saved, done) = WireHook();
        Assert.Null(DownloadBridge.Open(1, "report.txt", mime));
        Assert.Null(DownloadBridge.Append(1, 0, new byte[] { 1 }));
        Assert.True(DownloadBridge.Commit(1, 1));
        Assert.True(done.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)));
        Assert.Equal(expected, Assert.Single(saved).Mime);
    }

    // ---- lifecycle hygiene: stale collection, the unwired save seam, hook failure, concurrency -----------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Stale_Sessions_Are_Collected_On_Open()
    {
        var lines = CaptureLog();
        var (saved, done) = WireHook();
        DownloadBridge.StaleAfter = TimeSpan.FromSeconds(-1); // injectable window: every live session now counts as idle
        try
        {
            Assert.Null(DownloadBridge.Open(8, null, null));
            Assert.Null(DownloadBridge.Append(8, 0, new byte[64]));
            Assert.Null(DownloadBridge.Open(9, null, null)); // this open collects 8 — an abandoned page cannot pin buffers
            Assert.NotNull(DownloadBridge.Append(8, 1, new byte[1]));
            Assert.Null(DownloadBridge.Append(9, 0, new byte[1])); // the fresh session is never collected by its own open
            Assert.True(DownloadBridge.Commit(9, 1));
            Assert.True(done.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)));
            Assert.Single(saved);
            Assert.Contains(lines, l => l.Contains("dropped stale session 8", StringComparison.Ordinal));
        }
        finally
        {
            DownloadBridge.StaleAfter = TimeSpan.FromMinutes(5);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Commit_Without_A_Save_Handler_Logs_The_Loss_And_Keeps_The_Answer_Ok()
    {
        var lines = CaptureLog(); // CommitHook stays null — exactly the pre-task-06 state of a build
        Assert.Null(DownloadBridge.Open(1, "lost.bin", "application/octet-stream"));
        Assert.Null(DownloadBridge.Append(1, 0, new byte[40]));
        Assert.True(DownloadBridge.Commit(1, 1)); // the page was already answered 200 — Chromium cannot be failed after that
        lock (lines)
        {
            Assert.Contains(lines, l => l.Contains("! download: no save handler wired", StringComparison.Ordinal)
                                        && l.Contains("lost.bin", StringComparison.Ordinal)
                                        && l.Contains("40 B", StringComparison.Ordinal));
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Commit_Hands_The_Hook_Off_The_Interceptor_Thread_And_Logs_Hook_Failures()
    {
        var lines = CaptureLog();
        var gate = new ManualResetEventSlim(false); // stands in for the user thinking over the SAF dialog
        var reached = new ManualResetEventSlim(false);
        DownloadBridge.CommitHook = (name, mime, bytes) =>
        {
            reached.Set();
            gate.Wait();
            throw new InvalidOperationException("disk full");
        };

        Assert.Null(DownloadBridge.Open(1, "big.log", "text/plain"));
        Assert.Null(DownloadBridge.Append(1, 0, new byte[7]));

        var sw = Stopwatch.StartNew();
        Assert.True(DownloadBridge.Commit(1, 1)); // returning NOW is the contract: a dialog must never block the interceptor
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"commit blocked the interceptor thread for {sw.Elapsed}");

        Assert.True(reached.Wait(TimeSpan.FromSeconds(5)), "the hook never ran off the interceptor thread");
        gate.Set();
        await WaitUntilLoggedAsync(lines, "disk full"); // a throwing save is logged, not swallowed and never escapes to crash the process
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Concurrent_Sessions_Append_From_Many_Threads_And_All_Commit_Clean()
    {
        var (saved, done) = WireHook(8); // WebView network threads hit the store concurrently — the design says thread-safe
        var expected = new Dictionary<int, byte[]>();
        for (var i = 0; i < 8; i++)
        {
            var chunks = Enumerable.Range(0, 4).Select(k =>
            {
                var b = new byte[4096];
                Random.Shared.NextBytes(b);
                for (var j = 0; j < b.Length; j++)
                {
                    b[j] = (byte)(b[j] ^ (byte)(i * 4 + k)); // content is provably distinct per (session, chunk)
                }
                return b;
            }).ToList();
            expected[100 + i] = chunks.SelectMany(c => c).ToArray();
        }

        Parallel.ForEach(expected.Keys, id =>
        {
            Assert.Null(DownloadBridge.Open(id, null, null));
            var all = expected[id];
            for (var k = 0; k < 4; k++)
            {
                Assert.Null(DownloadBridge.Append(id, k, all[(k * 4096)..((k + 1) * 4096)]));
            }
            Assert.True(DownloadBridge.Commit(id, 4));
        });

        Assert.True(done.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)), "not every commit reached the save seam");
        Assert.Equal(8, saved.Count);
        foreach (var bytes in expected.Values)
        {
            Assert.Single(saved, s => s.Bytes.SequenceEqual(bytes));
        }
    }

    // ---- the bridge text pinned as code ---------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Contract_Constants_Match_The_Bridge_Text()
    {
        Assert.Equal(256L * 1024 * 1024, DownloadBridge.DefaultMaxTotalBytes); // total size cap: 256 MiB
        Assert.Equal(49152, DownloadBridge.MaxChunkBytes);                      // ≤ 48 KiB raw per chunk (≤ 64 KiB base64)
        Assert.Equal(200, DownloadBridge.MaxNameLength);                        // name cap
        Assert.Equal("idnet-download", DownloadBridge.DefaultFileName);         // name default
        Assert.Equal("application/octet-stream", DownloadBridge.DefaultMime);   // mime default
    }
}
