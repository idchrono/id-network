using System.Buffers.Binary;
using System.Collections.Concurrent;
using IdNet.Core.Crypto;
using System.Security.Cryptography;
using Xunit;

namespace IdNet.Tests;

public class StealthConcurrencyTests
{
    [Fact]
    public void StealthBox_Survives_Concurrent_Seal_And_Open()
    {
        // Regression: one StealthBox is shared by the UDP send path (Seal) and the receive loop (TryOpen).
        // Racing those on the shared OpenSSL-backed ChaCha20Poly1305 corrupted the cipher state and segfaulted
        // the process (SIGSEGV in EVP_EncryptUpdate) as soon as tunnel traffic overlapped with frame parsing.
        var key = new byte[32];
        RandomNumberGenerator.Fill(key);
        using var box = new StealthBox(key);
        const int threads = 8;
        const int iterations = 2000;
        var failures = 0;
        Parallel.For(0, threads, t =>
        {
            var pt = new byte[64 + t];
            for (int i = 0; i < iterations; i++)
            {
                RandomNumberGenerator.Fill(pt);
                var sealedBox = box.Seal(pt, 32);
                if (box.TryOpen(sealedBox, out var back) && back.AsSpan().SequenceEqual(pt))
                {
                    continue;
                }

                Interlocked.Increment(ref failures); // wrong payload or tag failure = corrupted cipher state
            }
        });
        Assert.Equal(0, failures);
    }

    [Fact]
    public void CipherState_Counters_Are_Unique_Under_Concurrent_Seal()
    {
        // Regression: Seal() ran from several send paths at once (TUN data, keepalive probes, queue flush) and the
        // plain counter++ let two frames take the same counter — a repeated ChaCha20-Poly1305 nonce under a fixed
        // key, which breaks AEAD security for the whole session direction.
        var key = new byte[32];
        RandomNumberGenerator.Fill(key);
        var state = new CipherState(key);
        const int threads = 8;
        const int perThread = 500;
        var counters = new ConcurrentBag<ulong>();
        Parallel.For(0, threads, _ =>
        {
            for (int i = 0; i < perThread; i++)
            {
                var frame = state.Seal(new byte[] { 1, 2, 3 });
                counters.Add(BinaryPrimitives.ReadUInt64BigEndian(frame.AsSpan(0, 8)));
            }
        });
        Assert.Equal(threads * perThread, counters.Distinct().Count());
    }
}
