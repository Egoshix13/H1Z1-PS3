using System.Buffers.Binary;

namespace LoginServer.Soe;

internal delegate void ApplicationPacketHandler(ReadOnlySpan<byte> packet);

/// <summary>
/// Inbound reliable channel: orders sequences, reassembles fragment groups, decrypts, and
/// hands whole application packets to a callback exactly once each.
///
/// Window handling note: sequences are consumed as an explicit [start..end] RANGE and the
/// next expected sequence is set to end + 1. There is deliberately no "fragments seen so
/// far" counter to advance by — that is the shape that makes a window base creep forward by
/// triangular numbers (1, 3, 6, 10...) once a counter survives a window, after which every
/// insert clamps to index 0 and reordering silently stops.
/// </summary>
internal sealed class ReliableInputStream
{
    /// <summary>Ceiling on a reassembled message. Checked against the wire-declared total
    /// BEFORE anything is allocated.</summary>
    private const int MaxReassembledLength = 1 << 20;

    /// <summary>Ceiling on out-of-order sequences held at once, so a client that sends only
    /// future sequences cannot grow the window without bound.</summary>
    private const int MaxPendingEntries = 4096;

    private readonly Rc4 _rc4;
    private readonly ApplicationPacketHandler _onApplicationPacket;

    /// <summary>
    /// Settable mid-session: the zone link starts in the clear and turns on RC4 once the gateway
    /// LoginRequest has been handled. The keystream is NOT restarted when this flips — the Rc4
    /// below is created once, at session start, and nothing consumes it while encryption is off,
    /// so the first encrypted packet is at keystream position 0 either way. Reinitialising here
    /// would be equivalent today and wrong the moment anything else touches the stream.
    /// </summary>
    public bool UseEncryption { get; set; }

    private readonly Dictionary<int, Entry> _pending = [];

    /// <summary>Out-of-order sequences received but not yet contiguous, for ack tracking.
    /// Entries are removed as contiguity fills in.</summary>
    private readonly HashSet<int> _receivedAhead = [];

    private int _nextToDeliver;
    private int _ackTo = -1;
    private bool _started;

    /// <summary>Both of these are unproven on the wire and both fail silently.</summary>
    private static readonly OneTimeNotice ZeroPadNotice =
        new("inbound two-byte zero check stripped a padding byte");

    private static readonly OneTimeNotice MultiChunkNotice =
        new("inbound 0x0019 multi-chunk container parsed");

    public ReliableInputStream(bool useEncryption, ApplicationPacketHandler onApplicationPacket)
    {
        UseEncryption = useEncryption;
        _onApplicationPacket = onApplicationPacket;
        _rc4 = new Rc4(Convert.FromBase64String(Rc4.LoginUdp11KeyBase64));
    }

    private readonly record struct Entry(byte[] Payload, bool IsFragment);

    /// <summary>
    /// Accepts one Data or DataFragment payload. Returns the sequence to acknowledge, or null
    /// if there is nothing to acknowledge yet.
    /// </summary>
    public int? Receive(ReadOnlySpan<byte> payload, ushort wireSequence, bool isFragment)
    {
        int sequence = Unwrap(wireSequence);

        if (!_started)
        {
            _started = true;
            _nextToDeliver = sequence;
            _ackTo = sequence - 1;
        }

        if (sequence < _nextToDeliver)
        {
            // Already delivered — a retransmit because our ack was lost. Re-ack, do not
            // re-deliver: replaying it would advance the RC4 keystream a second time.
            return _ackTo;
        }

        if (!_pending.ContainsKey(sequence))
        {
            if (_pending.Count >= MaxPendingEntries)
            {
                throw new SoeFormatException(
                    $"Too many out-of-order sequences pending ({_pending.Count}); "
                        + $"expected {_nextToDeliver}, got {sequence}.");
            }

            _pending[sequence] = new Entry(payload.ToArray(), isFragment);

            if (sequence == _ackTo + 1)
            {
                _ackTo++;
                while (_receivedAhead.Remove(_ackTo + 1))
                {
                    _ackTo++;
                }
            }
            else
            {
                _receivedAhead.Add(sequence);
            }
        }

        while (TryDeliverNext())
        {
        }

        return _ackTo;
    }

