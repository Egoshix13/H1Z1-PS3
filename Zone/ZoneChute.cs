using System;
using System.Collections.Generic;

namespace LoginServer.Zone;

/// <summary>
/// <b>ROUND 34 (r34-parachute) — "INVENTORY OPENS WHEN LAUNCHING PARACHUTE".</b> One switch, one
/// idea: <i>a parachute is not a car</i>. Everything this file does is decide, for one vehicle
/// characterId, whether the car bodywork round 33 started sending — the ACCESS burst that makes a
/// vehicle an <c>AccessedCharacter</c>, its six engine parts, the loadout that places them, and
/// the FUEL/CONDITION rows inside its <c>0xdc</c> — belongs on it.
///
/// <para><b>WHAT THE PLAYER SAW</b> (click-test 2026-08-22 18:55, build <c>957326c</c>). At
/// <c>18:56:50</c> the user typed <c>kotkdrop</c>; at <c>18:56:52</c> the client mounted
/// <c>Parachute (14987979559889010689 = 0xd000000000000001)</c>
/// (<c>click-1855\client-logs\ClientMountLog.txt</c>). Recording
/// <c>out\recordings\session_20260822-185529.mkv</c> at <c>t=84 s</c> (and t=86, t=90): the full
/// Tab inventory — EQUIPPED / CARRYING / PROXIMITY / <b>INTERIOR</b> — is drawn over the canopy,
/// with "[TAB|ESC] Close" at its foot. Nobody pressed Tab.</para>
///
/// <para><b>THE LOG</b> (<c>click-1855\server.log.utf8.txt</c>, line numbers exact):</para>
/// <code>
///   2460  [UI] Console open                     the user opens the console to type kotkdrop
///   2488  [ADMIN] /kotkdrop                     the drop
///   2497  [MOUNT] parachute deployed 0xd000000000000001 … model=9374
///   2522-2574  [UI] Hud*Window close  x14       the client tears the HUD down …
///   2578  [UI] LoadingScreenWindow open         … and shows the loading card for the teleport
///   2594  [UI] LoadingScreenWindow close
///   2599  [MOUNT] AutoMount mount request … guid=0xd000000000000001 — running mount
///   ----  s2c mount burst: 0f3b 1139 a106 8901 f101 c902 8704 7102 8902
///   2678-2801  [UI] Hud*Window open   x14  +  TabNavigationBackground, TabNavigationWindow,
///                                              InventoryWindow  ← THREE WINDOWS THAT WERE NOT
///                                              IN THE TEARDOWN
///   2967  [UI] InventoryWindow close            the user closes it by hand, 30-odd seconds later
/// </code>
///
/// <para><b>THE PACKET, BY ELIMINATION.</b> Four facts, each from a different oracle, and only
/// one packet survives all four.</para>
/// <list type="number">
/// <item><b>It is not the access burst as such.</b> The local TS-1087 reference session
///   (<c>out\refsessions\20260821-193623\packets.log</c>) deploys its chute at
///   <c>19:39:15.911</c> — <c>d802 AddLightweightVehicle</c>, model <c>0x249e</c> = 9374, vehicleId
///   13, the same parachute — and its mount burst at <c>19:39:16.441</c> is
///   <c>0f3b 1139 a106 8901 <b>f101 c902 1102×8 8704</b> 7102 8902</c>. It sends the access burst
///   for a PARACHUTE and its client opens nothing: between <c>19:38:34</c> and <c>19:40:31</c>
///   that session contains <b>zero</b> <c>9b05 WallOfData.UIEvent</c> packets in either
///   direction — no loading screen, no HUD teardown, no window open.</item>
/// <item><b>It is not the mount burst on its own either.</b> In the SAME click session the user
///   mounted an Offroader at <c>18:59:35</c> (server.log:8629-8635) and got the identical
///   <c>f101 + c902 + 8704</c> shape. No <c>[UI] InventoryWindow open</c> follows it anywhere in
///   the log. The difference is that the car mount is not followed by a HUD REBUILD; the chute
///   mount lands inside one (line 2594 closes the loading card, 2678 starts the rebuild).</item>
/// <item><b>It is what round 33 changed.</b> Every build up to and including <c>main @ 0a57c0e</c>
///   sent the chute the same <c>f1 01</c>, the same <c>c9 02</c> and a 283-byte <c>87 04</c> whose
///   nine slots were <b>all zero</b> (<c>git show 0a57c0e:Zone/ZoneContainers.cs</c> — "no part
///   system here"). r33-vehicles filled six of those nine with the Offroader's engine parts
///   (defs 1344 / 90 / 3162 / 3458 / 1885 / 1701) — for the parachute too, because
///   <see cref="ZoneContainers.VehicleSetLoadoutSlots"/> is one writer for every vehicle. The drop
///   sequence, the loading card and the HUD rebuild are all older than that and were never
///   reported.</item>
/// <item><b>And our six guids are undeclared.</b> The reference precedes its <c>8704</c> with
///   eight <c>1102 ClientUpdate.ItemAdd</c> packets, one per named guid, so the accessed
///   character's loadout resolves against items the client's store already holds. Ours sends the
///   <c>1102</c>s only on the <c>0f45</c> answer
///   (<see cref="ZoneMount.OnVehicleFullDataRequest"/>), never in the mount burst — so the chute's
///   loadout names six guids the client has never seen.</item>
/// </list>
///
/// <para><b>Verdict.</b> The packet that opens the window is the
/// <c>87 04 Loadout.SetLoadoutSlots</c> addressed to the PARACHUTE's characterId, carrying round
/// 33's six part items, on a character the client is holding open as an
/// <c>AccessedCharacter</c> (the <c>f1 01</c> from round 25) at the moment it rebuilds its HUD.
/// An accessed character with an empty loadout gives the rebuild nothing to draw; one with six
/// items gives it the INTERIOR panel, and the rebuild opens the inventory to show it. That is the
/// only packet in our chute burst that is (a) absent from the reference's working chute burst in
/// this form, (b) absent from the car mount that does not misbehave, and (c) new in round 33.
/// The <c>0xdc</c>'s new FUEL/CONDITION rows (<see cref="ZoneVehicles.FullVehicleResources"/>) are
/// the only other chute-visible r33 delta; a resource block has no window path, but it is reverted
/// for chutes by the same switch so one click settles both.</para>
///
/// <para><b>STATED DEVIATION FROM THE REFERENCE.</b> The reference DOES give its parachute the
/// access burst and the parts. We do not, and the reason is a difference in OUR client's
/// situation, not in the reference's bytes: the reference's drop never tears the HUD down (zero UIEvents across the whole
/// deploy), ours shows a loading card and rebuilds every window. An accessed character that is
/// inert on the reference wire is the thing our rebuild reads. Byte-parity with him here would keep the
/// symptom, so parity loses to the click — and a parachute has no boot, no engine and no parts
/// to put in a loadout in the first place.</para>
///
/// <para><b>CARS ARE UNTOUCHED.</b> Every predicate here is false for anything that is not
/// vehicleId 13, so round 33's car stream-in, resync, parts, loadout, resources and exit order all
/// stand exactly as merged.</para>
/// </summary>
internal static class ZoneChute
{
    /// <summary>
    /// <b>OFF-SWITCH (round 34, r34-parachute), DEFAULT TRUE — a parachute gets none of the car
    /// bodywork.</b> False restores <c>957326c</c> exactly: the chute is handed the vehicle access
    /// burst, round 33's six engine parts in its loadout, the part group on a
    /// <c>0f45</c>, and FUEL/CONDITION inside its <c>0xdc</c>.
    ///
    /// <para>With it ON a parachute mount sends <b>no <c>f1 01</c>, no <c>c9 02</c>, no
    /// <c>11 02</c> and no <c>87 04</c></b> — the four packets that make a vehicle an accessed
    /// character with contents — and its <c>0xdc</c> loses the 184-byte resources block, which is
    /// the pre-round-33 shape. What it still sends is unchanged: <c>0f3b</c>, <c>1139</c>,
    /// <c>a106</c>, <c>8901</c>, <c>7102</c>, <c>8902</c>, the <c>0xdc</c> rebuild, the standalone
    /// <c>8e00</c> and the two possession bursts.</para>
    /// </summary>
    internal static readonly bool ChuteIsNotAVehicle = true;

