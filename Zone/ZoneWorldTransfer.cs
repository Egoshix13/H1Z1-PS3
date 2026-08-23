using LoginServer.Login;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// The reply to PlayerWorldTransferRequest (0xed) — the Solo transfer out of the LoginZone menu
/// backdrop and into the playable world.
///
/// The client sends the request when the player picks a mode; before this was handled it fired
/// and got nothing back, so the menu simply never went anywhere. Sequence and values follow
/// zonePacketHandler.c's ZONE_PLAYERWORLDTRANSFERREQUEST_ID case.
/// </summary>
internal static class ZoneWorldTransfer
{
    // =============================================================================================
    //  ROUND 33 — the reference implementation's ADMIN capture, zone session 1119
    //  (out/ingest-admin-20260822-part1/packets_1119_53544.log). He does NOT do an in-place
    //  transfer: the reference's menu session ends with a7 0d and the client dials a SECOND zone socket that
    //  runs a full login. That architecture stays ours (round-33 design, r33-match item 4) — what
    //  is copied here is the CONTENT and ORDER of what he puts on that socket:
    //
    //      +195  0b   ClientBeginZoning  "Z2", pos (-250.78, 506.06, -4931.02)   L12
    //      +195  dd03 Audio.PostEvent    "KotK_Loading"                          L13
    //      +211  ad23 SetSkinItem x16                                            L14-36
    //      +211  03   SendSelfToClient                                           L21
    //      +211  c9   Container                                                  L22
    //      +211  1113 ActivateProfile                                            L37
    //      +211  1d   GameTimeSync                                               L38
    //
    //  There is no `ee` PlayerWorldTransferReply and no `0f 0a` UpdateCharacterState anywhere in
    //  the reference's 9,852-packet session, and the reference's `11 0a` UpdateLocation does not arrive until +13,857 ms —
    //  long after the loading screen is down, with triggerLoadingScreen = 0 (L2847).
    // =============================================================================================

    /// <summary>
    /// <b>ROUND 33, default ON.</b> Do not send <c>0xee PlayerWorldTransferReply</c>.
    ///
    /// <para>
    /// the captured reference server never sends it: zero <c>ee</c> in either the menu session
    /// (<c>packets_1118_62892.log</c>) or the match session, against three sends in the 2026-08-19
    /// capture that round 21 read it from — those were a different flow (the reference's <c>a7 0d</c>
    /// hand-off), and the packet was already known to be inert: the decompiled dispatcher
    /// (<c>packet_dispatcher.c</c> case <c>0xee</c>) computes <c>granted = (value == 1)</c> and the reference's
    /// own reply carried 2, i.e. "not granted", while the transfer succeeded anyway. What moves
    /// the client is <see cref="ClientBeginZoning"/>.
    /// </para>
    /// <para>OFF restores the echoed reply exactly as round 21 wrote it.</para>
    /// </summary>
    internal const bool NoWorldTransferReply = true;

    /// <summary>
    /// <b>ROUND 33, default ON.</b> The two <c>ClientBeginZoning</c> tail dwords, from the reference's 215-byte
    /// <c>0b</c> (<c>packets_1119_53544.log</c> L12). Everything up to the weather block already
    /// matched; the last 20 bytes did not:
    ///
    /// <code>
    ///   the reference's:  05 | 05000000 | 00000000 | 02000000 | 00000000 | 00 00 00
    ///   ours: 05 | 05000000 | 00000000 | 00000000 | 4a1d3228 | 00 00 00
    ///                                      ^^^^^^^^   ^^^^^^^^
    ///                                      geometry   unk_dword_1 = 674,234,378
    /// </code>
    /// <para>
    /// So the reference's fourth dword — the slot the 1080 schema calls <c>name_id</c> and this file has long
    /// annotated as the geometry id — is <b>2</b>, and the <c>unk_dword_1</c> after it is <b>0</b>.
    /// Ours had them the other way about with a 674,234,378 that has no source in any capture,
    /// schema or decompile; it entered as a placeholder and stayed. Neither field has a known
    /// client reader, which is precisely why the capture is the only authority available.
    /// </para>
    /// <para>OFF restores 0 / 674234378.</para>
    /// </summary>
    internal const bool CapturedBeginZoningTail = true;

