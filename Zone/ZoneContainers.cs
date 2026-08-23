using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// The INBOUND half of the <c>0xc9</c> Container family — <c>Container.MoveItem</c>, which is what
/// a drag inside the inventory window produces.
///
/// <para>
/// <b>This is the packet the self-access law exists for.</b> The client only emits it once the
/// self-access bool at <c>accessMgr(pcData+0x102f0)+0x10</c> is set, and that bool is written
/// ONLY by an inbound <c>AccessedCharacter.BeginCharacterAccess</c> whose
/// <c>objectCharacterId</c> is the player's own character. Without the grant the context menu
/// suppresses Equip and drags emit nothing at all — the round-9 root cause. That grant is sent at
/// world release and re-sent whenever the inventory window opens
/// (<see cref="ZoneInventory.BeginCharacterAccess"/>); this file is what happens next.
/// </para>
///
/// <para><b>The wire</b> — <c>c9 01 00</c>, 43 bytes, verified against the reference packer
/// (<c>tools/tsoracle/inventory/pack.js</c>, <c>Container.MoveItem</c>):</para>
/// <code>
///   c9 01 00
///   u64  containerGuid       0xffffffffffffffff means "the destination is a LOADOUT slot"
///   u64  characterId         the dragging player
///   u64  itemGuid            what is being dragged
///   u64  targetCharacterId   whose inventory it is going into
///   u32  count
///   i32  newSlotId           the destination slot
/// </code>
///
/// <para>
/// ✅ <b>THE THREE-BYTE HEADER IS SETTLED — the sub is u16 LITTLE-ENDIAN, from the client's own
/// dispatcher.</b> Round 21 decompiled it. The master dispatcher's <c>case 0xc9</c> calls
/// <c>FUN_1405ff660(containerMgr, data, len)</c> (packet_dispatcher.c:1935), and that function
/// reads the sub as a <b>SHORT AT BYTE OFFSET 1</b> and starts the body at <b>byte 3</b>:
/// </para>
/// <code>
///   psVar1 = (short *)(data + 1);          // the sub-opcode pointer: offset 1, 2 bytes wide
///   sVar5  = *psVar6;                      // sub = *(i16 *)(data + 1)
///   psVar2 = psVar6 + 1;                   // body starts at data + 3
///   if (psVar4 + 4 &lt;= end &amp;&amp; ...)          // and at least 8 more bytes must exist
///     if (sVar5 == 2) ... 3 ... 5 ... 6    // the four subs the CLIENT receives
/// </code>
/// <para>
/// Sub 1 (MoveItem) is absent from that switch precisely because it is client-to-SERVER, which is
/// the corroboration: the four the client handles are the four the server sends. The width is a
/// property of the FAMILY, not of a direction, so <c>c9 01 00</c> at 43 bytes is the only legal
/// MoveItem. The 42-byte u8 form is no longer accepted — it is logged loudly and refused, because
/// silently accepting it would mean reading a container guid one byte out of phase.
/// </para>
/// </summary>
internal static class ZoneContainers
{
    /// <summary>
    /// <b>OFF-SWITCH.</b> True (default): drags are served. False: they are logged with their hex
    /// and ignored, which is what this server did before round 21 (0xc9 had no inbound case at all
    /// and fell through to <c>default: return []</c>).
    /// </summary>
    internal static readonly bool Enabled = true;

    // ---- ROUND 25 — THE VEHICLE ACCESS BURST ---------------------------------------------------

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 25.</b> True (default): mounting as the driver sends the reference's
    /// vehicle container burst. False: nothing, which is round 24 — and the 19:24 session's
    /// "no hotbar, no HUD for the 7.8 s in the car".
    /// </summary>
    internal static readonly bool VehicleAccessBurst = true;

    /// <summary>
    /// <b>The reference's vehicle loadout id.</b> refsessions/20260821-193623 @ 19:39:16.442:
    /// <c>Loadout.SetLoadoutSlots</c> for the VEHICLE's characterId with <c>loadoutId 4</c>,
    /// nine slots (17, 18, 19, 32, 33, 34, 36, 42, 44) and <c>currentSlotId 0</c>.
    /// </summary>
    internal const uint VehicleLoadoutId = 4;

    /// <summary>The nine slots of vehicle loadout 4, in the reference's own order.</summary>
    private static readonly uint[] VehicleLoadoutSlots = [17, 18, 19, 32, 33, 34, 36, 42, 44];

    /// <summary>
    /// The loadout slot the vehicle's storage container hangs in, and its container definition —
    /// ref 19:39:16.441: <c>{loadoutSlotId 32, definitionId 62, slots 40, maxBulk 0,
    /// unknownDword1 28, showBulk true, hasBulkLimit FALSE}</c>. Note <c>hasBulkLimit = false</c>:
    /// a vehicle's boot is counted in SLOTS, not bulk, and copying the character container's
    /// <c>true</c> here would make the client compute a full bag out of a zero limit.
    /// </summary>
    private const uint VehicleContainerLoadoutSlot = 32;

    private const uint VehicleContainerDefinitionId = 62;

    private const uint VehicleContainerSlots = 40;

