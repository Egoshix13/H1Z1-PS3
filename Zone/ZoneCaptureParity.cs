using LoginServer.Login;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// <b>ROUND 28 — the systematic census/order/cadence diff of the reference implementation's LIVE capture against our
/// own stream.</b>
///
/// <para>
/// Rounds 20-27 mined <c>research/captures/game_clean.pcapng</c> subsystem by subsystem. This
/// file is what came out of doing it the other way round: every s2c packet of all seven of the reference's SOE
/// sessions, bucketed by phase, counted, sized and timed, against the same census taken from OUR
/// server driven by <c>H1Z1.BotClient --log-s2c</c>. The evidence is
/// <c>research/wave20260822-r28\capture-parity\</c> — <c>referenceDecode\packets_&lt;port&gt;_&lt;client&gt;.log</c>
/// (the reference's stream, re-decoded with FULL hex in the reference oracle's own
/// <c>packets.log</c> format) and <c>ours-*.packets.log</c> (ours, same format, same parser).
/// </para>
///
/// <para><b>The phase shape of one of the reference's menu sessions</b> (1118:64205, t relative to its first
/// datagram; identical in all four menu sessions and, minus the queue, in all three game
/// sessions):</para>
/// <code>
///   0.27 .. 0.37   LOGIN BURST      ClientGameSettings, Chat, ReferenceData x2, InitParameters,
///                                   SendZoneDetails, Weather, SetSkinItem x12, SendSelf, 0xc9
///   2.47           c2s ClientIsReady
///   6.85 .. 6.93   READY BURST #1   a7 0a, GameTimeSync, item churn, SendSelf (AGAIN), abilities,
///                                   equipment, weather, RewardBuff, ContinentBattle,
///                                   NetworkProximityUpdatesComplete, CharacterStateDelta,
///                                   POIChange, 05, DoneSendingPreloadCharacters, RecipeBase,
///                                   ReferenceData x3, DeliveryManagerStatus, EscrowAccountItems
///   7.30 .. 7.47   READY BURST #2   >>> 04 <<<, dress, UninitAbility, abilities,
///                                   172x AddWorldCommand, SetSwitch x2, weather, WeaponStance,
///                                   SetExperience, AddLightweightNpc, RunSpeed,
///                                   UpdateRewardAndGrinderState, SetAccountCurrencyRecord
///   8.31           ZoneStatus
///   9.31           >>> 05 AGAIN <<<  (+2.01 s after the 04 echo, in all seven sessions)
///  10.3 ..         IDLE MENU        GameTimeSync at 10 Hz, replies to what the client asks for
/// </code>
///
/// <para>
/// Everything in this file is either a packet he sends that we did not, or a byte he writes that we
/// wrote differently. Nothing here re-opens a subsystem another round owns — the inventory churn,
/// the ability manager sequence, the wardrobe managers and the entity content are recorded as
/// deltas in <c>capture-parity-report.md</c> and left alone.
/// </para>
///
/// <para><b>Every constant below is one named off-switch (law 10).</b> Defaults are ON where the
/// bytes are on the reference wire and the packet cannot re-initialise anything the client already has, and
/// OFF for the single change that can — <see cref="SendSelfInReadyReply"/>.</para>
/// </summary>
internal static class ZoneCaptureParity
{
    // -----------------------------------------------------------------------------------------
    // Switches
    // -----------------------------------------------------------------------------------------

    /// <summary>Master switch for this whole file. <c>false</c> = round 27 exactly.</summary>
    internal const bool Enabled = true;