    /// <summary>
    /// <b>ONE-FLIP LEVER, DEFAULT FALSE.</b> True puts the chute's <c>f1 01</c> +
    /// <c>c9 02</c> + a <b>zeroed</b> <c>87 04</c> back — the exact wire rounds 25-32 sent, which
    /// many click-tests never reported an inventory on. Flip this if the click-test shows the
    /// player's HOTBAR missing under the canopy: round 25 added the access burst because the
    /// client switches its loadout datasources to the vehicle's character on possession, and a
    /// datasource pointed at a character the server never described draws nothing (the 19:24
    /// visual pass, "no hotbar for the 7.8 s in the car"). That was measured in a CAR, never
    /// under a chute, and a chute cannot use items anyway
    /// (<see cref="ZoneMount.NeverInteractOutOfParachute"/>) — so the full exclusion is the
    /// default and this is the retreat.
    ///
    /// <para>Inert while <see cref="ChuteIsNotAVehicle"/> is false.</para>
    /// </summary>
    internal static readonly bool ChuteKeepsAccessBurst = false;

    private static int _accessSuppressed;

    private static int _partsSuppressed;

    private static bool _announced;

    /// <summary>True when this characterId is a parachute this server created. Anything the
    /// registry does not hold, and anything it holds that is not vehicleId 13, is a car as far as
    /// this file is concerned.</summary>
    internal static bool IsChute(ulong characterId) =>
        ZoneVehicleRegistry.TryGet(characterId, out VehicleInstance vehicle) && vehicle.IsParachute;

