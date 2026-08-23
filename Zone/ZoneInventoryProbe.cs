using System.Net;
using LoginServer.Data;
using LoginServer.Soe;

namespace LoginServer.Zone;

/// <summary>
/// <c>--dump-inventory</c> — the inventory writers REPLAYED against the reference server's own
/// bytes, plus a walk of what a real pickup now emits.
///
/// <para>
/// <b>Why an offline probe and not a click-test.</b> A mid-packet desync on 1087 is SILENT (law 10):
/// the client clamps its cursor, sets a sticky fail flag, and later arrays bail without a word. So
/// "the item did not appear" is the only symptom a whole family of layout errors produces, and it is
/// indistinguishable from a dozen other causes.
/// </para>
/// <para>
/// <b>The replay is the strong test.</b> A length comparison against a captured packet proves very
/// little — two packets of the same length can disagree in every field. So each replay below feeds
/// the CAPTURE'S OWN VALUES (its character id, its item guids, its item definition ids) into this
/// server's writer and demands the hex come out character-for-character identical to the bytes the
/// reference server actually put on the wire. Anything less than an exact match is a defect.
/// </para>
/// <para>
/// Reference hex extracted from <c>research/captures/game_clean.pcapng</c> by
/// <c>out/wave20260820/InvDecode</c> (the ZoneDecode tool with its 48-byte sample truncation
/// removed). Every byte is walked in <c>out/wave20260820/inventory_layouts.md</c>.
/// </para>
/// </summary>
internal static class ZoneInventoryProbe
{
    /// <summary>The recorded reference player's character id — <c>36 7a ff 0e ac c0 93 61</c> LE.</summary>
    private const ulong CaptureCharacterId = 0x6193c0ac0eff7a36UL;

    /// <summary>
    /// <c>cClientUpdatePacketIdItemDelete</c>, capture [35] (udp/1118 s2c). 19 bytes; 30 of them in
    /// the capture, all identical in shape.
    /// </summary>
    private const string CaptureItemDelete =
        "110400367aff0eacc093618806000000000030";

    /// <summary>The item guid that ItemDelete names — <c>88 06 00 00 00 00 00 30</c> LE.</summary>
    private const ulong CaptureDeletedItemGuid = 0x3000000000000688UL;

    /// <summary>
    /// <c>cClientUpdatePacketIdItemAdd</c>, capture [45] — item 2088 (the KOTK tee) equipped into
    /// loadout slot 10. 78 bytes: <c>11 02 00</c> + characterId + u32 length 0x3f + the 62-byte
    /// element + ONE zero weaponData byte.
    /// </summary>
    private const string CaptureItemAdd =
        "110200367aff0eacc093613f0000002808000000000000b91100000000003001000000"
        + "00ffffffffffffffff650000000a000000000000000000000000000000013"
        + "67aff0eacc093610000000000";

    private const ulong CaptureAddedItemGuid = 0x30000000000011b9UL;

    /// <summary>The tee. Not a weapon, so its weaponData is the single zero byte.</summary>
    private const uint CaptureAddedItemDefinitionId = 2088;

    /// <summary><c>LoadoutSlots.CHEST</c> — where the capture put the tee.</summary>
    private const uint CaptureAddedLoadoutSlot = 10;

    /// <summary>
    /// <c>Equipment::cEquipmentPacketIdSetCharacterEquipmentSlot</c>, capture [58] (udp/1119 s2c) —
    /// equipment slot 3 (chest). 151 bytes.
    /// </summary>
    private const string CaptureSetSlot =
        "950203000000367aff0eacc093610300000003000000f47a0300000000300700000044"
        + "656661756c740100000023290000005375727669766f7246656d616c655f43686573"
        + "745f53686972745f54696e745473686972742e6164720700000044656661756c7407"
        + "00000044656661756c7401000000230000000000000000000000000300000000000000"
        + "020000000f0500001005000000";

    private const ulong CaptureEquippedItemGuid = 0x3000000000037af4UL;

    private const uint CaptureEquipmentSlot = 3;

    /// <summary>The mesh the capture attaches. Female because the recorded character was; this
    /// server's default one is male, which is why the string is passed in rather than resolved.
    ///
    /// <para>
    /// ROUND 22 — and the replay below now says <c>GenderModels.Female</c> out loud for the same
    /// reason. Without it the gender-baked-name swap would helpfully "correct" this female mesh to
    /// the male one and the replay would stop matching the capture; WITH it, the replay asserts
    /// something new and useful: that dressing a FEMALE character through this server's equipment
    /// writer reproduces the reference implementation's female bytes exactly.
    /// </para>
    /// </summary>
    private const string CaptureModelName = "SurvivorFemale_Chest_Shirt_TintTshirt.adr";

    /// <summary>The M16A4 — the one weapon whose definition (id 6) this server actually ships, so
    /// the one weapon the loadout fork will accept. See
    /// <see cref="ZoneWeaponDefinitions.ShippedWeaponDefinitionIds"/>.</summary>
    private const uint RifleItemDefinitionId = 68;