    /// <summary>
    /// <b>What the reference sends the driver the instant he sits down</b>, and what this server
    /// sent none of — handed over by vehicle-oracle as the likely cause of "hotbar gone while
    /// seated" (the 19:24 visual pass: no hotbar and no HUD for the 7.8 s in the car).
    ///
    /// <para>
    /// refsessions/20260821-193623 @ <b>19:39:16.441-442</b>, decoded with the reference's own
    /// <c>ClientProtocol_1087</c> schema. Between <c>Vehicle.Owner</c> and
    /// <c>Mount.MountResponse</c>:
    /// </para>
    /// <code>
    ///   f1 01   32 B  BeginCharacterAccess  object = THE VEHICLE, mutator = THE PLAYER,
    ///                                       dontOpenInventory = true, items = []
    ///   c9 02   69 B  InitEquippedContainers for the VEHICLE — ONE container, empty
    ///   11 02   78 B  ItemAdd  x8            the vehicle's PARTS, one per loadout slot,
    ///                                        containerGuid ff..ff, containerDefinitionId 101
    ///   87 04  283 B  SetLoadoutSlots        for the VEHICLE: loadoutId 4, 9 slots, current 0
    /// </code>
    /// <para>
    /// <b>Two stated deviations, both "we have no content", not "we disagree".</b>
    /// (a) The eight <c>ItemAdd</c>s are Just Survive vehicle PARTS — battery, sparkplugs, hood,
    /// four wheels. KOTK cars have no part system in this server, so no items are invented; the
    /// nine slots go out EMPTY, which is a shape the reference itself produces for slot 42.
    /// (b) The container's guid is derived from the vehicle's characterId rather than being a
    /// stored instance, because this server has no vehicle-storage model to hang one on. It is
    /// declared empty, exactly as the reference's is.
    /// </para>
    /// <para>
    /// The point of the burst is not the parts. It is that the client, on taking possession of a
    /// vehicle, switches its loadout datasources to the VEHICLE's character — and a datasource
    /// switched to a character the server has never described draws nothing at all.
    /// </para>
    /// </summary>
    public static List<byte[]> VehicleAccess(
        ulong vehicleCharacterId,
        ulong riderCharacterId,
        uint vehicleId = ZoneVehicleRegistry.VehicleIdOffroader)
    {
        if (!VehicleAccessBurst)
        {
            return [];
        }

        // ROUND 34 (r34-parachute) — a PARACHUTE is not an accessed character. The three packets
        // below are what the drop's HUD rebuild reads when it decides to open the inventory over
        // the canopy; see ZoneChute for the click evidence and the elimination.
        if (ZoneChute.SuppressAccessBurst(vehicleCharacterId))
        {
            ZoneChute.NoteAccessSuppressed(vehicleCharacterId);
            return [];
        }

        // One container guid per vehicle, stable across mounts of the same car: the client keys
        // its container store by guid and a guid that changed per mount would leave orphans.
        ulong containerGuid = (vehicleCharacterId & 0x00ffffffffffffffUL) | 0x3000000000000000UL;

        return
        [
            VehicleBeginCharacterAccess(vehicleCharacterId, riderCharacterId),
            VehicleInitEquippedContainers(vehicleCharacterId, containerGuid),
            VehicleSetLoadoutSlots(vehicleCharacterId, vehicleId),
        ];
    }

    /// <summary>
    /// <c>f1 01 00</c>, 32 B. ⚠️ <b>object is the VEHICLE and mutator is the PLAYER</b> — this is
    /// the EXTERNAL-guid path of <c>FUN_140602960</c>, not the self path, and swapping them writes
    /// the self bool for a character that is not the player.
    /// </summary>
    private static byte[] VehicleBeginCharacterAccess(ulong vehicleCharacterId, ulong riderCharacterId)
    {
        var w = new PacketWriter(40);

        w.WriteUInt8(0xf1);
        w.WriteUInt8(0x01);
        w.WriteUInt8(0x00);

        w.WriteUInt64(vehicleCharacterId);   // objectCharacterId  — the CAR
        w.WriteUInt64(riderCharacterId);     // mutatorCharacterId — the DRIVER

        // dontOpenInventory = true. The reference sets it here too: sitting in a car must not
        // throw the boot open in the driver's face.
        w.WriteUInt8(1);

        w.WriteUInt32(8);                    // itemsData byte length
        w.WriteUInt32(0);                    // itemsData.items — none
        w.WriteUInt32(0);                    // itemsData.unknownDword1

        return Sized(w.ToArray(), 32, "vehicle BeginCharacterAccess");
    }

