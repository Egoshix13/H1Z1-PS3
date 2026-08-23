using LoginServer.Data;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// LightweightToFullPc (0xda), LightweightToFullNpc (0xdb) and LightweightToFullVehicle (0xdc) —
/// promotes a placeholder entity to a full one.
///
/// <para>
/// Lightweight entities render and nothing more: you can walk through all of them. Collision,
/// interaction, looting and seating all live behind the full form. This is the packet that
/// turns scenery into an object the world can actually talk to.
/// </para>
///
/// <para>
/// <b>Source.</b> The 1087 schema is no help here — it declares <c>LightweightToFullNpc</c> as a
/// bare stub with no fields at all. This follows the reference's <c>fullNpcSchema</c>, per the
/// rule the vehicle packet established the hard way: opcodes from the client's registration
/// table, structure from the reference's packers.
/// </para>
///
/// <para>
/// <b>Everything optional is empty, deliberately.</b> Every array is written with a zero count
/// and every custom block in its shortest legal form. This packet has 85+ fields including
/// nested arrays and four length-prefixed blocks, and the failure mode for a single misaligned
/// field is a silent drop with no error — so the first version minimises the number of places
/// that can be wrong. Attachments, effect tags, resources, items and passengers are all
/// reachable from here once the skeleton is confirmed to land.
/// </para>
/// </summary>
internal static class ZoneFullEntity
{
    /// <summary>Reference default for <c>materialType</c>. Left at its default rather than
    /// zeroed — it is one of the few fields the reference gives a non-obvious value.</summary>
    private const uint DefaultMaterialType = 58;

    public static byte[] FullNpc(
        uint transientId, ulong characterId, uint materialType = DefaultMaterialType)
    {
        var w = new PacketWriter(1024);
        w.WriteUInt8(0xdb);
        WriteFullNpcBody(w, transientId, characterId, resources: null, materialType);
        return w.ToArray();
    }

    /// <summary>
    /// The vehicle form: the whole NPC body, then a vehicle tail. Same relationship the
    /// lightweight pair has — and the lesson from that pair is why the body is shared here from
    /// the start rather than re-spelled.
    /// </summary>
    public static byte[] FullVehicle(uint transientId, ulong characterId)
    {
        var w = new PacketWriter(1024);
        w.WriteUInt8(0xdc);
        WriteFullNpcBody(w, transientId, characterId);

        w.WriteUInt8(0);                     // engineState — 0 = off
        w.WriteUInt32(0);                    // unknownDword1
        w.WriteUInt32(0);                    // unknownArray1 count
        w.WriteUInt32(0);                    // unknownArray2 count
        w.WriteVector4(0f, 0f, 0f, 0f);      // unknownVector1
        w.WriteVector4(0f, 0f, 0f, 0f);      // unknownVector2
        w.WriteUInt8(0);                     // unknownByte3
        w.WriteUInt32(0);                    // passengers count — nobody aboard
        w.WriteUInt32(0);                    // unknownArray3 count
        w.WriteUInt32(0);                    // stats count
        w.WriteUInt32(0);                    // unknownArray4 count

        return w.ToArray();
    }