    /// <summary>An ordinary non-weapon pickup, used to exercise the container fork.</summary>
    private const uint GenericItemDefinitionId = 2088;

    public static void Dump(string directory)
    {
        Directory.CreateDirectory(directory);

        bool ok = true;

        ok &= Replay(directory);
        Walk(directory);

        Console.WriteLine(
            ok
                ? "[dump] REPLAY: every packet with a captured counterpart is byte-identical to the "
                    + "reference server's own wire bytes."
                : "[dump] *** REPLAY FAILED — at least one writer disagrees with the capture ***");
    }

    /// <summary>
    /// Feeds the capture's own field values through this server's writers and demands an exact hex
    /// match. Three packets have a captured counterpart this can be done for; the rest are walked
    /// by <see cref="Walk"/> and honestly marked unproven.
    /// </summary>
    private static bool Replay(string directory)
    {
        // The guid minter is `0x3 | sessionId << 24 | index`, so an SoeSession with id 0 can mint
        // the capture's own item guids exactly — which is what makes a byte-for-byte replay of a
        // packet full of guids possible at all.
        var soe = new SoeSession(
            new IPEndPoint(IPAddress.Loopback, 0),
            0,
            "LoginUdp_11",
            SessionParameters.Default,
            useEncryption: false);

        var session = new ZoneSession(soe, new Login.PlayerCharacter())
        {
            Character = { CharacterId = CaptureCharacterId },
        };

        bool ok = true;

        ok &= Check(
            directory,
            "replay_itemdelete",
            ZoneInventory.ItemDelete(CaptureCharacterId, CaptureDeletedItemGuid),
            CaptureItemDelete,
            "ClientUpdate.ItemDelete 0x110400, capture [35]");

        var tee = new InventoryItem
        {
            ItemDefinitionId = CaptureAddedItemDefinitionId,
            Guid = CaptureAddedItemGuid,
            ContainerSlotId = CaptureAddedLoadoutSlot,
            Count = 1,
        };

        ok &= Check(
            directory,
            "replay_itemadd",
            ZoneInventory.ItemAdd(session, tee, 0xFFFFFFFFFFFFFFFFUL, 101),
            CaptureItemAdd,
            "ClientUpdate.ItemAdd 0x110200 into loadout container 101, capture [45]");

        // The shader group is NOT passed in — it is resolved by the live DynamicAppearance
        // resolver from appearance item 2088. If it comes out as the capture's 0x050f/0x0510 then
        // this server's tint table and the reference server's agree, which is a second, independent
        // thing this replay proves.
        var chest = new EquipmentAttachment(
            CaptureEquipmentSlot,
            CaptureAddedItemDefinitionId,
            CaptureAddedItemDefinitionId,
            CaptureModelName,
            "Default");

        ok &= Check(
            directory,
            "replay_setslot",
            ZoneCharacterEquipment.SetSlot(
                CaptureCharacterId, CaptureEquippedItemGuid, chest, GenderModels.Female),
            CaptureSetSlot,
            "Equipment.SetCharacterEquipmentSlot 0x9502, capture [58]");

        return ok;
    }

    private static bool Check(
        string directory, string name, byte[] packet, string reference, string note)
    {
        string path = Path.Combine(directory, $"{name}_0x{packet[0]:x2}.bin");
        File.WriteAllBytes(path, packet);

        string ours = Convert.ToHexString(packet).ToLowerInvariant();
        bool identical = string.Equals(ours, reference, StringComparison.Ordinal);

        Console.WriteLine(
            $"[dump] {path} ({packet.Length} bytes, reference {reference.Length / 2}) "
                + $"{(identical ? "IDENTICAL" : "*** DIFFERS ***")} — {note}");
        Console.WriteLine($"[dump]   ours : {ours}");
        Console.WriteLine($"[dump]   ref  : {reference}");

        if (!identical)
        {
            int at = 0;
            while (at < ours.Length && at < reference.Length && ours[at] == reference[at])
            {
                at++;
            }

            Console.WriteLine($"[dump]   first difference at byte {at / 2}");
        }

        return identical;
    }