    /// <summary><c>c9 02 00</c>, 69 B — one empty container on the vehicle.</summary>
    private static byte[] VehicleInitEquippedContainers(ulong vehicleCharacterId, ulong containerGuid)
    {
        var w = new PacketWriter(80);

        w.WriteUInt8(0xc9);
        w.WriteUInt8(0x02);
        w.WriteUInt8(0x00);

        w.WriteUInt64(vehicleCharacterId);              // ignore
        w.WriteUInt64(vehicleCharacterId);              // characterId
        w.WriteUInt32(1);                               // containers: one

        w.WriteUInt32(VehicleContainerLoadoutSlot);     // loadoutSlotId
        w.WriteUInt64(containerGuid);                   // guid
        w.WriteUInt32(VehicleContainerDefinitionId);    // definitionId
        w.WriteUInt64(vehicleCharacterId);              // associatedCharacterId
        w.WriteUInt32(VehicleContainerSlots);           // slots — 40, not the character's 9999
        w.WriteUInt32(0);                               // items: none
        w.WriteUInt8(1);                                // showBulk
        w.WriteUInt32(0);                               // maxBulk — 0, the reference's own value
        w.WriteUInt32(28);                              // unknownDword1
        w.WriteUInt32(0);                               // bulkUsed
        w.WriteUInt8(0);                                // hasBulkLimit — FALSE for a vehicle

        return Sized(w.ToArray(), 69, "vehicle InitEquippedContainers");
    }

    // ---- ROUND 33 (r33-vehicles) — THE VEHICLE'S SIX PARTS -----------------------------------

    /// <summary>
    /// <b>OFF-SWITCH (round 33), DEFAULT TRUE — a vehicle streamed to ANY viewer carries its
    /// six engine parts.</b> False restores round 32 exactly: nine empty loadout slots, no
    /// <c>1102 ItemAdd</c>, and the "KOTK cars have no part system in this server" deviation this
    /// file used to declare.
    ///
    /// <para>
    /// <b>The declared deviation was wrong, and the admin capture is unambiguous about it.</b> The
    /// captured reference server answers a client's <c>0f45 FullCharacterDataRequest</c> for a car with six
    /// <c>1102 ItemAdd</c> packets addressed to the CAR's characterId, and then a
    /// <c>8704 SetLoadoutSlots</c> for the car whose nine slots name those six items. It does it
    /// for an OBSERVER — a player who is not in the car and never will be — so this is not
    /// possession state, it is what a car IS:
    /// </para>
    /// <code>
    ///   BR Offroader   packets_1119_53544.log:2834-2841   (observer, remote driver aboard)
    ///   lobby car      packets_1118_62892.log:1729-1734   (nobody aboard, engine off)
    ///
    ///   guid order      slot  def   name                        durability base/cur/max
    ///     ..0/1 + 0     19    1344  VEHICLE_MOTOR_OFFROADER          0 /    0 / 0
    ///     ..0/1 + 1     17      90  TURBO_OFFROADER               2000 / 5400 / 2000
    ///     ..0/1 + 2     32    3162  (ClientItemDefinitions nameId 13564 — the storage
    ///                                container item; slot 32 is where the reference's c9 02 hangs)
    ///     ..0/1 + 3     44    3458  VEHICLE_HOTWIRE               2000 / 5400 / 2000
    ///     ..0/1 + 4     33    1885  battery                       2000 / 5400 / 2000
    ///     ..0/1 + 5     34    1701  SPARKPLUGS                    2000 / 5400 / 2000
    /// </code>
    /// <para>
    /// Both sessions carry the SAME six definitions, the same six slots and the same durability
    /// numbers, and both allocate the guids in the order above (the reference's 0x30000000000003 8f..94 in
    /// the BR session, 0x3000000000000660..0665 in the lobby), which is why that is the order
    /// this server writes them in. The element is the reference's 78-byte
    /// <c>ClientUpdate.ItemAdd</c>: container guid <c>ffffffffffffffff</c>, container definition
    /// 101 (the loadout pseudo-container), <c>containerSlotId</c> = the LOADOUT slot,
    /// <c>ownerCharacterId</c> = the vehicle, one zero <c>weaponData</c> byte.
    /// </para>
    /// <para>
    /// <b>Why it matters beyond parity.</b> The client's own "this vehicle is missing one of its
    /// parts" state has to be read from something, and the only vehicle facts a server hands it
    /// are these six items, the loadout that places them, and the FUEL/CONDITION resources
    /// (<see cref="ZoneVehicles.FullVehicleResources"/>). We sent none of the three.
    /// </para>
    /// </summary>
    internal static readonly bool VehicleStreamInParts = true;

    /// <summary>
    /// The six parts in the reference implementation's guid-allocation order. <c>Durability</c> is
    /// (base, current, max) exactly as the reference's 78-byte elements carry it — note the motor's
    /// 0/0/0 and the other five's 2000/<b>5400</b>/2000, where current is ABOVE base. That is the reference's
    /// wire, not a typo here; the reference's <c>getItemBaseDurability</c> has no vehicle case and
    /// cannot explain either number, so both are copied and flagged UNPROVEN.
    /// </summary>
    private static readonly (uint Slot, uint DefinitionId, uint Base, uint Current, uint Max)[]
        VehicleParts =
        [
            (19, 1344, 0, 0, 0),             // VEHICLE_MOTOR_OFFROADER
            (17, 90, 2_000, 5_400, 2_000),   // TURBO_OFFROADER
            (32, 3162, 2_000, 5_400, 2_000), // the storage-container item (slot 32 = the boot)
            (44, 3458, 2_000, 5_400, 2_000), // VEHICLE_HOTWIRE
            (33, 1885, 2_000, 5_400, 2_000), // battery
            (34, 1701, 2_000, 5_400, 2_000), // SPARKPLUGS
        ];