    /// <summary>
    /// Suppress the whole vehicle ACCESS burst (<c>f1 01</c> + <c>c9 02</c> + <c>87 04</c>) for
    /// this vehicle — the packets that make it an <c>AccessedCharacter</c> with a container and a
    /// loadout. See the class remarks for why that is the inventory-opening set.
    /// </summary>
    internal static bool SuppressAccessBurst(ulong characterId) =>
        ChuteIsNotAVehicle && !ChuteKeepsAccessBurst && IsChute(characterId);

    /// <summary>
    /// Suppress round 33's CAR BODYWORK for this vehicle: the six <c>11 02</c> part ItemAdds,
    /// the part definitions/guids inside a vehicle <c>87 04</c>, the stream-in full group on a
    /// <c>0f45</c>, and the FUEL/CONDITION rows inside its <c>0xdc</c>. Stays true for a chute
    /// even when <see cref="ChuteKeepsAccessBurst"/> puts the access burst back, because the
    /// round 25-32 shape of that burst is a loadout of nine EMPTY slots.
    /// </summary>
    internal static bool SuppressCarBodywork(ulong characterId) =>
        ChuteIsNotAVehicle && IsChute(characterId);

    /// <summary>Records a suppressed access burst and prints the reason the first time, so a
    /// click-test log names the change at the moment it happens.</summary>
    internal static void NoteAccessSuppressed(ulong characterId)
    {
        _accessSuppressed++;
        Announce();
        Console.WriteLine(
            $"[CHUTE] vehicle access burst SUPPRESSED for parachute 0x{characterId:x16} — "
                + "no f1 01 BeginCharacterAccess, no c9 02 InitEquippedContainers, no 87 04 "
                + "SetLoadoutSlots. Round 33 put six Offroader engine parts in that 87 04 and "
                + "the drop's HUD rebuild opened the inventory to show them (click 18:55, "
                + "server.log:2678-2801, recording t=84 s). Off-switch: "
                + $"ZoneChute.ChuteIsNotAVehicle; retreat lever: ChuteKeepsAccessBurst "
                + $"(suppressed {_accessSuppressed} so far)");
    }

    internal static void NotePartsSuppressed() { _partsSuppressed++; Announce(); }

