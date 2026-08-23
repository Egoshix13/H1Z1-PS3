using System.Buffers.Binary;

namespace LoginServer.Zone;

/// <summary>
/// LZ4 <i>block</i> format — the bare block, with no frame header, magic or checksum, because
/// that is what the 1087 client's inflater takes. Hand-rolled; there is no NuGet dependency in
/// this project and adding one for eighty lines of well-specified format would be the wrong
/// trade.
///
/// <para>
/// TWO ENCODERS LIVE HERE ON PURPOSE, and the split is a byte-identity guarantee rather than a
/// style choice. <see cref="CompressLiteralsOnly"/> is the original: it searches for nothing and
/// emits the input as one literal run, so its output is a few bytes LARGER than its input. It is
/// also the encoder behind every packet this client has ever accepted —
/// <see cref="ZoneWeaponDefinitions"/>'s 898-byte packet and <see cref="TablePacker"/>'s per-row
/// wrapper both call it — so it is frozen. <see cref="Compress"/> is the real one, with a hash
/// table and back-references, and it exists for the full 2,419-row item catalogue where the
/// difference between 707 KB and 100 KB is ~1,200 datagrams of login burst.
/// </para>
/// <para>
/// ⚠️ DO NOT "unify" these by pointing the frozen callers at <see cref="Compress"/>. A real
/// encoder is free to choose different (equally valid) sequences for the same input, and those
/// two packets are click-proven at their exact current byte counts. The literals-only path is
/// what keeps a change here from being a change to them.
/// </para>
/// <para>
/// Format, for reference, since every constant below is one of its rules. A block is a series of
/// sequences. Each is a token byte — high nibble literal length, low nibble match length minus
/// <see cref="MinMatch"/>, either nibble at 15 meaning "add the following 255-terminated
/// continuation bytes" — then the literals, then a 2-byte little-endian match OFFSET, then the
/// match-length continuation if any. The final sequence stops after its literals, with no offset
/// and no match, which is what makes a literals-only block legal.
/// </para>
/// </summary>
internal static class Lz4Block
{
    /// <summary>Length that a nibble cannot express, so continuation bytes follow.</summary>
    private const int LengthEscape = 15;

    /// <summary>Shortest back-reference the format can encode. A match of 3 would cost more to
    /// encode than the literals it replaces, which is why the format does not offer it.</summary>
    private const int MinMatch = 4;

    /// <summary>
    /// The last bytes of a block MUST be literals — a match may not end inside them. The decoder
    /// is allowed to copy in over-length chunks, so it relies on this margin to stay in bounds.
    /// </summary>
    private const int LastLiterals = 5;

    /// <summary>
    /// No match may START within this many bytes of the end. Together with
    /// <see cref="LastLiterals"/> this is the end-of-block rule, and it is why a block shorter
    /// than <see cref="MinCompressibleLength"/> cannot be compressed at all.
    /// </summary>
    private const int MatchFindLimit = 12;

    /// <summary>
    /// Below this, <see cref="MatchFindLimit"/> leaves no position a match could legally start at,
    /// so the only conforming encoding is one literal run. Falling out of the search loop would
    /// produce that anyway; the explicit check just skips allocating a hash table to prove it.
    /// </summary>
    private const int MinCompressibleLength = MatchFindLimit + 1;

    /// <summary>The offset field is 2 bytes, so a match can reach at most this far back.</summary>
    private const int MaxOffset = 65_535;

    /// <summary>
    /// Hash table size, as a power of two. 4,096 entries covers a several-hundred-byte item
    /// definition many times over — these blocks are ~300 bytes — and keeps the per-call clear
    /// cheap, which matters when it runs 2,419 times at boot.
    /// </summary>
    private const int HashLog = 12;

    private const int HashTableSize = 1 << HashLog;

    /// <summary>Knuth's multiplicative constant, the one the reference LZ4 encoder uses.</summary>
    private const uint HashMultiplier = 2_654_435_761u;

