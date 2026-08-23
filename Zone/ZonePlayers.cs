using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// AddLightweightPc (0xd6) — another player character in the world.
///
/// <para>
/// The last of the four entity-spawn packets to be implemented. NPCs, vehicles and loot all
/// went in earlier; this is what puts a second <i>person</i> in the world, and it is the packet
/// a real player list would be built on.
/// </para>
///
/// <para>
/// <b>The body is NOT the NPC body.</b> A PC carries an identity block where an NPC carries a
/// pet name and model strings, and it ends with mount state and flags rather than the NPC's
/// tail dwords. The two are separate schemas in the reference, unlike the vehicle which really
/// is the NPC body plus a tail — so this one is written out longhand deliberately.
/// </para>
///
/// <para>
/// Several defaults here are non-obvious and are the reference's, not zeros. It flags three of
/// them as fields that "mess with the fullcharacter packet" if wrong, so they are kept exactly:
/// <c>unknownByte1</c> = 2, <c>unknownDword1</c> = 270, <c>unknownFloat1</c> = 4.7. The two
/// mount fields default to <c>0xffffffff</c> rather than 0 — that is "no mount", where 0 would
/// mean seat 0 of a vehicle that does not exist.
/// </para>
/// </summary>
internal static class ZonePlayers
{
    /// <summary>Reference <c>ModelIds.SURVIVOR_MALE_HEAD_01</c> — the same model the player
    /// character uses, so this reads as another survivor rather than an NPC.</summary>
    private const uint SurvivorMaleHead01 = 9469;

    /// <summary>
    /// Reference <c>ModelIds.SURVIVAL_FEMALE_HEAD_01</c> (<c>enums.ts:232</c>) — and the id
    /// <see cref="Login.CharacterAppearance"/> already picks for head types 3, 4 and 6.
    ///
    /// <para>
    /// ROUND 22. <c>actorModelId</c> below was the male constant for EVERY remote player, so a
    /// female character was drawn on other people's screens as a man wearing her clothes: the
    /// reference derives a character's gender FROM this field
    /// (<c>basefullcharacter.ts:61 getGender</c>), so declaring the wrong one here is declaring
    /// the wrong gender to every viewer, and the <c>LightweightToFullPc</c> that follows then
    /// hangs female attachments on a male base actor — an empty attachment group, the same defect
    /// as the pregame menu one.
    /// </para>
    /// </summary>
    private const uint SurvivorFemaleHead01 = 9474;

    /// <summary>Distinct high nibble: items 0x4, NPCs 0x5, vehicles 0x6, players 0x7.</summary>
    private const ulong GuidBase = 0x7000000000000000UL;

    /// <summary>Continues past the NPC (1..) and vehicle (100..) blocks — transient ids are a
    /// per-zone space shared by every entity type.</summary>
    private const uint TransientIdBase = 200;

    /// <summary>
    /// <c>unknownQword1</c>, described in the reference as possibly the character state. Left at
    /// its documented default rather than zeroed, since a zero here is not known to be valid.
    /// </summary>
    private const ulong CharacterState = 0x0100000000100000UL;

    private static readonly (float X, float Y, float Z, string Name)[] Spawns =
    [
        (-32.26f - 7f, 33.4f, 290.21f + 9f, "Wanderer"),
    ];

    public static List<byte[]> Build()
    {
        var packets = new List<byte[]>(Spawns.Length);

        for (int i = 0; i < Spawns.Length; i++)
        {
            (float x, float y, float z, string name) = Spawns[i];
            packets.Add(Build(GuidBase + (ulong)i + 1, TransientIdBase + (uint)i, name, x, y, z));
        }

        return packets;
    }

