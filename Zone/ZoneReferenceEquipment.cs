using LoginServer.Data;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// <b>ROUND 25 — THE REFERENCE REPLAY.</b> The 19:36 oracle session's own apparel packets, rebuilt
/// through THIS server's writers and compared byte for byte.
///
/// <para>
/// the reference implementation's capture could only ever prove one outfit on one FEMALE character. The reference
/// session (<c>research/refsessions\20260821-193623\packets.log</c>) is a MALE character
/// wearing twelve slots, changing weapons 60 times, over eight minutes on this exact client — and
/// the user says its skins looked right. Every byte below was cut out of that log; nothing here is
/// derived, inferred or hand-written.
/// </para>
/// <para>
/// What it proves, and it is the whole round in one check: our <see cref="ZoneCharacterEquipment"/>
/// writers, fed the reference's own inputs, produce the reference's own bytes — INCLUDING the
/// twelve shader-parameter groups, which come out of the table THIS server transmits rather than
/// out of the log. The one item in that outfit with four appearance rows (2889, the hoodie) only
/// reaches the reference's two-row array through <see cref="ZoneCharacterEquipment.WireOf"/>'s hood
/// branch, so a byte-identical 0x9501 IS the proof that the branch is right.
/// </para>
/// </summary>
internal static class ZoneReferenceEquipment
{
    /// <summary>The reference's character id in that session — <c>0x61ab30b4a7b9fc6c</c>.</summary>
    internal const ulong Character = 0x61ab30b4a7b9fc6cUL;

    /// <summary>
    /// <c>Equipment.SetCharacterEquipment</c>, 1,568 bytes, packets.log lines 189 / 199 / 292
    /// (identical), profile 5, twelve slots, trailing bool 1.
    /// </summary>
    internal const string FullEquipment =
        "9501050000006cfcb9a7b430ab61000000000700000044656661756c7401000000230c000000010000000100"
            + "0000296d2800000000300700000044656661756c74010000002302000000020000002e6d2800000000300700"
            + "000044656661756c74010000002303000000030000002a6d2800000000300700000044656661756c74010000"
            + "002304000000040000002d6d2800000000300700000044656661756c74010000002305000000050000002c6d"
            + "2800000000300700000044656661756c74010000002307000000070000003b39240000000030070000004465"
            + "6661756c7401000000230a0000000a0000002b6d2800000000300700000044656661756c7401000000231c00"
            + "00001c0000002f6d2800000000300700000044656661756c7401000000231d0000001d000000306d28000000"
            + "00300700000044656661756c7401000000234c0000004c0000005ff82300000000300700000044656661756c"
            + "7401000000234d0000004d0000006bf82300000000300700000044656661756c740100000023640000006400"
            + "0000316d2800000000300700000044656661756c7401000000230c000000300000005375727669766f724d61"
            + "6c655f486561645f48656c6d65745f4d6f746f726379636c655f54696e7461626c652e616472070000004465"
            + "6661756c740700000044656661756c7401000000230000000000000000000000000100000000000000020000"
            + "009b0400009c040000003f0000005375727669766f724d616c655f48616e64735f476c6f7665735f46696e67"
            + "65726c6573735f53746974636865644c6561746865725f5553466c61672e6164720e000000616d6572696361"
            + "6e676c6f7665730700000044656661756c740100000023000000000000000000000000020000000000000000"
            + "00000000220000005375727669766f724d616c655f43686573745f486f6f6469655f446f776e2e6164720700"
            + "000044656661756c740700000044656661756c74010000002300000000000000000000000003000000000000"
            + "0002000000310600003206000000230000005375727669766f724d616c655f4c6567735f50616e74735f5761"
            + "726d7570732e6164720700000044656661756c740700000044656661756c7401000000230000000000000000"
            + "00000000040000000000000002000000430600004406000000260000005375727669766f724d616c655f4665"
            + "65745f436f6e766579735f54696e7461626c652e6164720700000044656661756c740700000044656661756c"
            + "740100000023000000000000000000000000050000000000000002000000ab040000ac040000001000000057"
            + "6561706f6e5f456d7074792e616472000000000700000044656661756c740100000023000000000000000000"
            + "00000007000000000000000000000000270000005375727669766f724d616c655f4261636b5f4261636b7061"
            + "636b5f4d696c69746172792e6164720700000044656661756c740700000044656661756c7401000000230000"
            + "000000000000000000000a00000000000000020000005001000051010000001d0000005375727669766f724d"
            + "616c655f466163655f42616e64616e612e6164720700000044656661756c740700000044656661756c740100"
            + "0000230000000000000000000000001c00000000000000020000001302000014020000002400000053757276"
            + "69766f724d616c655f457965735f476c61737365735f4275674579652e6164720700000044656661756c7407"
            + "00000044656661756c7401000000230000000000000000000000001d00000000000000020000002502000026"
            + "0200000012000000576561706f6e5f414b34375f33502e616472000000000700000044656661756c74010000"
            + "00230000000000000000000000004c000000000000000200000061000000620000000011000000576561706f"
            + "6e5f4d32345f33502e616472000000000700000044656661756c740100000023000000000000000000000000"
            + "4d000000000000000000000000260000005375727669766f724d616c655f41726d6f725f4b65766c61725f4d"
            + "696c69746172792e6164720700000044656661756c740700000044656661756c740100000023000000000000"
            + "0000000000006400000000000000020000005b0000005c0000000001";

