using System.Buffers.Binary;

namespace IdNet.Core.Crypto;

/// <summary>12-byte TAI64N timestamps (8-byte big-endian TAI64 seconds label ‖ 4-byte big-endian nanoseconds), as
/// carried in the session handshake's first message so the server can reject a replayed m1 (plan #17 admission:
/// accept only <c>ts &gt; lastTs[client]</c>). The seconds label follows WireGuard: <c>2^62 + 10 + unix seconds</c>.
/// Big-endian encoding makes byte-wise comparison chronological, so <see cref="Compare"/> needs no decoding.</summary>
public static class Tai64N
{
    public const int Length = 12;

    private const ulong Base = 0x400000000000000aUL; // 2^62 + 10 (TAI-UTC offset at the Unix epoch, as WireGuard)
    private const long NanosPerTick = 100;

    private static long _lastTicks; // UTC ticks of the last Now() — keeps Now() strictly increasing in-process

    /// <summary>The current time, strictly increasing across calls in this process (two calls within the clock's
    /// resolution still yield different, ordered stamps — back-to-back handshakes must not look like replays).</summary>
    public static byte[] Now()
    {
        var now = DateTime.UtcNow.Ticks;
        while (true)
        {
            var last = Interlocked.Read(ref _lastTicks);
            var next = now > last ? now : last + 1;
            if (Interlocked.CompareExchange(ref _lastTicks, next, last) == last)
            {
                return Encode(new DateTime(next, DateTimeKind.Utc));
            }
        }
    }

    /// <summary>Encode a point in time (converted to UTC; must not precede the Unix epoch).</summary>
    public static byte[] Encode(DateTime time)
    {
        var utc = time.Kind == DateTimeKind.Local ? time.ToUniversalTime() : time;
        var sinceEpoch = utc.Ticks - DateTime.UnixEpoch.Ticks;
        if (sinceEpoch < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(time), "TAI64N timestamps start at the Unix epoch.");
        }

        var stamp = new byte[Length];
        BinaryPrimitives.WriteUInt64BigEndian(stamp, Base + (ulong)(sinceEpoch / TimeSpan.TicksPerSecond));
        BinaryPrimitives.WriteUInt32BigEndian(stamp.AsSpan(8), (uint)(sinceEpoch % TimeSpan.TicksPerSecond * NanosPerTick));
        return stamp;
    }

    /// <summary>Decode a stamp to a UTC <see cref="DateTime"/> (nanoseconds truncated to 100 ns ticks); false when
    /// the length, the seconds label or the nanoseconds field is out of range.</summary>
    public static bool TryDecode(ReadOnlySpan<byte> stamp, out DateTime utc)
    {
        utc = default;
        if (stamp.Length != Length)
        {
            return false;
        }

        var label = BinaryPrimitives.ReadUInt64BigEndian(stamp);
        var nanos = BinaryPrimitives.ReadUInt32BigEndian(stamp[8..]);
        if (label < Base || nanos >= 1_000_000_000)
        {
            return false;
        }

        var seconds = label - Base;
        var maxSeconds = (ulong)((DateTime.MaxValue.Ticks - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerSecond);
        if (seconds > maxSeconds)
        {
            return false;
        }

        var ticks = DateTime.UnixEpoch.Ticks + (long)seconds * TimeSpan.TicksPerSecond + nanos / NanosPerTick;
        if (ticks > DateTime.MaxValue.Ticks)
        {
            return false;
        }

        utc = new DateTime(ticks, DateTimeKind.Utc);
        return true;
    }

    /// <summary>Chronological order of two 12-byte stamps: negative when <paramref name="a"/> is earlier, zero when
    /// equal, positive when later.</summary>
    public static int Compare(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        if (a.Length != Length || b.Length != Length)
        {
            throw new ArgumentException("TAI64N stamps are 12 bytes.");
        }

        return a.SequenceCompareTo(b);
    }

    /// <summary>True when <paramref name="candidate"/> is strictly later than <paramref name="last"/> (the replay rule).</summary>
    public static bool IsAfter(ReadOnlySpan<byte> candidate, ReadOnlySpan<byte> last) => Compare(candidate, last) > 0;

    /// <summary>Windowed replay-floor comparison (#269): true when <paramref name="candidate"/> is strictly newer than
    /// <paramref name="floor"/> — the plain replay rule — or lies strictly inside the past window
    /// <c>(floor − window, floor)</c>. A client whose clock stepped backwards below the floor (VM snapshot revert, NTP
    /// step) recovers on its own instead of having every handshake refused until the <em>server</em> restarts. A stamp
    /// equal to the floor stays a replay and a stamp at or older than <c>floor − window</c> stays refused — replay
    /// strictness above the window is unchanged; the window's size deliberately matches <see cref="MaxFutureSkew"/>,
    /// the future bound. Undecodable stamps fall back to the strict rule. Callers clamp the floor on acceptance to
    /// <c>max(floor, candidate)</c> — this window never rewinds it.</summary>
    public static bool IsAfterWithWindow(ReadOnlySpan<byte> candidate, ReadOnlySpan<byte> floor, TimeSpan window)
    {
        var cmp = Compare(candidate, floor);
        if (cmp == 0)
        {
            return false; // byte-identical replay — refused inside the window too (#269 AC 3)
        }

        if (cmp > 0)
        {
            return true;
        }

        return TryDecode(candidate, out var c) && TryDecode(floor, out var f) && f - c < window;
    }

    /// <summary>Admission bound (#212): a stamp more than this ahead of the server clock is refused, never accepted.
    /// TryDecode bounds the stamp's shape, not its sanity — a year-9999 stamp would otherwise pass the replay floor test
    /// and raise the node's floor into the future, after which every honest stamp looks stale: a permanent self-DoS
    /// (the floor table persists to <c>&lt;data&gt;/replay-floor.json</c>; a server restart does not release it — only
    /// losing or quarantining the file does, and a crash loses only the stamps accepted since the last flush). The
    /// window absorbs slightly fast client clocks without letting one lock itself out.</summary>
    public static readonly TimeSpan MaxFutureSkew = TimeSpan.FromMinutes(5);

    /// <summary>True when the stamp decodes and is not more than <see cref="MaxFutureSkew"/> ahead of
    /// <paramref name="nowUtc"/> (UTC). Applied at both admission points (register and rekey) before the floor test;
    /// an insane stamp is refused and never stored, so the floor only ever advances to accepted, sane values.</summary>
    public static bool IsSane(ReadOnlySpan<byte> stamp, DateTime nowUtc)
        => TryDecode(stamp, out var utc) && utc - nowUtc <= MaxFutureSkew;
}
