using System.Net;
using LoginServer.Data;
using LoginServer.Login;
using LoginServer.Soe;

namespace LoginServer.Zone;

/// <summary>
/// <b>ROUND 35 (r35-dropanim) — the drop → stance assertion.</b>
///
/// <para>
/// One defect, three shapes, all asserted on the PACKETS: after the item in the character's right
/// hand goes away, the burst that says so must also put the fists back on equipment slot 7. The
/// failure mode is silence — the server's own state is right, the gun really is on the floor, and
/// the client simply keeps the weapon pose because nothing ever gave its right hand an attachment
/// to draw. See <see cref="ZoneHandReset"/> for the evidence and the reference line.
/// </para>
///
/// <list type="number">
/// <item><b>The LAST gun.</b> One gun, in the hand, dropped: the burst carries
///   <c>95 03</c>(7) and then <c>95 02</c>(7) with <c>Weapon_Empty.adr</c>, and
///   <c>currentLoadoutSlot</c> is FISTS.</item>
/// <item><b>A gun while another one remains.</b> Two guns, the drawn one dropped: the same two
///   packets, and the hand goes to FISTS — <b>not</b> to the surviving gun. The reference never
///   auto-draws (<c>clearEquipmentSlot</c> goes straight to <c>LoadoutSlots.FISTS</c>), and a
///   server that drew the other gun would be sending a pose the client never asked for.</item>
/// <item><b>A SLUNG gun.</b> The second gun dropped while the first is still drawn: the hand is
///   untouched, so there must be NO fists packet and the drawn gun must still be on slot 7. This
///   is the check that stops the fix from becoming "every drop disarms you".</item>
/// </list>
/// </summary>
internal static class ZoneR35DropAnimSelfTest
{
    private static int _checks;
    private static int _failures;

    /// <summary>AR-15 — <c>ACTIVE_EQUIP_SLOT_ID</c> 7, loadout slot 1, use-option group offers
    /// DROP (4). The gun the click session actually dropped was 2229 (AK) and 1374 (pump
    /// shotgun); 10 is the same path with the same columns.</summary>
    private const uint Rifle = 10;

    /// <summary>AK-47 — the second gun, so the two-guns-left case is a real second loadout slot
    /// rather than a stack.</summary>
    private const uint SecondRifle = 2229;

