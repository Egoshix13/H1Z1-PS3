using LoginServer.Data;

namespace LoginServer.Login;

/// <summary>Builders for the login replies, field order taken from the schema.</summary>
internal static class LoginReplies
{
    /// <summary>ServerListReply (0x0e). One server entry pointing at the local zone.</summary>
    public static byte[] ServerList(uint serverId, string zoneAddress)
    {
        var w = new LoginWriter(1024);
        w.WriteUInt8((byte)LoginOpcode.ServerListReply);

        w.WriteUInt32(1);                      // servers_count

        w.WriteUInt32(serverId);               // id
        w.WriteUInt32(2);                      // state: 2 = up
        w.WriteBool(false);                    // is_locked
        w.WriteString("H1Z1");                 // name
        w.WriteUInt32(193);                    // name_id
        w.WriteString("H1Z1 King of the Kill server, C#");  // description
        w.WriteUInt32(1362);                   // description_id
        w.WriteUInt32(0);                      // req_feature_id
        w.WriteString(
            "<ServerInfo Region=\"CharacterCreate.RegionUs\" Subregion=\"UI.SubregionUS\" "
                + "IsRecommended=\"1\" IsRecommendedVS=\"0\" IsRecommendedNC=\"0\" "
                + "IsRecommendedTR=\"0\" />");
        w.WriteUInt32(0);                      // population_level
        w.WriteString(
            $"<Population PctCap=\"0\" PingAdr=\"{zoneAddress}\" Rulesets=\"\" Mode=\"13\" "
                + "IsLogin=\"1\" IsWL=\"0\" IsEvt=\"0\" PL=\"0\" DC=\"LVS\" PopLock=\"0\" "
                + "GP=\"100\" BP=\"175\" MaxPop=\"4000\" Subregion=\"US\"><Fac IsList=\"1\"/></Population>");
        w.WriteString(string.Empty);           // access_expression
        w.WriteBool(true);                     // is_access_allowed

        return w.ToArray();
    }

    /// <summary>One row of the roster the client is offered at character select.</summary>
    internal readonly record struct RosterEntry(
        ulong CharacterId, uint ServerId, string Name, CharacterAppearance Appearance);

    /// <summary>
    /// CharacterSelectInfoReply (0x0c). The character payload is length-prefixed, so it is
    /// written into a reserved slot and patched once its true size is known.
    ///
    /// <para>
    /// Byte source: the reference packer <c>LoginUdp_11\loginpackets.ts</c> run under node,
    /// <c>tools\tsoracle\login\oracle.js</c> rows <c>selectInfo.empty|one|two</c>. The
    /// one-character form is byte-identical to what this method emitted before round 21, so a
    /// single-character roster is unchanged on the wire; the only new shapes are zero characters
    /// and more than one.
    /// </para>
    ///
    /// <para>
    /// An EMPTY roster is legal and is what makes the create screen appear — the 1087 client
    /// offers creation exactly when the account has room. It is NOT the same as sending no reply:
    /// a client that gets no reply sits in <c>cClientRunStateWaitForCharacterSelectLoad</c> and
    /// re-asks every 20 s.
    /// </para>
    ///
    /// <para>
    /// <c>headId</c> must be non-zero and <c>loadoutSlots</c> must be non-empty. The reference
    /// carries an in-repo comment saying exactly that for the 1087 client: with <c>headId: 0</c>
    /// and no loadout slots the client accepts the reply and then never leaves the wait state. The
    /// one hard-coded loadout slot below is therefore load-bearing, not decoration.
    /// </para>
    /// </summary>
    public static byte[] CharacterSelectInfo(
        ulong characterId, uint serverId, string characterName, CharacterAppearance appearance) =>
        CharacterSelectInfo([new RosterEntry(characterId, serverId, characterName, appearance)]);

