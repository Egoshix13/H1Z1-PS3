using LoginServer.Data;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// <b>ROUND 29 — THE MEDICAL CAST BAR. The three seconds a bandage is supposed to take.</b>
///
/// <para>
/// <b>What the player sees that he could not see before:</b> clicking a bandage now runs a bar for
/// three seconds (a first aid kit five) with the item's own name on it, the character plays the
/// bandaging animation for exactly that long, and the health only starts moving when the bar
/// finishes. Walking away cancels it and the bandage is <i>not</i> spent. Before this, both were
/// instantaneous: the item vanished on the click and round 28's heal-over-time started counting
/// from a bar nobody ever saw.
/// </para>
///
/// <h3>Why they were instant</h3>
/// <para>
/// The client's own <c>ItemUseOptions.txt</c> gives the rows a KOTK bandage and first aid kit
/// actually carry a <c>BUSY_MSEC</c> of <b>0</b> (option 103 for the bandage is
/// <c>ConsumeItem, NAME_ID 1262, animation 18, BUSY 1000</c>; the kit's 52 and 56 are
/// <c>BUSY 0</c>) — see <c>ZoneItemUse.ClientUseOptions</c>. The client's use bar is therefore
/// zero-length or one second, and it is <b>not</b> where the duration comes from on a real server.
/// The reference drives the bar from the SERVER instead: <c>useConsumable</c> looks the item up in
/// <c>data/useoptions.ts</c>, takes <c>useOption.timeout</c>, and hands it to
/// <c>utilizeHudTimer</c> (zoneserver.ts:9886-9948, :11300-11327):
/// </para>
/// <code>
///   utilizeHudTimer(client, nameId, timeout, animationId, callback)
///     animationId != 0 -> startInteractionTimer  -> CharacterState.InteractionStart
///                                                     { characterId, timeData.duration = timeout,
///                                                       stringId = nameId, animationId }
///     animationId == 0 -> startTimer             -> ClientUpdate.StartTimer { stringId, time }
///     setTimeout(timeout):  callback()           -> useComsumablePass: REMOVE the item, HEAL
///                           then broadcast CharacterState.InteractionStop
/// </code>
/// <para>
/// Two things fall out of that shape and both of them are the bug this file fixes:
/// <b>the item is removed and the heal applied in the CALLBACK</b>, i.e. at the END of the bar,
/// not at the click; and <b>the bar's length is <c>timeData.duration</c></b>, a field this
/// server has always written as zero.
/// </para>
///
/// <h3>Which duration — the reference's, or retail's</h3>
/// <para>
/// They disagree for the bandage and agree for the kit:
/// </para>
/// <list type="bullet">
/// <item>reference <c>data/useoptions.ts</c>: BANDAGE (24) <c>timeout 2000</c>, GAUZE (1751)
/// <c>2000</c>, FIRST_AID (78) <c>timeout 5000</c>, BR med kit (2424) <c>5000</c>.</item>
/// <item>retail Pre-Season 3 (S41, <c>docs\retail-ps3\00-SPEC.md</c>): Field Bandage "10 HP in over
/// 10 seconds, <b>it takes 3 seconds to apply</b>"; Tactical First Aid Kit "60 HP in over 1 minute,
/// <b>it takes 5 seconds to apply</b>".</item>
/// </list>
/// <para>
/// The wave's authority ladder is explicit — <b>GAME NUMBERS: retail PS3 evidence &gt; reference implementation
/// server</b> — so the bar is <see cref="ZoneRetailBalance.Medicals"/>'s <c>ApplySeconds</c>, which
/// is already the number round 28 delays the first heal tick by. The reference's own timeouts are
/// kept one const away (<see cref="UseReferenceTimeouts"/>) so the 1-second difference on the
/// bandage is a bisect and not a rewrite.
/// </para>
///
/// <h3>The heal is not applied twice</h3>
/// <para>
/// Round 28 already delays healing by <c>ApplySeconds</c> inside
/// <see cref="ZoneRetailBalance.BeginHeal"/>. If this file started the cast AND left that delay in
/// place a bandage would take 3 s of bar plus 3 s of nothing. So the cast owns the wind-up: the
/// heal is begun at COMPLETION, through <see cref="ZoneRetailBalance.BeginHealNow"/>, whose first
/// tick is immediate. With <see cref="MedicalCastBar"/> off, nothing here runs and round 28's
/// arithmetic is untouched.
/// </para>
///
/// <h3>Cancelling — exactly the reference's rules, and no more</h3>
/// <list type="bullet">
/// <item><b>Movement</b> cancels. The reference records <c>client.posAtTimerStart</c> in
/// <c>utilizeHudTimer</c> and both position-update handlers call
/// <c>stopHudTimer</c> when <c>!isPosInRadius(1, position, posAtTimerStart)</c>
/// (zonepackethandlers.ts:1991-2002 and :2358-2369). One unit. PORTED.</item>
/// <item><b>Firing</b> cancels — <c>handleWeaponFire</c> calls <c>this.stopHudTimer(client)</c>
/// on every shot (zoneserver.ts:11073). PORTED, one line in <c>ZoneCombat.OnFire</c>.</item>
/// <item><b>Death</b> cancels, because <c>ZoneClient2016.clearHudTimer</c> runs on the respawn
/// path (classes/zoneclient.ts:210-213). PORTED through <see cref="ResetFor"/>.</item>
/// <item><b>Taking damage does NOT cancel.</b> Nothing in the reference stops a HUD timer on
/// damage — <c>character.damage</c> never touches <c>hudTimer</c>. Not implemented, deliberately,
/// and stated here rather than invented.</item>
/// <item><b>Moving an item</b> cancels on the reference (<c>MoveItem</c>,
/// zonepackethandlers.ts:3387). NOT ported: that is <c>ZoneInventory</c>'s file, and a cast that
/// survives a drag is a cosmetic difference, not a damage one.</item>
/// </list>
///
/// <h3>One consequence worth knowing before the click test</h3>
/// <para>
/// While a HUD timer runs, the client refuses to build a right-click menu at all —
/// <c>FUN_1405bd450</c> tests <c>pcData+0xd388 == 0</c> first and clears the datasource otherwise,
/// and the per-option predicate <c>FUN_1405b8470</c> hides every row on the same dword
/// (<c>ZoneLoot.PairInteractionStop</c>'s remarks). So for the three seconds a bandage is applying,
/// right-clicking an item does nothing. That is the client's own rule, it is what retail does, and
/// it is the reason <see cref="Complete"/> and <see cref="Cancel"/> both ALWAYS send the Stop.
/// </para>
/// </summary>
internal static class ZoneMedical
{
    // =============================================================================================
    //  SWITCHES
    // =============================================================================================

