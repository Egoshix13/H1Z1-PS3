using LoginServer.Login;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// SendSelfToClient (0x03) — the character the client is about to control.
///
/// This is built field by field from the schema, NOT replayed from
/// `H1Z1-C-Server/src/zone/send_self.bin`. That 23264-byte capture crashes the client: it
/// references weapon ids 12 and 1375, and SendItemDefinitions ships no definition with id 1375
/// at all, so the client throws `ClientPlayerItemManager::CreateItem - weapon definition not
/// found`. Building it here with `items1_count = 0` is the C server's own workaround.
///
/// The layout is `case Zone_Packet_Kind_SendSelfToClient:` in
/// `H1Z1-C-Server/schema/output/client_protocol_1087.c`. Every one of the 207 writes below is in
/// schema order and named after its schema field; the ordering is the whole content of this file,
/// because a single misplaced write desynchronises everything after it and the client reports
/// nothing useful. When in doubt, re-derive from the schema rather than reasoning about which
/// field "looks" wrong.
/// </summary>
internal static class ZoneSendSelf
{
    /// <summary>
    /// Spawn point, from the C server's own note and NOT a Z2 coordinate: this is LoginZone's
    /// lobby spawn, established by parsing LoginZone.zone out of Assets_117.pack. The ground
    /// under (-32.26, 280.21) is y ~506.2 (11 ParkingLotBumper instances within 13 m), so 506.41
    /// is 0.2 m of clearance rather than a drop, and there are 289 prop instances within 60 m.
    ///
    /// Do not "centre" this on (0, 506.41, 0) — that was tried, and it puts the player 200 m from
    /// the nearest prop on empty terrain, which is the "helicopter visible but never reached"
    /// symptom.
    /// </summary>
    public const float SpawnX = -32.26f;
    public const float SpawnY = 506.41f;
    public const float SpawnZ = 280.21f;

    /// <summary>
    /// The M16A4. Same id <see cref="ZoneCharacterEquipment"/> puts in the RHand slot, and it must
    /// stay in step with it — the equipment packet makes the rifle VISIBLE, this makes it an item
    /// the client owns. Its definition ships in <c>Data/itemDefinitions.json</c>, which is the
    /// condition the replayed capture violated.
    /// </summary>
    private const uint RifleItemDefinitionId = 68;

    /// <summary>
    /// Item instance guid. Arbitrary but must be non-zero and unique among items the client
    /// holds; the client keys its item manager on this, not on the definition id.
    /// </summary>
    private const ulong RifleItemGuid = 0x4000_0000_0000_0001UL;

    /// <summary>
    /// Facing, as a QUATERNION (0, sin(h/2), 0, cos(h/2)) for heading 2.16966 rad — pointed at
    /// the grounded helicopter at (-15.38, 506.41, 268.69), 20 m away.
    ///
    /// The yaw convention is measured, not guessed: heading = atan2(dx, dz), fitted over 37
    /// moving samples from the C server's own channel-2 decode. The QUATERNION FORM is the part
    /// that is inferred — if the character faces somewhere grossly wrong rather than nowhere, try
    /// raw euler (2.16966f, 0, 0, 1) instead. Identity (0,0,0,1) is valid under both readings,
    /// which is exactly why it gave no signal either way.
    /// </summary>
    private const float RotationY = 0.884223f;
    private const float RotationW = 0.467065f;

    /// <summary>
    /// Transient id — the short handle the client uses for this character in movement and
    /// interaction packets, distinct from the 64-bit character id. Written as a `uint2b` varint.
    /// </summary>
    private const uint TransientId = 1;

    /// <summary>
    /// ⚠️ MUST STAY <c>false</c>. This gates <c>items1_count = 1</c> and the fourteen 62-byte
    /// element writes below it, and it is the 2026-08-11 → 2026-08-12 Solo-transfer regression.
    ///
    /// <para>
    /// Confirmed root cause, <c>out/csharp_stall_diagnosis_20260815.md</c>: the count was left at
    /// 1 against this file's own "BACK TO 0" instruction, SendSelfToClient grew 2192 → 2254 B, and
    /// from that build on the client logs
    /// <c>ClientPlayerItemManager::CreateItem - weapon definition not found for weapon ID 6</c>
    /// and never applies SendSelf on the TRANSFER path — no <c>RECEIVED=ClientSent</c>, no
    /// <c>ClientIsReady #2</c>, loading screen wedged in <c>cClientRunStateWaitForZoneLoad</c>.
    /// The bisect is exact: 26 runs / 27 transfers passed before it, every run after it failed,
    /// and the ONLY wire difference between the last-good and first-bad logs is this 62-byte
    /// element (2192 + 62 = 2254).
    /// </para>
    /// <para>
    /// Re-enable ONLY after a run shows that <c>CreateItem</c> line GONE. The element itself is
    /// believed correct — it serialised at exactly the predicted size twice — so this stays a
    /// one-line change for the day weapon 6 actually registers in the client's table.
    /// </para>
    /// </summary>
    private const bool SendRifleAsOwnedItem = false;

    /// <summary>
    /// <b>ROUND 24 — THE 40-BYTE DESYNC REVERT.</b> <c>true</c> restores the pre-round-24 layout:
    /// the per-item weapon-detail block hoisted to top level plus the duplicate gender dword, i.e.
    /// the byte-identical 2,203-byte packet this server has always sent. Leave it
    /// <c>false</c> — the client's own <c>FUN_14036ca40</c> reads that block through a virtual on
    /// each ITEM, and both packet oracles (the retail capture and the TS-1087 reference) parse
    /// clean only without it. Full argument at the write site.
    /// </summary>
    private const bool LegacyInventoryFraming = false;

    /// <summary>
    /// <b>ROUND 24 — the EQUIPPED grid's two gate dwords.</b> <c>true</c> fills SendSelf's
    /// <c>loadoutSlots</c> field with the active loadout and every one of its slots, which is what
    /// writes <c>pcData+0x10028</c> (loadoutId) and <c>pcData+0x10050</c> (slot count) — the two
    /// values <c>FUN_140b78310</c> demands before it will build a single EQUIPPED slot box.
    /// <c>false</c> is round 23: <c>loadoutId 0</c>, zero slots, and a panel that cannot draw.
    ///
    /// <para>Inert unless <see cref="LegacyInventoryFraming"/> is <c>false</c> — with the desync
    /// in place the client never reaches this field.</para>
    /// </summary>
    private const bool SendSelfLoadoutSlots = true;

    /// <summary>
    /// <b>ROUND 24 — a LEVER, not a fix.</b> <c>true</c> writes <c>current_profile = 4</c>, the
    /// profile the client's <c>Loadouts.txt</c> pairs with loadout 17. OFF because the retail
    /// capture and the TS-1087 reference BOTH send <c>current_profile 0</c> with an empty
    /// <c>profiles</c> array, and inventing a profile row would deviate from every oracle we
    /// have. See the write site.
    /// </summary>
    private const bool SendSelfProfiles = false;

    /// <summary>The profile the client's own <c>Loadouts.txt</c> row <c>17 ^ 4</c> pairs with
    /// loadout 17. Only reachable through <see cref="SendSelfProfiles"/>.</summary>
    private const uint KotkProfileId = 4;

    /// <summary>
    /// Where every named section of the LAST built packet started, in PAYLOAD-relative bytes
    /// (add 5 for the opcode and the length prefix to index the packet itself). Written by
    /// <see cref="Build(PlayerCharacter, float, float, float, ZoneSession?)"/>; read by
    /// <c>--selftest-inventory</c>, which asserts the loadout ids in this packet against the
    /// ones <see cref="ZoneLoadout"/> puts on the wire.
    /// </summary>
    public static IReadOnlyList<(string Name, int Offset)> LastSections { get; private set; } = [];

    /// <summary>
    /// ROUND 33. The u32 that OPENS a named section of a packet just built, plus where it sat —
    /// which is the array COUNT for every section this file marks. Read by
    /// <c>--selftest-render</c> so the reference implementation's-layout assertions name a field instead of a
    /// hardcoded offset that the next field change would silently invalidate.
    /// </summary>
    /// <returns>(payload offset, value), or (-1, uint.MaxValue) when the section is not in the
    /// map — which is itself a failure the caller should report.</returns>
    public static (int Offset, long Count) SectionCountAt(byte[] packet, string section)
    {
        foreach ((string name, int offset) in LastSections)
        {
            if (!string.Equals(name, section, StringComparison.Ordinal))
            {
                continue;
            }

            // 1 opcode byte + a 4-byte length prefix sit in front of the payload.
            int at = 5 + offset;

            return at + 4 <= packet.Length
                ? (offset, BitConverter.ToUInt32(packet, at))
                : (offset, -1);
        }

        return (-1, -1);
    }

    /// <summary>The profile this packet declares as current — 0 unless
    /// <see cref="SendSelfProfiles"/> is on. Public so the self-test can state the deviation from
    /// <c>Command.SetProfile</c> instead of hiding it.</summary>
    public static uint DeclaredCurrentProfile => SendSelfProfiles ? KotkProfileId : 0u;

    /// <summary>True when this packet fills <c>loadoutSlots</c> — i.e. when it writes the two
    /// dwords the EQUIPPED grid gates on. See <see cref="WriteLoadout"/>.</summary>
    public static bool DeclaresLoadoutSlots => SendSelfLoadoutSlots;

    /// <summary>
    /// Scrap balance carried in <c>unknownArray19</c>, the scrapyard counter's ONLY source.
    ///
    /// <para>
    /// ZERO this wave, per the wave brief: the field must be present and byte-correct, and scrap
    /// persistence is a later phase. It was 150 — the value the byte-walk's representative
    /// payload used (<c>out/sendself_bytewalk_verification_20260815.c</c> §verdict records the
    /// array packing to <c>[count 1][currencyId 1][0][150]</c>).
    /// </para>
    /// <para>
    /// ⚠️ Worth knowing before reading a click-test: a zero balance and a tail that never
    /// arrived look IDENTICAL on screen, and "the counter reads 0" is precisely the symptom the
    /// reference server chased for six rounds. If the question of the run is whether the tail
    /// lands, put a distinctive number back here first — the counter reading it is proof the
    /// whole prefix parsed.
    /// </para>
    /// </summary>
    private const uint ScrapBalance = 0;

    /// <summary>
    /// ROUND-21 OFF-SWITCH (accounts agent). True: the balance above is a fallback and the real
    /// number comes from <c>PlayerCharacter.Scrap</c>, which the account store fills from disk.
    /// False: the frozen const, exactly as before.
    ///
    /// <para>
    /// This is a change to the byte-frozen login burst, so it is stated plainly: it moves ONE u32,
    /// and only for a character whose stored balance is non-zero. Every <c>--dump-*</c> mode builds
    /// <c>new PlayerCharacter()</c>, whose <c>Scrap</c> is 0 — the same 0 this const already wrote —
    /// so no dump byte changes.
    /// </para>
    /// </summary>
    private const bool ScrapPersistence = true;

    /// <summary>
    /// Builds the packet at the LoginZone lobby spawn — the login path.
    /// </summary>
    public static byte[] Build(PlayerCharacter character, ZoneSession? session = null) =>
        Build(character, SpawnX, SpawnY, SpawnZ, session);

