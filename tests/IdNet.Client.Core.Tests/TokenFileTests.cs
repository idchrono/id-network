using IdNet.Client;
using IdNet.Client.App;
using Xunit;

namespace IdNet.Tests;

/// <summary>plan windows-client-real-service: the service's web-token file. The DECISION (persist only an
/// auto-generated token of a STARTED web ui; --web off, a user-supplied token or a failed start clear a stale file
/// instead — a lingering file would name a token that no longer works) is pure and tested here, as are the
/// best-effort write/clear mechanics behind it. Hosting the web plane itself (ClientHost.RunAsync) is
/// deployment-time: the test process cannot redirect the client's state dir away from the real user profile
/// (cf. ShutdownGuardTests).</summary>
public class TokenFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"idnet-token-file-{Guid.NewGuid():N}");

    public TokenFileTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    // ---- the decision (pure) ----------------------------------------------------------------------------

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(true, false, true, ClientHost.TokenFileAction.Clear)]   // --web off
    [InlineData(true, true, false, ClientHost.TokenFileAction.Clear)]   // --web off, whatever the token provenance
    [InlineData(false, true, true, ClientHost.TokenFileAction.Clear)]   // user-supplied token: the operator already knows it
    [InlineData(false, true, false, ClientHost.TokenFileAction.Clear)]  // user-supplied token + web start failed
    [InlineData(false, false, false, ClientHost.TokenFileAction.Clear)] // auto token + web start failed: this run's token is dead
    [InlineData(false, false, true, ClientHost.TokenFileAction.Write)]  // auto token + running web ui: persist for the service's operator
    public void The_Decision_Matrix_Matches_The_Plan(bool webOff, bool userSuppliedToken, bool webStarted, ClientHost.TokenFileAction expected) =>
        Assert.Equal(expected, ClientHost.TokenFileActionFor(webOff, userSuppliedToken, webStarted));

    // ---- the mechanics (best-effort by contract, failures logged not thrown) -----------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Write_Puts_Url_Then_Token_On_Separate_Lines()
    {
        var path = Path.Combine(_dir, "web-token.txt");

        ClientHost.WriteTokenFile(path, "http://127.0.0.1:8788", "0123456789abcdef");

        Assert.Equal("http://127.0.0.1:8788\n0123456789abcdef", File.ReadAllText(path));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Write_Failure_Is_Swallowed_And_Logged()
    {
        var path = Path.Combine(_dir, new string(Path.GetInvalidFileNameChars())); // can never be created

        ClientHost.WriteTokenFile(path, "http://127.0.0.1:8788", "tok"); // must not throw

        Assert.False(File.Exists(path));
        Assert.Contains("web token file not written", AppLog.Snapshot());
        Assert.Contains(AppLog.Entries(), e => e.Message.StartsWith("web token file not written", StringComparison.Ordinal) && e.Level == IdNet.Core.Logging.LogLevel.Warn);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Clear_Removes_A_Stale_File()
    {
        var path = Path.Combine(_dir, "web-token.txt");
        File.WriteAllText(path, "http://127.0.0.1:8788\nstale-token");

        ClientHost.DeleteTokenFile(path);

        Assert.False(File.Exists(path));
        Assert.Contains("stale web token file removed", AppLog.Snapshot());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Clear_An_Absent_File_Is_A_Quiet_No_Op()
    {
        var path = Path.Combine(_dir, "absent.txt");

        ClientHost.DeleteTokenFile(path); // must not throw

        Assert.False(File.Exists(path));                // still absent — the no-op left nothing behind
        Assert.DoesNotContain(path, AppLog.Snapshot()); // quiet — no removed/not-removed line was logged for it
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Clear_Failure_Is_Swallowed_And_Logged()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // the throw-on-delete trick (read-only attribute) is Windows-only; the catch block itself is one shared line, and its failure logging is exercised here in the Windows sandbox
        }

        var path = Path.Combine(_dir, "web-token.txt");
        File.WriteAllText(path, "stale");
        File.SetAttributes(path, FileAttributes.ReadOnly); // File.Delete throws UnauthorizedAccessException on a read-only file
        try
        {
            ClientHost.DeleteTokenFile(path); // must not throw (best-effort by contract)

            Assert.True(File.Exists(path)); // the stale file survived — the failure was logged, never fatal
            Assert.Contains("stale web token file not removed", AppLog.Snapshot());
            Assert.Contains(AppLog.Entries(), e => e.Message.StartsWith("stale web token file not removed", StringComparison.Ordinal) && e.Level == IdNet.Core.Logging.LogLevel.Warn);
        }
        finally { File.SetAttributes(path, FileAttributes.Normal); } // the temp-dir cleanup must be able to delete it again
    }
}
