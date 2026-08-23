namespace LoginServer.Zone;

/// <summary>
/// PlayerUpdatePosition, the client's movement stream. It arrives on gateway channel 2 and has
/// NO OPCODE BYTE — byte 0 is the low byte of a 16-bit flags field, parsed from offset 0.
///
/// ⚠️ This is the single easiest thing to get wrong about the gateway. Channel 2 does not speak
/// ClientProtocol_1087, so feeding it to the zone opcode switch produces convincing nonsense:
/// a flags value ending 0x02 reads as ClientFinishedLoading, one ending 0xfe as an undefined
/// packet. In one session here that misread 327 "ClientFinishedLoading" and 277 "0xfe" packets
/// that were neither. Worse, it is not merely cosmetic — a flags byte of 0x04, 0x1d, 0x3c, 0x8d
/// or 0xed would have fired a real reply mid-game.
///
/// Channels 0 and 1 DO both speak the zone protocol and both must reach the opcode switch; the
/// reference shares one branch for them (h1z1protocol.ts:444-445), and the C server measured
/// that gating channel 1 out killed the Solo transfer outright.
///
/// Fields are variable-length `int2b`/`uint2b` varints and every one is optional, selected by a
/// bit in the flags. Order is fixed; a field whose bit is clear occupies no bytes at all.
///
/// <para>
/// ---------------------------------------------------------------------------------------------
/// </para>
/// <para>
/// <b>MOVEMENT PARITY CHECKED 2026-08-15 against the reference's
/// <c>classes/movementspeed.ts</c>. Result: NOTHING to port. Not an oversight — a finding.</b>
/// </para>
/// <para>
/// That file is the reference's single choke point for <c>ClientUpdate.ModifyMovementSpeed</c>,
/// and its header names <b>this repository</b> as its byte authority: "BYTE AUTHORITY:
/// Zone\ZoneMovement.cs". The direction of the port is therefore
/// backwards here — the TS server was brought into line with the C# behaviour, not the other way
/// round. What it says, in its own words:
/// </para>
/// <para>
/// "The packet does not SET a speed. It PUSHES a node onto a client-side modifier linked list,
/// and the effective speed is <c>float@+0x4050 × (product of every node ever pushed)</c>. The C#
/// reference therefore emits exactly ONE packet per zone session (x14.0, movementVersion 1) and
/// never touches movement speed again for the life of that session — no stance packets, no
/// footwear packets, no buff packets. That single-send shape is the only configuration ever
/// measured to give working in-world movement on the 2017 KOTK client (1087)."
/// </para>
/// <para>
/// <b>Deliberately NOT ported</b>, because every one of these is suppressed on 1087 by that same
/// file and none has ever been measured to work on this client:
/// </para>
/// <list type="bullet">
/// <item>
/// <b>Stance-reactive speeds</b> (run 12 / sprint 15 / crouch 5 / prone 2.5 / roll 10). This
/// decoder already recovers the stance bits and <c>ZonePacketHandler</c> already names them, so
/// wiring them to a send would be a two-line change — and it is exactly the change law 6
/// forbids. Modifiers ACCUMULATE: a crouch/stand cycle would multiply, not replace. The reference
/// had drifted to five independent senders and session 20260815-130908 caught seven packets
/// inside four seconds, against a client that could turn but could not translate a centimetre.
/// </item>
/// <item>
/// <b>Footwear / Conveys multiply-and-divide</b>, <b>snares</b>, <b>adrenaline</b>,
/// <b>frostbite</b>, <b>crouch-spam punishment</b> — the gameplay modifier system. It is the
/// intended mechanism on the 2016 client and the reference leaves all of it enabled there; on
/// 1087 every one is gated off with a <c>[MOVE] suppressed</c> log line.
/// </item>
/// </list>
/// <para>
/// The one send this server makes is already correct and already fires exactly once (see
/// <c>ZonePacketHandler.MovementSpeedFix</c> and <see cref="ZoneMovement"/>). If movement ever
/// needs re-tuning, the procedure is in ZoneMovement's doc comment — set the multiplier to 1.0
/// and read the <c>[SPEED]</c> median. Do not add a second sender.
/// </para>
/// </summary>
internal static class ZonePositionUpdate
{
    /// <summary>Decoded movement state. Everything is optional, so a field is only meaningful
    /// when its flag bit was set on the packet it came from.</summary>
    internal readonly record struct Update(
        ushort Flags,
        uint Sequence,
        int? Stance,
        float? X,
        float? Y,
        float? Z,
        float? Orientation,
        float? HorizontalSpeed,
        float? VerticalSpeed,
        float? EngineRpm);