    /// <summary>
    /// <b>ROUND 33, default ON.</b> Order the in-place transfer burst the way he orders the reference's zone
    /// login: <c>0b ClientBeginZoning</c> FIRST (with the mandatory <c>cb</c> weather right behind
    /// it), then the dress, then <c>03 SendSelfToClient</c> LAST — and move our <c>11 0a</c>
    /// UpdateLocation to sit with <c>0b</c> rather than ahead of it.
    ///
    /// <para>
    /// Ours led with <c>0f 0a UpdateCharacterState</c> and <c>ee</c>, both of which this file has
    /// recorded as INERT for the self character since 2026-08-04, and put <c>11 0a</c> before the
    /// packet that raises the loading screen. the reference order is the one the reference's client has been tested
    /// against 9,852 packets deep. Nothing is added or removed by this switch — only the sequence
    /// changes — so it is safe to flip either way at a click-test.
    /// </para>
    /// </summary>
    internal const bool CapturedTransferBurstOrder = true;

    /// <summary>
    /// Where the player lands in Z2. The z is 290.21, ten metres on from the LoginZone lobby
    /// spawn in <see cref="ZoneSendSelf"/>; UpdateLocation and ClientBeginZoning below must
    /// agree with each other or the client loads one place and is told it is in another.
    ///
    /// SpawnY is MEASURED, not inherited. The C server transfers at y = 506.41 — LoginZone's
    /// ground height — which drops the player ~470 units into Z2 on every transfer. Its own
    /// movement analysis works around that by excluding "the spawn fall from y=506 to ground
    /// y=33.22" from its samples, so the fall was known and simply never fixed.
    ///
    /// The ground here was measured 2026-08-05 by decoding the client's own channel-2 position
    /// stream during that fall, at exactly this x/z:
    ///
    ///   506.41 -> 478.78 -> 364.35 -> 171.62 -> 34.12 (landed, speed 103.2 -> 3.7) -> 34.20
    ///
    /// Spawning at 34.4 then settled the character at **33.22** with no fall at all — and 33.22
    /// is the exact ground figure the C server's own movement analysis quotes for Z2, arrived at
    /// there by a completely different route. Two independent measurements agreeing is the
    /// reason this number is trusted.
    ///
    /// 33.4 gives the same 0.2 units of clearance the LoginZone spawn has. If this ever needs
    /// re-measuring: raise it, take a transfer, and read the settling value out of the position
    /// log — do not guess one.
    /// </summary>
    /// <remarks>
    /// <b>ROUND 21 MINIMAL HOOK (r21-retail-data, cross-file — declared in the report).</b> These
    /// three are no longer where a transfer lands. They are the FALLBACK, kept verbatim, and
    /// <see cref="ZoneStagingCompound"/> is now the source: the retail KOTK pre-game airfield in
    /// the north-west of Z2, one of 150 derived spawn points per character rather than 150 players
    /// in one spot. Everything above still describes how these numbers were measured and is why
    /// they are the thing the switch reverts TO. Flip
    /// <c>ZoneStagingCompound.RetailStagingCompound</c> to false and every call below returns
    /// exactly this triple again.
    /// </remarks>
    private const float SpawnX = -32.26f;
    private const float SpawnY = 33.4f;
    private const float SpawnZ = 290.21f;