    /// <summary>
    /// <c>11 34 00 01</c> — <b>FOUR</b> bytes. Our
    /// <c>ClientUpdate.NetworkProximityUpdatesComplete</c> has been three bytes with no payload
    /// since it was written; every one of the reference's seven sessions writes a trailing <c>01</c>, and so
    /// does the TS-1087 reference (<c>out\refsessions\20260821-193623\packets.log</c>,
    /// <c>op=1134 len=4 hex=11340001</c>). This is the flag the client's
    /// <c>WaitForWorldReady</c> line calls <c>NetworkProximityUpdatesComplete</c>; a payload-less
    /// packet leaves it reading whatever followed in the buffer. PROVEN, 7/7 + reference.
    /// </summary>
    // ⚠️ MIS A false PAR Z1Emu LE 2026-09-01 — mesure sur CE client, ce jour.
    //
    // Leur commentaire ci-dessus dit « PROVEN, 7/7 + reference ». Sur cette
    // machine, c'est l'inverse qui se verifie : avec le drapeau (4 octets,
    // 11 34 00 01) le client reste bloque sur NetworkProximityUpdateComplete=0
    // et ne renvoie jamais son ClientIsReady #2 — teste quatre fois, dont une
    // avec leur artefact de release, leur config, leurs variables et un
    // magasin de comptes vierge.
    //
    // Z1Emu envoie ce paquet en TROIS octets (schema `0x11 0x34:u16` sans
    // aucun champ) depuis le 2026-08-25, et franchit ce verrou a chaque
    // lancement. L'exact-consume de ce client rend un octet EN TROP aussi
    // fatal qu'un manquant — leur quatrieme octet le fait jeter en silence.
    internal const bool ProximityCompleteHasFlag = false;

    /// <summary>
    /// <c>0f 3f</c> <b>with a u8 sub-opcode</b>: 38 bytes, not 39.
    ///
    /// <para>
    /// Law 2 says the <c>0x0f</c> Character family takes a <b>u8</b> sub, and the reference wire agrees on
    /// every member of it — <c>0f 20</c> WeaponStance is <c>0f 20 | u64 charId | u32</c> = 14 B,
    /// <c>0f 56</c> MovementVersion is 11 B, <c>0f 43</c> PlayWorldCompositeEffect is 34 B, and
    /// <c>0f 3f</c> CharacterStateDelta is <c>0f 3f | u64 x4 | u32</c> = <b>38 B</b>. Ours wrote
    /// the sub as a u16 (<c>0f 3f 00</c>), so every field after the opcode was shifted one byte
    /// right and the trailing u32 ran off the end. The comment in <c>ZoneClientReady</c> claiming
    /// the u16 width was "proven because the world loads" was wrong: the world is released by
    /// <c>05</c> and <c>11 19 00</c>, not by this packet, and a mis-framed packet the client
    /// cannot use is exactly as quiet as one it can. PROVEN, 7/7 + reference (both 38 B).
    /// </para>
    /// </summary>
    internal const bool CharacterStateDeltaU8Sub = true;

    /// <summary>
    /// <c>a7 0a</c>, the 48-byte phase marker, as the FIRST packet of the ClientIsReady reply.
    /// He sends it at three phase boundaries — the head of the ready burst on both gateways, and
    /// immediately before the <c>ee</c>/<c>a7 0d</c> handoff. We already send the third
    /// (<c>ZoneMatchQueue</c>); this adds the first. Bytes PROVEN (10 sends, all identical);
    /// MEANING UNKNOWN, which is why it is a switch of its own.
    /// </summary>
    internal const bool PhaseMarkerAtReady = true;

    /// <summary>
    /// <b>s2c <c>04</c></b> — the server echoing <c>ClientIsReady</c> back at the client, ~0.2 to
    /// 0.6 s after the first <c>05</c>. It opens the reference's second ready sub-burst (the dress, the 172
    /// AddWorldCommand and the account furniture all follow it). One byte, PROVEN 7/7, and the reference's
    /// client does NOT answer it with another ClientIsReady, so it cannot loop. Meaning unknown.
    /// </summary>
    internal const bool EchoClientIsReady = true;

    /// <summary>
    /// <b>The SECOND <c>ZoneDoneSendingInitialData</c></b>, <c>2.0 s</c> after the <c>04</c> echo.
    /// Every one of the reference's seven sessions sends exactly two, at gaps of 1.65 / 1.89 / 2.15 / 2.23 /
    /// 2.26 / 2.37 / 2.41 s from the first (median 2.23). We send one. It re-asserts the client's
    /// <c>InitialZoneDataComplete</c> flag after the burst that follows the release has landed.
    /// PROVEN 7/7. Scheduled on the transport sweep — see <see cref="OnSweep"/>.
    /// </summary>
    internal const bool SecondZoneDoneSendingInitialData = true;

    /// <summary>Milliseconds after the <c>04</c> echo. the reference's median is 2,230 ms.</summary>
    private const int SecondDoneDelayMs = 2000;

