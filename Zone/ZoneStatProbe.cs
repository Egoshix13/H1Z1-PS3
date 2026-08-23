using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// ClientUpdate_UpdateStat (0x11 0x0005) — a single stat, pushed on its own.
///
/// <para>
/// <b>Why this is not a re-run of a settled question.</b> `stats3` inside SendSelfToClient is
/// settled as ignored end-to-end, and that stands: it was tested on a packet that demonstrably
/// arrives, twice, including a crouch probe with no second gate. What was never tested is
/// whether the client has a <i>different</i> route into its stat table. It does. The client
/// registers two dedicated stat packets that this project has never sent and that appear
/// nowhere in the notes:
/// </para>
/// <list type="bullet">
/// <item><c>0x11 0x0005</c> <c>cClientUpdatePacketIdUpdateStat</c></item>
/// <item><c>0x0f 0x0040</c> <c>cCharacterPacketIdUpdateStat</c></item>
/// </list>
/// <para>
/// Both sit below the <c>0x0031</c> schema shift, so their opcodes are trustworthy without
/// further work. A dedicated per-stat update is a far more plausible way into a live stat table
/// than a bulk list inside the spawn payload — the bulk list is plausibly only read at character
/// construction, which would explain every negative result to date without requiring the table
/// to be unreachable.
/// </para>
///
/// <para>
/// <b>The probe.</b> <c>CrouchSpeedModifier</c>, deliberately, not
/// <c>SprintSpeedModifier</c>. Sprint has a second gate — <c>FUN_1409234f0</c> needs the
/// client's own input byte at <c>+0x8D0 >= 0x80</c> as well as the stat — so a null result
/// there would not distinguish "the packet did not land" from "the other gate is shut". Crouch
/// has no second gate. It is the same reasoning that made crouch the right stats3 probe.
/// </para>
/// <para>
/// The value is deliberately absurd. The client's own default is 0.7, so crouching is normally
/// slower than standing. At 5.0 the character should crouch FASTER than it walks, which is a
/// yes/no an owner can report by feel in ten seconds without any measurement.
/// </para>
///
/// <para>
/// <b>Reading the result.</b> Crouch gets faster => the dedicated stat route works, the stat
/// table is reachable after all, and <c>SprintSpeedModifier</c> becomes worth one run. Nothing
/// changes => this route is dead too, and the remaining explanation is the name-hash keying
/// already noted in CLAUDE.md, which needs a debugger rather than another packet.
/// </para>
/// </summary>
internal static class ZoneStatProbe
{
    /// <summary>
    /// Off. This is an experiment, not gameplay, and it is parked rather than deleted: the
    /// packet builder and the reasoning are worth keeping for whenever the stat table is worth
    /// another look. It is not on the path to a complete game.
    /// </summary>
    public const bool Enabled = false;

    /// <summary>StatId.CrouchSpeedModifier, from the client's own table (docs/stat-ids.txt).</summary>
    private const uint CrouchSpeedModifier = 4;

    /// <summary>Absurd on purpose — see the class note. The client's default is 0.7.</summary>
    private const float ProbeValue = 5.0f;

    /// <summary>
    /// Sub-opcode 0x0005, little-endian, so the packet opens <c>11 05 00</c>.
    ///
    /// <para>
    /// The body is <c>statSchema</c>: a u32 stat id, then a u8 type tag selecting the pair that
    /// follows — 0 for two u32s, 1 for two floats. This is the same encoding the stats3 entries
    /// in <see cref="ZoneSendSelf"/> already use, so it is not a fresh guess; it is a layout
    /// this server has been writing correctly all along, in a packet that was never read.
    /// </para>
    /// </summary>
    public static byte[] UpdateStat(uint statId, float baseValue, float modifier)
    {
        var w = new PacketWriter(16);

        w.WriteUInt8(0x11);
        w.WriteUInt8(0x05);
        w.WriteUInt8(0x00);

        w.WriteUInt32(statId);      // statId
        w.WriteUInt8(1);            // variabletype8 tag: 1 = float pair
        w.WriteSingle(baseValue);   // base
        w.WriteSingle(modifier);    // modifier

        return w.ToArray();
    }

    /// <summary>The one packet this probe sends. Exactly one stat, so a result is unambiguous.</summary>
    public static byte[] Build() => UpdateStat(CrouchSpeedModifier, ProbeValue, 0f);
}