    internal static void Run()
    {
        _checks = 0;
        _failures = 0;

        Console.WriteLine();
        Console.WriteLine("--- ROUND 35: dropping the gun in your hand puts the FISTS back -------");

        LastGunDropReturnsToFists();
        DropWhileAnotherGunRemainsReturnsToFists();
        DroppingASlungGunLeavesTheHandAlone();

        Console.WriteLine(
            _failures == 0
                ? $"[R35] {_checks} check(s), all OK"
                : $"[R35] ⚠️ {_failures} of {_checks} check(s) FAILED");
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
    //  1. THE LAST GUN.
    // =============================================================================================

    private static void LastGunDropReturnsToFists()
    {
        ZoneSession session = Armed(35_342, 0x00c0ffee00000351UL, "r35last");

        if (!Give(session, Rifle, out InventoryItem? rifle) || rifle is null)
        {
            Check(false, "the last-gun probe could arm itself", $"TryGrant({Rifle}) refused");
            return;
        }

        if (!AssertInHand(session, rifle, "the last-gun probe could arm itself"))
        {
            return;
        }

        List<byte[]> burst = Drop(session, rifle.Guid);

        AssertFistsBackInHand(session, burst, "the LAST gun");
    }

    // =============================================================================================
    //  2. A GUN WHILE ANOTHER ONE REMAINS.
    // =============================================================================================

    private static void DropWhileAnotherGunRemainsReturnsToFists()
    {
        ZoneSession session = Armed(35_343, 0x00c0ffee00000352UL, "r35two");

        if (!Give(session, Rifle, out InventoryItem? first) || first is null
            || !Give(session, SecondRifle, out InventoryItem? second) || second is null)
        {
            Check(
                false, "the two-gun probe could arm itself",
                $"TryGrant({Rifle}) / TryGrant({SecondRifle}) refused");
            return;
        }

        // The SECOND grant is the one in the hand — ZoneInventory's held-weapon fork makes every
        // newly equipped weapon the current slot, exactly as the click session did (pick up the
        // AK, then drop it).
        if (!AssertInHand(session, second, "the two-gun probe could arm itself"))
        {
            return;
        }

        uint survivingSlot = 0;

        foreach ((uint slot, InventoryItem item) in session.Loadout)
        {
            if (item.Guid == first.Guid)
            {
                survivingSlot = slot;
            }
        }

        List<byte[]> burst = Drop(session, second.Guid);

        AssertFistsBackInHand(session, burst, "a gun with another one still slung");

        Check(
            session.CurrentLoadoutSlot == ZoneLoadout.FistsLoadoutSlot
                && session.Loadout.ContainsKey(survivingSlot),
            "the surviving gun is NOT auto-drawn",
            $"currentLoadoutSlot {session.CurrentLoadoutSlot} (FISTS is "
                + $"{ZoneLoadout.FistsLoadoutSlot}), gun {first.ItemDefinitionId} still in loadout "
                + $"slot {survivingSlot} — the reference's clearEquipmentSlot goes to FISTS and "
                + "never draws the next weapon (zoneserver.ts:9134-9138)");
    }

    // =============================================================================================
    //  3. A SLUNG GUN — the regression this fix could cause.
    // =============================================================================================

    private static void DroppingASlungGunLeavesTheHandAlone()
    {
        ZoneSession session = Armed(35_344, 0x00c0ffee00000353UL, "r35slung");

        if (!Give(session, Rifle, out InventoryItem? slung) || slung is null
            || !Give(session, SecondRifle, out InventoryItem? drawn) || drawn is null)
        {
            Check(
                false, "the slung-gun probe could arm itself",
                $"TryGrant({Rifle}) / TryGrant({SecondRifle}) refused");
            return;
        }

        uint handBefore = session.CurrentLoadoutSlot;

        List<byte[]> burst = Drop(session, slung.Guid);

        int set = IndexOfSetSlot(burst, ZoneCharacterEquipment.SlotRHand);

        Check(
            set < 0,
            "dropping a SLUNG gun sends no fists packet",
            set < 0
                ? $"{burst.Count} packet(s), no 95 02 for slot "
                    + $"{ZoneCharacterEquipment.SlotRHand} — the hand never emptied, so "
                    + "clearEquipmentSlot's RHAND branch never runs"
                : $"packet #{set} is a 95 02 for slot {ZoneCharacterEquipment.SlotRHand}: the "
                    + "fix is firing on a slot that did not empty");

        Check(
            session.CurrentLoadoutSlot == handBefore
                && session.Outfit.Any(a =>
                    a.Slot == ZoneCharacterEquipment.SlotRHand
                    && a.ItemDefinitionId == drawn.ItemDefinitionId),
            "and the drawn gun is still in the hand",
            $"currentLoadoutSlot {session.CurrentLoadoutSlot} (was {handBefore}), slot "
                + $"{ZoneCharacterEquipment.SlotRHand} attachment "
                + $"{session.Outfit.FirstOrDefault(a => a.Slot == ZoneCharacterEquipment.SlotRHand).ModelName}");
    }

    // =============================================================================================
    //  shared assertions
    // =============================================================================================

    private static void AssertFistsBackInHand(
        ZoneSession session, List<byte[]> burst, string what)
    {
        int unset = IndexOfUnsetSlot(burst, ZoneCharacterEquipment.SlotRHand);
        int set = IndexOfSetSlot(burst, ZoneCharacterEquipment.SlotRHand);

        Check(
            unset >= 0,
            $"dropping {what} sends 95 03 UnsetCharacterEquipmentSlot(7)",
            unset >= 0
                ? $"packet #{unset} of {burst.Count}"
                : $"NO 95 03 for slot 7 in {burst.Count} packet(s): {Census(burst)}");

        Check(
            set >= 0 && set > unset,
            $"...and then 95 02 SetCharacterEquipmentSlot(7) — THE FISTS GO BACK IN",
            set >= 0
                ? $"packet #{set} of {burst.Count}, after the 95 03 at #{unset}. WITHOUT THIS the "
                    + "client's right hand has no attachment and keeps the dropped weapon's pose "
                    + "— the user's \"the animations still pretend you are holding a gun\" "
                    + "(AttachmentProcessor.log 19:59:58: two RemoveAttachmentInternal for the "
                    + "pump shotgun and no ProcessNewAttachment after them)"
                : $"NO 95 02 for slot 7 in {burst.Count} packet(s): {Census(burst)}");

        var hand = session.Outfit.FirstOrDefault(
            a => a.Slot == ZoneCharacterEquipment.SlotRHand);

        Check(
            hand.ModelName == ZoneHandReset.FistsModelName
                && hand.ItemDefinitionId == ZoneLoadout.FistsItemDefinitionId,
            "the server's own outfit now holds the fists on slot 7",
            $"slot {ZoneCharacterEquipment.SlotRHand} = item {hand.ItemDefinitionId} "
                + $"\"{hand.ModelName}\" (want {ZoneLoadout.FistsItemDefinitionId} "
                + $"\"{ZoneHandReset.FistsModelName}\") — a wrong row here is put back on the "
                + "character by the very next full 95 01");

        Check(
            session.CurrentLoadoutSlot == ZoneLoadout.FistsLoadoutSlot,
            "and currentLoadoutSlot is FISTS, so every 87 04 from here on says so",
            $"currentLoadoutSlot {session.CurrentLoadoutSlot}, want "
                + $"{ZoneLoadout.FistsLoadoutSlot}");
    }

    private static bool AssertInHand(ZoneSession session, InventoryItem gun, string what)
    {
        bool held = session.Loadout.Any(p => p.Value.Guid == gun.Guid)
            && session.Outfit.Any(a =>
                a.Slot == ZoneCharacterEquipment.SlotRHand
                && a.ItemDefinitionId == gun.ItemDefinitionId);

        if (!held)
        {
            Check(
                false, what,
                $"gun {gun.ItemDefinitionId} did not reach equipment slot "
                    + $"{ZoneCharacterEquipment.SlotRHand}; outfit = "
                    + string.Join(
                        ", ", session.Outfit.Select(a => $"{a.Slot}:{a.ItemDefinitionId}")));
        }

        return held;
    }

    // =============================================================================================
    //  plumbing
    // =============================================================================================

    private static ZoneSession Armed(int port, ulong characterId, string name)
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
        session.WorldReleased = true;
        session.ClientIsReadyCount = 2;

        ZoneInventory.InitializeContainers(session);

        return session;
    }

