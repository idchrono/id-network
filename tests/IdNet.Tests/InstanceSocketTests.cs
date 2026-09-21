using IdNet.Desktop;
using Xunit;

namespace IdNet.Tests;

/// <summary>Phase 5 (plan join-links): the single-instance control socket. The <c>idnet://</c> URL-scheme handler
/// spawns a SECOND process, so exactly one process may own the app: the owner binds the socket, a second process
/// carrying a URL hands it over (the owner imports — never auto-connects), and one without a URL fails with a
/// clear "already running" error. Pure Unix-socket tests in a temp dir; no TUN, no app start.</summary>
public class InstanceSocketTests
{
    private static string TempSocketPath() =>
        Path.Combine(Path.GetTempPath(), "idnet-instance-test-" + Guid.NewGuid().ToString("N"), "ctl.sock");

    [Fact]
    public async Task Second_Process_Hands_The_Url_To_The_Owner()
    {
        var path = TempSocketPath();
        using var owner = new InstanceSocket(path);
        owner.TryBind();
        Assert.True(owner.OwnsInstance);
        Assert.True(File.Exists(path)); // the owner's socket is on disk for the second process to find

        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        owner.UrlReceived += url => received.TrySetResult(url);

        InstanceSocket.SendUrl(path, "http://192.0.2.5:8787/join/AbCdef1234567890123456/config"); // what a second process does
        var url = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("http://192.0.2.5:8787/join/AbCdef1234567890123456/config", url);
    }

    [Fact]
    public void A_Live_Instance_Wins_And_The_Second_Process_Does_Not_Own()
    {
        var path = TempSocketPath();
        using var owner = new InstanceSocket(path);
        owner.TryBind();
        Assert.True(owner.OwnsInstance);

        using var second = new InstanceSocket(path); // the URL-scheme handler's spawned process
        second.TryBind();
        Assert.False(second.OwnsInstance); // -> the caller then hands the URL off, or exits "already running"
    }

    [Fact]
    public void A_Stale_Socket_From_A_Crashed_Instance_Is_Replaced()
    {
        var path = TempSocketPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, ""); // a crash left the file behind; nothing listens on it

        using var s = new InstanceSocket(path);
        s.TryBind();
        Assert.True(s.OwnsInstance); // the probe found no live listener -> the stale file was taken over
    }

    [Fact]
    public void SendUrl_Rejects_Urls_Longer_Than_The_Protocol_Allows()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            InstanceSocket.SendUrl(TempSocketPath(), new string('x', InstanceSocket.MaxUrlBytes + 1)));
        Assert.Contains("too long", ex.Message);
    }

    [Fact]
    public void SendUrl_Throws_When_No_Instance_Is_Listening()
    {
        var path = TempSocketPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // no socket file at all (fresh machine) — the hand-off must fail, not hang
        var ex = Record.Exception(() => InstanceSocket.SendUrl(path, "http://192.0.2.5:8787/join/x/config"));
        Assert.NotNull(ex);
    }

    [Fact]
    public void Dispose_Unlinks_The_Socket()
    {
        var path = TempSocketPath();
        var s = new InstanceSocket(path);
        s.TryBind();
        Assert.True(File.Exists(path));
        s.Dispose();
        Assert.False(File.Exists(path)); // clean shutdown leaves no stale file for the next start
    }
}
