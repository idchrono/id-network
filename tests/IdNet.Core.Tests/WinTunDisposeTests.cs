using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using IdNet.Core.Tun;

namespace IdNet.Tests;

/// <summary>Spec #321 item 10: <see cref="WinTun.Dispose"/> ends the Wintun session, which frees the ring the reader and
/// <see cref="WinTun.Write"/> work in — a call still inside it (or one starting after) is a native access violation that
/// kills the process. Driven through a fake <see cref="IWintunSys"/>, so it runs on any OS with no driver.</summary>
public sealed class WinTunDisposeTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Once_Dispose_Returns_No_Wintun_Call_Is_Running_And_None_Can_Start()
    {
        var packet = new byte[20];
        for (var round = 0; round < 200; round++)
        {
            var fake = new FakeWintun();
            var tun = new WinTun(fake, FakeWintun.Adapter, FakeWintun.Session, FakeWintun.ReadWait);
            var reader = tun.RunAsync((_, _, _) => ValueTask.CompletedTask, CancellationToken.None);
            using var go = new ManualResetEventSlim();
            var writers = Enumerable.Range(0, 4).Select(_ => Task.Factory.StartNew(() =>
            {
                go.Wait();
                try
                {
                    while (true)
                    {
                        tun.Write(packet);
                    }
                }
                catch (ObjectDisposedException)
                {
                    // the writer's exit: the device is gone
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();

            go.Set();
            Thread.SpinWait(round * 37 % 4000); // move the Dispose across the read/write interleaving from round to round
            tun.Dispose();

            var callsAtReturn = fake.Calls;
            Assert.Equal(0, fake.InFlight);                         // nothing still running in the ring…
            Assert.True(fake.Ended);
            Assert.True(fake.AdapterClosed);
            await Task.WhenAll(writers).WaitAsync(TimeSpan.FromSeconds(10));
            await reader.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Empty(fake.Violations);
            Assert.Equal(callsAtReturn, fake.Calls);                // …and nothing started after Dispose returned
            Assert.Throws<ObjectDisposedException>(() => tun.Write(packet));
        }
    }

    /// <summary>A Wintun session in memory: the ring slot is a pinned managed buffer (it outlives every thread that may
    /// still hold the fake), every call counts as in flight while it runs, and any call that overlaps or follows
    /// <c>WintunEndSession</c> is recorded as the use-after-free it would be on the real driver.</summary>
    private sealed class FakeWintun : IWintunSys
    {
        public static readonly IntPtr Adapter = 0xADA, Session = 0x5E55, ReadWait = 0xE7E;
        private const int ErrorNoMoreItems = 259;
        private const uint WaitTimeout = 0x102;

        private readonly byte[] _ring = GC.AllocateArray<byte>(2048, pinned: true);
        private int _inFlight, _calls, _ended, _adapterClosed, _receives;

        public ConcurrentQueue<string> Violations { get; } = new();

        public int InFlight => Volatile.Read(ref _inFlight);

        public int Calls => Volatile.Read(ref _calls);

        public bool Ended => Volatile.Read(ref _ended) == 1;

        public bool AdapterClosed => Volatile.Read(ref _adapterClosed) == 1;

        private IntPtr Slot => Marshal.UnsafeAddrOfPinnedArrayElement(_ring, 0);

        private void Enter(string call)
        {
            Interlocked.Increment(ref _calls);
            Interlocked.Increment(ref _inFlight);
            if (Volatile.Read(ref _ended) == 1)
            {
                Violations.Enqueue($"{call} after WintunEndSession");
            }

            Thread.SpinWait(20); // a call takes time: widen the window a racing Dispose has to hit
        }

        private void Exit() => Interlocked.Decrement(ref _inFlight);

        public IntPtr ReceivePacket(IntPtr session, out uint packetSize)
        {
            Enter(nameof(ReceivePacket));
            try
            {
                if (Interlocked.Increment(ref _receives) % 2 == 0)
                {
                    Marshal.SetLastPInvokeError(ErrorNoMoreItems); // ring empty: the reader waits on the read event
                    packetSize = 0;
                    return IntPtr.Zero;
                }

                packetSize = 20;
                return Slot;
            }
            finally
            {
                Exit();
            }
        }

        public void ReleaseReceivePacket(IntPtr session, IntPtr packet)
        {
            Enter(nameof(ReleaseReceivePacket));
            Exit();
        }

        public IntPtr AllocateSendPacket(IntPtr session, uint packetSize)
        {
            Enter(nameof(AllocateSendPacket));
            Exit();
            return Slot;
        }

        public void SendPacket(IntPtr session, IntPtr packet)
        {
            Enter(nameof(SendPacket));
            Exit();
        }

        public uint WaitForSingleObject(IntPtr handle, uint milliseconds)
        {
            Enter(nameof(WaitForSingleObject)); // the read event is owned by the session: gone with it
            Thread.Yield();
            Exit();
            return WaitTimeout;
        }

        public bool SetEvent(IntPtr handle)
        {
            Enter(nameof(SetEvent));
            Exit();
            return true;
        }

        public void EndSession(IntPtr session)
        {
            Interlocked.Exchange(ref _ended, 1); // full fence: a call entering after this sees it, one entered before is in flight
            if (InFlight is var running and not 0)
            {
                Violations.Enqueue($"WintunEndSession while {running} call(s) in flight");
            }
        }

        public void CloseAdapter(IntPtr adapter) => Interlocked.Exchange(ref _adapterClosed, 1);
    }
}