    /// <summary>
    /// Builds the packet at an explicit position. The Solo transfer needs this: it re-sends
    /// SendSelfToClient after ClientBeginZoning, and a packet still carrying the LoginZone spawn
    /// would contradict the position the client was just told to load — one of the two would
    /// win, and which one is not worth finding out.
    /// </summary>
    /// <para>
    /// ROUND 24: <paramref name="session"/> is optional and carries ONE thing — the loadout
    /// occupants that <c>loadoutSlots</c> must agree with (see <see cref="WriteLoadout"/>). A
    /// null session (every <c>--dump-*</c> mode, and the login path before a session exists)
    /// still declares the loadout and all of its slots, empty; only the item ids differ.
    /// </para>
    public static byte[] Build(
        PlayerCharacter character, float spawnX, float spawnY, float spawnZ,
        ZoneSession? session = null)
    {
        var w = new PacketWriter(2048);
        w.WriteUInt8((byte)ZoneOpcode.SendSelfToClient);

        // payload_self is a STREAM, not a list: this u32 is the byte length of everything that
        // follows, patched in once it is known. It is emphatically not a count — writing 1 here
        // gives a client that reads one byte of character data and then garbage.
        int payloadLengthAt = w.ReserveUInt32();
        int payloadStart = w.Position;

        // The section offset map, the C# answer to the reference's classes/sendselfdump.ts. Every
        // Mark() records where a named section STARTS, in payload-relative bytes; the sizes fall
        // out of the differences and are printed at the end of the build.
        //
        // This is not decoration. A mid-packet desync on 1087 is SILENT — the reader clamps its
        // cursor, sets a sticky fail flag and every later array bails without a word — so the only
        // cheap way to catch one is to know where every section was SUPPOSED to start and diff it
        // against the last known-good run. The 2026-08-12 stall was a 62-byte growth nobody was
        // watching for three days.
        var sections = new List<(string Name, int Offset)>(16);
        void Mark(string name) => sections.Add((name, w.Position - payloadStart));

        CharacterAppearance appearance = character.Appearance;

        Mark("identity + appearance");
        w.WriteUInt64(character.CharacterId);  // guid
        w.WriteUInt64(character.CharacterId);  // character_id
        w.WriteUInt2b(TransientId);           // transient_id
        w.WriteUInt64(0);                     // last_login_date
        w.WriteUInt32(appearance.ActorModelId); // actor_model_id
        w.WriteString(character.HeadActor);   // head_actor
        w.WriteString(character.HairModel);   // hair_model
        w.WriteUInt32(0);                     // hair_tint
        w.WriteUInt32(0);                     // eye_tint
        w.WriteString(string.Empty);          // unk_string_2
        w.WriteString(string.Empty);          // unk_string_31
        w.WriteString(string.Empty);          // unk_string_4
        w.WriteUInt32(appearance.HeadId);     // head_id
        w.WriteUInt32(0);                     // unk_u32_3
        w.WriteUInt32(0);                     // faction_id
        w.WriteUInt32(0);                     // unk_u32_4
        w.WriteUInt32(0);                     // unk_u32_5
        w.WriteVector4(spawnX, spawnY, spawnZ, 1f);   // position
        w.WriteVector4(0f, RotationY, 0f, RotationW); // rotation
        w.WriteUInt32(0);                     // unk_u32_iden
        w.WriteUInt32(0);                     // unk_u32_iden_2
        w.WriteUInt32(0);                     // unk_u32_iden_3
        w.WriteString(string.Empty);          // character_first_name
        w.WriteString(string.Empty);          // character_last_name
        w.WriteString(string.Empty);          // unk_string_iden
        w.WriteString(character.Name);        // character_name
        w.WriteUInt64(0);                     // unk_qword_1
        w.WriteUInt32(0);                     // unk_u32_6
        w.WriteUInt32(0);                     // currencies_count
        w.WriteUInt64(0);                     // creation_date
        w.WriteUInt32(0);                     // unk_u32_7
        w.WriteUInt32(0);                     // unk_u32_8
        w.WriteUInt8(0);                      // unk_bool
        w.WriteUInt8(0);                      // is_respawning
        w.WriteUInt32(0);                     // unk_u32_9
        w.WriteUInt32(0);                     // unk_u32_10
        w.WriteUInt8(0);                      // unk_bool_3
        w.WriteUInt32(0);                     // unk_u32_11
        w.WriteUInt32(appearance.Gender);     // gender1
        w.WriteUInt32(0);                     // unk_u32_12
        w.WriteUInt32(0);                     // unk_u32_13
        w.WriteUInt32(0);                     // unk_u32_14
        w.WriteUInt64(0);                     // unk_time1
        w.WriteUInt64(0);                     // unk_time2_2
        w.WriteUInt32(0);                     // unk_u32_15
        w.WriteUInt8(0);                      // unk_bool_5
        w.WriteUInt32(0);                     // unk_u32_16
        // ── THE PROFILE QUESTION, ANSWERED BY BOTH ORACLES: THIS ARRAY IS EMPTY. ───────────
        //
        // Round 23 and the round-24 inventory-gate report both named `profiles_count 0` as the
        // last missing server-side input to the EQUIPPED grid, because the client's own
        // `Loadouts.txt` maps loadout 17 to profile 4. It is not, and the evidence is direct:
        //
        //   * the reference implementation's captured RETAIL SendSelfToClient (out/zonedecode_entities/ops/
        //     cPacketIdSendSelfToClient.txt, 3,542 B) parses to `profiles = []`,
        //     `currentProfile = 0`;
        //   * the click-proven TS-1087 reference's own 21,383 B SendSelfToClient
        //     (out/refsessions/20260821-185613-r24final/packets.log line 41) parses to
        //     `profiles = []`, `currentProfile = 0`, and it also sends
        //     `ReferenceData.ProfileDefinitions` (`17 03`) with count 0 — six bytes, `170300000000`.
        //
        // Two servers this client is known to work against send no profiles at all. The dwords the
        // grid actually gates on are `pcData+0x10028` and `+0x10050`, and both are written by
        // `loadoutSlots`, not by anything profile-shaped — see `WriteLoadout`.
        //
        // `SendSelfProfiles` therefore exists as a LEVER, not a fix, and is OFF: it moves
        // `current_profile` to 4 without inventing a profile row (there is no oracle for one).
        w.WriteUInt32(0);                     // profiles_count — empty in retail AND the reference
        w.WriteUInt32(SendSelfProfiles ? KotkProfileId : 0u);   // current_profile
        w.WriteUInt32(0);                     // unk_list_count
        w.WriteUInt32(0);                     // collections_count

        // items1 — the character's ITEM LIST, as opposed to ZoneCharacterEquipment's visual
        // slots. The rifle rendering in the reference's hands comes from the equipment packet; this is what
        // makes it an object the client owns, which is the prerequisite for anything using it.
        //
        // This was `0` for the reason in the class comment: a REPLAYED capture named weapon ids
        // 12 and 1375, id 1375 has no definition in the 48 we ship, and the client died with
        // `ClientPlayerItemManager::CreateItem - weapon definition not found`. That is a
        // constraint on WHICH ids may appear here, not a reason the list must stay empty.
        //
        // Item 68 satisfies it: it is in `Data/itemDefinitions.json`, and its definition
        // independently confirms the equipment slot chosen in ZoneCharacterEquipment —
        // `active_equip_slot_id: 7`, the client's own `RHand`. Two sources, same answer.
        //
        // Sub-data is skipped by writing `has_sub_data = 0`. Per the generated schema
        // (`client_protocol_1087.c`) the nesting is:
        //     u8 has_sub_data; if (has_sub_data != 0) { u32 sub_data_count;
        //                                               if (sub_data_count > 0) { u64; u32; u32; } }
        // so a zero here omits `sub_data_count` ENTIRELY. Writing it anyway desynchronises every
        // field after this point.
        //
        // Durability is 0 across the board because item 68's definition carries no durability
        // fields at all — `max_durability_from_def` has nothing to be read from. Not a guess.
        // RESTORED 2026-08-11, once its prerequisite landed.
        //
        // The first attempt at this killed the login with
        // `ClientPlayerItemManager::CreateItem - weapon definition not found for weapon ID 6`.
        // Note the id: **6**, not 68 — item 68's definition carries `param1: 6`, a WEAPON
        // definition id, which is a different table. The serialisation was never wrong (the
        // packet went out at exactly the predicted 2254 bytes); the client just cannot construct
        // a weapon whose weapon-definition it has never received.
        //
        // `ZoneWeaponDefinitions` (0x17 0x04) now supplies weapon 6 ahead of this packet and was
        // confirmed accepted: sent at the predicted 837 bytes, client reached ClientIsReady, and
        // no unserialize failure anywhere near that size.
        //
        // The 62-byte entry below is unchanged from that attempt. `has_sub_data = 0` omits the
        // nested block ENTIRELY per the generated schema — writing `sub_data_count` anyway
        // desynchronises every field after this point.
        // ⚠️ BACK TO 0 — 2026-08-11, second attempt also failed, but for a DIFFERENT reason.
        //
        // `ZoneWeaponDefinitions` (0x17 0x04) is now sent, accepted, and dispatched — opcode 0x17
        // maps to jump-table slot 14, not the unhandled slot 165 — yet the client STILL logs:
        //
        //     ClientPlayerItemManager::CreateItem - weapon definition not found for weapon ID 6
        //     Could not find weapon definition for weapon in slot=0
        //
        // So the packet arrives and parses without an unserialize failure, and weapon 6 is still
        // not in the client's table. That is a CONTENT problem, not a delivery one: some field
        // is not the lookup key I assumed, or the nested `stream:u32` framing is subtly wrong.
        //
        // Do NOT re-enable this until a run shows the CreateItem line GONE. The item entry is
        // correct in itself — it was proved twice at exactly the predicted 2254 bytes — and it is
        // kept below, unreachable, so restoring it is a one-line change once weapon 6 registers.
        // ⚠️ 0, enforced by SendRifleAsOwnedItem — see that const. Line 207 of the pre-fix file
        // wrote a literal 1 here; that is the confirmed Solo-transfer stall
        // (out/csharp_stall_diagnosis_20260815.md). The 62-byte element is KEPT, guarded, per the
        // instruction above: "kept below, unreachable, so restoring it is a one-line change once
        // weapon 6 registers".
        Mark("items1 (inventory)");
        w.WriteUInt32(SendRifleAsOwnedItem ? 1u : 0u); // items1_count

#pragma warning disable CS0162 // Unreachable while SendRifleAsOwnedItem is false — deliberate.
        if (SendRifleAsOwnedItem)
        {
            w.WriteUInt32(RifleItemDefinitionId); // items1[0].item_def_id1
            w.WriteUInt32(0);                     // items1[0].tint_id
            w.WriteUInt64(RifleItemGuid);         // items1[0].guid
            w.WriteUInt32(1);                     // items1[0].count — max_stack_size is 1
            w.WriteUInt8(0);                      // items1[0].has_sub_data — omits the nested block
            w.WriteUInt64(0);                     // items1[0].container_guid — not in a container
            w.WriteUInt32(0);                     // items1[0].container_def_id
            w.WriteUInt32(0);                     // items1[0].container_slot_id
            w.WriteUInt32(0);                     // items1[0].base_durability
            w.WriteUInt32(0);                     // items1[0].current_durability
            w.WriteUInt32(0);                     // items1[0].max_durability_from_def
            w.WriteUInt8(0);                      // items1[0].unk_bool_13
            w.WriteUInt64(character.CharacterId); // items1[0].owner_character_id
            w.WriteUInt32(0);                     // items1[0].unk_dword_9
        }
#pragma warning restore CS0162

        // ── ROUND 24: THE 40-BYTE DESYNC. ────────────────────────────────────────────────────
        //
        // Everything between here and `unk_array_221_count` was a GENERATOR ARTEFACT of
        // `H1Z1-C-Server/schema/output/client_protocol_1087.c`, and it desynchronised every field
        // of this packet from `recipes` onwards — stats, characterResources, loadoutSlots and
        // containers included — for the whole life of this server.
        //
        // The client is the authority and it is unambiguous. `FUN_14036ca40` is the reader for
        // the `inventory` field (`FUN_14036b1b0` calls it with `pcData+0xb8c8`, the guid-keyed
        // flat item store), decompiled to `out\wave20260821-r24\sendself-profile\
        // gh_inventory_reader.txt`:
        //
        //     count = u32
        //     for each:  FUN_140372230(tmp, reader)          // the 14-field item element
        //                item = insert(store, tmp)
        //                (**(item->vtbl + 0x48))(item, reader)   // *** PER-ITEM weapon detail ***
        //     u32 -> store[0xb]                              // inventory.unknownDword1
        //
        // The weapon detail — ammo slots, fire groups, equipment slot id, the float, the stat
        // list — is read through a VIRTUAL on the item object, once PER ITEM, inside the loop.
        // The generated C hoisted it out of the loop and put it at top level, so with
        // `items1_count = 0` this writer emitted 36 bytes the client never reads, plus one
        // duplicate dword (see the gender note below) — 40 bytes in all.
        //
        // Then `FUN_14036b1b0` reads exactly ONE u32 (`+0x140`, gender) and calls
        // `FUN_14036cd80` = characterQuests {array, u32, u32, u8, u32, u32}. So the true order is
        // items -> inventory.unknownDword1 -> gender -> characterQuests, three fields where this
        // file wrote four.
        //
        // Two independent packet oracles agree with the client and not with the generated C:
        // the reference implementation's captured RETAIL `SendSelfToClient` (3,542 B,
        //   * the reference implementation's captured RETAIL SendSelfToClient (out/zonedecode_entities/ops/
        //     cPacketIdSendSelfToClient.txt, 3,542 B) parses to `profiles = []`,
        // reference's 21,383 B one both parse to EXACTLY their declared payload length under the
        // reference's `ClientProtocol_1087` schema — 3537/3537 for the retail one, field for
        // field, `gender = 2` on a SurvivorFemale character. Under the generated C's layout they
        // do not.
        //
        // What the desync did, from the client's own defence: the reader clamps its cursor, sets
        // a sticky fail flag and every later array bails silently. With the male character's
        // `gender1 = 1` sitting four bytes late, the client read `mounts_count = 0x01000000` and
        // gave up there — which is why the 18:05 session had NO HEALTH BAR (characterResources),
        // no EQUIPPED slot boxes (loadoutSlots) and a scrap counter stuck on 0.
        //
        // ⚠️ IF `SendRifleAsOwnedItem` IS EVER TURNED ON, the weapon-detail block has to come
        // back — INSIDE the item, immediately after `unk_dword_9`, once per element. The old
        // writes are preserved verbatim under `LegacyInventoryFraming` so restoring them in the
        // right place is a copy, not a re-derivation. That block is also the most likely reason
        // the 2254-byte attempt died: a weapon item with no weapon detail after it desyncs.
#pragma warning disable CS0162 // Unreachable while LegacyInventoryFraming is false — deliberate.
        if (LegacyInventoryFraming)
        {
            w.WriteUInt8(0);                      // unk_bool_14
            w.WriteUInt32(0);                     // ammo_slots1_count
            w.WriteUInt32(0);                     // fire_groups1_count
            w.WriteUInt8(0);                      // equipment_slot_id1
            w.WriteUInt8(0);                      // unk_byte_2
            w.WriteUInt32(0);                     // unk_dword_73
            w.WriteUInt8(0);                      // unk_byte_31
            w.WriteInt8(0);                       // unk_byte_4
            w.WriteInt8(0);                       // unk_byte_5
            w.WriteSingle(0f);                    // unk_float_1
            w.WriteUInt8(0);                      // unk_byte_6
            w.WriteUInt32(0);                     // unk_dword_26
            w.WriteUInt8(0);                      // unk_byte_7
            w.WriteInt32(0);                      // unk_dword_35
            w.WriteUInt32(0);                     // character_stats1_count
        }
#pragma warning restore CS0162

        w.WriteUInt32(0);                         // inventory.unknown_dword_1 (was unk_array_221_count)

        // GENDER. The client reads ONE dword here and it is the gender the character model is
        // built from; the generated C called this slot `unk_dword_10` (always 0) and put the
        // gender one field later, in what is really `characterQuests.quests_count`. A male
        // character therefore declared ONE quest and the quest reader ate the rest of the packet.
        //
        // `gender1`, 40 fields above, is left exactly as it was: the retail capture writes 0
        // there (the reference calls it `unknownDword26`) but this server's gender self-test and
        // the round-22 female-model work were both proved against the current value, and moving
        // two gender fields in one run is two variables.
        w.WriteUInt32(LegacyInventoryFraming ? 0u : appearance.Gender);   // gender

#pragma warning disable CS0162 // Unreachable while LegacyInventoryFraming is false — deliberate.
        if (LegacyInventoryFraming)
        {
            w.WriteUInt32(appearance.Gender); // gender2 — the duplicate; really quests_count
        }
#pragma warning restore CS0162

        w.WriteUInt32(0);                     // character_quests.quests_count
        w.WriteUInt32(0);                     // character_quests.unk_dword_17
        w.WriteUInt32(0);                     // character_quests.unk_dword_212
        w.WriteUInt8(0);                      // character_quests.unk_bool_19
        w.WriteUInt32(0);                     // character_quests.unk_dword_311
        w.WriteUInt32(0);                     // character_quests.unk_dword_49
        w.WriteUInt32(0);                     // achievements_count
        w.WriteUInt32(0);                     // acquaintances_count

        Mark("recipes");
        WriteRecipes(w);

        w.WriteUInt32(0);                     // mounts_count
        w.WriteUInt8(0);                      // send_first_time9_events
        w.WriteUInt32(0);                     // unk_array_41_count
        w.WriteUInt32(0);                     // unk_array_24_count
        w.WriteUInt32(0);                     // unk_effect_array_count

        Mark("stats3");
        WriteStats3(w);

        Mark("titles .. unknownArray18");
        w.WriteUInt32(0);                     // player_titles_count
        w.WriteUInt32(0);                     // current_player_title
        w.WriteUInt32(0);                     // unk_array_73_count
        w.WriteUInt32(0);                     // unk_array_94_count
        w.WriteUInt32(0);                     // unk_u32_18
        w.WriteUInt32(0);                     // fire_modes_1_count
        w.WriteUInt32(0);                     // fire_modes_2_count
        w.WriteUInt32(0);                     // unk_array_117_count
        w.WriteUInt32(0);                     // unk_u32_19
        w.WriteUInt32(0);                     // unk_u32_20
        w.WriteUInt32(0);                     // unk_array_13_count
        w.WriteUInt32(0);                     // unk_array_25_count
        w.WriteUInt32(0);                     // unk_array_32_count
        w.WriteUInt32(0);                     // ability_lines_1_count
        w.WriteUInt32(0);                     // ability_lines_2_count
        w.WriteUInt32(0);                     // ability_lines_3_count
        w.WriteUInt32(0);                     // ability_lines_4_count
        w.WriteUInt32(0);                     // unk_dword_4238
        w.WriteUInt32(0);                     // unk_dword_240
        w.WriteUInt32(0);                     // unk_array_16_count
        w.WriteUInt32(0);                     // unk_array_261_count
        w.WriteUInt32(0);                     // unk_array_33_count
        w.WriteUInt32(0);                     // unk_array_42_count
        w.WriteUInt32(0);                     // unk_array_17_count
        w.WriteUInt32(0);                     // unk_array_271_count
        w.WriteUInt8(0);                      // unk_byte_9
        w.WriteUInt32(0);                     // unk_dword_6110
        w.WriteUInt32(0);                     // unk_dword_6121
        w.WriteUInt32(0);                     // unk_dword_248
        w.WriteUInt32(0);                     // unk_dword_335
        w.WriteUInt32(0);                     // unk_dword_6132
        w.WriteUInt32(0);                     // unk_dword_249
        w.WriteUInt32(0);                     // unk_dword_336
        w.WriteUInt32(0);                     // unk_dword_6143
        w.WriteUInt32(0);                     // unk_dword_3377
        w.WriteUInt64(0);                     // unk_qword_8
        w.WriteUInt32(0);                     // unk_dword_6154
        w.WriteUInt32(0);                     // unk_dword_250
        w.WriteUInt64(0);                     // unk_qword_9
        w.WriteUInt64(0);                     // unk_qword_10
        w.WriteUInt32(0);                     // unk_dword_6165
        w.WriteUInt32(0);                     // unk_dword_251
        w.WriteUInt32(0);                     // unk_dword_338
        w.WriteUInt32(0);                     // unk_dword_6176
        w.WriteUInt32(0);                     // unk_dword_252
        w.WriteUInt32(0);                     // unk_dword_339
        w.WriteUInt32(0);                     // unk_dword_425
        w.WriteString(string.Empty);          // unk_string_32
        w.WriteUInt8(0);                      // unk_byte_10
        w.WriteUInt32(0);                     // unk_array_188_count
        w.WriteUInt32(0);                     // unk_dword_6198
        w.WriteUInt32(0);                     // unk_dword_254
        w.WriteUInt32(0);                     // unk_dword_340
        w.WriteUInt32(0);                     // unk_dword_426
        w.WriteUInt32(0);                     // unk_dword_521

        // unk_array_199 IS h1emu's `unknownArray19` — the scrapyard-counter source. The client's
        // GetCurrency(1) reads it out of the pcData store the reader FUN_1403834b0 fills:
        // [i32 count] then per element { u32 -> node+0x18 (hash key = currencyId),
        // u32 -> node+0x00, u32 -> node+0x04 (the value GetCurrency returns) }.
        //
        // Position is proven, not guessed. The Ghidra top-level order runs
        // unknownArray18 {u32,u32} -> unknownData4 (5 dwords) -> unknownArray19 {u32,u32,u32}
        // (out/sendself_bytewalk_verification_20260815.c §2), which lands EXACTLY on the schema
        // run unk_array_188 {u32,u32} -> the five dwords above -> unk_array_199 {u32,u32,u32}.
        // The byte-walk (§ verdict) records this array packing to
        //   01000000 01000000 00000000 96000000 = [count 1][currencyId 1][0][150]
        // at inner offset 3687 — i.e. currencyId 1 ("Scrap" per data_2017/Currency.txt), a zero,
        // and the balance.
        //
        // The balance is a PLACEHOLDER; real wallet wiring (the per-character currency table) is
        // a later phase. The counter only refreshes at SendSelf time on 1087 — there is no live
        // mid-menu increment path.
        // ROUND 33 — the reference's COUNT IS ZERO. `menu-wardrobe-report.md` §1 @1559: "unkArray19 (currency
        // triple) count 0 (no scrap row at all)", and the note under the table names the packet
        // that really feeds the Scrapyard HUD — `ac 03` SetAccountCurrencyRecord
        // (`ac03 01000000 52ce0000 00000000` = currency 1, 52,818) at P +5969 and +10.8 s. So the
        // row below was a second, stale writer for a counter the client refreshes from elsewhere.
        // Off-switch: ZoneSendSelf.SendSelfCapturedLayout.
        Mark("unknownArray19 (currency triple)");

#pragma warning disable CS0162 // The other row of the SendSelfCapturedLayout switch — deliberate.
        if (SendSelfCapturedLayout)
        {
            w.WriteUInt32(0);                 // unk_array_199_count — the reference's 0
        }
        else
        {
            w.WriteUInt32(1);                     // unk_array_199_count
            w.WriteUInt32(1);                     // unk_array_199[0].unk_dword_6209 — currencyId = 1 (Scrap)
            w.WriteUInt32(0);                     // unk_array_199[0].unk_dword_255
            // ROUND 21: the balance is the stored character's, falling back to the frozen const
            // for the placeholder PlayerCharacter every --dump-* mode builds. Scrap defaults to 0
            // and ScrapBalance IS 0, so the onlogin dump does not move.
            w.WriteUInt32(ScrapPersistence ? character.Scrap : ScrapBalance);
        }
#pragma warning restore CS0162

        w.WriteUInt32(0);                     // unk_array_280_count   — h1emu unknownArray20
        w.WriteUInt32(0);                     // unk_array_291_count   — h1emu unknownArray21
        w.WriteUInt32(0);                     // unk_array_2112_count  — h1emu unknownArray22
        w.WriteUInt32(0);                     // unk_array_2122_count  — h1emu unknownArray23

        Mark("equipment");
        WriteEquipment(w, session);

        w.WriteUInt32(0);                     // unk_array_2135_count  — h1emu unknownArray25
        w.WriteUInt32(0);                     // unk_dword_8123
        w.WriteUInt32(0);                     // unk_dword_264
        w.WriteUInt32(0);                     // unk_dword_348
        w.WriteUInt32(0);                     // unk_dword_429
        w.WriteUInt32(0);                     // unk_dword_523
        w.WriteUInt32(0);                     // unk_dword_8134
        w.WriteUInt32(0);                     // unk_dword_265
        w.WriteUInt32(0);                     // unk_dword_349
        w.WriteUInt32(0);                     // implant_slots_count
        w.WriteUInt32(0);                     // unk_array_2141_count
        w.WriteUInt32(0);                     // unk_array_215_count
        w.WriteUInt32(0);                     // unk_array_34_count
        w.WriteUInt32(0);                     // unk_array_2166_count
        w.WriteUInt32(0);                     // unk_dword_93
        w.WriteUInt32(0);                     // unk_dword_272
        w.WriteUInt64(0);                     // unk_qword_2136
        w.WriteUInt64(0);                     // unk_qword_214
        w.WriteUInt32(0);                     // unk_array_2172_count  — unknownData7.unknownArray1
        w.WriteUInt32(0);                     // unk_dword_96          — unknownData7.unknownData2 {
        w.WriteUInt32(0);                     // unk_dword_275         —   u32, u32,
        w.WriteUInt64(0);                     // unk_qword_2178        —   u64 }
        w.WriteUInt32(0);                     // unk_array_218_count   — unknownData7.unknownArray2
        w.WriteUInt32(0);                     // unk_array_35_count    — unknownData7.unknownArray3
        w.WriteUInt8(0);                      // unk_byte_14           — unknownData7.unknownByte1

        // skinItems — {u32, u32, string} then three arrays (skinItems, emotes, itemCollection).
        // Agent 2b's territory; left empty here so the wardrobe has exactly one source.
        w.WriteUInt32(0);                     // unk_dword_103         — skinItems.unknownDword1
        w.WriteUInt32(0);                     // unk_dword_280         — skinItems.unknownDword2
        w.WriteString(string.Empty);          // unk_string_5          — skinItems.unknownString1
        w.WriteUInt32(0);                     // unk_array_2193_count  — skinItems.items
        w.WriteUInt32(0);                     // unk_array_2220_count  — skinItems.emotes
        w.WriteUInt32(0);                     // unk_array_36_count    — skinItems.itemCollection

        Mark("loadoutSlots");
        WriteLoadout(w, session);

        w.WriteUInt32(0);                     // unk_array_22537_count — h1emu unknownArray27
        w.WriteUInt32(0);                     // unk_array_22645_count — unknownData9.unknownArray1
        w.WriteUInt32(0);                     // unk_array_2275_count  — unknownData9 arrays
        w.WriteUInt32(0);                     // unk_array_37_count
        w.WriteUInt32(0);                     // unk_array_43_count
        w.WriteUInt32(0);                     // unk_array_52_count

        Mark("characterResources");
        WriteCharacterResources(w);

        Mark("skillPoints + skills");
        w.WriteUInt64(0);                     // skill_points_granted
        w.WriteUInt64(0);                     // skill_points_total
        w.WriteUInt64(0);                     // skill_points_spent
        w.WriteUInt64(0);                     // unk_qword_42
        w.WriteUInt64(0);                     // unk_qword_220
        w.WriteUInt32(0);                     // unk_dword_131
        w.WriteUInt32(0);                     // skills_count

        Mark("containers");
        WriteContainers(w);

        w.WriteUInt32(0);                     // unk_array_22978_count — h1emu unknownArray28
        w.WriteUInt32(0);                     // unk_array_221089_count — h1emu unknownArray29
        w.WriteUInt8(0);                      // quiz_complete
        w.WriteUInt64(0);                     // unk_qword_44
        w.WriteUInt32(0);                     // unk_dword_3628
        w.WriteUInt64(0);                     // vehicle_loadout_related_qword
        w.WriteUInt64(0);                     // unk_qword_3
        w.WriteUInt32(0);                     // vehicle_loadout_related_dword
        w.WriteUInt32(0);                     // unk_dword_4320 — base.ts `unknownDword40` (int32)

        // ── SendSelf admin tail: THREE bytes, not four. 4-vs-3 discrepancy RESOLVED. ──
        //
        // 2026-08-16 (Fable 5). The old code wrote FOUR trailing bytes into +0x11310..+0x11313
        // claiming `FUN_14036b1b0` does four one-byte reads there. That misread the parser. The
        // client's top-level SendSelf parser `FUN_14036b1b0` (decompiled in
        // out/sendself_pcdata_parser_20260815.c, lines ~850-946) reads, immediately AFTER
        // `unknownArray29` (FUN_140384910 -> +0x11288), EXACTLY this sequence:
        //
        //   1. u8   -> +0x11310                          quizComplete      (base.ts:1935, bool)
        //   2. u64  -> local_90  \  FUN_14054d580(...)    unknownQword1     (base.ts:1936)
        //   3. u32  -> uVar8     /                        unknownDword38    (base.ts:1937)
        //   4. u64  -> local_80  \                        vehicleLoadoutRelatedQword (:1939)
        //   5. u64  -> local_88   } FUN_14054d510(...)    unknownQword3     (base.ts:1944)
        //   6. u32  -> uVar12    /                        vehicleLoadoutRelatedDword (:1949)
        //   7. u32  -> uVar19   /                         unknownDword40    (base.ts:1953, int32)
        //   8. u8   -> +0x11311  (`!= '\0'`)              isAdmin           (base.ts:1954, bool)
        //   9. u8   -> +0x11312  (`!= '\0'`)              firstPersonOnly   (base.ts:1955, bool)
        //  10. u8   -> +0x11313  (raw byte, no `!= 0`)    spectatorFlags    (base.ts:1956, uint8)
        //
        // i.e. +0x11310 is quizComplete (read EARLY, right after the arrays) — which we ALREADY
        // write above as `quiz_complete`. The three bytes the parser reads at the very end are
        // +0x11311/+0x11312/+0x11313 = isAdmin/firstPersonOnly/spectatorFlags. That is THREE
        // trailing bytes, matching ClientProtocol_1087 base.ts:1954-1956 field-for-field (40-byte
        // tail total). The prior FOUR-byte write double-counted the +0x11310 (quizComplete) read
        // and left one surplus byte: with 41 tail bytes the client consumes 40 and the parser's
        // end-guard (`consumed < declaredLength`, FUN_14036b1b0 ~L947) trips FUN_140330ec0. The
        // fix removes that surplus byte AND names the fields.
        // ROUND 33 — the reference's IS ZERO, in an ADMIN session. `menu-wardrobe-report.md` §1 (payload
        // 3525-3527: "isAdmin / firstPersonOnly / spectatorFlags = 0 / 0 / 0") — the user was
        // playing as admin on the reference server at 16:48 and this byte is still 0, so whatever grants the reference's
        // console it is not this flag. Off-switch: ZoneSendSelf.SendSelfCapturedLayout.
        w.WriteUInt8(SendSelfCapturedLayout ? (byte)0 : (byte)1);   // +0x11311  isAdmin
        w.WriteUInt8(0);                      // +0x11312  firstPersonOnly = 0
        w.WriteUInt8(0);                      // +0x11313  spectatorFlags  = 0

        uint payloadLength = (uint)(w.Position - payloadStart);
        w.PatchUInt32(payloadLengthAt, payloadLength);
        byte[] packet = w.ToArray();

        // ROUND 24. The section map, kept, so a test can find a field by NAME instead of by a
        // hardcoded offset that the next field change silently invalidates. `--selftest-inventory`
        // reads `loadoutSlots` out of the built bytes this way.
        LastSections = sections;

        // The cheapest regression detector this packet has. The 2026-08-11 → 08-12 stall was a
        // 62-byte growth nobody was watching (2192 → 2254); a printed size makes the next one a
        // one-glance diff against the log. 1 opcode byte + 4 length bytes + payload.
        Console.WriteLine(
            $"[zone] SendSelfToClient built: {packet.Length} bytes "
                + $"(payload {payloadLength}, rifle-as-owned-item {(SendRifleAsOwnedItem ? "ON" : "off")}, "
                + $"equipment {(SendSelfCapturedLayout ? "reference implementation-layout" : OnOff(SendEquipment))}, "
                + $"loadout {OnOff(SendLoadout)}, "
                + $"containers {OnOff(SendContainers)})");

        // ROUND 24. The two dwords the EQUIPPED grid gates on, named, with the value this packet
        // just put in them — so the next click test can say "the server declared 17 and 22" and
        // a screenshot of an empty panel is then a CLIENT fact, not another guess.
        Console.WriteLine(
            SendSelfLoadoutSlots
                ? "[zone] SendSelf loadoutSlots: loadoutId "
                    + $"{ZoneLoadout.ActiveLoadoutId} -> pcData+0x10028, {ZoneLoadout.Slots.Count} slot(s) "
                    + "-> pcData+0x10050, currentSlotId "
                    + $"{(session is not null && session.CurrentLoadoutSlot != 0 ? session.CurrentLoadoutSlot : FistsLoadoutSlot)}"
                    + " -> pcData+0x10098. FUN_140b78310 needs the first > 0 AND the second != 0 "
                    + "before it draws one EQUIPPED slot box."
                : "[zone] SendSelf loadoutSlots: OFF (loadoutId 0, 0 slots) — the EQUIPPED panel "
                    + "CANNOT draw a slot box in this build. SendSelfLoadoutSlots=false.");

#pragma warning disable CS0162 // Unreachable while LegacyInventoryFraming is false — deliberate.
        if (LegacyInventoryFraming)
        {
            Console.WriteLine(
                "[zone] ⚠️ SendSelf LegacyInventoryFraming=true — 40 bytes the client does not "
                    + "read sit before `gender`, so every field from `recipes` on (stats, "
                    + "characterResources, loadoutSlots, containers) is read at the wrong offset.");
        }
#pragma warning restore CS0162

        LogSectionMap(sections, (int)payloadLength);

        return packet;
    }

