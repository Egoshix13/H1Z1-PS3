namespace LoginServer.Soe;

/// <summary>
/// RC4 keystream for one direction of one session.
///
/// The keystream is CONTINUOUS for the whole session — state carries across packets, so a
/// packet that is dropped, skipped, or decrypted twice desynchronises every later packet
/// into plausible-looking garbage. This is why reassembly must deliver exactly once, in
/// order, before anything reaches this class.
/// </summary>
internal sealed class Rc4
{
    /// <summary>
    /// The LoginUdp_11 key, base64 "F70IaxuU8C/w7FPXY1ibXw==" — 16 bytes,
    /// 17 bd 08 6b 1b 94 f0 2f f0 ec 53 d7 63 58 9b 5f.
    /// </summary>
    public const string LoginUdp11KeyBase64 = "F70IaxuU8C/w7FPXY1ibXw==";

    private readonly byte[] _state = new byte[256];
    private int _i;
    private int _j;

    public Rc4(ReadOnlySpan<byte> key)
    {
        if (key.IsEmpty)
        {
            throw new ArgumentException("RC4 key must not be empty.", nameof(key));
        }

        for (int i = 0; i < _state.Length; i++)
        {
            _state[i] = (byte)i;
        }

        int j = 0;
        for (int i = 0; i < _state.Length; i++)
        {
            j = (j + _state[i] + key[i % key.Length]) & 0xFF;
            (_state[i], _state[j]) = (_state[j], _state[i]);
        }
    }

    /// <summary>Total bytes fed through the keystream. Diagnostic: a desync is a
    /// disagreement about this position, not about any single packet.</summary>
    public long KeystreamOffset { get; private set; }

    /// <summary>XORs <paramref name="data"/> in place and advances the keystream.</summary>
    public void Transform(Span<byte> data)
    {
        for (int k = 0; k < data.Length; k++)
        {
            _i = (_i + 1) & 0xFF;
            _j = (_j + _state[_i]) & 0xFF;
            (_state[_i], _state[_j]) = (_state[_j], _state[_i]);

            data[k] ^= _state[(_state[_i] + _state[_j]) & 0xFF];
        }

        KeystreamOffset += data.Length;
    }
}