    /// <summary>The six part definition ids round 33 puts in a vehicle's loadout — read by
    /// <see cref="ZoneChute"/>'s self-test to prove a chute's <c>87 04</c> names none of them and
    /// a car's still names all of them.</summary>
    internal static IEnumerable<uint> PartDefinitionIds
    {
        get
        {
            foreach ((uint _, uint definitionId, uint _, uint _, uint _) in VehicleParts)
            {
                yield return definitionId;
            }
        }
    }

    /// <summary>
    /// The loadout pseudo-container every equipped item names: guid <c>0xffffffffffffffff</c>,
    /// definition 101. Identical to what <see cref="ZoneInventory"/> uses for a player's equipped
    /// items, and to what all twelve captured vehicle <c>1102</c>s carry.
    /// </summary>
    private const ulong LoadoutContainerGuid = 0xffff_ffff_ffff_ffffUL;

    private const uint LoadoutContainerDefinition = 101;

    /// <summary>
    /// A stable, collision-free guid for part <paramref name="index"/> of one vehicle.
    ///
    /// <para>
    /// the reference's guids are a flat allocator (<c>0x30000000000003 8f</c>, <c>..90</c>, ...) which this
    /// server has no equivalent of, so the number is DERIVED instead: tag <c>0x31</c> in the top
    /// byte — deliberately not the <c>0x30</c> the container guid in
    /// <see cref="VehicleAccess"/> uses, so a part can never collide with a boot — then 40
    /// bits of the vehicle's characterId shifted up four, then the part index in the low nibble.
    /// Stable across mounts and across viewers, which is what the client's item store needs; the
    /// VALUE is ours, and nothing on the wire compares it to anything but our own
    /// <c>8704</c>.
    /// </para>
    /// </summary>
    internal static ulong VehiclePartGuid(ulong vehicleCharacterId, int index) =>
        0x3100_0000_0000_0000UL
            | ((vehicleCharacterId & 0x0000_00ff_ffff_ffffUL) << 4)
            | (uint)(index & 0xf);

    /// <summary>
    /// The six <c>1102 ClientUpdate.ItemAdd</c> packets that put a vehicle's parts in the client's
    /// item store, 78 bytes each. Sent BEFORE the <c>8704</c> that references them, which is the
    /// order both captured sessions use.
    ///
    /// <para>
    /// Written here rather than through <see cref="ZoneInventory.ItemAdd"/> because that overload
    /// addresses the packet to a SESSION's character and records the guid against that session's
    /// declared-items set. These items belong to a car, there is no session to record them
    /// against, and the 62-byte element is the same one
    /// <see cref="ZoneInventory.WriteWorldItemElement"/> and its siblings write — the fields
    /// that differ are exactly the three that say "this is equipped on that vehicle".
    /// </para>
    /// </summary>
    public static List<byte[]> VehiclePartItemAdds(
        ulong vehicleCharacterId,
        uint vehicleId = ZoneVehicleRegistry.VehicleIdOffroader)
    {
        if (!VehicleStreamInParts) { return []; }

        // ROUND 34 — a canopy has no motor, no turbo, no battery and no sparkplugs.
        if (ZoneChute.SuppressCarBodywork(vehicleCharacterId))
        {
            ZoneChute.NotePartsSuppressed();
            return [];
        }

        List<byte[]> packets = new(VehicleParts.Length);

        for (int i = 0; i < VehicleParts.Length; i++)
        {
            (uint slot, uint definitionId, uint baseDurability, uint current, uint max) =
                VehicleParts[i];

            // ROUND 42 — slot 17 is not one universal TURBO_OFFROADER. The physical part has to
            // match the vehicle's ability-manager row: 90/1729/1731/2727 for
            // Offroader/Pickup/Police/ATV in the 2017 ClientItemDefinitions catalog.
            if (slot == 17)
            {
                definitionId = ZoneVehicles.TurboPartItemFor(vehicleId);
            }

            var w = new PacketWriter(96);

            w.WriteUInt8(0x11);
            w.WriteUInt8(0x02);
            w.WriteUInt8(0x00);

            w.WriteUInt64(vehicleCharacterId);            // characterId — whose inventory: the CAR

            int at = w.ReserveUInt32();
            int start = w.Position;

            w.WriteUInt32(definitionId);                  // item_def_id
            w.WriteUInt32(0);                             // tint_id
            w.WriteUInt64(VehiclePartGuid(vehicleCharacterId, i));   // guid
            w.WriteUInt32(1);                             // count
            w.WriteUInt8(0);                              // has_sub_data
            w.WriteUInt64(LoadoutContainerGuid);          // container_guid
            w.WriteUInt32(LoadoutContainerDefinition);    // container_def_id
            w.WriteUInt32(slot);                          // container_slot_id = the loadout slot
            w.WriteUInt32(baseDurability);                // base_durability
            w.WriteUInt32(current);                       // current_durability
            w.WriteUInt32(max);                           // max_durability_from_def
            w.WriteUInt8(1);                              // unk_bool_13 — 01 on all twelve
            w.WriteUInt64(vehicleCharacterId);            // owner_character_id — the CAR
            w.WriteUInt32(0);                             // effect_id

            w.WriteUInt8(0);                              // weaponData tail: absent, one zero byte

            w.PatchUInt32(at, (uint)(w.Position - start));

            packets.Add(Sized(w.ToArray(), 78, $"vehicle part ItemAdd def {definitionId}"));
        }

        return packets;
    }

