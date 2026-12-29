using System.Diagnostics;
using System.Runtime.InteropServices;
using IdNet.Core.Tun;

namespace IdNet.Tests;

/// <summary>Spec #408: a <c>close()</c> from another thread does not abort a <c>read()</c> already blocked on the
/// descriptor on Linux — the parked call keeps the open file (and so the TUN device) alive. <see cref="LinuxTun"/> polls
/// its descriptor next to a wake eventfd, and <see cref="LinuxTun.Dispose"/> wakes and joins the reader before it closes.
/// Driven over a pipe through the internal test constructor: the read end stands in for the device, the write end is the
/// far side — a write to it fails with <c>EPIPE</c> once nothing holds the read end any more (the .NET runtime ignores
/// SIGPIPE, so the write returns -1 instead of killing the test host). Linux-only; elsewhere every test returns early.</summary>
public sealed class LinuxTunDisposeTests
{
    private const int OCloExec = 0x80000; // octal 02000000
    private const int Epipe = 32;
    private static readonly TimeSpan ReaderBound = TimeSpan.FromSeconds(2);
    private static readonly byte[] Packet = new byte[20];

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Dispose_Wakes_A_Parked_Reader_And_Releases_The_Device()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var (readFd, writeFd) = Pipe();
        try
        {
            var tun = new LinuxTun(readFd, "idnet-test");
            var delivered = 0;
            var run = tun.RunAsync((_, _, _) => { Interlocked.Increment(ref delivered); return ValueTask.CompletedTask; }, CancellationToken.None);
            await Task.Delay(200); // let the reader park on the idle descriptor

            var deadline = Task.Delay(ReaderBound);
            tun.Dispose();

            Assert.Same(run, await Task.WhenAny(run, deadline)); // the parked reader was woken, not left behind
            await run;
            AssertFarEndIsReleased(writeFd);                      // nothing holds the "device" any more
            Assert.Equal(0, Volatile.Read(ref delivered));
        }
        finally
        {
            close(writeFd);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Cancellation_Wakes_The_Reader_And_Leaves_Closing_To_Dispose()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var (readFd, writeFd) = Pipe();
        try
        {
            var tun = new LinuxTun(readFd, "idnet-test");
            var delivered = 0;
            using var cts = new CancellationTokenSource();
            var run = tun.RunAsync((_, _, _) => { Interlocked.Increment(ref delivered); return ValueTask.CompletedTask; }, cts.Token);
            await Task.Delay(200);

            var deadline = Task.Delay(ReaderBound);
            cts.Cancel();

            Assert.Same(run, await Task.WhenAny(run, deadline));
            await run;
            Assert.Equal(Packet.Length, (int)write(writeFd, Packet, (nuint)Packet.Length)); // still open: cancellation does not close
            Assert.Equal(0, Volatile.Read(ref delivered));                                   // …and the reader is gone

            tun.Dispose();
            AssertFarEndIsReleased(writeFd);
        }
        finally
        {
            close(writeFd);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Hung_Up_Device_Ends_The_Reader()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var (readFd, writeFd) = Pipe();
        var tun = new LinuxTun(readFd, "idnet-test");
        try
        {
            var run = tun.RunAsync((_, _, _) => ValueTask.CompletedTask, CancellationToken.None);
            await Task.Delay(200);

            close(writeFd); // the far end goes away, as for a device deleted with `ip link del`

            Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10))));
            await run;
        }
        finally
        {
            tun.Dispose();
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Dispose_On_The_Reader_Thread_Does_Not_Join_Itself()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var (readFd, writeFd) = Pipe();
        try
        {
            var tun = new LinuxTun(readFd, "idnet-test");
            var calls = 0;
            var disposeTook = TimeSpan.MaxValue;
            var run = tun.RunAsync((_, _, _) =>
            {
                Interlocked.Increment(ref calls);
                var sw = Stopwatch.StartNew();
                tun.Dispose();
                disposeTook = sw.Elapsed;
                return ValueTask.CompletedTask;
            }, CancellationToken.None);

            Assert.Equal(Packet.Length, (int)write(writeFd, Packet, (nuint)Packet.Length));

            Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10))));
            await run;
            Assert.Equal(1, Volatile.Read(ref calls));
            Assert.True(disposeTook < TimeSpan.FromSeconds(1), $"Dispose on the reader thread took {disposeTook} — it waited for itself");
            AssertFarEndIsReleased(writeFd);
        }
        finally
        {
            close(writeFd);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Dispose_Returns_After_The_Join_Timeout_And_The_Device_Closes_When_The_Reader_Returns()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var (readFd, writeFd) = Pipe();
        var inCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? busyDiag = null;
        var tun = new LinuxTun(readFd, "idnet-test", line => busyDiag = line);
        try
        {
            var run = tun.RunAsync((_, _, _) =>
            {
                inCallback.TrySetResult();
                releaseCallback.Task.GetAwaiter().GetResult(); // park the callback past the 2 s join timeout, as a stuck one would
                return ValueTask.CompletedTask;
            }, CancellationToken.None);

            Assert.Equal(Packet.Length, (int)write(writeFd, Packet, (nuint)Packet.Length));
            await inCallback.Task; // the reader is now stuck inside onPacket, nowhere near poll

            TimeSpan disposeTook = TimeSpan.MaxValue;
            var dispose = Task.Run(() =>
            {
                var sw = Stopwatch.StartNew();
                tun.Dispose();
                disposeTook = sw.Elapsed;
            });

            Assert.Same(dispose, await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(10)))); // gives up, no deadlock
            Assert.True(disposeTook >= TimeSpan.FromSeconds(1.9), $"Dispose returned after {disposeTook} — expected the 2 s join timeout");
            Assert.Contains("reader still busy", busyDiag); // the give-up path's diag line

            releaseCallback.SetResult(); // the stuck callback returns; the reader closes the device on its way out

            Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10))));
            await run;
            AssertFarEndIsReleased(writeFd); // nothing holds the "device" any more
        }
        finally
        {
            releaseCallback.TrySetResult(); // a failed assert must not leave the reader parked
            close(writeFd);
        }
    }

    private static void AssertFarEndIsReleased(int writeFd)
    {
        Assert.Equal(-1, (int)write(writeFd, Packet, (nuint)Packet.Length));
        Assert.Equal(Epipe, Marshal.GetLastPInvokeError());
    }

    private static (int ReadFd, int WriteFd) Pipe()
    {
        var fds = new int[2];
        Assert.Equal(0, pipe2(fds, OCloExec));
        return (fds[0], fds[1]);
    }

    [DllImport("libc", SetLastError = true)] private static extern int pipe2([Out] int[] fds, int flags);
    [DllImport("libc", SetLastError = true)] private static extern nint write(int fd, byte[] buf, nuint count);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
}
