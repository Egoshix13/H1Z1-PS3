using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// Items_SetAccountItemManager (0xad 0x10) — what the account owns, for the appearance UI.
///
/// LAST in the login push, and after the item definitions deliberately: this carries only item
/// IDS, while the definitions carry the name, icon and slot the UI needs to draw a row. Sending
/// ownership before the definitions describes items the client cannot yet resolve.
/// </summary>
internal static class ZoneAccountItems
{
    /// <summary>
    /// Owned items, by definition id. Four distinct head models so a populated wardrobe screen
    /// is obvious at a glance rather than a subtle difference.
    ///
    /// These are ids only — no model names, so unlike the equipment table they are not
    /// gender-specific and carry over from the C server unchanged.
    /// </summary>
    private static readonly (uint DefinitionId, string Name)[] Items =
    [
        (12, "Red Hat (baseball cap)"),
        (76, "Flashlight Hat"),
        (1679, "White Motorcycle Helmet"),
        (1693, "All Purpose Goggles"),
        (92, "Red White and Blue Shirt"),
        (86, "Pants"),
        (1657, "Blue Camo Pants"),
        // ROUND 33 — 1355 "Orange Backpack" used to head this row because it was the item the
        // login outfit WORE in equipment slot 10. It no longer is: the ADMIN capture's brand-new
        // character has no slot 10 at all and carries item 3156 in loadout slot 43 instead
        // (see ZoneCharacterEquipment.KotkNoDefaultBackpack and
        // out\wave20260822-admin\menu-wardrobe-report.md §1). The backpack SKINS stay grantable —
        // kotkappearancegearback (skin slot 3) is a real strip whose prototypes are 2038 / 2121 /
        // 2125 — so the row is re-pointed at the strip's own prototype rather than deleted, and
        // the ORANGE one that was being worn without being chosen is gone.
        //
        // This whole array is a FALLBACK: Owned() reaches it only when neither the wardrobe
        // catalogue nor the item definitions loaded, i.e. on a machine with no reference data
        // tree. With the tree present nothing here reaches the wire.
        (2038, "Blue and Orange Backpack (kotkappearancegearback prototype)"),
        (1432, "Satchel"),
        (1602, "Blue Camo Military Backpack"),
        (1603, "Green Camo Military Backpack"),
        (1605, "Tan Military Backpack"),
    ];

    /// <summary>Same synthesis as the equipment guids, so an owned item and an equipped one
    /// with the same definition id agree on their guid.</summary>
    private const ulong GuidBase = 0x4000000000000000UL;

    /// <summary>
    /// Every definition the server loaded, granted to the account.
    ///
    /// <para>
    /// The hand-written <see cref="Items"/> list is 12 entries against 48 loaded definitions, so
    /// three quarters of the wardrobe had nothing in it. That is not a cosmetic gap: a menu run
    /// spent specifically on changing clothing produced <b>zero</b> selection packets, because
    /// most slots had nothing selectable in them. An empty slot cannot generate the traffic
    /// needed to work out how selection is reported.
    /// </para>
    /// <para>
    /// Granting the full set is also the honest default for a private server — the definitions
    /// are already sent to the client a moment earlier, so nothing here is unknown to it.
    /// </para>
    /// </summary>
    /// <summary>
    /// WAVE 2b: the whole KOTK wardrobe catalogue, when it loaded.
    ///
    /// <para>
    /// The grids draw one tile per conversion-backed apparel item and per weapon skin, PADLOCKED
    /// until the server announces ownership of it — so what this packet carries is exactly what
    /// the wardrobe can be clicked on. The reference counts 539 grantable apparel items and 66
    /// weapon skins against the 48 hand-curated definitions this used to send; a menu run spent
    /// specifically on changing clothes produced ZERO selection packets before, because most slots
    /// had nothing selectable in them.
    /// </para>
    /// <para>
    /// The fallbacks below it are unchanged and still matter: with no reference data tree there is
    /// no catalogue, and the server must still put SOMETHING in the wardrobe.
    /// </para>
    /// </summary>
    private static uint[] Owned()
    {
        if (ZoneWardrobe.Enabled
            && ZoneWardrobe.GrantItemIds is { Count: > 0 } wardrobe)
        {
            return [.. wardrobe, .. ZoneWardrobe.WeaponGrantItemIds];
        }

        return ZoneItemDefinitions.DefinitionIds() is { Length: > 0 } ids
            ? ids
            : [.. Items.Select(i => i.DefinitionId)];
    }