    /// <summary>The definition id this server puts in loadout slot <paramref name="slot"/>, and
    /// the guid it gave that part — 0/0 for the three slots the reference implementation's leaves empty (18, 36,
    /// 42).</summary>
    private static (uint DefinitionId, ulong Guid) PartInSlot(
        ulong vehicleCharacterId,
        uint slot,
        uint vehicleId)
    {
        if (!VehicleStreamInParts || ZoneChute.SuppressCarBodywork(vehicleCharacterId))
        {
            return (0, 0);
        }

        for (int i = 0; i < VehicleParts.Length; i++)
        {
            if (VehicleParts[i].Slot == slot)
            {
                uint definitionId = slot == 17
                    ? ZoneVehicles.TurboPartItemFor(vehicleId)
                    : VehicleParts[i].DefinitionId;

                return (definitionId, VehiclePartGuid(vehicleCharacterId, i));
            }
        }

        return (0, 0);
    }

    /// <summary>
    /// <c>87 04</c> for the VEHICLE — loadout 4, its nine slots, <c>currentSlotId 0</c>. The
    /// per-slot element is the same 29 bytes as the character's
    /// (<c>ZoneLoadout.SetLoadoutSlots</c>): hotbarSlotId, loadoutId, slotId, itemDefinitionId,
    /// guid, unknownByte1 = 255, unknownDword1 = slotId.
    /// </summary>
    internal static byte[] VehicleSetLoadoutSlots(
        ulong vehicleCharacterId,
        uint vehicleId = ZoneVehicleRegistry.VehicleIdOffroader)
    {
        var w = new PacketWriter(64 + (VehicleLoadoutSlots.Length * 29));

        w.WriteUInt8(0x87);
        w.WriteUInt8(0x04);

        w.WriteUInt64(vehicleCharacterId);
        w.WriteUInt32(VehicleLoadoutId);
        w.WriteUInt32((uint)VehicleLoadoutSlots.Length);

        foreach (uint slot in VehicleLoadoutSlots)
        {
            // ROUND 33 — six of the nine slots now carry the part the captured reference server puts
            // there; the other three (18, 36, 42) stay 0/0, which is the shape he sends for them
            // too. See VehicleStreamInParts.
            (uint definitionId, ulong guid) = PartInSlot(vehicleCharacterId, slot, vehicleId);

            w.WriteUInt32(slot);                 // hotbarSlotId
            w.WriteUInt32(VehicleLoadoutId);     // loadoutId
            w.WriteUInt32(slot);                 // slotId
            w.WriteUInt32(definitionId);         // itemDefinitionId
            w.WriteUInt64(guid);                 // loadoutItemGuid
            w.WriteUInt8(0xff);                  // unknownByte1 — 255 on every reference element
            w.WriteUInt32(slot);                 // unknownDword1
        }

        w.WriteUInt32(0);                        // currentSlotId — the reference's own 0

        return Sized(
            w.ToArray(),
            18 + (VehicleLoadoutSlots.Length * 29) + 4,
            "vehicle SetLoadoutSlots");
    }

    private static byte[] Sized(byte[] packet, int expected, string name)
    {
        if (packet.Length != expected)
        {
            Console.WriteLine(
                $"[INV] ⚠️ {name} is {packet.Length} bytes, expected {expected} — a wrong length "
                    + "on this protocol is SILENT; the client clamps its cursor and drops the rest");
        }

        return packet;
    }

    public const byte ContainerBase = 0xc9;

    private const byte MoveItemSub = 0x01;

    /// <summary>3 header + 8 + 8 + 8 + 8 + 4 + 4. Oracle: 43 B.</summary>
    private const int MoveItemBytesWideSub = 43;

    /// <summary>The same body behind a 2-byte header. <b>Refuted</b> — kept only so the refusal
    /// log can name the shape it is refusing.</summary>
    private const int MoveItemBytesNarrowSub = 42;

