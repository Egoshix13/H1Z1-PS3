using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// Command_InteractionString (0x09 0x002d) — the prompt that appears when the player looks at
/// something interactable.
///
/// <para>
/// <b>This is the missing half of the interaction loop.</b> The client polls it constantly:
/// standing beside the offroader it sent this packet <b>40 times in one run</b>, each carrying
/// that vehicle's guid, and the server answered none of them. The client is asking "what does
/// interacting with this say?" — with no answer there is no prompt, and with no prompt the
/// interact key does nothing. That is why pressing E produced no <c>InteractRequest</c> at all;
/// the key was never bound to anything.
/// </para>
///
/// <para>
/// The sequence is: client sends InteractionString(guid) -> server replies
/// InteractionString(guid, stringId) -> the client shows that prompt -> the player presses the
/// key -> client sends <c>InteractRequest</c> -> server seats them with
/// <see cref="ZoneMount.Response"/>. Only the first reply was missing, and it blocked everything
/// downstream of it.
/// </para>
/// </summary>
internal static class ZoneInteraction
{
    private const byte CommandBase = 0x09;
    private const ushort InteractionStringSub = 0x002d;

    /// <summary>
    /// String ids are indices into the client's own localised string table, not text we choose.
    /// From the reference's interaction handler: 15 is the vehicle prompt, 29 a generic object,
    /// 78 a door. Sending a wrong id shows the wrong words but still produces a working prompt,
    /// so a nonsensical caption here is a cosmetic bug and not a broken interaction.
    /// </summary>
    public const uint VehicleStringId = 15;

    /// <summary>Generic object prompt — what the loot bags get.</summary>
    public const uint ObjectStringId = 29;

    private const byte CharacterBase = 0x0f;

    /// <summary>
    /// ⚠️ <b>u8, and the packet is two header bytes — <c>0f 01</c>, corrected 2026-08-15.</b>
    ///
    /// <para>
    /// This wrote <c>0f 01 00</c> until now, on the strength of the family rule in
    /// <c>docs/ghidra-knowledge/01-protocol-opcode-authority.md §2.3</c>, which lists Character
    /// <c>0x0f</c> as u16 LE. That entry is WRONG, and it is wrong for a traceable reason: it
    /// rests on one 2026-08-13 change to <c>Character.UpdateCharacterState</c> that was reasoned
    /// from a schema table, never measured — and that packet is separately documented as INERT,
    /// so it could never have contradicted itself.
    /// </para>
    /// <para>
    /// The family dispatcher settles it. <c>out/character_family_handler.c</c> (FUN_140402e70,
    /// the base-0x0f handler) reads <c>param_2[0]</c> as the base byte, then
    /// <c>(int)(char)*puVar9</c> — <b>ONE signed byte</b> — as the sub, advances the cursor by
    /// exactly 1, and reads the entity guid as a <c>longlong</c> immediately after it. Its
    /// <c>case 1:</c> is this packet. <c>out/doorstate_native_swing_20260814.c §1</c> says the
    /// same thing from the other end: <c>0x0f51</c>'s reader takes <c>buf[0]</c> u8 base,
    /// <c>buf[1]</c> s8 sub, <c>buf[2]</c> u64 characterId, with an EXACT 15-byte length.
    /// </para>
    /// <para>
    /// With three header bytes the client started the guid one byte early, read
    /// <c>00 &lt;first 7 bytes of the guid&gt;</c>, failed the entity lookup and dropped the
    /// packet in silence — so no entity this server has ever asked to be removed has been
    /// removed. That is invisible until something depends on it, which proximity despawn now
    /// does. The reference server sends the 2-byte form and its despawns are click-proven.
    /// </para>
    /// <para>
    /// <b>Not generalised.</b> <see cref="ZoneWorldTransfer"/>'s <c>UpdateCharacterState</c>
    /// (<c>0f 0a 00</c>) is wrong by exactly this evidence and is deliberately left alone: it is
    /// INERT today, and correcting it would make a packet in the transfer burst LIVE for the
    /// first time. That belongs in a run of its own with one variable in it.
    /// </para>
    /// </summary>
    private const byte RemovePlayer = 0x01;