    private static string OnOff(bool value) => value ? "ON" : "off";

    /// <summary>
    /// Prints where every named section began and how long it was, in payload-relative bytes.
    /// Diffing two of these is the whole point: the first row whose offset moves is where the
    /// packet changed, and on 1087 that is the only symptom a desync produces.
    /// </summary>
    private static void LogSectionMap(List<(string Name, int Offset)> sections, int payloadLength)
    {
        Console.WriteLine($"[zone] SendSelf section map ({sections.Count} marks, payload {payloadLength} B):");

        for (int i = 0; i < sections.Count; i++)
        {
            int end = i + 1 < sections.Count ? sections[i + 1].Offset : payloadLength;

            Console.WriteLine(
                $"[zone]   @{sections[i].Offset,5}  {end - sections[i].Offset,5} B  {sections[i].Name}");
        }
    }

    /// <summary>
    /// One component of a recipe. Nine fields, and the ONE part of the recipe element the
    /// 1080-derived schema got right: the client's component reader <c>FUN_140377840</c> reads
    /// 6x u32, u64, u32, u32 — exactly the generated schema's
    /// <c>unk_dword_2182, name_id9, icon_id, unk_dword_219, description_id, req_amount,
    /// unk_qword_3, unk_dword_315, item_def_id2_1</c>
    /// (<c>out/sendself_field_alignment_20260815.c</c> §2, "EXACT").
    /// </summary>
    private readonly record struct RecipeComponent(
        uint UnkDword1,
        uint NameId,
        uint IconId,
        uint UnkDword2,
        uint DescriptionId,
        uint RequiredAmount,
        ulong UnkQword,
        uint UnkDword3,
        uint ItemDefinitionId);