    /// <summary>
    /// ⚠️ FROZEN. Emits the input as a single literal-only sequence — no matches searched for, so
    /// the output is <c>input + 1 + continuation bytes</c>, slightly LARGER than the input.
    ///
    /// <para>
    /// That is not a defect to be fixed in place. This exact function produced the 898-byte
    /// WeaponDefinitions packet and the 15,275-byte curated item-definitions packet that
    /// twenty-four client sessions have accepted, and both are diffed byte-for-byte by the
    /// <c>--dump-*</c> instruments. Anything that wants a smaller block calls
    /// <see cref="Compress"/> instead.
    /// </para>
    /// </summary>
    public static byte[] CompressLiteralsOnly(ReadOnlySpan<byte> input)
    {
        int literalLength = input.Length;

        var output = new byte[1 + ContinuationByteCount(literalLength) + literalLength];
        int at = 0;

        output[at++] = (byte)(Math.Min(literalLength, LengthEscape) << 4);

        if (literalLength >= LengthEscape)
        {
            int remaining = literalLength - LengthEscape;
            while (remaining >= 255)
            {
                output[at++] = 255;
                remaining -= 255;
            }

            output[at++] = (byte)remaining;
        }

        input.CopyTo(output.AsSpan(at));
        return output;
    }

    /// <summary>
    /// A real LZ4 block: greedy match finder over a hash table of 4-byte sequences, matches
    /// extended forwards and backwards, offsets capped at <see cref="MaxOffset"/>, and both
    /// end-of-block rules obeyed.
    ///
    /// <para>
    /// Greedy rather than optimal — the first candidate the hash table offers is taken, with no
    /// lazy-match second opinion. On item-definition rows, which are mostly runs of zero dwords
    /// and repeated empty strings, that is worth several times over; chasing the last few percent
    /// would add search states to a path whose correctness is checked per definition at boot
    /// (<see cref="ZoneItemDefinitions"/>' compress-decompress-compare) and is not worth the
    /// surface.
    /// </para>
    /// <para>
    /// The output is always a conforming block, including for inputs too short to hold a match:
    /// those fall straight through to a single literal run. It is NOT guaranteed to be smaller
    /// than the input — pathological (incompressible) data still costs the literal-run overhead —
    /// so a caller with a u16 length field must check the result rather than assume it shrank.
    /// </para>
    /// </summary>
    public static byte[] Compress(ReadOnlySpan<byte> input)
    {
        if (input.Length < MinCompressibleLength)
        {
            return CompressLiteralsOnly(input);
        }

        var output = new byte[MaxCompressedLength(input.Length)];
        int op = 0;

        // -1 rather than 0, because 0 is a legal position. A zero-filled table would claim every
        // unseen hash points at the first byte of the block, and the 4-byte verify below would
        // then reject them one at a time — correct output, wasted work, and a subtle enough trap
        // to be worth the Fill.
        int[] hashTable = new int[HashTableSize];
        Array.Fill(hashTable, -1);

        // Furthest a match may start (end-of-block rule 2) and furthest one may reach (rule 1).
        int matchFindLimit = input.Length - MatchFindLimit;
        int matchLimit = input.Length - LastLiterals;

        int anchor = 0;   // first byte not yet emitted, i.e. the start of the pending literal run

        // From 1: position 0 has nothing behind it to reference, so it can only ever be a literal.
        int ip = 1;

        while (ip < matchFindLimit)
        {
            int hash = Hash(input, ip);
            int candidate = hashTable[hash];
            hashTable[hash] = ip;

            // A hash hit is a guess. Verify the 4 bytes, and verify the candidate is still in
            // reach of a 16-bit offset — an old entry in a long block is not.
            if (candidate < 0
                || ip - candidate > MaxOffset
                || !input.Slice(candidate, MinMatch).SequenceEqual(input.Slice(ip, MinMatch)))
            {
                ip++;
                continue;
            }

            // Forward, stopping short of the final literals so rule 1 cannot be broken.
            int end = ip + MinMatch;
            int candidateEnd = candidate + MinMatch;
            while (end < matchLimit && input[candidateEnd] == input[end])
            {
                end++;
                candidateEnd++;
            }

            // Backward, into bytes already counted as literals — free compression, and it cannot
            // break rule 2 because it only ever moves the match START earlier. The offset is
            // invariant here: both cursors step back together.
            while (ip > anchor && candidate > 0 && input[ip - 1] == input[candidate - 1])
            {
                ip--;
                candidate--;
            }

            EmitSequence(input, output, ref op, anchor, ip, ip - candidate, end - ip);

            ip = end;
            anchor = end;
        }

        EmitLastLiterals(input, output, ref op, anchor);

        return output.AsSpan(0, op).ToArray();
    }

