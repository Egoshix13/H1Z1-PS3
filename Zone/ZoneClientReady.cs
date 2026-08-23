using LoginServer.Login;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// The reply to the client's ClientIsReady (0x04). These are NOT part of the login push — the
/// client asks for them, and until it gets them it sits on the loading screen printing
///
///   WaitForWorldReady Status: InitialZoneDataComplete=0 ReceivedPreloadDonePacket=0 ...
///
/// every five seconds. Those two flags are exactly <see cref="ZoneDoneSendingInitialData"/> and
/// <see cref="DoneSendingPreloadCharacters"/>; read that line in
/// `client/Logs/H1Z1 PlayClient (Live).log` rather than guessing what is missing.
///
/// Order and contents follow zonePacketHandler.c:64.
/// </summary>
internal static class ZoneClientReady
{
    public static List<byte[]> Build(PlayerCharacter character) =>
    [
        DoneSendingPreloadCharacters(),

        // ROUND 25 — ONE LINE, DECLARED (inventory-oracle). The reference answers ClientIsReady
        // with DoneSendingPreloadCharacters, then its three ReferenceData.* packets, and the one
        // of those three we can honestly produce is ProfileDefinitions: six bytes, count 0,
        // byte-identical to both oracles. See ZoneLoadout.ProfileDefinitions.
        .. ZoneLoadout.SendProfileDefinitions
            ? new[] { ZoneLoadout.ProfileDefinitions() }
            : [],

        ZoneDoneSendingInitialData(),
        ZoneCaptureParity.NetworkProximityUpdatesComplete(),
        ZoneCaptureParity.CharacterStateDelta(character.CharacterId),
        GameTimeSync(),
        ..(ZoneAdminRunSpeed.Enabled ? new[] { ZoneAdminRunSpeed.Build() } : []),
        ..(ZoneStatProbe.Enabled ? new[] { ZoneStatProbe.Build() } : []),
    ];

    /// <summary>
    /// The same, plus the WARDROBE announce on the first ClientIsReady of the session.
    ///
    /// <para>
    /// WAVE 2b, moved here 2026-08-15 after the first click-test rendered every tile locked. This
    /// is where the reference announces the wardrobe (<c>sendKotkSkinManagerData</c>, called from
    /// its ClientIsReady handler) and the rationale is the client's own lifecycle: ClientIsReady
    /// is the client saying its character data is processed, so it is the first moment the
    /// account-item and skin-item managers can be relied on to exist and to keep what they are
    /// told. The login push is not that moment.
    /// </para>
    /// <para>
    /// FIRST ready only. The second is the arrival in Z2, where there is no wardrobe to draw and
    /// the character is leaving the menu behind; re-announcing 39 KB there would be noise on the
    /// one link this project has just had to add flow control to.
    /// </para>
    /// </summary>
    public static List<byte[]> Build(ZoneSession session)
    {
        List<byte[]> packets = BuildPackets(session);

        // ROUND 22 (click-evidence), LOG ONLY — this method's bytes are untouched.
        //
        // ONE line per ready milestone, carrying the ONE server clock (law 8,
        // ZoneHeartbeat.ServerClockMs) and the size of the burst it is about to send. Z1's
        // server.log has no timestamps at all — round 21 had to write out\wave20260821\stream\ts.js
        // to get any timing out of it — so this is the only anchor a triage can hang a timeline
        // on, and the only way to answer "how long between the two loading screens?" without a
        // packet capture. `tools\clicktriage\triage.ps1` reads exactly this prefix.
        int bytes = 0;
        foreach (byte[] p in packets)
        {
            bytes += p.Length;
        }

        Console.WriteLine(
            $"[READY] {session.Remote}    ClientIsReady #{session.ClientIsReadyCount} at "
                + $"t={ZoneHeartbeat.ServerClockMs} ms (server clock) — character "
                + $"0x{session.Character.CharacterId:x16}, {packets.Count} packet(s) / {bytes} B, "
                + $"wardrobe={(session.ClientIsReadyCount == 1 ? "full" : ZoneWardrobe.SkinItemsAtReady ? "ad23-only" : "no")}");

        return packets;
    }

