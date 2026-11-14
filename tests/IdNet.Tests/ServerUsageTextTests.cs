using System.Diagnostics;
using Xunit;

namespace IdNet.Tests;

/// <summary>The SERVER's Usage text (plan server-ux-silent-state-traps task 01): the --web-token block must name the real
/// retrieval path — a generated code is never printed and is persisted to <data>/web-token, which --web-token / IDNET_WEB_TOKEN
/// override — instead of the old impossible advice ("read the generated one from the process environment/startup … BEFORE any
/// logging consumer exists"), which the masking decision made unreachable. The const is file-local to Program.cs, so the binary's
/// real -h entry point (prints Usage to stdout, exit 0) is the production path under test. The client-side CliUsage texts have
/// their own home in CliUsageTests and are not touched here.</summary>
public sealed class ServerUsageTextTests
{
    [Fact]
    public async Task Help_Names_The_Token_File_Instead_Of_The_Impossible_Startup_Advice()
    {
        var dll = Path.Combine(AppContext.BaseDirectory, "idnet-server.dll");
        Assert.True(File.Exists(dll), $"idnet-server.dll not found next to the tests ({dll})");

        var psi = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add(dll);
        psi.ArgumentList.Add("-h");
        using var proc = Process.Start(psi)!;
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); // bounded: -h must exit immediately
        Assert.True(proc.HasExited, "idnet-server -h did not exit");
        Assert.Equal(0, proc.ExitCode);

        // ASCII substrings only (LogLevelConfigTests' precedent: the console code page may mangle the em dash).
        Assert.Contains("--web [PORT]", stdout); // the block under test shipped
        Assert.Contains("--web-host HOST", stdout); // the admin bind opt-in is documented next to --web
        Assert.DoesNotContain("BEFORE any logging consumer exists", stdout); // the unreachable advice is gone…
        Assert.DoesNotContain("process environment", stdout); // …together with its "read it from startup" premise
        Assert.Contains("<data>/web-token", stdout); // …replaced by the persisted generated code an operator can actually read
        Assert.Equal("", stderr);
    }
}
