using IdNet.Client;
using Xunit;

namespace IdNet.Tests;

/// <summary>The Unix half of the single-instance control channel (<see cref="UnixInstanceChannel"/>). The
/// <c>idnet://</c> URL-scheme handler spawns a SECOND process, so exactly one process may own the app: the owner
/// binds its socket, a second process carrying a URL hands it over (the owner imports — never auto-connects), and
/// one without a URL fails with a clear "already running" error. Pure Unix-socket tests in a temp dir; no TUN, no
/// app start.</summary>
public class UnixInstanceChannelTests
{
    // macOS caps AF_UNIX paths at 104 chars (sun_path) and $TMPDIR (/var/folders/<32 hex>/T/) already eats ~50 of them —
    // bind under a short base there; Windows uses named pipes and keeps the temp dir.
    private static string TempSocketPath() =>
        Path.Combine(OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp",
            "idnet-instance-test-" + Guid.NewGuid().ToString("N"), "ctl.sock");

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Second_Process_Hands_The_Url_To_The_Owner()
    {
        var path = TempSocketPath();
        using var owner = new UnixInstanceChannel(path);
        owner.TryBind();
        Assert.True(owner.OwnsInstance);
        Assert.True(File.Exists(path)); // the owner's socket is on disk for the second process to find

        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        owner.UrlReceived += url => received.TrySetResult(url);

        new UnixInstanceChannel(path).SendUrl("http://192.0.2.5:8787/join/AbCdef1234567890123456/config"); // what a second process does (a channel that only sends — no TryBind needed on this side)
        var url = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("http://192.0.2.5:8787/join/AbCdef1234567890123456/config", url);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Live_Instance_Wins_And_The_Second_Process_Does_Not_Own()
    {
        var path = TempSocketPath();
        using var owner = new UnixInstanceChannel(path);
        owner.TryBind();
        Assert.True(owner.OwnsInstance);

        using var second = new UnixInstanceChannel(path); // the URL-scheme handler's spawned process
        second.TryBind();
        Assert.False(second.OwnsInstance); // -> the caller then hands the URL off, or exits "already running"
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Stale_Socket_From_A_Crashed_Instance_Is_Replaced()
    {
        var path = TempSocketPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, ""); // a crash left the file behind; nothing listens on it

        using var s = new UnixInstanceChannel(path);
        s.TryBind();
        Assert.True(s.OwnsInstance); // the probe found no live listener -> the stale file was taken over
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void SendUrl_Rejects_Urls_Longer_Than_The_Protocol_Allows()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            new UnixInstanceChannel(TempSocketPath()).SendUrl(new string('x', InstanceChannels.MaxUrlBytes + 1)));
        Assert.Contains("too long", ex.Message);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void SendUrl_Throws_When_No_Instance_Is_Listening()
    {
        var path = TempSocketPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // no socket file at all (fresh machine) — the hand-off must fail, not hang
        var ex = Record.Exception(() => new UnixInstanceChannel(path).SendUrl("http://192.0.2.5:8787/join/x/config"));
        Assert.NotNull(ex);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Dispose_Unlinks_The_Socket()
    {
        var path = TempSocketPath();
        var s = new UnixInstanceChannel(path);
        s.TryBind();
        Assert.True(File.Exists(path));
        s.Dispose();
        Assert.False(File.Exists(path)); // clean shutdown leaves no stale file for the next start
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Create_Picks_The_Unix_Channel_On_This_Host()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // the Windows half is exercised on a Windows runner (named pipes do not exist here)
        }

        using var channel = InstanceChannels.Create();
        Assert.IsType<UnixInstanceChannel>(channel);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Bound_Socket_And_Its_Dir_Are_0700()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // mode bits are a Unix concept — the Windows channel is a named pipe
        }

        var path = TempSocketPath();
        using var owner = new UnixInstanceChannel(path);
        owner.TryBind();
        Assert.True(owner.OwnsInstance);

        const UnixFileMode privateBits = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Assert.Equal(privateBits, File.GetUnixFileMode(path)); // #211: at the umask default any local user could hand the running client an idnet:// URL
        Assert.Equal(privateBits, File.GetUnixFileMode(Path.GetDirectoryName(path)!)); // state dir 0700
    }
}