    /// <summary>
    /// The reference's twelve dressed slots, decoded out of <see cref="FullEquipment"/> by hand and
    /// re-stated as the inputs THIS server would hold for the same character.
    ///
    /// <para>
    /// <c>AppearanceItemId</c> is the item id whose <c>ITEM_APPEARANCE_DEFINITIONS</c> rows the
    /// reference's own <c>SHADER_PARAMETER_GROUP</c> came from — read out of the table it sent in
    /// the same session, not out of the packet. Gloves, <c>Weapon_Empty</c> and the M24 carry 0
    /// because the reference sent them an EMPTY group, which our resolver also produces for an item
    /// the transmitted table has no row for.
    /// </para>
    /// <para>
    /// The chest carries the <b>hood-UP spelling</b> <c>SurvivorMale_Chest_Hoodie_Up.adr</c>, which
    /// is what the reference's own <c>_equipment[3].modelName</c> holds: its wire says
    /// <c>…Hoodie_Down.adr</c> only because <c>pGetAttachmentSlot</c> flips the token on the way
    /// out. Ours flips it in <see cref="ZoneCharacterEquipment.WireOf"/>, so this row is the input,
    /// not the output.
    /// </para>
    /// </summary>
    internal static EquipmentAttachment[] Outfit() =>
    [
        new(1, 0, 3545, "SurvivorMale_Head_Helmet_Motorcycle_Tintable.adr",
            "Default", 0x3000000000286d29UL),
        new(2, 0, 0, "SurvivorMale_Hands_Gloves_Fingerless_StitchedLeather_USFlag.adr",
            "americangloves", 0x3000000000286d2eUL),
        new(3, 0, 2889, "SurvivorMale_Chest_Hoodie_Up.adr",
            "Default", 0x3000000000286d2aUL),
        new(4, 0, 3875, "SurvivorMale_Legs_Pants_Warmups.adr",
            "Default", 0x3000000000286d2dUL),
        new(5, 0, 3574, "SurvivorMale_Feet_Conveys_Tintable.adr",
            "Default", 0x3000000000286d2cUL),
        new(7, 0, 0, "Weapon_Empty.adr", "Default", 0x300000000024393bUL),
        new(10, 0, 2778, "SurvivorMale_Back_Backpack_Military.adr",
            "Default", 0x3000000000286d2bUL),
        new(28, 0, 2261, "SurvivorMale_Face_Bandana.adr", "Default", 0x3000000000286d2fUL),
        new(29, 0, 2253, "SurvivorMale_Eyes_Glasses_BugEye.adr", "Default", 0x3000000000286d30UL),
        new(76, 0, 2229, "Weapon_AK47_3P.adr", "Default", 0x300000000023f85fUL),
        new(77, 0, 0, "Weapon_M24_3P.adr", "Default", 0x300000000023f86bUL),
        new(100, 0, 2477, "SurvivorMale_Armor_Kevlar_Military.adr",
            "Default", 0x3000000000286d31UL),
    ];