    /// <summary>
    /// What a real pickup emits, end to end, with the packets nobody has a capture of clearly
    /// marked. This is the half that a click-test has to confirm.
    /// </summary>
    private static void Walk(string directory)
    {
        var soe = new SoeSession(
            new IPEndPoint(IPAddress.Loopback, 0),
            0,
            "LoginUdp_11",
            SessionParameters.Default,
            useEncryption: false);

        var session = new ZoneSession(soe, new Login.PlayerCharacter());

        void Emit(string name, byte[] packet, string note)
        {
            string path = Path.Combine(directory, $"walk_{name}_0x{packet[0]:x2}.bin");
            File.WriteAllBytes(path, packet);

            Console.WriteLine($"[dump] {path} ({packet.Length} bytes) — {note}");
            Console.WriteLine($"[dump]   {Convert.ToHexString(packet).ToLowerInvariant()}");
        }

        // ---- ROUND 25 — the two bursts the reference session settled ------------------------------
        //
        // Named deltas, dumped so a reviewer can diff them against the reference's own decode in
        // research/wave20260821-r25\inventory-oracle\ref\ without running a server.
        ZoneInventory.InitializeContainers(session);

        List<byte[]> vehicleBurst = ZoneContainers.VehicleAccess(
            0xa100000000000042UL, session.Character.CharacterId);

        for (int i = 0; i < vehicleBurst.Count; i++)
        {
            Emit(
                $"vehicle_{i}",
                vehicleBurst[i],
                "the driver's VEHICLE container/loadout burst (ref 19:39:16.441-442)");
        }

        List<byte[]> window = ZoneInventory.WindowOpenBundle(session);

        Console.WriteLine(
            $"[dump] WINDOW-OPEN bundle ({ZoneInventory.WindowBundleOrder}): {window.Count} "
                + "packet(s). The reference answers all NINE of its InventoryWindow opens with "
                + "f9 01 -> c9 02 -> 87 04 -> f1 01 and nothing else (ref 19:38:24.732-733).");

        for (int i = 0; i < window.Count; i++)
        {
            Emit($"window_{i}", window[i], "window-open bundle, reference order");
        }

        _ = ZoneInventory.TryGrant(session, GenericItemDefinitionId, 1, out List<byte[]> granted);

        for (int i = 0; i < granted.Count; i++)
        {
            Emit(
                $"container_{i}",
                granted[i],
                $"container fork, item {GenericItemDefinitionId}");
        }

        bool equipped = ZoneInventory.TryGrant(
            session, RifleItemDefinitionId, 1, out List<byte[]> weaponPackets);

        Console.WriteLine(
            $"[dump] loadout fork for item {RifleItemDefinitionId}: "
                + $"{(equipped ? "TAKEN" : "REFUSED — fell back to the belt pouch")}, "
                + $"{weaponPackets.Count} packet(s); current loadout slot is now "
                + $"{session.CurrentLoadoutSlot}");

        for (int i = 0; i < weaponPackets.Count; i++)
        {
            byte[] packet = weaponPackets[i];

            string note = packet switch
            {
                [0x11, 0x04, 0x00, ..] => "ItemDelete — the reference deletes before every equip",
                [0x11, 0x02, 0x00, ..] =>
                    "ItemAdd for a WEAPON: container def 101, container guid all-ones. ⚠️ the "
                        + "capture has no weapon ItemAdd, so the 40-byte weaponData tail is the "
                        + "one UNPROVEN part of this wave",
                [0x87, 0x04, ..] => "SetLoadoutSlots — weapon slot + belt pouch, currentSlotId set",
                [0x95, 0x02, ..] => "SetCharacterEquipmentSlot — RHand, the visual, and LAST",
                _ => $"0x{packet[0]:x2}{packet[1]:x2}",
            };

            Emit($"loadout_{i}", packet, note);
        }

        // The hotbar switch, in the reference's shape: 95 03 unset, 11 04 delete, 11 02 add,
        // 87 04 slots, 95 02 hand — then the same four for the gun that left the hand
        // (ref 19:37:33.530-532).
        if (ZoneInventoryActions.TrySelectSlot(
                session, ZoneLoadout.FistsLoadoutSlot, out List<byte[]> toFists))
        {
            for (int i = 0; i < toFists.Count; i++)
            {
                Emit($"switch_fists_{i}", toFists[i], "Loadout.SelectSlot -> FISTS");
            }
        }

        foreach (InventoryItem item in ZoneInventory.AllItems(session).ToList())
        {
            _ = ZoneInventory.TryRemove(session, item.Guid, out List<byte[]> removed);

            for (int i = 0; i < removed.Count; i++)
            {
                Emit($"remove_{item.ItemDefinitionId}_{i}", removed[i], "removal");
            }
        }

        Console.WriteLine(
            $"[dump] gates for item {RifleItemDefinitionId}: ITEM_TYPE "
                + $"{GameData.Item2017Column(RifleItemDefinitionId, "ITEM_TYPE")} (weapon = 26), "
                + $"ITEM_CLASS {GameData.Item2017Column(RifleItemDefinitionId, "ITEM_CLASS")}, "
                + $"FLAG_CAN_EQUIP {GameData.Item2017Column(RifleItemDefinitionId, "FLAG_CAN_EQUIP")}, "
                + $"ACTIVE_EQUIP_SLOT_ID "
                + $"{GameData.Item2017Column(RifleItemDefinitionId, "ACTIVE_EQUIP_SLOT_ID")}, "
                + $"PARAM1 (weapon definition) "
                + $"{GameData.Item2017Column(RifleItemDefinitionId, "PARAM1")}, shipped definitions "
                + $"[{string.Join(",", ZoneWeaponDefinitions.ShippedWeaponDefinitionIds)}], model "
                + $"\"{GameData.ModelNameOf(RifleItemDefinitionId)}\".");
    }
}
