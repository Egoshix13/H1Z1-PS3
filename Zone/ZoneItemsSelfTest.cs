using System.Net;
using LoginServer.Data;
using LoginServer.Login;
using LoginServer.Soe;

namespace LoginServer.Zone;

/// <summary>
/// <b>ROUND 33 (r33-items) — the boot self-check.</b> Every assertion in this file is a
/// CAPTURE BYTE from the reference implementation's ADMIN session
/// (<c>out\ingest-admin-20260822-part1\packets_1119_53544.log</c>) or an ORDER this round
/// changed. It runs at every boot, next to the combat and ability self-checks, for the same
/// reason those do: the packets it guards are ones whose failure mode is silence.
/// </summary>
internal static class ZoneItemsSelfTest
{
    private static int _checks;
    private static int _failures;

    internal static void SelfCheck()
    {
        _checks = 0;
        _failures = 0;

        Console.WriteLine();
        Console.WriteLine("--- ROUND 33: items / weapons / stamina ---------------------------------");

        RemoteWeaponResetMatchesCapture();
        StaminaEventMatchesCapture();
        RequestObjectParsesCapturedTransient();

        Console.WriteLine(
            _failures == 0
                ? $"[R33] {_checks} byte check(s), all OK  (the chain-order checks run under "
                    + "--selftest-inventory)"
                : $"[R33] ⚠️ {_failures} of {_checks} byte check(s) FAILED");
    }

    /// <summary>
    /// The chain-ORDER checks. They live behind their own entry point rather than in
    /// <see cref="SelfCheck"/> because they drive the REAL handlers, and the real drop handler
    /// puts a world entity on the ground and touches <c>PlayerRegistry</c> — state every other
    /// instrument in this process would then inherit. Run from <c>--selftest-inventory</c>, where
    /// world mutation is expected, not from the boot path that every dump also walks.
    /// </summary>
    internal static void WireChecks()
    {
        _checks = 0;
        _failures = 0;

        Console.WriteLine();
        Console.WriteLine("--- ROUND 33: drop / shred / loadout chains -----------------------------");

        DropChainOrder();
        ShredChainOrder();
        SelectLoadoutValue();

        Console.WriteLine(
            _failures == 0
                ? $"[R33] {_checks} chain check(s), all OK"
                : $"[R33] ⚠️ {_failures} of {_checks} chain check(s) FAILED");
    }

    private static void Check(bool ok, string what, string detail)
    {
        _checks++;

        if (!ok)
        {
            _failures++;
        }

        Console.WriteLine($"  {(ok ? "✓" : "✗")} {what} — {detail}");
    }

    // =============================================================================================
    //  1. RemoteWeapon.Reset — the reference's own 164 bytes, rebuilt from our own datasheet.
    // =============================================================================================

    /// <summary>
    /// <c>packets_1119_53544.log</c> L… (one of the 19 identical-shape Resets; this is the
    /// binoculars-in-hand form, gameTime <c>0x03db30ef</c>, transient 12967).
    /// </summary>
    private const string CaptureRemoteWeaponReset =
        "8300ef30db0315019dca96000000020000008603000000000030680500000701140000000200000000"
        + "a0000000010000001d000000000000000000000062000000000000300c00000000010c00000001000000"
        + "000f00000000000000000000000200000086030000000000300000ffff0100000000000000000001000000"
        + "000000000000620000000000003000" + "00ffff0100000000000000000001000000000000000000";