    /// <summary>
    /// <b>LightweightToFullPc (0xda)</b> — the PLAYER form, and the reply to
    /// <c>Character.FullCharacterDataRequest</c>.
    ///
    /// <para>
    /// <b>Why this exists at all.</b> Wave 3 shipped remote players as lightweight-only and named
    /// the omission (ZoneVisibility.cs:230-244). The 2026-08-16 click test then caught the real
    /// 1087 client asking for the promotion by name: three inbound
    /// <c>0f 45 &lt;u64 characterId&gt;</c> packets in <c>out/server.log</c> (lines 1399, 13793,
    /// 13795), and two of the three ids — <c>0x7100000000000001</c> and
    /// <c>0x7100000000000003</c> — are EXACTLY the character ids of remote players the server had
    /// just spawned to that client with AddLightweightPc. The client parsed 0xd6, created the
    /// entity, asked for its full form, and was stonewalled.
    /// </para>
    /// <para>
    /// <b>Shape.</b> <c>fullPcSchema</c>, from the 1087 port
    /// (<c>port/ClientProtocol_1087/shared.ts:2307</c>, bound to opcode <c>0xda</c> at
    /// <c>base.ts:3167</c>) — NOT the 1080/2016 table. Content and ordering follow the reference's
    /// <c>Character2016.OnFullCharacterDataRequest</c> (entities/character.ts:2058-2079): the same
    /// four things it fills in are the four filled in here — <c>transientId</c>,
    /// <c>attachmentData</c>, <c>headActor</c>/<c>hairModel</c>, and the <c>positionUpdate</c>
    /// carrying the character's CURRENT position. Its own comment on that last one is the reason
    /// this packet is worth sending: <c>position: this.state.position // trying to fix invisible
    /// characters/vehicles until they move</c>.
    /// </para>
    /// <para>
    /// <b>Everything else is empty, deliberately</b> — the same discipline as
    /// <see cref="WriteFullNpcBody"/> above, and for the same reason: 85+ fields, five
    /// length-prefixed blocks, and a silent drop for one misaligned byte.
    /// </para>
    /// <para>
    /// <b>⚠️ remoteWeapons IS EMPTY ON PURPOSE, and that is a fix rather than a gap.</b> The
    /// reference had to add <c>MANNEQUIN_SUPPRESS_REMOTE_WEAPONS</c> because a populated array
    /// always contains Fists and the client's remote-weapon system re-attaches Fists'
    /// <c>Weapon_Empty.adr</c> into slot 7 OVER whatever the equipment packet put in the hands —
    /// see <see cref="ZoneMannequin"/>'s class remarks, where this cost a round. This server has no
    /// remote-weapon system to populate it from, so the empty array is both the honest state and
    /// the safe one. It also means the reference's follow-up <c>Update.SwitchFireMode</c> loop
    /// (character.ts:2082-2094, one per loadout weapon) has nothing to iterate and is correctly
    /// absent.
    /// </para>
    /// <para>
    /// <b>THE RISK THIS TAKES, named so it is the first thing checked: an EMPTY <c>resources</c>
    /// block.</b> The reference sends <c>pGetResources()</c> here (character.ts:2067) — health,
    /// stamina, bleeding — and a FULL character the client believes has no health resource is a
    /// plausible way to be promoted and then hidden as a corpse. It is left empty anyway, on
    /// evidence rather than laziness: the reference's own container reply sends
    /// <c>resources: { data: [] }</c> (zonepackethandlers.ts:2472), and this file's
    /// <see cref="FullNpc"/>/<see cref="FullVehicle"/> have shipped an empty block since they were
    /// written, with vehicles rendering on the real client throughout. If a promoted player turns
    /// invisible or reads as dead, THIS is the lever. Filling it means the <c>resourceId</c> +
    /// <c>characterResourceData</c> pair from ClientProtocol_1087/shared.ts:1762 — which is NOT the
    /// same field order as <see cref="ZoneSendSelf"/>'s <c>WriteCharacterResources</c>, so that
    /// writer must not be reused for it by analogy.
    /// </para>
    /// <para>
    /// <b>Rotation.</b> The <c>positionUpdate</c> is packed through
    /// <see cref="ZoneMannequin.WritePositionUpdate"/> — the writer whose flag order, varint form
    /// and centimetre scale are asserted at every boot against this server's own inbound parser
    /// (<see cref="ZoneMannequin.SelfCheck"/>). Bearing is 0 for the same reason
    /// <see cref="ZonePlayers.RemotePlayer"/> writes an identity quaternion: the real facing
    /// arrives milliseconds later on the forwarded 0x79 stream, and synthesising one here would
    /// invent a value the next packet overwrites.
    /// </para>
    /// </summary>
    public static byte[] FullPc(
        uint transientId,
        string headActor,
        string hairModel,
        IReadOnlyList<EquipmentAttachment> attachments,
        float x,
        float y,
        float z,
        uint stance,
        uint gender = GenderModels.Male)
    {
        var w = new PacketWriter(1024);
        w.WriteUInt8(0xda);

        w.WriteBool(false);                  // useCompression — the client accepts plain bytes

        // fullPcData — a byteswithlength block, so its u32 byte length is patched in once the
        // body below is complete. Everything from here to the patch is INSIDE that length.
        int at = w.ReserveUInt32();
        int start = w.Position;

        w.WriteUInt2b(transientId);          // ties this to the AddLightweightPc already sent
        w.WriteUInt32(0);                    // unknownDword1
        w.WriteUInt32(0);                    // unknownDword2
        w.WriteUInt32(0);                    // unknownDword3
        w.WriteUInt32(1);                    // unknownDword4 — schema default 1, not 0

        // The SAME array the equipment packet writes, from the SAME outfit list. See
        // ZoneCharacterEquipment.WriteAttachmentArray.
        //
        // ROUND 22 — and it carries the subject's GENDER for the same reason, because this is the
        // packet that dresses a REMOTE player on somebody else's screen: headActor below is
        // already the subject's own (SurvivorFemale_Head_03.adr for a female character), so
        // without the gender the array beneath it would be male attachments under a female head —
        // the very mismatch that empties an attachment group. Defaults to male so the frozen
        // --dump-remoteplayer bytes do not move.
        ZoneCharacterEquipment.WriteAttachmentArray(w, attachments, gender);

        w.WriteString(headActor);            // headActor
        w.WriteString(hairModel);            // hairModel

        // NOTE: the reference sends an `eyeActor` key here (character.ts:2065). There is no such
        // field in fullPcSchema — the only eyeActor in the whole schema file is in
        // lightWeightNpcSchema — so that key is inert on the wire and nothing goes here.
        w.WriteUInt32(0);                    // unknownDword5
        w.WriteUInt32(0);                    // unknownDword6
        w.WriteUInt32(0);                    // unknownDword7

        for (int i = 0; i < 6; i++)
        {
            w.WriteString(string.Empty);     // unknownString3..unknownString8
        }

        w.WriteUInt32(0);                    // unknownDword8

        // unknownData1 — an inline schema, so its three dwords sit in the stream with no count
        // or length of their own.
        w.WriteUInt32(0);                    // unknownData1.unknownDword1
        w.WriteUInt32(0);                    // unknownData1.unknownDword2
        w.WriteUInt32(0);                    // unknownData1.unknownDword3

        w.WriteUInt32(0);                    // effectTags count
        w.WriteUInt32(0);                    // unknownDword9
        w.WriteUInt32(0);                    // unknownDword10
        w.WriteUInt32(0);                    // unknownDword11
        w.WriteUInt32(0);                    // unknownDword12
        w.WriteUInt32(0);                    // unknownDword13
        w.WriteUInt32(3);                    // materialType — schema default 3, not 0
        w.WriteBool(false);                  // unknownBool1
        w.WriteBool(false);                  // unknownBool2
        w.WriteBool(false);                  // unknownBool3
        w.WriteUInt32(0);                    // unknownDword15

        WriteEmptyArrayBlock(w);             // unknownArray1 (locksBaseRelated)
        WriteEmptyArrayBlock(w);             // resources
        WriteEmptyArrayBlock(w);             // unknownArray2 (effects)
        WriteEmptyArrayBlock(w);             // unknownArray3
        WriteEmptyArrayBlock(w);             // remoteWeapons — see the remarks

        w.PatchUInt32(at, (uint)(w.Position - start));

        // OUTSIDE the length block, in the schema's own order.
        ZoneMannequin.WritePositionUpdate(w, x, y, z, bearing: 0f, stance: stance);

        w.WriteUInt8(0);                     // unknownByte1
        w.WriteUInt8(0);                     // unknownByte2
        w.WriteUInt64(0);                    // unknownQword1
        w.WriteUInt32(0);                    // stats count
        w.WriteUInt32(0);                    // remoteWeaponExtra count

        return w.ToArray();
    }