    private const ushort FlagStance = 0x001;
    private const ushort FlagPosition = 0x002;
    private const ushort FlagAngleChange = 0x004;
    private const ushort FlagVerticalSpeed = 0x008;
    private const ushort FlagHorizontalSpeed = 0x010;
    private const ushort FlagOrientation = 0x020;
    private const ushort FlagFrontTilt = 0x040;
    private const ushort FlagSideTilt = 0x080;
    private const ushort FlagUnkVector = 0x100;
    private const ushort FlagRotation = 0x200;
    private const ushort FlagDirection = 0x400;
    private const ushort FlagEngineRpm = 0x800;

    /// <summary>
    /// The LAST block, and the one the C server and the reference both carry while this parser
    /// did not — gap B in <c>docs/movement-findings.md</c>, closed 2026-08-16 because
    /// <see cref="ZoneVisibility"/> now WRITES it and a writer whose reader cannot consume it
    /// cannot be self-checked.
    ///
    /// <para>
    /// <b>Eight signed varints and NO trailing byte</b>, decompiled: <c>FUN_140373bb0</c> lines
    /// 160-179 read exactly 8 <c>int2b</c> at the 1/100 scale into <c>+0x170 … +0x18c</c> and then
    /// stop. The reference's <c>h1z1protocol.ts:724</c> adds a ninth trailing <c>u8</c> and uses a
    /// /10000 scale; BOTH are wrong for 1087 and following the reference here would desynchronise
    /// the tail of every full-state packet. Follow the client.
    /// </para>
    /// <para>
    /// Being last is why this was harmless to omit — every field the old parser read precedes it —
    /// and it is exactly why it is not harmless now: a <c>0x1fff</c> packet that this parser leaves
    /// 8 varints short still "succeeds", because <see cref="Parse"/> only fails on UNDERRUN.
    /// <see cref="ParseExact"/> is the guard for that.
    /// </para>
    /// </summary>
    private const ushort FlagPosAndRot = 0x1000;

    /// <summary>
    /// <b>OFF-SWITCH (round 33, r33-vehicles), DEFAULT TRUE — read the world position out of the
    /// <c>0x1000</c> PosAndRot block when the packet has no <c>0x2</c> position block.</b> False
    /// restores round 32: the eight varints are consumed and discarded, and a seated player's
    /// position never changes on this server.
    /// </summary>
    internal const bool ReadPosAndRotPosition = true;

    /// <summary>
    /// 10,000 — <c>packPositionUpdateData</c> multiplies every PosAndRot component by 10000
    /// (<c>ClientProtocol_1080/shared.ts:736-750</c>), and the capture agrees to two decimal
    /// places against the same player's vehicle position. NOT the 1/100 the rest of this parser
    /// uses; the comment on <see cref="FlagPosAndRot"/> quoting a 1/100 scale is about where the
    /// client STORES the varints, not what they mean.
    /// </summary>
    private const float PosAndRotScale = 10_000f;

    /// <summary>
    /// Parses one channel-2 payload. Returns null if the packet is truncated — the varints make
    /// the length unknowable in advance, so a short read is caught here rather than throwing
    /// and killing the session over one dropped movement sample.
    /// </summary>
    public static Update? Parse(ReadOnlySpan<byte> data) => Parse(data, out _);

