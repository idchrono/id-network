namespace IdNet.Core.Crypto;

/// <summary>One node's handshake replay table (#313): the floor — the newest accepted TAI64N stamp — plus the stamps
/// accepted inside its past window. #269's window (<see cref="Tai64N.IsAfterWithWindow"/>) lets a client whose clock
/// stepped backwards recover with a fresh, never-seen stamp below the floor; this table refuses every stamp accepted
/// before, so a recorded, already-admitted m1 cannot be replayed to evict the live session. Not thread-safe: the
/// caller serializes check-and-advance (the coordination server holds its <c>_gate</c>).</summary>
internal sealed class Tai64NReplayFloor
{
    /// <summary>Cap on the remembered in-window stamps. While it is reached, only a strictly newer stamp is admitted:
    /// an honest node accepts a few handshakes per window, so the cap only ever binds an abusive key holder.</summary>
    public const int MaxSeen = 64;

    private byte[] _floor;
    private readonly List<byte[]> _seen;

    /// <summary>The table of a node whose first accepted stamp is <paramref name="first"/>.</summary>
    public Tai64NReplayFloor(ReadOnlySpan<byte> first)
    {
        if (first.Length != Tai64N.Length)
        {
            throw new ArgumentException("TAI64N stamps are 12 bytes.", nameof(first));
        }

        _floor = first.ToArray();
        _seen = [_floor];
    }

    /// <summary>The newest accepted stamp; it never moves backwards.</summary>
    public ReadOnlySpan<byte> Floor => _floor;

    /// <summary>The remembered stamps in admission order (the floor included), as a read-only view — the
    /// persistence layer (#637, <c>ReplayFloorStore</c>) serializes it back to disk; the <see cref="MaxSeen"/>
    /// invariant cannot be broken from outside.</summary>
    public IReadOnlyList<byte[]> Seen => _seen;

    /// <summary>How many accepted stamps the table remembers (the floor included).</summary>
    public int SeenCount => _seen.Count;

    /// <summary>Restores a persisted table (#637): the floor plus the stamps remembered with it. Every stamp must be
    /// exactly 12 bytes long — structure is not validated, and an undecodable stamp degrades gracefully by design;
    /// the floor is part of the seen list by construction (a hand-edited document that left it out gets it back);
    /// the cap holds — more stamps than <see cref="MaxSeen"/> is a corrupt document, not a table to clamp (the
    /// caller's load path quarantines it).</summary>
    internal Tai64NReplayFloor(ReadOnlySpan<byte> floor, List<byte[]> seen) : this(floor)
    {
        _seen.Clear();
        foreach (var stamp in seen)
        {
            if (stamp.Length != Tai64N.Length)
            {
                throw new ArgumentException("TAI64N stamps are 12 bytes.", nameof(seen));
            }

            _seen.Add(stamp.ToArray());
        }

        if (!_seen.Exists(s => s.SequenceEqual(_floor)))
        {
            _seen.Add(_floor.ToArray()); // the floor is remembered too, as the primary constructor makes it
        }

        if (_seen.Count > MaxSeen)
        {
            throw new InvalidOperationException($"a persisted table holds {_seen.Count} stamps — over the {MaxSeen} cap.");
        }
    }

    /// <summary>Check-and-advance in one step. A stamp strictly newer than the floor is admitted and becomes the floor;
    /// the remembered stamps at or older than <c>floor − window</c> are dropped. A stamp not newer is admitted only when
    /// it lies strictly inside <c>(floor − window, floor)</c>, was never admitted before and the table is below
    /// <see cref="MaxSeen"/>; it is remembered without moving the floor. False means refused and nothing changed.</summary>
    public bool TryAdmit(ReadOnlySpan<byte> stamp, TimeSpan window)
    {
        if (Tai64N.IsAfter(stamp, _floor))
        {
            _floor = stamp.ToArray();
            if (Tai64N.TryDecode(_floor, out var floorUtc))
            {
                _seen.RemoveAll(s => Tai64N.TryDecode(s, out var utc) && floorUtc - utc >= window); // only proven out-of-window stamps go
            }

            // Room is made before the new floor is added: the cap check runs at the mutation itself, so the table
            // never exceeds MaxSeen at any point, not even transiently between the window prune and the add.
            while (_seen.Count >= MaxSeen)
            {
                _seen.Remove(Oldest()); // the cap holds; the in-window path stays closed until the window prunes the rest, and the evicted stamp leaves the window first
            }

            _seen.Add(_floor);
            return true;
        }

        if (!Tai64N.IsAfterWithWindow(stamp, _floor, window) || _seen.Count >= MaxSeen)
        {
            return false;
        }

        foreach (var seen in _seen)
        {
            if (stamp.SequenceEqual(seen))
            {
                return false; // already accepted once: a replay (stamps are public, no constant-time compare needed)
            }
        }

        _seen.Add(stamp.ToArray());
        return true;
    }

    private byte[] Oldest()
    {
        var oldest = _seen[0];
        foreach (var seen in _seen)
        {
            if (Tai64N.Compare(seen, oldest) < 0)
            {
                oldest = seen;
            }
        }

        return oldest;
    }
}