    /// <summary>
    /// <c>Character.WeaponStance</c> (<c>0f 20</c>) — the posture half of the
    /// FullCharacterDataRequest reply, sent straight after the promotion exactly as the reference
    /// does (entities/character.ts:2096-2099).
    ///
    /// <para>
    /// Layout from the 1087 port (<c>port/ClientProtocol_1087/character.ts:601-609</c>): a u64
    /// characterId and a u32 stance. The sub-opcode is ONE byte — <c>0f 20</c>, not
    /// <c>0f 20 00</c> — per the width correction at
    /// docs/ghidra-knowledge/01-protocol-opcode-authority.md:202-218 and confirmed by the client's
    /// own <c>0f 45 &lt;guid&gt;</c> requests being 10 bytes on the wire, not 11.
    /// </para>
    /// </summary>
    public static byte[] WeaponStance(ulong characterId, uint stance)
    {
        var w = new PacketWriter(16);
        w.WriteUInt8(0x0f);
        w.WriteUInt8(0x20);
        w.WriteUInt64(characterId);
        w.WriteUInt32(stance);
        return w.ToArray();
    }

    internal static void WriteFullNpcBody(PacketWriter w, uint transientId, ulong characterId) =>
        WriteFullNpcBody(w, transientId, characterId, resources: null, DefaultMaterialType);