    /// <summary>
    /// Character_RemovePlayer (0x0f 0x0001) — deletes an entity from the client's world.
    ///
    /// <para>
    /// Used here as the visible half of picking a loot bag up. Real looting is a container
    /// system with its own packet family and none of it is implemented; this is honest about
    /// being a placeholder — the bag disappears, and nothing enters an inventory.
    /// </para>
    /// <para>
    /// <c>unknownWord1</c> is 1, not 0. The reference notes it "must be 1 to work as remove
    /// gracefully"; at 0 the entity goes but the client does not tidy up after it.
    /// </para>
    /// </summary>
    public static byte[] Remove(ulong guid)
    {
        var w = new PacketWriter(32);

        w.WriteUInt8(CharacterBase);
        w.WriteUInt8(RemovePlayer); // u8 sub — NOT followed by a 0x00, see above

        w.WriteUInt64(guid);        // characterId
        w.WriteUInt16(1);           // unknownWord1 — must be 1
        w.WriteBool(false);         // unknownBool1
        w.WriteUInt32(0);           // unknownDword1
        w.WriteUInt32(0);           // effectDelay
        w.WriteUInt32(0);           // effectId
        w.WriteUInt32(0);           // stickyEffectId
        w.WriteUInt32(0);           // timeToDisappear

        return w.ToArray();
    }

    /// <summary>
    /// Character_PlayWorldCompositeEffect (<c>0x0f 0x43</c>) — the pickup sound.
    ///
    /// <para>
    /// A "composite effect" is the client's bundle of particle + SOUND, looked up by id in its
    /// own table, so this one packet is the whole of the noise picking something up makes. The
    /// reference fires it as the FIRST thing <c>pickupItem</c> does (zoneserver.ts:9524-9529),
    /// before the item is granted and while the world entity still exists:
    /// </para>
    /// <code>
    ///   this.sendCompositeEffectToAllWithSpawnedEntity(
    ///     this._spawnedItems, object,
    ///     this.getItemDefinition(item.itemDefinitionId)?.PICKUP_EFFECT
    ///       ?? Effects.SFX_Item_PickUp_Generic);
    /// </code>
    /// <para>
    /// It is addressed to the ITEM's guid and the ITEM's position, not the player's — the sound
    /// comes from where the thing was lying. That is also why it must be sent before
    /// <see cref="Remove"/>: an effect anchored to an entity the client has already deleted has
    /// nowhere to play.
    /// </para>
    /// <para>
    /// <b>Two header bytes</b>, per the corrected Character-family rule — see
    /// <see cref="RemovePlayer"/> for the dispatcher evidence. Registration row confirmed at
    /// <c>out/registrations.md:866</c>: <c>0x0f | 0x0043 | cCharacterPacketIdPlayWorldCompositeEffect</c>.
    /// Size is fixed at <see cref="PlayWorldCompositeEffectBytes"/>: 2 header + 8 characterId +
    /// 4 effectId + 16 position + 4 effectTime.
    /// </para>
    /// </summary>
    public static byte[] PlayWorldCompositeEffect(
        ulong guid, uint effectId, float x, float y, float z)
    {
        var w = new PacketWriter(40);

        w.WriteUInt8(CharacterBase);
        w.WriteUInt8(PlayWorldCompositeEffectSub);  // u8 sub — no trailing 0x00

        w.WriteUInt64(guid);          // characterId — the ITEM entity, not the player
        w.WriteUInt32(effectId);      // effectId
        w.WriteVector4(x, y, z, 1f);  // position — a vec4 here, unlike the lightweight packet's
                                      // vec3 position; four floats is what this schema wants
        w.WriteSingle(0f);            // effectTime — 0 = the effect's own default duration

        byte[] packet = w.ToArray();

        if (packet.Length != PlayWorldCompositeEffectBytes)
        {
            Console.WriteLine(
                $"[LOOT] ⚠️ PlayWorldCompositeEffect is {packet.Length} bytes, expected "
                    + $"{PlayWorldCompositeEffectBytes} — a wrong length here is silent, and the "
                    + "only symptom is that pickups stay quiet");
        }

        return packet;
    }

    private const byte PlayWorldCompositeEffectSub = 0x43;

    /// <summary>2 header + 8 characterId + 4 effectId + 16 position + 4 effectTime.</summary>
    private const int PlayWorldCompositeEffectBytes = 34;