    /// <summary>
    /// <b>OFF-SWITCH - ROUND 27.</b> <c>true</c> (default): the full
    /// <c>Equipment.SetCharacterEquipment</c> (<c>0x9501</c>) is the FIRST packet of the
    /// <c>ClientIsReady</c> reply, ahead of <c>DoneSendingPreloadCharacters</c> and
    /// <c>ZoneDoneSendingInitialData</c> - the two packets that release the loading screen.
    /// <c>false</c> restores rounds 21-26, where the reply carried no equipment at all.
    ///
    /// <para>
    /// <b>This is the reference implementation's order, in all seven of the reference's zone sessions.</b>
    /// <c>out\zonedecode_entities\timeline_index.txt</c>, session 1118:64205:
    /// </para>
    /// <code>
    ///   16.675  Equipment::SetCharacterEquipment  683 B    (inside the login burst)
    ///   16.675  ZoneDoneSendingInitialData / DoneSendingPreloadCharacters
    ///   17.078  cPacketIdClientIsReady                     <- the client asks
    ///   17.078  Equipment::SetCharacterEquipment  683 B    <- THE FIRST PACKET OF THE REPLY
    ///   17.079  Abilities::SetActivatableAbilityManager, 172x AddWorldCommand, SetSwitch x2 ...
    ///   17.198  Equipment::SetCharacterEquipment  683 B    <- and again, 120 ms later
    /// </code>
    /// <para>
    /// Every one of the reference's seven sessions repeats that shape: a dress in the login burst, another
    /// +0.40 to +0.55 s at ClientIsReady, a third +0.12 s behind it, and one or two more 1.5-4.7 s
    /// later. The TS-1087 reference does the same thing five times in its first ten seconds. We
    /// sent exactly one, at the tail of a 6.7 MB push - see
    /// <c>ZoneOnLogin.DressBeforeAppearanceTable</c> for the millisecond alignment that shows it
    /// landing 535 ms after the client had already drawn the character in its underwear.
    /// </para>
    /// <para>
    /// <b>Restricted to the two loading screens.</b> A full <c>0x9501</c> costs the client a
    /// whole attachment-group teardown (round 26 measured 75-216 ms of bare body), so it may only
    /// go out where nothing is on screen: <c>ClientIsReady #1</c> is the menu's loading screen and
    /// <c>#2</c> is the world's. There is no <c>#3</c> in any session this project has recorded,
    /// and the guard below refuses one anyway.
    /// </para>
    /// </summary>
    internal const bool DressFirstInReadyReply = true;

    /// <summary>Ready #1 sends the wardrobe manager packets (0xad22/0xad27) BEFORE the 0x9501
    /// dress, so the client's manager-triggered recomposite cannot overwrite the outfit with its
    /// fallback body (the purple menu character, click-proven 2026-08-22 12:05). See BuildPackets.</summary>
    internal const bool ManagersBeforeReadyDress = true;

    /// <summary>The last ClientIsReady index this may fire on. 1 = menu loading screen,
    /// 2 = world loading screen. See <see cref="DressFirstInReadyReply"/>.</summary>
    private const int LastDressedReady = 2;

    /// <summary>
    /// the reference implementation's second dress: the full <c>0x9501</c>, first in the reply, before the release
    /// packets. Sent DIRECTLY rather than through <c>BuildIfChanged</c> - the point is that the
    /// client may never have received the login copy yet, so "the outfit has not changed since we
    /// last sent it" is exactly the wrong question here.
    /// </summary>
    private static byte[][] ReadyDress(ZoneSession session)
    {
#pragma warning disable CS0162 // const off-switch
        if (!DressFirstInReadyReply || session.ClientIsReadyCount > LastDressedReady)
        {
            return [];
        }
#pragma warning restore CS0162

        byte[] dress = ZoneCharacterEquipment.BuildAndRecord(
            session, $"ClientIsReady #{session.ClientIsReadyCount}");

        Console.WriteLine(
            $"[SKIN] {session.Remote}    dress FIRST in the ClientIsReady #"
                + $"{session.ClientIsReadyCount} reply ({dress.Length} B 0x9501), ahead of the two "
                + "release packets - the reference implementation's order (timeline_index 17.078, the first "
                + "packet after the reference's ClientIsReady). See ZoneClientReady.DressFirstInReadyReply");

        return [dress];
    }

