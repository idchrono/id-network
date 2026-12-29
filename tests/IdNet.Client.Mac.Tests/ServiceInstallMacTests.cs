using System.IO;
using IdNet.Client.Mac;
using IdNet.Client.Platform;
using IdNet.Core.Install;
using Xunit;

namespace IdNet.Tests;

/// <summary>The macOS side of the self-installing client (spec #215): plist rendering without a token, first install,
/// in-place update with the #304 teardown wait and verified bootstrap, the ensure-running equal-version re-run,
/// the version guard, non-root refusal, dry run and uninstall — temp dirs plus a recording runner, so
/// launchd is never touched off a Mac.</summary>
public class ServiceInstallMacTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("idnet-install-mac-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private sealed class RecordingRunner : IProcessRunner
    {
        public List<(string File, string[] Args)> Calls { get; } = [];

        public Func<string, IReadOnlyList<string>, ProcessResult?>? Respond { get; set; }

        public ProcessResult Run(string fileName, IReadOnlyList<string> args, string? standardInput = null)
        {
            Calls.Add((fileName, [.. args]));
            return Respond?.Invoke(fileName, args) ?? new ProcessResult(0, "", "");
        }

        public IReadOnlyList<string[]> Launchctl() =>
            Calls.Where(c => c.File == "launchctl").Select(c => c.Args).ToList();
    }

    private string Source()
    {
        var path = Path.Combine(_dir, "source", "idnet-client-mac");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!File.Exists(path))
        {
            File.WriteAllText(path, "mac-binary");
        }

        return path;
    }

    private string Prefix()
    {
        var p = Path.Combine(_dir, "bin");
        Directory.CreateDirectory(p);
        return p;
    }

    private string PlistPath()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "launchd"));
        return Path.Combine(_dir, "launchd", MacPlatform.LaunchDaemonLabel + ".plist");
    }

    private MacPlatform Platform(RecordingRunner runner, string version = "2026.11.15.160000")
    {
        Directory.CreateDirectory(Path.Combine(_dir, "launchd"));
        return new MacPlatform
        {
            PlistDirectoryOverride = Path.Combine(_dir, "launchd"),
            EtcIdnetDirectoryOverride = Path.Combine(_dir, "etc-idnet"),
            SysctlConfPathOverride = Path.Combine(_dir, "sysctl.conf"),
            StateDirectoryProvider = () => Path.Combine(_dir, "state"),
            IsRootProbe = () => true,
            ServiceRunner = runner,
            CurrentVersionProvider = () => version,
            ExecutablePathProvider = () => Source(),
        };
    }

    private string Target(string prefix) => Path.Combine(prefix, MacPlatform.InstalledBinaryName);

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Dry_run_prints_the_plist_and_changes_nothing()
    {
        var runner = new RecordingRunner();
        var platform = Platform(runner);
        var prefix = Prefix();

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix, DryRun = true }, CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Contains(result.Lines, l => l.Contains("<key>Label</key>", StringComparison.Ordinal));
        Assert.Contains(result.Lines, l => l.Contains("launchctl bootstrap", StringComparison.Ordinal));
        Assert.Empty(runner.Calls);
        Assert.False(File.Exists(PlistPath()));
        Assert.False(File.Exists(Target(prefix)));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Dry_run_names_the_ensure_start_step_when_the_service_is_not_running()
    {
        var prefix = Prefix();
        File.WriteAllText(PlistPath(), "<plist/>"); // an installed service...
        var runner = new RecordingRunner
        {
            Respond = (file, args) => new ProcessResult(1, "", "Could not find service"), // ...whose job is absent (#304)
        };

        var result = await Platform(runner).InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix, DryRun = true }, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Contains(result.Lines, l => l.Contains("ensure started", StringComparison.Ordinal));
        Assert.Equal(["print"], runner.Launchctl().Select(c => c[0])); // the dry-run probe READS launchd, it never writes it
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Fresh_install_writes_the_tokenless_plist_copies_the_binary_and_bootstraps()
    {
        var runner = new RecordingRunner();
        var platform = Platform(runner);
        var prefix = Prefix();

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix, Join = "https://vpn.example.com/join/abc" }, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Equal("mac-binary", File.ReadAllText(Target(prefix)));
        var plist = File.ReadAllText(PlistPath());
        Assert.Contains("<string>network.idnet.mac</string>", plist, StringComparison.Ordinal);
        Assert.Contains($"<string>{Target(prefix)}</string>", plist, StringComparison.Ordinal);
        Assert.Contains("<string>--config</string>", plist, StringComparison.Ordinal);
        Assert.Contains("<string>https://vpn.example.com/join/abc</string>", plist, StringComparison.Ordinal);
        Assert.DoesNotContain("web-token", plist, StringComparison.OrdinalIgnoreCase);

        var calls = runner.Launchctl();
        var bootstrap = Assert.Single(calls);
        Assert.Equal(["bootstrap", "system", PlistPath()], bootstrap);
        Assert.Contains(result.Lines, l => l.Contains("idnet-client-mac.err.log", StringComparison.Ordinal));

        // #321 item 12: the banner never prints a generated token — the web-ui hint names the 0600 token file, not the log
        var web = Assert.Single(result.Lines, l => l.StartsWith("web ui", StringComparison.Ordinal));
        Assert.Contains(Path.Combine(_dir, "state", "web-token"), web, StringComparison.Ordinal);
        Assert.DoesNotContain("err.log", web, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Update_bootouts_replaces_and_bootstraps_without_rewriting_the_plist()
    {
        var prefix = Prefix();
        var platform = Platform(new RecordingRunner());
        const string pinned = "<plist>hand-pinned</plist>\n";
        File.WriteAllText(PlistPath(), pinned);
        File.WriteAllText(Target(prefix), "old-mac");

        var loadedInLaunchd = true; // the old job is registered; bootout releases it, bootstrap brings it back — the probes must see exactly that (#304)
        var runner = new RecordingRunner
        {
            Respond = (file, args) =>
            {
                if (args.Contains("--version"))
                {
                    return new ProcessResult(0, "idnet-client-mac v2026.11.14.000000\n", "");
                }

                switch (args[0])
                {
                    case "bootout":
                        loadedInLaunchd = false;
                        return new ProcessResult(0, "", "");
                    case "bootstrap":
                        loadedInLaunchd = true;
                        return new ProcessResult(0, "", "");
                    case "print":
                        return new ProcessResult(loadedInLaunchd ? 0 : 1, "", "");
                    default:
                        return new ProcessResult(0, "", "");
                }
            },
        };
        platform.ServiceRunner = runner;

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix }, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Equal("mac-binary", File.ReadAllText(Target(prefix)));
        Assert.Equal(pinned, File.ReadAllText(PlistPath()));
        Assert.Equal(["bootout", "print", "bootstrap", "print"], runner.Launchctl().Select(c => c[0])); // the wait poll sits between bootout and bootstrap, the post-probe after it (#304)
        Assert.Contains(result.Lines, l => l.Contains("updated to v2026.11.15.160000", StringComparison.Ordinal));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Same_version_is_up_to_date_and_a_downgrade_refuses()
    {
        var prefix = Prefix();
        File.WriteAllText(PlistPath(), "<plist/>");
        File.WriteAllText(Target(prefix), "old-mac");

        var runner = new RecordingRunner
        {
            Respond = (file, args) => args.Contains("--version")
                ? new ProcessResult(0, "idnet-client-mac v2026.11.15.160000\n", "")
                : new ProcessResult(0, "", ""), // `launchctl print` exits 0 → the job is loaded
        };
        var platform = Platform(runner);

        var same = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix }, CancellationToken.None);
        Assert.True(same.Ok);
        Assert.Contains(same.Lines, l => l.Contains("already up to date (v2026.11.15.160000) — service is running", StringComparison.Ordinal)); // #304: the probe confirms, not just the version
        Assert.DoesNotContain(runner.Launchctl(), c => c[0] is "bootout" or "bootstrap"); // a running service: no launchctl write at all

        var newerRunner = new RecordingRunner
        {
            Respond = (file, args) => args.Contains("--version")
                ? new ProcessResult(0, "idnet-client-mac v2026.12.01.000000\n", "")
                : new ProcessResult(0, "", ""),
        };
        var refused = await Platform(newerRunner).InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix }, CancellationToken.None);
        Assert.False(refused.Ok);
        Assert.Contains("refusing to downgrade", refused.Error!, StringComparison.Ordinal);
        Assert.Empty(newerRunner.Launchctl());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Same_version_with_the_job_absent_bootstraps_once_and_says_it_started_it()
    {
        var prefix = Prefix();
        File.WriteAllText(PlistPath(), "<plist/>");
        File.WriteAllText(Target(prefix), "old-mac");

        var loadedInLaunchd = false; // the #304 incident shape: plist present, job gone — the probe says so until a bootstrap lands
        var runner = new RecordingRunner
        {
            Respond = (file, args) =>
            {
                if (args.Contains("--version"))
                {
                    return new ProcessResult(0, "idnet-client-mac v2026.11.15.160000\n", "");
                }

                if (args[0] == "bootstrap")
                {
                    loadedInLaunchd = true;
                }

                return args[0] == "print"
                    ? new ProcessResult(loadedInLaunchd ? 0 : 1, "", loadedInLaunchd ? "" : "Could not find service")
                    : new ProcessResult(0, "", "");
            },
        };

        var result = await Platform(runner).InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix }, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Contains(result.Lines, l => l.Contains("already up to date (v2026.11.15.160000) — service was not loaded; started it", StringComparison.Ordinal));
        Assert.Contains(result.Lines, l => l.Contains("status: sudo launchctl print system/network.idnet.mac", StringComparison.Ordinal));
        Assert.Equal("old-mac", File.ReadAllText(Target(prefix))); // equal version never re-installs the binary
        Assert.Equal(["print", "bootstrap", "print"], runner.Launchctl().Select(c => c[0])); // exactly one bootstrap, bracketed by the probe
        Assert.Equal(["bootstrap", "system", PlistPath()], Assert.Single(runner.Launchctl(), c => c[0] == "bootstrap"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Same_version_with_the_job_absent_and_a_failing_bootstrap_fails_with_the_manual_command()
    {
        var prefix = Prefix();
        File.WriteAllText(PlistPath(), "<plist/>");
        File.WriteAllText(Target(prefix), "old-mac");
        var runner = new RecordingRunner
        {
            Respond = (file, args) => args.Contains("--version")
                ? new ProcessResult(0, "idnet-client-mac v2026.11.15.160000\n", "")
                : args[0] switch
                {
                    "print" => new ProcessResult(1, "", "Could not find service \"network.idnet.mac\" in domain for system"),
                    "bootstrap" => new ProcessResult(1, "", "Bootstrap failed: 5: Input/output error"),
                    "load" => new ProcessResult(1, "", "Load failed: 5: Input/output error"), // the legacy fallback fails too
                    _ => new ProcessResult(0, "", ""),
                },
        };

        var result = await Platform(runner).InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix }, CancellationToken.None);

        Assert.False(result.Ok); // the CLI's exit 1
        Assert.Contains("launchctl bootstrap system", result.Error!, StringComparison.Ordinal);
        Assert.Contains("Bootstrap failed: 5", result.Error!, StringComparison.Ordinal);
        Assert.Contains($"run 'sudo launchctl bootstrap system {PlistPath()}'", result.Error!, StringComparison.Ordinal);
        Assert.Empty(result.Lines); // never a success line
        Assert.Equal("old-mac", File.ReadAllText(Target(prefix)));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Exit_node_applies_forwarding_but_never_appends_next_to_an_unmarked_line()
    {
        // #319: an unmarked net.inet.ip.forwarding=1 is another owner's setting — the marked block must not pile up
        // next to it (that would double the file and make the uninstall's ownership-gated revert ambiguous).
        var prefix = Prefix();
        File.WriteAllText(Path.Combine(_dir, "sysctl.conf"), "net.inet.ip.forwarding=1\n");
        var runner = new RecordingRunner();
        var platform = Platform(runner);

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix, ExitNode = true }, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Equal("net.inet.ip.forwarding=1\n", File.ReadAllText(Path.Combine(_dir, "sysctl.conf"))); // kept as-is — no marked block appended
        Assert.DoesNotContain("idnet", File.ReadAllText(Path.Combine(_dir, "sysctl.conf")), StringComparison.Ordinal);
        Assert.Contains(runner.Calls, c => c.File == "sysctl" && c.Args.Contains("net.inet.ip.forwarding=1")); // runtime apply still runs, best effort
        Assert.Contains("<string>--exit-node</string>", File.ReadAllText(PlistPath()), StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Exit_node_writes_the_marked_block_once_even_across_an_update()
    {
        // #319: the persistence step re-runs on every update path — the marked pair goes in exactly once.
        var prefix = Prefix();
        var loadedInLaunchd = false;
        var runner = new RecordingRunner
        {
            Respond = (file, args) =>
            {
                if (args.Contains("--version"))
                {
                    return new ProcessResult(0, "idnet-client-mac v2026.11.14.000000\n", "");
                }

                switch (args[0])
                {
                    case "bootout":
                        loadedInLaunchd = false;
                        return new ProcessResult(0, "", "");
                    case "bootstrap":
                        loadedInLaunchd = true;
                        return new ProcessResult(0, "", "");
                    case "print":
                        return new ProcessResult(loadedInLaunchd ? 0 : 1, "", "");
                    default:
                        return new ProcessResult(0, "", "");
                }
            },
        };
        var platform = Platform(runner);
        platform.DaemonGonePause = () => { };

        var fresh = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix, ExitNode = true }, CancellationToken.None);
        Assert.True(fresh.Ok, fresh.Error); // the plist is absent → the fresh-install path persisted the block
        Assert.Equal($"{MacPlatform.ExitNodeSysctlMarker}\nnet.inet.ip.forwarding=1\n", File.ReadAllText(Path.Combine(_dir, "sysctl.conf"))); // the exact marked pair

        var updated = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix, ExitNode = true }, CancellationToken.None);
        Assert.True(updated.Ok, updated.Error); // the update path re-ran the persistence step
        var lines = File.ReadAllText(Path.Combine(_dir, "sysctl.conf")).Split('\n');
        Assert.Equal(1, lines.Count(l => l == MacPlatform.ExitNodeSysctlMarker)); // still exactly one marked block
        Assert.Equal(1, lines.Count(l => l == "net.inet.ip.forwarding=1")); // … and one forwarding line
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_failed_replace_bootstraps_the_old_daemon_and_says_so()
    {
        if (OperatingSystem.IsWindows()) { return; }

        var prefix = Prefix();
        var platform = Platform(new RecordingRunner());
        File.WriteAllText(PlistPath(), "<plist/>");
        File.WriteAllText(Target(prefix), "old-mac");
        var runner = new RecordingRunner
        {
            Respond = (file, args) => args.Contains("--version")
                ? new ProcessResult(0, "idnet-client-mac v2026.11.14.000000\n", "")
                : args[0] == "print"
                    ? new ProcessResult(1, "", "Could not find service") // the bootout completed — the teardown wait ends at its first poll (#304)
                    : new ProcessResult(0, "", ""),
        };
        platform.ServiceRunner = runner;
        File.SetUnixFileMode(prefix, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var result = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix }, CancellationToken.None);

            Assert.False(result.Ok);
            Assert.Contains("daemon was restarted", result.Error!, StringComparison.Ordinal);
            Assert.Equal(["bootout", "print", "bootstrap"], runner.Launchctl().Select(c => c[0]));
            Assert.Equal("old-mac", File.ReadAllText(Target(prefix)));
        }
        finally
        {
            File.SetUnixFileMode(prefix, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Update_waits_until_launchd_has_released_the_old_job_before_bootstrapping()
    {
        var prefix = Prefix();
        File.WriteAllText(PlistPath(), "<plist/>");
        File.WriteAllText(Target(prefix), "old-mac");

        const int registeredPolls = 3; // bootout is only a request: the old daemon runs its graceful teardown and stays registered this many polls (#304)
        var polls = 0;
        var bootstrapped = false;
        var runner = new RecordingRunner
        {
            Respond = (file, args) =>
            {
                if (args.Contains("--version"))
                {
                    return new ProcessResult(0, "idnet-client-mac v2026.11.14.000000\n", "");
                }

                if (args[0] == "print")
                {
                    return new ProcessResult(bootstrapped || polls++ < registeredPolls ? 0 : 1, "", "");
                }

                if (args[0] == "bootstrap")
                {
                    bootstrapped = true;
                }

                return new ProcessResult(0, "", "");
            },
        };
        var platform = Platform(runner);
        platform.DaemonGonePause = () => { }; // seam for the production 200 ms pause — the fake answers instantly, CI never sleeps

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix }, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Contains(result.Lines, l => l.Contains("updated to v2026.11.15.160000 and restarted network.idnet.mac", StringComparison.Ordinal));
        Assert.Equal(["bootout", "print", "print", "print", "print", "bootstrap", "print"], runner.Launchctl().Select(c => c[0])); // polls until the job is gone, bootstraps exactly once — AFTER it
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Update_with_a_bootstrap_that_leaves_the_job_absent_fails_with_the_exact_manual_command()
    {
        var prefix = Prefix();
        File.WriteAllText(PlistPath(), "<plist/>");
        File.WriteAllText(Target(prefix), "old-mac");
        var runner = new RecordingRunner
        {
            Respond = (file, args) => args.Contains("--version")
                ? new ProcessResult(0, "idnet-client-mac v2026.11.14.000000\n", "")
                : args[0] == "print"
                    ? new ProcessResult(1, "", "Could not find service") // gone for the teardown wait, STILL gone after the exiting bootstrap — launchd never took the job
                    : new ProcessResult(0, "", ""),
        };

        var result = await Platform(runner).InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix }, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains($"run 'sudo launchctl bootstrap system {PlistPath()}'", result.Error!, StringComparison.Ordinal);
        Assert.Empty(result.Lines); // no "updated to vX and restarted" line — the post-probe refused it
        Assert.Equal("mac-binary", File.ReadAllText(Target(prefix))); // the replacement happened — the error line is the operator's map to finishing it
        Assert.Equal(["bootout", "print", "bootstrap", "print"], runner.Launchctl().Select(c => c[0])); // one verified bootstrap, no retry storm
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Update_with_a_teardown_that_never_completes_still_bootstraps_once_and_fails_honestly()
    {
        var prefix = Prefix();
        File.WriteAllText(PlistPath(), "<plist/>");
        File.WriteAllText(Target(prefix), "old-mac");
        var runner = new RecordingRunner
        {
            Respond = (file, args) => args.Contains("--version")
                ? new ProcessResult(0, "idnet-client-mac v2026.11.14.000000\n", "")
                : args[0] switch
                {
                    "print" => new ProcessResult(0, "", ""), // launchd never lets the job go — the wait must end at its deadline, never hang
                    "bootstrap" => new ProcessResult(1, "", "Bootstrap failed: 5: Input/output error"), // the incident's real answer while the old instance is still exiting
                    "load" => new ProcessResult(1, "", "Load failed: 5: Input/output error"),
                    _ => new ProcessResult(0, "", ""),
                },
        };
        var platform = Platform(runner);
        platform.DaemonGonePause = () => { };

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix }, CancellationToken.None);

        Assert.False(result.Ok);
        var verbs = runner.Launchctl().Select(c => c[0]).ToList();
        Assert.Equal(51, verbs.TakeWhile(v => v != "bootstrap").Count(v => v == "print")); // the bounded poll budget (50 × 200 ms probes + one last look) — not one poll more
        Assert.Contains("was still registered after 50 launchctl probes", result.Error!, StringComparison.Ordinal); // the abandoned wait is named by what ran out — the probe count, never a wall-clock promise
        Assert.Contains("Bootstrap failed: 5", result.Error!, StringComparison.Ordinal);
        Assert.Contains($"run 'sudo launchctl bootstrap system {PlistPath()}'", result.Error!, StringComparison.Ordinal);
        Assert.Equal("mac-binary", File.ReadAllText(Target(prefix)));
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
        Assert.False(File.Exists(PlistPath()));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Uninstall_removes_the_daemon_and_keeps_state_unless_purged()
    {
        var prefix = Prefix();
        File.WriteAllText(PlistPath(), "<plist/>");
        File.WriteAllText(Target(prefix), "mac-binary");
        Directory.CreateDirectory(Path.Combine(_dir, "state"));
        Directory.CreateDirectory(Path.Combine(_dir, "etc-idnet"));
        var runner = new RecordingRunner
        {
            Respond = (file, args) => args[0] == "print"
                ? new ProcessResult(1, "", "Could not find service") // bootout released the job — the #319 teardown wait ends at its first poll
                : new ProcessResult(0, "", ""),
        };
        var platform = Platform(runner);
        platform.RoutingDrain = () => { }; // stands in for the real route/pfctl drain — no host state is touched from tests (#319)

        var kept = await platform.UninstallServiceAsync(new ServiceUninstallOptions { Prefix = prefix }, CancellationToken.None);
        Assert.True(kept.Ok, kept.Error);
        Assert.False(File.Exists(PlistPath()));
        Assert.False(File.Exists(Target(prefix)));
        Assert.True(Directory.Exists(Path.Combine(_dir, "state")));
        Assert.Contains(runner.Launchctl(), c => c[0] == "bootout");

        File.WriteAllText(PlistPath(), "<plist/>");
        var purged = await platform.UninstallServiceAsync(new ServiceUninstallOptions { Prefix = prefix, PurgeData = true }, CancellationToken.None);
        Assert.True(purged.Ok, purged.Error);
        Assert.False(Directory.Exists(Path.Combine(_dir, "state")));
        Assert.False(Directory.Exists(Path.Combine(_dir, "etc-idnet")));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Uninstall_drains_and_reverts_marked_forwarding_before_the_deletes()
    {
        // #319 AC: bootout → WaitDaemonGone → drain seam → deletes; the marked sysctl pair leaves with the product
        // and only then is forwarding reverted. The seam stands in for the real route/pfctl drain (house rule: no
        // firewall state is touched from tests), pinned by its position.
        var prefix = Prefix();
        File.WriteAllText(PlistPath(), "<plist/>");
        File.WriteAllText(Target(prefix), "mac-binary");
        File.WriteAllText(Path.Combine(_dir, "sysctl.conf"), $"net.local.foo=bar\n{MacPlatform.ExitNodeSysctlMarker}\nnet.inet.ip.forwarding=1\n");
        var runner = new RecordingRunner
        {
            Respond = (file, args) => args[0] == "print"
                ? new ProcessResult(1, "", "Could not find service") // the teardown wait's first probe finds launchd done (#304's wait)
                : new ProcessResult(0, "", ""),
        };
        var platform = Platform(runner);
        var callsAtDrain = -1;
        var daemonPresentAtDrain = false;
        platform.RoutingDrain = () =>
        {
            callsAtDrain = runner.Calls.Count; // everything launchctl did BEFORE the drain
            daemonPresentAtDrain = File.Exists(PlistPath()) && File.Exists(Target(prefix));
        };

        var result = await platform.UninstallServiceAsync(new ServiceUninstallOptions { Prefix = prefix }, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Equal(["bootout", "print"], runner.Launchctl().Select(c => c[0])); // bootout, then the bounded WaitDaemonGone probe — the drain runs only after launchd let go
        Assert.Equal(2, callsAtDrain); // the drain sits right after the teardown wait …
        Assert.Equal("sysctl", runner.Calls[callsAtDrain].File); // … and every later call (the revert) lands after it
        Assert.True(daemonPresentAtDrain); // the plist and binary are deleted only once the host state is drained
        Assert.False(File.Exists(PlistPath()));
        Assert.False(File.Exists(Target(prefix)));
        Assert.Contains(result.Lines, l => l.Contains("leak guard", StringComparison.Ordinal)); // the drain is reported, not silent
        Assert.Equal("net.local.foo=bar\n", File.ReadAllText(Path.Combine(_dir, "sysctl.conf"))); // ONLY the marked pair is stripped
        var revert = Assert.Single(runner.Calls, c => c.File == "sysctl");
        Assert.Equal(["-w", "net.inet.ip.forwarding=0"], revert.Args); // forwarding reverted exactly because the block was marked
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Uninstall_keeps_an_unmarked_forwarding_line_and_never_calls_sysctl()
    {
        // #319: an unmarked net.inet.ip.forwarding=1 is not idnet's — keeping it and NOT reverting forwarding is
        // the ownership gate (#247 review): uninstall must never undo the admin's own host policy.
        var prefix = Prefix();
        File.WriteAllText(PlistPath(), "<plist/>");
        File.WriteAllText(Path.Combine(_dir, "sysctl.conf"), "net.inet.ip.forwarding=1\n");
        var runner = new RecordingRunner
        {
            Respond = (file, args) => args[0] == "print"
                ? new ProcessResult(1, "", "Could not find service")
                : new ProcessResult(0, "", ""),
        };
        var platform = Platform(runner);
        platform.RoutingDrain = () => { };

        var result = await platform.UninstallServiceAsync(new ServiceUninstallOptions { Prefix = prefix }, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Equal("net.inet.ip.forwarding=1\n", File.ReadAllText(Path.Combine(_dir, "sysctl.conf"))); // kept byte-for-byte
        Assert.DoesNotContain(runner.Calls, c => c.File == "sysctl"); // no revert — forwarding is somebody else's setting
        Assert.Contains(result.Lines, l => l.StartsWith("note:", StringComparison.Ordinal) && l.Contains("net.inet.ip.forwarding=1", StringComparison.Ordinal)); // the keep is said out loud
        Assert.False(File.Exists(PlistPath())); // the uninstall itself still completes
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Uninstall_dry_run_lists_the_drain_and_the_forwarding_revert_in_order()
    {
        // #319: the dry-run plan must name the drain and the revert, positioned where the run performs them.
        var prefix = Prefix();
        var runner = new RecordingRunner();
        var platform = Platform(runner);

        var result = await platform.UninstallServiceAsync(new ServiceUninstallOptions { Prefix = prefix, DryRun = true }, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        var plan = result.Lines.ToList();
        var bootoutAt = plan.FindIndex(l => l.Contains("launchctl bootout", StringComparison.Ordinal));
        var drainAt = plan.FindIndex(l => l.Contains("cleanup-routing", StringComparison.Ordinal) && l.Contains("guard", StringComparison.Ordinal));
        var revertAt = plan.FindIndex(l => l.Contains("net.inet.ip.forwarding=0", StringComparison.Ordinal));
        var plistRmAt = plan.FindIndex(l => l == $"+ rm -f {PlistPath()}");
        Assert.True(bootoutAt >= 0 && bootoutAt < drainAt && drainAt < revertAt && revertAt < plistRmAt); // bootout → drain → revert → deletes
        Assert.Empty(runner.Calls); // a plan changes nothing
    }

    // ---- #277: the plist is born 0600 (it can carry the one-time join token) and the scrub drops --config + value ----

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_plist_is_born_owner_only_and_the_scrub_drops_the_one_time_config_pair()
    {
        var runner = new RecordingRunner();
        var platform = Platform(runner);
        var prefix = Prefix();

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix, Join = "https://s.example.test/j/tokenish" }, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(PlistPath())); // born 0600 root — the join URL is inside it
        }

        var plist = File.ReadAllText(PlistPath());
        Assert.Contains("<string>--config</string>\n        <string>https://s.example.test/j/tokenish</string>", plist, StringComparison.Ordinal);

        // the scrub runs inside the installed daemon binary — that binary's own path is the plist's first ProgramArguments entry (#277)
        platform.ExecutablePathProvider = () => Target(prefix);
        platform.ScrubBootstrapArgs(); // what the service does after the first successful bootstrap import

        plist = File.ReadAllText(PlistPath());
        Assert.DoesNotContain("--config", plist, StringComparison.Ordinal);
        Assert.DoesNotContain("tokenish", plist, StringComparison.Ordinal); // flag AND value gone — the burned token stops sitting on disk
        Assert.Contains("<string>--web</string>", plist, StringComparison.Ordinal); // every sibling argument untouched
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(PlistPath())); // the rewrite stays 0600
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_scrub_finds_a_custom_label_plist_by_the_binary_it_runs()
    {
        // --label NAME breaks a canonical-label lookup — the scrub must discover the plist by its ProgramArguments binary (#277)
        var runner = new RecordingRunner();
        var platform = Platform(runner);
        var prefix = Prefix();

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix, Join = "https://s.example.test/j/tokenish", UnitOverride = "com.example.custom" }, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        var customPlist = Path.Combine(_dir, "launchd", "com.example.custom.plist");
        Assert.True(File.Exists(customPlist));
        Assert.Contains("<string>--config</string>\n        <string>https://s.example.test/j/tokenish</string>", File.ReadAllText(customPlist), StringComparison.Ordinal);

        var foreignPlistPath = Path.Combine(_dir, "launchd", "com.example.foreign.plist"); // another daemon's plist — the scan must never touch it (#277)
        File.WriteAllText(foreignPlistPath, "<plist><dict>\n<key>ProgramArguments</key>\n<array>\n        <string>/opt/other/tool</string>\n        <string>--config</string>\n        <string>https://foreign.example.test/j/f-token</string>\n</array>\n</dict></plist>\n");
        var foreignPlistBefore = File.ReadAllText(foreignPlistPath);

        platform.ExecutablePathProvider = () => Target(prefix); // the scrub runs inside the installed daemon binary (#277)
        platform.ScrubBootstrapArgs();

        var plist = File.ReadAllText(customPlist);
        Assert.DoesNotContain("--config", plist, StringComparison.Ordinal);
        Assert.DoesNotContain("tokenish", plist, StringComparison.Ordinal); // flag AND value gone — the burned token stops sitting on disk
        Assert.Contains("<string>--web</string>", plist, StringComparison.Ordinal); // every sibling argument untouched
        Assert.Equal(foreignPlistBefore, File.ReadAllText(foreignPlistPath)); // runs another binary — its --config is none of our business
    }
}