    /// <inheritdoc cref="Parse(ReadOnlySpan{byte})"/>
    /// <param name="data">One channel-2 payload.</param>
    /// <param name="consumed">
    /// Bytes actually read. Meaningful only when the result is non-null; it is what
    /// <see cref="ParseExact"/> compares against the payload length, and it is 0 on failure.
    /// </param>
    public static Update? Parse(ReadOnlySpan<byte> data, out int consumed)
    {
        consumed = 0;
        int offset = 0;

        if (!TryReadUInt16(data, ref offset, out ushort flags)
            || !TryReadUInt32(data, ref offset, out uint sequence)
            || !TryReadUInt8(data, ref offset, out _))            // ubyte
        {
            return null;
        }

        int? stance = null;
        float? x = null, y = null, z = null, orientation = null;
        float? horizontalSpeed = null, verticalSpeed = null;

        // ROUND 35 (r35-vehicle) — engineRPM was read and thrown away for eleven rounds, and it
        // is the ONE input the reference's fuel formula needs
        // (entities/vehicle.ts:1128-1131, `engineRPM * 0.003 * (turbo ? 4 : 1)` every 3 s). See
        // ZoneVehicleResources.
        float? engineRpm = null;

        if ((flags & FlagStance) != 0)
        {
            if (!TryReadUInt2b(data, ref offset, out uint value)) { return null; }
            stance = (int)value;
        }

        if ((flags & FlagPosition) != 0)
        {
            // Position is three int2b hundredths. Any |value| < 100 truncates to zero, which is
            // why a stationary character can report exactly 0 rather than a small number.
            if (!TryReadInt2b(data, ref offset, out int px)
                || !TryReadInt2b(data, ref offset, out int py)
                || !TryReadInt2b(data, ref offset, out int pz))
            {
                return null;
            }

            x = px / 100f;
            y = py / 100f;
            z = pz / 100f;
        }

        if ((flags & FlagOrientation) != 0)
        {
            // The one FIXED-WIDTH field in the packet: a raw f32, not a varint.
            if (!TryReadSingle(data, ref offset, out float value)) { return null; }
            orientation = value;
        }

        if ((flags & FlagFrontTilt) != 0 && !TryReadInt2b(data, ref offset, out _)) { return null; }
        if ((flags & FlagSideTilt) != 0 && !TryReadInt2b(data, ref offset, out _)) { return null; }
        if ((flags & FlagAngleChange) != 0 && !TryReadInt2b(data, ref offset, out _)) { return null; }

        if ((flags & FlagVerticalSpeed) != 0)
        {
            if (!TryReadInt2b(data, ref offset, out int value)) { return null; }
            verticalSpeed = value / 100f;
        }

        if ((flags & FlagHorizontalSpeed) != 0)
        {
            // TENTHS here, not hundredths — the only field with a different scale.
            if (!TryReadInt2b(data, ref offset, out int value)) { return null; }
            horizontalSpeed = value / 10f;
        }

        if ((flags & FlagUnkVector) != 0)
        {
            for (int i = 0; i < 3; i++)
            {
                if (!TryReadInt2b(data, ref offset, out _)) { return null; }
            }
        }

        if ((flags & FlagRotation) != 0)
        {
            for (int i = 0; i < 4; i++)
            {
                if (!TryReadInt2b(data, ref offset, out _)) { return null; }
            }
        }

        if ((flags & FlagDirection) != 0 && !TryReadInt2b(data, ref offset, out _)) { return null; }

        if ((flags & FlagEngineRpm) != 0)
        {
            // TENTHS, like hSpeed and direction and unlike everything else in this packet:
            // `obj["engineRPM"] = v.value / 10` (h1z1protocol.ts:762-766).
            if (!TryReadInt2b(data, ref offset, out int value)) { return null; }
            engineRpm = value / 10f;
        }

        // See FlagPosAndRot: eight, and nothing after them.
        if ((flags & FlagPosAndRot) != 0)
        {
            Span<int> posAndRot = stackalloc int[8];

            for (int i = 0; i < 8; i++)
            {
                if (!TryReadInt2b(data, ref offset, out int component)) { return null; }
                posAndRot[i] = component;
            }

            // ROUND 33 (r33-vehicles) — THE SEATED RIDER'S ONLY POSITION.
            //
            // These eight varints were read and thrown away, and that is why this server
            // believed "their own client sends no position while seated" (ZoneMount's own
            // comment, now corrected). the reference implementation's admin capture shows the opposite, at 45 Hz:
            // a seated player's channel-2 stream is flags 0x1201 in 1,898 of 1,898 packets for
            // the driver and in 92 of the 94 the passenger sent while aboard
            // (packets_1119_53544.log, transients 8dca / 9dca) — stance (0x1) + rotationRaw
            // (0x200) + PosAndRot (0x1000), and NO 0x2 position block at all. So with the 0x2
            // parser alone a rider's position stops the instant they sit down.
            //
            // PosAndRot[0..2] IS the world position, at the packer's /10000 scale
            // (packPositionUpdateData, ClientProtocol_1080/shared.ts:734-751). Proven against the
            // capture rather than assumed: line 2675's raw triple is
            // (-2213854, 5097085, -48872056), which at /10000 is (-221.39, 509.71, -4887.21) —
            // the driver aboard an Offroader whose own 0x79 the same second reports
            // (-229.09, 507.20, -4887.07). At /100 it would be (-22138, 50970, -488720), i.e. a
            // player 400 km outside a 4 km map, so the scale is not in doubt. [3] is 1.0 and
            // [4..7] track the rotation; only the first three are read here.
            //
            // ⚠️ The 0x2 block WINS when both are present (a 0x1fff full-state packet sets every
            // flag). Same value, coarser scale, and it is the field every other reader in this
            // server has always used.
            if (ReadPosAndRotPosition && x is null)
            {
                x = posAndRot[0] / PosAndRotScale;
                y = posAndRot[1] / PosAndRotScale;
                z = posAndRot[2] / PosAndRotScale;
            }
        }

        consumed = offset;
        return new Update(
            flags, sequence, stance, x, y, z, orientation, horizontalSpeed, verticalSpeed,
            engineRpm);
    }

