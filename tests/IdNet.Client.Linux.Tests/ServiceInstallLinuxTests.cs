using System.IO;
using IdNet.Client.Linux;
using IdNet.Client.Platform;
using IdNet.Core.Install;
using Xunit;

namespace IdNet.Tests;

/// <summary>The Linux side of the self-installing client (spec #215): first install, in-place update, the version guard,
/// join/flags wiring, non-root refusal, dry run and uninstall — all against temp dirs and a recording runner, so no
/// systemd, no root and no real install path are ever touched. The real-host smoke stays on the manual-checks list.</summary>
public class ServiceInstallLinuxTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("idnet-install-linux-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private sealed class RecordingRunner : IProcessRunner
    {
        // The bound each call ran under (#304: the ensure-start must carry ServiceLifecycleTimeout) — null = default.
        public List<(string File, string[] Args, TimeSpan? Timeout)> Calls { get; } = [];

        public Func<string, IReadOnlyList<string>, ProcessResult?>? Respond { get; set; }

        public ProcessResult Run(string fileName, IReadOnlyList<string> args, string? standardInput = null)
            => Record(fileName, args, null, standardInput);

        public ProcessResult Run(string fileName, IReadOnlyList<string> args, TimeSpan timeout, string? standardInput = null)
            => Record(fileName, args, timeout, standardInput);

        private ProcessResult Record(string fileName, IReadOnlyList<string> args, TimeSpan? timeout, string? standardInput)
        {
            Calls.Add((fileName, [.. args], timeout));
            return Respond?.Invoke(fileName, args) ?? new ProcessResult(0, "", "");
        }

        /// <summary>Only the <c>systemctl</c> invocations — the version probe targets the installed binary.</summary>
        public IReadOnlyList<string[]> Systemctl() =>
            Calls.Where(c => c.File == "systemctl").Select(c => c.Args).ToList();

        public IReadOnlyList<string> SystemctlVerbs() =>
            Systemctl().Select(a => a.Length > 0 ? a[0] : "").ToList();

        /// <summary>The bound the first <c>systemctl &lt;verb&gt;</c> call ran under (#304).</summary>
        public TimeSpan? TimeoutOf(string verb) =>
            Calls.FirstOrDefault(c => c.File == "systemctl" && c.Args.Length > 0 && c.Args[0] == verb).Timeout;
    }

    private string Prefix()
    {
        var p = Path.Combine(_dir, "bin");
        Directory.CreateDirectory(p);
        return p;
    }

    private LinuxPlatform Platform(RecordingRunner runner, string version = "2026.11.15.160000") => new()
    {
        UnitDirectoryOverride = Path.Combine(_dir, "units"),
        ModulesLoadPathOverride = Path.Combine(_dir, "modules", "idnet.conf"),
        SysctlDropInPathOverride = Path.Combine(_dir, "sysctl", "90-idnet.conf"),
        ClientEtcDirectoryOverride = Path.Combine(_dir, "etc-idnet-client"), // #321 item 13: the client's own dir, never the server's /etc/idnet
        StateDirectoryProvider = () => Path.Combine(_dir, "state"),
        IsRootProbe = () => true,
        ServiceRunner = runner,
        NatRunner = runner, // #247: the exit-NAT teardown records onto the same runner — no iptables is ever spawned from tests
        CurrentVersionProvider = () => version,
        ExecutablePathProvider = () => SourceBinary(),
    };

    private string SourceBinary()
    {
        var path = Path.Combine(_dir, "source", "idnet-client-linux");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!File.Exists(path))
        {
            File.WriteAllText(path, "new-binary");
        }

        return path;
    }

    private string Target(string prefix) => Path.Combine(prefix, LinuxPlatform.InstalledBinaryName);

    private string UnitFile(string prefix) => Path.Combine(_dir, "units", LinuxPlatform.InstalledBinaryName + ".service");

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Dry_run_prints_the_unit_and_runs_nothing()
    {
        var runner = new RecordingRunner();
        var platform = Platform(runner);
        var prefix = Prefix();

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix, DryRun = true }, CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Contains(result.Lines, l => l.Contains("ExecStart=", StringComparison.Ordinal));
        Assert.Contains(result.Lines, l => l.Contains("ExecStopPost=", StringComparison.Ordinal));
        Assert.Contains(result.Lines, l => l.Contains("systemctl enable --now", StringComparison.Ordinal));
        Assert.Empty(runner.Calls);
        Assert.False(File.Exists(Target(prefix)));
        Assert.False(File.Exists(UnitFile(prefix)));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Fresh_install_copies_the_binary_writes_the_unit_and_enables_it()
    {
        var runner = new RecordingRunner();
        var platform = Platform(runner);
        var prefix = Prefix();

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix }, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Equal("new-binary", File.ReadAllText(Target(prefix)));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserExecute, File.GetUnixFileMode(Target(prefix)) & UnixFileMode.UserExecute);
        }

        var unit = File.ReadAllText(UnitFile(prefix));
        Assert.Contains("Description=idnet desktop client (local web UI + mesh tunnel)", unit, StringComparison.Ordinal);
        Assert.Contains($"ExecStart={Target(prefix)} --web 8788", unit, StringComparison.Ordinal);
        Assert.Contains($"ExecStopPost={Target(prefix)} cleanup-routing", unit, StringComparison.Ordinal);
        Assert.Contains("KillSignal=SIGINT", unit, StringComparison.Ordinal);
        Assert.Contains($"EnvironmentFile=-{Path.Combine(_dir, "etc-idnet-client", "web.env")}", unit, StringComparison.Ordinal);
        Assert.Equal("tun\n", File.ReadAllText(platform.ModulesLoadPath));

        var calls = runner.Systemctl();
        Assert.Equal(["daemon-reload", "enable", "is-active"], calls.Select(c => c[0]));
        Assert.Equal(["--now", LinuxPlatform.InstalledBinaryName + ".service"], calls[1].Skip(1));
        Assert.Contains(result.Lines, l => l.Contains("web ui", StringComparison.Ordinal));
        Assert.Contains(result.Lines, l => l.Contains(Path.Combine(_dir, "etc-idnet-client", "web.env"), StringComparison.Ordinal)); // #321 item 13: the output names the client's own env file
    }

    // ---- #321 item 13: the client never shares /etc/idnet (the server's admin-token directory) ----

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_production_unit_reads_the_clients_own_env_file_not_the_servers()
    {
        var runner = new RecordingRunner();
        var platform = Platform(runner);
        platform.ClientEtcDirectoryOverride = null; // the production default — a dry run writes nothing, so no real /etc is touched

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = Prefix(), DryRun = true }, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        var env = Assert.Single(result.Lines, l => l.TrimStart().StartsWith("EnvironmentFile=", StringComparison.Ordinal));
        Assert.Equal("EnvironmentFile=-/etc/idnet-client/web.env", env.Trim());
        Assert.DoesNotContain(result.Lines, l => l.Contains("/etc/idnet/", StringComparison.Ordinal));
        Assert.Empty(runner.Calls);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task With_the_servers_web_env_present_the_client_neither_reads_nor_purges_it()
    {
        // a host running both: the server's pinned admin token sits in its /etc/idnet/web.env (modelled under _dir/etc)
        var etc = Path.Combine(_dir, "etc");
        var serverEnv = Path.Combine(etc, "idnet", "web.env");
        Directory.CreateDirectory(Path.GetDirectoryName(serverEnv)!);
        File.WriteAllText(serverEnv, "IDNET_WEB_TOKEN=server-admin-token\n");
        var runner = new RecordingRunner();
        var platform = Platform(runner);
        platform.ClientEtcDirectoryOverride = Path.Combine(etc, "idnet-client");
        var prefix = Prefix();

        var installed = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix }, CancellationToken.None);
        Assert.True(installed.Ok, installed.Error);
        var envLine = Assert.Single(File.ReadAllLines(UnitFile(prefix)), l => l.StartsWith("EnvironmentFile=", StringComparison.Ordinal));
        Assert.Equal($"EnvironmentFile=-{Path.Combine(etc, "idnet-client", "web.env")}", envLine);
        Assert.DoesNotContain(serverEnv, envLine, StringComparison.Ordinal);

        Directory.CreateDirectory(Path.Combine(etc, "idnet-client"));
        File.WriteAllText(Path.Combine(etc, "idnet-client", "web.env"), "IDNET_WEB_TOKEN=client-token\n");
        var purged = await platform.UninstallServiceAsync(new ServiceUninstallOptions { Prefix = prefix, PurgeData = true }, CancellationToken.None);

        Assert.True(purged.Ok, purged.Error);
        Assert.Equal("IDNET_WEB_TOKEN=server-admin-token\n", File.ReadAllText(serverEnv)); // the server's pinned token survives the client purge
        Assert.False(Directory.Exists(Path.Combine(etc, "idnet-client")));                     // the client's own files are gone
        Assert.False(Directory.Exists(Path.Combine(_dir, "state")));
    }

    // ---- #277: the unit is born 0600 (it can carry the one-time join token) and the scrub drops --config + value ----

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_unit_is_born_owner_only_and_the_scrub_drops_the_one_time_config_pair()
    {
        var runner = new RecordingRunner();
        var platform = Platform(runner);
        var prefix = Prefix();

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix, Join = "https://s.example.test/j/tokenish" }, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(UnitFile(prefix))); // born 0600 — root reads it, nobody else
        }

        var unit = File.ReadAllText(UnitFile(prefix));
        Assert.Contains("--config https://s.example.test/j/tokenish", unit, StringComparison.Ordinal); // present until the first import consumes it

        // the scrub runs inside the installed service binary — that binary's own path is what the unit's ExecStart names (#277)
        platform.ExecutablePathProvider = () => Target(prefix);
        platform.ScrubBootstrapArgs(); // what the service calls after its first successful bootstrap import

        unit = File.ReadAllText(UnitFile(prefix));
        Assert.DoesNotContain("--config", unit, StringComparison.Ordinal);
        Assert.Contains($"ExecStart={Target(prefix)} --web 8788", unit, StringComparison.Ordinal); // every surviving argument byte-identical
        Assert.Equal(["daemon-reload", "enable", "is-active", "daemon-reload"], runner.SystemctlVerbs()); // the rewrite makes systemd re-read the unit (#277)
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(UnitFile(prefix))); // the rewrite stays 0600
        }

        var scrubbed = File.ReadAllText(UnitFile(prefix));
        var runner2 = new RecordingRunner();
        var platform2 = Platform(runner2);
        platform2.ExecutablePathProvider = () => Target(prefix);
        platform2.ScrubBootstrapArgs(); // idempotent: no --config left — no rewrite, no daemon-reload churn
        Assert.Equal(scrubbed, File.ReadAllText(UnitFile(prefix)));
        Assert.Empty(runner2.Calls);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_scrub_finds_a_custom_unit_by_the_binary_it_runs()
    {
        // --unit NAME breaks a name-derived lookup — the scrub must discover the unit by its ExecStart binary instead (#277)
        var runner = new RecordingRunner();
        var platform = Platform(runner);
        var prefix = Prefix();

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix, Join = "https://s.example.test/j/tokenish", UnitOverride = "custom" }, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        var customUnit = Path.Combine(_dir, "units", "custom.service");
        Assert.True(File.Exists(customUnit));
        Assert.Contains("--config https://s.example.test/j/tokenish", File.ReadAllText(customUnit), StringComparison.Ordinal);

        var foreignUnitPath = Path.Combine(_dir, "units", "foreign.service"); // another service's unit — the scan must never touch it (#277)
        File.WriteAllText(foreignUnitPath, "[Service]\nExecStart=/opt/other/tool --config https://foreign.example.test/j/f-token\n");
        var foreignUnitBefore = File.ReadAllText(foreignUnitPath);

        platform.ExecutablePathProvider = () => Target(prefix); // the scrub runs inside the installed service binary (#277)
        platform.ScrubBootstrapArgs();

        var unit = File.ReadAllText(customUnit);
        Assert.DoesNotContain("--config", unit, StringComparison.Ordinal);
        Assert.DoesNotContain("tokenish", unit, StringComparison.Ordinal); // flag AND value gone — the burned token stops sitting on disk
        Assert.Contains($"ExecStart={Target(prefix)} --web 8788", unit, StringComparison.Ordinal); // every surviving argument byte-identical
        Assert.Equal(["daemon-reload", "enable", "is-active", "daemon-reload"], runner.SystemctlVerbs()); // the rewrite makes systemd re-read the unit (#277)
        Assert.Equal(foreignUnitBefore, File.ReadAllText(foreignUnitPath)); // runs another binary — its --config is none of our business
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)] // the scrub's tokenizer mirrors the renderer: single-space joins, '"…"' runs carry spaces, \x never ends a quote
    [InlineData("ExecStart=/usr/bin/idnet-client --config https://s.test/j/t --web 8788", "ExecStart=/usr/bin/idnet-client --web 8788")]
    [InlineData("ExecStart=/usr/bin/idnet-client --config \"https://s.test/j?a=b c\" --web 8788", "ExecStart=/usr/bin/idnet-client --web 8788")]
    [InlineData("ExecStart=/usr/bin/idnet-client --config \"C:\\\\Program Files\\\\join.json\" --web off", "ExecStart=/usr/bin/idnet-client --web off")]
    [InlineData("ExecStart=/usr/bin/idnet-client --config \"a b c\" --exit-node --web 8788", "ExecStart=/usr/bin/idnet-client --exit-node --web 8788")]
    [InlineData("ExecStart=/usr/bin/idnet-client --web 8788", null)]
    public void The_scrub_tokenizer_keeps_surviving_tokens_byte_identical(string unitLine, string? expected)
    {
        Assert.Equal(expected is null ? null : expected + "\n", LinuxPlatform.StripConfigArg(unitLine + "\n"));
    }

    // ---- #319: the stop hook is quoted and keeps the guard; installed units migrate at service start ----------------

    /// <summary>A pre-#319 unit: the unquoted legacy stop hook <c>ExecStopPost=&lt;self&gt; cleanup-routing</c>.</summary>
    private static string LegacyUnit(string target) =>
        "[Unit]\nDescription=idnet desktop client (local web UI + mesh tunnel)\n\n[Service]\nType=simple\n"
        + $"ExecStart={target} --web 8788\nExecStopPost={target} cleanup-routing\nRestart=always\nRestartSec=3\n"
        + "User=root\nGroup=root\nKillSignal=SIGINT\nTimeoutStopSec=10\n\n[Install]\nWantedBy=multi-user.target\n";

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_stop_hook_is_quoted_and_keeps_the_leak_guard()
    {
        var runner = new RecordingRunner();
        var plain = Prefix();
        var plainResult = await Platform(runner).InstallServiceAsync(new ServiceInstallOptions { Prefix = plain }, CancellationToken.None);
        Assert.True(plainResult.Ok, plainResult.Error);
        Assert.Contains($"ExecStopPost={Target(plain)} cleanup-routing --keep-leak-guard\n", File.ReadAllText(UnitFile(plain)), StringComparison.Ordinal);

        // --prefix "/opt/my dir": the stop hook quotes the path like ExecStart does — it used to render it raw (#319)
        var runner2 = new RecordingRunner();
        var spaced = Path.Combine(_dir, "opt", "my dir");
        Directory.CreateDirectory(spaced);
        var spacedResult = await Platform(runner2).InstallServiceAsync(new ServiceInstallOptions { Prefix = spaced, UnitOverride = "spaced" }, CancellationToken.None);
        Assert.True(spacedResult.Ok, spacedResult.Error);
        Assert.Contains($"ExecStopPost=\"{Target(spaced)}\" cleanup-routing --keep-leak-guard\n", File.ReadAllText(Path.Combine(_dir, "units", "spaced.service")), StringComparison.Ordinal);
    }

    /// <summary>#379: the client unit's stop timeout must sit OVER the client's own TeardownGrace (20 s, ClientHost) —
    /// at the old 10 s a slow teardown was SIGKILLed by systemd before the bounded-exit path could run, losing the last
    /// log lines (DetachStore never ran). Pins the value the platform actually renders into the installed unit: no test
    /// pinned it before (ServiceInstallCoreTests' golden pins the fixture descriptor, and the LegacyUnit above is the
    /// pre-#319 migration fixture, which correctly stays at 10).</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_installed_client_unit_gives_the_stop_path_room()
    {
        var runner = new RecordingRunner();
        var prefix = Prefix();
        var result = await Platform(runner).InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix }, CancellationToken.None);
        Assert.True(result.Ok, result.Error);
        Assert.Contains("TimeoutStopSec=30\n", File.ReadAllText(UnitFile(prefix)), StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Service_start_migrates_a_legacy_stop_hook_and_idempotently_afterwards()
    {
        var prefix = Prefix();
        var runner = new RecordingRunner();
        var platform = Platform(runner);
        platform.ExecutablePathProvider = () => Target(prefix); // the converge runs inside the INSTALLED service binary (#319)
        Directory.CreateDirectory(Path.Combine(_dir, "units"));
        var unitPath = UnitFile(prefix);
        File.WriteAllText(unitPath, LegacyUnit(Target(prefix)));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(unitPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead); // world-readable, like the old build's write
        }

        platform.ConvergeServiceArtifacts();

        var migrated = File.ReadAllText(unitPath);
        Assert.Contains($"ExecStopPost={Target(prefix)} cleanup-routing --keep-leak-guard\n", migrated, StringComparison.Ordinal);
        Assert.DoesNotContain($"ExecStopPost={Target(prefix)} cleanup-routing\n", migrated, StringComparison.Ordinal);
        var before = LegacyUnit(Target(prefix)).Split('\n');
        var after = migrated.Split('\n');
        Assert.Equal(before.Length, after.Length);
        for (var i = 0; i < before.Length; i++)
        {
            if (!before[i].StartsWith("ExecStopPost=", StringComparison.Ordinal))
            {
                Assert.Equal(before[i], after[i]); // ONLY the stop hook line moves — everything else byte-identical
            }
        }

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(unitPath)); // rewritten through WriteSecretFile — 0600 (#277)
        }

        Assert.Equal(["daemon-reload"], runner.SystemctlVerbs()); // exactly ONE reload — systemd re-reads the rewritten unit (#277 precedent)

        var runner2 = new RecordingRunner();
        var platform2 = Platform(runner2);
        platform2.ExecutablePathProvider = () => Target(prefix);
        platform2.ConvergeServiceArtifacts(); // a second start: the line already carries the flag — no rewrite, no reload churn
        Assert.Equal(migrated, File.ReadAllText(unitPath));
        Assert.Empty(runner2.Calls);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Service_start_migration_leaves_foreign_and_hand_edited_units_untouched()
    {
        var prefix = Prefix();
        var runner = new RecordingRunner();
        var platform = Platform(runner);
        platform.ExecutablePathProvider = () => Target(prefix);
        Directory.CreateDirectory(Path.Combine(_dir, "units"));

        var foreignPath = Path.Combine(_dir, "units", "foreign.service"); // runs ANOTHER binary — its stop hook is none of our business (#277 precedent)
        File.WriteAllText(foreignPath, LegacyUnit("/opt/other/idnet-client-linux"));
        var handEdited = LegacyUnit(Target(prefix)).Replace("ExecStopPost=", "ExecStopPost=/usr/bin/env "); // our binary, but the admin edited the stop hook — not migrated (#319's stated risk)
        var handEditedPath = Path.Combine(_dir, "units", "hand-edited.service");
        File.WriteAllText(handEditedPath, handEdited);

        platform.ConvergeServiceArtifacts();

        Assert.Equal(LegacyUnit("/opt/other/idnet-client-linux"), File.ReadAllText(foreignPath));
        Assert.Equal(handEdited, File.ReadAllText(handEditedPath)); // extra argv on the stop hook = hand-edited: untouched
        Assert.Empty(runner.Calls); // nothing rewritten — not even a daemon-reload
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Update_stops_replaces_starts_and_never_rewrites_the_unit()
    {
        var prefix = Prefix();
        Directory.CreateDirectory(Path.Combine(_dir, "units"));
        const string pinnedUnit = "[Service]\nExecStart=/usr/bin/hand-pinned --web 9000\n";
        File.WriteAllText(UnitFile(prefix), pinnedUnit);
        File.WriteAllText(Target(prefix), "old-binary");

        var runner = new RecordingRunner
        {
            Respond = (file, args) => file.EndsWith(LinuxPlatform.InstalledBinaryName, StringComparison.Ordinal) && args.Contains("--version")
                ? new ProcessResult(0, "idnet-client-linux v2026.11.14.000000\n", "")
                : new ProcessResult(0, "", ""),
        };
        var platform = Platform(runner);

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix }, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Equal("new-binary", File.ReadAllText(Target(prefix)));
        Assert.Equal(pinnedUnit, File.ReadAllText(UnitFile(prefix)));
        Assert.Equal(["stop", "start", "is-active"], runner.SystemctlVerbs()); // #304: the start is verified with is-active before the "restarted" line
        Assert.Contains(result.Lines, l => l.Contains("updated to v2026.11.15.160000", StringComparison.Ordinal));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Same_version_active_unit_reports_running_and_issues_no_start()
    {
        // #304 AC1: the binary matches AND the unit is up — say so, never issue a start.
        var prefix = Prefix();
        Directory.CreateDirectory(Path.Combine(_dir, "units"));
        File.WriteAllText(UnitFile(prefix), "[Service]\n");
        File.WriteAllText(Target(prefix), "old-binary");

        var runner = new RecordingRunner
        {
            Respond = (file, args) => args.Contains("--version")
                ? new ProcessResult(0, "idnet-client-linux v2026.11.15.160000\n", "")
                : new ProcessResult(0, "", ""), // is-active --quiet exits 0 = the unit is running
        };
        var platform = Platform(runner);

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix }, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Contains(result.Lines, l => l.Contains("already up to date (v2026.11.15.160000) — service is running", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Lines, l => l.Contains("nothing to do", StringComparison.Ordinal));
        Assert.Equal("old-binary", File.ReadAllText(Target(prefix)));
        Assert.Equal(["is-active"], runner.SystemctlVerbs()); // a probe, but never a start
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Same_version_inactive_unit_is_started_and_verified()
    {
        // #304 AC2: the binary matches but the unit is down — start it (with the service-lifecycle bound), then only
        // claim "started it" once the active probe confirms it came up.
        var prefix = Prefix();
        Directory.CreateDirectory(Path.Combine(_dir, "units"));
        File.WriteAllText(UnitFile(prefix), "[Service]\n");
        File.WriteAllText(Target(prefix), "old-binary");

        var started = false;
        var runner = new RecordingRunner
        {
            Respond = (file, args) =>
            {
                if (args.Contains("--version"))
                {
                    return new ProcessResult(0, "idnet-client-linux v2026.11.15.160000\n", "");
                }

                if (file == "systemctl" && args.Count > 0 && args[0] == "start")
                {
                    started = true;
                    return new ProcessResult(0, "", "");
                }

                if (file == "systemctl" && args.Count > 0 && args[0] == "is-active")
                {
                    return started ? new ProcessResult(0, "", "") : new ProcessResult(3, "", "inactive");
                }

                return new ProcessResult(0, "", "");
            },
        };
        var platform = Platform(runner);
        platform.WaitPause = () => Task.CompletedTask;

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix }, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Contains(result.Lines, l => l.Contains("already up to date (v2026.11.15.160000) — service was not running; started it", StringComparison.Ordinal));
        var start = runner.Systemctl().Single(a => a.Length > 0 && a[0] == "start");
        Assert.Equal($"start {LinuxPlatform.InstalledBinaryName}.service", string.Join(' ', start));
        Assert.Equal(ProcessRunner.ServiceLifecycleTimeout, runner.TimeoutOf("start")); // the start carries the lifecycle bound
        Assert.Equal(["is-active", "start", "is-active"], runner.SystemctlVerbs()); // #304: the state DECISION is one probe; only the start is verified with the bounded wait
        Assert.DoesNotContain(result.Lines, l => l.Contains("nothing to do", StringComparison.Ordinal));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Same_version_start_failure_fails_and_names_the_manual_start()
    {
        // #304 AC3 (start fails): never print a success line — the failure carries the manual start command.
        var prefix = Prefix();
        Directory.CreateDirectory(Path.Combine(_dir, "units"));
        File.WriteAllText(UnitFile(prefix), "[Service]\n");
        File.WriteAllText(Target(prefix), "old-binary");

        var runner = new RecordingRunner
        {
            Respond = (file, args) =>
            {
                if (args.Contains("--version"))
                {
                    return new ProcessResult(0, "idnet-client-linux v2026.11.15.160000\n", "");
                }

                if (file == "systemctl" && args.Count > 0 && args[0] == "start")
                {
                    return new ProcessResult(1, "", "Failed to start idnet-client-linux.service");
                }

                if (file == "systemctl" && args.Count > 0 && args[0] == "is-active")
                {
                    return new ProcessResult(3, "", "inactive");
                }

                return new ProcessResult(0, "", "");
            },
        };
        var platform = Platform(runner);
        platform.WaitPause = () => Task.CompletedTask;

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix }, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains($"systemctl start {LinuxPlatform.InstalledBinaryName}.service", result.Error!, StringComparison.Ordinal);
        Assert.Empty(result.Lines);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Same_version_start_accepted_but_never_active_fails()
    {
        // #304 AC3 (probe never goes active): systemd accepts the start, but the unit never comes up — Fail, not a false success.
        var prefix = Prefix();
        Directory.CreateDirectory(Path.Combine(_dir, "units"));
        File.WriteAllText(UnitFile(prefix), "[Service]\n");
        File.WriteAllText(Target(prefix), "old-binary");

        var runner = new RecordingRunner
        {
            Respond = (file, args) =>
            {
                if (args.Contains("--version"))
                {
                    return new ProcessResult(0, "idnet-client-linux v2026.11.15.160000\n", "");
                }

                if (file == "systemctl" && args.Count > 0 && args[0] == "is-active")
                {
                    return new ProcessResult(3, "", "inactive"); // start "succeeds" but the unit never reports active
                }

                return new ProcessResult(0, "", "");
            },
        };
        var platform = Platform(runner);
        platform.WaitPause = () => Task.CompletedTask;

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix }, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains($"systemctl start {LinuxPlatform.InstalledBinaryName}.service", result.Error!, StringComparison.Ordinal);
        Assert.DoesNotContain("started it", result.Error!, StringComparison.Ordinal);
        Assert.Single(runner.Systemctl(), a => a.Length > 0 && a[0] == "start"); // exactly one start, then the bounded probes
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Update_started_but_never_active_fails_and_names_the_manual_start()
    {
        // #304 AC4: the "updated … and restarted" line only prints after the active probe confirms; a unit that never
        // comes up is a Fail carrying the manual start command, never the success line.
        var prefix = Prefix();
        Directory.CreateDirectory(Path.Combine(_dir, "units"));
        File.WriteAllText(UnitFile(prefix), "[Service]\n");
        File.WriteAllText(Target(prefix), "old-binary");

        var runner = new RecordingRunner
        {
            Respond = (file, args) =>
            {
                if (args.Contains("--version"))
                {
                    return new ProcessResult(0, "idnet-client-linux v2026.11.14.000000\n", ""); // older → update path, no downgrade guard
                }

                if (file == "systemctl" && args.Count > 0 && args[0] == "is-active")
                {
                    return new ProcessResult(3, "", "inactive"); // start accepted, unit never active
                }

                return new ProcessResult(0, "", "");
            },
        };
        var platform = Platform(runner);
        platform.WaitPause = () => Task.CompletedTask;

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix }, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains($"systemctl start {LinuxPlatform.InstalledBinaryName}.service", result.Error!, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Lines, l => l.Contains("updated to", StringComparison.Ordinal));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task First_install_started_but_never_active_fails_and_names_the_manual_start()
    {
        // #304 AC5: "installed … and started" is only honest once the active probe confirms the enable --now brought it up.
        var prefix = Prefix();
        var runner = new RecordingRunner
        {
            Respond = (file, args) =>
                file == "systemctl" && args.Count > 0 && args[0] == "is-active"
                    ? new ProcessResult(3, "", "inactive")
                    : new ProcessResult(0, "", ""),
        };
        var platform = Platform(runner);
        platform.WaitPause = () => Task.CompletedTask;

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix }, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains($"systemctl start {LinuxPlatform.InstalledBinaryName}.service", result.Error!, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Lines, l => l.Contains("and started", StringComparison.Ordinal));
        Assert.Contains(runner.SystemctlVerbs(), v => v == "is-active"); // the probe ran before the verdict
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Dry_run_names_the_ensure_start_step_only_when_the_installed_unit_is_down()
    {
        // #304 AC6: re-running install-service against an installed-but-stopped unit — the plan names the ensure-start
        // step; an active unit does not. The probe is read-only (is-active only).
        var prefix = Prefix();
        Directory.CreateDirectory(Path.Combine(_dir, "units"));
        File.WriteAllText(UnitFile(prefix), "[Service]\n");
        File.WriteAllText(Target(prefix), "old-binary");

        var down = new RecordingRunner
        {
            Respond = (file, args) =>
                file == "systemctl" && args.Count > 0 && args[0] == "is-active"
                    ? new ProcessResult(3, "", "inactive")
                    : new ProcessResult(0, "", ""),
        };
        var downResult = await Platform(down).InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix, DryRun = true }, CancellationToken.None);
        Assert.True(downResult.Ok);
        Assert.Contains(downResult.Lines, l => l.Contains($"ensure {LinuxPlatform.InstalledBinaryName}.service is running", StringComparison.Ordinal) && l.Contains("systemctl start", StringComparison.Ordinal));
        Assert.Equal(["is-active"], down.SystemctlVerbs()); // dry-run probes once, mutates nothing

        var up = new RecordingRunner(); // default 0 = active
        var upResult = await Platform(up).InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix, DryRun = true }, CancellationToken.None);
        Assert.True(upResult.Ok);
        Assert.DoesNotContain(upResult.Lines, l => l.Contains("ensure", StringComparison.Ordinal));
        Assert.Equal(["is-active"], up.SystemctlVerbs());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Older_binary_refuses_without_force_and_updates_with_it()
    {
        var prefix = Prefix();
        Directory.CreateDirectory(Path.Combine(_dir, "units"));
        File.WriteAllText(UnitFile(prefix), "[Service]\n");
        File.WriteAllText(Target(prefix), "old-binary");
        var runner = new RecordingRunner
        {
            Respond = (file, args) => args.Contains("--version")
                ? new ProcessResult(0, "idnet-client-linux v2026.12.01.000000\n", "")
                : new ProcessResult(0, "", ""),
        };
        var platform = Platform(runner);

        var refused = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix }, CancellationToken.None);
        Assert.False(refused.Ok);
        Assert.Contains("refusing to downgrade", refused.Error!, StringComparison.Ordinal);
        Assert.Equal("old-binary", File.ReadAllText(Target(prefix)));
        Assert.Empty(runner.Systemctl());

        var forced = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix, Force = true }, CancellationToken.None);
        Assert.True(forced.Ok, forced.Error);
        Assert.Equal("new-binary", File.ReadAllText(Target(prefix)));
        Assert.Equal(["stop", "start", "is-active"], runner.SystemctlVerbs());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Join_exit_node_auto_update_and_web_flags_land_in_the_unit()
    {
        var prefix = Prefix();
        var runner = new RecordingRunner();
        var platform = Platform(runner);

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions
        {
            Prefix = prefix,
            WebPort = 9000,
            WebHost = "0.0.0.0",
            Join = "https://vpn.example.com/join/a b&c",
            ExitNode = true,
            AutoUpdate = "off",
        }, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        var unit = File.ReadAllText(UnitFile(prefix));
        Assert.Contains(" --config \"https://vpn.example.com/join/a b&c\" --exit-node --auto-update off --web 9000 --web-host 0.0.0.0\n", unit, StringComparison.Ordinal);
        Assert.Equal("net.ipv4.ip_forward=1\n", File.ReadAllText(Path.Combine(_dir, "sysctl", "90-idnet.conf")));
        Assert.Contains(runner.Calls, c => c.File == "sysctl" && c.Args.Contains("net.ipv4.ip_forward=1"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Web_off_and_custom_unit_are_honoured()
    {
        var prefix = Prefix();
        var runner = new RecordingRunner();
        var platform = Platform(runner);

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix, WebPort = null, UnitOverride = "custom" }, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.True(File.Exists(Path.Combine(_dir, "units", "custom.service")));
        var unit = File.ReadAllText(Path.Combine(_dir, "units", "custom.service"));
        Assert.Contains("--web off", unit, StringComparison.Ordinal);
        Assert.Equal(["daemon-reload", "enable", "is-active"], runner.SystemctlVerbs());
        Assert.Contains("custom.service", runner.Systemctl()[1][^1]);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Non_root_refuses_and_writes_nothing()
    {
        var runner = new RecordingRunner();
        var platform = Platform(runner);
        platform.IsRootProbe = () => false;
        var prefix = Prefix();

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix }, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("root", result.Error!, StringComparison.Ordinal);
        Assert.Empty(runner.Calls);
        Assert.False(File.Exists(Target(prefix)));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_failed_replace_restarts_the_old_binary_and_says_so()
    {
        if (OperatingSystem.IsWindows()) { return; }

        var prefix = Prefix();
        Directory.CreateDirectory(Path.Combine(_dir, "units"));
        File.WriteAllText(UnitFile(prefix), "[Service]\n");
        File.WriteAllText(Target(prefix), "old-binary");
        var runner = new RecordingRunner
        {
            Respond = (file, args) => args.Contains("--version")
                ? new ProcessResult(0, "idnet-client-linux v2026.11.14.000000\n", "")
                : new ProcessResult(0, "", ""),
        };
        var platform = Platform(runner);
        File.SetUnixFileMode(prefix, UnixFileMode.UserRead | UnixFileMode.UserExecute); // no write bit -> the .new copy fails
        try
        {
            var result = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix }, CancellationToken.None);

            Assert.False(result.Ok);
            Assert.Contains("restarted", result.Error!, StringComparison.Ordinal);
            Assert.Equal(["stop", "start"], runner.SystemctlVerbs()); // the old binary came back up
            Assert.Equal("old-binary", File.ReadAllText(Target(prefix)));
        }
        finally
        {
            File.SetUnixFileMode(prefix, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Uninstall_removes_the_service_but_keeps_state_unless_purged()
    {
        var prefix = Prefix();
        var platform = Platform(new RecordingRunner());
        Directory.CreateDirectory(Path.Combine(_dir, "units"));
        File.WriteAllText(UnitFile(prefix), "[Service]\n");
        File.WriteAllText(Target(prefix), "binary");
        Directory.CreateDirectory(Path.Combine(_dir, "state"));
        Directory.CreateDirectory(Path.Combine(_dir, "etc-idnet-client"));

        var kept = await platform.UninstallServiceAsync(new ServiceUninstallOptions { Prefix = prefix }, CancellationToken.None);
        Assert.True(kept.Ok, kept.Error);
        Assert.False(File.Exists(UnitFile(prefix)));
        Assert.False(File.Exists(Target(prefix)));
        Assert.True(Directory.Exists(Path.Combine(_dir, "state")));

        Directory.CreateDirectory(Path.Combine(_dir, "units"));
        File.WriteAllText(UnitFile(prefix), "[Service]\n");
        var purged = await platform.UninstallServiceAsync(new ServiceUninstallOptions { Prefix = prefix, PurgeData = true }, CancellationToken.None);
        Assert.True(purged.Ok, purged.Error);
        Assert.False(Directory.Exists(Path.Combine(_dir, "state")));
        Assert.False(Directory.Exists(Path.Combine(_dir, "etc-idnet-client")));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Uninstall_drains_the_guard_lift_between_disable_and_the_unit_delete()
    {
        // #319 AC: disable --now → routing drain + guard lift → unit delete → daemon-reload. The seam stands in for
        // the real iptables/ip drain (house rule: no firewall state is touched from tests), pinned by its position.
        var prefix = Prefix();
        var runner = new RecordingRunner();
        var platform = Platform(runner);
        Directory.CreateDirectory(Path.Combine(_dir, "units"));
        File.WriteAllText(UnitFile(prefix), "[Service]\n");
        File.WriteAllText(Target(prefix), "binary");
        var callsAtDrain = -1;
        var unitPresentAtDrain = false;
        platform.RoutingDrain = () =>
        {
            callsAtDrain = runner.Calls.Count; // everything the service manager did BEFORE the drain
            unitPresentAtDrain = File.Exists(UnitFile(prefix));
        };

        var result = await platform.UninstallServiceAsync(new ServiceUninstallOptions { Prefix = prefix }, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Equal(["disable", "daemon-reload"], runner.SystemctlVerbs());
        Assert.Equal(1, callsAtDrain); // right after `disable --now` …
        Assert.Equal("daemon-reload", runner.Calls[callsAtDrain].Args[0]); // … and everything else lands after the drain
        Assert.True(unitPresentAtDrain); // the unit is deleted only once the host state is drained
        Assert.False(File.Exists(UnitFile(prefix)));
        Assert.Contains(result.Lines, l => l.Contains("leak guard", StringComparison.Ordinal)); // the drain is reported, not silent
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Uninstall_dry_run_prints_and_changes_nothing()
    {
        var platform = Platform(new RecordingRunner());
        var prefix = Prefix();

        var result = await platform.UninstallServiceAsync(new ServiceUninstallOptions { Prefix = prefix, DryRun = true }, CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Contains(result.Lines, l => l.Contains("systemctl disable --now", StringComparison.Ordinal));
        Assert.Contains(result.Lines, l => l.Contains("cleanup-routing", StringComparison.Ordinal) && l.Contains("guard", StringComparison.Ordinal)); // #319: the plan lists the drain + guard lift
        Assert.Contains(result.Lines, l => l.Contains("90-idnet.conf", StringComparison.Ordinal) && l.Contains("ip_forward=0", StringComparison.Ordinal)); // #247: the host-state half is planned too
        Assert.Contains(result.Lines, l => l.Contains("IDNET/IDFWD", StringComparison.Ordinal));
        var lines = result.Lines.ToList();
        var drainAt = lines.FindIndex(l => l.Contains("cleanup-routing", StringComparison.Ordinal));
        var disableAt = lines.FindIndex(l => l.Contains("systemctl disable --now", StringComparison.Ordinal));
        var unitRmAt = lines.FindIndex(l => l == $"+ rm -f {UnitFile(prefix)}");
        Assert.True(disableAt >= 0 && disableAt < drainAt && drainAt < unitRmAt); // #319: the drain is planned exactly where the run performs it — after the stop, before the unit delete
        var dropAt = lines.FindIndex(l => l.Contains("90-idnet.conf", StringComparison.Ordinal));
        var natAt = lines.FindIndex(l => l.Contains("IDNET/IDFWD", StringComparison.Ordinal));
        var targetAt = lines.FindIndex(l => l == $"+ rm -f {Target(prefix)}");
        Assert.True(dropAt >= 0 && dropAt < natAt && natAt < targetAt); // the plan mirrors the run: host-state revert before the binary delete
        Assert.Empty(((RecordingRunner)platform.ServiceRunner!).Calls);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Uninstall_removes_the_exit_role_host_state_with_the_product()
    {
        // AC1 (fake-process seam): install with the exit role, then uninstall — the sysctl.d file gone, ip_forward
        // reverted, the IDNET/IDFWD chains + jump rules deleted — all asserted on the recording runner.
        var prefix = Prefix();
        var runner = new RecordingRunner();
        var platform = Platform(runner);
        Directory.CreateDirectory(Path.GetDirectoryName(platform.SysctlDropInPath)!);
        File.WriteAllText(platform.SysctlDropInPath, "net.ipv4.ip_forward=1\n"); // what the exit-role install wrote
        Directory.CreateDirectory(Path.Combine(_dir, "units"));
        File.WriteAllText(UnitFile(prefix), "[Service]\n");
        File.WriteAllText(Target(prefix), "binary");

        var result = await platform.UninstallServiceAsync(new ServiceUninstallOptions { Prefix = prefix }, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.False(File.Exists(platform.SysctlDropInPath));
        Assert.Contains(runner.Calls, c => c.File == "sysctl" && c.Args.Contains("net.ipv4.ip_forward=0"));
        Assert.Equal(
            [
                "-t nat -D POSTROUTING -j IDNET", "-t nat -D POSTROUTING -g IDNET", "-t nat -F IDNET", "-t nat -X IDNET",
                "-D FORWARD -j IDFWD", "-D FORWARD -g IDFWD", "-F IDFWD", "-X IDFWD",
            ],
            runner.Calls.Where(c => c.File == "iptables").Select(c => string.Join(' ', c.Args)).ToList());
        Assert.False(File.Exists(Target(prefix)));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Uninstall_without_the_sysctl_drop_in_leaves_ip_forward_to_the_host()
    {
        // Ownership gate (#247): no drop-in = idnet never persisted forwarding on this host — the revert must not fire.
        var prefix = Prefix();
        var runner = new RecordingRunner();
        var platform = Platform(runner);
        Assert.False(File.Exists(platform.SysctlDropInPath));

        var result = await platform.UninstallServiceAsync(new ServiceUninstallOptions { Prefix = prefix }, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.DoesNotContain(runner.Calls, c => c.File == "sysctl" && c.Args.Contains("net.ipv4.ip_forward=0"));
    }
}