    /// <summary>Where THIS character's transfer lands. One place, so the three packets that carry
    /// a position (UpdateLocation, ClientBeginZoning, SendSelf) cannot drift apart — the hazard the
    /// remarks above already name.</summary>
    private static (float X, float Y, float Z) SpawnFor(ZoneSession session) =>
        ZoneStagingCompound.RetailStagingCompound
            ? ZoneStagingCompound.SpawnFor(session.Character.CharacterId)
            : (SpawnX, SpawnY, SpawnZ);

    /// <summary>
    /// The transfer burst. Takes the SESSION rather than just the character since 2026-08-15:
    /// SetLoadoutSlots now declares the carrying container, whose guid is per-session, and the
    /// equipment is dressed from the player's wardrobe picks.
    /// </summary>
    /// <remarks>
    /// <b>WAVE r21-match-flow.</b> <paramref name="worldId"/> is <c>u32[0]</c> of the client's own
    /// <c>ed</c> request, echoed back in <see cref="PlayerWorldTransferReply"/>. The reference
    /// echoes it (capture: request carries 2, reply is <c>ee 02 00 00 00</c>) where we hardcoded 1;
    /// menu_gap_list.md row 2.3. The parameterless overload below keeps every existing call site —
    /// and the byte-frozen dumps — on the old value.
    /// </remarks>
    public static List<byte[]> Build(ZoneSession session) => Build(session, 1);