    /// <summary>One owned row: the guid the client indexes it by, and the id it is owned UNDER.</summary>
    internal readonly record struct OwnedRow(ulong Guid, uint ItemDefinitionId);

    /// <summary>
    /// Every row the ownership hash should end up holding — <b>in BOTH id spaces</b>.
    ///
    /// <para>
    /// <b>THIS IS THE FIX FOR "every wardrobe tile renders locked" (2026-08-15 click-test).</b>
    /// The client's account-item manager builds an ownership hash at <c>acctMgr+0xf250</c> keyed
    /// by the element's <c>itemDefinitionId</c>, owned iff <c>itemCount &gt; 0</c>
    /// (<c>out/accountitems_lock_gate_and_conversions_20260814.c</c> FINDING 2), and the equip
    /// gate <c>FUN_1405c5b40</c> answers error 0xa "not owned" from
    /// <c>FUN_1405ab570(base+0xf250, &amp;clickedItemId)</c> — <b>keyed by whatever id the Flash
    /// tile hands it</b>. The wardrobe deals in two id spaces at once: the WEARABLE /
    /// REWARD_ITEM_ID that the editor datasource is pushed under, and the ACCOUNT_ITEM_ID that
    /// every skin element names itself by. Announcing only one of them leaves the other
    /// unowned, and a tile whose id lands in the unowned space draws locked.
    /// </para>
    /// <para>
    /// The artifact's own SERVER FIX note calls this out — <i>"DEFENSIVE (recommended, cheap):
    /// also add the ACCOUNT_ITEM_ID entries to the 0xad10 accountItems list alongside the
    /// wearable-id entries, so ownership passes regardless of which id space a Flash click hands
    /// the gate"</i> — and the reference server implements exactly it (zoneserver.ts:2706-2721,
    /// the second spread into <c>accountItemManagerPayload.items</c>). This server announced only
    /// the wearable ids, which is the one divergence from the proven implementation that survived
    /// into the click-test.
    /// </para>
    /// <para>
    /// The conversion row needs its OWN guid, because a guid-keyed client map must not see two
    /// rows collide. The reference sets a spare high bit on the real account item's guid; this
    /// server synthesises guids rather than generating them, so it does the same thing with its
    /// own base — see <see cref="ConversionGuidBase"/>.
    /// </para>
    /// </summary>
    internal static List<OwnedRow> OwnedRows()
    {
        uint[] owned = Owned();
        var rows = new List<OwnedRow>(owned.Length * 2);

        foreach (uint definitionId in owned)
        {
            rows.Add(new OwnedRow(GuidBase + definitionId, definitionId));
        }

        foreach (uint definitionId in owned)
        {
            uint accountItemId = ZoneWardrobe.WireAccountItemId(definitionId);
            if (accountItemId != 0)
            {
                rows.Add(new OwnedRow(ConversionGuidBase + accountItemId, accountItemId));
            }
        }

        return rows;
    }

    /// <summary>
    /// Guid base for the ACCOUNT_ITEM_ID rows — <see cref="GuidBase"/> with a spare high bit set,
    /// mirroring what the reference does to the real account guid.
    ///
    /// <para>
    /// It has to differ from <see cref="GuidBase"/> because the two id spaces OVERLAP
    /// numerically: 1856 is both an ACCOUNT_ITEM_ID (of wearable 2158) and a plausible wearable
    /// id, so <c>GuidBase + id</c> for both would put two different rows on one guid.
    /// </para>
    /// </summary>
    private const ulong ConversionGuidBase = GuidBase | 0x0800000000000000UL;