    /// <summary>
    /// Where the <c>0x200</c> rotation quaternion lives inside a channel-2 payload, and what it
    /// says — the one thing <see cref="ZoneVisibility"/>'s forward sanitiser needs and the one
    /// thing <see cref="Parse"/> deliberately throws away (it reads the four varints into
    /// <c>out _</c> because nothing on the server has ever needed a remote player's facing).
    ///
    /// <para>
    /// <b>Why a byte SPAN and not just the values.</b> Sanitising a forwarded packet must not
    /// re-encode the fields around the one being fixed: the payload is the mover's own bytes and
    /// every other field — including ones this parser reads into <c>out _</c> and ones it may not
    /// understand at all — has to reach the viewer exactly as sent (<see cref="ZoneVisibility"/>'s
    /// <c>Forward</c> remarks). Returning the block's start and length lets the fix be a splice:
    /// prefix verbatim, four new varints, suffix verbatim.
    /// </para>
    /// <para>
    /// <b><paramref name="present"/> is false but <paramref name="start"/> is still meaningful</b>
    /// when the <c>0x200</c> bit is clear. That case is not "leave the rotation alone" — the
    /// client's decoder re-seeds its struct before every packet and the rotation seed is
    /// <c>DAT_142af41f0</c>, a literal <c>(0,0,0,0)</c> installed by <c>XORPS</c> at
    /// <c>0x14008aea0</c> — so an absent block is applied as a ZERO QUATERNION, which has norm 0
    /// and cannot be normalised. <paramref name="start"/> is then the offset the block WOULD have
    /// occupied (after <c>0x100</c> unkVector, before <c>0x400</c> direction), so a caller can
    /// insert one and set the flag bit.
    /// </para>
    /// <para>
    /// Returns false only on a truncated payload, exactly like <see cref="Parse"/>.
    /// </para>
    /// </summary>
    internal static bool TryLocateRotation(
        ReadOnlySpan<byte> data,
        out bool present,
        out int start,
        out int length,
        out int qx,
        out int qy,
        out int qz,
        out int qw)
    {
        present = false;
        start = 0;
        length = 0;
        qx = qy = qz = qw = 0;

        int offset = 0;

        if (!TryReadUInt16(data, ref offset, out ushort flags)
            || !TryReadUInt32(data, ref offset, out _)
            || !TryReadUInt8(data, ref offset, out _))
        {
            return false;
        }

        // The same field walk as Parse, in the same order, discarding everything. Kept as a
        // separate walk rather than folded into Parse so that Parse's output — which the speed
        // meter, the posture census and the world stream all read — cannot change shape because
        // the forward path wanted one more number.
        if ((flags & FlagStance) != 0 && !TryReadUInt2b(data, ref offset, out _)) { return false; }

        if ((flags & FlagPosition) != 0)
        {
            for (int i = 0; i < 3; i++)
            {
                if (!TryReadInt2b(data, ref offset, out _)) { return false; }
            }
        }

        if ((flags & FlagOrientation) != 0 && !TryReadSingle(data, ref offset, out _)) { return false; }
        if ((flags & FlagFrontTilt) != 0 && !TryReadInt2b(data, ref offset, out _)) { return false; }
        if ((flags & FlagSideTilt) != 0 && !TryReadInt2b(data, ref offset, out _)) { return false; }
        if ((flags & FlagAngleChange) != 0 && !TryReadInt2b(data, ref offset, out _)) { return false; }
        if ((flags & FlagVerticalSpeed) != 0 && !TryReadInt2b(data, ref offset, out _)) { return false; }
        if ((flags & FlagHorizontalSpeed) != 0 && !TryReadInt2b(data, ref offset, out _)) { return false; }

        if ((flags & FlagUnkVector) != 0)
        {
            for (int i = 0; i < 3; i++)
            {
                if (!TryReadInt2b(data, ref offset, out _)) { return false; }
            }
        }

        // The cursor is now exactly where the rotation block starts, whether or not one is here.
        start = offset;

        if ((flags & FlagRotation) == 0)
        {
            return true;
        }

        if (!TryReadInt2b(data, ref offset, out qx)
            || !TryReadInt2b(data, ref offset, out qy)
            || !TryReadInt2b(data, ref offset, out qz)
            || !TryReadInt2b(data, ref offset, out qw))
        {
            start = 0;
            qx = qy = qz = qw = 0;
            return false;
        }

        present = true;
        length = offset - start;
        return true;
    }