    public static List<byte[]> Build(ZoneSession session, uint worldId)
    {
        (float spawnX, float spawnY, float spawnZ) = SpawnFor(session);

        Console.WriteLine(
            $"[MATCH] transfer: {session.Character.Name} -> staging ({spawnX:0.##}, {spawnY:0.##},"
                + $" {spawnZ:0.##})"
                + (ZoneStagingCompound.RetailStagingCompound
                    ? " (retail KOTK staging compound)"
                    : " (legacy Z2 city spawn — RetailStagingCompound=false)"));

        List<byte[]> burst =
    [
        // The C server sends this first on every transfer. ⚠️ It is INERT for the self
        // character — tested 2026-08-04, byte-perfect on the wire, no unserialize error, and the
        // client ignored it. Kept only because it is what the reference does at this point; do
        // NOT read a working transfer as evidence that this packet does anything.
        UpdateCharacterState(session.Character.CharacterId),

        // ROUND 33 — dropped by default; see NoWorldTransferReply.
        .. (NoWorldTransferReply ? (List<byte[]>)[] : [PlayerWorldTransferReply(worldId)]),

        UpdateLocation(spawnX, spawnY, spawnZ),
        ClientBeginZoning(ZoneSettings.TransferZoneName, spawnX, spawnY, spawnZ),

        // ⚠️ MANDATORY, and the fix for the transfer stall. ClientBeginZoning RESETS the client's
        // WeatherDataSynced flag, and WaitForWorldReady blocks until a fresh UpdateWeatherData
        // (0xcb) arrives — every other gate reaches 1 and the client sits in LOADINGSCREEN
        // printing `WaitForWorldReady Status: … WeatherDataSynced=0` forever, never sending its
        // post-zone ClientIsReady, so the confirmation flow never runs.
        //
        // The 2026-08-12 C# baseline log (out\server.log, 944 lines) shows the defect on the wire
        // rather than by inference:
        //
        //   * 0xcb appears exactly THREE times in the whole run — lines 58, 108 and 534 — and
        //     every one is on a LOGIN path.
        //   * ClientBeginZoning (0x0b, 215 B) goes out at lines 446 and 902. There is not one
        //     0xcb after either.
        //   * `ClientIsReady #2` never appears; only #1 for each session (lines 156 and 579).
        //     That is the exact TS-documented fingerprint.
        //
        // This server has NO dynamic-weather ticker, so unlike the TS server it can never luck
        // into a packet here — the block is deterministic on every transfer. The TS server hit the
        // same wall and fixed it with an explicit step 4b at exactly this point in its burst
        // (findings.md 2026-08-12, "the loading-screen hang: ClientBeginZoning resets
        // WeatherDataSynced"); its one in-world run before that fix only got the packet because
        // dynamic weather happened to tick 5 ms after the burst.
        //
        // Same builder the login path uses (ZoneOnLogin.UpdateWeatherData) — the weather block is
        // written once, in ZoneOnLogin.WriteWeather, so this cannot drift from what
        // ClientBeginZoning and SendZoneDetails already told the client.
        ZoneOnLogin.UpdateWeatherData(),

        // Re-dress and re-send the character: the client rebuilds both across the world change.
        //
        // ⚠️ ORDER IS LOAD-BEARING (law 2: at most one SetCharacterEquipment per burst, and it must
        // be LAST; loadout FIRST). These two lines used to be the other way round, which is the
        // half-dressed-login defect the reference server hit and fixed on 2026-08-15 by swapping
        // exactly this pair (zonepackethandlers.ts:734 — `updateLoadout` then `updateEquipment`,
        // annotated "0x8704 FIRST: context menus + loadout datasources" / "0x9501 LAST: the single
        // visual writer").
        //
        // Loadout.SetLoadoutSlots (0x87 0x04) is not an inert list: its client handler runs a
        // SELF-APPLY (out\setloadoutslots_selfapply_20260815.c) that re-derives every
        // loadout-backed wearable slot from the client's OWN ClientItemDefinitions.txt and STRIPS
        // any whose MODEL_NAME is empty — which the KOTK kit's 2088 shirt / 2177 jeans / 2209 boots
        // all are. Sent last it therefore undid exactly the three slots the loadout covers (chest
        // 10, legs 14, feet 13) and left the rest standing: the vest-and-cap-but-white-boxers
        // signature in frames_142001/vp_026.png.
        //
        // ZoneSendSelf below is NOT a third visual writer and does not break "equipment LAST":
        // SendSelfToClient carries no usable equipment on 1087 (the 1087 schema's field has a
        // different shape and no attachmentData, so the packer drops it) — which is also why this
        // burst is the only thing that dresses the local player across a transfer.
        // ROUND 26 (one line, declared): the loadout's ItemAdds go out with it, so every guid
        // the 87 04 names exists in the client's flat item store before it is named - the
        // reference's invariant. See ZoneLoadout.DeclareLoadoutItems.
        // ROUND 27 (one argument, declared): `worldEntry: true` is the retail starter kit's single
        // call site. This burst is the character leaving the menu for a world, and it strips the
        // login outfit's rifle, backpack and body armour BEFORE the loadout below is projected
        // from that outfit and BEFORE BuildAndRecord puts the outfit on the wire two lines down -
        // so one flag fixes both the model and the picture. See ZoneLoadout.RetailStarterKit.
        .. ZoneLoadout.SetLoadoutSlotsBurst(session, worldEntry: true),

        // WAVE 2b (2026-08-15): dress from the SESSION, not from the fixed outfit table. This
        // built ZoneCharacterEquipment's static default until now — which is why nine wardrobe
        // picks survived the entire menu and vanished the instant the player pressed Solo: log
        // 18:45 line 3224, the five-slot default outfit sent two lines after
        // PlayerWorldTransferRequest, against the nine-slot picked outfit sent 126 lines earlier.
        // ROUND 24 equipment-resend hook (one line). BuildAndRecord: this IS the world-entry
        // re-assert - law 3, the visual writer last after SetLoadoutSlots above - and recording
        // it is what lets the next re-dress in the world be judged against what the client
        // actually holds. See ZoneCharacterEquipment.Build(ZoneSession) round-24 remarks.
        ZoneCharacterEquipment.BuildAndRecord(session, "world entry"),

        // At the Z2 spawn, NOT the LoginZone one this packet defaults to — it has to agree with
        // the UpdateLocation and ClientBeginZoning sent moments earlier.
        // ROUND 24 sendself-profile hook (one line): SetLoadoutSlots above and this packet's
        // `loadoutSlots` field describe the same loadout, so this one must see the same session.
        ZoneSendSelf.Build(session.Character, spawnX, spawnY, spawnZ, session),

        // ⚠️ NO ENTITIES HERE. They used to be, and the comment that stood in their place said
        // so plainly:
        //
        //   "LAST, and only here: entities belong to the world the player has just arrived in,
        //    and the player has to exist before anything can be placed around them."
        //   "A real server sends these on proximity rather than all at once. Doing it eagerly is
        //    fine for a handful of entities beside the spawn and removes distance from the list
        //    of things that could explain a null result."
        //
        // Both halves of that reasoning are sound and the conclusion was still wrong, for a
        // reason nothing in this file could have shown: this burst goes out in the same datagram
        // train as ClientBeginZoning, so the client is on a LOADING SCREEN when it arrives — and
        // the 2017 client silently DISCARDS lightweight adds received while loading (law 5,
        // findings entry 39). Eager sending here does not merely fail; the server then believes
        // those entities are spawned and never sends them again, so a single burst into the
        // discard window empties the world for the whole session.
        //
        // Entities are now released by ZoneWorldStream, after the post-zone ClientIsReady and a
        // short run of in-world position updates, and streamed by proximity from the real Z2
        // world data (ZoneWorldObjects). The hardcoded five NPCs / two vehicles / decoy player
        // survive only as the no-data-tree fallback, sent through that same gate.
    ];

        return CapturedTransferBurstOrder ? LikeCapturedZoneLogin(burst) : burst;
    }