    /// <summary>
    /// The fourteen DISTINCT <c>Equipment.SetCharacterEquipmentSlot</c> shapes of the session's
    /// sixty, with the packets.log line each was cut from. Every one is profile 3, tint "Default",
    /// decal "#".
    /// </summary>
    internal static (string Where, EquipmentAttachment Attachment, string Hex)[] Slots() =>
    [
        ("L411 AK47 in hand",
            new(7, 0, 2229, "Weapon_AK47_3P.adr", "Default", 0x300000000023f85fUL),
            "9502030000006cfcb9a7b430ab6107000000070000005ff82300000000300700000044656661756c74010000"
                + "002312000000576561706f6e5f414b34375f33502e6164720700000044656661756c74070000004465666175"
                + "6c740100000023000000000000000000000000070000000000000002000000610000006200000000"),
        ("L1692 M24 in hand",
            new(7, 0, 0, "Weapon_M24_3P.adr", "Default", 0x300000000023f86bUL),
            "9502030000006cfcb9a7b430ab6107000000070000006bf82300000000300700000044656661756c74010000"
                + "002311000000576561706f6e5f4d32345f33502e6164720700000044656661756c740700000044656661756c"
                + "74010000002300000000000000000000000007000000000000000000000000"),
        ("L1698 AK47 stowed in slot 76",
            new(76, 0, 2229, "Weapon_AK47_3P.adr", "Default", 0x300000000023f85fUL),
            "9502030000006cfcb9a7b430ab614c0000004c0000005ff82300000000300700000044656661756c74010000"
                + "002312000000576561706f6e5f414b34375f33502e6164720700000044656661756c74070000004465666175"
                + "6c7401000000230000000000000000000000004c0000000000000002000000610000006200000000"),
        ("L1954 M24 stowed in slot 76",
            new(76, 0, 0, "Weapon_M24_3P.adr", "Default", 0x300000000023f86bUL),
            "9502030000006cfcb9a7b430ab614c0000004c0000006bf82300000000300700000044656661756c74010000"
                + "002311000000576561706f6e5f4d32345f33502e6164720700000044656661756c740700000044656661756c"
                + "7401000000230000000000000000000000004c000000000000000000000000"),
        ("L2095 empty hands",
            new(7, 0, 0, "Weapon_Empty.adr", "Default", 0x300000000024393bUL),
            "9502030000006cfcb9a7b430ab6107000000070000003b392400000000300700000044656661756c74010000"
                + "002310000000576561706f6e5f456d7074792e6164720700000044656661756c740700000044656661756c74"
                + "010000002300000000000000000000000007000000000000000000000000"),
        ("L2101 AK47 stowed in slot 77",
            new(77, 0, 2229, "Weapon_AK47_3P.adr", "Default", 0x300000000023f85fUL),
            "9502030000006cfcb9a7b430ab614d0000004d0000005ff82300000000300700000044656661756c74010000"
                + "002312000000576561706f6e5f414b34375f33502e6164720700000044656661756c74070000004465666175"
                + "6c7401000000230000000000000000000000004d0000000000000002000000610000006200000000"),
        ("L3024 Kevlar Basic Velcro armour",
            new(100, 0, 2271, "SurvivorMale_Armor_Kevlar_Basic_Velcro.adr",
                "Default", 0x30000000002850d8UL),
            "9502030000006cfcb9a7b430ab616400000064000000d8502800000000300700000044656661756c74010000"
                + "00232a0000005375727669766f724d616c655f41726d6f725f4b65766c61725f42617369635f56656c63726f"
                + "2e6164720700000044656661756c740700000044656661756c74010000002300000000000000000000000064"
                + "0000000000000002000000580100005901000000"),
        ("L3471 Military backpack with a REAL textureAlias",
            new(10, 0, 2121, "SurvivorMale_Back_Backpack_Military.adr",
                "Military_CamoGreen", 0x3000000000283b56UL),
            "9502030000006cfcb9a7b430ab610a0000000a000000563b2800000000300700000044656661756c74010000"
                + "0023270000005375727669766f724d616c655f4261636b5f4261636b7061636b5f4d696c69746172792e6164"
                + "72120000004d696c69746172795f43616d6f477265656e0700000044656661756c7401000000230000000000"
                + "000000000000000a0000000000000002000000480100004901000000"),
        ("L5669 M24 stowed in slot 77",
            new(77, 0, 0, "Weapon_M24_3P.adr", "Default", 0x300000000023f86bUL),
            "9502030000006cfcb9a7b430ab614d0000004d0000006bf82300000000300700000044656661756c74010000"
                + "002311000000576561706f6e5f4d32345f33502e6164720700000044656661756c740700000044656661756c"
                + "7401000000230000000000000000000000004d000000000000000000000000"),
        ("L20340 M16A4 in slot 80",
            new(80, 0, 0, "Weapon_M16A4_3P.adr", "Default", 0x3000000000282b1bUL),
            "9502030000006cfcb9a7b430ab6150000000500000001b2b2800000000300700000044656661756c74010000"
                + "002313000000576561706f6e5f4d313641345f33502e6164720700000044656661756c740700000044656661"
                + "756c74010000002300000000000000000000000050000000000000000000000000"),
        ("L20383 M16A4 in hand",
            new(7, 0, 0, "Weapon_M16A4_3P.adr", "Default", 0x3000000000282b1bUL),
            "9502030000006cfcb9a7b430ab6107000000070000001b2b2800000000300700000044656661756c74010000"
                + "002313000000576561706f6e5f4d313641345f33502e6164720700000044656661756c740700000044656661"
                + "756c74010000002300000000000000000000000007000000000000000000000000"),
        ("L21565 M16A4 stowed in slot 77",
            new(77, 0, 0, "Weapon_M16A4_3P.adr", "Default", 0x3000000000282b1bUL),
            "9502030000006cfcb9a7b430ab614d0000004d0000001b2b2800000000300700000044656661756c74010000"
                + "002313000000576561706f6e5f4d313641345f33502e6164720700000044656661756c740700000044656661"
                + "756c7401000000230000000000000000000000004d000000000000000000000000"),
        ("L22222 M24 in slot 80",
            new(80, 0, 0, "Weapon_M24_3P.adr", "Default", 0x300000000023f86bUL),
            "9502030000006cfcb9a7b430ab6150000000500000006bf82300000000300700000044656661756c74010000"
                + "002311000000576561706f6e5f4d32345f33502e6164720700000044656661756c740700000044656661756c"
                + "74010000002300000000000000000000000050000000000000000000000000"),
        ("L24495 M16A4 stowed in slot 76",
            new(76, 0, 0, "Weapon_M16A4_3P.adr", "Default", 0x3000000000282b1bUL),
            "9502030000006cfcb9a7b430ab614c0000004c0000001b2b2800000000300700000044656661756c74010000"
                + "002313000000576561706f6e5f4d313641345f33502e6164720700000044656661756c740700000044656661"
                + "756c7401000000230000000000000000000000004c000000000000000000000000"),
    ];