    // =============================================================================================
    // ROUND 23 - "Account items are not currently available."
    // =============================================================================================

    /// <summary>
    /// ROUND 23 off-switch. <c>true</c> = <c>Items.SetEscrowAccountItemManager</c>
    /// (<c>0xad 0x14</c>) is sent with the wardrobe announce, in the capture row shape.
    ///
    /// <para>
    /// <b>What the message is.</b> "Account items are not currently available." is client string
    /// id <c>1653740924</c> in <c>client/Locale\en_us_data.dat</c>, and the user saw it at
    /// the bottom of EVERY appearance page (frames f_0029 / f_0035 / f_0038) while the grids were
    /// simultaneously full of items - so it is the account-item MANAGER complaining, not the
    /// wardrobe.
    /// </para>
    /// <para>
    /// <b>What the reference implementation's sends that we do not.</b> the reference's entire <c>0xad</c> s2c traffic, in all
    /// seven captured sessions, is <c>0xad23 SetSkinItem</c> x45 and <b>exactly one
    /// <c>0xad14 SetEscrowAccountItemManager</c>, 1,526 bytes</b>. He sends no <c>0xad10</c> at
    /// all. We sent <c>0xad10</c> and no <c>0xad14</c>. That is the whole difference in this
    /// packet family, and the manager that is "not available" is the escrow one.
    /// </para>
    /// <para>
    /// <b>The row shape is not guessed.</b> the reference's 1,526 bytes are <c>2 + 4 + 38 * 40</c> and the
    /// reference schema is exactly 40 bytes per row -
    /// <c>listEscrowAccountItemSchema = itemId u64 + accountItemSchema{ itemId u64,
    /// itemDefinitionId u32, unknownDword2 i32, itemCount i32 } + unknownQword1 u64 +
    /// unknownDword1 u32</c> (<c>ClientProtocol_1087/shared.ts:3376-3403</c>,
    /// <c>items.ts:0xad14</c>). the reference's first row walks:
    /// </para>
    /// <code>
    ///   itemId            0x3000000000000318
    ///   itemData.itemId   0x3000000000000318
    ///   itemDefinitionId  3699        (the ACCOUNT_ITEM_ID of wearable 10 - the reference's 0xad23 rows agree)
    ///   unknownDword2     0
    ///   itemCount         2
    ///   unknownQword1     0x3000000000000318   (the row own guid again)
    ///   unknownDword1     0
    /// </code>
    /// <para>
    /// All 38 of the reference's rows are ACCOUNT_ITEM_IDs, on 38 consecutive guids, with itemCount 2 (one row
    /// - 1443 - carries 0). We announce OUR ACCOUNT_ITEM_IDs the same way, from the same list
    /// <see cref="OwnedRows"/> already builds, so ownership can never disagree between the two
    /// packets.
    /// </para>
    /// <para>
    /// <b>Honest status: UNPROVEN that this is what clears the message.</b> The string id is not
    /// referenced in any decompiled artifact under <c>research/</c>, so nothing proves which
    /// state the UI reads. What IS proven is that this is the only account-item packet the
    /// click-proven server sends and we did not. If the message survives, the second lever is
    /// <see cref="AnnounceEscrowState"/> below - one const, one re-click.
    /// </para>
    /// </summary>
    internal const bool SendEscrowAccountItemManager = true;

    /// <summary>
    /// ROUND 23 off-switch, default <b>OFF</b> and deliberately so.
    /// <c>Items.AccountItemManagerStateChanged</c> (<c>0xad 0x18</c>) declares
    /// <c>escrowEnabled / escrowServerConnected / escrowAccountLoadSucceeded /
    /// escrowAccountAllowTrading</c> (<c>ClientProtocol_1087/items.ts:0xad18</c>) - four flags
    /// whose names are precisely "is the account-item service available".
    ///
    /// <para>
    /// It is OFF because <b>the reference implementation's never sends it</b> (zero in seven sessions) and law 1 says
    /// do not invent a packet the reference does not send. It is WRITTEN because it is the exact
    /// second lever if <see cref="SendEscrowAccountItemManager"/> alone does not clear the
    /// message: flip this one const, rebuild, re-click. One variable per run.
    /// </para>
    /// </summary>
    internal const bool AnnounceEscrowState = false;

