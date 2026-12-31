using System.IO;
using System.Net;
using IdNet.Client.Cli;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>The client CLI verbs of the self-installer (spec #215): flag parsing into the platform seam, the exit codes
/// (0 ok, 1 refusal, 2 usage), and the printed result. The platform is a recording fake — no OS is touched.</summary>
public class ClientInstallCliTests
{
    private sealed class RecordingPlatform : IClientPlatform
    {
        public ServiceInstallOptions? InstallRequest { get; private set; }
        public ServiceUninstallOptions? UninstallRequest { get; private set; }
        public ServiceInstallResult Result { get; set; } = ServiceInstallResult.Success("installed ok");

        public string Name => "recording";

        public ITun CreateTun() => throw new NotSupportedException();
        public void ConfigureInterface(string iface, IPAddress ip, string subnet, IPAddress? ipv6 = null, string? subnetIpv6 = null) => throw new NotSupportedException();
        public void SetupFullTunnel(TunnelRouting routing) => throw new NotSupportedException();
        public void TeardownFullTunnel(TunnelRouting routing) { }
        public string? ExitNodeUnsupported => "not an exit node";
        public void SetupExitNodeNat() => throw new NotSupportedException();
        public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) => throw new NotSupportedException();
        public void TeardownDnsRedirect() { }
        public string? LocalExitUnsupported => "no local exit";
        public void SetupLocalExitBase(TunnelRouting routing) => throw new NotSupportedException();
        public void InstallGlobalTunnelDefault() => throw new NotSupportedException();
        public void RemoveGlobalTunnelDefault() { }
        public void AddDirectRoute(IPAddress destination) => throw new NotSupportedException();
        public void AddTunnelRoute(IPAddress destination) => throw new NotSupportedException();
        public void RemoveDirectRoute(IPAddress destination) { }
        public void RemoveTunnelRoute(IPAddress destination) { }
        public void AddTunnelPrefixRoute(string cidr) => throw new NotSupportedException();
        public void RemoveTunnelPrefixRoute(string cidr) { }
        public void CleanupRouting() { }
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => Task.FromResult<string?>("unsupported");

        public Task<ServiceInstallResult> InstallServiceAsync(ServiceInstallOptions options, CancellationToken ct)
        {
            InstallRequest = options;
            return Task.FromResult(Result);
        }

        public Task<ServiceInstallResult> UninstallServiceAsync(ServiceUninstallOptions options, CancellationToken ct)
        {
            UninstallRequest = options;
            return Task.FromResult(Result);
        }
    }

    private static (int Code, string Out, string Err) Run(Func<TextWriter, TextWriter, Task<int>> body)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = body(stdout, stderr).GetAwaiter().GetResult();
        return (code, stdout.ToString(), stderr.ToString());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Install_parses_every_flag_into_the_platform_request()
    {
        var platform = new RecordingPlatform();
        var args = new[]
        {
            "install-service", "--prefix", "/tmp/bin", "--unit", "custom", "--join", "https://vpn.example.com/join/abc",
            "--exit-node", "--auto-update", "off", "--web", "9000", "--web-host", "0.0.0.0", "--force", "--dry-run",
        };

        var (code, stdout, stderr) = Run((o, e) => ServiceCommand.InstallAsync(platform, "idnet-client-linux", args, o, e));

        Assert.Equal(0, code);
        Assert.Empty(stderr);
        Assert.Contains("installed ok", stdout, StringComparison.Ordinal);
        var request = platform.InstallRequest!;
        Assert.Equal("/tmp/bin", request.Prefix);
        Assert.Equal("custom", request.UnitOverride);
        Assert.Equal("https://vpn.example.com/join/abc", request.Join);
        Assert.True(request.ExitNode);
        Assert.Equal("off", request.AutoUpdate);
        Assert.Equal(9000, request.WebPort);
        Assert.Equal("0.0.0.0", request.WebHost);
        Assert.True(request.Force);
        Assert.True(request.DryRun);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Bare_web_keeps_the_default_port_and_web_off_disables_it()
    {
        var bare = new RecordingPlatform();
        Run((o, e) => ServiceCommand.InstallAsync(bare, "idnet-client-linux", ["install-service", "--web"], o, e));
        Assert.Equal(8788, bare.InstallRequest!.WebPort);

        var off = new RecordingPlatform();
        Run((o, e) => ServiceCommand.InstallAsync(off, "idnet-client-linux", ["install-service", "--web", "off"], o, e));
        Assert.Null(off.InstallRequest!.WebPort);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Usage_errors_exit_2_and_print_the_usage_line()
    {
        var platform = new RecordingPlatform();

        var unknown = Run((o, e) => ServiceCommand.InstallAsync(platform, "idnet-client-linux", ["install-service", "--nope"], o, e));
        Assert.Equal(2, unknown.Code);
        Assert.Contains("unknown option '--nope'", unknown.Err, StringComparison.Ordinal);
        Assert.Contains("usage: idnet-client-linux install-service", unknown.Err, StringComparison.Ordinal);

        var missing = Run((o, e) => ServiceCommand.InstallAsync(platform, "idnet-client-linux", ["install-service", "--join"], o, e));
        Assert.Equal(2, missing.Code);
        Assert.Contains("--join needs", missing.Err, StringComparison.Ordinal);

        var badWeb = Run((o, e) => ServiceCommand.InstallAsync(platform, "idnet-client-linux", ["install-service", "--web", "abc"], o, e));
        Assert.Equal(2, badWeb.Code);
        Assert.Contains("bad --web value", badWeb.Err, StringComparison.Ordinal);

        var badAuto = Run((o, e) => ServiceCommand.InstallAsync(platform, "idnet-client-linux", ["install-service", "--auto-update", "maybe"], o, e));
        Assert.Equal(2, badAuto.Code);
        Assert.Null(platform.InstallRequest);

        var badUninstall = Run((o, e) => ServiceCommand.UninstallAsync(platform, "idnet-client-linux", ["uninstall-service", "--bogus"], o, e));
        Assert.Equal(2, badUninstall.Code);
        Assert.Contains("usage: idnet-client-linux uninstall-service", badUninstall.Err, StringComparison.Ordinal); // the right verb's usage
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_platform_refusal_exits_1_and_prints_the_error()
    {
        var platform = new RecordingPlatform { Result = ServiceInstallResult.Fail("must run as root (use sudo), or --dry-run to preview.") };

        var (code, stdout, stderr) = Run((o, e) => ServiceCommand.InstallAsync(platform, "idnet-client-linux", ["install-service"], o, e));

        Assert.Equal(1, code);
        Assert.Empty(stdout);
        Assert.Contains("must run as root", stderr, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Uninstall_parses_purge_and_dry_run()
    {
        var platform = new RecordingPlatform();

        var (code, _, stderr) = Run((o, e) => ServiceCommand.UninstallAsync(platform, "idnet-client-linux", ["uninstall-service", "--prefix", "/tmp/bin", "--unit", "custom", "--purge-data", "--dry-run"], o, e));

        Assert.Equal(0, code);
        Assert.Empty(stderr);
        var request = platform.UninstallRequest!;
        Assert.Equal("/tmp/bin", request.Prefix);
        Assert.Equal("custom", request.UnitOverride);
        Assert.True(request.PurgeData);
        Assert.True(request.DryRun);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Help_prints_the_command_usage_and_exits_0()
    {
        var platform = new RecordingPlatform();

        var install = Run((o, e) => ServiceCommand.InstallAsync(platform, "idnet-client-linux", ["install-service", "--help"], o, e));
        Assert.Equal(0, install.Code);
        Assert.Contains("install-service [--prefix DIR]", install.Out, StringComparison.Ordinal);
        Assert.Null(platform.InstallRequest);

        var uninstall = Run((o, e) => ServiceCommand.UninstallAsync(platform, "idnet-client-linux", ["uninstall-service", "-h"], o, e));
        Assert.Equal(0, uninstall.Code);
        Assert.Contains("uninstall-service [--prefix DIR]", uninstall.Out, StringComparison.Ordinal);
    }
}