    /// <summary>
    /// One token, its literals, its offset and its match length.
    /// <paramref name="matchLength"/> is the TOTAL matched byte count, not the encoded excess —
    /// the <see cref="MinMatch"/> bias is applied here, in one place, because applying it at the
    /// call site is the classic way to ship a block that decodes 4 bytes short per sequence.
    /// </summary>
    private static void EmitSequence(
        ReadOnlySpan<byte> input,
        byte[] output,
        ref int op,
        int anchor,
        int matchStart,
        int offset,
        int matchLength)
    {
        int literalLength = matchStart - anchor;
        int tokenAt = op++;

        output[tokenAt] = (byte)(Math.Min(literalLength, LengthEscape) << 4);
        WriteContinuation(output, ref op, literalLength);

        input.Slice(anchor, literalLength).CopyTo(output.AsSpan(op));
        op += literalLength;

        // Little-endian, like everything above the SOE layer.
        output[op++] = (byte)offset;
        output[op++] = (byte)(offset >> 8);

        int encodedMatch = matchLength - MinMatch;
        output[tokenAt] |= (byte)Math.Min(encodedMatch, LengthEscape);
        WriteContinuation(output, ref op, encodedMatch);
    }

    /// <summary>
    /// The trailing literal run, which every block ends with and which has no offset or match
    /// after it. That absence is what tells the decoder the block is over.
    /// </summary>
    private static void EmitLastLiterals(
        ReadOnlySpan<byte> input, byte[] output, ref int op, int anchor)
    {
        int literalLength = input.Length - anchor;
        int tokenAt = op++;

        output[tokenAt] = (byte)(Math.Min(literalLength, LengthEscape) << 4);
        WriteContinuation(output, ref op, literalLength);

        input.Slice(anchor).CopyTo(output.AsSpan(op));
        op += literalLength;
    }

    /// <summary>
    /// The 255-terminated continuation run for a length whose nibble was <see cref="LengthEscape"/>,
    /// and nothing at all for one that fit.
    ///
    /// <para>
    /// ⚠️ A remainder that is an exact multiple of 255 still needs a trailing zero to terminate the
    /// run: a length of 270 encodes as <c>255, 0</c>, not as <c>255</c>. Getting that wrong
    /// produces a block that decodes correctly for every input except the handful that land on the
    /// boundary.
    /// </para>
    /// </summary>
    private static void WriteContinuation(byte[] output, ref int op, int length)
    {
        if (length < LengthEscape)
        {
            return;
        }

        int remaining = length - LengthEscape;
        while (remaining >= 255)
        {
            output[op++] = 255;
            remaining -= 255;
        }

        output[op++] = (byte)remaining;
    }