    /// <summary>
    /// The <c>0x200</c> rotation flag, for callers that need to set it when splicing a block in.
    /// </summary>
    internal const ushort RotationFlag = FlagRotation;

    /// <summary>The <c>0x001</c> stance flag, for the same reason.</summary>
    internal const ushort StanceFlag = FlagStance;

    /// <summary>
    /// Where the <c>0x001</c> stance varint lives, and what it says. The stance block is the FIRST
    /// optional field, so this is a much shorter walk than
    /// <see cref="TryLocateRotation"/> — but it is the more important of the two.
    ///
    /// <para>
    /// <b>Bit <c>0x01</c> of the stance is a hard validity gate in the client, decompiled
    /// 2026-08-16.</b> The applier <c>FUN_1404e25b0</c> calls <c>MotionRecord::IsValid</c>
    /// (vtable slot <c>+0x40</c> = <c>FUN_1417082e0</c>) and applies <b>nothing at all</b> when it
    /// returns 0 — and its very first test is
    /// <c>if ((state[0x118] &amp; 1) == 0) return 0;</c>. Everything after that is a NaN/Inf check
    /// (the bound <c>_DAT_142076f20</c> is <c>0x7f800000</c>, i.e. +Inf), so a finite-but-silly
    /// value passes and a cleared bit 0 does not.
    /// </para>
    /// <para>
    /// <b>And on a <c>0x1fff</c> packet the packet's stance is the ONLY source.</b>
    /// <c>FUN_140419810</c> skips its prefill-from-the-entity call (vtable <c>+0x1b0</c>) entirely
    /// when the flags equal <c>0x1fff</c>, so there is no previous stance to fall back on — the
    /// seed <c>FUN_141706500</c> leaves <c>+0x118</c> at 0. A full-state packet without bit 0 is
    /// therefore discarded outright rather than merged, which on the wire looks exactly like a
    /// player who is present, spawned, ACKed and simply never drawn.
    /// </para>
    /// </summary>
    internal static bool TryLocateStance(
        ReadOnlySpan<byte> data, out bool present, out int start, out int length, out uint stance)
    {
        present = false;
        start = 0;
        length = 0;
        stance = 0;

        int offset = 0;

        if (!TryReadUInt16(data, ref offset, out ushort flags)
            || !TryReadUInt32(data, ref offset, out _)
            || !TryReadUInt8(data, ref offset, out _))
        {
            return false;
        }

        start = offset;

        if ((flags & FlagStance) == 0)
        {
            return true;
        }

        if (!TryReadUInt2b(data, ref offset, out stance))
        {
            start = 0;
            stance = 0;
            return false;
        }

        present = true;
        length = offset - start;
        return true;
    }