    private static void RemoteWeaponResetMatchesCapture()
    {
        // the reference's two weapons, in the reference order: binoculars (weapon definition 1384) in the hand at
        // equipment slot 7, fists (definition 12) stowed at 0. The fire groups and fire-mode ids
        // are NOT transcribed — they are read out of our own shipped Data\weaponDefinitions.json,
        // which is the whole point of the check: if that join drifts, this packet stops matching
        // the reference's bytes and the boot log says so.
        IReadOnlyList<uint> binocularModes = ZoneWeaponDefinitions.FireModeIdsFor(20);
        IReadOnlyList<uint> fistModes = ZoneWeaponDefinitions.FireModeIdsFor(12);

        Check(
            binocularModes.Count == 2 && binocularModes[0] == 160 && binocularModes[1] == 29,
            "FIRE_GROUP 20's fire modes are the reference's [160, 29]",
            binocularModes.Count == 0
                ? "the shipped weaponDefinitions.json has no FIRE_GROUP_DEFINITIONS row 20"
                : $"[{string.Join(", ", binocularModes)}]");

        Check(
            fistModes.Count == 1 && fistModes[0] == 15,
            "FIRE_GROUP 12's fire modes are the reference's [15]",
            $"[{string.Join(", ", fistModes)}]");

        byte[] rebuilt = ZoneCombatWire.RemoteWeaponReset(
            0x03db30efU,
            12967,
            [
                (0x3000000000000386UL, 1384, 7, 20, binocularModes),
                (0x3000000000000062UL, 12, 0, 12, fistModes),
            ]);

        byte[] expected = Convert.FromHexString(CaptureRemoteWeaponReset);

        Check(
            rebuilt.Length == expected.Length,
            "RemoteWeapon.Reset is the reference's 164 bytes",
            $"{rebuilt.Length} B, the reference's {expected.Length} B");

        int firstDiff = -1;

        for (int i = 0; i < Math.Min(rebuilt.Length, expected.Length); i++)
        {
            if (rebuilt[i] != expected[i])
            {
                firstDiff = i;
                break;
            }
        }

        Check(
            firstDiff < 0 && rebuilt.Length == expected.Length,
            "RemoteWeapon.Reset is byte-identical to the reference's L3156 group",
            firstDiff < 0
                ? "all 164 bytes match"
                : $"first difference at offset {firstDiff}: ours 0x{rebuilt[firstDiff]:x2}, "
                    + $"the reference's 0x{expected[firstDiff]:x2}");
    }

    // =============================================================================================
    //  2. Stamina ResourceEvent — the reference's 82 bytes, trailing bool included.
    // =============================================================================================

    /// <summary>One of the reference's 99 stamina events: character <c>0x894a87fa932e3ad6</c>, resource
    /// (6, 6), value 600, gameTime 0, and a trailing <c>01</c>.</summary>
    private const string CaptureStaminaEvent =
        "8e000000000003d63a2e93fa874a890600000006000000580200000000000000000000000000000000"
        + "0000000000000000000000000000000000000000000000000000000000000000000000000000000001";

    private static void StaminaEventMatchesCapture()
    {
        byte[] rebuilt = ZoneCombatWire.ResourceEventUpdate(
            0, 0x894a87fa932e3ad6UL, ZoneStamina.ResourceId, ZoneStamina.ResourceType, 600);

        byte[] expected = Convert.FromHexString(CaptureStaminaEvent);

        Check(
            rebuilt.Length == 82 && expected.Length == 82,
            "ResourceEvent is 82 bytes",
            $"{rebuilt.Length} B");

        Check(
            rebuilt.AsSpan().SequenceEqual(expected),
            "the stamina ResourceEvent is byte-identical to the reference's",
            rebuilt.Length == expected.Length && rebuilt[^1] != expected[^1]
                ? $"trailing bool ours {rebuilt[^1]} the reference's {expected[^1]} — see "
                    + "ZoneCombatWire.ResourceEventTrailingBool"
                : "all 82 bytes match");

        // ROUND 35 - USER RULING (a) REPLACES ROUND 33'S THIRD ASSERTION. "the reference's 600 / 588 / 576"
        // was a statement about what we SEND; from this round we send none of it, so asserting the
        // ceiling and step would be asserting a model that is switched off. The writer above is
        // still checked byte-for-byte because ZoneCombatWire.ResourceEventUpdate is shared with
        // health, bleeding and the vehicle fuel row - it must stay the reference shape whether or not
        // stamina rides it. What the RULING needs asserted is that nothing rides it, and that the
        // declared value can never fall under the client's low-stamina threshold; both live in
        // ZoneStamina.SelfCheck so a bisect that turns the reference's model back on gets the reference's assertions back.
        _checks++;

        int staminaFailures = ZoneStamina.SelfCheck();

        if (staminaFailures != 0)
        {
            _failures++;
        }

        Console.WriteLine(
            $"  {(staminaFailures == 0 ? "\u2713" : "\u2717")} the 2017 stamina ruling holds "
                + $"(NoStamina2017={ZoneStamina.NoStamina2017}, "
                + $"StaminaResourceEvents={ZoneStamina.StaminaResourceEvents}, "
                + $"{ZoneStamina.EventsSent} event(s) sent) - {staminaFailures} failed check(s)");
    }