    /// <summary>
    /// <paramref name="resources"/> is the round-33 addition: the <c>fullNpcSchema</c>'s
    /// <c>resources</c> block, written INLINE in the <c>0xdc</c> instead of as an empty array.
    /// <c>null</c> keeps the empty block every caller wrote before round 33, so an NPC's bytes are
    /// untouched. See <see cref="WriteResourceBlock"/> for the layout and the captured evidence.
    /// </summary>
    internal static void WriteFullNpcBody(
        PacketWriter w, uint transientId, ulong characterId,
        IReadOnlyList<(uint ResourceId, uint ResourceType, uint Value)>? resources) =>
        WriteFullNpcBody(w, transientId, characterId, resources, DefaultMaterialType);

    /// <summary>
    /// The material-aware form. Most NPCs retain the reference default of 58; model-backed world
    /// objects such as doors pass their own material so the client chooses the correct impact
    /// effect instead of treating the mesh as flesh.
    /// </summary>
    internal static void WriteFullNpcBody(
        PacketWriter w, uint transientId, ulong characterId,
        IReadOnlyList<(uint ResourceId, uint ResourceType, uint Value)>? resources,
        uint materialType)
    {
        w.WriteUInt2b(transientId);          // transientId — ties this to the lightweight entity
        w.WriteUInt32(1);                    // unknownDword1
        w.WriteUInt32(1);                    // unknownDword2
        w.WriteUInt32(1);                    // unknownDword3

        w.WriteUInt32(0);                    // attachmentData count
        w.WriteString(string.Empty);         // unknownString1
        w.WriteString(string.Empty);         // unknownString2
        w.WriteUInt32(1);                    // unknownDword4
        w.WriteSingle(1f);                   // unknownFloat1
        w.WriteUInt32(1);                    // unknownDword5
        w.WriteUInt32(1);                    // unknownDword6
        w.WriteUInt32(1);                    // unknownDword7
        w.WriteUInt32(0);                    // effectTags count

        // unknownData1 — an inline schema, so its fields sit in the stream with no count or
        // length of their own.
        w.WriteUInt32(1);                    // unknownData1.unknownDword1
        w.WriteString(string.Empty);         // unknownData1.unknownString1
        w.WriteString(string.Empty);         // unknownData1.unknownString2
        w.WriteUInt32(1);                    // unknownData1.unknownDword2
        w.WriteString(string.Empty);         // unknownData1.unknownString3

        w.WriteVector4(0f, 0f, 0f, 0f);      // unknownVector4
        w.WriteUInt32(1);                    // unknownDword8
        w.WriteUInt64(characterId);          // characterId

        // targetData: a single flag byte, and the payload after it exists only when the flag is
        // set. 0 means the rest is absent — not zeroed.
        w.WriteUInt8(0);                     // targetData.useTargetData = false

        w.WriteUInt32(0);                    // unknownArray1 count
        w.WriteUInt32(0);                    // unknownArray2 count
        w.WriteUInt32(0);                    // unknownDword9
        w.WriteUInt32(0);                    // unknownDword10
        w.WriteVector4(0f, 0f, 0f, 0f);      // unknownVector5
        w.WriteUInt32(0);                    // unknownDword11
        w.WriteUInt32(0);                    // unknownDword12
        w.WriteUInt32(0);                    // unknownDword13
        w.WriteUInt32(0);                    // unknownDword14
        w.WriteUInt32(0);                    // unknownDword15
        w.WriteUInt32(0);                    // descriptionId
        w.WriteUInt32(0);                    // unknownDword17
        w.WriteUInt8(0);                     // unknownByte1
        w.WriteUInt8(0);                     // unknownByte2
        w.WriteUInt32(0);                    // unknownDword18
        w.WriteUInt32(0);                    // unknownDword19
        w.WriteUInt32(materialType);         // materialType
        w.WriteUInt64(0);                    // unknownQword1

        WriteEmptyArrayBlock(w);             // unknownArray3 (locks)
        WriteResourceBlock(w, resources);    // resources
        WriteEmptyArrayBlock(w);             // unknownArray4 (effects)
        WriteEmptyArrayBlock(w);             // unknownArray5
        WriteEmptyArrayBlock(w);             // remoteWeapons — a custom packer in the reference,
                                             // but its whole body is one length-prefixed empty
                                             // array, so it is the same bytes.

        // itemsData — length-prefixed like the blocks above, but it carries a trailing dword
        // INSIDE the length, after the array. That extra field is the one thing distinguishing
        // it from the others and the easiest to drop.
        int at = w.ReserveUInt32();
        int start = w.Position;
        w.WriteUInt32(0);                    // items count
        w.WriteUInt32(0);                    // itemsData.unknownDword1
        w.PatchUInt32(at, (uint)(w.Position - start));

        w.WriteUInt32(0);                    // unknownDword21
    }