    /// <summary>
    /// The four account/HUD packets of the reference's second ready sub-burst, sent verbatim:
    /// <c>88 01</c> SetExperience (55 B), <c>11 48 00</c> UpdateRewardAndGrinderState (5 B),
    /// <c>ac 03</c> SetAccountCurrencyRecord (14 B), <c>11 4e 00</c> ZoneStatus (7 B).
    /// PROVEN 13 / 13 / 13 / 7 sends. <b>These carry the reference's numbers</b> — 52,818 station cash and
    /// the reference's XP row — because the layouts are not established and half a field is worse than none;
    /// see the report's "the reference's numbers, not ours" row.
    /// </summary>
    internal const bool SendAccountFurniture = true;

    /// <summary>
    /// <c>26 09</c> RecipeBase, 936 B verbatim. A static crafting table (item ids only, nothing
    /// per-character), sent once in every ready burst of every session. PROVEN 7/7, byte-identical
    /// across all of them.
    /// </summary>
    internal const bool SendRecipeBase = true;

    /// <summary>
    /// <c>09 51 00</c> Command.DeliveryManagerStatus, 11 B verbatim
    /// (<c>09 51 00 | 00 | u32 2 | u32 0</c> on the menu gateway). PROVEN 7/7.
    /// </summary>
    internal const bool SendDeliveryManagerStatus = true;

    /// <summary>
    /// One <c>cb</c> UpdateWeatherData inside the ClientIsReady reply. He sends the same 153-byte
    /// block 4-11 times per session with no fixed period (1 in the login burst, 1-4 in the ready
    /// burst, the rest scattered); we send exactly one, in the login burst. This adds the ready
    /// one. Bytes are ours already and identical to the reference's; the COUNT is INFERRED, not proven.
    /// </summary>
    internal const bool WeatherInReadyReply = true;

    /// <summary>
    /// <b>GameTimeSync at 10 Hz.</b> the reference's median inter-send gap is <b>100.0 ms</b> on the menu
    /// gateway and <b>96.0 ms</b> on the game gateway, in all seven sessions (189/202/330/344 sends
    /// on 1118, 124/125/126 on 1119). Ours goes out once per 250 ms transport sweep = 4 Hz.
    ///
    /// <para>
    /// <b>How this is implemented, honestly.</b> The 250 ms resend sweep is the only wall-clock
    /// loop in this process and it is the loop that holds the lock making the zone state
    /// single-threaded; adding a 100 ms loop is a transport change and the transport is the scale
    /// agent's file. So the sweep queues however many sends are DUE at 100 ms spacing since the
    /// last one — two or three per sweep — which makes the rate and the count exact and leaves the
    /// delivery clumped. That is observationally the same thing here: <c>cycle_speed</c> is
    /// <c>0.0f</c>, so every one of these packets is byte-identical and the client is being given
    /// a heartbeat, not an animation. the reference wire is clumped too (15 sends inside one 24 ms
    /// aggregation window). Rate PROVEN; sub-sweep spacing INFERRED.
    /// </para>
    /// </summary>
    internal const bool GameTimeSyncTenHz = true;

    /// <summary>
    /// <b>ROUND 33 — the 10 Hz above is a MENU-GATEWAY rate, and the reference implementation's MATCH gateway runs
    /// it 50x slower.</b> The admin capture's zone session
    /// (<c>out\ingest-admin-20260822-part1\packets_1119_53544.log</c>) carries <b>13</b>
    /// <c>1d</c> in 50 s — <c>+15337, +20337, +25337, +30339, +35340, +40348</c> once the login
    /// burst has settled, i.e. one every <b>~5,000 ms (0.2 Hz)</b>, all with the same payload.
    /// Round 28's "10 Hz, all seven sessions" measured the 2026-08-19 capture, whose in-world
    /// gateway 1119 really did carry 124 sends in ~12.5 s; the two captures disagree about the
    /// same server, so the NEWER one wins on the authority ladder (round-33 design, "wire
    /// SHAPE/ORDER: reference implementation live capture, part 1 = newest").
    ///
    /// <para>
    /// Nothing visible rides on the rate. <c>cycle_speed</c> is <c>0.0f</c> and the third field is
    /// <c>true</c>, so every copy is byte-identical and the client's own reader
    /// (<c>FUN_1407d8070</c> → <c>FUN_1414f1bf0</c>, ghidra-knowledge 02) applies the FIRST one
    /// and then refuses to apply any later one at all: the handler skips the time-apply while the
    /// singleton's <c>+0x90</c> "manual/frozen" byte is set, and this packet is what sets it. The
    /// 49 packets per client per 5 s that this removes were pure heartbeat.
    /// </para>
    ///
    /// <para>OFF restores round 28's 100 ms pacing.</para>
    /// </summary>
    internal const bool GameTimeSyncCapturedCadence = true;