    private static void Announce()
    {
        if (_announced) { return; }

        _announced = true;
        Console.WriteLine(
            $"[CHUTE] ChuteIsNotAVehicle={ChuteIsNotAVehicle} "
                + $"ChuteKeepsAccessBurst={ChuteKeepsAccessBurst} — a parachute is excluded from "
                + "round 33's vehicle parts (ZoneContainers.VehicleStreamInParts), the 0f45 "
                + "stream-in group (ZoneMount.VehicleStreamInFullGroup) and the 0xdc resources "
                + "(ZoneVehicles.FullVehicleResources). CARS keep every one of them.");
    }

    // -----------------------------------------------------------------------------------------
    // Live smoke: H1Z1_CHUTE_SMOKE
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// <c>H1Z1_CHUTE_SMOKE=1</c> — the LIVE half of the round-34 proof.
    ///
    /// <para>
    /// A bot is not the 1087 client: it never echoes the <c>89 19 Vehicle.AutoMount</c> that the
    /// real client sends 20 ms after a parachute appears, so a bot alone can drop but can never
    /// board. This does what <see cref="ZoneAdmin.SmokeOnPositionUpdate"/> and
    /// <see cref="ZoneClientTelemetry.SmokeOnPositionUpdate"/> already do for typed commands and
    /// telemetry: it builds the exact bytes the client would have sent and feeds them to the real
    /// <see cref="ZoneMount.OnAutoMount"/> on a live session over a live socket, then prints every
    /// opcode of the resulting burst and the verdict. Pair it with
    /// <c>H1Z1_CONSOLE_SMOKE=kotkdrop</c>: the console smoke deploys the canopy on the first
    /// position update after release, this boards it on the next one.
    /// </para>
    /// </summary>
    private static readonly bool SmokeEnabled =
        Environment.GetEnvironmentVariable("H1Z1_CHUTE_SMOKE") is { Length: > 0 };

    private static readonly HashSet<ulong> SmokeDone = [];

    public static List<byte[]> SmokeOnPositionUpdate(ZoneSession session)
    {
        if (!SmokeEnabled || !session.WorldReleased) { return []; }
        if (session.ParachuteGuid == 0 || session.MountedVehicle != 0) { return []; }
        if (!SmokeDone.Add(session.Character.CharacterId)) { return []; }

        var echo = new LoginServer.Login.LoginWriter(16);
        echo.WriteUInt8(ZoneMount.VehicleBase);
        echo.WriteUInt8(ZoneMount.VehicleAutoMountSub);
        echo.WriteUInt64(session.ParachuteGuid);
        echo.WriteBool(false);
        echo.WriteUInt32(0);
        byte[] bytes = echo.ToArray();

        Console.WriteLine(
            $"[CHUTE] SMOKE {session.Remote}: replaying the client's own 89 19 AutoMount echo for "
                + $"0x{session.ParachuteGuid:x16} through ZoneMount.OnAutoMount — "
                + $"wire={Convert.ToHexString(bytes).ToLowerInvariant()}");

        List<byte[]> burst = ZoneMount.OnAutoMount(session, bytes);

        var opcodes = new List<string>(burst.Count);
        bool bad = false;

        foreach (byte[] packet in burst)
        {
            byte a = packet.Length > 0 ? packet[0] : (byte)0;
            byte b = packet.Length > 1 ? packet[1] : (byte)0;
            opcodes.Add($"{a:x2}{b:x2}/{packet.Length}");

            bad |= (a, b) is (0x87, 0x04) or (0x11, 0x02) or (0xc9, 0x02) or (0xf1, 0x01);
        }

        Console.WriteLine(
            $"[CHUTE] SMOKE <- {burst.Count} packet(s): {string.Join(" ", opcodes)}");
        Console.WriteLine(
            bad
                ? "[CHUTE] SMOKE ⚠️ FAIL — the chute burst still carries one of 87 04 / 11 02 / "
                    + "c9 02 / f1 01, the set the 18:55 click-test's inventory came from"
                : "[CHUTE] SMOKE ✅ PASS — the chute burst carries NO 87 04, NO 11 02, NO c9 02 "
                    + "and NO f1 01. A parachute is not an accessed character, so the drop's HUD "
                    + "rebuild has no INTERIOR panel to open (ZoneChute.ChuteIsNotAVehicle)");

        return burst;
    }