    // =============================================================================================
    //  3. RequestObject — the reference's 11 bytes parse to a transient id he had been sent.
    // =============================================================================================

    private static void RequestObjectParsesCapturedTransient()
    {
        // L1755, verbatim: e1 00 00 00 00 00 00 00 00 9d ca.
        byte[] captured = Convert.FromHexString("e100000000000000009dca");

        uint? parsed = ZoneRequestObject.ParseTransientId(captured);

        Check(
            parsed == 12967,
            "0xe1 RequestObject's packed transient decodes to the reference's 12,967",
            parsed is null ? "did not parse" : $"{parsed}");

        // The other six transients the reference's client asked about, all from the same three bursts.
        (string Hex, uint Expected)[] rest =
        [
            ("e100000000000000008dca", 12963),
            ("e10000000000000000b1ca", 12972),
            ("e10000000000000000a9ca", 12970),
            ("e1000000000000000085ca", 12961),
            ("e1000000000000000095ca", 12965),
            ("e10000000000000000b5ca", 12973),
        ];

        int ok = 0;

        foreach ((string hex, uint expected) in rest)
        {
            if (ZoneRequestObject.ParseTransientId(Convert.FromHexString(hex)) == expected)
            {
                ok++;
            }
        }

        Check(
            ok == rest.Length,
            "all seven distinct transients in the reference's 17 RequestObjects decode",
            $"{ok + 1}/7");

        Check(
            !ZoneRequestObject.AnswerRequestObjectForPlayers,
            "a RequestObject naming a PLAYER is answered with silence, as the reference server does",
            $"AnswerRequestObjectForPlayers={ZoneRequestObject.AnswerRequestObjectForPlayers}, "
                + $"AnswerRequestObject={ZoneRequestObject.AnswerRequestObject} (ground loot only)");
    }

    // =============================================================================================
    //  4. The drop chain — the order, which is the "cannot drop the last gun" fix.
    // =============================================================================================

    private static void DropChainOrder()
    {
        ZoneSession session = FakeSession(33_242, 0x00c0ffee00000033UL, "r33drop");
        session.WorldReleased = true;
        session.ClientIsReadyCount = 2;

        ZoneInventory.InitializeContainers(session);

        // A rifle, equipped, drawn — i.e. the LAST gun: the only weapon, so it is in the hand.
        if (!ZoneInventory.TryGrant(session, 68, 1, out _))
        {
            Check(false, "the drop-chain probe could arm itself", "TryGrant(68) refused");
            return;
        }

        InventoryItem? rifle =
            ZoneInventory.AllItems(session).FirstOrDefault(i => i.ItemDefinitionId == 68);

        if (rifle is null)
        {
            Check(false, "the drop-chain probe could arm itself", "no rifle after the grant");
            return;
        }

        ZoneInventoryActions.TryEquip(session, rifle.Guid, 0, out _);

        List<byte[]> burst = ZoneLoot.Drop(session, rifle.Guid, 1);

        int At(byte a, byte b) => burst.FindIndex(p => p.Length >= 2 && p[0] == a && p[1] == b);

        int itemDelete = At(0x11, 0x04);
        int loadout = At(0x87, 0x04);
        int manager = At(0xa1, 0x05);
        int unset = At(0x95, 0x03);
        int lightweight = burst.FindIndex(p => p.Length >= 1 && p[0] == 0xd7);
        int notification = At(0x0f, 0x4a);

        Check(
            itemDelete >= 0 && loadout >= 0 && manager >= 0 && unset >= 0
                && lightweight >= 0 && notification >= 0,
            "the drop of the LAST gun carries all six of the captured packets",
            $"ItemDelete #{itemDelete}, SetLoadoutSlots #{loadout}, AbilityManager #{manager}, "
                + $"UnsetEquipmentSlot #{unset}, AddLightweightNpc #{lightweight}, "
                + $"DroppedItemNotification #{notification} of {burst.Count}");

        Check(
            itemDelete < loadout && loadout < manager && manager < unset
                && unset < lightweight && lightweight < notification,
            "and in the reference order: 11 04 -> 87 04 -> a1 05 -> 95 03 -> d7 -> 0f 4a",
            $"indices {itemDelete} < {loadout} < {manager} < {unset} < {lightweight} "
                + $"< {notification} (the reference's L5280-5288, all at +23,968-23,977 ms)");

        Check(
            !session.Outfit.Any(a => a.ItemDefinitionId == 68),
            "the dropped gun's attachment is off the character",
            $"{session.Outfit.Count} attachment(s) left, none of them the rifle");
    }