    private static List<byte[]> BuildPackets(ZoneSession session) =>
    [
        // ROUND 28 — the head of the reference's ready reply: the 48-byte `a7 0a` phase marker, and (switch
        // off by default) the second SendSelfToClient he sends here. See ZoneCaptureParity.
        .. ZoneCaptureParity.ReadyHead(session),

        // ROUND 29 (click 12:05 + AttachmentProcessor.log, skins-login-report.md): the wardrobe
        // MANAGER packets (0xad22 SetSkinItemManager / 0xad27) make the client recomposite the
        // body, and that recomposite's FALLBACK set (highest tile of every wearable class, no
        // shader group: paper bag, purple suit, checkered vest) becomes the last writer when it
        // lands 47 ms AFTER our 0x9501 — the "purple character until I click a skin" bug. The
        // wardrobe-close path already sends managers first and the dress last, which is why a
        // click cured it. So on ready #1 the managers go out BEFORE the dress; the reference implementation's sends
        // no manager packets at all, so nothing on the reference wire constrains this order. OFF = r27/r28.
        .. (ManagersBeforeReadyDress && session.ClientIsReadyCount == 1
            ? ZoneWardrobe.Announce(session, "ClientIsReady #1")
            : []),

        // ROUND 35 — the WORLD half of the same announce. See ZoneWardrobe.ReadySkinRows: the reference's
        // menu and the reference's match are two connections and both get the full 0xad23 table at their own
        // ready; ours is one connection, so ready #2 (world entry, after the transfer) used to
        // get `wardrobe=no` and the match client never learned which skin belongs to which gun.
        .. (session.ClientIsReadyCount >= 2
            ? ZoneWardrobe.ReadySkinRows(session, $"ClientIsReady #{session.ClientIsReadyCount}")
            : []),

        // ROUND 36 (r36-inventory) — re-declare every loadout occupant into the client's now-alive
        // flat item store. At world entry (#2+) the transfer burst's ItemAdds were sent behind
        // ClientBeginZoning, which destroys pc-data, so the client dropped them silently and the
        // flat store (pcData+0xb8c8) stayed empty in-world. That store is what the right-click
        // context menu (INVGATE M3) and the hotbar SelectSlot (FUN_1405cba70) both read — so with
        // it empty the worn cosmetics drew no Drop/Shred menu and key 5 selected no binoculars.
        // ClientIsReady #2 is provably pc-data-alive (in-world pickups land from here), so this
        // copy is the one that reaches the store. See ZoneLoadout.RedeclareItemsAtWorldReady.
        .. (session.ClientIsReadyCount >= 2
            ? ZoneLoadout.RedeclareForWorldReady(session)
            : []),

        // ROUND 27, FIRST IN THE REPLY - before DoneSendingPreloadCharacters and
        // ZoneDoneSendingInitialData, which are the packets that let the loading screen go.
        .. ReadyDress(session),

        // ROUND 33 (r33-console, item 1), ONE LINE. the reference's AddWorldCommand burst sits BETWEEN the
        // ready reply's two 95 01 packets — 9501 (:153) → 178x 09 40 (:155-345) → 9501/87 04/
        // a105/d7 → RunSpeed (packets_1118_62892.log). Round 21 appended it at the tail instead.
        // This adds no 95 01 of its own: the dress packets on both sides are ReadyDress above and
        // ZoneWardrobe.Announce below, which are r33-wardrobe's to reorder. Off-switch:
        // ZoneMenuReplies.BurstBetweenDressPackets (false = round 21's tail placement).
        .. ZoneMenuReplies.OnClientIsReadyEarly(session),

        .. Build(session.Character),

        // ROUND 28 — the tail of the reference's FIRST ready sub-burst: the two static tables that sit
        // behind DoneSendingPreloadCharacters and in front of the `04` echo.
        .. ZoneCaptureParity.ReadyTablesTail(session),

        .. (!ManagersBeforeReadyDress && session.ClientIsReadyCount == 1
            ? ZoneWardrobe.Announce(session, "ClientIsReady #1")
            : []),

        // WAVE match. The BR HUD gate (GameMode.Unk16 {13,1,1}), and the ONE packet in that wave
        // that does not wait for the world-release gate: HudGameModeWindow.enter() only wires its
        // fields if IsBattleRoyale() is already true when the window loads, and it never re-checks.
        // See ZoneMatch.OnClientIsReady for the full argument and the evidence.
        .. ZoneMatch.OnClientIsReady(session),

        // ROUND 28 — the s2c `04` that OPENS the reference's second ready sub-burst, immediately in front of
        // the round-21 menu block below, which is exactly the order on the reference wire. It also arms the
        // delayed second `05`.
        .. ZoneCaptureParity.ReadyEcho(session),

        // ROUND 21 menu wave, LAST so nothing already proven moves: RewardBuffInfo,
        // ContinentBattleInfo, POIChangeMessage, 172x AddWorldCommand, Audio.SetSwitch x2.
        // See ZoneMenuReplies.OnClientIsReady.
        .. ZoneMenuReplies.OnClientIsReady(session),

        // ROUND 33 (r33-console, item 2), ONE LINE. the reference's MATCH gateway's ClientIsReady group
        // carries a second Chat.ChatText — "Sun axis set to X: 48, Y: 9, Z: 0", the match map's
        // own sun (packets_1119_53544.log:1827, after a1 05, before 68 08 / cf 11 / cf 0f). the reference's
        // match gateway is a second connection; ours transfers in place, so the equivalent moment
        // is ClientIsReady #2. Off-switch: ZoneConsoleParity.SunAxisChat.
        .. ZoneConsoleParity.OnClientIsReady(session),

        // ROUND 28 — and the furniture that CLOSES the reference's second sub-burst: weather, SetExperience,
        // UpdateRewardAndGrinderState, SetAccountCurrencyRecord, ZoneStatus.
        .. ZoneCaptureParity.ReadyFurniture(session),
    ];