    /// <summary>
    /// One crafting recipe, in the 1087 element shape.
    ///
    /// <para>
    /// ⚠️ EIGHT u32s before <c>member_only</c>, not the SEVEN the generated schema declares.
    /// <c>client_protocol_1087.c</c> goes <c>bundle_count</c> -> <c>member_only</c> with nothing
    /// between them; the 1087 client's element reader <c>FUN_1403779d0</c> does not.
    /// Independently extracted twice — <c>out/sendself_field_alignment_20260815.c</c> §2 (from
    /// the decompile plus the datasource column map) and
    /// <c>out/sendself_bytewalk_verification_20260815.c</c> §4 (read widths recovered
    /// mechanically from the reader's bounds-check anchor) — and both give:
    /// </para>
    ///
    /// <code>
    ///   u32 -> row +0x00  recipe_id       u32 -> row +0x24  unk_dword_2  (no DS column)
    ///   u32 -> row +0x08  name_id         u32 -> row +0x28  bundle_count
    ///   u32 -> row +0x18  icon_id         u32 -> row +0x2c  unk_dword_3  *** MISSING ***
    ///   u32 -> row +0x1c  tint_value      u8  -> row +0x30  member_only
    ///   u32 -> row +0x20  description_id  u32 -> row +0x34  filter_id
    ///                                     [components array]
    ///                                     u32 -> row +0x04  item_definition_id
    /// </code>
    ///
    /// <para>
    /// The eighth dword is an INSERT, not a leading pad: the install site
    /// <c>FUN_14062afc0</c> keys the recipes datasource by <c>*(u32*)(row+0x00)</c>, so the first
    /// dword is definitively the recipe id. Row +0x2c has no datasheet column at all
    /// (<c>FUN_140bb5b10</c> GetColumnName / <c>FUN_140bb5e40</c> GetValue map columns 0..0xb to
    /// rows 0x00/0x08/0x18/0x20/0x30/0x1c/0x34/0x04/0x28 and never to 0x2c), which is exactly why
    /// a schema built from the datasheet never grew it.
    /// </para>
    ///
    /// <para>
    /// Why this matters even at count 0: a short element is 4 bytes of drift PER RECIPE, and the
    /// reader's failure mode is silent — it clamps the cursor to <c>end</c>, sets a sticky
    /// <c>fail</c> flag at +0x20, and every later array parser bails at the top of its loop. No
    /// crash, no client log line. Everything after <c>recipes</c> — the currency triple, equipment
    /// slots, loadout, character resources, containers — would simply never arrive.
    /// </para>
    /// </summary>
    private readonly record struct Recipe(
        uint RecipeId,
        uint NameId,
        uint IconId,
        uint TintValue,
        uint DescriptionId,
        uint UnkDword2,
        uint BundleCount,
        uint UnkDword3,
        byte MemberOnly,
        uint FilterId,
        uint ItemDefinitionId,
        RecipeComponent[] Components);