    /// <summary>
    /// ⚠️ <b>OFF-SWITCH (law 10) — the capture-backed mount fields.</b> True makes the LIVE
    /// remote-player path write <c>mountSeatId = 0xffffffff</c> and
    /// <c>mountRelatedDword1 = 0xffffffff</c> instead of 0/0.
    ///
    /// <para>
    /// <b>The evidence, and why it beats the argument written directly below this.</b>
    /// <c>RemotePlayer</c>'s remarks argue at length for 0/0 and cite the reference implementation's TypeScript:
    /// <c>pGetLightweightPC</c> (entities/character.ts:1132-1148) computes
    /// <c>mountSeatId = mountSeatId == -1 ? 0 : mountSeatId</c>, so an unmounted player serialises
    /// zeros. That is what the reference's SOURCE does. It is not what the reference server does. The round-20 decode of
    /// the reference's live wire — <c>research/wave20260820\entities_layouts.md</c> §2.2, defect row 1
    /// — found <b>11 out of 11</b> <c>AddLightweightPc</c> packets, across three sessions and six
    /// different players, carrying <c>mountGuid = 0</c>, <c>mountSeatId = 0xffffffff</c>,
    /// <c>mountRelatedDword1 = 0xffffffff</c>. The <c>-1 → 0</c> conversion is not in the binary he
    /// is running, exactly like the <c>kotkgasmanager.ts</c> divergence the gas wave hit. Law 1:
    /// the capture outranks the TypeScript.
    /// </para>
    /// <para>
    /// <b>Recommended ON.</b> The client's <c>0xd6</c> handler stores these fields and does nothing
    /// else with them for an unmounted player (round-18 click 2 refuted the mount-field
    /// invisibility theory by decompile: <c>FUN_140535570</c> only stores and logs), so this is
    /// low-risk — but it is the difference between "what a working 2017 server sends" and "what a
    /// port of somebody's newer source sends", and the whole point of the capture was to stop
    /// guessing. Flip to false to revert exactly.
    /// </para>
    /// <para>
    /// <b>Named delta:</b> <c>--dump-remoteplayer</c>'s live AddLightweightPc, 8 bytes at the two
    /// mount dwords, 0x00000000 → 0xffffffff each. <c>--dump-world</c> is UNTOUCHED: the Wanderer
    /// fallback took the <c>mounted: true</c> branch and was already writing 0xffffffff.
    /// </para>
    /// </summary>
    internal const bool CaptureMountFields = true;

    /// <summary>
    /// <b>A LIVE remote player</b>, for <see cref="ZoneVisibility"/>. Same schema as
    /// <see cref="Build(ulong, uint, string, float, float, float)"/> — one layout, written once —
    /// differing only in the three mount fields.
    ///
    /// <para>
    /// <b>0/0/0, not 0xffffffff/0xffffffff, and this file's own default is the one that is wrong.</b>
    /// The remarks above say 0xffffffff is "no mount" and 0 would mean seat 0 of a vehicle that
    /// does not exist. That reasoning is sound from the schema and it is contradicted by evidence.
    /// The reference's <c>pGetLightweightPC</c> (entities/character.ts:1132-1148) computes
    /// <c>mountGuid = vehicleId || ""</c>, <c>mountSeatId = mountSeatId == -1 ? 0 : mountSeatId</c>
    /// and <c>mountRelatedDword1 = vehicle ? 1 : 0</c> — so for an UNMOUNTED player all three
    /// serialise to zero. That is what every working remote PC on the reference is sent, and it is
    /// what its <c>/decoy</c> ghost sends (commands.ts:2770-2775) after it investigated this exact
    /// question and concluded that letting the schema write its 0xffffffff defaults "would put the
    /// mannequin into a wire state no working PC has ever been sent in".
    /// </para>
    /// <para>
    /// <see cref="ZoneMannequin"/> already reached the same conclusion and its ghost demonstrably
    /// renders on a real client, while the <c>Wanderer</c> below has never been seen by anybody —
    /// nothing had populated a world to see it in. So the live path follows the side with
    /// evidence. <b>The <c>Wanderer</c>'s bytes are deliberately left alone</b>: it is in the
    /// no-data-tree fallback burst and in <c>--dump-world</c>, both of which are diffed against
    /// archived runs, and changing it would be an unrelated wire change riding in on this one.
    /// </para>
    /// <para>
    /// <b>Rotation is identity.</b> The pose the player is actually in arrives milliseconds later
    /// on the forwarded 0x79 stream, which carries real orientation — see
    /// <c>ZoneVisibility.Forward</c>. Synthesising a quaternion here from a facing this server has
    /// not been told would be inventing a value the very next packet overwrites.
    /// </para>
    /// </summary>
    /// <param name="movementVersion">
    /// <b>The byte the client will demand every future movement packet for this player agrees
    /// with</b>, and the round-18 freeze. See <c>ZoneSession.MovementVersion</c> for the whole
    /// argument; in short, the client stores this on the entity at spawn
    /// (<c>FUN_1403fda80</c>: <c>entity[0xb6] = packet+0x178</c>) and
    /// <c>FUN_140419810</c> DISCARDS, in silence and in full, any later position update whose
    /// <c>unknown3_int8</c> differs from it. Writing a flat 0 here while the player's own client
    /// had already been told to stamp 1 is what froze remote players.
    ///
    /// <para>
    /// Defaulted to 0 so the offline <c>--dump-remoteplayer</c> oracle — which has no session —
    /// produces the bytes it always has.
    /// </para>
    /// </param>
    /// <param name="actorModelId">
    /// The model the viewer's client draws this player's BODY from, and the field the reference
    /// derives their gender from. <see cref="SurvivorFemaleHead01"/> for a female character.
    /// Defaults to the male id this packet has always carried, so every un-updated caller — the
    /// frozen <c>--dump-remoteplayer</c> oracle included — produces the same bytes it did before
    /// round 22.
    /// </param>
    public static byte[] RemotePlayer(
        ulong characterId, uint transientId, string name, float x, float y, float z,
        byte movementVersion = 0, uint actorModelId = SurvivorMaleHead01) =>
        Build(
            characterId, transientId, name, x, y, z, mounted: false, movementVersion,
            actorModelId);