    /// <summary>Target period in milliseconds. 100 ms = the reference's 2026-08-19 menu median; 5,000 ms =
    /// the reference's 2026-08-22 admin-capture match cadence (<see cref="GameTimeSyncCapturedCadence"/>).</summary>
    private static int GameTimeSyncPeriodMs => GameTimeSyncCapturedCadence ? 5_000 : 100;

    /// <summary>Never queue more than this many in one sweep, whatever the clock did.</summary>
    private const int GameTimeSyncPerSweepCap = 4;

    /// <summary>
    /// <b>DEFAULT OFF, and this is the one row in the file where that is a judgement rather than
    /// a reading.</b> He sends <c>SendSelfToClient</c> <b>twice</b> per session — once in the login
    /// burst and once again, the same 3,542 bytes, near the head of the ClientIsReady reply — in
    /// all seven sessions. The bytes are proven and the placement is proven.
    ///
    /// <para>
    /// It is off because it is the only addition here that RE-INITIALISES something the client
    /// already holds: SendSelf is the character record, and round 26 spent a whole round proving
    /// how much its framing decides (health bar, EQUIPPED grid, magazine state). Everything else
    /// in this file is additive furniture or a byte-count correction. There is no client available
    /// to this agent today, the payoff is fidelity with nothing visible attached, and the cost of
    /// being wrong is the login the project has click-proven. <b>Flip this first at the next
    /// click-test</b>; it is the reference order, and the same byte array is placed twice exactly the way
    /// <c>ZoneOnLogin.DressBeforeAppearanceTable</c> already places the dress twice.
    /// </para>
    /// </summary>
    internal const bool SendSelfInReadyReply = false;

    /// <summary>The last ClientIsReady index the ready-burst additions fire on. 1 = the menu
    /// loading screen, 2 = the world loading screen; there is no #3 in any recorded session.</summary>
    private const int LastReady = 2;

    // -----------------------------------------------------------------------------------------
    // the reference's bytes, verbatim
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// <c>Experience.SetExperience</c>, <c>88 01</c>, 55 B. 13 sends, one payload.
    /// <c>out\wave20260822-r28\capture-parity\referenceDecode\packets_1118_64205.log</c>.
    /// </summary>
    private static readonly byte[] SetExperienceBytes = Convert.FromHexString(
        "88010300000002000000ae7b00000b02000006000000100000000100000001020000"
            + "000000000b0000000c0000000d0000000e00000001");

    /// <summary><c>ClientUpdate.UpdateRewardAndGrinderState</c>, <c>11 48 00</c>, 5 B. 13 sends.</summary>
    private static readonly byte[] RewardAndGrinderBytes = Convert.FromHexString("1148000101");

    /// <summary>
    /// <c>Currency.SetAccountCurrencyRecord</c>, <c>ac 03</c>, 14 B. 13 sends, one payload:
    /// <c>u32 1 | u32 0x0000ce52 (52,818) | u32 0</c> — the reference's station-cash balance.
    /// </summary>
    private static readonly byte[] AccountCurrencyBytes =
        Convert.FromHexString("ac030100000052ce000000000000");

    /// <summary><c>ClientUpdate.ZoneStatus</c>, <c>11 4e 00</c>, 7 B. 7 sends, one payload.</summary>
    private static readonly byte[] ZoneStatusBytes = Convert.FromHexString("114e0001000000");

    /// <summary>
    /// <c>Command.DeliveryManagerStatus</c>, <c>09 51 00</c>, 11 B. The menu gateway's payload
    /// (<c>00 | u32 2 | u32 0</c>) — the game gateway also sends <c>01 | u32 0 | u32 0</c> and
    /// <c>00 | u32 1 | u32 0</c>, so the field is a real state and this is the menu value.
    /// </summary>
    private static readonly byte[] DeliveryManagerStatusBytes =
        Convert.FromHexString("0951000000020000000000");