    /// <summary>
    /// EMPTY, and deliberately so. This server has never sent a recipe and nothing here changes
    /// that — <see cref="WriteRecipes"/> writes <c>recipes_count = 0</c> for an empty array, byte
    /// for byte what the previous hardcoded zero wrote. The point of the shape above is that it
    /// is CORRECT before anything ever populates this array; the 1080-derived seven-u32 form is
    /// the defect that cost the TypeScript server the whole SendSelf tail.
    /// </summary>
    private static readonly Recipe[] Recipes = [];

    private static void WriteRecipes(PacketWriter w)
    {
        w.WriteUInt32((uint)Recipes.Length);  // recipes_count

        foreach (Recipe recipe in Recipes)
        {
            w.WriteUInt32(recipe.RecipeId);       // recipes[].recipe_id        row +0x00
            w.WriteUInt32(recipe.NameId);         // recipes[].name_id8         row +0x08
            w.WriteUInt32(recipe.IconId);         // recipes[].icon_id          row +0x18
            w.WriteUInt32(recipe.TintValue);      // recipes[].unk_dword_2161   row +0x1c
            w.WriteUInt32(recipe.DescriptionId);  // recipes[].description_id   row +0x20
            w.WriteUInt32(recipe.UnkDword2);      // recipes[].unk_dword_217    row +0x24
            w.WriteUInt32(recipe.BundleCount);    // recipes[].bundle_count     row +0x28
            w.WriteUInt32(recipe.UnkDword3);      // recipes[].unk_dword_3      row +0x2c — 1087 ONLY
            w.WriteUInt8(recipe.MemberOnly);      // recipes[].member_only      row +0x30
            w.WriteUInt32(recipe.FilterId);       // recipes[].filter_id        row +0x34

            w.WriteUInt32((uint)recipe.Components.Length); // recipes[].components_count

            foreach (RecipeComponent component in recipe.Components)
            {
                w.WriteUInt32(component.UnkDword1);        // components[].unk_dword_2182
                w.WriteUInt32(component.NameId);           // components[].name_id9
                w.WriteUInt32(component.IconId);           // components[].icon_id
                w.WriteUInt32(component.UnkDword2);        // components[].unk_dword_219
                w.WriteUInt32(component.DescriptionId);    // components[].description_id
                w.WriteUInt32(component.RequiredAmount);   // components[].req_amount
                w.WriteUInt64(component.UnkQword);         // components[].unk_qword_3
                w.WriteUInt32(component.UnkDword3);        // components[].unk_dword_315
                w.WriteUInt32(component.ItemDefinitionId); // components[].item_def_id2_1
            }

            w.WriteUInt32(recipe.ItemDefinitionId); // recipes[].item_def_id3_2  row +0x04
        }
    }

    // =========================================================================================
    // THE TAIL — equipment / loadoutSlots / containers.
    //
    // All three shapes below were recovered from the 1087 client's own readers on 2026-08-15
    // (Ghidra 12.1.2 headless, read-only, image base 0x140000000) rather than from the
    // 1080-derived schema, because that schema is exactly what cost the reference server its
    // whole SendSelf tail (out/sendself_field_alignment_20260815.c). The top-level parser
    // FUN_14036b1b0 dispatches the tail in this order, and the addresses are the anchor for
    // everything that follows:
    //
    //   FUN_1403834b0 -> +0xd4c8    unknownArray19   (the currency triple, already sent)
    //   FUN_140387350 -> +0xd530    unknownArray20
    //   FUN_140387250 -> +0xdd58    unknownArray21
    //   FUN_140384d70 -> +0xe200    unknownArray22
    //   FUN_140384c20 -> +0xe330    unknownArray23
    //   FUN_140384140 -> +0xe3a0    equipment        *** WriteEquipment ***
    //   FUN_14037f330 -> +0xe6a0    unknownArray25
    //   FUN_140371590 -> +0xe748    unknownData5     (5 dwords)
    //   FUN_140371960 -> +0xf088    unknownData6     (3 dwords)
    //   FUN_140383940 -> +0xf148    implantSlots
    //   FUN_140367260 -> +0xf250    accountItems
    //   FUN_1403713d0 -> +0xf6e8    escrowAccountItems
    //   FUN_140372630 -> +0xfaf8    unknownData7
    //   FUN_1403791a0 -> +0xfe30    skinItems
    //   FUN_140372f40 -> +0x10028   loadoutSlots     *** WriteLoadout ***
    //   FUN_140384000 -> +0x10168   unknownArray27
    //   FUN_14037b4f0 -> +0x106a8   unknownData9
    //   FUN_140384420 -> +0x10a98   characterResources
    //   FUN_140378fe0 -> +0x10ce0   skillPointData
    //   FUN_1403846a0 -> +0x10d18   skills
    //   FUN_140383c00 -> +0x10ff8   containers       *** WriteContainers ***
    //   FUN_14037f130 -> +0x11090   unknownArray28
    //   FUN_140384910 -> +0x11288   unknownArray29
    //   u8 +0x11310 .. +0x11313     the four trailing bytes
    //
    // That is 24 dispatches against the 24 schema entries the writes above emit, in the same
    // order — so the C-server field names in this file and the reference's h1emu names are the
    // same fields, and the mapping is recorded in the inline comments.
    // =========================================================================================

    /// <summary>
    /// OFF, and NOT because the byte-walk is unfinished — it is clean (see
    /// <see cref="WriteEquipment"/>). This is a BEHAVIOURAL switch.
    ///
    /// <para>
    /// The reference server has never sent a non-empty <c>equipment</c> array on 1087: its
    /// <c>pGetSendSelf</c> writes a key called <c>equipmentSlots</c>, the 1087 schema's field is
    /// <c>equipment</c> with a different shape, and the <c>as any</c> hides the mismatch so the
    /// packer silently drops it (zonepackethandlers.ts, ROUND 16 note). The local player is
    /// dressed by <see cref="ZoneCharacterEquipment"/> (0x9501) instead.
    /// </para>
    /// <para>
    /// That is law 2: AT MOST ONE SetCharacterEquipment per burst and it must be LAST, because
    /// the client's self-apply re-derives loadout-backed slots from its own
    /// ClientItemDefinitions and strips anything with an empty MODEL_NAME. A second dressing
    /// source inside SendSelf is exactly the last-writer trap that produced the reference's
    /// half-dressed login (vest + cap + shades, no shirt/pants/shoes). Turning this on means
    /// deciding which of the two writers wins — a click-tested decision, not a flag flip.
    /// </para>
    /// </summary>
    private const bool SendEquipment = false;

    /// <summary>
    /// <b>ROUND 33 (r33-wardrobe) — the reference implementation's ADMIN-capture SendSelf layout.</b> Default ON =
    /// the reference's behaviour. <c>false</c> restores round 31's bytes exactly.
    ///
    /// <para>
    /// Three fields, all read off the ADMIN capture's own 3,528-byte menu SendSelf
    /// (<c>out\ingest-admin-20260822-part1\packets_1118_62892.log</c> L28, re-sent byte-identical
    /// at L48; parsed field-by-field in <c>out\wave20260822-admin\menu-wardrobe-report.md</c> §1):
    /// </para>
    /// <list type="number">
    /// <item><b>equipment</b> — the reference's array is NOT empty. Payload @1583 carries <c>count 1</c>:
    ///   profile_id <b>5</b>, tint <c>"Default"</c>, decal <c>"#"</c>, and <b>5 slots</b>
    ///   (2, 3, 4, 5, 7) each naming the loadout item's guid with the same two aliases. The match
    ///   variant (<c>packets_1119_53544.log</c> L21, <c>match-start-report.md</c> §2) is the SAME
    ///   packet with <b>7</b> slots — 28 (face) and 29 (eyes) join once the wardrobe picks are on
    ///   — so the array is simply "whatever the character is wearing", which is what this writer
    ///   now emits from <see cref="ZoneSession.Outfit"/>. The round-16 note below (the reference's
    ///   <c>as any</c> silently dropping <c>equipmentSlots</c>) described the TypeScript reference,
    ///   not the reference implementation's live server, and the capture outranks it (authority ladder, round 33
    ///   design §"Authority ladder").</item>
    /// <item><b>unknownArray19</b> (the currency triple) — <c>count 0</c>. the reference's Scrapyard counter is
    ///   fed by <c>ac 03</c> SetAccountCurrencyRecord (<c>ac03 01000000 52ce0000 00000000</c>,
    ///   P +5969), not by SendSelf, so the row we invented is one array element the client reads
    ///   and then overwrites.</item>
    /// <item><b>isAdmin</b> — <c>0</c>. Ours has been 1 since the byte-walk landed; the reference implementation's
    ///   own ADMIN session sends 0, i.e. the flag is not what grants the reference's console.</item>
    /// </list>
    /// <para>
    /// The other four §1 rows the report lists are ALREADY the reference's: <c>loadoutSlots</c> (loadout 17,
    /// 22 slots, current 7) since <see cref="SendSelfLoadoutSlots"/>, the 9
    /// <c>characterResources</c> incl. (68,68,5000) and (75,611,0) since
    /// <see cref="RetailCharacterResources"/>, the 57 stats since <see cref="RetailStatValues"/>,
    /// and profiles / items1 / containers 0.
    /// </para>
    /// <para>
    /// "Sent TWICE byte-identical" is the OTHER half of the reference's §1 and it is NOT owned here: the second
    /// copy rides the ClientIsReady reply, whose lever is
    /// <c>ZoneCaptureParity.UseSendSelfInReadyReply</c> — r33-match's file. Left alone on purpose;
    /// see the report's open questions.
    /// </para>
    /// </summary>
    internal const bool SendSelfCapturedLayout = true;

    /// <summary>The equipment profile id the reference's menu SendSelf declares (payload @1583). The same 5
    /// <c>ZoneCharacterEquipment</c> puts on <c>0x9501</c>.</summary>
    private const uint CapturedEquipmentProfileId = 5;

    /// <summary>The two alias strings every one of the reference's equipment rows carries, profile and slot
    /// alike (capture §1 / §2.6).</summary>
    private const string CapturedTintAlias = "Default", CapturedDecalAlias = "#";