    /// <summary>
    /// <c>Effects.SFX_Item_PickUp_Generic</c> (enums.ts:2001) — the fallback the reference uses
    /// when an item definition has no <c>PICKUP_EFFECT</c> of its own.
    /// </summary>
    public const uint GenericPickupEffectId = 5151;

    // ---- Command.PlayerSelect (0x09 / 0x0015) — THE PROXIMITY-PANEL PICKUP -------------------

    /// <summary>
    /// <c>Command.PlayerSelect</c>, base <c>0x09</c> sub <c>0x0015</c>. <b>Nineteen bytes: three
    /// of header, then the SELECTING player's characterId and the SELECTED entity's guid.</b>
    ///
    /// <para>
    /// <b>This is the packet a click on a PROXIMITY tile sends</b>, and this server has been
    /// dropping it in silence. The round-22 click-log census caught exactly one, at server.log
    /// L9141, two lines before the only successful pickup of the whole session:
    /// </para>
    /// <code>
    ///   09 15 00 | 01 00 00 00 00 00 00 71 | 08 00 00 00 00 00 00 a0
    ///     sub 0x0015  characterId 0x7100000000000001   guid 0xa000000000000008
    /// </code>
    /// <para>
    /// <b>Three independent sources name it and agree on the layout.</b>
    /// </para>
    /// <list type="number">
    /// <item><b>The client's own registration table</b>, <c>out/registrations.json</c>:
    /// <c>baseOpcode 9, subOpcode 0x15, cCommandPacketPlayerSelect</c> — sitting between
    /// <c>0x14 SetChatBubbleColor</c> and <c>0x16 FreeInteractionNpc</c>, both of which the same
    /// session also sent.</item>
    /// <item><b>TS-1087 <c>command.ts</c></b>: <c>"Command.PlayerSelect", 0x091500,
    /// { characterId: uint64string, guid: uint64string }</c>. Two u64s after the opcode is
    /// 3 + 8 + 8 = <b>19</b>, the captured length to the byte.</item>
    /// <item><b>The reference's handlers.</b> <c>ZoneServer2015</c>'s <c>commandPlayerSelect</c>
    /// resolves <c>packet.data.guid</c> against <c>_objects / _vehicles / _doors / _props</c>;
    /// the modern server routes the same intent through <c>entity.OnPlayerSelect</c>, and for an
    /// <c>ItemObject</c> that method is exactly <c>server.pickupItem(client, characterId)</c>
    /// (<c>itemobject.ts:180-189</c>) — the same call the world-space F key makes.</item>
    /// </list>
    /// <para>
    /// So: <b>a panel click and an F press are the same action arriving on two different
    /// opcodes</b>, and only one of them was answered. That is the whole of symptom 12 ("proximity
    /// shows loot but I cannot interact", zero <c>0xad2b</c> all session) and the second half of
    /// symptom 10 (the AK-47 tile flashing red — an optimistic client transfer with no server
    /// answer). Both are served here through <see cref="ZoneLoot.Pickup"/>, the same method the
    /// F key uses, so the two paths cannot drift apart.
    /// </para>
    /// <para>
    /// <b>The characterId field is checked, not ignored.</b> A PlayerSelect naming somebody else
    /// is refused and logged; on this server it can only ever be spoofing or a bug.
    /// </para>
    /// </summary>
    public static List<byte[]> PlayerSelect(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        if (!Enabled)
        {
            Console.WriteLine(
                $"[LOOT] {session.Remote}    PlayerSelect ignored — ZoneInteraction.Enabled=false");
            return [];
        }

        if (inner.Length < PlayerSelectBytes)
        {
            Console.WriteLine(
                $"[LOOT] {session.Remote}    ⚠️ PlayerSelect is {inner.Length} bytes, expected "
                    + $"{PlayerSelectBytes} (09 15 00 + u64 characterId + u64 guid) — dropped");
            return [];
        }

        ulong characterId = BitConverter.ToUInt64(inner[3..11]);
        ulong guid = BitConverter.ToUInt64(inner[11..19]);

        if (characterId != session.Character.CharacterId)
        {
            Console.WriteLine(
                $"[LOOT] {session.Remote}    PlayerSelect names character 0x{characterId:x16} but "
                    + $"this session is 0x{session.Character.CharacterId:x16} — refused");
            return [];
        }

        // ROUND 24 — ONE-LINE HOOK (vehicle-entry). A vehicle named here is the SAME key press
        // that arrives again as InteractRequest a few packets later (18:05 log: 0915000…642d… then
        // 090700642d…, one guid, one press); ZoneMount dedupes the pair and decides mount or
        // dismount. It runs BEFORE the world-entity lookup because the two hardcoded cars and
        // every runtime vehicle live outside ZoneWorldObjects entirely.
        if (ZoneMount.TryVehicleSelect(session, guid, "PlayerSelect", out List<byte[]> vehicle))
        {
            return vehicle;
        }

        if (!ZoneWorldObjects.TryGet(guid, out WorldEntity target))
        {
            Console.WriteLine(
                $"[LOOT] {session.Remote}    PlayerSelect on 0x{guid:x16} — no such world entity "
                    + "(a stale panel row, or an entity this client was never sent); nothing to do");
            return [];
        }

        // ⚠️ ROUND 25 — THE DOOR BUG, AND IT WAS HERE.
        //
        // This branch toggled the door. The client sends PlayerSelect AND InteractRequest for ONE
        // key press — 72 of each, perfectly paired, in the 19:36 reference session — so every
        // press toggled the door TWICE and it slammed shut in the same frame it opened. Our own
        // 19:24 log says it outright, four lines apart, on every single door press:
        //
        //   tunnelled ch=0 opcode=0x09 19 bytes  0915000100000000000071 18000000000000b0
        //   [DOOR] DoorState guid=0xb000000000000018 ... open=True
        //   tunnelled ch=0 opcode=0x09 28 bytes  09070018000000000000b0 ...
        //   [DOOR] DoorState guid=0xb000000000000018 ... open=False
        //
        // Fourteen door presses in that session, twenty-eight DoorStates, and not one door that
        // stayed open. That is "interaction feel is off".
        //
        // The reference settles what PlayerSelect MEANS: its handler
        // (zonepackethandlers.ts:2501-2507) is `debug("Command.PlayerSelect")` and NOTHING ELSE.
        // Every interaction is driven by InteractRequest, which calls entity.OnPlayerSelect. The
        // packet is a "the player highlighted this" notification, not a command.
        if (target.Kind == WorldEntityKind.Door)
        {
            if (!DoorsRespondToPlayerSelect)
            {
                Console.WriteLine(
                    $"[DOOR] {session.Remote}    PlayerSelect on door 0x{guid:x16} — NOTED, not "
                        + "acted on. The InteractRequest for the same key press does the toggle "
                        + "(reference: CommandPlayerSelect is a debug no-op)");

                return [];
            }

            Console.WriteLine(
                $"[LOOT] {session.Remote}    PlayerSelect on door 0x{guid:x16} — toggling "
                    + "(DoorsRespondToPlayerSelect=true — this double-toggles every press)");

            // ROUND 34: null = the swing guard swallowed it (ZoneDoors.ReferenceDoorToggle).
            byte[]? selectState = ZoneDoors.Toggle(target);

            return selectState is null ? [] : [selectState];
        }

        if (target.Kind != WorldEntityKind.Loot)
        {
            Console.WriteLine(
                $"[LOOT] {session.Remote}    PlayerSelect on 0x{guid:x16} kind={target.Kind} "
                    + "— only loot and doors are served from the panel; ignored");
            return [];
        }

        Console.WriteLine(
            $"[LOOT] {session.Remote}    PlayerSelect (0x09/0x0015, {inner.Length} B) on loot "
                + $"0x{guid:x16} item {target.ItemDefinitionId} x{target.StackCount} — the "
                + "PROXIMITY-panel pickup; routing to the same Pickup the F key uses");

        return ZoneLoot.Pickup(session, target, "panel");
    }