    /// <summary>
    /// <b>THE SWITCH. Default ON.</b> False: round 28 exactly — the item is spent on the click, the
    /// InteractionStart/Stop pair goes out with a zero duration, and
    /// <see cref="ZoneRetailBalance.BeginHeal"/> delays the first tick itself.
    /// </summary>
    internal static readonly bool MedicalCastBar = true;

    /// <summary>
    /// The bisect for the one number the two sources disagree on. False (default): the retail apply
    /// times, 3 s bandage / 5 s kit. True: the reference's own <c>useoptions.ts</c> timeouts,
    /// 2 s bandage / 5 s kit.
    /// </summary>
    internal static readonly bool UseReferenceTimeouts = false;

    /// <summary>
    /// <c>isPosInRadius(1, …)</c> — the reference's own cancel radius, in world units
    /// (zonepackethandlers.ts:1993-1999).
    /// </summary>
    internal const double CancelRadiusUnits = 1.0;

    /// <summary>
    /// The reference's <c>data/useoptions.ts</c> <c>timeout</c> per item, in milliseconds. Used
    /// only when <see cref="UseReferenceTimeouts"/> is on; carried always so the report and the
    /// self-test can state both numbers.
    /// </summary>
    internal static readonly IReadOnlyDictionary<uint, int> ReferenceTimeoutMs =
        new Dictionary<uint, int>
        {
            [24] = 2000,     // UseOptions[6]  BANDAGE
            [1751] = 2000,   // UseOptions[7]  GAUZE
            [2214] = 2000,   // UseOptions[8]  BANDAGE_DRESSED
            [78] = 5000,     // UseOptions[5]  FIRST_AID
            [2423] = 3000,   // KOTK Field Bandage
            [2424] = 5000,   // KOTK Tactical First Aid Kit
            [3375] = 1000,   // KOTK Procoagulant
        };

    // =============================================================================================
    //  STATE
    // =============================================================================================

    private sealed class Cast
    {
        public required ulong ItemGuid { get; init; }