    /// <summary>
    /// <b>ROUND 26 SWITCH.</b> True (default): an inbound
    /// <c>AccessedCharacter.EndCharacterAccess</c> (<c>f1 02 00</c>, 11 B — the client closing the
    /// inventory window) is answered with the three packets the reference's
    /// <c>dismountContainer</c> ends on: a fresh self <c>BeginCharacterAccess</c>, the container
    /// list, and the loadout. False: the packet is logged and nothing is sent.
    ///
    /// <para>
    /// <b>Why the re-grant is the whole point.</b> The client's mutable-access bool at
    /// <c>accessMgr = pcData+0x102f0 +0x10</c> is gate condition 1 — false means every
    /// client-initiated equip, move and context-menu row is refused locally with no packet and no
    /// error (<see cref="ZoneInventoryGate"/>). <c>EndCharacterAccess</c> is the client saying it
    /// has closed that access. The reference carries a comment about exactly this, dated
    /// 2026-08-15, on the 1087 branch of <c>Character.dismountContainer</c>
    /// (<c>entities/character.ts:1903-1911</c>): <i>"after closing an external container, re-grant
    /// the SELF character-access bool that gates every client-initiated equip/move … the re-grant
    /// is idempotent and free."</i> This server's window bundle already re-grants on the next
    /// OPEN; doing it on CLOSE as well means the bool is never false while the player is holding
    /// a hotbar key or right-clicking from the world.
    /// </para>
    /// <para>
    /// <b>Stated deviation.</b> The reference's handler is literally
    /// <c>client.character.dismountContainer(server)</c>, and that method returns immediately when
    /// there is no MOUNTED external container — so on a self-only session the reference answers
    /// this packet with nothing at all. We answer with the three packets its mounted path ends on,
    /// because the self-access re-grant is free, idempotent, and the one thing that can silently
    /// disarm the whole inventory.
    /// </para>
    /// </summary>
    internal static readonly bool ReGrantAccessOnClose = true;

    /// <summary><c>AccessedCharacter</c> is a u16-LE sub family like Container: <c>f1 01 00</c> is
    /// Begin, <c>f1 02 00</c> is End.</summary>
    public const byte AccessedCharacterBase = 0xF1;

    /// <summary>See <see cref="AccessedCharacterBase"/>.</summary>
    private const byte EndCharacterAccessSub = 0x02;

    /// <summary>3 header + u64 characterId.</summary>
    private const int EndCharacterAccessBytes = 11;

    /// <summary>
    /// Inbound <c>0xf1</c>. The only sub the client sends is <b>2</b>,
    /// <c>EndCharacterAccess</c> — the inventory window closing. See
    /// <see cref="ReGrantAccessOnClose"/>.
    /// </summary>
    public static List<byte[]> HandleAccessedCharacter(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        if (inner.Length < 3 || inner[1] != EndCharacterAccessSub || inner[2] != 0x00)
        {
            Console.WriteLine(
                $"[INV] {session.Remote}    ⚠️ AccessedCharacter sub "
                    + $"0x{(inner.Length >= 3 ? BitConverter.ToUInt16(inner[1..3]) : 0):x4} — the "
                    + "client only ever sends sub 2 (EndCharacterAccess). Ignored "
                    + $"({inner.Length} bytes) hex {Convert.ToHexString(inner).ToLowerInvariant()}");
            return [];
        }

        ulong closed = inner.Length >= EndCharacterAccessBytes
            ? BitConverter.ToUInt64(inner[3..11])
            : 0UL;

        bool self = closed == session.Character.CharacterId;
        List<byte[]> movementRelease = self
            ? ZoneMovement.TransitionInventoryFreeze(
                session, freeze: false, "EndCharacterAccess")
            : [];

        if (self)
        {
            session.InventoryWindowOpen = false;
        }

        Console.WriteLine(
            $"[INV] {session.Remote}    EndCharacterAccess on 0x{closed:x16} "
                + (self
                    ? "(the player's OWN access — the inventory window closing)"
                    : "(NOT the player: an external container, a vehicle, or the client's own "
                        + "sentinel. This server mounts no external container in the normal case, "
                        + "so nothing is dismounted)")
                + $" ({inner.Length} B)"
                + (ReGrantAccessOnClose
                    ? " — re-granting self access, the container list and the loadout, which is "
                        + "what the reference's dismountContainer ends on (character.ts:1899-1911)"
                    : " — ZoneContainers.ReGrantAccessOnClose is false, nothing sent"));

        // A server f1 02 used to close the unsolicited parachute panel can provoke this client
        // echo. Re-granting here would immediately undo the airborne guard and recreate the bug.
        if (session.Match.DropActive)
        {
            session.CharacterAccessGranted = false;
            session.InventoryWindowOpen = false;
            Console.WriteLine(
                $"[INV] {session.Remote}    EndCharacterAccess echo while DropActive — kept "
                    + "closed; no self-access re-grant");
            return movementRelease;
        }

        if (!ReGrantAccessOnClose)
        {
            return movementRelease;
        }

        // The reference's own closing three, in its order: BeginCharacterAccess (the self-access
        // bool, gate condition 1), then updateLoadout, then initializeContainerList. Ours sends
        // the container list before the loadout for the same reason the window bundle does — the
        // loadout's own slots name container definitions, and a definition with no live instance
        // is the one case the client's LoadoutSlotContainerDataSource getter cannot resolve.
        return
        [
            .. movementRelease,
            ZoneInventory.BeginCharacterAccess(session),
            ZoneInventory.InitEquippedContainers(session),
            ZoneLoadout.SetLoadoutSlots(session),
        ];
    }

