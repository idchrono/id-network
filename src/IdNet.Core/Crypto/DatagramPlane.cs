namespace IdNet.Core.Crypto;

/// <summary>Both directions of one datagram plane (UDP or data-link) of a client ↔ server session, rekeyable in place
/// (plan per-client-keys "Rekey"). <see cref="Tx"/> seals what this side sends, <see cref="TryOpen"/> opens what it
/// receives — each a <see cref="SessionCipher"/> in window mode. A rekey swaps the send cipher atomically (a seal already
/// running finishes under the old key; the peer still accepts that key for the grace period) and installs a new receive
/// cipher while the previous one keeps opening datagrams for a grace period, so packets sealed just before the peer's
/// switch, or still in flight, are not lost. Only one previous generation is kept. Thread-safe: the send paths and the
/// receive loops share one instance; replaced ciphers are not disposed (a seal or open may still be running on them).</summary>
public sealed class DatagramPlane
{
    /// <summary>The receive side: the current cipher, plus the previous one and when it stops being accepted
    /// (<see cref="Environment.TickCount64"/> milliseconds). Immutable, swapped whole.</summary>
    private sealed record Receive(SessionCipher Current, SessionCipher? Previous, long PreviousUntilMs);

    private readonly object _rekeyGate = new();
    private volatile SessionCipher _tx;
    private volatile Receive _rx;

    /// <param name="keys">This side's send / receive key pair of the plane.</param>
    public DatagramPlane(SessionKeyPair keys)
    {
        _tx = SessionCipher.ForDatagrams(keys.Send);
        _rx = new Receive(SessionCipher.ForDatagrams(keys.Recv), null, 0);
    }

    /// <summary>The current send cipher (next seq, padding 0..32).</summary>
    public SessionCipher Tx => _tx;

    /// <summary>The current receive cipher only (no grace fallback) — for the data-link opening frames, which are always
    /// sealed under the newest keys.</summary>
    public SessionCipher Rx => _rx.Current;

    /// <summary>Open a datagram under the current receive key, else under the previous one while its grace period lasts.
    /// False on a bad tag, a replay or an expired key.</summary>
    public bool TryOpen(ReadOnlySpan<byte> sealedDatagram, out byte[] payload)
    {
        var rx = _rx;
        if (rx.Current.TryOpen(sealedDatagram, out payload))
        {
            return true;
        }

        return rx.Previous is { } previous && Environment.TickCount64 < rx.PreviousUntilMs && previous.TryOpen(sealedDatagram, out payload);
    }

    /// <summary>Make <paramref name="key"/> the current receive key; the replaced one stays valid for <paramref name="grace"/>
    /// (the one before it is dropped).</summary>
    public void InstallReceiveKey(byte[] key, TimeSpan grace)
    {
        var next = SessionCipher.ForDatagrams(key);
        lock (_rekeyGate)
        {
            _rx = new Receive(next, _rx.Current, Environment.TickCount64 + (long)grace.TotalMilliseconds);
        }
    }

    /// <summary>Seal everything from now on under <paramref name="key"/> (seq restarts at 0).</summary>
    public void SwitchSendKey(byte[] key) => _tx = SessionCipher.ForDatagrams(key);

    /// <summary>Both at once: install the new receive key (previous one in grace) and switch the send key.</summary>
    public void Rekey(SessionKeyPair keys, TimeSpan grace)
    {
        InstallReceiveKey(keys.Recv, grace);
        SwitchSendKey(keys.Send);
    }
}
