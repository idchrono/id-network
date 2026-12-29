using System.Diagnostics;
using System.Text.Json;
using IdNet.Client.Diagnostics;
using IdNet.Client.Web.Api;
using Xunit;

namespace IdNet.Tests;

/// <summary>The doctor runner skeleton (plan diagnostics-doctor-page task 01): layer ordering, intra-layer concurrency, gate-fail
/// skip propagation naming the blocker, hard timeouts vs the global cap, single-flight and progress reporting. Fakes drive every
/// completion through TaskCompletionSources so the suite stays deterministic; only the deadline tests actually wait on a timer
/// (~100/150 ms each).</summary>
public class DiagRunnerTests
{
    /// <summary>A check whose behaviour the test dictates: an optional start hook (record / hang) plus explicit release methods,
    /// with per-start signals and reusable per-invocation completion so one instance can serve several runs.</summary>
    private sealed class FakeCheck : IDiagCheck
    {
        private readonly Action<FakeCheck, CancellationToken>? _onStart; // null → pass immediately when run; non-null → wait for Complete()
        private readonly object _stateGate = new();
        private readonly List<TaskCompletionSource> _startSignals = [];
        private readonly List<TaskCompletionSource<DiagCheckResult>> _pending = [];
        private int _starts;

        public FakeCheck(string id, DiagLayer layer, bool gate = false, Action<FakeCheck, CancellationToken>? onStart = null, bool unskippable = false)
        {
            Id = id;
            Layer = layer;
            Gate = gate;
            Unskippable = unskippable;
            _onStart = onStart;
        }

        public string Id { get; }
        public DiagLayer Layer { get; }
        public string Title => $"title:{Id}";
        public bool Gate { get; }
        public bool Unskippable { get; }
        public int Starts => Volatile.Read(ref _starts);

        /// <summary>Completes once the n-th (0-based) RunAsync begins — pre-registerable before that run is even started.</summary>
        public Task StartSignal(int index)
        {
            lock (_stateGate)
            {
                while (_startSignals.Count <= index)
                {
                    _startSignals.Add(new(TaskCreationOptions.RunContinuationsAsynchronously));
                }

                return _startSignals[index].Task;
            }
        }

        /// <summary>Releases the most recent invocation still running with the given verdict.</summary>
        public void Complete(DiagStatus status, string detail = "")
        {
            lock (_stateGate)
            {
                foreach (var done in _pending)
                {
                    if (!done.Task.IsCompleted)
                    {
                        done.TrySetResult(new DiagCheckResult(Id, Layer, Title, status, detail, null, 0));
                        return;
                    }
                }
            }
        }

        public Task<DiagCheckResult> RunAsync(DiagContext ctx, CancellationToken ct)
        {
            TaskCompletionSource<DiagCheckResult> done;
            lock (_stateGate)
            {
                var n = _starts++;
                while (_startSignals.Count <= n)
                {
                    _startSignals.Add(new(TaskCreationOptions.RunContinuationsAsynchronously));
                }

                _startSignals[n].TrySetResult();
                done = new TaskCompletionSource<DiagCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pending.Add(done);
            }

            if (_onStart is not null)
            {
                _onStart(this, ct); // hangs until the test calls Complete()
            }
            else
            {
                done.TrySetResult(new DiagCheckResult(Id, Layer, Title, DiagStatus.Pass, "ok", null, 0));
            }

            return done.Task;
        }
    }

    /// <summary>A check that does its work synchronously INSIDE RunAsync before handing back an already-completed task — the
    /// shape of leak-guard/exit-nat (#448): it blocks on <c>release</c> (capped at 5 s, so a runner that blocks on it fails the
    /// test on elapsed time instead of hanging) and then returns its own verdict, never consulting the token.</summary>
    private sealed class BlockingCheck : IDiagCheck
    {
        private readonly ManualResetEventSlim _release;

        public BlockingCheck(string id, DiagLayer layer, ManualResetEventSlim release)
        {
            Id = id;
            Layer = layer;
            _release = release;
        }

        public string Id { get; }
        public DiagLayer Layer { get; }
        public string Title => $"title:{Id}";
        public bool Gate => false;

        public Task<DiagCheckResult> RunAsync(DiagContext ctx, CancellationToken ct)
        {
            _release.Wait(TimeSpan.FromSeconds(5));
            return Task.FromResult(new DiagCheckResult(Id, Layer, Title, DiagStatus.Pass, "answered on its own", null, 0));
        }
    }