    /// <inheritdoc cref="CharacterSelectInfo(ulong, uint, string, CharacterAppearance)"/>
    public static byte[] CharacterSelectInfo(IReadOnlyList<RosterEntry> roster)
    {
        var w = new LoginWriter(256 + (roster.Count * 160));
        w.WriteUInt8((byte)LoginOpcode.CharacterSelectInfoReply);

        w.WriteUInt32(1);                      // character_status
        w.WriteBool(true);                     // can_bypass_server_lock
        w.WriteUInt32((uint)roster.Count);     // characters_count

        foreach (RosterEntry entry in roster)
        {
            CharacterAppearance appearance = entry.Appearance;

            // --- characters_s ---
            w.WriteUInt64(entry.CharacterId);  // charId — echoed, never invented
            w.WriteUInt32(entry.ServerId);     // serverId
            w.WriteUInt64(0);                  // lastLoginDate
            w.WriteUInt32(0);                  // nullField
            w.WriteUInt32(1);                  // status

            int payloadLengthAt = w.ReserveUInt32();
            int payloadStart = w.Position;

            // --- payload_s ---
            w.WriteString(entry.Name);         // name
            w.WriteUInt8(0);                   // empireId
            w.WriteUInt32(0);                  // battleRank
            w.WriteUInt32(0);                  // nextBattleRankPercent
            w.WriteUInt32(appearance.HeadId);  // headId — MUST NOT be 0 on 1087
            w.WriteUInt32(appearance.ActorModelId); // actorModelId
            w.WriteUInt32(appearance.Gender);  // gender
            w.WriteUInt32(0);                  // profileId
            w.WriteUInt32(0);                  // unkDword1
            w.WriteUInt32(0);                  // unkDword2

            w.WriteUInt32(1);                  // loadoutSlots_count — MUST NOT be 0 on 1087
            w.WriteUInt32(0);                  //   hotbarSlotId
            w.WriteUInt32(3);                  //   loadoutId
            w.WriteUInt32(0);                  //   slotId
            w.WriteUInt32(0);                  //   itemDefId
            w.WriteUInt64(0);                  //   loadoutItemGuid
            w.WriteUInt8(1);                   //   unkByte1
            w.WriteUInt32(22);                 //   unkDword1

            w.WriteUInt32(0);                  // itemDefinitions_count — whole subtree omitted
            w.WriteUInt64(0);                  // lastUseDate

            w.PatchUInt32(payloadLengthAt, (uint)(w.Position - payloadStart));
        }

        return w.ToArray();
    }

    /// <summary>
    /// CharacterCreateReply (0x06): <c>u32 status | u64 characterId</c>. Status 1 = created,
    /// 0 = refused.
    ///
    /// <para>
    /// Byte source: oracle row <c>createReply.ok</c> = <c>06 01000000 0300000000000071</c>.
    /// </para>
    ///
    /// <para>
    /// The client's next move after a status-1 reply is a fresh CharacterSelectInfoRequest, so the
    /// character has to already be in the roster when this goes out — which is why
    /// <c>AccountStore.CreateCharacter</c> commits to disk synchronously before we get here.
    /// </para>
    /// </summary>
    public static byte[] CharacterCreateReply(uint status, ulong characterId)
    {
        var w = new LoginWriter(16);
        w.WriteUInt8((byte)LoginOpcode.CharacterCreateReply);
        w.WriteUInt32(status);
        w.WriteUInt64(characterId);
        return w.ToArray();
    }

    /// <summary>
    /// CharacterDeleteReply (0x0a): <c>u64 characterId | u32 status | string Payload</c>. The
    /// reference sends a single NUL byte as that string, so the tail is <c>01 00 00 00 00</c>.
    ///
    /// <para>
    /// Byte source: oracle row <c>deleteReply.ok</c> =
    /// <c>0a 0300000000000071 01000000 01000000 00</c>.
    /// </para>
    /// </summary>
    public static byte[] CharacterDeleteReply(ulong characterId, uint status)
    {
        var w = new LoginWriter(32);
        w.WriteUInt8((byte)LoginOpcode.CharacterDeleteReply);
        w.WriteUInt64(characterId);
        w.WriteUInt32(status);
        w.WriteBytesAsString("\0"u8);
        return w.ToArray();
    }

    internal const byte NameValidationRequestSubOpcode = 0x01;

    internal const byte NameValidationReplySubOpcode = 0x02;

    /// <summary>
    /// TunnelAppPacketServerToClient (0x11) wrapping nameValidationReply (sub-opcode 0x02) — the
    /// green tick / red cross under the name box on the create screen.
    ///
    /// <para>
    /// The tunnel envelope is hand-rolled in the reference codec rather than schema-driven
    /// (<c>protocols\loginprotocol2016.ts:84-105</c>):
    /// <c>u8 0x11 | u32 serverId | u32 0 | u32 (bodyLength + 2) | u8 0xa7 | u8 subOpcode | body</c>.
    /// The <c>+2</c> covers the 0xa7 marker and the sub-opcode byte — i.e. the length counts from
    /// byte 13 onwards, not from the end of the length field. Body for 0x02 is
    /// <c>string firstName | string lastName | u32 status</c>, and the reference's lastName default
    /// is a single space, not empty.
    /// </para>
    ///
    /// <para>
    /// Status: 1 AVAILABLE, 2 TAKEN, 3 INVALID, 4 PROFANE, 5 RESERVED
    /// (<c>reference\src\utils\enums.ts:33</c>). Byte source: oracle row
    /// <c>nameValidation.available</c> =
    /// <c>11 01000000 00000000 12000000 a7 02 03000000 53616d 01000000 20 01000000</c>.
    /// </para>
    /// </summary>
    public static byte[] NameValidationReply(uint serverId, string name, uint status)
    {
        var body = new LoginWriter(64);
        body.WriteString(name);                // firstName
        body.WriteString(" ");                 // lastName — the reference's literal default
        body.WriteUInt32(status);              // status
        byte[] payload = body.ToArray();

        var w = new LoginWriter(16 + payload.Length);
        w.WriteUInt8((byte)LoginOpcode.TunnelAppPacketServerToClient);
        w.WriteUInt32(serverId);
        w.WriteUInt32(0);
        w.WriteUInt32((uint)(payload.Length + 2));
        w.WriteUInt8(0xa7);
        w.WriteUInt8(NameValidationReplySubOpcode);
        w.WriteBytes(payload);
        return w.ToArray();
    }