    /// <summary>
    /// Multi-byte zone opcodes are a u8 followed by a u16 LITTLE-ENDIAN sub-id, so the schema's
    /// 0x110019 goes on the wire as `11 19 00`. Reading it as one big-endian number and writing
    /// `11 00 19` produces a packet the client silently drops.
    /// </summary>
    private static void WriteOpcode(PacketWriter w, byte opcode, ushort subOpcode)
    {
        w.WriteUInt8(opcode);
        w.WriteUInt8((byte)(subOpcode & 0xff));
        w.WriteUInt8((byte)(subOpcode >> 8));
    }

    /// <summary>ClientUpdate_DoneSendingPreloadCharacters (0x11 0x0019) — ReceivedPreloadDonePacket.</summary>
    private static byte[] DoneSendingPreloadCharacters()
    {
        var w = new PacketWriter(8);
        WriteOpcode(w, 0x11, 0x0019);
        w.WriteBool(true);                      // is_done
        return w.ToArray();
    }

    /// <summary>ZoneDoneSendingInitialData (0x05) — InitialZoneDataComplete. No fields at all.</summary>
    private static byte[] ZoneDoneSendingInitialData() => [0x05];

    // ROUND 28. ClientUpdate.NetworkProximityUpdatesComplete (0x11 0x0034) and
    // Character.CharacterStateDelta (0x0f 0x3f) MOVED to ZoneCaptureParity, because both were
    // wrong by one byte and the capture says so:
    //
    //   * 11 34 00      -> 11 34 00 01. The flag was never written. the reference's seven sessions and the
    //                     TS-1087 reference all send four bytes.
    //   * 0f 3f 00 ...  -> 0f 3f ...   . The 0x0f family's sub is a u8 (law 2), so the u16 write
    //                     shifted every field of the packet one byte right. 39 B -> 38 B.
    //
    // The old text here argued the u16 width was "proven because the world loads". It is not: the
    // loading screen is released by 0x05 and 11 19 00, and a mis-framed packet is exactly as quiet
    // as a good one. See ZoneCaptureParity.ProximityCompleteHasFlag / CharacterStateDeltaU8Sub for
    // the byte evidence and the two off-switches.

    /// <summary>
    /// GameTimeSync (0x1d). Also sent on demand: the client re-requests this periodically, and
    /// answering with the same frozen noon every time is what makes the sky stay put. Both send
    /// sites read <see cref="ZoneSettings"/> — one stale literal anywhere and the sky drifts.
    /// </summary>
    public static byte[] GameTimeSync()
    {
        // ROUND 21. The reference's 313 GameTimeSync packets all carry 35100 / 0.0f / true.
        if (ZoneMenuReplies.UseReferenceGameTimeSync)
        {
            return ZoneMenuReplies.GameTimeSync();
        }

        var w = new PacketWriter(16);
        w.WriteUInt8((byte)ZoneOpcode.GameTimeSync);
        w.WriteUInt64(ZoneSettings.GameTime);   // time — SECONDS INTO THE DAY, not a clock
        w.WriteSingle(ZoneSettings.CycleSpeed); // cycle_speed

        // ROUND 33. This literal `false` was the only place in the server that disagreed with the
        // reference implementation wire, and it is unreachable in the shipped configuration (the branch above
        // returns ZoneMenuReplies.GameTimeSync, which has always written `true`). It is corrected
        // rather than left as a trap: the reference's `1d` third byte is `01` in every send of the admin
        // capture (packets_1119_53544.log L38, `1d 1c89000000000000 00000000 01`), and the
        // decompiled reader treats it as the singleton's +0x90 "manual/frozen" byte — the hard
        // freeze the fixed-2pm ruling wants. ZoneCaptureParity.GameTimeSyncCapturedCadence off
        // restores the pre-round-33 value here too, so one switch reverts the whole row.
        w.WriteBool(ZoneCaptureParity.GameTimeSyncCapturedCadence);  // unk_bool
        return w.ToArray();
    }
}