    /// <summary>Boot line, printed next to the other vehicle self-checks.</summary>
    internal static void BootLine() => Console.WriteLine(
        $"[CHUTE] a parachute is not a car: ChuteIsNotAVehicle={ChuteIsNotAVehicle} "
            + $"ChuteKeepsAccessBurst={ChuteKeepsAccessBurst}. Chute deploy sends NO f1 01 / "
            + "c9 02 / 11 02 / 87 04 and NO FUEL/CONDITION rows in its 0xdc; cars are untouched "
            + "(round 34, r34-parachute — the click-18:55 inventory-on-chute report).");

    /// <summary>
    /// <c>--selftest-vehicle</c> section: deploy a real parachute through
    /// <see cref="ZoneMount.DeployParachute"/>, mount it through the real AutoMount path, and
    /// assert the burst against the four opcodes the click-test implicated — then do the same for
    /// a car and assert it still carries all of them.
    /// </summary>
    internal static int SelfTestChecks(
        Func<ZoneSession> newSession, Func<ulong, byte[]> autoMountEcho, Func<bool, string, int> expect)
    {
        Console.WriteLine(
            $"[CHUTE] round-34 checks — ChuteIsNotAVehicle={ChuteIsNotAVehicle} "
                + $"ChuteKeepsAccessBurst={ChuteKeepsAccessBurst} "
                + $"(VehicleStreamInParts={ZoneContainers.VehicleStreamInParts} "
                + $"VehicleStreamInFullGroup={ZoneMount.VehicleStreamInFullGroup} "
                + $"FullVehicleResources={ZoneVehicles.FullVehicleResources})");

        int failures = 0;

        ZoneVehicleRegistry.Reset();
        ZoneSession pilot = newSession();

        try
        {
            PlayerRegistry.Add(pilot);

            // ---- the chute -------------------------------------------------------------------
            List<byte[]> deploy = ZoneMount.DeployParachute(pilot, 0f, 1500f, 0f);
            List<byte[]> mount = ZoneMount.OnAutoMount(pilot, autoMountEcho(pilot.ParachuteGuid));

            List<byte[]> chute = [.. deploy, .. mount];

            failures += expect(
                pilot.MountedVehicle == pilot.ParachuteGuid,
                "the pilot is aboard the parachute (the burst under test is a real deploy)");

            failures += expect(
                !ChuteIsNotAVehicle || !Carries(chute, 0x11, 0x02),
                "chute deploy sends NO 11 02 ClientUpdate.ItemAdd — a canopy has no engine parts");

            failures += expect(
                !ChuteIsNotAVehicle || ChuteKeepsAccessBurst || !Carries(chute, 0x87, 0x04),
                "chute deploy sends NO 87 04 Loadout.SetLoadoutSlots — THE packet that opened the "
                    + "inventory on 2026-08-22 18:56 (six r33 part items on an accessed character, "
                    + "read by the drop's HUD rebuild)");

            failures += expect(
                !ChuteIsNotAVehicle || ChuteKeepsAccessBurst || !Carries(chute, 0xc9, 0x02),
                "chute deploy sends NO c9 02 Container.InitEquippedContainers");

            failures += expect(
                !ChuteIsNotAVehicle || ChuteKeepsAccessBurst || !Carries(chute, 0xf1, 0x01),
                "chute deploy sends NO f1 01 BeginCharacterAccess — the chute is not an "
                    + "AccessedCharacter, so a HUD rebuild has no INTERIOR panel to open");

            // A zeroed 87 04 is what the retreat lever must produce, never the r33 part list.
            byte[]? chuteLoadout = Find(chute, 0x87, 0x04);
            failures += expect(
                chuteLoadout is null || !NamesAnyPart(chuteLoadout),
                "no chute loadout ever names a round-33 engine part definition");

            failures += expect(
                ZoneContainers.VehiclePartItemAdds(pilot.ParachuteGuid).Count == 0
                    || !ChuteIsNotAVehicle,
                "ZoneContainers.VehiclePartItemAdds(chute) is empty");

            failures += expect(
                ZoneMount.OnVehicleFullDataRequest(pilot, pilot.ParachuteGuid)
                    .TrueForAll(p => !(p.Length > 1 && p[0] == 0x11 && p[1] == 0x02))
                    || !ChuteIsNotAVehicle,
                "a 0f45 for the chute is answered WITHOUT the round-33 part group");

            // The 0xdc: pre-round-33 shape, no FUEL/CONDITION rows. FUEL is resourceId 396 and
            // resourceType 50 in adjacent dwords, which is a pattern nothing else in the packet
            // writes.
            if (ZoneVehicleRegistry.TryGet(pilot.ParachuteGuid, out VehicleInstance canopy))
            {
                byte[] full = ZoneVehicles.FullVehicle(canopy);

                failures += expect(
                    !ChuteIsNotAVehicle || !CarriesFuelRow(full),
                    $"the chute's 0xdc ({full.Length} B) carries NO FUEL/CONDITION resource rows "
                        + "— round 33 put 184 bytes of them inside every vehicle's full form");
            }

            _ = ZoneMount.Dismount(pilot);

            // ---- the car, which must keep every one of them -----------------------------------
            VehicleInstance car = ZoneVehicleRegistry.Spawn(
                ZoneVehicleRegistry.VehicleIdOffroader, 10f, 0f, 10f);
            pilot.SpawnedEntities.Add(car.CharacterId);

            List<byte[]> carMount = ZoneMount.MountRequest(pilot, car.CharacterId);

            failures += expect(
                Carries(carMount, 0xf1, 0x01) && Carries(carMount, 0xc9, 0x02)
                    && Carries(carMount, 0x87, 0x04),
                "a CAR still gets the whole access burst — f1 01, c9 02, 87 04 (round 33 "
                    + "behaviour, untouched)");

            byte[]? carLoadout = Find(carMount, 0x87, 0x04);
            failures += expect(
                !ZoneContainers.VehicleStreamInParts
                    || (carLoadout is not null && NamesAnyPart(carLoadout)),
                "a CAR's 87 04 still names round 33's engine parts");

            failures += expect(
                !ZoneContainers.VehicleStreamInParts
                    || ZoneContainers.VehiclePartItemAdds(car.CharacterId).Count == 6,
                "a CAR still has its six 11 02 part ItemAdds");

            _ = ZoneMount.Dismount(pilot);
        }
        finally
        {
            PlayerRegistry.Remove(pilot.Remote);
            ZoneVehicleRegistry.Reset();
        }

        return failures;
    }