    /// <summary>
    /// <c>Equipment.UnsetCharacterEquipmentSlot</c> (<c>0x95 0x03</c>), 22 bytes, three distinct
    /// shapes in the session (slots 76, 77 and 80 — the stow slots, never an apparel slot). Layout:
    /// <c>95 03 | u32 profile_id = 3 | u64 character_id | u32 unknown = 0 | u32 slot_id</c>.
    /// This server has no writer for it yet; it is recorded here so the next round has the bytes.
    /// </summary>
    internal static (uint Slot, string Hex)[] Unsets() =>
    [
        (76, "9503030000006cfcb9a7b430ab61000000004c000000"),
        (77, "9503030000006cfcb9a7b430ab61000000004d000000"),
        (80, "9503030000006cfcb9a7b430ab610000000050000000"),
    ];

    /// <summary>
    /// Rebuild every reference packet above through <see cref="ZoneCharacterEquipment"/> and report
    /// each one as identical or as a named residual. Returns the failures, so the caller can fail
    /// the self-test on anything that is NOT one of the two documented residuals.
    /// </summary>
    internal static List<string> Replay(Action<string, bool, string> check)
    {
        var failures = new List<string>();

        byte[] expected = FromHex(FullEquipment);
        byte[] built = ZoneCharacterEquipment.Build(Character, Outfit(), GenderModels.Male);

        List<string> fields = DiffFull(built, expected);

        // THE ONE KNOWN RESIDUAL, and it is the reference disagreeing with ITSELF rather than with
        // us. Its 0x9501 login dress writes texture_alias "" on the three Weapon_*.adr slots
        // (7, 76, 77) because the slot it stored at login has none; its own 0x9502 for the SAME
        // weapons, sent by the equip path minutes later, writes "Default" - and all fourteen of
        // those rebuild byte-identically here. Our TextureAliasFloor writes "Default" on both
        // paths, so we match its equip path and cost 3 x 7 = 21 bytes against its login path.
        string[] allowed =
        [
            "slot 7 texture_alias \"Default\" vs \"\"",
            "slot 76 texture_alias \"Default\" vs \"\"",
            "slot 77 texture_alias \"Default\" vs \"\"",
        ];

        var unexplained = fields.FindAll(f => Array.IndexOf(allowed, f) < 0);

        check(
            "the reference's 12-slot 1,568-byte Equipment.SetCharacterEquipment rebuilds",
            unexplained.Count == 0,
            fields.Count == 0
                ? $"{built.Length} bytes, byte-identical"
                : $"{built.Length} B vs {expected.Length} B; {12 - fields.Count} of 12 attachments "
                    + $"identical in every field; residual: {string.Join(", ", fields)}"
                    + (unexplained.Count == 0
                        ? " - the reference's own 0x9502 writes \"Default\" there too"
                        : " - UNEXPLAINED"));

        if (unexplained.Count > 0)
        {
            failures.Add("the reference 0x9501 did not rebuild");
        }

        int identical = 0;
        var slotResiduals = new List<string>();
        foreach ((string where, EquipmentAttachment attachment, string hex) in Slots())
        {
            byte[] want = FromHex(hex);
            byte[] got = ZoneCharacterEquipment.SetSlot(
                Character, attachment.ItemGuid, attachment, GenderModels.Male);

            if (got.AsSpan().SequenceEqual(want))
            {
                identical++;
            }
            else
            {
                slotResiduals.Add($"{where}: {got.Length} B vs {want.Length} B - {Residual(got, want)}");
            }
        }

        check(
            "all 14 distinct reference Equipment.SetCharacterEquipmentSlot shapes rebuild",
            slotResiduals.Count == 0,
            slotResiduals.Count == 0
                ? $"{identical} of {Slots().Length} byte-identical"
                : $"{identical} identical; residuals: {string.Join("; ", slotResiduals)}");

        if (slotResiduals.Count > 0)
        {
            failures.Add("a reference 0x9502 did not rebuild");
        }

        // ROUND 27 - the 0x9503 writer, against all three shapes the reference actually sent.
        var unsetResiduals = new List<string>();
        int unsetIdentical = 0;
        foreach ((uint slot, string hex) in Unsets())
        {
            byte[] want = FromHex(hex);
            byte[] got = ZoneCharacterEquipment.UnsetSlot(Character, slot);

            if (got.AsSpan().SequenceEqual(want))
            {
                unsetIdentical++;
            }
            else
            {
                unsetResiduals.Add(
                    $"slot {slot}: {got.Length} B vs {want.Length} B - {Residual(got, want)}");
            }
        }

        check(
            "all 3 distinct reference Equipment.UnsetCharacterEquipmentSlot packets rebuild",
            unsetResiduals.Count == 0,
            unsetResiduals.Count == 0
                ? $"{unsetIdentical} of 3 byte-identical, 22 B each (slots 76 / 77 / 80)"
                : string.Join("; ", unsetResiduals));

        if (unsetResiduals.Count > 0)
        {
            failures.Add("the 0x9503 writer does not reproduce the reference");
        }

        // The hood branch, stated as its own assertion so a regression names itself rather than
        // showing up as an opaque byte offset in the packet above.
        (string model, _, uint[] group) = ZoneCharacterEquipment.WireOf(
            new EquipmentAttachment(3, 0, 2889, "SurvivorMale_Chest_Hoodie_Up.adr"),
            GenderModels.Male);

        uint[] all = ZoneDynamicAppearance.ShaderGroupsByItem.TryGetValue(2889, out uint[]? rows)
            ? rows
            : [];

        check(
            "the hooded chest 2889 goes out as the reference's TWO rows, not our four",
            group.Length == 2 && group[0] == 1585 && group[1] == 1586,
            $"table has [{string.Join(",", all)}], wire carries [{string.Join(",", group)}] "
                + "(reference: [1585,1586])");

        check(
            "and its model_name carries the reference's flipped hood token",
            model == "SurvivorMale_Chest_Hoodie_Down.adr",
            $"\"{model}\" (reference: \"SurvivorMale_Chest_Hoodie_Down.adr\")");

        if (group.Length != 2 || model != "SurvivorMale_Chest_Hoodie_Down.adr")
        {
            failures.Add("the hood branch does not reproduce the reference");
        }

        return failures;
    }