    public static List<byte[]> Handle(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        if (inner.Length < 2)
        {
            return [];
        }

        if (inner[1] != MoveItemSub)
        {
            // ROUND 22: name it. The 0xc9 family has five subs (container.ts) and MoveItem is the
            // only one the client SENDS — the other four are ours. Anything else arriving here is
            // either a client this project has not seen before or a width mistake, and both are
            // worth a line with the hex in it rather than a number.
            string name = inner[1] switch
            {
                0x02 => "InitEquippedContainers (s2c!)",
                0x03 => "Error (s2c!)",
                0x05 => "ListAll (s2c!)",
                0x06 => "UpdateEquippedContainer (s2c!)",
                _ => "unknown",
            };

            Console.WriteLine(
                $"[INV] {session.Remote}    ⚠️ Container sub=0x{inner[1]:x2} ({name}) — no inbound "
                    + $"handler, ignored ({inner.Length} bytes) hex "
                    + $"{Convert.ToHexString(inner).ToLowerInvariant()}");
            return [];
        }

        if (!Enabled)
        {
            Console.WriteLine(
                $"[INV] {session.Remote}    MoveItem ignored — ZoneContainers.Enabled is false");
            return [];
        }

        // The width is PROVEN (see the remarks): the client's own 0xc9 dispatcher reads a 16-bit
        // sub at byte 1 and starts the body at byte 3. Anything shorter is refused rather than
        // re-interpreted, because the u8 reading differs from the u16 reading by exactly one byte
        // of phase and would hand TryMove a container guid built from the wrong bytes.
        const int body = 3;
        const string width = "u16-LE sub (c9 01 00), client-proven";

        if (inner.Length < MoveItemBytesWideSub)
        {
            Console.WriteLine(
                $"[INV] {session.Remote}    ⚠️ MoveItem is {inner.Length} bytes, not the "
                    + $"{MoveItemBytesWideSub} the 1087 client's own dispatcher frames "
                    + $"(FUN_1405ff660: u8 base, u16-LE sub at offset 1, body at 3)."
                    + (inner.Length >= MoveItemBytesNarrowSub
                        ? $" It IS {MoveItemBytesNarrowSub}, which is the u8-sub shape this file "
                            + "used to accept — REFUSED, and this line is the one to report: it "
                            + "would mean the decompiled width is wrong."
                        : string.Empty)
                    + $" hex {Convert.ToHexString(inner).ToLowerInvariant()}");
            return [];
        }

        if (inner[2] != 0x00)
        {
            Console.WriteLine(
                $"[INV] {session.Remote}    ⚠️ MoveItem sub high byte is 0x{inner[2]:x2}, not 0x00 "
                    + $"— sub 0x{BitConverter.ToUInt16(inner[1..3]):x4} is not MoveItem. hex "
                    + $"{Convert.ToHexString(inner).ToLowerInvariant()}");
            return [];
        }

        ulong containerGuid = BitConverter.ToUInt64(inner[body..(body + 8)]);
        ulong sourceCharacterId = BitConverter.ToUInt64(inner[(body + 8)..(body + 16)]);
        ulong itemGuid = BitConverter.ToUInt64(inner[(body + 16)..(body + 24)]);
        ulong targetCharacterId = BitConverter.ToUInt64(inner[(body + 24)..(body + 32)]);
        uint count = BitConverter.ToUInt32(inner[(body + 32)..(body + 36)]);
        int newSlotId = BitConverter.ToInt32(inner[(body + 36)..(body + 40)]);

        Console.WriteLine(
            $"[INV] {session.Remote}    MoveItem {width} container=0x{containerGuid:x16} "
                + $"source=0x{sourceCharacterId:x16} item=0x{itemGuid:x16} "
                + $"target=0x{targetCharacterId:x16} count={count} newSlot={newSlotId}");

        // A Proximity row is not carried inventory. Its source character is the world ItemObject,
        // and its itemGuid is the distinct item instance nested in that row. Sending this through
        // TryMove can never succeed because TryMove deliberately searches only the player's bag
        // and loadout. The 1087 reference takes this exact branch before ordinary container moves.
        if (ZoneWorldObjects.TryGet(sourceCharacterId, out WorldEntity? groundSource))
        {
            return MoveGroundItem(
                session, groundSource, itemGuid, targetCharacterId, count, newSlotId);
        }

        if (!ZoneInventoryActions.TryMove(
                session, containerGuid, itemGuid, (uint)Math.Max(newSlotId, 0), count,
                out List<byte[]> packets))
        {
            // The client is waiting for something. The reference answers a refused move with
            // Container.Error and the window puts the item back where it came from; with NO answer
            // the item hangs on the cursor until the player clicks somewhere else.
            return [Error(session.Character.CharacterId, ContainerError.Unknown)];
        }

        return packets;
    }