    private bool TryDeliverNext()
    {
        if (!_pending.TryGetValue(_nextToDeliver, out Entry head))
        {
            return false;
        }

        if (!head.IsFragment)
        {
            _pending.Remove(_nextToDeliver);
            _nextToDeliver++;
            DeliverChannelData(head.Payload);
            return true;
        }

        // The first fragment of a group carries the total reassembled length as u32BE.
        if (head.Payload.Length < sizeof(uint))
        {
            throw new SoeFormatException(
                $"Fragment group head at sequence {_nextToDeliver} is "
                    + $"{head.Payload.Length} byte(s), too short for a length prefix.");
        }

        uint declared = BinaryPrimitives.ReadUInt32BigEndian(head.Payload);
        if (declared > MaxReassembledLength)
        {
            throw new SoeFormatException(
                $"Reassembled length {declared} exceeds the {MaxReassembledLength} byte ceiling.");
        }

        int total = (int)declared;

        // Walk forward to confirm the whole group has arrived before allocating anything.
        int accumulated = head.Payload.Length - sizeof(uint);
        int last = _nextToDeliver;

        while (accumulated < total)
        {
            last++;
            if (!_pending.TryGetValue(last, out Entry next))
            {
                return false;
            }

            accumulated += next.Payload.Length;
        }

        byte[] assembled = new byte[total];
        int written = 0;

        CopyClamped(head.Payload.AsSpan(sizeof(uint)), assembled, ref written);

        for (int sequence = _nextToDeliver + 1; sequence <= last; sequence++)
        {
            CopyClamped(_pending[sequence].Payload, assembled, ref written);
        }

        for (int sequence = _nextToDeliver; sequence <= last; sequence++)
        {
            _pending.Remove(sequence);
        }

        _nextToDeliver = last + 1;
        DeliverChannelData(assembled);
        return true;
    }

    /// <summary>
    /// Copies a fragment into the reassembly buffer, taking min(remaining, chunk length). The
    /// final fragment of a group is routinely shorter than the wire payload suggests, and
    /// copying its full length instead of the remainder puts junk on the end of the message.
    /// </summary>
    private static void CopyClamped(ReadOnlySpan<byte> chunk, Span<byte> destination, ref int written)
    {
        int count = Math.Min(destination.Length - written, chunk.Length);
        if (count <= 0)
        {
            return;
        }

        chunk[..count].CopyTo(destination[written..]);
        written += count;
    }

    /// <summary>
    /// A delivered message is either a single application packet or a 0x0019 container of
    /// length-prefixed ones. Each is decrypted separately, in order.
    /// </summary>
    private void DeliverChannelData(byte[] data)
    {
        if (data.Length >= 2 && data[0] == 0x00 && data[1] == 0x19)
        {
            MultiChunkNotice.Fire(
                $"{data.Length}-byte container. Chunk lengths use the 3-byte 0xff escape "
                    + "(SoeVariableLength), which deliberately differs from H1Z1-C-Server's "
                    + "4-byte form. A misparse here looks like a garbage opcode after a good one.");

            int offset = 2;
            while (offset < data.Length)
            {
                int chunkLength = SoeVariableLength.Read(data, ref offset);

                if (chunkLength < 0 || chunkLength > data.Length - offset)
                {
                    throw new SoeFormatException(
                        $"Chunk length {chunkLength} at offset {offset} exceeds the "
                            + $"{data.Length - offset} byte(s) remaining.");
                }

                DecryptAndDispatch(data.AsSpan(offset, chunkLength));
                offset += chunkLength;
            }
        }
        else
        {
            DecryptAndDispatch(data);
        }
    }

    private void DecryptAndDispatch(Span<byte> payload)
    {
        if (UseEncryption)
        {
            // TWO bytes, not one. The client inserts a single padding byte only when the
            // ciphertext would begin with two zero bytes; testing just the first byte skips a
            // byte that was never inserted and desyncs the keystream for the rest of the
            // session. The test is on the ciphertext, before the transform.
            if (payload.Length > 1 && payload[0] == 0x00 && payload[1] == 0x00)
            {
                ZeroPadNotice.Fire(
                    $"{payload.Length}-byte ciphertext began 00 00; skipping one byte before the "
                        + "transform. A one-byte test here would desync RC4 permanently.");

                payload = payload[1..];
            }

            _rc4.Transform(payload);
        }

        if (!payload.IsEmpty)
        {
            _onApplicationPacket(payload);
        }
    }

    /// <summary>Lifts a 16-bit wire sequence to the unwrapped counter nearest what we expect,
    /// so a session that runs past 65535 keeps ordering correctly.</summary>
    private int Unwrap(ushort wireSequence)
    {
        if (!_started)
        {
            return wireSequence;
        }

        int baseline = _nextToDeliver;
        int candidate = (baseline & ~0xFFFF) | wireSequence;

        if (candidate - baseline > 0x8000)
        {
            candidate -= 0x10000;
        }
        else if (baseline - candidate > 0x8000)
        {
            candidate += 0x10000;
        }

        return candidate;
    }
}