    // =============================================================================================
    //  5. The shred chain — the reference's 1,000 ms bar, then the chain, and no toast.
    // =============================================================================================

    private static void ShredChainOrder()
    {
        ZoneSession session = FakeSession(33_243, 0x00c0ffee00000034UL, "r33shred");
        session.WorldReleased = true;
        session.ClientIsReadyCount = 2;

        ZoneInventory.InitializeContainers(session);

        // A helmet: shreddable (option 6 is on its use-option group) and not a weapon, so the
        // probe does not depend on the combat model.
        const uint Helmet = 2170;

        if (!ZoneInventory.TryGrant(session, Helmet, 1, out _))
        {
            Check(false, "the shred probe could arm itself", "TryGrant(2170) refused");
            return;
        }

        InventoryItem? helmet =
            ZoneInventory.AllItems(session).FirstOrDefault(i => i.ItemDefinitionId == Helmet);

        if (helmet is null)
        {
            Check(false, "the shred probe could arm itself", "no helmet after the grant");
            return;
        }

        List<byte[]> immediate = ZoneItemUse.Salvage(session, helmet.Guid, 6);

        // ROUND 37 — the shred request now opens the CAST BAR immediately, then stays silent until
        // the pump completes it. Rounds 33-36 sent NOTHING here on the assumption the client drew
        // its own bar from BUSY_MSEC; the reference implementation's capture disproves that — the reference's shred answers +39
        // ms later with a CharacterState.InteractionStart (d0 02) carrying the busy duration, the
        // same packet the reference's bandage sends, and THAT is the centre-screen timer. So the one packet
        // the request emits is exactly that d0 02 (67 B, duration@10 = 1,000). See ShredShowsCastBar.
        bool castBarOnly =
            ZoneItemUse.ShredShowsCastBar
                ? immediate.Count == 1
                    && immediate[0] is [0xd0, 0x02, ..] && immediate[0].Length == 67
                    && BitConverter.ToUInt32(immediate[0], 10) == 1000
                : immediate.Count == 0;

        Check(
            castBarOnly && ZoneItemUse.IsShredding(session),
            "a shred opens with ONLY the d0 02 cast bar (duration 1,000) while the client's bar "
                + "runs, then nothing until the pump completes it (ShredShowsCastBar)",
            $"{immediate.Count} packet(s) immediately; the reference's shred answered at +39 ms with the "
                + "cast-bar d0 02, then the chain at +1,032 ms");

        List<byte[]> finished = ZoneItemUse.CompleteShredNow(session);

        int At(byte a, byte b) => finished.FindIndex(p => p.Length >= 2 && p[0] == a && p[1] == b);

        int itemDelete = At(0x11, 0x04);
        int manager = At(0xa1, 0x05);
        int add = At(0x11, 0x02);
        int update = At(0x11, 0x03);
        int dialog = At(0x09, 0x1d);
        int reward = At(0x1c, 0x02);

        Check(
            itemDelete >= 0 && manager >= 0 && (add >= 0 || update >= 0) && dialog >= 0,
            "the finished shred carries ItemDelete, the ability manager, the scrap and 09 1d",
            $"ItemDelete #{itemDelete}, AbilityManager #{manager}, ItemAdd #{add} / "
                + $"ItemUpdate #{update}, PlayDialogEffect #{dialog} of {finished.Count}");

        Check(
            itemDelete < manager && manager < Math.Max(add, update),
            "and in the reference order: 11 04 -> a1 05 -> 11 02 / 11 03",
            $"indices {itemDelete} < {manager} < {Math.Max(add, update)} (the reference's L6955-6958)");

        Check(
            reward < 0,
            "no Reward.AddNonRewardItem toast — he sends none for a shred",
            reward < 0 ? "absent" : $"present at #{reward}");

        InventoryItem? scrap =
            ZoneInventory.AllItems(session).FirstOrDefault(i => i.ItemDefinitionId == 3499);

        Check(
            scrap is { Count: 2 },
            "a helmet yields two Armor Scrap (3499), the material advertised by RecipeBase",
            scrap is null ? "no item 3499 in the bag" : $"granted x{scrap.Count}");

        // The same retail table says a Tan Military Backpack is the one dual-output shred:
        // four cloth plus four Composite Fabric. Drive the real delayed shred path again.
        ZoneSession packSession = FakeSession(33_245, 0x00c0ffee00000036UL, "r33packshred");
        packSession.WorldReleased = true;
        packSession.ClientIsReadyCount = 2;
        ZoneInventory.InitializeContainers(packSession);

        // A player cannot shred the ACTIVE carrying container. Wear a normal 1,000-bulk pack so
        // the Tan Military Backpack is carried inside it, exactly as the real menu permits.
        _ = ZoneInventory.TryGrant(packSession, 2112, 1, out _);
        _ = ZoneInventory.TryGrant(packSession, 2124, 1, out _);
        InventoryItem? pack =
            ZoneInventory.AllItems(packSession).FirstOrDefault(i => i.ItemDefinitionId == 2124);

        if (pack is null)
        {
            Check(false, "the military-pack shred probe could arm itself", "no item 2124");
            return;
        }

        _ = ZoneItemUse.Salvage(packSession, pack.Guid, 6);
        _ = ZoneItemUse.CompleteShredNow(packSession);

        int cloth = ZoneInventory.AllItems(packSession)
            .Where(i => i.ItemDefinitionId == 23)
            .Sum(i => i.Count);
        int fabric = ZoneInventory.AllItems(packSession)
            .Where(i => i.ItemDefinitionId == 3500)
            .Sum(i => i.Count);

        Check(
            cloth == 4 && fabric == 4,
            "a Tan Military Backpack yields four Cloth and four Composite Fabric",
            $"Cloth x{cloth}, Composite Fabric x{fabric}");
    }