    /// <summary>
    /// Decodes a block back to exactly <paramref name="uncompressedLength"/> bytes.
    ///
    /// <para>
    /// FOR SELF-CHECKS ONLY. Nothing on the serving path decompresses anything — the client does
    /// that. This exists so <see cref="ZoneItemDefinitions"/> can prove, at boot and per
    /// definition, that what it is about to put on the wire decodes back to the fields it built,
    /// which is the one property a client failure could otherwise only report as silence.
    /// </para>
    /// <para>
    /// Every read is bounds-checked and a violation throws with the offset. A malformed block is
    /// a bug in <see cref="Compress"/>, and this is the only place that bug can be caught before
    /// it is a login that does nothing.
    /// </para>
    /// </summary>
    public static byte[] Decompress(ReadOnlySpan<byte> block, int uncompressedLength)
    {
        var output = new byte[uncompressedLength];
        int ip = 0;
        int op = 0;

        while (ip < block.Length)
        {
            int token = block[ip++];

            int literalLength = token >> 4;
            if (literalLength == LengthEscape)
            {
                literalLength += ReadContinuation(block, ref ip);
            }

            Require(ip + literalLength <= block.Length, ip, "literal run runs past the end of the block");
            Require(op + literalLength <= output.Length, op, "literals overflow the declared size");

            block.Slice(ip, literalLength).CopyTo(output.AsSpan(op));
            ip += literalLength;
            op += literalLength;

            // The final sequence stops here — no offset, no match. Anything else is truncation.
            if (ip == block.Length)
            {
                break;
            }

            Require(ip + 2 <= block.Length, ip, "block ends inside a match offset");
            int offset = block[ip] | (block[ip + 1] << 8);
            ip += 2;

            Require(offset > 0, ip, "match offset of 0 has no meaning");
            Require(offset <= op, ip, "match reaches back before the start of the block");

            int matchLength = (token & LengthEscape) + MinMatch;
            if ((token & LengthEscape) == LengthEscape)
            {
                matchLength += ReadContinuation(block, ref ip);
            }

            Require(op + matchLength <= output.Length, op, "match overflows the declared size");

            // ⚠️ Byte at a time, deliberately. An LZ4 match may overlap its own destination —
            // offset 1 with length 40 is how the format spells a 44-byte run of one value, which
            // these mostly-zero rows produce constantly. A block copy would read the source before
            // the overlap was written and expand the run wrongly.
            int from = op - offset;
            for (int i = 0; i < matchLength; i++)
            {
                output[op++] = output[from++];
            }
        }

        Require(op == uncompressedLength, op, $"block decoded to {op} bytes, not {uncompressedLength}");

        return output;
    }

    private static int ReadContinuation(ReadOnlySpan<byte> block, ref int ip)
    {
        int total = 0;
        int part;

        do
        {
            Require(ip < block.Length, ip, "block ends inside a length continuation");
            part = block[ip++];
            total += part;
        }
        while (part == 255);

        return total;
    }

    private static void Require(bool condition, int at, string message)
    {
        if (!condition)
        {
            throw new InvalidDataException($"malformed LZ4 block at offset {at}: {message}");
        }
    }

    /// <summary>
    /// The most the encoder can possibly emit: worst case is a single literal run of the whole
    /// input, whose token and 255-continuation bytes are the only overhead. LZ4's own
    /// <c>LZ4_compressBound</c>, with its slack kept.
    /// </summary>
    private static int MaxCompressedLength(int inputLength) =>
        inputLength + (inputLength / 255) + 16;

    private static int Hash(ReadOnlySpan<byte> input, int position)
    {
        uint sequence = BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(position, sizeof(uint)));
        return (int)((sequence * HashMultiplier) >> (32 - HashLog));
    }

    /// <summary>
    /// How many bytes the continuation encoding takes. A remainder that is an exact multiple of
    /// 255 still needs a trailing zero byte to terminate the run, which is the easy one to get
    /// wrong — <c>270</c> literals encode as <c>255, 0</c>, not as <c>255</c>.
    /// </summary>
    private static int ContinuationByteCount(int literalLength)
    {
        if (literalLength < LengthEscape) return 0;

        int remaining = literalLength - LengthEscape;
        return (remaining / 255) + 1;
    }
}