    /// <summary>
    /// CharacterLoginReply (0x08). Hands the client the zone address and the RC4 key it must
    /// use there. login_payload is length-prefixed, same patch trick as the character payload.
    /// </summary>
    public static byte[] CharacterLogin(
        ulong characterId,
        uint serverId,
        string characterName,
        string zoneAddress,
        string ticket,
        ReadOnlySpan<byte> encryptionKey)
    {
        var w = new LoginWriter(512);
        w.WriteUInt8((byte)LoginOpcode.CharacterLoginReply);

        w.WriteUInt64(characterId);            // echoed from the request, never invented
        w.WriteUInt32(serverId);               // echoed from the request
        w.WriteUInt32(0);                      // last_login
        w.WriteUInt32(1);                      // status: 1 = ok

        int payloadLengthAt = w.ReserveUInt32();
        int payloadStart = w.Position;

        w.WriteUInt8(0);                       // unk_byte_1
        w.WriteUInt8(0);                       // unk_byte_2
        w.WriteString(zoneAddress);            // server_address
        w.WriteString(ticket);                 // server_ticket
        w.WriteBytesAsString(encryptionKey);   // encryption_key — raw 16 bytes, not text
        w.WriteUInt32(3);                      // soe_protocol_version
        w.WriteUInt64(characterId);            // character_id, again
        w.WriteUInt64(0);                      // unk_u64
        w.WriteString("STATION");              // station_name
        w.WriteString(characterName);          // character_name
        w.WriteString(string.Empty);           // unk_str
        w.WriteUInt64(0);                      // server_feature_bit

        w.PatchUInt32(payloadLengthAt, (uint)(w.Position - payloadStart));
        return w.ToArray();
    }
}

/// <summary>
/// Appearance chosen at character creation, keyed by head type.
///
/// <para>
/// The reference's <c>Characters</c> enum (<c>ZoneServer2016\models\enums.ts:433</c>) is the head
/// type the client sends in CharacterCreateRequest:
/// <c>1 MALE_WHITE, 2 MALE_WHITE_BALD, 3 FEMALE_WHITE_YOUNG, 4 FEMALE_WHITE, 5 MALE_BLACK,
/// 6 FEMALE_BLACK</c>. Its <c>getCharacterModelData</c> maps the three female heads to actor model
/// <c>9474</c> and the male ones to <c>9469</c>.
/// </para>
/// <para>
/// <b>We keep 9240 for male, not the reference's 9469</b>: 9240 is the model this project's own
/// click-tests and captures proved on 1087, and it is what <see cref="PlayerCharacter.HeadActor"/>
/// resolves to <c>SurvivorMale_Head_01.adr</c>. Treat 9469 as the 2016 value. Before this wave head
/// types 3, 4 and 6 all silently produced a MALE model with gender 1; that is fixed here, and it is
/// a live-behaviour change only — no dump builds a female character.
/// </para>
/// </summary>
internal readonly record struct CharacterAppearance(uint HeadId, uint Gender, uint ActorModelId)
{
    private const uint MaleActorModelId = 9240;

    private const uint FemaleActorModelId = 9474;

    public static bool IsFemaleHead(uint headType) => headType is 3 or 4 or 6;

    /// <summary>Head type alone; gender is inferred from it (the create packet's own default).</summary>
    public static CharacterAppearance ForHeadType(uint headType) =>
        For(headType, IsFemaleHead(headType) ? 0u : 1u);

    /// <summary>
    /// Head type plus the gender the client actually sent. The model follows the HEAD, never the
    /// gender field: a mismatched pair (which the create screen cannot produce but a bot can) would
    /// otherwise put a female head on a male body.
    /// </summary>
    public static CharacterAppearance For(uint headType, uint gender)
    {
        uint head = headType is >= 1 and <= 6 ? headType : 1;
        uint model = IsFemaleHead(head) ? FemaleActorModelId : MaleActorModelId;

        // ROUND 22 — the wire gender is DERIVED FROM THE MODEL, which is the reference's own rule
        // (basefullcharacter.ts:61 `this.gender = getGender(this.actorModelId)`, 9469 -> 1,
        // 9474 -> 2). Before this, `gender` was passed straight through from the create packet,
        // so a female character whose client sent 0 put a 0 in SendSelf's gender1/gender2 where
        // the reference puts 2 — and, worse, nothing anywhere guaranteed that the number used to
        // pick a SLEEVE agreed with the number used to pick the BODY. Deriving both from one
        // model id is what makes that disagreement unrepresentable. See GenderModels.
        //
        // For the default male character (head type 1, stored gender 1) this returns the same 1
        // it always did, which is why the byte-frozen login dump does not move.
        uint wireGender = GenderModels.DeriveGenderFromActorModel
            ? GenderModels.GenderOf(model)
            : gender;

        return new CharacterAppearance(head, wireGender, model);
    }
}