    /// <summary>
    /// OFF, byte-walk CLEAN (see <see cref="WriteLoadout"/>). The reason is run discipline, not
    /// doubt about the bytes.
    ///
    /// <para>
    /// The build this ships in exists to prove one thing: that <c>items1_count = 0</c> lets the
    /// Solo transfer finish. The success oracle in <c>out/csharp_stall_diagnosis_20260815.md</c>
    /// §3 is literally "confirm on the wire that <c>zone opcode=0x03</c> is 2204 bytes in the
    /// transfer burst". Populating one loadout slot adds 29 bytes and makes that oracle read
    /// 2233 — a second variable in the run that must have exactly one.
    /// </para>
    /// <para>
    /// Turn on once <c>ClientIsReady #2</c> has been seen. The content is already chosen to
    /// agree with <c>ZoneWorldTransfer.SetLoadoutSlots</c> (0x87 0x04) byte for byte, which is
    /// the standing rule that the loadout packet and the flat store must never disagree.
    /// </para>
    /// </summary>
    private const bool SendLoadout = false;

    /// <summary>
    /// OFF. The container SHELL is byte-walked clean (see <see cref="WriteContainers"/>), but the
    /// <c>items</c> array inside it re-enters <c>FUN_140372230</c> — the very same 62-byte item
    /// element whose weapon-definition lookup wedged the transfer (see
    /// <see cref="SendRifleAsOwnedItem"/>). Any container with contents therefore carries the
    /// same risk as items1 and must wait for the same proof.
    ///
    /// <para>
    /// An EMPTY container is a different question and is merely unmotivated: this server has no
    /// inventory system, so there is nothing to put in one, and inventing a guid and a
    /// definition id that no item backs is a guess the client has no reason to like. The writer
    /// exists so that the day an inventory does, the shape is not re-derived from a 1080 schema.
    /// </para>
    /// </summary>
    private const bool SendContainers = false;

    /// <summary>One equipment slot, as <c>FUN_1403712b0</c> reads it: the slot id appears TWICE —
    /// once as the array element's hash key and again inside the data — then the item guid and
    /// two strings.</summary>
    private readonly record struct EquipmentSlot(uint SlotId, ulong Guid, string TintAlias, string DecalAlias);

    /// <summary>One equipment profile, as <c>FUN_140369730</c> reads it.</summary>
    private readonly record struct EquipmentProfile(
        uint ProfileId, uint UnkDword1, string TintAlias, string DecalAlias, EquipmentSlot[] Slots);

    /// <summary>EMPTY — see <see cref="SendEquipment"/>. 0x9501 is the single visual writer.</summary>
    private static readonly EquipmentProfile[] Equipment = [];

    /// <summary>
    /// ROUND 33 — the reference implementation's <c>equipment</c> array, built from what this character is actually
    /// wearing. ONE profile (id <see cref="CapturedEquipmentProfileId"/>), one slot row per outfit
    /// attachment in ascending slot order, every alias the reference's two strings.
    ///
    /// <para>
    /// <b>No session = no array</b>, and that is not a shortcut: every <c>--dump-*</c> instrument
    /// builds SendSelf from a bare <see cref="PlayerCharacter"/> with no outfit of its own, and the
    /// byte-frozen login dump must not start describing an outfit that only a live client has. A
    /// live menu login goes through <c>ZoneOnLogin</c> WITH its session, which is where the reference's five
    /// rows come from.
    /// </para>
    /// <para>
    /// Ascending slot order is the reference's: 2, 3, 4, 5, 7 in the menu packet and 2, 3, 4, 5, 7, 28, 29 in
    /// the match one (<c>match-start-report.md</c> §2 lists the extra pair as slots 0x1c/0x1d).
    /// <see cref="ZoneSession.Outfit"/> is stored in dressing order, so it is sorted here rather
    /// than trusted.
    /// </para>
    /// </summary>
    private static EquipmentProfile[] CapturedEquipment(ZoneSession? session)
    {
        if (session is null || session.Outfit.Count == 0)
        {
            return [];
        }

        EquipmentSlot[] slots =
        [
            .. session.Outfit
                .Where(a => a.Slot != 0)
                .OrderBy(a => a.Slot)
                .Select(a => new EquipmentSlot(
                    a.Slot,
                    ZoneCharacterEquipment.EquipmentGuidOf(a),
                    CapturedTintAlias,
                    CapturedDecalAlias)),
        ];

        return
        [
            new EquipmentProfile(
                CapturedEquipmentProfileId, 0, CapturedTintAlias, CapturedDecalAlias, slots),
        ];
    }

    /// <summary>
    /// <c>equipment</c>, at reader <c>FUN_140384140</c> (+0xe3a0). Byte-walked 2026-08-15:
    ///
    /// <code>
    ///   FUN_140384140:  [i32 count]  then per element
    ///                     u32 -> node[0xb4]   profileId (hash key, bucket = key &amp; 0xf)
    ///                     FUN_140369730(node, reader)
    ///   FUN_140369730:    u32 -> node[0]      unknownDword1
    ///                     FUN_140468340       string tintAlias
    ///                     FUN_140468340       string decalAlias
    ///                     FUN_140383770       equipmentSlots array
    ///   FUN_140383770:  [i32 count]  then per element
    ///                     u32 -> node+0x60    equipmentSlotId (hash key, bucket = key % 0x1f)
    ///                     FUN_1403712b0(node, reader)
    ///   FUN_1403712b0:    u32 -> node+0x20    equipmentSlotId (again)
    ///                     u64 -> node+0x28    guid
    ///                     FUN_140468340       string tintAlias
    ///                     FUN_140468340       string decalAlias
    /// </code>
    ///
    /// which is the reference's <c>equipment</c> + <c>equipmentSlotSchema</c> exactly, including
    /// the doubled slot id. Empty writes one u32 zero — byte for byte what the hardcoded
    /// <c>equipment_slots_count</c> wrote before this function existed.
    /// </summary>
    private static void WriteEquipment(PacketWriter w, ZoneSession? session)
    {
        EquipmentProfile[] profiles = SendSelfCapturedLayout
            ? CapturedEquipment(session)
            : SendEquipment ? Equipment : [];

        w.WriteUInt32((uint)profiles.Length);      // equipment_count

        foreach (EquipmentProfile profile in profiles)
        {
            w.WriteUInt32(profile.ProfileId);      // profile_id            node[0xb4]
            w.WriteUInt32(profile.UnkDword1);      // unk_dword_1           node[0]
            w.WriteString(profile.TintAlias);      // tint_alias
            w.WriteString(profile.DecalAlias);     // decal_alias

            w.WriteUInt32((uint)profile.Slots.Length);  // equipment_slots_count

            foreach (EquipmentSlot slot in profile.Slots)
            {
                w.WriteUInt32(slot.SlotId);        // equipment_slot_id     node+0x60 (hash key)
                w.WriteUInt32(slot.SlotId);        // equipment_slot_id     node+0x20 (in the data)
                w.WriteUInt64(slot.Guid);          // guid                  node+0x28
                w.WriteString(slot.TintAlias);     // tint_alias
                w.WriteString(slot.DecalAlias);    // decal_alias
            }
        }
    }

    /// <summary>One loadout slot. 29 bytes: 4+4+4+4+8+1+4.</summary>
    private readonly record struct LoadoutSlot(
        uint HotbarSlotId,
        uint LoadoutId,
        uint SlotId,
        uint ItemDefinitionId,
        ulong ItemGuid,
        byte UnkByte1,
        uint UnkDword1);

    /// <summary>
    /// ONE EMPTY SLOT, and the values are copied from <c>ZoneWorldTransfer.SetLoadoutSlots</c>
    /// deliberately: that packet (0x87 0x04) and this field describe the same loadout, and the
    /// standing rule is that the 0x8704 slot entry and the flat store never disagree — same
    /// slot id, same item definition, same guid. <c>unk_byte_1 = 255</c> is the C server's
    /// "nothing here" marker.
    ///
    /// <para>Inert until <see cref="SendLoadout"/> is true.</para>
    /// </summary>
    private static readonly LoadoutSlot[] Loadout = [new(0, 0, 0, 0, 0, 255, 0)];

    /// <summary>The loadout the slots belong to, and the slot the character has selected. Zero
    /// on both, matching the 0x8704 writer; the reference's schema defaults are 3 and 7, which
    /// is a KOTK survivor loadout this server does not have.</summary>
    private const uint LoadoutId = 0, CurrentSlotId = 0;

    /// <summary>
    /// <c>loadoutSlots</c>, at reader <c>FUN_140372f40</c> (+0x10028). Byte-walked 2026-08-15:
    ///
    /// <code>
    ///   FUN_140372f40:  u32 -> node[0]        loadoutId
    ///                   FUN_140383d60         loadoutSlots array
    ///                   u32 -> node[0x1c]     currentSlotId
    ///   FUN_140383d60:  [i32 count]  then per element
    ///                     u32 -> node[0xe]    hotbarSlotId (hash key, bucket = key &amp; 7)
    ///                     FUN_140372fd0(node, reader)
    ///   FUN_140372fd0:    u32 -> node[0]      loadoutId
    ///                     u32 -> node[1]      slotId
    ///                     FUN_140373170       loadoutItemData
    ///                     u32 -> node[8]      unknownDword1
    ///   FUN_140373170:      u32 -> node[0]    itemDefinitionId
    ///                       u64 -> node[2]    loadoutItemGuid
    ///                       u8  -> node[4]    unknownByte1
    /// </code>
    ///
    /// == the reference's <c>loadoutSlotsSchema</c> + <c>loadoutSlotData</c>, and == the element
    /// the 0x8704 writer already emits. Note the client pre-seeds currentSlotId's field with
    /// 0xffffffff before parsing, so "no selection" is -1 there, not 0 — worth remembering if a
    /// zero current slot ever looks like it selects slot 0.
    ///
    /// <para>
    /// <b>ROUND 24 — THIS FIELD IS THE EQUIPPED GRID.</b> Not the profile, not
    /// <c>Loadout.SelectLoadout</c>, not <c>Loadout.SetLoadoutSlots</c>. The decompile chain is
    /// short and complete (dumps in <c>out\wave20260821-r24\sendself-profile\</c>):
    /// </para>
    /// <code>
    ///   FUN_14036b1b0 (SendSelf parser, out\sspp.tmp:814)
    ///       FUN_140372f40((undefined4 *)(pcData + 0x10028), reader)
    ///
    ///   FUN_140372f40(node = pcData+0x10028):
    ///       *node        = u32 loadoutId              ->  pcData+0x10028
    ///       FUN_140383d60(reader, (longlong *)(node + 2))     // the list at pcData+0x10030
    ///       node[0x1c]   = u32 currentSlotId          ->  pcData+0x10098
    ///
    ///   FUN_140383d60(reader, list = pcData+0x10030):
    ///       *(int *)(list + 4) = *(int *)(list + 4) + 1;      // once per element
    ///                                                 ->  pcData+0x10050 IS THE SLOT COUNT
    ///
    ///   FUN_140b78310 (LoadoutSlotDefinitionDataSource populate — the EQUIPPED slot boxes):
    ///       if (FUN_1416a6ce0(pcData + 0x10028)       // == (DAT_143dc1020 &lt; loadoutId), &gt; 0
    ///           &amp;&amp; *(int *)(pcData + 0x10050) != 0)     // == at least one loadout slot
    /// </code>
    /// <para>
    /// So the panel's two gates are literally "SendSelf named a non-zero loadout" and "SendSelf
    /// listed at least one slot of it". Round 23 sent <c>loadoutId 0</c> and zero slots, so both
    /// were false and the client drew ZERO slot boxes — exactly what
    /// <c>out\wave20260820-r23\click-visual-report.md</c> section 4 shows.
    /// </para>
    /// <para>
    /// <b>Nothing else can set them.</b> A whole-binary <c>FindOffsetAccess 0x10028</c> (dump
    /// <c>gh_off_10028.txt</c>) finds 80 reading functions and, of the loadout-packet family
    /// (<c>FUN_1405ca670</c>/<c>FUN_1405ca4f0</c> = 0x8704, <c>FUN_1405ca160</c> = 0x8702,
    /// <c>FUN_1405ca780</c> = 0x8705, <c>FUN_1405c8860</c>), <b>not one</b>. Only
    /// <c>FUN_14036b1b0</c> (this packet) and <c>FUN_140b78310</c> (the reader above) touch it.
    /// Round 23's <c>SetProfile</c> + <c>SelectLoadout</c> + <c>SetLoadoutSlots</c> burst could
    /// never have moved these dwords.
    /// </para>
    /// <para>
    /// The content is the reference implementation's RETAIL capture, field for field: <c>loadoutId 17</c>, all
    /// <b>22</b> slots of loadout 17 (1, 2, 4, 5, 7, 10, 11, 12, 13, 14, 16, 25, 27, 28, 29, 38,
    /// 40, 41, 43, 45, 47, 48), <c>hotbarSlotId == slotId == unknownDword1</c>, every
    /// <c>unknownByte1 = 255</c>, <c>currentSlotId = 7</c> (FISTS). The reference builds the same
    /// shape in <c>basefullcharacter.ts:1067 pGetLoadoutSlot</c> / <c>:1203 pGetLoadoutSlots</c>
    /// and sends it from <c>character.ts:1180</c>.
    /// </para>
    /// <para>
    /// The slot ids and the occupants come from <see cref="ZoneLoadout"/> and the live session,
    /// which is the standing rule that this field and <c>0x87 0x04</c> never disagree: the
    /// transfer burst sends <c>SetLoadoutSlots</c> and then this packet, so a SendSelf with empty
    /// slots would undo the loadout the client had just been given.
    /// </para>
    /// </summary>
    private static void WriteLoadout(PacketWriter w, ZoneSession? session)
    {
#pragma warning disable CS0162 // Unreachable while SendSelfLoadoutSlots is true — deliberate.
        if (!SendSelfLoadoutSlots)
        {
            LoadoutSlot[] legacy = SendLoadout ? Loadout : [];

            w.WriteUInt32(SendLoadout ? LoadoutId : 0);   // loadout_id
            w.WriteUInt32((uint)legacy.Length);           // loadout_slots_array_count

            foreach (LoadoutSlot legacySlot in legacy)
            {
                WriteLoadoutSlot(w, legacySlot);
            }

            w.WriteUInt32(SendLoadout ? CurrentSlotId : 0);  // current_slot_id
            return;
        }
#pragma warning restore CS0162

        uint loadoutId = ZoneLoadout.ActiveLoadoutId;
        IReadOnlyList<uint> slots = ZoneLoadout.Slots;
        Dictionary<uint, InventoryItem>? occupants = session?.Loadout;

        w.WriteUInt32(loadoutId);                     // loadout_id        -> pcData+0x10028
        w.WriteUInt32((uint)slots.Count);             // loadout_slots_count -> pcData+0x10050

        foreach (uint slot in slots)
        {
            InventoryItem? item = null;
            occupants?.TryGetValue(slot, out item);

            WriteLoadoutSlot(
                w,
                new LoadoutSlot(
                    slot, loadoutId, slot, item?.ItemDefinitionId ?? 0, item?.Guid ?? 0, 255, slot));
        }

        // The capture's rule, and ZoneLoadout's: 7 (FISTS) for a character holding nothing —
        // 0 is not a slot of any loadout, and the client pre-seeds this field with -1.
        uint current = session is not null && session.CurrentLoadoutSlot != 0
            ? session.CurrentLoadoutSlot
            : FistsLoadoutSlot;

        w.WriteUInt32(current);                       // current_slot_id   -> pcData+0x10098
    }