    private static bool Give(ZoneSession session, uint definitionId, out InventoryItem? item)
    {
        item = null;

        if (!ZoneInventory.TryGrant(session, definitionId, 1, out _))
        {
            return false;
        }

        item = ZoneInventory.AllItems(session)
            .FirstOrDefault(i => i.ItemDefinitionId == definitionId);

        return item is not null;
    }

    /// <summary>The real right-click DROP (<c>ad 2b</c> option 4), through the real handler — the
    /// same path the click session's three drops took.</summary>
    private static List<byte[]> Drop(ZoneSession session, ulong itemGuid)
    {
        byte[] inner = new byte[47];

        inner[0] = 0xad;
        inner[1] = 0x2b;
        BitConverter.GetBytes(1u).CopyTo(inner, 2);       // itemCount
        BitConverter.GetBytes(0u).CopyTo(inner, 6);       // unknownDword1
        BitConverter.GetBytes(4u).CopyTo(inner, 10);      // itemUseOption 4 = DropItem
        BitConverter.GetBytes(session.Character.CharacterId).CopyTo(inner, 14);
        BitConverter.GetBytes(session.Character.CharacterId).CopyTo(inner, 22);
        BitConverter.GetBytes(session.Character.CharacterId).CopyTo(inner, 30);
        BitConverter.GetBytes(itemGuid).CopyTo(inner, 38);
        inner[46] = 0;                                    // noParams

        return ZoneItemUse.Handle(session, inner);
    }

    /// <summary><c>95 03 | u32 profile=3 | u64 character | u32 0 | u32 slot</c> — 22 bytes, slot in
    /// the last four.</summary>
    private static int IndexOfUnsetSlot(List<byte[]> burst, uint slot) =>
        burst.FindIndex(p =>
            p.Length == 22 && p[0] == 0x95 && p[1] == 0x03
            && BitConverter.ToUInt32(p, 18) == slot);

    /// <summary><c>95 02 | u32 profile=3 | u64 character | u32 slot | ...</c> — the slot id is the
    /// first field after the character, at offset 14.</summary>
    private static int IndexOfSetSlot(List<byte[]> burst, uint slot) =>
        burst.FindIndex(p =>
            p.Length >= 18 && p[0] == 0x95 && p[1] == 0x02
            && BitConverter.ToUInt32(p, 14) == slot);

    private static string Census(List<byte[]> burst) =>
        string.Join(
            " ",
            burst.Select(p => p.Length >= 2 ? $"{p[0]:x2}{p[1]:x2}" : $"{p[0]:x2}"));
}