    /// <summary>The FUEL row of a round-33 resources block: resourceId 396 followed immediately
    /// by resourceType 50, two little-endian dwords nothing else in a 0xdc writes side by side.
    /// </summary>
    private static bool CarriesFuelRow(byte[] packet)
    {
        Span<byte> needle = stackalloc byte[8];
        BitConverter.TryWriteBytes(needle, 396u);
        BitConverter.TryWriteBytes(needle[4..], 50u);

        for (int i = 0; i + 8 <= packet.Length; i++)
        {
            if (packet.AsSpan(i, 8).SequenceEqual(needle)) { return true; }
        }

        return false;
    }

    private static bool Carries(List<byte[]> packets, byte a, byte b) => Find(packets, a, b) is not null;

    private static byte[]? Find(List<byte[]> packets, byte a, byte b)
    {
        foreach (byte[] packet in packets)
        {
            if (packet.Length > 1 && packet[0] == a && packet[1] == b) { return packet; }
        }

        return null;
    }

    /// <summary>True if a vehicle <c>87 04</c> body contains any of round 33's six part
    /// definition ids as a little-endian dword.</summary>
    private static bool NamesAnyPart(byte[] loadout)
    {
        Span<byte> needle = stackalloc byte[4];

        foreach (uint definitionId in ZoneContainers.PartDefinitionIds)
        {
            BitConverter.TryWriteBytes(needle, definitionId);

            for (int i = 0; i + 4 <= loadout.Length; i++)
            {
                if (loadout.AsSpan(i, 4).SequenceEqual(needle)) { return true; }
            }
        }

        return false;
    }
}