    /// <summary>The itemCount the reference implementation's puts on every escrow row but one.</summary>
    private const int EscrowItemCount = 2;

    /// <summary>Guid base for the escrow rows. the reference's are 0x3000000000000318 upward - one
    /// contiguous run - so ours are one contiguous run in this server own guid space.</summary>
    private const ulong EscrowGuidBase = GuidBase | 0x0400000000000000UL;

    /// <summary>
    /// <c>Items.SetEscrowAccountItemManager</c> (<c>0xad 0x14</c>) - 40 bytes per row, in the
    /// capture order and with the capture field values. See
    /// <see cref="SendEscrowAccountItemManager"/> for why it exists and what is proven about it.
    /// </summary>
    public static byte[] BuildEscrow()
    {
        var w = new PacketWriter(2048);
        w.WriteUInt8(0xad);
        w.WriteUInt8(0x14);

        // The ACCOUNT_ITEM_ID half of the ownership list, and only that half: every one of the
        // reference implementation 38 rows is an ACCOUNT_ITEM_ID, none is a wearable id.
        var accountItemIds = new List<uint>();
        var seen = new HashSet<uint>();

        foreach (OwnedRow row in OwnedRows())
        {
            if (row.Guid >= ConversionGuidBase && seen.Add(row.ItemDefinitionId))
            {
                accountItemIds.Add(row.ItemDefinitionId);
            }
        }

        w.WriteUInt32((uint)accountItemIds.Count);      // escrowAccountItems count

        ulong guid = EscrowGuidBase;
        foreach (uint accountItemId in accountItemIds)
        {
            guid++;

            w.WriteUInt64(guid);                        // itemId
            w.WriteUInt64(guid);                        // itemData.itemId
            w.WriteUInt32(accountItemId);               // itemData.itemDefinitionId
            w.WriteInt32(0);                            // itemData.unknownDword2
            w.WriteInt32(EscrowItemCount);              // itemData.itemCount
            w.WriteUInt64(guid);                        // unknownQword1 - the reference's is the row own guid
            w.WriteUInt32(0);                           // unknownDword1
        }

        byte[] packet = w.ToArray();

        Console.WriteLine(
            $"[SKIN] SetEscrowAccountItemManager 0xad14: {accountItemIds.Count:N0} escrow row(s) "
                + $"of 40 bytes, {packet.Length:N0} bytes - the packet the reference implementation's click-proven "
                + "server sends once per session and this one never has; the wardrobe "
                + "\"Account items are not currently available.\" line is the account-item "
                + "manager, not the grids");

        return packet;
    }

    /// <summary>
    /// <c>Items.AccountItemManagerStateChanged</c> (<c>0xad 0x18</c>) - four u32 flags. OFF by
    /// default; see <see cref="AnnounceEscrowState"/>.
    /// </summary>
    public static byte[] BuildEscrowState()
    {
        var w = new PacketWriter(16);
        w.WriteUInt8(0xad);
        w.WriteUInt8(0x18);
        w.WriteUInt32(1);                               // escrowEnabled
        w.WriteUInt32(1);                               // escrowServerConnected
        w.WriteUInt32(1);                               // escrowAccountLoadSucceeded
        w.WriteUInt32(0);                               // escrowAccountAllowTrading - no trading
        return w.ToArray();
    }

