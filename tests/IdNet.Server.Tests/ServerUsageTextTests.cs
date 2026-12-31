using System.Diagnostics;
using Xunit;

namespace IdNet.Tests;

/// <summary>The SERVER's Usage text + CLI surface after the spec #236 slim-down: the usage block documents exactly the kept
/// options (<c>--tcp --udp --data --log-level --web-port --web-totp-reset</c> plus the IDNET_* boot env; spec #461 names <c>--public-url</c> only as retired), and every
/// removed option (<c>--networks --web-host --public-ip --web-trust-proxy --flood-guard --dl --dl-dir --web-token
/// --public-downloads-url</c>) is an unknown first-arg option: exit 2 + the usage on stderr, no compatibility shim. The const is
/// file-local to Program.cs, so the binary's real -h entry point (prints Usage to stdout, exit 0) is the production path under
/// test. The <c>restore</c> subcommand's help gets its pin here too (#656): the sealed-archive decrypt step it names. The
/// client-side CliUsage texts have their own home in CliUsageTests and are not touched here.</summary>
public sealed class ServerUsageTextTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Help_Lists_Exactly_The_Kept_Options_And_The_Boot_Env()
    {
        var (exit, stdout, stderr) = await RunAsync("-h");
        Assert.Equal(0, exit);
        Assert.Equal("", stderr);

        // ASCII substrings only (LogLevelConfigTests' precedent: the console code page may mangle the em dash).
        // The kept boot options are all documented…
        Assert.Contains("--tcp PORT", stdout);
        Assert.Contains("--udp PORT", stdout);
        Assert.Contains("--data DIR", stdout);
        Assert.Contains("--log-level LEVEL", stdout);
        Assert.Contains("--web-port [PORT]", stdout); // the rename shipped (was --web)
        Assert.Contains("retired --public-url URL flag", stdout); // spec #461: named only as retired (accepted, ignored, warned)
        Assert.Contains("update from GitHub Releases", stdout);
        Assert.Contains("--web-totp-reset", stdout);
        Assert.Contains("<data>/web-token", stdout); // the persisted generated code an operator can actually read
        Assert.Contains("default warn", stdout); // the log-level default after the slim-down

        // …and the env overrides that replaced the removed flags.
        // (spec #461: IDNET_DL, IDNET_DL_DIR and IDNET_PUBLIC_URL stay named — as the retired, ignored env.)
        foreach (var env in new[] { "IDNET_TCP_PORT", "IDNET_UDP_PORT", "IDNET_DATA_DIR", "IDNET_WEB (0/1)", "IDNET_WEB_PORT", "IDNET_WEB_TOKEN", "IDNET_WEB_TRUST_PROXY", "IDNET_PUBLIC_IP", "IDNET_LOG_LEVEL", "IDNET_DL", "IDNET_DL_DIR", "IDNET_PUBLIC_URL" })
        {
            Assert.Contains(env, stdout);
        }

        // No removed flag, flag form or old env name survives in the usage text.
        foreach (var gone in new[] { "--networks", "--web-host", "--web-token", "--web-trust-proxy", "--flood-guard", "--dl ", "--dl-dir", "--public-downloads-url", "--public-ip", "IDNET_WEB_HOST", "IDNET_PUBLIC_DOWNLOADS_URL" })
        {
            Assert.DoesNotContain(gone, stdout);
        }

        // The old impossible token-retrieval advice stays gone (plan server-ux-silent-state-traps task 01).
        Assert.DoesNotContain("BEFORE any logging consumer exists", stdout);
        Assert.DoesNotContain("process environment", stdout);

        // Spec #334: the embedded node is the mesh's built-in internet exit again — always on, approval-gated, its
        // forwarding persistence owned by the installer. The pre-#189 "NOT an internet exit" claim must not survive.
        Assert.Contains("built-in internet exit", stdout);
        Assert.Contains("gateway claim", stdout);
        Assert.Contains("approves the `server` device", stdout);
        Assert.Contains("install-service", stdout);
        Assert.DoesNotContain("NOT an internet exit", stdout);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Removed_Options_Exit_2_With_The_Usage()
    {
        // Spec #236: no backward-compat shims — each slimmed-away or renamed option is an unknown option at the CLI.
        foreach (var flag in new[] { "--web", "--networks", "--web-host", "--public-ip", "--web-trust-proxy", "--flood-guard", "--dl", "--dl-dir", "--web-token", "--public-downloads-url" })
        {
            var (exit, _, stderr) = await RunAsync(flag);
            Assert.Equal(2, exit);
            Assert.Contains($"unknown option '{flag}'", stderr);
            Assert.Contains("--web-port [PORT]", stderr); // the kept surface is what the usage offers instead
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Restore_Help_Names_The_Sealed_Archive_Decrypt_Step()
    {
        // Spec #656: `idnet-server restore` consumes a plaintext .tar.gz — a sealed (.idnetenc) archive must be
        // decrypted with its passphrase first, and the restore help is where an operator on the host learns that.
        // The -h arm rides the usage-error path: exit 2, the help text on stderr (RestoreCommand.Parse's (null, Help())
        // result, printed by RestoreCommand.Run). ASCII substrings only (the help's em dash may be mangled by the
        // console code page — the class's precedent above).
        var (exit, stdout, stderr) = await RunAsync("restore", "-h");
        Assert.Equal(2, exit);
        Assert.Equal("", stdout);
        Assert.Contains("usage: idnet-server restore", stderr);
        Assert.Contains(".idnetenc", stderr);
        Assert.Contains("passphrase", stderr);
        Assert.Contains("decrypted", stderr);
    }

    private static async Task<(int Exit, string Out, string Err)> RunAsync(params string[] args)
    {
        var dll = Path.Combine(AppContext.BaseDirectory, "idnet-server.dll");
        Assert.True(File.Exists(dll), $"idnet-server.dll not found next to the tests ({dll})");

        var psi = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add(dll);
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi)!;
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); // bounded: these paths must exit immediately
        Assert.True(proc.HasExited, $"idnet-server {args[0]} did not exit");
        return (proc.ExitCode, stdout, stderr);
    }
}