    /// <summary>The capture's 29-byte loadout slot element — the same one <c>0x87 0x04</c>
    /// writes, so the two can never drift.</summary>
    private static void WriteLoadoutSlot(PacketWriter w, LoadoutSlot slot)
    {
        w.WriteUInt32(slot.HotbarSlotId);         // hotbar_slot_id     node[0xe] (hash key)
        w.WriteUInt32(slot.LoadoutId);            // loadout_id         node[0]
        w.WriteUInt32(slot.SlotId);               // slot_id            node[1]
        w.WriteUInt32(slot.ItemDefinitionId);     // item_def_id        loadoutItemData node[0]
        w.WriteUInt64(slot.ItemGuid);             // loadout_item_guid  loadoutItemData node[2]
        w.WriteUInt8(slot.UnkByte1);              // unk_byte_1         loadoutItemData node[4]
        w.WriteUInt32(slot.UnkDword1);            // unk_dword_1        node[8]
    }

    /// <summary>The capture's <c>currentSlotId</c> for empty hands. Mirrors
    /// <c>ZoneLoadout.FistsLoadoutSlot</c>.</summary>
    private const uint FistsLoadoutSlot = 7;

    /// <summary>
    /// One container. <c>Items</c> is deliberately absent: the container item element is
    /// <c>FUN_140372230</c>, the same reader as items1, and until weapon definitions register
    /// nothing may go through it. See <see cref="SendContainers"/>.
    /// </summary>
    private readonly record struct Container(
        uint LoadoutSlotId,
        ulong Guid,
        uint DefinitionId,
        ulong AssociatedCharacterId,
        uint Slots,
        bool ShowBulk,
        uint MaxBulk,
        uint UnkDword1,
        uint BulkUsed,
        bool HasBulkLimit);

    /// <summary>EMPTY — this server has no inventory. See <see cref="SendContainers"/>.</summary>
    private static readonly Container[] Containers = [];

    /// <summary>
    /// <c>containers</c>, at reader <c>FUN_140383c00</c> (+0x10ff8). Byte-walked 2026-08-15:
    ///
    /// <code>
    ///   FUN_140383c00:  [i32 count]  then per element
    ///                     u32 -> node+0x54    loadoutSlotId (hash key, bucket = key &amp; 7)
    ///                     FUN_14036f930(node, reader)
    ///   FUN_14036f930:    u64 -> node+0x00    guid
    ///                     u32 -> node+0x08    definitionId
    ///                     u64 -> node+0x10    associatedCharacterId
    ///                     u32 -> node+0x2c    slots
    ///                     FUN_14037f470       items array
    ///                     u8  -> node+0x29    showBulk
    ///                     u32 -> node+0x30    maxBulk
    ///                     u32 -> node+0x34    unknownDword1
    ///                     u32 -> node+0x38    bulkUsed
    ///                     u8  -> node+0x3c    hasBulkLimit
    ///   FUN_14037f470:  [i32 count]  then per element
    ///                     u32 -> node+0x68    itemDefinitionId (hash key)
    ///                     FUN_140372230       *** THE 62-BYTE ITEM ELEMENT ***
    /// </code>
    ///
    /// Note where the four scalars sit: <c>showBulk</c> comes AFTER the items array and the
    /// three bulk dwords after it — not grouped with <c>slots</c>, which is where a reader
    /// working from the field NAMES would put them. That ordering is the whole reason to walk
    /// the decompile rather than the schema.
    /// </summary>
    private static void WriteContainers(PacketWriter w)
    {
        Container[] containers = SendContainers ? Containers : [];

        w.WriteUInt32((uint)containers.Length);   // containers_count

        foreach (Container container in containers)
        {
            w.WriteUInt32(container.LoadoutSlotId);         // loadout_slot_id      node+0x54
            w.WriteUInt64(container.Guid);                  // guid                 node+0x00
            w.WriteUInt32(container.DefinitionId);          // definition_id        node+0x08
            w.WriteUInt64(container.AssociatedCharacterId); // associated_char_id   node+0x10
            w.WriteUInt32(container.Slots);                 // slots                node+0x2c

            // ALWAYS 0 while SendContainers is the only gate — an element here goes through
            // FUN_140372230 and would ask the client for a weapon definition all over again.
            w.WriteUInt32(0);                               // items_count

            w.WriteBool(container.ShowBulk);                // show_bulk            node+0x29
            w.WriteUInt32(container.MaxBulk);               // max_bulk             node+0x30
            w.WriteUInt32(container.UnkDword1);             // unk_dword_1          node+0x34
            w.WriteUInt32(container.BulkUsed);              // bulk_used            node+0x38
            w.WriteBool(container.HasBulkLimit);            // has_bulk_limit       node+0x3c
        }
    }

    /// <summary>
    /// Resource ids and types, from the C server's ResourceId / ResourceType enums. Health,
    /// stamina and bleeding only, matching the reference's battle-royale defaults.
    ///
    /// These were once suspected of gating sprint (stamina at 0). Tested in-world on the C server
    /// 2026-08-03, confirmed on the wire, and movement did not change — correct to send, but not
    /// a speed lever. Do not re-run that experiment.
    /// </summary>
    private const uint HealthId = 1, HealthType = 1;
    private const uint StaminaId = 6, StaminaType = 6;
    private const uint BleedingId = 21, BleedingType = 21;

    /// <summary>
    /// <b>ROUND 25 — send retail's NINE characterResources instead of three.</b> <c>false</c>
    /// restores health 10000 / stamina 600 / bleeding 0. The stamina value is the load-bearing
    /// one; see the write site.
    /// </summary>
    private const bool RetailCharacterResources = true;

    private static void WriteCharacterResources(PacketWriter w)
    {
        // ROUND 25 — THE RETAIL SET, from the reference implementation's capture (parsed in
        // out/wave20260821-r25/sendself-stats/retail.json). Nine resources, not three, and every
        // trailing field of every element is zero in retail exactly as this writer already emits
        // them — so the only thing that changes is the list.
        //
        // The one that matters for the user's "super speed" report is STAMINA: retail sends
        // 10000, this server sent 600. With the round-24 desync gone the client finally reads
        // both this list and StatId 52/54 (CriticalStaminaPercent / LowStaminaPercent), so 600
        // was a permanently-exhausted player — LowStaminaSpeedModifier 0.8 and, once
        // CriticalStaminaPercent stopped being the probe's 0.1, CriticalStaminaSpeedModifier 0.5
        // on top. Retail's own note in this file — "tested in-world, movement did not change" —
        // was measured through the desync and is retracted with the rest.
        (uint Type, uint Id, uint Value)[] resources = RetailCharacterResources
            ?
            [
                (HealthType, HealthId, 10000),      // 1  health
                (4, 4, 10000),
                (5, 5, 10000),
                (StaminaType, StaminaId, 10000),    // 6  stamina — was 600
                (12, 12, 0),
                (BleedingType, BleedingId, 0),      // 21 bleeding
                (0, 0, 0),
                (68, 68, 5000),
                (75, 611, 0),                       // outer/inner type 75, id 611 — retail's own
            ]
            :
            [
                (HealthType, HealthId, 10000),
                (StaminaType, StaminaId, 600),
                (BleedingType, BleedingId, 0),
            ];

        // ROUND 35 (r35-hotbar), USER RULING (a). The ninth element is the (6,6) STAMINA row and
        // it is the one thing in this packet the "no stamina, no breathing" ruling could touch.
        // It is KEPT by default and this fork is the one-flip lever, not a behaviour change: see
        // ZoneStamina.SendSelfKeepsStaminaRow for why keeping it is the safe half (the row is what
        // creates the resource in the client's PlayerResourceDataSource, and with
        // ZoneStamina.NoStamina2017 on nothing ever revises the value downward, so it can never
        // fall under LowStaminaPercent 15 and play the winded audio). With the switch true this
        // method is byte-identical to every round since 25.
#pragma warning disable CS0162 // const off-switch: the filtered arm is dead by design
        if (!ZoneStamina.SendSelfKeepsStaminaRow)
        {
            var kept = new List<(uint Type, uint Id, uint Value)>(resources.Length);

            foreach ((uint type, uint id, uint value) in resources)
            {
                if (type != StaminaType || id != StaminaId)
                {
                    kept.Add((type, id, value));
                }
            }

            resources = [.. kept];
        }
#pragma warning restore CS0162

        w.WriteUInt32((uint)resources.Length);   // character_resources_count

        foreach ((uint type, uint id, uint value) in resources)
        {
            w.WriteUInt32(type);              // resource_type1
            w.WriteUInt32(id);                // resource_id
            w.WriteUInt32(type);              // resource_type2
            w.WriteUInt32(0);                 // unk_array_22866_count
            w.WriteUInt32(value);             // value
            w.WriteUInt32(0);                 // unk_dword_130
            w.WriteUInt32(0);                 // unk_dword_295
            w.WriteUInt32(0);                 // unk_dword_360
            w.WriteUInt32(0);                 // unk_dword_431
            w.WriteUInt32(0);                 // unk_dword_524
            w.WriteUInt32(0);                 // unk_dword_622
            w.WriteUInt32(0);                 // unk_dword_721
            w.WriteUInt32(0);                 // unk_dword_819
            w.WriteUInt64(0);                 // unk_qword_41
            w.WriteUInt64(0);                 // unk_qword_219
            w.WriteUInt64(0);                 // unk_qword_3
            w.WriteUInt64(0);                 // unk_qword_4
            w.WriteUInt64(0);                 // unk_qword_53
            w.WriteUInt8(0);                  // unk_byte_25
            w.WriteUInt8(0);                  // unk_byte_2
        }
    }