    private static byte[] Build(
        ulong characterId, uint transientId, string name, float x, float y, float z) =>
        Build(
            characterId, transientId, name, x, y, z, mounted: true, movementVersion: 0,
            actorModelId: SurvivorMaleHead01);

    /// <param name="mounted">
    /// Selects the mount-field convention: <c>true</c> writes this file's original
    /// <c>0xffffffff</c> "no seat" defaults (the fallback <c>Wanderer</c>, whose bytes are frozen),
    /// <c>false</c> writes the reference's evidenced zeros for a live unmounted PC. See
    /// <see cref="RemotePlayer"/> — the name is about which CONVENTION applies, and neither value
    /// describes a player who is actually in a vehicle. Mounting a remote player is not
    /// implemented.
    /// </param>
    private static byte[] Build(
        ulong characterId, uint transientId, string name, float x, float y, float z, bool mounted,
        byte movementVersion, uint actorModelId)
    {
        var w = new PacketWriter(256);
        w.WriteUInt8(0xd6);

        w.WriteUInt64(characterId);          // characterId
        w.WriteUInt2b(transientId);          // transientId

        // identity — inline schema, no length of its own. The name goes in characterName; the
        // first/last name pair is unused by this client's nameplate.
        w.WriteUInt32(0);                    // identity.unknownDword1
        w.WriteUInt32(0);                    // identity.unknownDword2
        w.WriteUInt32(0);                    // identity.unknownDword3
        w.WriteString(string.Empty);         // identity.characterFirstName
        w.WriteString(string.Empty);         // identity.characterLastName
        w.WriteString(string.Empty);         // identity.steamId
        w.WriteString(name);                 // identity.characterName
        w.WriteUInt64(0);                    // identity.unknownQword1

        w.WriteUInt8(2);                     // unknownByte1 — reference default, not 0
        w.WriteUInt32(actorModelId);         // actorModelId — see the RemotePlayer parameter
        w.WriteUInt32(270);                  // unknownDword1 — reference default, not 0

        w.WriteVector3(x, y, z);             // position — vec3, as with the NPC packet
        w.WriteVector4(0f, 0f, 0f, 1f);      // rotation
        w.WriteSingle(4.7f);                 // unknownFloat1 — reference default, not 0

        // ⚠️ CAPTURE OVERRULES THE TYPESCRIPT — see CaptureMountFields. `mounted` is true only
        // for the frozen Wanderer fallback, which already wrote 0xffffffff; with the switch on the
        // LIVE remote-player path writes it too, which is what the captured reference server does 11/11.
        uint mountField = mounted || CaptureMountFields ? 0xffffffffu : 0u;

        w.WriteUInt64(0);                    // mountGuid — not mounted; 0 in the capture too
        w.WriteUInt32(mountField);           // mountSeatId — see CaptureMountFields
        w.WriteUInt32(mountField);           // mountRelatedDword1
        w.WriteUInt8(movementVersion);       // movementVersion — see the parameter's remarks; this
                                             // byte is the gate every later 0x79 for this entity
                                             // is measured against.
        w.WriteUInt32(0);                    // effectId
        w.WriteUInt32(0);                    // unknownDword4
        w.WriteUInt64(CharacterState);       // unknownQword1
        w.WriteUInt32(0);                    // shaderGroupId
        w.WriteUInt8(0);                     // flags1 — bitfield; every flag clear

        return w.ToArray();
    }
}