        public required uint ItemDefinitionId { get; init; }

        public required string Name { get; init; }

        public required int DurationMs { get; init; }

        public required long DueAtMs { get; init; }

        public required float StartX { get; init; }

        public required float StartY { get; init; }

        public required float StartZ { get; init; }
    }

    private static readonly Dictionary<ZoneSession, Cast> Casts = [];

    /// <summary>How many casts are running. For the self-tests and the status line.</summary>
    internal static int Running => Casts.Count;

    // =============================================================================================
    //  THE CAST
    // =============================================================================================

    /// <summary>
    /// The bar's length for an item, in milliseconds, or 0 when this item has no cast at all.
    /// Retail's apply time by default; the reference's <c>useOption.timeout</c> under
    /// <see cref="UseReferenceTimeouts"/>.
    /// </summary>
    internal static int DurationMsFor(uint itemDefinitionId)
    {
        if (UseReferenceTimeouts)
        {
            return ReferenceTimeoutMs.TryGetValue(itemDefinitionId, out int ms) ? ms : 0;
        }

        return ZoneRetailBalance.MedicalFor(itemDefinitionId) is { } row
            ? (int)Math.Round(row.ApplySeconds * 1000)
            : 0;
    }

    /// <summary>
    /// <b>The whole of the medical fork.</b> Called from <c>ZoneItemUse.Consume</c> instead of
    /// removing the item and healing.
    ///
    /// <para>
    /// Returns the packets to send — one <c>CharacterState.InteractionStart</c> carrying the
    /// duration, the item's own <c>NAME_ID</c> as the label and the use option's own animation —
    /// or <c>null</c> when this item has no cast, in which case the caller does what it always did.
    /// </para>
    /// </summary>
    /// <param name="session">Who clicked.</param>
    /// <param name="itemGuid">The instance clicked, NOT spent yet.</param>
    /// <param name="itemDefinitionId">Its definition.</param>
    /// <param name="animationId">
    /// <c>INTERACTION_ANIMATION_ID</c> of the use option the client sent — the same value
    /// <c>ZoneItemUse</c> already passes to <c>ZoneLoot.Interaction</c>. The reference passes the
    /// client's own <c>animationId</c> through <c>useConsumable</c> unchanged
    /// (zonepackethandlers.ts:3077).
    /// </param>
    internal static List<byte[]>? BeginCast(
        ZoneSession session, ulong itemGuid, uint itemDefinitionId, uint animationId)
    {
        if (!MedicalCastBar)
        {
            return null;
        }

        int duration = DurationMsFor(itemDefinitionId);

        if (duration <= 0)
        {
            return null;
        }

        // A second click while a bar is running replaces it, which is what clearTimeout does in
        // utilizeHudTimer (zoneserver.ts:11312-11314). Nothing has been spent, so nothing is lost.
        if (Casts.ContainsKey(session))
        {
            Casts.Remove(session);
        }

        string name = ZoneRetailBalance.MedicalFor(itemDefinitionId)?.Name
            ?? $"item {itemDefinitionId}";

        // stringId = the ITEM's NAME_ID, exactly as useConsumable passes itemDef.NAME_ID. The
        // bar's label is the item's name, not the menu row's verb.
        uint nameId = GameData.ItemColumn(itemDefinitionId, "NAME_ID", 0);

        Casts[session] = new Cast
        {
            ItemGuid = itemGuid,
            ItemDefinitionId = itemDefinitionId,
            Name = name,
            DurationMs = duration,
            DueAtMs = ZoneHeartbeat.ServerClockMs + duration,
            StartX = session.PlayerX,
            StartY = session.PlayerY,
            StartZ = session.PlayerZ,
        };

        Console.WriteLine(
            $"[MEDICAL] {session.Remote} begins {name} ({itemDefinitionId}) — cast bar "
                + $"{duration} ms, stringId {nameId}, animation {animationId}"
                + $"{(UseReferenceTimeouts ? " [reference timeout]" : " [retail apply time]")}"
                + ". The item is NOT spent yet and the heal has NOT started.");

        return [InteractionStart(session.Character.CharacterId, duration, nameId, animationId)];
    }

    // =============================================================================================
    //  THE PUMP
    // =============================================================================================

