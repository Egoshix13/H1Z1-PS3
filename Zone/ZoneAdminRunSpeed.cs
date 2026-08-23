using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// <b>No longer an experiment — this is the reference server's own speed packet, and it is the
/// ONLY one it sends.</b>
///
/// <para>
/// <b>2026-08-21, from the capture (7 sessions out of 7, both zone ports).</b> Every RC4-correct
/// session in <c>out/zonedecode_{gas,entities,menu}/samples_*_s2c.txt</c> contains exactly one
/// <c>cAdminCommandPacketIdRunSpeed</c> and it is byte-identical every time:
/// </para>
/// <code>
///   09 c6 04 | 00 00 00 00        Command.RunSpeed { runSpeed: 0.0f }
/// </code>
/// <para>
/// <c>zonedecode_menu/timeline_all.txt</c> puts it in the login burst (t=17.223 s on session
/// 1118:64205, between <c>AddLightweightNpc</c> and <c>UpdateRewardAndGrinderState</c>) — the
/// ClientIsReady reply group, which is where <see cref="ZoneClientReady"/> already sent it from.
/// The same capture contains <b>zero</b> <c>ClientUpdate.ModifyMovementSpeed</c>.
/// </para>
/// <para>
/// <b>Runs 1-3 of the old experiment are not contradicted — they were asking a different
/// question.</b> They sent 20.0 and looked for the character to speed up. The reference sends
/// 0.0, which cannot be a multiplier or an absolute speed (the reference's players move), so this packet is
/// a CLEAR of any run-speed override rather than a lever. "Nothing happened" was the correct
/// answer to the wrong value; the packet still belongs on the wire because the reference puts it
/// there.
/// </para>
/// <para>
/// Enabled through <see cref="ZoneSpeed.CaptureRunSpeedParity"/> so the whole speed wave has one
/// switch per behaviour and this one is named in the boot self-check.
/// </para>
///
/// <para>
/// ------------------------------- ORIGINAL EXPERIMENT NOTES -------------------------------
/// </para>
///
/// <para>
/// <b>The opcode is no longer a guess.</b> It was read out of the client's
/// registration table at <c>140ad9011</c>:
/// </para>
/// <code>
///   MOV  RCX, 0x4c6000900
///   LEA  R8,  [0x1421a3000]   ; "cAdminCommandPacketIdRunSpeed"
///   CALL 0x140add2e0          ; register
/// </code>
/// <para>
/// The packed id decodes as <c>sub = value >> 24</c>, <c>base = (value >> 8) &amp;
/// 0xff</c>. Confirmed on a known case: <c>ShowDialog</c> registers as
/// <c>0x1000900</c> -> sub <c>0x01</c>, base <c>0x09</c>, and the schema
/// independently declares <c>Command_ShowDialog = 0x9 0x1:u16</c>.
/// </para>
/// <para>
/// So RunSpeed is <b>base 0x09, sub 0x04c6</b>. It is registered twice, once
/// under <c>0x09</c> (<c>0x4c6000900</c>) and once under <c>0x0a</c>
/// (<c>0x4c6000a00</c>), with different third arguments.
/// </para>
///
/// <para>
/// <b>Why the original test failed, and why runs 1-2 failed.</b> The schema
/// declares <c>Command_RunSpeed</c> at <c>0x9 0xc604:u16</c>. The base was
/// right all along; <c>0xc604</c> is <c>0x04c6</c> with the bytes swapped.
/// Pushed through a little-endian u16 writer it goes out as <c>04 c6</c> where
/// the client wants <c>c6 04</c> — so the packet was never dispatched, and the
/// silence recorded as "refuted in-world" proved nothing.
/// </para>
/// <para>
/// Runs 1 and 2 of this experiment were wrong for a different reason and are
/// retracted as evidence about RunSpeed: they used base <c>0x0a</c> with sub
/// <c>0xd3</c>/<c>0xd4</c>, inferred from the symbol's ordinal (211) in the
/// admin string table. That inference is simply false for this enum — admin
/// sub-opcodes are large and non-sequential (<c>0x04c6</c> = 1222 against 296
/// members), so ordinal order does not give them. Declaration order works for
/// the tables the schema anchors; it does not work here.
/// </para>
///
/// <para>
/// <b>One variable per run.</b> Change one constant, rebuild via
/// <c>run.ps1</c> (which refuses to start on a stale build), run once.
/// </para>
/// </summary>
internal static class ZoneAdminRunSpeed
{
    /// <summary>
    /// ON, because the reference sends this packet in every single session. One flip
    /// (<see cref="ZoneSpeed.CaptureRunSpeedParity"/>) removes it again; the freeze fingerprint
    /// to watch for is documented on that switch.
    /// </summary>
    public const bool Enabled = ZoneSpeed.CaptureRunSpeedParity;

    /// <summary>CommandBase. Read from the registration table, not inferred.</summary>
    public const byte Base = 0x09;

    /// <summary>
    /// Read from the registration table. Goes on the wire little-endian as
    /// <c>c6 04</c> — the byte order is the whole point of this run.
    /// </summary>
    public const ushort SubOpcode = 0x04c6;

    /// <summary>
    /// <b>0.0 — the capture's value, not a choice.</b> All seven sessions carry
    /// <c>09 c6 04 00 00 00 00</c>. The TS 1087 packer
    /// (<c>ClientProtocol_1087/command.ts:674</c>) declares
    /// <c>Command.RunSpeed { runSpeed: float, defaultValue: 0.0 }</c>, so this is also exactly
    /// what an unparameterised <c>sendData</c> emits on the reference — consistent with it being
    /// a clear rather than a lever.
    ///
    /// <para>
    /// <b>⚠️ Do not "test" this by raising it.</b> <see cref="ZoneSpeed.SelfCheck"/> asserts the
    /// built bytes against the seven captured ones and prints ⚠ if they diverge; the way to
    /// experiment with speed now is <c>/speed &lt;x&gt;</c>, which is reversible.
    /// </para>
    /// </summary>
    public const float Speed = 0.0f;

    /// <summary>
    /// Base (u8) then sub-opcode as u16 LITTLE-ENDIAN, the same wire shape every
    /// other multi-byte zone opcode uses here: <c>09 c6 04</c>, never
    /// <c>09 04 c6</c>.
    /// </summary>
    public static byte[] Build()
    {
        var w = new PacketWriter(16);

        w.WriteUInt8(Base);
        w.WriteUInt8((byte)(SubOpcode & 0xff));
        w.WriteUInt8((byte)(SubOpcode >> 8));

        // Still a guess: a single float is the smallest plausible body for a
        // speed command. If the opcode is now right and nothing happens, this
        // is the next thing to vary — and the registration's other arguments
        // (RDX/R9) are where the signature should be recoverable.
        w.WriteSingle(Speed);

        return w.ToArray();
    }
}