    private static List<byte[]> MoveGroundItem(
        ZoneSession session,
        WorldEntity source,
        ulong itemGuid,
        ulong targetCharacterId,
        uint count,
        int newSlotId)
    {
        ulong self = session.Character.CharacterId;

        if (source.Kind != WorldEntityKind.Loot
            || targetCharacterId != self
            || source.ItemGuid != itemGuid
            || count == 0
            || count > (uint)Math.Max(source.StackCount, 0))
        {
            Console.WriteLine(
                $"[INV] {session.Remote}    proximity drag REFUSED — source "
                    + $"0x{source.CharacterId:x16}/{source.Kind}, row item 0x{source.ItemGuid:x16}, "
                    + $"packet item 0x{itemGuid:x16}, target 0x{targetCharacterId:x16}, "
                    + $"count {count}/{source.StackCount}");
            return [Error(self, ContainerError.Unknown)];
        }

        float dx = session.PlayerX - source.X;
        float dz = session.PlayerZ - source.Z;
        float distance = MathF.Sqrt((dx * dx) + (dz * dz));

        if (distance > ZoneProximity.PickupReach)
        {
            Console.WriteLine(
                $"[INV] {session.Remote}    proximity drag REFUSED — ItemObject "
                    + $"0x{source.CharacterId:x16} is now {distance:0.00} m away "
                    + $"(limit {ZoneProximity.PickupReach:0.0} m); destination slot {newSlotId}");
            return [Error(self, ContainerError.Unknown)];
        }

        List<byte[]> packets = ZoneLoot.Pickup(session, source, "proximity drag");

        // A full/no-space grant can legitimately return its own notification. Only synthesize the
        // Container.Error cursor release when pickup produced no answer and left the item live.
        if (packets.Count == 0 && !source.Claimed)
        {
            packets.Add(Error(self, ContainerError.NoSpace));
        }

        Console.WriteLine(
            $"[INV] {session.Remote}    proximity drag "
                + (source.ClaimedBy == self ? "GRANTED" : "not granted")
                + $" — ItemObject 0x{source.CharacterId:x16} -> requested slot {newSlotId}, "
                + $"{packets.Count} packet(s)");

        return packets;
    }

    /// <summary>
    /// <c>ContainerErrors</c>, verbatim from the reference's enum (enums.ts:360-378). Only the
    /// ones this server can produce are named.
    /// </summary>
    public static class ContainerError
    {
        public const uint NoItemInSlot = 5;
        public const uint NoSpace = 10;
        public const uint InvalidLoadoutSlot = 11;
        public const uint Unknown = 99;
    }

    /// <summary>
    /// <c>Container.Error</c> (<c>c9 03 00</c>) — 15 bytes, oracle-verified. The client's own
    /// "that did not work" path: it releases the dragged item back to its origin instead of
    /// leaving it stuck to the cursor.
    /// </summary>
    public static byte[] Error(ulong characterId, uint containerError)
    {
        var w = new PacketWriter(24);

        w.WriteUInt8(ContainerBase);
        w.WriteUInt8(0x03);
        w.WriteUInt8(0x00);

        w.WriteUInt64(characterId);
        w.WriteUInt32(containerError);

        byte[] packet = w.ToArray();

        if (packet.Length != ContainerErrorBytes)
        {
            Console.WriteLine(
                $"[INV] ⚠️ Container.Error is {packet.Length} bytes, expected {ContainerErrorBytes}");
        }

        return packet;
    }

    /// <summary>3 header + 8 characterId + 4 containerError. Oracle: 15 B.</summary>
    private const int ContainerErrorBytes = 15;

    /// <summary>
    /// Boot check against the reference packer's bytes for the two writers in this file and the
    /// reader's own offsets.
    /// </summary>
    public static void SelfCheck()
    {
        const ulong Character = 0x6193c0ac0eff7a36UL;

        string error = Convert.ToHexString(Error(Character, 1)).ToLowerInvariant();
        const string ExpectedError = "c90300367aff0eacc0936101000000";

        // The oracle's own MoveItem bytes, read back through this file's reader.
        byte[] move = Convert.FromHexString(
            "c901000000000000000030367aff0eacc093610100000000000030"
                + "367aff0eacc093610100000002000000");

        ulong containerGuid = BitConverter.ToUInt64(move.AsSpan()[3..11]);
        ulong sourceCharacterId = BitConverter.ToUInt64(move.AsSpan()[11..19]);
        ulong itemGuid = BitConverter.ToUInt64(move.AsSpan()[19..27]);
        ulong targetCharacterId = BitConverter.ToUInt64(move.AsSpan()[27..35]);
        int newSlotId = BitConverter.ToInt32(move.AsSpan()[39..43]);

        bool ok = error == ExpectedError
            && move.Length == MoveItemBytesWideSub
            && containerGuid == 0x3000000000000000UL
            && sourceCharacterId == Character
            && itemGuid == 0x3000000000000001UL
            && targetCharacterId == Character
            && newSlotId == 2;

        Console.WriteLine(
            $"[INV] container self-check {(ok ? "OK" : "⚠️ MISMATCH")} — Container.Error "
                + $"{error.Length / 2} B{(error == ExpectedError ? string.Empty : $" (oracle {ExpectedError}, ours {error})")}"
                + $"; MoveItem reader on the oracle's 43 B: container=0x{containerGuid:x16} "
                + $"source=0x{sourceCharacterId:x16} item=0x{itemGuid:x16} "
                + $"target=0x{targetCharacterId:x16} newSlot={newSlotId} (expected "
                + $"0x3000000000000000 / 0x{Character:x16} / 0x3000000000000001 / "
                + $"0x{Character:x16} / 2). Sub width u16-LE, PROVEN from the client's own "
                + $"dispatcher FUN_1405ff660 (short at offset 1, body at 3). Enabled={Enabled}");
    }
}