    /// <summary>
    /// Decode two <c>Equipment.SetCharacterEquipment</c> packets and name every field that
    /// differs. A length or an offset says nothing useful about a packet with twelve nested
    /// attachments; a field name says exactly what to go and look at.
    /// </summary>
    private static List<string> DiffFull(byte[] ours, byte[] theirs)
    {
        var differences = new List<string>();

        Packet a = Packet.Read(ours);
        Packet b = Packet.Read(theirs);

        void Same(string what, object mine, object reference)
        {
            if (!Equals(mine, reference))
            {
                differences.Add($"{what} {Show(mine)} vs {Show(reference)}");
            }
        }

        Same("profile_id", a.Profile, b.Profile);
        Same("character_id", a.CharacterId, b.CharacterId);
        Same("tint_alias", a.Tint, b.Tint);
        Same("decal_alias", a.Decal, b.Decal);
        Same("slot count", a.Slots.Count, b.Slots.Count);
        Same("attachment count", a.Attachments.Count, b.Attachments.Count);
        Same("trailing bool", a.Trailing, b.Trailing);

        for (int i = 0; i < Math.Min(a.Slots.Count, b.Slots.Count); i++)
        {
            (uint slot, ulong guid, string tint, string decal) = a.Slots[i];
            (uint theirSlot, ulong theirGuid, string theirTint, string theirDecal) = b.Slots[i];
            Same($"slot[{i}] id", slot, theirSlot);
            Same($"slot {slot} guid", guid, theirGuid);
            Same($"slot {slot} slot tint_alias", tint, theirTint);
            Same($"slot {slot} slot decal_alias", decal, theirDecal);
        }

        for (int i = 0; i < Math.Min(a.Attachments.Count, b.Attachments.Count); i++)
        {
            Attachment mine = a.Attachments[i];
            Attachment reference = b.Attachments[i];
            uint slot = reference.Slot;
            Same($"slot {slot} model_name", mine.Model, reference.Model);
            Same($"slot {slot} texture_alias", mine.Texture, reference.Texture);
            Same($"slot {slot} tint_alias", mine.Tint, reference.Tint);
            Same($"slot {slot} decal_alias", mine.Decal, reference.Decal);
            Same($"slot {slot} tint_id", mine.TintId, reference.TintId);
            Same($"slot {slot} composite_effect_id", mine.Composite, reference.Composite);
            Same($"slot {slot} effect_id", mine.Effect, reference.Effect);
            Same($"slot {slot} slot_id", mine.Slot, reference.Slot);
            Same($"slot {slot} unknown_dword", mine.Unknown, reference.Unknown);
            Same(
                $"slot {slot} SHADER_PARAMETER_GROUP",
                string.Join(",", mine.Group),
                string.Join(",", reference.Group));
            Same($"slot {slot} attachment bool", mine.Trailing, reference.Trailing);
        }

        return differences;
    }