    /// <summary>
    /// <c>Recipe.RecipeBase</c>, <c>26 09</c>, <b>936 B</b>, byte-identical in all seven sessions.
    /// Six recipes, item ids only — no character id, no guid, nothing session-scoped, which is why
    /// it can be pasted rather than built.
    /// </summary>
    private static readonly byte[] RecipeBaseBytes = Convert.FromHexString(
        "2609060000004d080000940400002a010000000000009504000001000000010000000600000000000000000100000017"
            + "00000031000000160000000000000003040000f33d0000060000000000000000000000ffffffff170000004d0800009a"
            + "0500009a0400007e020000000000007c0200000100000000000000050000000000000000040000000e0000005a040000"
            + "2f02000000000000573d0000f43d0000010000000000000000000000ffffffff0e000000700000007802000030000000"
            + "00000000c4040000f43d0000050000000000000000000000ffffffff70000000860000008c0200005700000000000000"
            + "8d020000f43d0000010000000000000000000000ffffffff86000000e7050000aa050000d8000000000000009c230000"
            + "f43d0000050000000000000000000000ffffffffe70500009a050000320d0000bb360000ad05000000000000bd360000"
            + "010000000100000002000000000000000003000000860000008c02000057000000000000008d020000f43d0000010000"
            + "000000000000000000ffffffff86000000ab0d0000b73700001d00000000000000b8370000f53d000002000000000000"
            + "0000000000ffffffffab0d0000ac0d0000b9370000a600000000000000ba370000f63d00000400000000000000000000"
            + "00ffffffffac0d0000320d00008a000000882f00007f0200000000000095020000010000000500000004000000000000"
            + "000004000000410000005d0000003202000000000000a62e0000f43d0000010000000000000000000000ffffffff4100"
            + "000070000000780200003000000000000000c4040000f43d0000050000000000000000000000ffffffff700000008600"
            + "00008c02000057000000000000008d020000f43d0000010000000000000000000000ffffffff86000000e7050000aa05"
            + "0000d8000000000000009c230000f43d00000c0000000000000000000000ffffffffe70500008a0000002f0d0000b436"
            + "00009404000000000000c0360000010000000100000003000000000000000002000000770900000e3000001500000000"
            + "0000000b300000f73d00000a0000000000000000000000ffffffff77090000780900000d300000ab000000000000000c"
            + "300000f43d0000010000000000000000000000ffffffff780900002f0d0000770900000e30000015000000000000000b"
            + "3000000100000001000000010000000000000000010000001700000031000000160000000000000003040000f33d0000"
            + "020000000000000000000000ffffffff1700000077090000");

    // -----------------------------------------------------------------------------------------
    // Builders
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// <c>ClientUpdate.NetworkProximityUpdatesComplete</c> — <c>11 34 00 | u8 1</c>.
    /// See <see cref="ProximityCompleteHasFlag"/>.
    /// </summary>
    internal static byte[] NetworkProximityUpdatesComplete()
    {
        var w = new PacketWriter(8);
        w.WriteUInt8(0x11);
        w.WriteUInt8(0x34);
        w.WriteUInt8(0x00);
#pragma warning disable CS0162 // const off-switch
        if (UseProximityFlag)
        {
            w.WriteBool(true);
        }
#pragma warning restore CS0162
        return w.ToArray();
    }