    /// <summary>
    /// One player stat. `Variant` selects the payload the client reads next: 0 is a pair of u32s,
    /// 1 a pair of floats. The C server recomputes this from the values rather than trusting the
    /// reference JSON, so a stat is float-typed exactly when its base or modifier is non-integral.
    /// </summary>
    private readonly record struct Stat(uint Id, byte Variant, uint BaseInt, uint ModifierInt, float BaseFloat, float ModifierFloat)
    {
        public Stat(uint id, uint baseValue, uint modifier)
            : this(id, 0, baseValue, modifier, 0f, 0f) { }

        public Stat(uint id, float baseValue, float modifier)
            : this(id, 1, 0, 0, baseValue, modifier) { }
    }

    /// <summary>
    /// The player's stats, from the reference's data/2016/sampleData/stats.json.
    ///
    /// ⚠️ TESTED AND INERT END-TO-END on the C server. Two decisive in-world probes:
    /// SprintSpeedModifier 1.4 -> 5.0 moved the airborne speed median by 0.01 (1.360 -> 1.350,
    /// overlapping CIs, n>230 each), and CrouchSpeedModifier 0.7 -> 5.0 — a stat with no second
    /// gate — changed nothing at all, with every posture group sitting at 0.40 u/s. Both wire
    /// values were confirmed in the field dump before reading the result.
    ///
    /// So do NOT vary a speed value here expecting movement to change. The open question is why
    /// the whole list is ignored, and the live lead is elsewhere: the character moves ~3x faster
    /// in the air than on the ground, which points at something clamping grounded movement
    /// downstream of the entire posture-multiplier chain.
    /// </summary>
    /// <summary>
    /// <b>ROUND 25 — RETAIL-EXACT STAT VALUES.</b> <c>false</c> restores the eight round-24 probe
    /// values below. They are the only eight of the 57 that ever differed from retail, and every
    /// one of them was a deliberate PROBE — a value chosen to be obviously wrong so that an
    /// in-world reading would say whether stats3 reached the client at all.
    ///
    /// <para>
    /// It never did, and the reason is now known: the 40-byte SendSelf desync fixed in round 24
    /// (see <see cref="LegacyInventoryFraming"/>) meant the client read this array at the wrong
    /// offset and bailed. The doc block on the table said "TESTED AND INERT END-TO-END"; it was
    /// measuring the desync. **The probes are now LIVE**, which is why crouch, prone, walk and
    /// water all carry 0.1 into a client that finally reads them.
    /// </para>
    /// </summary>
    private const bool RetailStatValues = true;

    /// <summary>
    /// The player's 57 stats — <b>the reference implementation's RETAIL capture, id for id, type for type, value
    /// for value</b> (out/zonedecode_entities/ops/cPacketIdSendSelfToClient.txt, parsed
    /// in out/wave20260821-r25/sendself-stats/retail.json). The set of ids was already
    /// identical to retail's before this round; only eight VALUES differed, marked below.
    ///
    /// <para>
    /// ⚠️ The old doc block here said "TESTED AND INERT END-TO-END … do NOT vary a speed value
    /// here expecting movement to change". That is <b>retracted</b>: both in-world probes it
    /// cited ran against the desynced packet. These values are live, they are the client's whole
    /// movement model, and the calibrated jog falls straight out of them — see
    /// <c>ZoneSpeed.ClientOwnsSpeed</c>.
    /// </para>
    /// <para>
    /// Note the TYPE column is part of the data: retail sends ids 28, 29 and 52 as the INT
    /// variant with value 0 and id 54 as the FLOAT variant with value 15. Sending the other
    /// variant is a different eight bytes and a different reading.
    /// </para>
    /// </summary>
    private static readonly Stat[] Stats3 = BuildStats3();

    /// <summary>The retail table, with the round-24 probes put back when
    /// <see cref="RetailStatValues"/> is off.</summary>
    private static Stat[] BuildStats3()
    {
        Stat[] stats =
        [
        new( 0, 1u,     0u),                    // StatId.SwaySteadyMultiplier
        new( 1, 0u,     0u),                    // StatId.AudioAmpMultiplier
        new( 2, 1u,     0u),                    // StatId.MaxMovementSpeed
        new( 3, 0.75f,  0.0f),               // StatId.BackpedalSpeedModifier
        new( 4, 0.7f,   0.0f),                // StatId.CrouchSpeedModifier   ← round-24 probe was 0.10000000149011612f
        new( 5, 1.4f,   0.0f),                // StatId.SprintSpeedModifier
        new( 6, 0u,     0u),                    // StatId.SwimSpeedModifier
        new( 7, 0.75f,  0.0f),               // StatId.StrafeSpeedModifier
        new( 9, 0u,     0u),                    // StatId.BreathDrainRate
        new(10, 0u,     0u),                    // StatId.BreathInitialCost
        new(11, 0u,     1u),                    // StatId.BreathPenaltyDuration
        new(12, 0u,     0u),                    // StatId.BreathPenaltySwayMultiplier
        new(13, 0u,     0u),                    // StatId.BreathRechargeDelay
        new(14, 0u,     0u),                    // StatId.BreathRechargeRate
        new(15, 0u,     0u),                    // StatId.CurrencyBuff
        new(16, 0u,     0u),                    // StatId.XpBuff
        new(17, 0u,     0u),                    // StatId.CurrencyCapAuraxium
        new(18, 0u,     0u),                    // StatId.CurrencyCapPolymers
        new(19, 0u,     0u),                    // StatId.CurrencyCapCatalysts
        new(20, 0u,     0u),                    // StatId.CurrencyCapAlloys
        new(21, 0.6f,   0.0f),                // StatId.SprintAccelerationTime
        new(22, 0u,     0u),                    // StatId.SprintDecelerationTime
        new(23, 0u,     0u),                    // StatId.WaistTwistLimit
        new(24, 0.5f,   0.0f),                // StatId.ForwardAccelerationTime
        new(25, 0.5f,   0.0f),                // StatId.BackAccelerationTime
        new(26, 0.5f,   0.0f),                // StatId.StrafeAccelerationTime
        new(27, 0.2f,   0.0f),                // StatId.ForwardDecelerationTime
        new(28, 0u,     0u),                    // StatId.BackDecelerationTime   ← round-24 probe was 0.20000000298023224f
        new(29, 0u,     0u),                    // StatId.StrafeDecelerationTime   ← round-24 probe was 0.20000000298023224f
        new(32, 0u,     0u),                    // StatId.SquadCurrencyBuff
        new(33, 0u,     0u),                    // StatId.SquadXpBuff
        new(34, 0u,     1u),                    // StatId.TurnRateMultiplier
        new(37, 0u,     0u),                    // StatId.DeployInfoId
        new(40, 0u,     0u),                    // StatId.PassiveAcousticSensitivity
        new(41, 0u,     0u),                    // StatId.AggroAcousticSensitivity
        new(42, 0u,     0u),                    // StatId.PassiveVisualSensitivity
        new(43, 0u,     0u),                    // StatId.AggroVisualSensitivity
        new(44, 0u,     0u),                    // StatId.AggroThreshold
        new(45, 0u,     0u),                    // StatId.AggroDecayPerMillisecond
        new(46, 0u,     0u),                    // StatId.MinimumAggroIncidentValue
        new(47, 0u,     0u),                    // StatId.CameraShakeModifier
        new(48, 0u,     0u),                    // StatId.IffRange
        new(49, 0u,     0u),                    // StatId.FlinchModifier
        new(50, 0u,     0u),                    // StatId.AggroPassiveAcousticScalar
        new(51, 0u,     0u),                    // StatId.AggroPassiveVisualScalar
        new(52, 0u,     0u),                    // StatId.CriticalStaminaPercent   ← round-24 probe was 0.10000000149011612f
        new(53, 0.5f,   0.0f),                // StatId.CriticalStaminaSpeedModifier
        new(54, 15.0f,  0.0f),               // StatId.LowStaminaPercent   ← round-24 probe was 15u
        new(55, 0.8f,   0.0f),                // StatId.LowStaminaSpeedModifier
        new(56, 0u,     0u),                    // StatId.NominalStaminaPercent
        new(57, 0u,     0u),                    // StatId.NominalStaminaSpeedModifier
        new(67, 0.4f,   0.0f),                // StatId.ProneSpeedModifier   ← round-24 probe was 0.10000000149011612f
        new(68, 0.2f,   0.0f),                // StatId.ProneTurnRateModifier
        new(84, 1u,     0u),                    // StatId.ProneRollSpeedModifier
        new(85, 0.8f,   0.0f),                // StatId.WaterSpeedModifier   ← round-24 probe was 0.10000000149011612f
        new(86, 0.3f,   0.0f),                // StatId.WalkSpeedModifier   ← round-24 probe was 0.10000000149011612f
        new(89, 0u,     0u),                    // StatId.RewardPointBuff
        ];

        if (RetailStatValues)
        {
            return stats;
        }

#pragma warning disable CS0162 // Unreachable while RetailStatValues is true — deliberate.
        for (int i = 0; i < stats.Length; i++)
#pragma warning restore CS0162
        {
            stats[i] = stats[i].Id switch
            {
                4u => new(4u, 0.1f, 0.0f),   // StatId.CrouchSpeedModifier
                28u => new(28u, 0.2f, 0.0f),   // StatId.BackDecelerationTime
                29u => new(29u, 0.2f, 0.0f),   // StatId.StrafeDecelerationTime
                52u => new(52u, 0.1f, 0.0f),   // StatId.CriticalStaminaPercent
                54u => new(54u, 15u, 0u),   // StatId.LowStaminaPercent
                67u => new(67u, 0.1f, 0.0f),   // StatId.ProneSpeedModifier
                85u => new(85u, 0.1f, 0.0f),   // StatId.WaterSpeedModifier
                86u => new(86u, 0.1f, 0.0f),   // StatId.WalkSpeedModifier
                _ => stats[i],
            };
        }

        return stats;
    }

    /// <summary>
    /// One stat as this packet will send it, for the self-tests: <c>Variant</c> 0 = the int pair,
    /// 1 = the float pair. Round 25 — <c>--selftest-speed</c> asserts the speed stats against the
    /// retail capture's values through this, so a probe value can never come back unnoticed.
    /// </summary>
    public static (byte Variant, float Value)? StatValue(uint id)
    {
        foreach (Stat stat in Stats3)
        {
            if (stat.Id == id)
            {
                return (stat.Variant, stat.Variant == 0 ? stat.BaseInt : stat.BaseFloat);
            }
        }

        return null;
    }

    /// <summary>The stamina this packet declares — round 25's other live value. See
    /// <c>WriteCharacterResources</c>.</summary>
    public static uint DeclaredStamina => RetailCharacterResources ? 10000u : 600u;

    private static void WriteStats3(PacketWriter w)
    {
        w.WriteUInt32((uint)Stats3.Length);   // stats3_count

        foreach (Stat stat in Stats3)
        {
            w.WriteUInt32(stat.Id);           // stat_id55
            w.WriteUInt32(stat.Id);           // stat_id66
            w.WriteUInt8(stat.Variant);       // variable_u8_3_case

            if (stat.Variant == 0)
            {
                w.WriteUInt32(stat.BaseInt);      // base_1
                w.WriteUInt32(stat.ModifierInt);  // modifier_1
            }
            else
            {
                w.WriteSingle(stat.BaseFloat);      // base_2
                w.WriteSingle(stat.ModifierFloat);  // modifier_2
            }
        }
    }
}