    /// <summary>
    /// One tick of every running cast: finish the ones that are due, cancel the ones whose owner
    /// walked away. Driven from <c>ZoneCombat.PumpTimers</c>, i.e. from the inbound packet path,
    /// for exactly the reason the reload timer and the bleed drain live there — this server has no
    /// timer thread and the outbound queues are owned by the UDP receive thread.
    /// </summary>
    internal static void Pump(ZoneSession session)
    {
        if (!MedicalCastBar || !Casts.TryGetValue(session, out Cast? cast))
        {
            return;
        }

        double dx = session.PlayerX - cast.StartX;
        double dy = session.PlayerY - cast.StartY;
        double dz = session.PlayerZ - cast.StartZ;

        if (Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz)) > CancelRadiusUnits)
        {
            Cancel(session, $"moved more than {CancelRadiusUnits:0.#} unit from where it started");
            return;
        }

        if (ZoneHeartbeat.ServerClockMs >= cast.DueAtMs)
        {
            Complete(session, cast);
        }
    }

    /// <summary>
    /// The bar finished: spend the item, start the heal with no further wind-up, stop the timer.
    /// This is <c>useComsumablePass</c> plus <c>utilizeHudTimer</c>'s trailing
    /// <c>InteractionStop</c>, in the reference's own order (remove, then heal).
    /// </summary>
    private static void Complete(ZoneSession session, Cast cast)
    {
        foreach (byte[] packet in CompleteInto(session, cast))
        {
            ZonePacketHandler.PushTo(session, [packet]);
        }
    }

    /// <summary>
    /// <b>SELF-TESTS ONLY.</b> Finishes a running cast at once and RETURNS its packets instead of
    /// pushing them, so an offline check can assert on the finished state without a clock — the
    /// same shape, and for the same reason, as <see cref="ZoneRetailBalance.CompleteHealNow"/>.
    /// An empty list when nothing is casting, which is what it returns whenever
    /// <see cref="MedicalCastBar"/> is off.
    /// </summary>
    internal static List<byte[]> CompleteCastNow(ZoneSession session)
    {
        if (!MedicalCastBar || !Casts.TryGetValue(session, out Cast? cast))
        {
            return [];
        }

        return CompleteInto(session, cast);
    }

    private static List<byte[]> CompleteInto(ZoneSession session, Cast cast)
    {
        Casts.Remove(session);

        var packets = new List<byte[]>();

        if (!ZoneInventory.TryRemove(session, cast.ItemGuid, 1, out List<byte[]> removal))
        {
            // The item went away under the bar — dropped, moved, or the stack was spent elsewhere.
            // Nothing is healed for an item that is not there, and the timer still has to stop or
            // the client's right-click menu stays dead for the rest of the session.
            Console.WriteLine(
                $"[MEDICAL] {session.Remote} {cast.Name} finished but the item "
                    + $"0x{cast.ItemGuid:x16} is no longer carried — no heal, timer stopped");
            return [ZoneLoot.InteractionStop(session.Character.CharacterId)];
        }

        packets.AddRange(removal);

        bool healing = ZoneRetailBalance.BeginHealNow(session, cast.ItemDefinitionId);

        packets.Add(ZoneLoot.InteractionStop(session.Character.CharacterId));

        Console.WriteLine(
            $"[MEDICAL] {session.Remote} {cast.Name} APPLIED after {cast.DurationMs} ms — item "
                + $"spent, InteractionStop sent, heal "
                + (healing ? "running (first tick now)" : "NOT started (no retail row)")
                + $", health {session.Match.Health}/{ZoneMatch.FullHealth}");

        return packets;
    }

    /// <summary>
    /// The bar was interrupted. <c>stopHudTimer</c> (zoneserver.ts:11278-11295): the callback never
    /// runs, so <b>the item is not spent and nothing is healed</b>, and the client is told the
    /// timer is over.
    /// </summary>
    internal static void Cancel(ZoneSession session, string why)
    {
        if (!Casts.TryGetValue(session, out Cast? cast))
        {
            return;
        }

        Casts.Remove(session);

        Console.WriteLine(
            $"[MEDICAL] {session.Remote} {cast.Name} CANCELLED — {why}. The item is NOT spent "
                + "(the reference's callback never fires either).");

        ZonePacketHandler.PushTo(session, [ZoneLoot.InteractionStop(session.Character.CharacterId)]);
    }

    /// <summary>
    /// <b>ONE LINE FROM <c>ZoneCombat.OnFire</c>.</b> <c>handleWeaponFire</c> calls
    /// <c>this.stopHudTimer(client)</c> before it does anything else with the shot
    /// (zoneserver.ts:11073), so shooting mid-bandage cancels the bandage.
    /// </summary>
    internal static void CancelOnFire(ZoneSession session) => Cancel(session, "fired a weapon");

    /// <summary>
    /// Death and respawn drop the bar without a packet — the client is being torn down anyway, and
    /// <c>ZoneClient2016.clearHudTimer</c> does exactly this much on the reference
    /// (classes/zoneclient.ts:210-213). Called from <c>ZoneCombat.ResetFor</c>.
    /// </summary>
    internal static void ResetFor(ZoneSession session) => Casts.Remove(session);

    // =============================================================================================
    //  WIRE
    // =============================================================================================

    /// <summary>
    /// <c>CharacterState.InteractionStart</c> (<c>d0 02</c>) <b>with a real duration</b>.
    ///
    /// <para>
    /// Byte-for-byte the same 67-byte packet <see cref="ZoneLoot.InteractionStart"/> writes — this
    /// is deliberately a second writer rather than a change to that one, because <c>ZoneLoot.cs</c>
    /// belongs to another agent this round. The three fields it fills that the loot writer leaves
    /// zero are read straight off the 1087 schema
    /// (<c>ClientProtocol_1087/characterState.ts:33-49</c> plus
    /// <c>shared.ts:3612-3635 interactionTimerSchema</c>):
    /// </para>
    /// <code>
    ///   d0 02                                  2
    ///   u64 characterId                        2   (offset 2)
    ///   timeData.duration        u32          10   &lt;-- the length of the bar, in ms
    ///   timeData.unknownDword2   u32          14
    ///   timeData.unknownQword1   u64          18
    ///   unknownQword2            u64          26
    ///   unknownDword3            u32          34
    ///   stringId                 u32          38   &lt;-- the label: the item's NAME_ID
    ///   animationId              u32          42   &lt;-- what ZoneLoot already writes here
    ///   extraData 4 x u32                     46
    ///   UseOptionItemId  string (u32 len = 0) 62
    ///   useOptionString  nullstring (00)      66
    ///                                       = 67
    /// </code>
    /// <para>
    /// Offsets 42 and 67 are cross-checked by the loot writer, which was oracle-verified against
    /// <c>tools/tsoracle/inventory/pack.js</c> and puts the animation id at exactly 42 in exactly
    /// 67 bytes. <see cref="SelfCheck"/> asserts the two writers agree everywhere except the two
    /// dwords this one fills.
    /// </para>
    /// </summary>
    internal static byte[] InteractionStart(
        ulong characterId, int durationMs, uint stringId, uint animationId)
    {
        var w = new PacketWriter(72);

        w.WriteUInt8(0xd0);
        w.WriteUInt8(0x02);
        w.WriteUInt64(characterId);

        w.WriteUInt32((uint)Math.Max(durationMs, 0));   // timeData.duration      offset 10
        w.WriteUInt32(0);                               // timeData.unknownDword2 offset 14
        w.WriteUInt64(0);                               // timeData.unknownQword1 offset 18
        w.WriteUInt64(0);                               // unknownQword2          offset 26
        w.WriteUInt32(0);                               // unknownDword3          offset 34
        w.WriteUInt32(stringId);                        // stringId               offset 38
        w.WriteUInt32(animationId);                     // animationId            offset 42

        // extraData (4 x u32), UseOptionItemId (u32 length 0), useOptionString (one NUL): 21 bytes,
        // exactly the tail ZoneLoot.InteractionStart writes.
        for (int i = 0; i < 21; i++)
        {
            w.WriteUInt8(0);
        }

        byte[] packet = w.ToArray();

        if (packet.Length != 67)
        {
            Console.WriteLine(
                $"[MEDICAL] ⚠️ InteractionStart is {packet.Length} bytes, expected 67");
        }

        return packet;
    }

    // =============================================================================================
    //  SELF-CHECK
    // =============================================================================================

    /// <summary>
    /// Offline, no socket, no sessions: the durations, and that this writer is byte-identical to
    /// the oracle-verified loot writer wherever it writes the same values.
    /// </summary>
    internal static bool SelfCheck()
    {
        var failures = new List<string>();

        // (1) The two writers must agree byte-for-byte when the duration and stringId are zero —
        //     which is the whole proof that the fields this one fills are at the right offsets.
        byte[] mine = InteractionStart(0x1122334455667788UL, 0, 0, 18);
        byte[] loot = ZoneLoot.InteractionStart(0x1122334455667788UL, 18);

        if (!mine.AsSpan().SequenceEqual(loot))
        {
            failures.Add(
                "the medical InteractionStart is not byte-identical to ZoneLoot's when the "
                    + $"duration is 0: {Convert.ToHexString(mine)} vs {Convert.ToHexString(loot)}");
        }

        // (2) The duration must land at offset 10 and the stringId at 38, and nowhere else.
        byte[] timed = InteractionStart(0, 3000, 1262, 18);

        if (BitConverter.ToUInt32(timed.AsSpan(10, 4)) != 3000)
        {
            failures.Add("timeData.duration is not at offset 10");
        }

        if (BitConverter.ToUInt32(timed.AsSpan(38, 4)) != 1262)
        {
            failures.Add("stringId is not at offset 38");
        }

        if (BitConverter.ToUInt32(timed.AsSpan(42, 4)) != 18)
        {
            failures.Add("animationId moved off offset 42 — the loot writer's oracle-verified slot");
        }

        // (3) The numbers themselves. Retail by default; the reference's under the bisect.
        int bandage = DurationMsFor(24);
        int kit = DurationMsFor(78);
        int fieldBandage = DurationMsFor(2423);
        int tacticalKit = DurationMsFor(2424);
        int procoagulant = DurationMsFor(3375);
        int expectedBandage = UseReferenceTimeouts ? 2000 : 3000;
        int expectedKit = 5000;

        if (MedicalCastBar && bandage != expectedBandage)
        {
            failures.Add($"the bandage's cast is {bandage} ms, expected {expectedBandage}");
        }

        if (MedicalCastBar && kit != expectedKit)
        {
            failures.Add($"the first aid kit's cast is {kit} ms, expected {expectedKit}");
        }

        if (MedicalCastBar
            && (fieldBandage != 3000 || tacticalKit != 5000 || procoagulant != 1000))
        {
            failures.Add(
                "the KOTK medical casts are not Field Bandage 3000 / TFAK 5000 / "
                    + $"Procoagulant 1000 ms: {fieldBandage}/{tacticalKit}/{procoagulant}");
        }

        // (4) A gun is not a medical item and must never open a bar.
        if (DurationMsFor(10) != 0 || DurationMsFor(1374) != 0)
        {
            failures.Add("a weapon opens a medical cast bar");
        }

        Console.WriteLine(
            failures.Count == 0
                ? $"[MEDICAL] self-check: MedicalCastBar={MedicalCastBar} "
                    + $"UseReferenceTimeouts={UseReferenceTimeouts} — bandage 24 {bandage} ms, "
                    + $"gauze 1751 {DurationMsFor(1751)} ms, first aid kit 78 {kit} ms, BR kit 2424 "
                    + $"{DurationMsFor(2424)} ms; InteractionStart 67 B with duration@10 "
                    + "stringId@38 animationId@42, byte-identical to the oracle-verified loot "
                    + $"writer at duration 0; cancel radius {CancelRadiusUnits:0.#} u "
                    + "(movement and firing cancel, damage does not — the reference cancels on "
                    + "neither)."
                : $"[MEDICAL] self-check FAILED, {failures.Count} problem(s)");

        foreach (string f in failures)
        {
            Console.WriteLine($"[MEDICAL]   FAIL {f}");
        }

        return failures.Count == 0;
    }

    /// <summary>Drops every running cast without sending anything — for the offline probes.</summary>
    internal static void ResetForTest() => Casts.Clear();

    /// <summary>
    /// <b>SELF-TESTS ONLY.</b> Brings a running cast due NOW so an offline check can watch it
    /// complete without waiting three seconds.
    /// </summary>
    internal static bool ForceDueForTest(ZoneSession session)
    {
        if (!Casts.TryGetValue(session, out Cast? cast))
        {
            return false;
        }

        Casts[session] = new Cast
        {
            ItemGuid = cast.ItemGuid,
            ItemDefinitionId = cast.ItemDefinitionId,
            Name = cast.Name,
            DurationMs = cast.DurationMs,
            DueAtMs = ZoneHeartbeat.ServerClockMs - 1,
            StartX = cast.StartX,
            StartY = cast.StartY,
            StartZ = cast.StartZ,
        };

        return true;
    }
}