    private static string Show(object value) =>
        value is string text ? $"\"{text}\"" : value.ToString() ?? "";

    private readonly record struct Attachment(
        string Model,
        string Texture,
        string Tint,
        string Decal,
        uint TintId,
        uint Composite,
        uint Effect,
        uint Slot,
        uint Unknown,
        uint[] Group,
        byte Trailing);

    private sealed class Packet
    {
        internal uint Profile { get; init; }

        internal ulong CharacterId { get; init; }

        internal string Tint { get; init; } = "";

        internal string Decal { get; init; } = "";

        internal List<(uint Slot, ulong Guid, string Tint, string Decal)> Slots { get; } = [];

        internal List<Attachment> Attachments { get; } = [];

        internal byte Trailing { get; set; }

        internal static Packet Read(byte[] bytes)
        {
            int at = 2;

            uint U32()
            {
                uint value = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(
                    bytes.AsSpan(at));
                at += 4;
                return value;
            }

            ulong U64()
            {
                ulong value = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(
                    bytes.AsSpan(at));
                at += 8;
                return value;
            }

            string Str()
            {
                int length = (int)U32();
                string value = System.Text.Encoding.UTF8.GetString(bytes, at, length);
                at += length;
                return value;
            }

            uint profile = U32();
            ulong characterId = U64();
            U32();                                  // unknown_dword_1
            var packet = new Packet
            {
                Profile = profile,
                CharacterId = characterId,
                Tint = Str(),
                Decal = Str(),
            };

            uint slots = U32();
            for (uint i = 0; i < slots; i++)
            {
                U32();                              // the doubled slot id
                packet.Slots.Add((U32(), U64(), Str(), Str()));
            }

            uint attachments = U32();
            for (uint i = 0; i < attachments; i++)
            {
                string model = Str();
                string texture = Str();
                string tint = Str();
                string decal = Str();
                uint tintId = U32();
                uint composite = U32();
                uint effect = U32();
                uint slot = U32();
                uint unknown = U32();
                uint count = U32();
                uint[] group = new uint[count];
                for (uint g = 0; g < count; g++)
                {
                    group[g] = U32();
                }

                packet.Attachments.Add(
                    new Attachment(
                        model, texture, tint, decal, tintId, composite, effect, slot, unknown,
                        group, bytes[at++]));
            }

            packet.Trailing = bytes[at];
            return packet;
        }
    }

    /// <summary>Where two packets first differ, and what the two bytes are — enough to name a
    /// residual without dumping 1.5 KB of hex into the log.</summary>
    private static string Residual(byte[] got, byte[] want)
    {
        int limit = Math.Min(got.Length, want.Length);
        int at = 0;
        while (at < limit && got[at] == want[at])
        {
            at++;
        }

        return at == limit
            ? $"identical for {limit} bytes, then one is longer"
            : $"first difference at offset {at}: ours 0x{got[at]:x2}, the reference's 0x{want[at]:x2}";
    }

    private static byte[] FromHex(string hex)
    {
        byte[] bytes = new byte[hex.Length / 2];
        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
        }

        return bytes;
    }
}
