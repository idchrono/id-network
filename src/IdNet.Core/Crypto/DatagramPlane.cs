namespace IdNet.Core.Crypto;

/// <summary>Both directions of one datagram plane (UDP or data-link) of a client ↔ server session, rekeyable in place
/// (plan per-client-keys "Rekey"). <see cref="Tx"/> seals what this side sends, <see cref="TryOpen"/> opens what it
/// receives — each a <see cref="SessionCipher"/> in window mode. A rekey swaps the send cipher atomically (a seal already
/// running finishes under the old key; the peer still accepts that key for the grace period) and installs a new receive
/// cipher while the previous ones keep opening datagrams for their grace period, so packets sealed just before the peer's
/// switch, or still in flight, are not lost. The grace is HONORED per generation (#631): every receive key installed
/// within the last <c>grace</c> keeps opening — a rekey cadence faster than the grace no longer shortens it to one
/// interval (the old one-previous-generation retention did exactly that, and a frame delayed past a single interval
/// died even inside the grace). Retention is bounded by <see cref="MaxReceiveGenerations"/>: over the cap the oldest
/// generation is evicted early — frames sealed under it then fail to open (counted at the drop stage), which bounds
/// both memory and the worst-case open work per datagram. Only generations, never packets, are retained. Thread-safe:
/// the send paths and the receive loops share one instance; replaced ciphers are not disposed (a seal or open may still
/// be running on them).</summary>
public sealed class DatagramPlane
{
    /// <summary>One installed receive generation: its cipher and when it stops being accepted
    /// (<see cref="Environment.TickCount64"/> milliseconds; <see cref="long.MaxValue"/> is "never" — the current
    /// generation, which stays open until it is superseded). Immutable; the list is swapped whole.</summary>
    private sealed record ReceiveEntry(SessionCipher Cipher, long UntilMs);

    /// <summary>The hard cap on retained receive generations (#631): the grace window's worth of rekeys at the fastest
    /// sane cadence (10 s grace / 64 ≈ one rekey every 156 ms). A cadence faster than that evicts the oldest generation
    /// before its grace ends — frames sealed under it then fail to open, counted at the drop stage — and the cap also
    /// bounds the worst-case AEAD opens one unopenable datagram can force (one per retained generation).</summary>
    public const int MaxReceiveGenerations = 64;

    private readonly object _rekeyGate = new();
    private volatile SessionCipher _tx;
    private volatile ReceiveEntry[] _rx = []; // newest first: the current generation, then every prior still inside its grace

    /// <param name="keys">This side's send / receive key pair of the plane.</param>
    public DatagramPlane(SessionKeyPair keys)
    {
        _tx = SessionCipher.ForDatagrams(keys.Send);
        _rx = [new ReceiveEntry(SessionCipher.ForDatagrams(keys.Recv), long.MaxValue)];
    }

    /// <summary>The current send cipher (next seq, padding 0..32).</summary>
    public SessionCipher Tx => _tx;

    /// <summary>The current receive cipher only (no grace fallback) — for the data-link opening frames, which are always
    /// sealed under the newest keys.</summary>
    public SessionCipher Rx => _rx[0].Cipher;

    /// <summary>Open a datagram under the current receive key, else under any prior generation still inside its grace
    /// period (newest first — an honest frame is the current key or the one before it). False on a bad tag, a replay or
    /// an expired key.</summary>
    public bool TryOpen(ReadOnlySpan<byte> sealedDatagram, out byte[] payload)
    {
        var now = Environment.TickCount64;
        foreach (var entry in _rx) // one volatile read of the whole list; the entries are immutable
        {
            if (now >= entry.UntilMs)
            {
                continue; // expired generation — pruned on the next install
            }

            if (entry.Cipher.TryOpen(sealedDatagram, out payload))
            {
                return true;
            }
        }

        payload = [];
        return false;
    }

    /// <summary>Make <paramref name="key"/> the current receive key; the replaced one (and every older generation still
    /// inside its grace) stays valid until its own deadline — <paramref name="grace"/> from now for the replaced one
    /// (#631: the grace is per generation, so a fast rekey cadence no longer shortens it).</summary>
    public void InstallReceiveKey(byte[] key, TimeSpan grace)
    {
        var now = Environment.TickCount64;
        var deadline = now + (long)grace.TotalMilliseconds;
        lock (_rekeyGate)
        {
            var next = new ReceiveEntry[unchecked(_rx.Length + 1)];
            next[0] = new ReceiveEntry(SessionCipher.ForDatagrams(key), long.MaxValue);
            for (var i = 0; i < _rx.Length; i++)
            {
                // The generation being replaced gets its grace from NOW; the deeper ones keep the deadline they earned
                // when they were replaced (they were installed earlier, so they expire earlier — oldest first).
                next[i + 1] = i == 0 ? _rx[0] with { UntilMs = deadline } : _rx[i];
            }

            _rx = Trim(next, now);
        }
    }

    /// <summary>Drop the expired generations and the oldest past <see cref="MaxReceiveGenerations"/> (the cap's bound:
    /// memory and the worst-case open work per datagram). Caller holds <see cref="_rekeyGate"/>.</summary>
    private static ReceiveEntry[] Trim(ReceiveEntry[] generations, long now)
    {
        var keep = generations.Length;
        while (keep > 0 && generations[keep - 1].UntilMs <= now)
        {
            keep--; // expired (never the current one — its UntilMs is long.MaxValue)
        }

        if (keep > MaxReceiveGenerations)
        {
            keep = MaxReceiveGenerations; // over the cap: the oldest generations go first
        }

        return keep == generations.Length ? generations : generations.AsSpan(0, keep).ToArray();
    }

    /// <summary>Seal everything from now on under <paramref name="key"/> (seq restarts at 0).</summary>
    public void SwitchSendKey(byte[] key) => _tx = SessionCipher.ForDatagrams(key);

    /// <summary>Both at once: install the new receive key (previous ones in grace) and switch the send key.</summary>
    public void Rekey(SessionKeyPair keys, TimeSpan grace)
    {
        InstallReceiveKey(keys.Recv, grace);
        SwitchSendKey(keys.Send);
    }
}
