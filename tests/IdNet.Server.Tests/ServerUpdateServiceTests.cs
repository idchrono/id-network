using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using IdNet.Core.Logging;
using IdNet.Core.Updates;
using IdNet.Server.Updates;
using Xunit;

namespace IdNet.Tests;

/// <summary>The server's self-update (spec #461, <see cref="ServerUpdateService"/>) against a fake official feed: manifests
/// are signed with the suite's stand-in release key (<see cref="UpdateFeeds.ReleasePublicKeyHexOverride"/>, set once by the
/// module initializer), the artifact is served by a loopback stand-in for GitHub's release CDN at the absolute
/// <c>releases/download/&lt;tag&gt;/&lt;file&gt;</c> URL the manifest carries, and every host condition (euid, systemd's
/// <c>INVOCATION_ID</c>, the binary's directory) rides an injectable seam — nothing here replaces a real binary or
/// shuts a real process down.</summary>
public class ServerUpdateServiceTests : IDisposable
{
    private const string Current = "2026.01.01.000000"; // pinned running stamp: the newer/equal/older matrix is deterministic
    private const string Newer = "2099.12.31.235959";
    private const string Older = "2025.12.31.235959";
    private const string Platform = "server-linux-x64";
    private const string ArtifactFile = "idnet-server-linux-x64";

    private readonly string _dir = Directory.CreateTempSubdirectory("idnet-server-update-").FullName;

    private string DataDir => Path.Combine(_dir, "data");

    private string BinDir => Path.Combine(_dir, "bin");