    /// <summary>
    /// <see cref="Parse"/> plus the reference's own closing assertion —
    /// <c>if (offset != data.length)</c> → reject (<c>h1z1protocol.ts:733</c>), which the client
    /// enforces too: its outer 0x79 reader runs the handler only when the cursor is exactly at the
    /// end (<c>FUN_14038b610</c>, the <c>end - cursor &lt; 1</c> gate — one spare byte and the whole
    /// packet is dropped in silence).
    ///
    /// <para>
    /// Gap A in <c>docs/movement-findings.md</c>. <see cref="Parse"/> fails only on UNDERRUN, so a
    /// desync that leaves bytes OVER decodes "successfully" and is invisible — which is the exact
    /// signature this server would have to debug through a click test otherwise. Used by the boot
    /// self-checks, not on the hot path: a real client packet that trips it is a finding, but it is
    /// not worth dropping a movement sample over in production.
    /// </para>
    /// </summary>
    public static Update? ParseExact(ReadOnlySpan<byte> data)
    {
        Update? parsed = Parse(data, out int consumed);
        return parsed is not null && consumed == data.Length ? parsed : null;
    }

    private static bool TryReadUInt8(ReadOnlySpan<byte> data, ref int offset, out byte value)
    {
        if (offset >= data.Length) { value = 0; return false; }
        value = data[offset++];
        return true;
    }

    private static bool TryReadUInt16(ReadOnlySpan<byte> data, ref int offset, out ushort value)
    {
        if (offset + 2 > data.Length) { value = 0; return false; }
        value = (ushort)(data[offset] | (data[offset + 1] << 8));
        offset += 2;
        return true;
    }

    private static bool TryReadUInt32(ReadOnlySpan<byte> data, ref int offset, out uint value)
    {
        if (offset + 4 > data.Length) { value = 0; return false; }
        value = (uint)(data[offset] | (data[offset + 1] << 8)
            | (data[offset + 2] << 16) | (data[offset + 3] << 24));
        offset += 4;
        return true;
    }

    private static bool TryReadSingle(ReadOnlySpan<byte> data, ref int offset, out float value)
    {
        if (offset + 4 > data.Length) { value = 0f; return false; }
        value = BitConverter.ToSingle(data.Slice(offset, 4));
        offset += 4;
        return true;
    }

    /// <summary>
    /// uint2b: the low two bits of byte 0 are (byteCount - 1), the value is the whole thing
    /// shifted right by two.
    /// </summary>
    private static bool TryReadUInt2b(ReadOnlySpan<byte> data, ref int offset, out uint value)
    {
        value = 0;
        if (offset >= data.Length) { return false; }

        uint accumulated = data[offset];
        int extra = (int)(accumulated & 3);
        if (offset + extra + 1 > data.Length) { return false; }

        for (int i = 0; i < extra; i++)
        {
            accumulated += (uint)data[offset + i + 1] << ((i + 1) * 8);
        }

        value = accumulated >> 2;
        offset += extra + 1;
        return true;
    }

    /// <summary>
    /// int2b: bit 0 of byte 0 is the SIGN, bits 1-2 are the number of extra bytes, and the value
    /// is the whole thing shifted right by three.
    ///
    /// The shift must be LOGICAL. The reference uses `value >>>= 3` (h1z1protocol.ts:549); doing
    /// it arithmetically on a signed int makes any 4-byte varint whose top byte has bit 7 set
    /// sign-extend into a wrong result. Latent rather than active — captured position and speed
    /// fields all fit in three bytes — but wrong, and it is accumulated in a uint here for that
    /// reason.
    /// </summary>
    private static bool TryReadInt2b(ReadOnlySpan<byte> data, ref int offset, out int value)
    {
        value = 0;
        if (offset >= data.Length) { return false; }

        uint accumulated = data[offset];
        bool negative = (accumulated & 1) != 0;
        int extra = (int)((accumulated >> 1) & 3);
        if (offset + extra + 1 > data.Length) { return false; }

        for (int i = 0; i < extra; i++)
        {
            accumulated += (uint)data[offset + i + 1] << ((i + 1) * 8);
        }

        accumulated >>= 3;
        value = negative ? -(int)accumulated : (int)accumulated;
        offset += extra + 1;
        return true;
    }
}
