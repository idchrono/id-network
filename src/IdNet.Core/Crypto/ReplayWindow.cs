namespace IdNet.Core.Crypto;

/// <summary>Sliding 64-entry anti-replay window over a monotonically assigned sequence number (same logic as
/// <see cref="CipherState"/>'s receive guard): a sequence number is fresh when it is above the highest accepted one,
/// or at most 63 below it and not yet accepted. Not thread-safe — the owner serialises
/// <see cref="IsFresh"/> + <see cref="MarkAccepted"/> (see <see cref="SessionCipher"/>).</summary>
public sealed class ReplayWindow
{
    public const int Size = 64;

    // `_window` bit i means sequence number (_highest - i) was already accepted.
    private bool _started;
    private ulong _highest;
    private ulong _window;

    /// <summary>True when <paramref name="seq"/> has not been accepted yet and is not older than the window.</summary>
    public bool IsFresh(ulong seq)
    {
        if (!_started || seq > _highest)
        {
            return true; // new high watermark
        }

        var diff = _highest - seq;
        if (diff >= Size)
        {
            return false; // too old to track -> reject
        }

        return (_window & (1UL << (int)diff)) == 0;
    }

    /// <summary>Record <paramref name="seq"/> as accepted (call only after it authenticated and <see cref="IsFresh"/> held).</summary>
    public void MarkAccepted(ulong seq)
    {
        if (!_started)
        {
            _started = true;
            _highest = seq;
            _window = 1UL;
            return;
        }

        if (seq > _highest)
        {
            var shift = seq - _highest;
            _window = shift >= Size ? 0 : _window << (int)shift; // age old bits relative to the new highest
            _highest = seq;
            _window |= 1UL;
        }
        else
        {
            var diff = _highest - seq;
            if (diff < Size)
            {
                _window |= 1UL << (int)diff;
            }
        }
    }
}