    /// <summary>
    /// <c>Character.CharacterStateDelta</c> — <c>0f 3f | u64 guid1..guid4 | u32 seconds</c>,
    /// 38 bytes. See <see cref="CharacterStateDeltaU8Sub"/> for the byte that came off.
    /// </summary>
    internal static byte[] CharacterStateDelta(ulong characterId)
    {
        var w = new PacketWriter(48);
        w.WriteUInt8(0x0f);
        w.WriteUInt8(0x3f);

#pragma warning disable CS0162 // const off-switch
        if (!UseCharacterStateDeltaU8Sub)
        {
            w.WriteUInt8(0x00);
        }
#pragma warning restore CS0162

        w.WriteUInt64(characterId);             // guid_1
        w.WriteUInt64(0);                       // guid_2
        w.WriteUInt64(0x40000000);              // guid_3
        w.WriteUInt64(0);                       // guid_4
        w.WriteUInt32((uint)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() & 0x7fffffff));
        return w.ToArray();
    }

    // -----------------------------------------------------------------------------------------
    // Effective switches (Enabled && ...), so the master switch is honoured in one place
    // -----------------------------------------------------------------------------------------

    internal static readonly bool UseProximityFlag = Enabled && ProximityCompleteHasFlag;

    internal static readonly bool UseCharacterStateDeltaU8Sub = Enabled && CharacterStateDeltaU8Sub;

    internal static readonly bool UsePhaseMarkerAtReady = Enabled && PhaseMarkerAtReady;

    internal static readonly bool UseClientIsReadyEcho = Enabled && EchoClientIsReady;

    internal static readonly bool UseSecondZoneDone = Enabled && SecondZoneDoneSendingInitialData;

    internal static readonly bool UseAccountFurniture = Enabled && SendAccountFurniture;

    internal static readonly bool UseRecipeBase = Enabled && SendRecipeBase;

    internal static readonly bool UseDeliveryManagerStatus = Enabled && SendDeliveryManagerStatus;

    internal static readonly bool UseWeatherInReadyReply = Enabled && WeatherInReadyReply;

    internal static readonly bool UseGameTimeSyncTenHz = Enabled && GameTimeSyncTenHz;

    internal static readonly bool UseSendSelfInReadyReply = Enabled && SendSelfInReadyReply;

    // -----------------------------------------------------------------------------------------
    // Ready-burst hooks
    // -----------------------------------------------------------------------------------------

    private static bool InReadyWindow(ZoneSession session) =>
        Enabled && session.ClientIsReadyCount >= 1 && session.ClientIsReadyCount <= LastReady;

    /// <summary>
    /// The head of the reference's ClientIsReady reply: <c>a7 0a</c>, then (switched off by default) the second
    /// <c>SendSelfToClient</c>. Prepended in <c>ZoneClientReady.BuildPackets</c>, so it lands ahead
    /// of the round-27 dress exactly as it does on the reference wire.
    /// </summary>
    internal static List<byte[]> ReadyHead(ZoneSession session)
    {
        if (!InReadyWindow(session))
        {
            return [];
        }

        var packets = new List<byte[]>();

        if (UsePhaseMarkerAtReady)
        {
            packets.Add(ZoneMatchQueue.PhaseMarker());
        }

        if (UseSendSelfInReadyReply)
        {
            packets.Add(ZoneSendSelf.Build(session.Character, session));
        }

        return packets;
    }

    /// <summary>
    /// The tail of the reference's FIRST ready sub-burst — the two static tables that sit behind
    /// <c>DoneSendingPreloadCharacters</c> and in front of the <c>04</c> echo.
    /// </summary>
    internal static List<byte[]> ReadyTablesTail(ZoneSession session)
    {
        if (!InReadyWindow(session))
        {
            return [];
        }

        var packets = new List<byte[]>();

        if (UseRecipeBase)
        {
            packets.Add((byte[])RecipeBaseBytes.Clone());
        }

        if (UseDeliveryManagerStatus)
        {
            packets.Add((byte[])DeliveryManagerStatusBytes.Clone());
        }

        return packets;
    }

    /// <summary>
    /// The <c>04</c> echo that opens the reference's SECOND ready sub-burst. Placed immediately in front of
    /// the round-21 menu block (RewardBuffInfo / ContinentBattleInfo / POIChange / 172x
    /// AddWorldCommand / SetSwitch x2), which is exactly where it sits on the reference wire.
    /// </summary>
    internal static List<byte[]> ReadyEcho(ZoneSession session)
    {
        if (!InReadyWindow(session) || !UseClientIsReadyEcho)
        {
            return [];
        }

        ArmSecondZoneDone(session);
        return [[0x04]];
    }

    /// <summary>
    /// The account/HUD furniture that closes the reference's second ready sub-burst, plus the weather re-send.
    /// Appended after the round-21 menu block.
    /// </summary>
    internal static List<byte[]> ReadyFurniture(ZoneSession session)
    {
        if (!InReadyWindow(session))
        {
            return [];
        }

        var packets = new List<byte[]>();

        if (UseWeatherInReadyReply)
        {
            packets.Add(ZoneOnLogin.UpdateWeatherData());
        }

        if (UseAccountFurniture)
        {
            packets.Add((byte[])SetExperienceBytes.Clone());
            packets.Add((byte[])RewardAndGrinderBytes.Clone());
            packets.Add((byte[])AccountCurrencyBytes.Clone());
            packets.Add((byte[])ZoneStatusBytes.Clone());
        }

        Console.WriteLine(
            $"[PARITY] {session.Remote}    ready #{session.ClientIsReadyCount} additions: "
                + $"a7 0a={UsePhaseMarkerAtReady}, SendSelf={UseSendSelfInReadyReply}, "
                + $"RecipeBase={UseRecipeBase}, DeliveryStatus={UseDeliveryManagerStatus}, "
                + $"04 echo={UseClientIsReadyEcho}, furniture={UseAccountFurniture}, "
                + $"weather={UseWeatherInReadyReply}, second 05={UseSecondZoneDone}");

        return packets;
    }

    // -----------------------------------------------------------------------------------------
    // The wall-clock half: the delayed second 05, and GameTimeSync at 10 Hz
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// Per-session timing state. Kept here rather than on <c>ZoneSession</c> so that turning
    /// <see cref="Enabled"/> off leaves not one field of the session object touched. Entries are
    /// dropped for sessions the registry no longer knows about, on the same sweep that walks them.
    /// </summary>
    private sealed class Pending
    {
        public long SecondDoneAt;               // ServerClockMs, 0 = nothing armed
        public long NextGameTimeSyncAt;
    }

    private static readonly Dictionary<ZoneSession, Pending> State = [];

    private static void ArmSecondZoneDone(ZoneSession session)
    {
        if (!UseSecondZoneDone)
        {
            return;
        }

        lock (State)
        {
            if (!State.TryGetValue(session, out Pending? p))
            {
                State[session] = p = new Pending();
            }

            p.SecondDoneAt = ZoneHeartbeat.ServerClockMs + SecondDoneDelayMs;
        }
    }

    /// <summary>
    /// Called from <c>ZoneMenuReplies.OnSweep</c> — i.e. from inside the transport sweep, under
    /// the one lock that makes zone state single-threaded (law 8's clock, the scale agent's loop).
    /// Two jobs: fire the second <c>05</c> when its 2 s is up, and pace GameTimeSync at 10 Hz.
    /// </summary>
    /// <returns><c>true</c> if it has taken responsibility for GameTimeSync this sweep.</returns>
    internal static bool OnSweep(byte[] gameTimeSync)
    {
#pragma warning disable CS0162 // const off-switch
        if (!Enabled)
        {
            return false;
        }
#pragma warning restore CS0162

        long now = ZoneHeartbeat.ServerClockMs;
        ZoneSession[] live = [.. PlayerRegistry.Sessions];

        lock (State)
        {
            // Drop state for sessions that are gone. Cheap: this list is never more than N.
            if (State.Count > live.Length)
            {
                var alive = new HashSet<ZoneSession>(live);

                foreach (ZoneSession dead in State.Keys.Where(s => !alive.Contains(s)).ToList())
                {
                    State.Remove(dead);
                }
            }

            foreach (ZoneSession session in live)
            {
                // Law 6: nothing before the client says its pc-data is ready.
                if (session.ClientIsReadyCount < 1)
                {
                    continue;
                }

                if (!State.TryGetValue(session, out Pending? p))
                {
                    State[session] = p = new Pending { NextGameTimeSyncAt = now };
                }

                if (UseSecondZoneDone && p.SecondDoneAt != 0 && now >= p.SecondDoneAt)
                {
                    p.SecondDoneAt = 0;
                    ZonePacketHandler.PushTo(session, [[0x05]]);
                }

                if (!UseGameTimeSyncTenHz)
                {
                    continue;
                }

                // How many 100 ms slots have elapsed since the last send. Capped, and the clock is
                // pulled forward on a long stall so a paused process cannot owe the client a
                // thousand heartbeats.
                if (p.NextGameTimeSyncAt == 0 || now - p.NextGameTimeSyncAt > 1000)
                {
                    p.NextGameTimeSyncAt = now;
                }

                var due = new List<byte[]>();

                while (now >= p.NextGameTimeSyncAt && due.Count < GameTimeSyncPerSweepCap)
                {
                    due.Add((byte[])gameTimeSync.Clone());
                    p.NextGameTimeSyncAt += GameTimeSyncPeriodMs;
                }

                if (due.Count > 0)
                {
                    ZonePacketHandler.PushTo(session, due);
                }
            }
        }

        return UseGameTimeSyncTenHz;
    }

    // -----------------------------------------------------------------------------------------
    // Boot self-check
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// Rebuilds the two packets in this file that are BUILT rather than pasted and compares them
    /// against the captured wire bytes, so a layout regression is caught at boot rather than by a client
    /// that answers a bad packet with silence (law 10). The pasted ones are reported by length.
    /// </summary>
    public static void SelfCheck()
    {
        Console.WriteLine(
            $"[PARITY] round-28 capture parity: enabled={Enabled}; "
                + $"11 34 00 flag={UseProximityFlag}, 0f 3f u8 sub={UseCharacterStateDeltaU8Sub}, "
                + $"a7 0a at ready={UsePhaseMarkerAtReady}, 04 echo={UseClientIsReadyEcho}, "
                + $"second 05={UseSecondZoneDone} (+{SecondDoneDelayMs} ms), "
                + $"GameTimeSync every {(UseGameTimeSyncTenHz ? GameTimeSyncPeriodMs : 250)} ms "
                + $"(reference implementation-cadence={GameTimeSyncCapturedCadence}), "
                + $"SendSelf at ready={UseSendSelfInReadyReply}");

        Compare("ClientUpdate.NetworkProximityUpdatesComplete 11 34 00",
            NetworkProximityUpdatesComplete(), "11340001");

        // the reference's guid_1 is the SendSelf record id, not the reference's character id, so the compare is on shape:
        // rebuild with the reference's value and the packet must be byte-identical up to the trailing clock.
        byte[] delta = CharacterStateDelta(0xc22611ed7754bcc6);
        byte[] referenceDelta = Convert.FromHexString(
            "0f3fc6bc5477ed1126c200000000000000000000004000000000000000000000000020d61400");

        Console.WriteLine(
            delta.Length == referenceDelta.Length
                && delta.AsSpan(0, 34).SequenceEqual(referenceDelta.AsSpan(0, 34))
                ? $"[PARITY] Character.CharacterStateDelta 0f 3f: {delta.Length} B, "
                    + "byte-identical to the reference wire up to the trailing wall clock"
                : $"[PARITY] ⚠️ Character.CharacterStateDelta 0f 3f: {delta.Length} B vs the reference's "
                    + $"{referenceDelta.Length} B — ours "
                    + $"{Convert.ToHexString(delta).ToLowerInvariant()}");

        Console.WriteLine(
            $"[PARITY] pasted verbatim: RecipeBase 26 09 {RecipeBaseBytes.Length} B "
                + $"(the reference's 936) md5={ZoneMenuReplies.Md5(RecipeBaseBytes)}, SetExperience 88 01 "
                + $"{SetExperienceBytes.Length} B (the reference's 55), SetAccountCurrencyRecord ac 03 "
                + $"{AccountCurrencyBytes.Length} B (the reference's 14, the reference's balance 52,818), "
                + $"UpdateRewardAndGrinderState 11 48 00 {RewardAndGrinderBytes.Length} B (the reference's 5), "
                + $"ZoneStatus 11 4e 00 {ZoneStatusBytes.Length} B (the reference's 7), "
                + $"DeliveryManagerStatus 09 51 00 {DeliveryManagerStatusBytes.Length} B (the reference's 11)"
                + (RecipeBaseBytes.Length == 936
                    && SetExperienceBytes.Length == 55
                    && AccountCurrencyBytes.Length == 14
                    && RewardAndGrinderBytes.Length == 5
                    && ZoneStatusBytes.Length == 7
                    && DeliveryManagerStatusBytes.Length == 11
                        ? " — all MATCH"
                        : " — ⚠️ LENGTH MISMATCH"));
    }

    private static void Compare(string what, byte[] built, string expectedHex)
    {
        byte[] expected = Convert.FromHexString(expectedHex);

        Console.WriteLine(
            built.AsSpan().SequenceEqual(expected)
                ? $"[PARITY] {what}: {built.Length} B, byte-identical to the reference wire"
                : $"[PARITY] ⚠️ {what}: ours {Convert.ToHexString(built).ToLowerInvariant()} "
                    + $"vs captured {expectedHex}");
    }
}