    /// <summary>A check whose whole RunAsync body the test scripts — for the synchronous-throw and null-task facts (#448).</summary>
    private sealed class BodyCheck : IDiagCheck
    {
        private readonly Func<DiagContext, CancellationToken, Task<DiagCheckResult>?> _body;

        public BodyCheck(string id, DiagLayer layer, Func<DiagContext, CancellationToken, Task<DiagCheckResult>?> body)
        {
            Id = id;
            Layer = layer;
            _body = body;
        }

        public string Id { get; }
        public DiagLayer Layer { get; }
        public string Title => $"title:{Id}";
        public bool Gate => false;

        public Task<DiagCheckResult> RunAsync(DiagContext ctx, CancellationToken ct) => _body(ctx, ct)!;
    }

    private static async Task<DiagRunReport> AwaitRun(Task<DiagRunReport>? started)
    {
        Assert.NotNull(started); // a free runner must always accept the first start
        return await started!.WaitAsync(TimeSpan.FromSeconds(10)); // bounded so a broken runner fails the test instead of hanging it
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Layers_Run_In_Enum_Order_And_Report_Groups_By_Layer()
    {
        var timeline = new List<string>();
        var gate = new object();
        void Track(FakeCheck c, CancellationToken _) { lock (gate) { timeline.Add(c.Id); } c.Complete(DiagStatus.Pass, "ok"); }

        // registered in scrambled order — the runner must execute and report by layer enum order regardless
        var runner = new DiagRunner([
            new FakeCheck("h", DiagLayer.Health, onStart: Track),
            new FakeCheck("d", DiagLayer.Dns, onStart: Track),
            new FakeCheck("s", DiagLayer.Server, onStart: Track),
        ]);

        var report = await AwaitRun(runner.TryStart(DiagContext.Empty));

        Assert.Equal(new[] { "s", "d", "h" }, timeline);
        Assert.Equal(new[] { DiagLayer.Server, DiagLayer.Dns, DiagLayer.Health }, report.Layers.Select(l => l.Layer));
        Assert.Equal(new[] { "s", "d", "h" }, report.Layers.SelectMany(l => l.Checks).Select(c => c.Id));
        Assert.All(report.Layers.SelectMany(l => l.Checks), c => Assert.Equal(DiagStatus.Pass, c.Status));
        Assert.False(string.IsNullOrEmpty(report.RunId));
        Assert.True(report.DurationMs >= 0);
        Assert.InRange(report.StartedUtc, DateTime.UtcNow - TimeSpan.FromMinutes(1), DateTime.UtcNow + TimeSpan.FromMinutes(1));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Checks_Within_A_Layer_Run_Concurrently()
    {
        // both hang on their release call: a serial layer would never reach the second start while the first blocks
        var a = new FakeCheck("a", DiagLayer.Dns, onStart: (_, _) => { });
        var b = new FakeCheck("b", DiagLayer.Dns, onStart: (_, _) => { });
        var runner = new DiagRunner([a, b]);

        var started = runner.TryStart(DiagContext.Empty)!;
        var bothStarted = Task.WhenAll(a.StartSignal(0), b.StartSignal(0));
        Assert.Same(bothStarted, await Task.WhenAny(bothStarted, Task.Delay(TimeSpan.FromSeconds(5)))); // timed out here == executed serially

        a.Complete(DiagStatus.Warn, "w");
        b.Complete(DiagStatus.Fail, "f");
        var report = await AwaitRun(started);

        var checks = Assert.Single(report.Layers).Checks;
        Assert.Equal(DiagStatus.Warn, checks.Single(c => c.Id == "a").Status);
        Assert.Equal(DiagStatus.Fail, checks.Single(c => c.Id == "b").Status);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Failed_Gate_Skips_Higher_Layers_Naming_The_Blocker()
    {
        var srv = new FakeCheck("srv", DiagLayer.Server, gate: true, onStart: (c, _) => c.Complete(DiagStatus.Fail, "connection refused"));
        var ctl = new FakeCheck("ctl", DiagLayer.ControlPlane);
        var dns = new FakeCheck("dns", DiagLayer.Dns);
        var runner = new DiagRunner([srv, ctl, dns]);

        var report = await AwaitRun(runner.TryStart(DiagContext.Empty));

        Assert.Equal(DiagStatus.Fail, report.Layers.SelectMany(l => l.Checks).Single(c => c.Id == "srv").Status);
        foreach (var id in new[] { "ctl", "dns" })
        {
            var skipped = report.Layers.SelectMany(l => l.Checks).Single(c => c.Id == id);
            Assert.Equal(DiagStatus.Skip, skipped.Status);
            Assert.Contains("srv", skipped.Detail); // the reason names the blocking check id
        }

        Assert.Equal(0, ctl.Starts); // blocked checks never execute
        Assert.Equal(0, dns.Starts);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Non_Gate_Fail_Does_Not_Skip_Later_Checks()
    {
        var srv = new FakeCheck("srv", DiagLayer.Server, gate: false, onStart: (c, _) => c.Complete(DiagStatus.Fail, "flaky but not gating"));
        var ctl = new FakeCheck("ctl", DiagLayer.ControlPlane);
        var runner = new DiagRunner([srv, ctl]);

        var report = await AwaitRun(runner.TryStart(DiagContext.Empty));

        Assert.Equal(DiagStatus.Fail, report.Layers.SelectMany(l => l.Checks).Single(c => c.Id == "srv").Status);
        var later = report.Layers.SelectMany(l => l.Checks).Single(c => c.Id == "ctl");
        Assert.Equal(DiagStatus.Pass, later.Status);
        Assert.Equal(1, ctl.Starts);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Per_Check_Timeout_Reports_Fail_Timed_Out()
    {
        var hang = new FakeCheck("hang", DiagLayer.Server, onStart: (_, _) => { }); // never releases on its own
        var runner = new DiagRunner([hang], perCheckTimeout: TimeSpan.FromMilliseconds(100));

        var report = await AwaitRun(runner.TryStart(DiagContext.Empty)); // returns once the 100 ms deadline abandons the check

        var result = Assert.Single(report.Layers.SelectMany(l => l.Checks));
        Assert.Equal(DiagStatus.Fail, result.Status);
        Assert.Contains("timed out", result.Detail);
        hang.Complete(DiagStatus.Pass, "late"); // release the orphan so nothing dangles past the test
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Global_Cap_Skips_Stragglers_Below_Their_Own_Timeout()
    {
        var slow = new FakeCheck("slow", DiagLayer.Server, onStart: (_, _) => { });   // hangs; its own timeout (5 s) is way past the cap
        var next = new FakeCheck("next", DiagLayer.Dns, onStart: (_, _) => { });      // either pre-skipped or cancelled by the cap — both are Skip
        var runner = new DiagRunner([slow, next], globalCap: TimeSpan.FromMilliseconds(150));

        var report = await AwaitRun(runner.TryStart(DiagContext.Empty));

        foreach (var id in new[] { "slow", "next" })
        {
            var r = report.Layers.SelectMany(l => l.Checks).Single(c => c.Id == id);
            Assert.Equal(DiagStatus.Skip, r.Status);
            Assert.Contains("budget", r.Detail);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Synchronously_Blocking_Check_Is_Abandoned_At_Its_Per_Check_Timeout()
    {
        // #448: leak-guard/exit-nat work inside RunAsync before returning Task.FromResult — pre-fix the runner called them
        // synchronously, so TryStart itself blocked until the check returned and the row carried the check's own verdict.
        using var release = new ManualResetEventSlim();
        var blocking = new BlockingCheck("slow-sync", DiagLayer.Server, release);
        var sibling = new FakeCheck("sib", DiagLayer.Server); // same-layer async sibling — pre-fix it waited behind the blocker
        var runner = new DiagRunner([blocking, sibling], perCheckTimeout: TimeSpan.FromMilliseconds(100));

        var sw = Stopwatch.StartNew();
        DiagRunReport report;
        try
        {
            report = await AwaitRun(runner.TryStart(DiagContext.Empty));
        }
        finally
        {
            release.Set(); // release the abandoned probe so its pool thread never outlives the test
        }

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"the report took {sw.Elapsed.TotalMilliseconds:F0} ms — a blocking check held the runner");
        var slow = report.Layers.SelectMany(l => l.Checks).Single(c => c.Id == "slow-sync");
        Assert.Equal(DiagStatus.Fail, slow.Status);
        Assert.Contains("timed out after 0.1 s", slow.Detail);
        Assert.Equal(DiagStatus.Pass, report.Layers.SelectMany(l => l.Checks).Single(c => c.Id == "sib").Status);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Global_Cap_Bounds_Synchronously_Blocking_Checks()
    {
        // #448: pre-fix the first blocker ran synchronously inside TryStart — the 150 ms cap could not interrupt it, the run
        // took its full 5 s wait and the row carried the check's own verdict instead of the budget skip.
        using var release = new ManualResetEventSlim();
        var first = new BlockingCheck("slow-sync-1", DiagLayer.Server, release);
        var second = new BlockingCheck("slow-sync-2", DiagLayer.ControlPlane, release);
        var runner = new DiagRunner([first, second], globalCap: TimeSpan.FromMilliseconds(150));

        var sw = Stopwatch.StartNew();
        DiagRunReport report;
        try
        {
            report = await AwaitRun(runner.TryStart(DiagContext.Empty));
        }
        finally
        {
            release.Set(); // release any abandoned probe so its pool thread never outlives the test
        }

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"the report took {sw.Elapsed.TotalMilliseconds:F0} ms — a blocking check held the runner");
        var rows = report.Layers.SelectMany(l => l.Checks).ToList();
        var abandoned = rows.Single(r => r.Id == "slow-sync-1");
        Assert.Equal(DiagStatus.Skip, abandoned.Status);
        Assert.Contains("the global time budget", abandoned.Detail);
        Assert.Contains("ran out while it was still running", abandoned.Detail);
        // The later check never reaches a verdict either way: pre-skipped by the budget guard, or — when the cap's timer fires a
        // fraction of a ms before the runner's stopwatch reaches the cap — entered and abandoned by the same cap (measured on
        // this platform: CancelAfter(150 ms) fires as early as 149.2 ms). Both wordings are the budget Skip; the sibling
        // Global_Cap_Skips_Stragglers_Below_Their_Own_Timeout pins the same tolerance.
        var neverRan = rows.Single(r => r.Id == "slow-sync-2");
        Assert.Equal(DiagStatus.Skip, neverRan.Status);
        Assert.Contains("the global time budget", neverRan.Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Synchronous_Throw_And_Null_Task_Keep_The_Established_Fail_Text()
    {
        // #448: moving the call into Task.Run must not change how a broken check reports — a synchronous throw and the
        // null-task guard still land as Fail "threw <Type>: <message>" through the faulted task.
        var thrower = new BodyCheck("throws", DiagLayer.Server, (_, _) => throw new NotSupportedException("sync boom"));
        var nuller = new BodyCheck("nulls", DiagLayer.Dns, (_, _) => null);
        var runner = new DiagRunner([thrower, nuller]);

        var report = await AwaitRun(runner.TryStart(DiagContext.Empty));

        var threw = report.Layers.SelectMany(l => l.Checks).Single(c => c.Id == "throws");
        Assert.Equal(DiagStatus.Fail, threw.Status);
        Assert.Equal("threw NotSupportedException: sync boom", threw.Detail);
        var nullTask = report.Layers.SelectMany(l => l.Checks).Single(c => c.Id == "nulls");
        Assert.Equal(DiagStatus.Fail, nullTask.Status);
        Assert.Equal("threw InvalidOperationException: check 'nulls' returned no task", nullTask.Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Single_Flight_Rejects_A_Concurrent_Run_And_Reopens_Afterwards()
    {
        var hang = new FakeCheck("hang", DiagLayer.Server, gate: true, onStart: (_, _) => { });
        var runner = new DiagRunner([hang]);

        var first = runner.TryStart(DiagContext.Empty);
        Assert.NotNull(first);
        Assert.True(runner.IsRunning);
        Assert.Null(runner.TryStart(DiagContext.Empty)); // busy → the API maps this rejection to HTTP 409

        hang.Complete(DiagStatus.Pass, "ok"); // releases the invocation TryStart has already begun
        await AwaitRun(first);
        Assert.False(runner.IsRunning);

        var second = runner.TryStart(DiagContext.Empty); // slot reopened after completion
        Assert.NotNull(second);
        await hang.StartSignal(1);
        hang.Complete(DiagStatus.Warn, "r2");
        await AwaitRun(second);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Progress_Callback_Fires_Once_Per_Check_Including_Blocked_Skips()
    {
        var progress = new List<DiagProgress>();
        var gate = new object();
        var srv = new FakeCheck("srv", DiagLayer.Server, gate: true, onStart: (c, _) => c.Complete(DiagStatus.Fail, "down"));
        var sib = new FakeCheck("sib", DiagLayer.Server);                    // same-layer sibling of a failing gate still runs
        var health = new FakeCheck("health", DiagLayer.Health);               // higher layer → blocked by the gate
        var runner = new DiagRunner([srv, sib, health]);

        var report = await AwaitRun(runner.TryStart(DiagContext.Empty, (p) => { lock (gate) { progress.Add(p); } }));

        Assert.Equal(3, progress.Count); // exactly one terminal event per check of the run…
        Assert.All(progress, (p) => Assert.Equal(report.RunId, p.RunId)); // …and every one carries the completed report's run id (#459)
        Assert.Contains(progress, (p) => p.CheckId == "srv" && p.Status == DiagStatus.Fail);
        Assert.Contains(progress, (p) => p.CheckId == "sib" && p.Status == DiagStatus.Pass);
        Assert.Contains(progress, (p) => p.CheckId == "health" && p.Status == DiagStatus.Skip); // blocked layers grey out live, not only in the final report
        Assert.Single(progress, (p) => p.CheckId == "sib"); // …no duplicates for executed checks
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Last_Report_Is_Cached_And_Untouched_During_A_Run()
    {
        var hang = new FakeCheck("run", DiagLayer.Server, onStart: (_, _) => { }); // releases only when the test says so
        var runner = new DiagRunner([hang]);
        Assert.Null(runner.LastReport);

        var firstStarted = runner.TryStart(DiagContext.Empty)!;
        await hang.StartSignal(0);
        Assert.Null(runner.LastReport); // nothing cached while the very first run is still going
        hang.Complete(DiagStatus.Pass, "r1");
        var first = await AwaitRun(firstStarted);
        Assert.Same(first, runner.LastReport);

        var secondStarted = runner.TryStart(DiagContext.Empty)!;
        await hang.StartSignal(1);
        Assert.Same(first, runner.LastReport); // previous result stays readable while the new run is in flight
        hang.Complete(DiagStatus.Warn, "r2");

        var second = await AwaitRun(secondStarted);
        Assert.NotSame(first, second);
        Assert.Same(second, runner.LastReport);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Report_Serializes_As_CamelCase_With_Lowercase_Enums_And_Omitted_Nulls()
    {
        var runner = new DiagRunner([new FakeCheck("srv", DiagLayer.Server), new FakeCheck("dns", DiagLayer.Dns)]);
        var report = await AwaitRun(runner.TryStart(DiagContext.Empty));

        var json = JsonSerializer.Serialize(report, ApiJson.Options); // the wire serializer of the client API (Web/Api/ApiJson)

        Assert.Contains("\"runId\"", json);
        Assert.Contains("\"startedUtc\"", json);
        Assert.Contains("\"durationMs\"", json);
        Assert.Contains("\"layer\":\"server\"", json);
        Assert.Contains("\"status\":\"pass\"", json);
        Assert.DoesNotContain("hint", json); // DefaultIgnoreCondition: null hint omitted, like every other nullable field here
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Duplicate_Check_Ids_Are_Rejected_At_Construction()
    {
        Assert.Throws<ArgumentException>(() => new DiagRunner([new FakeCheck("x", DiagLayer.Server), new FakeCheck("x", DiagLayer.Dns)]));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Unskippable_Checks_Run_BehindAFailedGate_While_Siblings_Skip_Naming_It()
    {
        // #177: the gate skip may never hide an Unskippable check — tun-routing's evidence IS the reason server-tcp died.
        void FailOnStart(FakeCheck c, CancellationToken _) => c.Complete(DiagStatus.Fail, "down");
        void PassBehindGate(FakeCheck c, CancellationToken _) => c.Complete(DiagStatus.Pass, "ran behind the gate");
        var gateCheck = new FakeCheck("srv", DiagLayer.Server, gate: true, FailOnStart);
        var shielded = new FakeCheck("tun", DiagLayer.TunRouting, onStart: PassBehindGate, unskippable: true);
        var normal = new FakeCheck("health", DiagLayer.Health);
        var runner = new DiagRunner([gateCheck, shielded, normal]);

        var report = await AwaitRun(runner.TryStart(DiagContext.Empty));

        var tun = report.Layers.Single(l => l.Layer == DiagLayer.TunRouting).Checks.Single();
        Assert.Equal(DiagStatus.Pass, tun.Status); // executed, not skipped — its verdict names the very failure upstream
        Assert.Equal("ran behind the gate", tun.Detail);
        var health = report.Layers.Single(l => l.Layer == DiagLayer.Health).Checks.Single();
        Assert.Equal(DiagStatus.Skip, health.Status);
        Assert.Contains("blocked by failed gate 'srv'", health.Detail);
        Assert.Equal(0, normal.Starts);
        Assert.Equal(1, shielded.Starts);
    }
}