    /// <summary>
    /// A <c>byteswithlength</c> block whose entire content is one empty array: a u32 byte length
    /// covering what follows, then the array's u32 count of zero. Eight bytes, and the length is
    /// 4 — the count's own size — not 0.
    /// </summary>
    private static void WriteEmptyArrayBlock(PacketWriter w)
    {
        w.WriteUInt32(sizeof(uint));         // byte length of the content below
        w.WriteUInt32(0);                    // array count
    }

    /// <summary>
    /// <b>ROUND 33 (r33-vehicles) — the <c>resources</c> block of <c>fullNpcSchema</c>, written
    /// with content instead of as an empty array.</b> <c>null</c> or an empty list writes exactly
    /// what <see cref="WriteEmptyArrayBlock"/> wrote before, so nothing that does not pass
    /// resources changes by a byte.
    ///
    /// <para>
    /// <b>The bytes, from the reference implementation's admin capture</b>
    /// (<c>out\ingest-admin-20260822-part1\packets_1119_53544.log:2836</c>, the BR Offroader's
    /// 1,055-byte <c>0xdc</c>, and <c>packets_1118_62892.log:1728</c>, the lobby car's 995-byte
    /// one — the block is identical in both bar the CONDITION value):
    /// </para>
    /// <code>
    ///   04000000 00000000            unknownArray3 (locks): length 4, count 0
    ///   c0000000 02000000            resources: length 192 = 4 + 2 x 94, count 2
    ///   00000000                       row 0 outer dword
    ///   8c010000 32000000 00000000     resourceId 396 FUEL, resourceType 50, unknownArray1 0
    ///   10270000 [72 bytes of 0]       value 10,000, then 8 dwords + 5 qwords + 2 bytes
    ///   01000000                       row 1 outer dword
    ///   31020000 01000000 00000000     resourceId 561 CONDITION, resourceType 1, array 0
    ///   11830100 [72 bytes of 0]       value 99,089 (the lobby car: a0860100 = 100,000)
    /// </code>
    /// <para>
    /// <b>⚠️ The outer dword is 0 then 1, and that is NOT the resourceType.</b> the reference's
    /// standalone <c>ResourceEvent</c> (<c>8e 00</c>) writes the TYPE there — the same two rows
    /// go out at line 2845 as <c>32000000 8c010000 32000000</c> — while inside the
    /// <c>0xdc</c> the same rows read <c>00000000 8c010000 32000000</c> and
    /// <c>01000000 31020000 01000000</c>. 0 then 1 is consistent with an array INDEX and
    /// inconsistent with the type; both readings agree on the bytes for a FUEL-then-CONDITION
    /// pair, which is the only pair either capture contains, so the index reading is written and
    /// flagged. Do not "fix" this to the resourceType without a capture that separates them.
    /// </para>
    /// </summary>
    private static void WriteResourceBlock(
        PacketWriter w, IReadOnlyList<(uint ResourceId, uint ResourceType, uint Value)>? resources)
    {
        if (resources is null || resources.Count == 0)
        {
            WriteEmptyArrayBlock(w);
            return;
        }

        // 4 for the count + 94 per row: outer dword, then resourceId, resourceType,
        // unknownArray1 count, value, 8 dwords, 5 qwords, 2 bytes = 4 + 90.
        w.WriteUInt32((uint)(sizeof(uint) + (resources.Count * ResourceRowBytes)));
        w.WriteUInt32((uint)resources.Count);

        for (int i = 0; i < resources.Count; i++)
        {
            (uint id, uint type, uint value) = resources[i];

            w.WriteUInt32((uint)i);          // outer dword — see the remarks: 0, 1, ... in the
                                             // capture, and NOT the resourceType the 8e00 form
                                             // writes in the same slot
            w.WriteUInt32(id);               // characterResourceData.resourceId
            w.WriteUInt32(type);             // characterResourceData.resourceType
            w.WriteUInt32(0);                // characterResourceData.unknownArray1 count
            w.WriteUInt32(value);            // characterResourceData.value

            for (int d = 0; d < 8; d++) { w.WriteUInt32(0); }   // unknownDword1..8
            for (int q = 0; q < 5; q++) { w.WriteUInt64(0); }   // unknownQword1..5

            w.WriteUInt8(0);                 // unknownByte1
            w.WriteUInt8(0);                 // unknownByte2
        }
    }

    /// <summary>94 — the per-row width the captured 192-byte block divides into exactly.</summary>
    internal const int ResourceRowBytes = 94;
}