    /// <summary>
    /// Re-orders the burst above into the reference implementation's zone-login order without adding or removing one
    /// packet: <c>0b ClientBeginZoning</c> first, the mandatory <c>cb UpdateWeatherData</c> that
    /// re-arms <c>WeatherDataSynced</c> immediately behind it, then everything else in the order it
    /// was written. See <see cref="CapturedTransferBurstOrder"/>.
    ///
    /// <para>
    /// Selection is by leading opcode byte rather than by index so that a later edit to the list —
    /// another agent adding a packet, a switch removing one — cannot silently re-order the wrong
    /// two entries. If either packet is absent the list is returned untouched.
    /// </para>
    /// </summary>
    private static List<byte[]> LikeCapturedZoneLogin(List<byte[]> burst)
    {
        int zoning = burst.FindIndex(p => p.Length > 0 && p[0] == 0x0b);
        int weather = burst.FindIndex(p => p.Length > 0 && p[0] == 0xcb);

        if (zoning < 0 || weather < 0)
        {
            return burst;
        }

        byte[] beginZoning = burst[zoning];
        byte[] weatherData = burst[weather];

        List<byte[]> ordered = [beginZoning, weatherData];

        for (int i = 0; i < burst.Count; i++)
        {
            if (i != zoning && i != weather)
            {
                ordered.Add(burst[i]);
            }
        }

        return ordered;
    }

    /// <summary>Character_UpdateCharacterState (0x0f 0x000a). state4 = 0 clears
    /// userMovementDisabled; every other state byte is left alone.</summary>
    private static byte[] UpdateCharacterState(ulong characterId)
    {
        var w = new PacketWriter(32);
        w.WriteUInt8(0x0f);
        w.WriteUInt8(0x0a);
        w.WriteUInt8(0x00);

        w.WriteUInt64(characterId);              // character_id
        for (int state = 0; state < 7; state++)
        {
            w.WriteUInt8(0);                     // state1..state7 — state4 = 0 is the unfreeze
        }

        w.WriteUInt8(0);                         // placeholder
        w.WriteUInt32((uint)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() & 0x7fffffff)); // game_time