    private string Exe => Path.Combine(BinDir, "idnet-server");

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* temp cleanup */ }
    }

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>A feed manifest in the CI tool's shape: one release whose server artifact carries its absolute URL.</summary>
    private static DownloadsManifest Manifest(string version, string url, string sha, long size, string platform = Platform) => new()
    {
        Latest = version,
        Versions =
        [
            new DownloadVersionEntry
            {
                Version = version,
                Artifacts =
                [
                    new DownloadArtifact { Platform = platform, File = ArtifactFile, Sha256 = sha, Size = size, Url = url },
                    new DownloadArtifact { Platform = "linux-x64", File = "idnet-client-linux-x64", Sha256 = new string('a', 64), Size = 1, Url = "https://example.invalid/client" },
                ],
            },
        ],
    };

    private static string Signed(DownloadsManifest m) => UpdateSigning.Sign(m, TestManifests.Seed).ToJson();

    /// <summary>A service whose host conditions all hold (root, systemd, writable bin dir) unless a test overrides one, with the
    /// manifest answered by <paramref name="manifest"/> and the shutdown recorded.</summary>
    private ServerUpdateService Service(Func<string?> manifest, List<string>? log = null, Action? shutdown = null)
    {
        Directory.CreateDirectory(BinDir);
        if (!File.Exists(Exe))
        {
            File.WriteAllText(Exe, "old-server");
        }

        var sink = log ?? [];
        return new ServerUpdateService(DataDir, Current, log: (level, message) => { lock (sink) { sink.Add($"{level}: {message}"); } })
        {
            RequestShutdown = shutdown,
            ShutdownDelay = TimeSpan.Zero,
            PlatformKeyProvider = () => Platform,
            ManifestFetcher = (_, _, _) => Task.FromResult(manifest()),
            IsRootProbe = () => true,
            UserNameProvider = () => "root",
            InvocationIdProvider = () => "0123456789abcdef",
            ExecutablePathProvider = () => Exe,
            DirectoryWritableProbe = _ => true,
        };
    }

    // ---- the check against a fake official feed ------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Platform_Key_Follows_The_Architecture()
    {
        Assert.Equal("server-linux-x64", ServerUpdateService.PlatformKeyFor(Architecture.X64));
        Assert.Equal("server-linux-arm64", ServerUpdateService.PlatformKeyFor(Architecture.Arm64));
        Assert.Null(ServerUpdateService.PlatformKeyFor(Architecture.X86));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Newer_Server_Entry_Lands_Update_Available_With_That_Version()
    {
        var fetched = new List<string>();
        var log = new List<string>();
        using var svc = Service(() => Signed(Manifest(Newer, "https://example.invalid/a", new string('b', 64), 10)), log);
        svc.ManifestFetcher = (url, _, _) => { fetched.Add(url); return Task.FromResult<string?>(Signed(Manifest(Newer, "https://example.invalid/a", new string('b', 64), 10))); };
        var changed = 0;
        svc.Changed += () => changed++;

        var snap = await svc.CheckAsync();

        Assert.Equal([UpdateFeeds.OfficialRoot + "manifest.json"], fetched); // the official feed — nothing else
        Assert.Equal(ServerUpdateService.StateUpdateAvailable, snap.State);
        Assert.Equal(Newer, snap.Version);
        Assert.Equal(Newer, snap.LatestVersion);
        Assert.Equal(Current, snap.CurrentVersion);
        Assert.Equal(ServerUpdateService.OutcomeOk, snap.LastCheck?.Outcome);
        Assert.Equal(Newer, snap.LastCheck?.Detail);
        Assert.Null(snap.Error);
        Assert.Equal(1, changed);
        Assert.Contains(log, l => l.StartsWith("Info:", StringComparison.Ordinal) && l.Contains($"server update available: v{Newer}", StringComparison.Ordinal));
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(Current)]
    [InlineData(Older)]
    public async Task An_Equal_Or_Older_Stamp_Is_Up_To_Date_With_Not_Newer(string version)
    {
        using var svc = Service(() => Signed(Manifest(version, "https://example.invalid/a", new string('b', 64), 10)));

        var snap = await svc.CheckAsync();

        Assert.Equal(ServerUpdateService.StateUpToDate, snap.State);
        Assert.Null(snap.Version);
        Assert.Equal(ServerUpdateService.OutcomeNotNewer, snap.LastCheck?.Outcome);
        Assert.Equal(version, snap.LastCheck?.Detail); // the newest applicable stamp
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task No_Server_Entry_Is_No_Artifact()
    {
        using var svc = Service(() => Signed(Manifest(Newer, "https://example.invalid/a", new string('b', 64), 10, platform: "server-linux-arm64")));

        var snap = await svc.CheckAsync();

        Assert.Equal(ServerUpdateService.StateUpToDate, snap.State);
        Assert.Equal(ServerUpdateService.OutcomeNoArtifact, snap.LastCheck?.Outcome);
        Assert.Contains(Platform, snap.LastCheck?.Detail, StringComparison.Ordinal);

        svc.PlatformKeyProvider = () => null; // an architecture with no published server build at all
        var none = await svc.CheckAsync();
        Assert.Equal(ServerUpdateService.OutcomeNoArtifact, none.LastCheck?.Outcome);
        Assert.Contains("no server build is published", none.LastCheck?.Detail, StringComparison.Ordinal);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("foreign", "does not verify")]
    [InlineData("unsigned", "carries no update signature")]
    public async Task A_Manifest_Not_Signed_By_The_Release_Key_Is_An_Error_With_Outcome_Rejected(string kind, string needle)
    {
        var manifest = Manifest(Newer, "https://example.invalid/a", new string('b', 64), 10);
        var json = kind == "foreign" ? UpdateSigning.Sign(manifest, Convert.FromHexString(new string('f', 64))).ToJson() : manifest.ToJson();
        using var svc = Service(() => json);

        var snap = await svc.CheckAsync();

        Assert.Equal(ServerUpdateService.StateError, snap.State); // fail closed — never an offer
        Assert.Null(snap.Version);
        Assert.Contains(needle, snap.Error, StringComparison.Ordinal);
        Assert.Equal(ServerUpdateService.OutcomeRejected, snap.LastCheck?.Outcome);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task An_Unreachable_Feed_Is_Up_To_Date_With_Unreachable_And_The_Root_Cause()
    {
        using var svc = Service(() => null);
        svc.ManifestFetcher = (_, _, _) => throw new HttpRequestException(
            "The SSL connection could not be established, see inner exception.", new Exception("The remote certificate was rejected"));

        var snap = await svc.CheckAsync();

        Assert.Equal(ServerUpdateService.StateUpToDate, snap.State); // silence: never Error for a feed that is down
        Assert.Null(snap.Error);
        Assert.Equal(ServerUpdateService.OutcomeUnreachable, snap.LastCheck?.Outcome);
        Assert.Equal("The remote certificate was rejected", snap.LastCheck?.Detail); // #203: the innermost message, not the wrapper

        svc.ManifestFetcher = (_, _, onFailure) => { onFailure("HTTP 503 from the feed"); return Task.FromResult<string?>(null); };
        var nulled = await svc.CheckAsync();
        Assert.Equal(ServerUpdateService.OutcomeUnreachable, nulled.LastCheck?.Outcome);
        Assert.Equal("HTTP 503 from the feed", nulled.LastCheck?.Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Overlapping_Checks_Never_Stack()
    {
        var release = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var svc = Service(() => null);
        svc.ManifestFetcher = (_, _, _) => { Interlocked.Increment(ref calls); return release.Task; };

        var first = svc.CheckAsync();
        var second = svc.CheckAsync(); // joins the running check
        Assert.Same(first, second);
        release.SetResult(Signed(Manifest(Newer, "https://example.invalid/a", new string('b', 64), 10)));
        await Task.WhenAll(first, second);
        Assert.Equal(1, calls);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Start_Runs_One_Check_At_Once_Then_On_Its_Interval() // meaningfulness: asserts via ControlClient.WaitUntilAsync (throws if the start + periodic re-checks do not run)
    {
        var calls = 0;
        using var svc = Service(() => null);
        svc.ManifestFetcher = (_, _, _) => { Interlocked.Increment(ref calls); return Task.FromResult<string?>(null); };
        using var cts = new CancellationTokenSource();

        svc.Start(cts.Token, TimeSpan.FromMilliseconds(100));
        await ControlClient.WaitUntilAsync(() => Volatile.Read(ref calls) >= 3, CancellationToken.None, 10_000); // start + periodic re-checks
        cts.Cancel();
    }

    // ---- CanInstall --------------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void CanInstall_Holds_Only_With_Root_Systemd_And_A_Writable_Binary_Dir_Naming_The_First_Failure()
    {
        using var svc = Service(() => null);
        Assert.Equal((true, (string?)null), svc.ProbeInstallability());

        svc.IsRootProbe = () => false;
        svc.UserNameProvider = () => "idnet";
        Assert.Equal((false, "the service runs as `idnet` — re-run `install-service --force` with your install flags (it now runs as root by default) to enable updates from this page"),
            svc.ProbeInstallability());

        svc.InvocationIdProvider = () => null; // root still fails first — the FIRST failing condition is named
        Assert.Contains("runs as `idnet`", svc.ProbeInstallability().Reason, StringComparison.Ordinal);

        svc.IsRootProbe = () => true;
        Assert.Contains("INVOCATION_ID", svc.ProbeInstallability().Reason, StringComparison.Ordinal);

        svc.InvocationIdProvider = () => "abc";
        svc.DirectoryWritableProbe = _ => false;
        var reason = svc.ProbeInstallability().Reason!;
        Assert.Contains("not writable", reason, StringComparison.Ordinal);
        Assert.Contains(BinDir, reason, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Snapshot_Carries_CanInstall_And_The_Reason()
    {
        using var svc = Service(() => null);
        svc.IsRootProbe = () => false;
        svc.UserNameProvider = () => "idnet";

        var snap = svc.Snapshot();

        Assert.False(snap.CanInstall);
        Assert.Contains("runs as `idnet`", snap.InstallUnavailable, StringComparison.Ordinal);
        Assert.Null(snap.LastCheck); // no check ran yet
    }

    // ---- apply ------------------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Run_Without_An_Offer_Is_409_And_Downloads_Nothing()
    {
        using var svc = Service(() => null);

        var result = await svc.ApplyAsync();

        Assert.Equal(409, result.Status);
        Assert.Equal("no server update available", result.Error);
        Assert.Equal("old-server", File.ReadAllText(Exe));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Run_Without_Install_Capability_Is_409_With_The_Reason_And_Downloads_Nothing()
    {
        var payload = new byte[2048];
        using var cdn = new ReleaseCdn(new() { [$"/releases/download/{Newer}/{ArtifactFile}"] = payload });
        using var svc = Service(() => Signed(Manifest(Newer, cdn.Url(Newer), Sha(payload), payload.Length)));
        await svc.CheckAsync();
        svc.InvocationIdProvider = () => null; // a manual run, not the installed service

        var result = await svc.ApplyAsync();

        Assert.Equal(409, result.Status);
        Assert.Contains("INVOCATION_ID", result.Error, StringComparison.Ordinal);
        Assert.Empty(cdn.Served);                                // nothing downloaded…
        Assert.Equal("old-server", File.ReadAllText(Exe)); // …nothing replaced
        Assert.False(result.Snapshot.CanInstall);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Run_Downloads_Verifies_Replaces_Then_Shuts_Down_And_A_Second_Run_Is_409()
    {
        var payload = new byte[300_000]; // larger than one read buffer — the streamed hash crosses chunks
        new Random(42).NextBytes(payload);
        using var cdn = new ReleaseCdn(new() { [$"/releases/download/{Newer}/{ArtifactFile}"] = payload });
        var order = new ConcurrentQueue<string>();
        var log = new List<string>();
        var shutdown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var svc = Service(() => Signed(Manifest(Newer, cdn.Url(Newer), Sha(payload), payload.Length)), log, () =>
        {
            order.Enqueue(File.ReadAllBytes(Exe).SequenceEqual(payload) ? "shutdown-after-replace" : "shutdown-before-replace");
            shutdown.TrySetResult();
        });
        await svc.CheckAsync();

        var result = await svc.ApplyAsync();

        Assert.Equal(202, result.Status);
        Assert.Null(result.Error);
        Assert.Equal(ServerUpdateService.StateUpdating, result.Snapshot.State);
        Assert.Equal([$"/releases/download/{Newer}/{ArtifactFile}"], cdn.Served.ToArray()); // the offer's releases/download/<tag>/<file> URL
        Assert.Equal(payload, File.ReadAllBytes(Exe));                     // the binary was replaced…
        Assert.False(File.Exists(Exe + ".new"));                           // …through <path>.new, renamed away
        if (!OperatingSystem.IsWindows())
        {
            Assert.True(File.GetUnixFileMode(Exe).HasFlag(UnixFileMode.UserExecute)); // 0755
        }

        await shutdown.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["shutdown-after-replace"], order.ToArray());          // replace first, then the orderly shutdown
        Assert.Empty(Directory.GetFiles(DataDir, ServerUpdateService.ArtifactPrefix + "*")); // the temp file is gone after the replace
        Assert.Contains(log, l => l.StartsWith("Info:", StringComparison.Ordinal) && l.Contains($"installed v{Newer}", StringComparison.Ordinal));

        var again = await svc.ApplyAsync(); // the process is on its way out — the gate stays held
        Assert.Equal(409, again.Status);
        Assert.Equal("an update is already being applied", again.Error);
        Assert.Equal(ServerUpdateService.StateUpdating, svc.Snapshot().State);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Run_In_Flight_Refuses_A_Second_Press_With_409()
    {
        var payload = new byte[4096];
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cdn = new ReleaseCdn(new() { [$"/releases/download/{Newer}/{ArtifactFile}"] = payload }, hold.Task);
        using var svc = Service(() => Signed(Manifest(Newer, cdn.Url(Newer), Sha(payload), payload.Length)));
        await svc.CheckAsync();

        var first = svc.ApplyAsync();
        await cdn.Holding.WaitAsync(TimeSpan.FromSeconds(10)); // the first run is inside its download

        var second = await svc.ApplyAsync();
        Assert.Equal(409, second.Status);
        Assert.Equal("an update is already being applied", second.Error);

        hold.SetResult();
        Assert.Equal(202, (await first).Status);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Sha_Mismatch_Leaves_The_Binary_Untouched_Deletes_The_Temp_File_And_Lands_Error()
    {
        var payload = new byte[4096];
        new Random(7).NextBytes(payload);
        using var cdn = new ReleaseCdn(new() { [$"/releases/download/{Newer}/{ArtifactFile}"] = payload });
        var shut = false;
        using var svc = Service(() => Signed(Manifest(Newer, cdn.Url(Newer), new string('0', 64), payload.Length)), shutdown: () => shut = true);
        await svc.CheckAsync();

        var result = await svc.ApplyAsync();

        Assert.Equal(502, result.Status);
        Assert.Contains("sha256 mismatch", result.Error, StringComparison.Ordinal);
        Assert.Contains("the installed server was not changed", result.Error, StringComparison.Ordinal);
        Assert.Equal(ServerUpdateService.StateError, result.Snapshot.State);
        Assert.Equal("old-server", File.ReadAllText(Exe));                                 // untouched
        Assert.False(File.Exists(Exe + ".new"));
        Assert.Empty(Directory.GetFiles(DataDir, ServerUpdateService.ArtifactPrefix + "*"));      // temp file deleted
        Assert.False(shut);                                                                          // and no shutdown

        var retry = await svc.ApplyAsync(); // the offer survives — the gate was released
        Assert.Equal(502, retry.Status);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Download_Error_Names_The_Http_Status_And_Changes_Nothing()
    {
        using var cdn = new ReleaseCdn([]); // the asset is gone: 404
        using var svc = Service(() => Signed(Manifest(Newer, cdn.Url(Newer), new string('0', 64), 10)));
        await svc.CheckAsync();

        var result = await svc.ApplyAsync();

        Assert.Equal(502, result.Status);
        Assert.Contains("HTTP 404", result.Error, StringComparison.Ordinal);
        Assert.Equal("old-server", File.ReadAllText(Exe));
        Assert.Empty(Directory.GetFiles(DataDir, ServerUpdateService.ArtifactPrefix + "*"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Startup_Sweeps_A_Download_A_Killed_Run_Left_In_The_Data_Dir()
    {
        Directory.CreateDirectory(DataDir);
        var leftover = Path.Combine(DataDir, $"{ServerUpdateService.ArtifactPrefix}{Newer}-{Guid.NewGuid():N}");
        File.WriteAllText(leftover, "half-downloaded");
        var unrelated = Path.Combine(DataDir, "networks.json");
        File.WriteAllText(unrelated, "{}");
        var log = new List<string>();

        using var service = Service(() => null, log);

        Assert.False(File.Exists(leftover));    // swept before any download can run…
        Assert.True(File.Exists(unrelated));    // …and nothing else in the data dir is touched
        Assert.Contains(log, l => l.Contains("removed the leftover update download", StringComparison.Ordinal));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void CleanupLeftovers_Deletes_A_Crashed_Installs_New_And_Old_Files()
    {
        Directory.CreateDirectory(BinDir);
        File.WriteAllText(Exe, "server");
        File.WriteAllText(Exe + ".new", "half-written");
        File.WriteAllText(Exe + ".old", "previous");

        SelfReplace.CleanupLeftovers(Exe); // what the server's startup runs on Environment.ProcessPath

        Assert.True(File.Exists(Exe));
        Assert.False(File.Exists(Exe + ".new"));
        Assert.False(File.Exists(Exe + ".old"));
        SelfReplace.CleanupLeftovers(null); // a host with no process path: a no-op, never a throw
    }

    /// <summary>A loopback stand-in for GitHub's release CDN: serves bytes at <c>/releases/download/&lt;tag&gt;/&lt;file&gt;</c>
    /// and records every request path; with a hold, a 200 waits for it (<see cref="Holding"/> completes once a request does).</summary>
    internal sealed class ReleaseCdn : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Dictionary<string, byte[]> _files;
        private readonly Task? _hold;
        private readonly TaskCompletionSource _holding = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly ConcurrentQueue<string> Served = new();
        public string RepoBase { get; }

        public Task Holding => _holding.Task;

        public ReleaseCdn(Dictionary<string, byte[]> files, Task? hold = null)
        {
            _files = files;
            _hold = hold;
            var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            l.Start();
            var port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            RepoBase = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync(); }
                    catch { break; }
                    Served.Enqueue(ctx.Request.Url!.AbsolutePath);
                    if (_files.TryGetValue(ctx.Request.Url!.AbsolutePath, out var body))
                    {
                        if (_hold is not null)
                        {
                            _holding.TrySetResult();
                            try { await _hold.WaitAsync(TimeSpan.FromSeconds(30)); } catch (TimeoutException) { /* serve anyway */ }
                        }

                        await ctx.Response.OutputStream.WriteAsync(body);
                    }
                    else
                    {
                        ctx.Response.StatusCode = 404;
                    }

                    ctx.Response.Close();
                }
            });
        }

        public string Url(string version) => $"{RepoBase}/releases/download/{version}/{ArtifactFile}";

        public void Dispose()
        {
            try { _listener.Stop(); } catch { /* already stopped */ }
            try { _listener.Close(); } catch { /* already closed */ }
        }
    }
}