    /// <summary>3 header + 8 characterId + 8 guid.</summary>
    public const int PlayerSelectBytes = 19;

    /// <summary><c>0x09</c> sub <c>0x0015</c>, u16 LE like every other Command sub.</summary>
    public const ushort PlayerSelectSub = 0x0015;

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 23.</b> True (default): <c>Command.PlayerSelect</c> is answered.
    /// False: it is logged with its hex and dropped, which is round 22's behaviour exactly.
    /// </summary>
    internal static readonly bool Enabled = true;

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 25, the door double-toggle.</b> False (default, and the reference's
    /// behaviour): a <c>Command.PlayerSelect</c> naming a door is logged and nothing else happens
    /// — the <c>Command.InteractRequest</c> that arrives 1 ms later for the same key press does
    /// the toggle. True restores round 24 exactly, where one press produced two DoorStates and the
    /// door opened and shut in the same frame.
    /// </summary>
    internal static readonly bool DoorsRespondToPlayerSelect = false;

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 25.</b> True (default): log every <c>Command.InteractionString</c>
    /// the client asks and every answer, once per (entity, string) pair per session. False: silent,
    /// which is round 24 for everything except vehicles.
    ///
    /// <para>
    /// This exists because "the client never asked" and "we never answered" produce the same
    /// screen — no prompt — and the 19:24 log could not tell them apart for doors. It can now.
    /// </para>
    /// </summary>
    internal static readonly bool LogInteractionStrings = true;

    /// <summary>
    /// <c>Command.InteractionString</c> (<c>0x09 0x002d</c>) <b>inbound</b> — the client asking
    /// "what does interacting with this entity say?".
    ///
    /// <para>
    /// <b>ROUND 25, from the oracle.</b> The reference's handler
    /// (<c>zonepackethandlers.ts:2638-2670</c>) resolves the guid, refuses silently if the entity
    /// is unknown or out of <c>interactionDistance</c>, remembers it as the client's current
    /// interaction, and calls <c>entity.OnInteractionString</c> — which for a door is exactly
    /// <c>sendData("Command.InteractionString", { guid, stringId: StringIds.USE_DOOR })</c>
    /// (<c>doorentity.ts:344-349</c>). Confirmed on the wire: 31 asked, 29 answered, stringId
    /// <b>78</b> (USE_DOOR) for door guids and <b>29</b> (TAKE_ITEM) for ground items, the two
    /// unanswered being entities that had gone.
    /// </para>
    /// <para>
    /// Moved here out of <see cref="ZonePacketHandler"/> so that the whole of the prompt lives in
    /// one file with the writer it uses. The behaviour is unchanged apart from the logging.
    /// </para>
    /// </summary>
    public static List<byte[]> OnInteractionString(ZoneSession session, ulong guid, bool inRange)
    {
        // ROUND 24 hook (vehicle-entry): says in the log whether a VEHICLE prompt was answered or
        // refused. Kept exactly as it was.
        ZoneVehicleProbe.NoteInteractionString(session, guid, inRange);

        if (!inRange)
        {
            Note(session, guid, "out of range", stringId: null);
            return [];
        }

        if (ZoneVehicles.IsVehicle(guid) || ZoneVehicleRegistry.TryGet(guid, out _))
        {
            return Answer(session, guid, VehicleStringId, "vehicle");
        }

        if (ZoneNpcs.IsNpc(guid))
        {
            return Answer(session, guid, ObjectStringId, "hardcoded npc");
        }

        // Streamed world entities. Same reference string ids the entity classes use:
        // ENTER_VEHICLE 15 (vehicle.ts:1239), TAKE_ITEM 29 (itemobject.ts:381),
        // USE_DOOR 78 (doorentity.ts:345).
        if (ZoneWorldObjects.TryGet(guid, out WorldEntity world))
        {
            (uint stringId, string what) = world.Kind switch
            {
                WorldEntityKind.Vehicle => (VehicleStringId, "world vehicle"),
                WorldEntityKind.Door => (ZoneDoors.UseDoorStringId, "door"),
                _ => (ObjectStringId, "ground item"),
            };

            return Answer(session, guid, stringId, what);
        }

        Note(session, guid, "no such entity", stringId: null);
        return [];
    }

    // ---- ROUND 27: the prompt arrives BEFORE the first press --------------------------------

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 27, and a DELIBERATE, NAMED DIVERGENCE from the reference.</b>
    /// True (default): when an interactable comes inside <see cref="PromptRadius"/> the server
    /// PUSHES its <c>Command.InteractionString</c> without being asked, so the caption is bound
    /// before the player's first key press. False: strictly reference behaviour — the string is
    /// only ever a reply, exactly as round 25 shipped it.
    ///
    /// <para>
    /// <b>The reference does NOT do this, and the measurement that says so is the reason this
    /// exists.</b> Every one of the 23 answers in the 19:36 reference session is a reply at the
    /// SAME millisecond as a client ask (measured latency: min -0.001 s, max 0.000 s, mean
    /// 0.000 s) — there is not one unsolicited s2c in 527 seconds. But the same measurement shows
    /// <b>the client asks LATE</b>: for 16 of the 19 doors the reference opened, the ask arrives
    /// 0.047-0.904 s AFTER the first <c>InteractRequest</c>, i.e. after the player had already
    /// pressed F once. Our 21:21 session is the same shape, worse: door <c>…1765</c> was pressed
    /// three times before the client asked at all, and we answered that ask in ONE log line.
    /// </para>
    /// <para>
    /// <b>So "answer faster" was never available — we already answer in 0 ms, same as the
    /// reference.</b> The only lever that moves the caption earlier is to stop waiting to be
    /// asked. It is safe to do: the packet is the identical 19 bytes the client already accepts
    /// as a reply, and three reference doors (<c>b8944a8e…</c>, <c>3fca85da…</c>,
    /// <c>ca9777f0…</c>) were opened and closed with NO string ever exchanged — which proves the
    /// F KEY BINDING is client-side (it comes from the <c>ClientInteractComponent</c> we started
    /// sending in round 25) and the string is only the caption. Pushing a caption early can
    /// therefore not break a binding that does not depend on it.
    /// </para>
    /// </summary>
    internal static readonly bool ProactivePrompts = true;

    /// <summary>
    /// How near an entity must be before its caption is pushed. <b>4.5</b>: the client's own
    /// interact radius is 3.0 (the float in every <c>ClientInteractComponent</c>,
    /// <see cref="ZoneReplication.InteractionDistance"/>) and this server's answer gate is 4.0
    /// (<see cref="ZoneProximity.InteractReach"/>). Pushing at 4.5 means the caption is already
    /// in the client when the player crosses into the radius where it can be shown — half a metre
    /// of walking, not a round trip. Any wider and a corridor of doors costs packets for prompts
    /// nobody will see.
    /// </summary>
    internal static readonly float PromptRadius = 4.5f;

    /// <summary>
    /// Vertical tolerance for the push, in world units. 2.5 — half a storey. Wider than the
    /// proximity panel's 1.0 because a door is a tall object whose recorded position is its floor
    /// pivot, and the player standing on a threshold reads as slightly above or below it.
    /// </summary>
    private const float PromptYDistance = 2.5f;

    /// <summary>
    /// Most captions pushed in one sweep. A doorway with a stack of doors and a floor of loot
    /// must not turn one position update into forty 19-byte packets; the rest arrive on the next
    /// sweep, ~100 ms later, which is still long before a human presses anything.
    /// </summary>
    private const int MaxPromptsPerSweep = 8;

    /// <summary>
    /// Pushes the caption for everything that has just come within reach, and forgets anything
    /// that has left it so that walking away and back re-arms the push.
    ///
    /// <para>
    /// Called from <see cref="ZoneProximity.OnPositionUpdate"/> — the position update is this
    /// server's only clock, and the proximity sweep already runs there with the player's position
    /// resolved. It runs BEFORE that method's "the panel is unchanged, stay quiet" gate, because
    /// the prompt set and the panel set are different sets with different radii.
    /// </para>
    /// </summary>
    public static List<byte[]> PromptSweep(ZoneSession session)
    {
        if (!ProactivePrompts || !Enabled || !session.WorldReleased
            || !session.HasPlayerPosition || !ZoneWorldObjects.Populated)
        {
            return [];
        }

        var packets = new List<byte[]>();
        var stillNear = new HashSet<ulong>();

        foreach (WorldEntity entity in ZoneWorldObjects.NearWithY(
            session.PlayerX, session.PlayerY, session.PlayerZ, PromptRadius, PromptYDistance))
        {
            // Only what this client has actually been sent. A caption for an entity the client
            // has never built is a lookup failure on its side and a wasted packet on ours.
            if (!session.SpawnedEntities.Contains(entity.CharacterId))
            {
                continue;
            }

            if (entity.Kind == WorldEntityKind.Loot && entity.Claimed)
            {
                continue;
            }

            stillNear.Add(entity.CharacterId);

            if (!session.PromptedEntities.Add(entity.CharacterId)
                || packets.Count >= MaxPromptsPerSweep)
            {
                continue;
            }

            (uint stringId, string what) = entity.Kind switch
            {
                WorldEntityKind.Vehicle => (VehicleStringId, "world vehicle"),
                WorldEntityKind.Door => (ZoneDoors.UseDoorStringId, "door"),
                _ => (ObjectStringId, "ground item"),
            };

            packets.Add(InteractionString(entity.CharacterId, stringId));

            if (LogInteractionStrings)
            {
                Console.WriteLine(
                    $"[INTERACT] {session.Remote}    PUSHED the {what} caption for "
                        + $"0x{entity.CharacterId:x16} (stringId {stringId}) at "
                        + $"{PromptRadius:0.0} m — before the first press, not after it");
            }
        }

        // Re-arm anything that has walked out of reach. Without this, a player who approaches a
        // door, backs off and comes back gets no caption the second time — and the second time is
        // exactly when it matters, because he came back to use it.
        if (session.PromptedEntities.Count > stillNear.Count)
        {
            session.PromptedEntities.IntersectWith(stillNear);
        }

        return packets;
    }

    private static List<byte[]> Answer(
        ZoneSession session, ulong guid, uint stringId, string what)
    {
        Note(session, guid, what, stringId);
        return [InteractionString(guid, stringId)];
    }

    /// <summary>One line per (entity, outcome) per session — the client polls this constantly and
    /// a line per packet would bury the log.</summary>
    private static void Note(ZoneSession session, ulong guid, string what, uint? stringId)
    {
        if (!LogInteractionStrings || !session.InteractionStringsSeen.Add((guid, stringId ?? 0)))
        {
            return;
        }

        Console.WriteLine(
            stringId is null
                ? $"[INTERACT] {session.Remote}    InteractionString on 0x{guid:x16} — REFUSED "
                    + $"({what}); the client will draw no [F] prompt for it"
                : $"[INTERACT] {session.Remote}    InteractionString on 0x{guid:x16} ({what}) — "
                    + $"answering stringId {stringId}; the [F] prompt is now bound");
    }

    /// <summary>
    /// Boot check: the round-22 capture's own 19 bytes, parsed back into the two guids the
    /// click-log report identified. A reader that drifts by one byte here silently turns every
    /// panel click into "no such entity".
    /// </summary>
    public static void SelfCheck()
    {
        byte[] captured = Convert.FromHexString("091500010000000000007108000000000000a0");

        ulong character = BitConverter.ToUInt64(captured.AsSpan(3, 8));
        ulong guid = BitConverter.ToUInt64(captured.AsSpan(11, 8));

        bool ok = captured.Length == PlayerSelectBytes
            && captured[0] == CommandBase
            && BitConverter.ToUInt16(captured.AsSpan(1, 2)) == PlayerSelectSub
            && character == 0x7100000000000001UL
            && guid == 0xa000000000000008UL;

        Console.WriteLine(
            $"[LOOT] PlayerSelect self-check {(ok ? "OK" : "⚠️ MISMATCH")} — the click-test's "
                + $"own 0x09/0x0015 ({captured.Length} B) parses to character 0x{character:x16} + "
                + $"loot guid 0x{guid:x16} (server.log L9141, granted at L9146), "
                + $"Enabled={Enabled}, ONE reach for all three pickup paths: "
                + $"{(ZoneLoot.UnifiedPickupReach ? ZoneProximity.InteractReach : ZoneProximity.PickupReach):0.0} m "
                + $"(UnifiedPickupReach={ZoneLoot.UnifiedPickupReach}, "
                + $"IdempotentPickup={ZoneLoot.IdempotentPickup} — the picker's own second "
                + "request for one item is a no-op, not \"claimed by another player\")");
    }

    public static byte[] InteractionString(ulong guid, uint stringId)
    {
        var w = new PacketWriter(32);

        w.WriteUInt8(CommandBase);
        w.WriteUInt8((byte)(InteractionStringSub & 0xff));
        w.WriteUInt8((byte)(InteractionStringSub >> 8));

        w.WriteUInt64(guid);        // guid — echoed back so the client knows which entity
        w.WriteUInt32(stringId);    // stringId
        w.WriteUInt32(0);           // unknown4

        return w.ToArray();
    }
}