        return w.ToArray();
    }

    /// <summary>
    /// PlayerWorldTransferReply (<c>0xee</c>) — <b>echoes the world id the client asked for.</b>
    ///
    /// <para>
    /// This wrote a hardcoded 1 until 2026-08-21. The capture shows the reference answering
    /// <c>ee 02 00 00 00</c> to a request whose <c>u32[0]</c> is 2, three times out of three, and
    /// the client's own log in the same datagram says "transferred to server <b>2</b>". Our client
    /// asks for whatever it asks for; echoing is the only answer that is right for both values.
    /// </para>
    /// <para>
    /// ⚠️ Worth knowing before reading anything into this packet: the decompiled dispatcher
    /// (<c>packet_dispatcher.c</c> case <c>0xee</c>) computes <c>granted = (value == 1)</c>, so the
    /// reference's own 2 takes the "not granted" bool path — and the transfer plainly succeeds
    /// anyway. <b><c>ee</c> is an acknowledgement, not the thing that moves the client</b>
    /// (menu_lobby_flow.md §2.2). What moves it here is <see cref="ClientBeginZoning"/>.
    /// </para>
    /// </summary>
    private static byte[] PlayerWorldTransferReply(uint worldId)
    {
        var w = new PacketWriter(8);
        w.WriteUInt8(0xee);
        w.WriteUInt32(worldId);                  // world_id_reply — echoed, not invented
        return w.ToArray();
    }

    /// <summary>
    /// ClientUpdate_UpdateLocation (0x11 0x000a). trigger_loading_screen is what puts the
    /// loading screen up for the world change; without it the client teleports with no cover.
    ///
    /// <para>
    /// The bytes were <c>11 00 0a</c> until the wire order was settled — a big-endian sub-id,
    /// which the client reads as sub <c>0x0a00</c>: not a packet, so it was dropped. The client
    /// itself settles the question, since its own outbound messages are captured writing
    /// <c>11 44 00</c>, <c>27 19 00</c>, <c>68 0a 00</c> and <c>45 01 00</c> — sub-ids
    /// little-endian, every time. The schema's <c>0xa00</c> is <c>0x000a</c> byte-swapped, the
    /// same defect as <c>Command_RunSpeed</c>'s <c>0xc604</c>.
    /// </para>
    /// <para>
    /// This means the client has never received an authoritative position for the transfer.
    /// The loading screen appears anyway because <see cref="ClientBeginZoning"/> raises it.
    /// </para>
    /// </summary>
    private static byte[] UpdateLocation(float x, float y, float z)
    {
        var w = new PacketWriter(48);
        w.WriteUInt8(0x11);
        w.WriteUInt8(0x0a);
        w.WriteUInt8(0x00);

        w.WriteVector4(x, y, z, 1f);                 // position
        w.WriteVector4(0f, 0f, 0f, 1f);              // rotation — identity
        w.WriteBool(true);                           // trigger_loading_screen
        w.WriteUInt8(0);                             // unk_u8_1
        w.WriteBool(false);                          // unk_bool

        return w.ToArray();
    }

    /// <summary>
    /// ClientBeginZoning (0x0b) — names the world to load. This is where "Z2" belongs, and it
    /// is the one place the zone name is NOT "LoginZone".
    /// </summary>
    private static byte[] ClientBeginZoning(string zoneName, float x, float y, float z)
    {
        var w = new PacketWriter(256);
        w.WriteUInt8(0x0b);

        w.WriteString(zoneName);
        w.WriteUInt32(4);                            // zone_type
        w.WriteVector4(x, y, z, 1f);                 // pos — kept in step with UpdateLocation
        w.WriteVector4(0f, 0f, 0f, 1f);              // rot

        ZoneOnLogin.WriteWeather(w);

        w.WriteUInt8(5);                             // unk_byte_1
        w.WriteUInt32(5);                            // zone_id_1
        w.WriteUInt32(0);                            // zone_id_2

        // NOT the name id, despite the schema's label: on the wire this slot is geometry_id, one
        // off from the reference (ClientProtocol_1080/base.ts). 7699 is the name id and belongs
        // in SendZoneDetails, not here; the reference's geometry_id default is 0.
        // ROUND 33 — the reference's 2 / 0. See CapturedBeginZoningTail for the byte-level diff.
        w.WriteUInt32(CapturedBeginZoningTail ? 2u : 0u);          // name_id (really geometry_id)

        w.WriteUInt32(CapturedBeginZoningTail ? 0u : 674234378u);  // unk_dword_1
        w.WriteBool(false);                          // unk_bool_1
        w.WriteBool(false);                          // wait_for_zone_ready
        w.WriteBool(false);                          // unk_bool_2

        return w.ToArray();
    }

    /// <summary>
    /// The last 20 bytes of a real <c>ClientBeginZoning</c> — everything after the weather block —
    /// so <c>--selftest-match</c> can assert them against the reference's hex without a session, a world or a
    /// spawn table. Built from the real writer, not a copy of it, so a change to either dword is
    /// caught here.
    /// </summary>
    internal static byte[] ClientBeginZoningTailForSelfTest()
    {
        byte[] packet = ClientBeginZoning("Z2", 0f, 0f, 0f);
        return packet[^20..];
    }

    /// <summary>
    /// Loadout_SetLoadoutSlots (0x87 0x04). One empty slot — there is no inventory yet, and
    /// unk_byte_1 = 255 is the C server's "nothing here" marker.
    ///
    /// <para>
    /// <b>⚠️ The sub-opcode is u8, not u16 — wire is <c>87 04</c>, corrected 2026-08-15.</b> This
    /// wrote <c>87 04 00</c> until now, on the strength of "proven by C# writer bytes". Ghidra
    /// RETRACTED that 2026-08-13 (docs/ghidra-knowledge/01-protocol-opcode-authority.md §2.10;
    /// out/loadout_family_dispatch.c, out/moveitem_selectslot_header_writers.c,
    /// out/loadout_msg_deserializer.c): the family sub-dispatcher <c>FUN_1405c9f60</c> reads the
    /// sub as ONE byte (<c>(char)*(payload+1)</c>, valid 1..7), and the client's own SelectSlot
    /// header writer <c>FUN_1405c62f0</c> emits u8 base + u8 sub → <c>87 06</c>.
    /// </para>
    /// <para>
    /// The old reading mistook the PAYLOAD's leading <c>0x00</c> — the low byte of this
    /// little-endian characterId — for a third opcode byte. The 2026-08-12 baseline log shows the
    /// consequence directly: <c>8704008c6ed4103a1b02f300…</c>, where the real characterId is
    /// <c>8c6ed4103a1b02f3</c>. With a 3-byte header the client starts the guid one byte early,
    /// reads <c>008c6ed4103a1b02</c>, fails the guid gate and <b>silently drops the packet</b> —
    /// so this send has never landed, on any run.
    /// </para>
    /// <para>
    /// <b>Sub-opcode width is per FAMILY, never per protocol.</b> Do not generalise this to the
    /// neighbouring writers: <c>0x0f</c> and <c>0x11</c> in this same file are u16 LE (3-byte) and
    /// stay that way. This is also the standing example of the C# tree's byte authority expiring —
    /// it is authority for what was measured on it 2026-08-03 → 08-11, explicitly not for anything
    /// settled after.
    /// </para>
    /// </summary>
    /// <summary>
    /// <b>2026-08-15: this now declares the CARRYING CONTAINER, and that is what makes the
    /// inventory's slot panel exist.</b>
    ///
    /// <para>
    /// It used to send one all-zero slot with <c>loadout_id 0</c>. The click-test after ground
    /// loot started being granted was "when I pick items up it shows in inventory" — but "theres
    /// no sound and slots like there was on the TS server". The carrying GRID and the container
    /// SLOT PANEL are two different client datasources: the grid is a flat store fed by
    /// <c>ClientUpdate.ItemAdd</c>, while the panel is
    /// <c>Loadouts.LoadoutSlotContainerDataSource</c>, which starts from a LOADOUT SLOT, resolves
    /// its definition to a containerDefinitionId and only then looks for a live container. With
    /// no slot declaring the pouch, there was nothing for it to start from.
    /// </para>
    /// <para>
    /// Three fields change, all to what the reference sends for a player character
    /// (<c>Character.pGetLoadoutSlots</c>, character.ts:1390-1424, and <c>pGetLoadoutSlot</c>
    /// :1067-1080):
    /// </para>
    /// <list type="number">
    /// <item>
    /// <c>loadout_id</c> 0 → 3. The reference's own comment on this field is literally
    /// <c>// needs to be 3</c> (character.ts:1419), and 3 is <c>LoadoutIds.CHARACTER</c>. It is
    /// the key the client resolves slot definitions through, so with 0 the slot ids below mean
    /// nothing to it.
    /// </item>
    /// <item>
    /// The one slot is the Belt Pouch in slot 25 instead of an empty slot 0. Slot 0 is not a real
    /// loadout-3 slot; 25 is (LoadoutSlots.json, and LoadoutSlotItemClasses.json maps the pouch's
    /// ITEM_CLASS 25013 to exactly that slot).
    /// </item>
    /// <item>
    /// <c>hotbar_slot_id</c> and <c>unk_dword_1</c> carry the slot id rather than 0 — the
    /// reference sets both to <c>slotId</c>, and it notes hotbarSlotId "affects Equip Item
    /// context entry packet, and Container.MoveItem".
    /// </item>
    /// </list>
    /// <para>
    /// <b>⚠️ WHY THIS DOES NOT UNDRESS THE CHARACTER.</b> This packet's self-apply
    /// (<c>FUN_1405ca4f0</c>, out/setloadoutslots_selfapply_20260815.c) re-derives loadout-backed
    /// WEARABLE slots from the client's own ClientItemDefinitions and strips any whose MODEL_NAME
    /// is empty — the half-dressed-login mechanism. The belt pouch cannot trip it: row 1529 of
    /// the 2017 ClientItemDefinitions has <c>ACTIVE_EQUIP_SLOT_ID 0</c> AND
    /// <c>PASSIVE_EQUIP_SLOT_ID 0</c>, so it maps to no wearable slot at all and there is nothing
    /// for the strip to act on. (Its MODEL_NAME is indeed empty — that is why the check that
    /// matters is the equip-slot one.) The reference ships this exact slot for every KOTK
    /// character and its login is currently correct, which is the second, independent reason to
    /// believe it.
    /// </para>
    /// <para>
    /// Law 2 ordering is untouched and still holds: this goes out BEFORE
    /// <see cref="ZoneCharacterEquipment"/>, which remains the single visual writer and remains
    /// last. No equipment builder was touched.
    /// </para>
    /// <para>
    /// ⚠️ <see cref="ZoneSendSelf"/>'s <c>loadoutSlots</c> field describes the same loadout and
    /// the standing rule is that the two never disagree. It is currently OFF (its
    /// <c>SendLoadout</c> const), so there is nothing to keep in step today — but whoever turns
    /// it on must copy the slot below, not the empty one its comment was written against.
    /// </para>
    /// </summary>
    /// <remarks>
    /// ⚠️ <b>The writer moved to <see cref="ZoneLoadout"/> on 2026-08-20</b> and this call site is
    /// byte-frozen: with an empty <see cref="ZoneSession.Loadout"/> and
    /// <see cref="ZoneSession.CurrentLoadoutSlot"/> 0 — which is every login — the builder emits
    /// the exact bytes this method used to write by hand. It was moved so that an in-world equip
    /// can re-send the SAME loadout with one more slot in it instead of a second, drifting copy of
    /// the field order.
    /// </remarks>
    private static byte[] SetLoadoutSlots(ZoneSession session) =>
        ZoneLoadout.SetLoadoutSlots(session);
}
