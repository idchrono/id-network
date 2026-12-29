using System.Collections.Concurrent;
using System.Diagnostics;
using IdNet.Core.Logging;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #461 removed the server's release hosting: the <c>publish-release</c> command is an unknown command (exit 2),
/// and an existing unit that still carries the retired inputs (<c>--public-url</c>, <c>IDNET_DL</c>, <c>IDNET_DL_DIR</c>,
/// <c>IDNET_PUBLIC_URL</c>) keeps starting — one Warn per input, no update-sign key, no downloads dir.</summary>
public class ServerRetiredDownloadsCliTests
{
    private const string Marker = "generated admin code stored here"; // the token-file Warn: startup reached the web listener

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Publish_Release_Is_An_Unknown_Command_With_Exit_2()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"idnet-publish-{Guid.NewGuid():N}");

        var (exit, _, stderr) = await LogLevelConfigTests.RunToExit("idnet-server.dll", ["publish-release", dir]);

        Assert.Equal(2, exit);
        Assert.Contains("unknown command 'publish-release'", stderr);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Server_Help_Names_No_Release_Hosting()
    {
        var (exit, stdout, _) = await LogLevelConfigTests.RunToExit("idnet-server.dll", ["--help"]);

        Assert.Equal(0, exit);
        Assert.DoesNotContain("publish-release", stdout);
        Assert.DoesNotContain("--dl-dir", stdout);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_Retired_Downloads_Inputs_Start_Normally_With_One_Warn_Each()
    {
        var data = Path.Combine(Path.GetTempPath(), $"idnet-retired-dl-{Guid.NewGuid():N}");
        var dlDir = Path.Combine(Path.GetTempPath(), $"idnet-retired-dl-dir-{Guid.NewGuid():N}");
        var path = Path.Combine(AppContext.BaseDirectory, "idnet-server.dll");
        Assert.True(File.Exists(path), $"idnet-server.dll not found next to the tests ({path})");

        var psi = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add(path);
        foreach (var arg in new[] { "--data", data, "--tcp", "0", "--udp", "0", "--web-port", "0", "--public-url", "https://x.example/downloads/" })
        {
            psi.ArgumentList.Add(arg);
        }

        foreach (var name in new[] { "IDNET_WEB", "IDNET_WEB_PORT", "IDNET_WEB_TOKEN", "IDNET_DL_PORT", IdNetLogging.LevelEnvVar })
        {
            psi.Environment.Remove(name);
        }

        psi.Environment["IDNET_DL"] = "1";
        psi.Environment["IDNET_DL_DIR"] = dlDir;
        psi.Environment["IDNET_PUBLIC_URL"] = "https://x.example/downloads/";

        var lines = new ConcurrentQueue<string>();
        var reached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var proc = Process.Start(psi)!;
        void Mirror(object? sender, DataReceivedEventArgs e)
        {
            if (e.Data is null)
            {
                return;
            }

            lines.Enqueue(e.Data);
            if (e.Data.Contains(Marker, StringComparison.Ordinal))
            {
                reached.TrySetResult(true);
            }
        }

        proc.OutputDataReceived += Mirror;
        proc.ErrorDataReceived += Mirror;
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        try
        {
            var completed = await Task.WhenAny(reached.Task, Task.Delay(TimeSpan.FromSeconds(60)));
            Assert.True(ReferenceEquals(completed, reached.Task), "server did not start within 60s:\n" + string.Join('\n', lines));
            Assert.False(proc.HasExited, "the server must keep running with the retired inputs set");
        }
        finally
        {
            try { if (!proc.HasExited) { proc.Kill(entireProcessTree: true); } } catch { /* already gone */ }
            try { await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch { /* killed anyway */ }
        }

        var output = lines.ToArray();
        foreach (var legacy in new[] { "--public-url", "IDNET_DL", "IDNET_DL_DIR", "IDNET_PUBLIC_URL" })
        {
            var warns = output.Where(l => l.Contains($"{legacy} is ignored", StringComparison.Ordinal)).ToList();
            Assert.True(warns.Count == 1, $"expected exactly one Warn for {legacy}:\n" + string.Join('\n', output));
            Assert.Contains("the server no longer hosts client downloads", warns[0], StringComparison.Ordinal); // ASCII parts: the console code page may mangle the dash
            Assert.Contains("clients update from GitHub Releases", warns[0], StringComparison.Ordinal);
        }

        Assert.False(File.Exists(Path.Combine(data, "update-sign-key.json")), "no update-sign key may be generated");
        Assert.False(Directory.Exists(dlDir), "no downloads dir may be created");
        Assert.False(Directory.Exists(Path.Combine(data, "downloads")), "no downloads dir may be created under the data dir");
        try { Directory.Delete(data, recursive: true); } catch { /* best effort */ }
    }
}