    /// <summary>
    /// Boot self-check for the escrow row shape: the reference implementation's FIRST row, rebuilt field by field
    /// from the captured values, must be the 40 bytes the reference wire carries.
    /// </summary>
    public static void EscrowSelfCheck()
    {
        var w = new PacketWriter(64);
        w.WriteUInt64(0x3000000000000318UL);
        w.WriteUInt64(0x3000000000000318UL);
        w.WriteUInt32(3699);
        w.WriteInt32(0);
        w.WriteInt32(2);
        w.WriteUInt64(0x3000000000000318UL);
        w.WriteUInt32(0);

        const string captured =
            "18030000000000301803000000000030730e0000000000000200000018030000000000300000"
            + "0000";

        string built = Convert.ToHexString(w.ToArray()).ToLowerInvariant();

        Console.WriteLine(
            $"[SKIN] escrow row self-check: {(built == captured ? "OK" : "FAILED")} - 40 bytes, "
                + "the reference implementation's first 0xad14 row (game_clean.pcapng udp/1119:52748 pkt 49, "
                + "1,526 B = 2 + 4 + 38 x 40)"
                + (built == captured ? string.Empty : $" - built {built}, capture {captured}"));
    }

    public static byte[] Build()
    {
        var w = new PacketWriter(512);
        w.WriteUInt8(0xad);
        w.WriteUInt8(0x10);

        List<OwnedRow> rows = OwnedRows();

        w.WriteUInt32((uint)rows.Count);        // items_count
        foreach ((ulong itemId, uint definitionId) in rows)
        {
            w.WriteUInt64(itemId);              // item_id
            w.WriteUInt64(itemId);              // item_data_item_id
            w.WriteUInt32(definitionId);        // item_data_item_definition_id
            w.WriteInt32(0);                    // item_data_unk_dword_2
            w.WriteInt32(1);                    // item_data_item_count — MUST be > 0; the
                                                // ownership hash reads owned as itemCount > 0
        }

        // unknownArray2 / unknownArray3 — BOTH EMPTY, and that is now a decision rather than an
        // assumption.
        //
        // The note this replaces, kept because its reasoning was sound and its conclusion was
        // still wrong: "It has been sent empty since this packet was written, on the assumption
        // that the first array was the ownership list and this was optional. That assumption is
        // now suspect: a full wardrobe was granted through the first array and every item still
        // displayed as LOCKED. Two lists over the same items, one of them populated and one
        // empty, is exactly the shape of 'owned' versus 'unlocked' — so this is the cheapest
        // thing to vary before going to the entitlement packets."
        //
        // It WAS cheap to vary, and varying it did not unlock anything (2026-08-15 click-test:
        // 605 items in both arrays, every tile still locked). Two independent reasons to put it
        // back at zero and leave it there:
        //
        //   * THE REFERENCE SENDS BOTH EMPTY. Its payload sets only `accountItems.items`
        //     (zoneserver.ts:2693), so the schema's other two arrays default to []. Its wardrobe
        //     is the one that has been click-proven to unlock, so a populated array here is a
        //     divergence from the only known-good configuration and buys nothing.
        //   * THE DECOMPILE PUTS OWNERSHIP IN THE FIRST ARRAY ONLY. The ownership hash at
        //     acctMgr+0xf250 is populated from the `items` array, keyed by itemDefinitionId and
        //     owned iff itemCount > 0 (accountitems_lock_gate_and_conversions_20260814.c
        //     FINDING 2), and the artifact's own byte count for a working-shaped packet is
        //     "2 + 4 + 16*28 + 4 + 4" — i.e. two four-byte zero counts where these arrays go.
        //     There is no second ownership list to populate.
        //
        // It also removes 9,680 bytes from a packet that has to cross a link this project has
        // just had to add flow control to.
        w.WriteUInt32(0);                       // unk_array_2_count
        w.WriteUInt32(0);                       // unk_array_3_count

        byte[] packet = w.ToArray();

        int wearables = rows.Count(r => r.Guid < ConversionGuidBase);

        Console.WriteLine(
            $"[SKIN] SetAccountItemManager 0xad10: {rows.Count} owned rows "
                + $"({wearables} wearable ids + {rows.Count - wearables} ACCOUNT_ITEM_IDs — the "
                + $"ownership hash is keyed by whichever id space the tile hands the gate), "
                + $"{packet.Length:N0} bytes");

        return packet;
    }
}
