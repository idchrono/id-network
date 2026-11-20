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
        public List<(string File, string[] Args)> Calls { get; } = [];

        public Func<string, IReadOnlyList<string>, ProcessResult?>? Respond { get; set; }

        public ProcessResult Run(string fileName, IReadOnlyList<string> args, string? standardInput = null)
        {
            Calls.Add((fileName, [.. args]));
            return Respond?.Invoke(fileName, args) ?? new ProcessResult(0, "", "");
        }

        /// <summary>Only the <c>systemctl</c> invocations — the version probe targets the installed binary.</summary>
        public IReadOnlyList<string[]> Systemctl() =>
            Calls.Where(c => c.File == "systemctl").Select(c => c.Args).ToList();

        public IReadOnlyList<string> SystemctlVerbs() =>
            Systemctl().Select(a => a.Length > 0 ? a[0] : "").ToList();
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
        EtcIdnetDirectoryOverride = Path.Combine(_dir, "etc-idnet"),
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

    [Fact]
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

    [Fact]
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
        Assert.Contains("EnvironmentFile=-/etc/idnet/web.env", unit, StringComparison.Ordinal);
        Assert.Equal("tun\n", File.ReadAllText(platform.ModulesLoadPath));

        var calls = runner.Systemctl();
        Assert.Equal(["daemon-reload", "enable"], calls.Select(c => c[0]));
        Assert.Equal(["--now", LinuxPlatform.InstalledBinaryName + ".service"], calls[1].Skip(1));
        Assert.Contains(result.Lines, l => l.Contains("web ui", StringComparison.Ordinal));
    }

    [Fact]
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
        Assert.Equal(["stop", "start"], runner.SystemctlVerbs());
        Assert.Contains(result.Lines, l => l.Contains("updated to v2026.11.15.160000", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Same_version_reports_up_to_date_and_does_nothing()
    {
        var prefix = Prefix();
        Directory.CreateDirectory(Path.Combine(_dir, "units"));
        File.WriteAllText(UnitFile(prefix), "[Service]\n");
        File.WriteAllText(Target(prefix), "old-binary");

        var runner = new RecordingRunner
        {
            Respond = (file, args) => args.Contains("--version")
                ? new ProcessResult(0, "idnet-client-linux v2026.11.15.160000\n", "")
                : new ProcessResult(0, "", ""),
        };
        var platform = Platform(runner);

        var result = await platform.InstallServiceAsync(new ServiceInstallOptions { Prefix = prefix }, CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Contains(result.Lines, l => l.Contains("already up to date", StringComparison.Ordinal));
        Assert.Equal("old-binary", File.ReadAllText(Target(prefix)));
        Assert.Empty(runner.Systemctl());
    }

    [Fact]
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
        Assert.Equal(["stop", "start"], runner.SystemctlVerbs());
    }

    [Fact]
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

    [Fact]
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
        Assert.Equal(["daemon-reload", "enable"], runner.SystemctlVerbs());
        Assert.Contains("custom.service", runner.Systemctl()[1][^1]);
    }

    [Fact]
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

    [Fact]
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

    [Fact]
    public async Task Uninstall_removes_the_service_but_keeps_state_unless_purged()
    {
        var prefix = Prefix();
        var platform = Platform(new RecordingRunner());
        Directory.CreateDirectory(Path.Combine(_dir, "units"));
        File.WriteAllText(UnitFile(prefix), "[Service]\n");
        File.WriteAllText(Target(prefix), "binary");
        Directory.CreateDirectory(Path.Combine(_dir, "state"));
        Directory.CreateDirectory(Path.Combine(_dir, "etc-idnet"));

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
        Assert.False(Directory.Exists(Path.Combine(_dir, "etc-idnet")));
    }

    [Fact]
    public async Task Uninstall_dry_run_prints_and_changes_nothing()
    {
        var platform = Platform(new RecordingRunner());
        var prefix = Prefix();

        var result = await platform.UninstallServiceAsync(new ServiceUninstallOptions { Prefix = prefix, DryRun = true }, CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Contains(result.Lines, l => l.Contains("systemctl disable --now", StringComparison.Ordinal));
        Assert.Contains(result.Lines, l => l.Contains("90-idnet.conf", StringComparison.Ordinal) && l.Contains("ip_forward=0", StringComparison.Ordinal)); // #247: the host-state half is planned too
        Assert.Contains(result.Lines, l => l.Contains("IDNET/IDFWD", StringComparison.Ordinal));
        var lines = result.Lines.ToList();
        var dropAt = lines.FindIndex(l => l.Contains("90-idnet.conf", StringComparison.Ordinal));
        var natAt = lines.FindIndex(l => l.Contains("IDNET/IDFWD", StringComparison.Ordinal));
        var targetAt = lines.FindIndex(l => l == $"+ rm -f {Target(prefix)}");
        Assert.True(dropAt >= 0 && dropAt < natAt && natAt < targetAt); // the plan mirrors the run: host-state revert before the binary delete
        Assert.Empty(((RecordingRunner)platform.ServiceRunner!).Calls);
    }

    [Fact]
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

    [Fact]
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
