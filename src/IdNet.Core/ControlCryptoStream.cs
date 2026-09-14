namespace IdNet.Core;

/// <summary>A Stream adapter that seals each ControlFraming frame with ChaCha20-Poly1305 (see StealthBox) so the control
/// channel carries no plaintext JSON for DPI to match. Callers keep using plain ControlFraming.WriteAsync/ReadAsync on top —
/// one Write call is exactly one sealed [4-byte length][nonce||ciphertext||tag] frame.</summary>
public sealed class ControlCryptoStream : Stream
{
    private readonly Stream _inner;
    private readonly byte[]? _serverPsk; // non-null = server side: the first frame decides the mode (sniffer)
    private readonly Action<string>? _diag;

    private StealthBox? _tx, _rx;        // null + plainMode = passthrough; set once the mode is known
    private bool _plainMode;
    private bool _modeLogged;            // announce the stealth/plain decision exactly once per connection
    private byte[] _pending = [];        // decrypted bytes not yet handed to ReadAsync
    private int _pos;

    /// <summary>Client side: the user enabled stealth up front, so both directions are sealed from byte one.</summary>
    public ControlCryptoStream(Stream inner, byte[] psk, bool stealth, Action<string>? diag = null)
    {
        _inner = inner;
        _diag = diag;
        if (stealth) { Enable(StealthBox.DeriveKey(psk, "idnet-stealth-tcp-c2s-v1"), StealthBox.DeriveKey(psk, "idnet-stealth-tcp-s2c-v1")); _modeLogged = true; diag?.Invoke("control: sealing enabled (anti-DPI)"); } // direction-separated keys
    }

    /// <summary>Server side: plaintext JSON starts with '{', a stealth frame cannot — the first received frame decides,
    /// and replies follow whatever mode the client chose. Old plain clients keep working untouched.</summary>
    public static ControlCryptoStream ForServer(Stream inner, byte[] psk, Action<string>? diag = null) => new(inner, serverPsk: psk, diag: diag);

    private ControlCryptoStream(Stream inner, byte[]? serverPsk = null, Action<string>? diag = null) { _inner = inner; _serverPsk = serverPsk; _diag = diag; }

    private void Enable(byte[] txKey, byte[] rxKey) { _tx = new StealthBox(txKey); _rx = new StealthBox(rxKey); }
    public bool IsStealth => !_plainMode && _tx is not null; // for logging after the handshake decision

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken ct) => _inner.FlushAsync(ct);

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        if (_tx is null || _plainMode) { await _inner.WriteAsync(buffer, ct).ConfigureAwait(false); return; } // mode must be decided before the first reply — reads always precede writes here (register comes first)
        var box = _tx.Seal(buffer.Span, 64); // random filler up to 64 B hides frame sizes from size analysis
        var frame = new byte[4 + box.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(frame, box.Length);
        box.CopyTo(frame.AsSpan(4));
        await _inner.WriteAsync(frame, ct).ConfigureAwait(false);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        while (_pos >= _pending.Length)
        {
            var header = new byte[4];
            if (!await ReadFull(header, 4, ct).ConfigureAwait(false)) return 0; // clean EOF
            int len = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header);
            if (len is <= 0 or > 1 << 20) throw new InvalidDataException($"bad control frame length {len}");

            var body = new byte[len];
            if (!await ReadFull(body, len, ct).ConfigureAwait(false)) return 0;

            // Plain mode: ControlFraming's own [len][json] was split by the transport — re-emit it whole.
            // Stealth mode: we sealed a WHOLE plain frame per write, so the opened payload is already [len][json]; emit verbatim.
            var (payload, preframed) = ResolveFrame(body); // decrypt+unpad depending on mode (sniffed once)
            if (preframed) _pending = payload;
            else { _pending = new byte[4 + payload.Length]; System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(_pending, payload.Length); payload.CopyTo(_pending.AsSpan(4)); }
            _pos = 0;
        }
        int n = Math.Min(buffer.Length, _pending.Length - _pos);
        _pending.AsMemory(_pos, n).CopyTo(buffer);
        _pos += n;
        return n;
    }

    private (byte[] Payload, bool Preframed) ResolveFrame(byte[] body)
    {
        if (_serverPsk is not null && _tx is null && !_plainMode) // sniffer's first decision (client side already decided in the ctor)
            if (body.Length > 0 && body[0] == (byte)'{') { _plainMode = true; LogMode("PLAIN json — client without stealth"); }
            else { Enable(StealthBox.DeriveKey(_serverPsk, "idnet-stealth-tcp-s2c-v1"), StealthBox.DeriveKey(_serverPsk, "idnet-stealth-tcp-c2s-v1")); LogMode("STEALTH envelope — sealed both ways"); } // mirrored: we receive c2s

        if (_plainMode || _rx is null) return (body, false);
        if (!_rx.TryOpen(body, out var payload)) { _diag?.Invoke($"control: stealth frame FAILED authentication ({body.Length} B) — wrong PSK or tampering"); throw new InvalidDataException("stealth control frame failed authentication"); } // tampered or mode mismatch mid-stream
        return (payload, true); // sealed a whole framed write — already [len][json]
    }


    private void LogMode(string what) { if (_modeLogged || _diag is null) return; _modeLogged = true; _diag($"control: sniffed {what}"); }

    private async Task<bool> ReadFull(byte[] dst, int count, CancellationToken ct)
    {
        for (int off = 0; off < count;)
        {
            int n = await _inner.ReadAsync(dst.AsMemory(off, count - off), ct).ConfigureAwait(false);
            if (n == 0) return false; // EOF before a full frame -> peer disconnected mid-message
            off += n;
        }
        return true;
    }

    public override void Write(ReadOnlySpan<byte> buffer) => throw new NotSupportedException("use the async path");
    public override int Read(Span<byte> buffer) => throw new NotSupportedException("use the async path");
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException("use the async path");
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("use the async path");
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing) { if (disposing) { _tx?.Dispose(); _rx?.Dispose(); } base.Dispose(disposing); }
}