    // =============================================================================================
    //  6. Loadout.SelectLoadout — the reference's single 87 02 and its value.
    // =============================================================================================

    private static void SelectLoadoutValue()
    {
        ZoneSession session = FakeSession(33_244, 0x00c0ffee00000035UL, "r33loadout");
        session.WorldReleased = true;
        session.ClientIsReadyCount = 2;

        List<byte[]> first = ZoneLoadout.Burst(session);
        List<byte[]> second = ZoneLoadout.Burst(session);

        int InBurst(List<byte[]> b) =>
            b.Count(p => p.Length >= 2 && p[0] == 0x87 && p[1] == 0x02);

        Check(
            InBurst(first) == 1 && InBurst(second) == 0,
            "Loadout.SelectLoadout 87 02 goes out ONCE per session, as the reference's does",
            $"{InBurst(first)} in the first burst, {InBurst(second)} in the second "
                + "(the reference's: 1 in a session carrying 52 SetLoadoutSlots)");

        byte[]? select = first.FirstOrDefault(p => p.Length >= 6 && p[0] == 0x87 && p[1] == 0x02);

        uint value = select is null ? uint.MaxValue : BitConverter.ToUInt32(select, 2);

        Check(
            select is { Length: 6 } && value == ZoneLoadout.FistsLoadoutSlot,
            "and carries the CURRENT SLOT, which is the reference's 7 — not the loadout id 17",
            select is null ? "no 87 02 in the burst" : $"{select.Length} B, value {value}");
    }

    // =============================================================================================
    //  HARNESS
    // =============================================================================================

    private static ZoneSession FakeSession(int port, ulong characterId, string name)
    {
        var soe = new SoeSession(
            new IPEndPoint(IPAddress.Loopback, port),
            sessionId: (uint)port,
            protocolName: "ExternalGatewayApi_3",
            SessionParameters.Default,
            useEncryption: false);

        var character = new PlayerCharacter { CharacterId = characterId, Name = name };
        var session = new ZoneSession(soe, character);
        session.Match.Reset();
        return session;
    }
}
