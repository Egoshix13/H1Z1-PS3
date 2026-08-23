namespace LoginServer.Zone;

/// <summary>
/// Proximity streaming, and the gate that decides when a client is allowed to be sent anything
/// at all.
///
/// <para>
/// <b>THE GATE IS THE POINT OF THIS FILE.</b> Entities sent while the 2017 client is still on a
/// loading screen are silently DISCARDED — and the server, having sent them, marks them spawned
/// and never sends them again. One bad first pass leaves the world empty for the whole session,
/// with a server log full of successful sends and a client standing in an empty field. The
/// reference paid for this twice: findings entry 39 documents the discard window, and
/// <c>zoneserver.ts:1843-1881</c> carries a whole second-chance rescan built to survive it.
/// </para>
/// <para>
/// So nothing here sends an entity until the session is RELEASED, and release needs two
/// independent proofs that the client is really in Z2:
/// </para>
/// <list type="number">
/// <item>
/// The post-zone <c>ClientIsReady</c> — the SECOND one. The Solo load is two-stage, one per
/// load, and #2 is the arrival in Z2. This is the reference's <c>worldTransferSent</c> /
/// <c>!isLoading</c> pair (worldStreamingAllowed, zoneserver.ts:6442-6445).
/// </item>
/// <item>
/// A short run of in-world position updates AFTER that. A position update proves the character
/// exists, is in the new world and is being simulated — the same argument, and the same trigger,
/// the movement-speed fix uses, for the same reason: updates already in flight when the transfer
/// burst went out belong to the character that no longer exists.
/// </item>
/// </list>
/// <para>
/// The reference's own release pipeline sits on top of the same two facts, so this is a port of
/// its shape rather than a local invention. What is deliberately NOT ported is the +10s
/// second-chance rescan: that exists to re-send entities the reference pushes DURING the loading
/// window (its <c>atRiskSpawns</c> set), and by construction this server pushes none. If the
/// world ever comes up empty in a run whose log shows sends, that rescan is the first thing to
/// port — the mechanism is described at zoneserver.ts:1843.
/// </para>
///
/// <para>
/// <b>Streaming.</b> Every entity carries its own render distance (items 150, doors 150, vehicles
/// 310 — see <see cref="WorldEntity.RenderDistance"/>). A pass sends what is in range and has not
/// been sent, up to <see cref="SendBudgetPerPass"/>, nearest first; it removes what has drifted
/// past <c>renderDistance × 1.2</c>. The 20% hysteresis band is the reference's and is
/// load-bearing — with identical spawn and despawn radii, entities on the boundary flap in and
/// out on every pass while the player stands still.
/// </para>
/// </summary>
internal static class ZoneWorldStream
{
    /// <summary>
    /// The client is in the playable world once it has asked ClientIsReady twice. Same constant,
    /// same reasoning as <c>ZonePacketHandler.InWorldClientIsReadyCount</c> — kept here rather
    /// than shared because these two gates are allowed to diverge (the speed fix could move
    /// earlier; entity release must not).
    /// </summary>
    private const int InWorldClientIsReadyCount = 2;

    /// <summary>
    /// In-world position updates to let pass before the FIRST entity is sent. At the client's
    /// ~10-20 Hz that is roughly half a second past the second load — long enough to be clear of
    /// the discard window, short enough that loot is on the ground before the player has walked
    /// anywhere.
    ///
    /// <para>
    /// The movement-speed fix waits 30 for the same reason. It can afford to: a late speed
    /// correction is invisible, a late world is not.
    /// </para>
    /// </summary>
    private const int ReleaseDelaySamples = 10;

    /// <summary>
    /// Entities per pass. From the reference's <c>spawnCellObjectsForClient</c>
    /// (zoneserver.ts:6809): <c>ping &gt; 300 ? 10 : ping &gt; 100 ? 25 : 50</c>, yielding to the
    /// event loop between batches "so ACKs can flow back before the SOE output window fills up".
    /// 50 is the healthy-ping figure; this server has no per-client ping measurement yet, so it
    /// takes the one value rather than guessing at a ladder.
    ///
    /// <para>
    /// <b>Why a budget at all.</b> At the Z2 spawn there are ~308 items and ~80 doors inside 150
    /// units. Pushing 388 adds into one datagram train is exactly the burst that the 2017 client
    /// eats during zoning, and it is a hard SOE fragmentation problem even when it does not.
    /// Spread over passes at 10-20 Hz the same world lands in well under a second.
    /// </para>
    /// </summary>
    internal const int StreamBudgetPerSweep = 50;

    /// <summary>
    /// <b>OFF-SWITCH (round 21).</b> True: a sweep's candidates are strict nearest-first, with kind
    /// used only for an exact-distance tie. False: preserve the order returned by
    /// <c>ZoneWorldObjects.Near</c> unchanged.
    ///
    /// <para>
    /// Turn it off if a click test shows entities arriving in an order that surprises the client's
    /// item manager. Nothing in the 1087 readers depends on arrival order — a lightweight add is
    /// self-contained — but "nothing depends on it" is a claim about decompiles, and this is the
    /// one line that unmakes it. See <see cref="ZoneStreamPacing.Order"/>.
    /// </para>
    /// </summary>
    internal static readonly bool NearestFirst = true;

    /// <summary>
    /// <b>OFF-SWITCH (round 22) — send <c>Character.RemovePlayer</c> for entities that have
    /// drifted out of range.</b> <c>false</c> (recommended): the world stream never un-sends an
    /// entity; the client keeps what it was given and culls it with its own renderer. <c>true</c>:
    /// the pre-round-22 behaviour, a <c>Character.RemovePlayer</c> per entity past
    /// <c>renderDistance x 1.2</c>.
    ///
    /// <para>
    /// <b>THE EVIDENCE, and this is the one thing this server sends in an object-free field that
    /// the reference implementation's live server never sends at all.</b>
    /// </para>
    /// <list type="number">
    /// <item><b>The capture.</b> <c>research/zonedecode_entities\opcode_census.txt</c> is a
    /// census of every packet in all SEVEN captured SOE sessions of the reference implementation's live 2017 server,
    /// three of them in-world with the player walking (2,593 <c>PlayerUpdatePosition</c>, 968 /
    /// 963 / 526 per session). <c>cCharacterPacketIdRemovePlayer</c> does not appear in it ONCE,
    /// in either direction. He streams 61 <c>AddLightweightNpc</c> across all seven sessions and
    /// un-sends none of them.</item>
    /// <item><b>Our click test, 2026-08-20 19:35.</b> The session sent exactly EIGHT
    /// <c>0f 01</c> packets (<c>a retained server log</c> lines 16746, 17070, 17085, 17100, 17101 for
    /// the five spawn-area doors, plus three earlier). Those five went out between 19:44:59 and
    /// 19:45:04 as the player walked out of the arrival area, and they took the client's world to
    /// <c>spawned total 2</c>. The client's own log agrees to the second:
    /// <c>client/Logs\H1Z1 PlayClient (Live).log</c> lines 270-274, five
    /// <c>Despawn() fade time for "Doors_Industrial_01.adr"</c> at 19:44:59-19:45:04. For the next
    /// ~60 seconds the server sent NOTHING but <c>GameTimeSync</c> and pings, and the user's
    /// report for that session is "the player model disappears when it doesn't have objects around
    /// it". The despawn burst is the only server event in the window.</item>
    /// <item><b>The client does not need us to.</b> The same run's
    /// <c>client/GameMessages.log</c> holds 2,058 <c>Despawn()</c> lines (686 events, every
    /// line is logged three times) against those eight server removes: the 1087 client culls
    /// distant entities with its own renderer and always did. Un-sending them is work we do that
    /// nothing asked for.</item>
    /// <item><b>The one thing that argues the other way</b> is the TypeScript reference, whose
    /// <c>removeOutOfDistanceEntities</c> (zoneserver.ts:11791, 6208-6225) this file is a port of.
    /// Law 1 puts the capture above the TypeScript, and the <c>kotkgasmanager.ts</c> and
    /// <c>pGetLightweightPC</c> divergences are two earlier cases where the reference's SOURCE and the reference's RUNNING
    /// BINARY disagreed and the binary won.</item>
    /// </list>
    /// <para>
    /// <b>What it costs.</b> The client accumulates entities it has walked away from for the life
    /// of the session — bounded by the ~26,000 entities in the Z2 census, at ~194 B each on the
    /// wire, and each one was going to be sent once anyway. The one behaviour that genuinely
    /// changes is that an entity is now sent to a client exactly once per session instead of once
    /// per approach, which is strictly less traffic. Pickups are UNAFFECTED: a claimed item is
    /// removed through <c>ZonePacketHandler.DespawnClaimed</c> / <c>ZoneLoot</c>, a different path
    /// that this switch does not touch and that the captured reference server does have an equivalent of.
    /// </para>
    /// <para>
    /// <b>Flip it back to <c>true</c> in one line</b> if the click test shows the world filling up
    /// with entities that should be gone, or if the model still vanishes — in which case the
    /// despawn burst is exonerated and the next lever is the <c>[WORLD] cell-empty</c> fingerprint
    /// this file now prints.
    /// </para>
    /// <para>
    /// <b>⚠️ ROUND 27 — THE ORACLE CONTRADICTS THE CAPTURE THIS SWITCH RESTS ON, and the next
    /// round should decide it deliberately rather than inherit it.</b> The evidence above is the
    /// reference implementation capture: 61 <c>AddLightweightNpc</c> and zero removes across seven sessions. The
    /// 2026-08-21 19:36 reference session is a hundred times the sample and says the opposite —
    /// <b>1,350 adds, 570 <c>Character.RemovePlayer</c>, 1,075 distinct entities of which 253 were
    /// added MORE THAN ONCE</b> (measured: <c>out/wave20260821-r27/door-render/reference-churn.txt</c>).
    /// The reference despawns on range and re-adds on re-approach, continuously. 61 adds is simply
    /// too small a world sample to have shown a despawn.
    /// </para>
    /// <para>
    /// <b>It is left FALSE this round on purpose</b>, because round 27's door work already removes
    /// one packet from the door stream and two variables in one click test cannot be told apart.
    /// What it is NOT is an entity-count problem: peak concurrent spawned entities is <b>831 on
    /// the reference</b> against 671 on ours, so "the client is saturated" is refuted — if
    /// despawn matters here it is because a re-add gives the client a second chance to BUILD an
    /// actor it failed to build the first time, which is a rendering argument, not a budget one.
    /// </para>
    /// </summary>
    internal const bool DespawnOutOfRange = false;

    /// <summary>
    /// Bytes a single sweep may put on the wire, on top of the
    /// <see cref="StreamBudgetPerSweep"/> entity count.
    ///
    /// <para>
    /// The reference budgets in ENTITIES because every entity it spawns costs about the same. So
    /// does this server today — measured 2026-08-21, a lightweight add is 194 B (loot) or 195 B
    /// (door), so 50 entities is 9,713 B and the byte cap never binds. It exists for the case the
    /// entity cap cannot see: a sweep that happens to catch several vehicles, which cost 240 B
    /// lightweight PLUS a 301 B full struct each — 50 of those is 27 KB, nearly three times the
    /// loot figure, in one reply. 12,000 B is 50 loot adds plus a comfortable margin, and it is a
    /// CEILING, not a target: it can only ever cut a sweep short, never lengthen one.
    /// </para>
    /// <para>
    /// The cap is applied AFTER the packet is built and counted, so it never splits an entity's
    /// packets across sweeps — a vehicle's lightweight and full always travel together, which is
    /// the ordering the client's transientId match requires.
    /// </para>
    /// <para>
    /// <b>ROUND 25 — 12,000 raised to 22,000 (interaction-oracle), one constant.</b> An entity is
    /// no longer 194 B: it is 194 plus its two <see cref="ZoneReplication"/> components (124 + 62),
    /// so 380 B for loot and 391 B for a door. At 12,000 the BYTE cap started binding at ~31
    /// entities and quietly became the real budget, cutting the streaming rate by a third and
    /// turning "the world fills in" into "the world trickles in" — a regression nobody would have
    /// connected to the interaction prompt. 22,000 restores the intent stated above: 50 loot adds
    /// with their components is 19,000 B, so the ENTITY cap binds again, while a sweep of 50
    /// vehicles (27 KB) is still cut short. Set it back to 12,000 together with
    /// <c>ZoneReplication.Enabled = false</c> to get round 24's streaming exactly.
    /// </para>
    /// </summary>
    internal const int StreamBudgetBytesPerSweep = 22_000;

    /// <summary>
    /// Everything inside this radius is sent SYNCHRONOUSLY in the release reply itself, exempt
    /// from <see cref="StreamBudgetPerSweep"/>, so the player never lands in a spot that looks
    /// empty.
    ///
    /// <para>
    /// 64 units is two grid cells of the world index (<c>ZoneWorldObjects.CellSize</c> = 128) and
    /// comfortably past anything a player can see detail on at the arrival point. Measured at the
    /// Z2 spawn it is a few dozen entities — a fraction of the 375 in full render range — so the
    /// ring is a small synchronous burst, not a re-run of the thing the budget exists to prevent.
    /// </para>
    /// <para>
    /// Set to 0 to disable the ring entirely and go back to "the first budgeted sweep is the first
    /// thing the player sees", which is the pre-round-21 behaviour.
    /// </para>
    /// </summary>
    internal const float InitialRingUnits = 64f;

    /// <summary>
    /// A hard ceiling on the initial ring, in entities. A ring is only ever as big as the world
    /// around the arrival point, but the arrival point is data — a spawn moved into the middle of
    /// a loot-dense town could put hundreds of entities inside 64 units, and "exempt from the
    /// budget" must not mean "unbounded". Whatever the ring cannot take, the ordinary budgeted
    /// sweeps take on the next position update, 100 ms later.
    /// </summary>
    internal const int InitialRingMaxEntities = 200;

    /// <summary>
    /// The floor on the interval between streaming sweeps, in milliseconds.
    ///
    /// <para>
    /// <b>This is the reference's server tick, ported.</b> The reference does its per-client world
    /// work on <c>WORLD_TICK_MS = 200</c> (zoneserver.ts:11957) and says so in the comment on
    /// <c>runClientTick</c>: "Called from the server tick — NOT from packet handlers." This server
    /// has no world tick and streams off the inbound position update, so without a floor the
    /// streaming RATE is set by how often the client talks: a 20 Hz client would drain twice as
    /// fast as a 10 Hz one and take twice the share of the reliable window while doing it, for no
    /// reason a player could name.
    /// </para>
    /// <para>
    /// 100, not the reference's 200: this server's sweep is one budgeted batch where the
    /// reference's tick can spawn several cells, so matching its tick would halve the streaming
    /// rate rather than reproduce it. At 100 ms and 50 entities the ceiling is ~500 entities and
    /// ~97 KB a second, which drains the measured 375-entity Z2 arrival in ~0.8 s — the same time
    /// as the unthrottled 10 Hz baseline, and now the same time for a 20 Hz client too.
    /// </para>
    /// <para>Set to 0 to sweep on every position update, which is the pre-round-21 behaviour.</para>
    /// </summary>
    internal const int MinSweepIntervalMs = 100;

    /// <summary>
    /// How far the player must move before a pass runs on a settled session. The reference's
    /// heavy world scans are gated the same way — <c>getDistance2d(pos, posAtLastRoutine) &gt;= 10</c>
    /// (zoneserver.ts:11913). Below that nothing can have entered or left a 150-unit radius that
    /// was not already handled.
    ///
    /// <para>A pass ALWAYS runs while the previous one left work behind, budget or no movement —
    /// see <see cref="ZoneSession.StreamPending"/>.</para>
    /// </summary>
    private const float RescanDistance = 10f;

    /// <summary>The largest render distance any entity has (vehicles, 310). The spatial query is
    /// widened to this and each entity then tested against its OWN distance — a single query
    /// instead of one per kind.</summary>
    private const float MaximumRenderDistance = 310f;

    /// <summary>
    /// <b>Make the range test three-dimensional.</b> ON (default): an entity more than its own
    /// <c>RenderDistance</c> above or below the player is not streamed, so a player in the
    /// parachute is not sent the whole town he is falling towards while the client is trying to
    /// page in its terrain. OFF: the round-22 behaviour — XZ only, which is what the reference implementation's
    /// live server does (47 doors delivered to a player 1,532 m above them) and what the reference's own
    /// source says it should not (<c>isPosInRadius</c> in 3D, zoneserver.ts:6655-6670).
    ///
    /// <para>
    /// On the ground this changes nothing measurable: Z2's buildings are a few metres tall and
    /// the smallest render distance in the world is 150.
    /// </para>
    /// </summary>
    /// <summary>
    /// <b>OFF-SWITCH (round 33, r33-vehicles), DEFAULT TRUE — stream a vehicle in as
    /// <c>0xd8</c> alone (plus <c>0x891b</c> if its engine is running), and let the client's own
    /// <c>0f45</c> pull the rest.</b> False restores round 32: <c>0xd8</c> immediately followed by
    /// a <c>0xdc</c> nobody asked for.
    ///
    /// <para>
    /// <b>Both captured stream-ins do it this way, and both clients then asked.</b> The BR
    /// Offroader arrives as <c>d8</c> then <c>891b</c> and nothing else
    /// (<c>packets_1119_53544.log:2675-2676</c>); the client's <c>0f45</c> for it is at line 2825,
    /// 419 ms later, and the <c>dc</c> comes back 31 ms after that. The parked lobby car arrives
    /// as a bare <c>d8</c> with no <c>891b</c> at all — its engine is off
    /// (<c>packets_1118_62892.log:1726</c>) — and its client asks 249 ms later
    /// (line 1727).
    /// </para>
    /// <para>
    /// So the request is not a fallback, it is the protocol: an unsolicited <c>0xdc</c> is one the
    /// client will overwrite the moment it rebuilds anyway (ZoneMount law 1). The risk this
    /// carries is named rather than hidden: a client that never sends <c>0f45</c> for a car now
    /// never receives its full form. The real 1087 client sends it in both captured sessions, and
    /// <c>H1Z1.BotClient</c> does not — a bot burst will show a car with no <c>0xdc</c>, and
    /// that is expected, not a regression.
    /// </para>
    /// </summary>
    internal static readonly bool VehicleStreamInIsLightweightOnly = true;

    internal static readonly bool AltitudeStreamGate = true;

    /// <summary>
    /// Called from the position-update path, which is the only clock this server has. Returns the
    /// packets this pass produced, or nothing.
    ///
    /// <para>
    /// Purely additive on the caller's side: it neither reads nor writes any of the movement or
    /// speed-meter state, so a change here cannot move the movement-speed send.
    /// </para>
    /// </summary>
    public static List<byte[]> OnPositionUpdate(ZoneSession session)
    {
        // LAW 5, first line of defence. Before the post-zone ClientIsReady the client is on a
        // loading screen and everything sent to it is thrown away.
        if (session.ClientIsReadyCount < InWorldClientIsReadyCount)
        {
            return [];
        }

        session.WorldSamples++;

        // Packets that belong to the release moment itself rather than to a streaming pass. They
        // are carried through to the return rather than sent from inside the branch so that the
        // first entity pass can go out in the SAME reply — one round trip, not two.
        var releasePackets = new List<byte[]>();

        if (!session.WorldReleased)
        {
            if (session.WorldSamples < ReleaseDelaySamples)
            {
                return [];
            }

            session.WorldReleased = true;

            // WAVE r21-stream. The entry burst's clock and its counters start HERE — before the
            // container announce, before the vehicle burst, before the first entity — so the
            // "drained in T s" line measures the whole of what the player waits through. Reset
            // rather than created: a world transfer releases the same session twice.
            ZoneStreamPacing.BeginEntry(session);

            Console.WriteLine(
                $"[WORLD] {session.Remote}    RELEASED after ClientIsReady "
                    + $"#{session.ClientIsReadyCount} + {session.WorldSamples} in-world position "
                    + "update(s) — entity sends start now. Anything sent before this line would "
                    + "have been discarded by the client and marked spawned anyway.");

            // The carrying container rides the SAME gate, and needs it just as badly: both 0xc9
            // readers drop the packet without a word when the client's pc-data is null, and
            // ClientBeginZoning destroys that pc-data. Announced here so an item picked up a
            // second later has somewhere to land.
            releasePackets.AddRange(ZoneInventory.InitializeContainers(session));

            // The world with no reference data tree: the hardcoded proof entities, now correctly
            // gated instead of riding the transfer burst into the discard window. Sent once, in
            // full, because there are seven of them and no proximity question to ask.
            if (!ZoneWorldObjects.Populated)
            {
                List<byte[]> fallback =
                [
                    .. ZoneNpcs.Build(),
                    .. ZoneVehicles.Build(),
                    .. ZonePlayers.Build(),
                    .. ZoneNpcs.BuildFull(),
                    .. ZoneVehicles.BuildFull(),
                ];

                Console.WriteLine(
                    $"[WORLD] {session.Remote}    no world data — sending the {fallback.Count} "
                        + $"hardcoded proof entities instead ({fallback.Sum(p => p.Length)} bytes)");

                return [.. releasePackets, .. fallback];
            }

            // WAVE r21 vehicles, one line: with world data loaded, the 37 placed cars are ALL
            // beyond a vehicle's 310-unit render distance from the Z2 arrival point (measured:
            // 373 entities streamed, `vehicles 0`, every pass of a 2-bot run). Without this the
            // player arrives in a world that has vehicles and cannot see one. See
            // ZoneVehicles.SpawnAreaVehicles for the off-switch.
            releasePackets.AddRange(ZoneVehicles.SpawnAreaBurst(session));
        }

        if (!ZoneWorldObjects.Populated || !session.HasPlayerPosition)
        {
            return releasePackets;
        }

        float dx = session.PlayerX - session.LastStreamX;
        float dz = session.PlayerZ - session.LastStreamZ;
        bool movedEnough =
            !session.HasStreamed || (dx * dx) + (dz * dz) >= RescanDistance * RescanDistance;

        // The PROXIMITY panel rides the same clock but NOT the same gate: it has to update when
        // the player takes two steps towards an item, which is far below the 10 m rescan distance
        // the entity stream uses. ZoneProximity does its own change detection and is silent when
        // the set has not moved, so calling it on every in-world sample is cheap.
        List<byte[]> proximity = ZoneProximity.OnPositionUpdate(session);

        if (!movedEnough && !session.StreamPending)
        {
            return proximity.Count == 0 ? releasePackets : [.. releasePackets, .. proximity];
        }

        // WAVE r21-stream. The interval floor — the reference's world tick, expressed as the one
        // thing a packet-clocked server can express it as. See MinSweepIntervalMs.
        //
        // ⚠️ StreamPending is deliberately NOT cleared here. A throttled sweep is a POSTPONED
        // sweep: the pending flag is what brings the next position update back into this branch
        // even when the player has not moved the 10 units the rescan gate wants. Clearing it would
        // leave a half-streamed world standing still until the player walked.
        ZoneStreamPacing.StreamState state = ZoneStreamPacing.Of(session);

        if (MinSweepIntervalMs > 0
            && state.LastSweepMs != 0
            && Environment.TickCount64 - state.LastSweepMs < MinSweepIntervalMs)
        {
            state.ThrottledSweeps++;
            return proximity.Count == 0 ? releasePackets : [.. releasePackets, .. proximity];
        }

        return [.. releasePackets, .. Pass(session, state), .. proximity];
    }

    /// <summary>
    /// One streaming pass: despawn what has drifted out, spawn what has come in, up to the
    /// budget.
    ///
    /// <para>
    /// Despawn runs FIRST, exactly as the reference's routine does
    /// (removeOutOfDistanceEntities before updateClientSubscriptions, zoneserver.ts:11791-11792).
    /// It costs nothing and it means the budget is never spent re-sending something that is about
    /// to be removed in the same pass.
    /// </para>
    /// </summary>
    private static List<byte[]> Pass(ZoneSession session, ZoneStreamPacing.StreamState state)
    {
        float x = session.PlayerX;
        float z = session.PlayerZ;
        float y = session.PlayerY;
        var packets = new List<byte[]>();

        // THE INITIAL RING. True only on the very first sweep of an entry, which is the sweep that
        // rides out inside the release reply itself — so the ring costs no extra round trip. See
        // InitialRingUnits.
        bool ring = InitialRingUnits > 0f && !session.HasStreamed;
        float ringSquared = InitialRingUnits * InitialRingUnits;

        // --- despawn ---------------------------------------------------------------------------
        //
        // ⚠️ ROUND 22 — THE WHOLE BLOCK IS BEHIND A SWITCH NOW. See DespawnOutOfRange for the
        // capture evidence. With it off nothing is removed from SpawnedEntities either: the client
        // still HAS the entity, so leaving it marked is what stops a re-entry re-sending an
        // AddLightweightNpc the client already holds.
        List<ulong> gone = [];

#pragma warning disable CS0162 // Unreachable while the off-switch is down - deliberate (law 10).
        if (DespawnOutOfRange)
        {
            foreach (ulong guid in session.SpawnedEntities)
            {
                if (ZoneWorldObjects.TryGet(guid, out WorldEntity entity)
                    && ZoneWorldObjects.IsOutOfRange(entity, x, z))
                {
                    gone.Add(guid);
                }
            }

            foreach (ulong guid in gone)
            {
                session.SpawnedEntities.Remove(guid);

                // Character.RemovePlayer, the reference's despawn packet for every non-vehicle
                // entity (removeOutOfDistanceEntities, zoneserver.ts:6220). It is used on vehicles
                // here too: the reference excludes them only because it manages vehicle visibility
                // in a separate pass, which this server does not have.
                //
                // Through the self-guard: a world entity id can never equal a character id today
                // (loot 0xa..., doors 0xb..., vehicles 0xc..., players 0x71.../0xf3...), and the
                // guard is what keeps that a FACT rather than a convention nobody re-checks.
                if (ZoneSelfGuard.RemoveFor(session, guid, "ZoneWorldStream.Pass/despawn")
                    is { } remove)
                {
                    packets.Add(remove);
                }
            }
        }
#pragma warning restore CS0162

        // --- spawn -----------------------------------------------------------------------------
        //
        // Recomputed from the CURRENT position on every sweep, which is what makes the "pending"
        // count self-correcting: an entity the player walked away from before it was ever sent
        // drops out of this list on its own, and one that came into range appears in it. There is
        // no queue to prune. See ZoneStreamPacing for the whole argument.
        List<WorldEntity> inRange = ZoneStreamPacing.Order(
            ZoneWorldObjects.Near(x, z, MaximumRenderDistance), x, z);

        int sent = 0;
        int loot = 0;
        int doors = 0;
        int vehicles = 0;
        int pending = 0;
        int reopened = 0;
        int bytesThisSweep = 0;
        int ringSent = 0;
        int ringBytes = 0;
        int skippedByAltitude = 0;

        foreach (WorldEntity entity in inRange)
        {
            if (session.SpawnedEntities.Contains(entity.CharacterId))
            {
                continue;
            }

            // Somebody has already picked this up. It stays in the world model — a restart
            // rebuilds the world and restores it — but it is never sent to anybody again. See
            // WorldEntity.Claimed.
            if (entity.Claimed)
            {
                continue;
            }

            // ROUND 23 — THE SKYDIVE. Everything above is an XZ test, so at 1,500 m the server
            // offers the client every door and every tin of beans on the ground directly below,
            // and the client instantiates each one — mesh, materials, physics — in the same
            // frames it is trying to page in the terrain it is falling towards. That race is what
            // the green untextured wedges at the edge of the descent frames are: LOD chunks that
            // lost it. Nothing about terrain is ever sent by a server (the reference implementation's whole capture
            // contains no terrain or area packet of any kind — opcode_census.txt), so the only
            // lever this server has is not to compete for the client's loader.
            //
            // The reference agrees on paper: spawnEntityForClient tests isPosInRadius in THREE
            // dimensions (zoneserver.ts:6655-6670). It disagrees on the wire — the capture's 47
            // doors reached a player at y = 1500 with the ground at y = -32, which is a cell
            // subscription bypassing that test, a divergence between the reference's live binary and the reference's
            // source. Capture outranks source, so this is a switch and not a silent correction.
            if (AltitudeStreamGate && MathF.Abs(entity.Y - y) > entity.RenderDistance)
            {
                skippedByAltitude++;
                continue;
            }

            // Is this one inside the synchronous ring? Only on the first sweep, and only for what
            // is genuinely close: everything else on this sweep is subject to the ordinary budget
            // exactly as before.
            float rdx = entity.X - x;
            float rdz = entity.Z - z;
            bool inRing = ring
                && ringSent < InitialRingMaxEntities
                && (rdx * rdx) + (rdz * rdz) <= ringSquared;

            // The two budgets, and the ring is exempt from both. A sweep stops at whichever binds
            // first — 50 entities or 12,000 bytes. Neither is checked against the packet about to
            // be built: an entity is either fully sent or fully deferred, so a vehicle's
            // lightweight and full struct can never be split across sweeps.
            if (!inRing
                && (sent >= StreamBudgetPerSweep
                    || (StreamBudgetBytesPerSweep > 0 && bytesThisSweep >= StreamBudgetBytesPerSweep)))
            {
                pending++;
                continue;
            }

            // Added BEFORE the send, and only after release. Every entity in this set is one the
            // client was provably able to receive — that is the invariant the whole file is
            // built around, and it is what makes "already sent" safe to trust.
            session.SpawnedEntities.Add(entity.CharacterId);
            sent++;

            int before = packets.Count;

            switch (entity.Kind)
            {
                case WorldEntityKind.Vehicle:
                    vehicles++;

                    // Lightweight then full, in that order: the full packet is matched to an
                    // existing entity by transientId, so the lightweight one has to exist first.
                    packets.Add(ZoneVehicles.BuildLightweight(
                        entity.CharacterId, entity.TransientId, entity.ModelId, entity.VehicleId,
                        entity.Name, entity.X, entity.Y, entity.Z, entity.Rotation, entity.UseCollision));

                    // ROUND 33 (r33-vehicles). See VehicleStreamInIsLightweightOnly: the reference implementation's
                    // streams a car in as 0xd8 (+ 0x891b when its engine is running) and NOTHING
                    // else — the 0xdc arrives 30 ms later because the CLIENT asks for it with
                    // an 0f45, which ZoneMount.OnVehicleFullDataRequest now answers with the reference's whole
                    // group (parts, loadout, engine, resources).
                    if (VehicleStreamInIsLightweightOnly)
                    {
                        if (ZoneVehicleRegistry.TryGet(entity.CharacterId, out VehicleInstance live)
                            && live.EngineOn)
                        {
                            packets.Add(ZoneMount.Engine(entity.CharacterId, on: true));
                        }
                    }
                    else
                    {
                        packets.Add(
                            ZoneVehicles.FullVehicle(entity.TransientId, entity.CharacterId));
                    }

                    break;

                case WorldEntityKind.Door:
                    doors++;
                    packets.Add(Lightweight(entity));

                    // ROUND 23. Character.SetCollidable, restating on a fully-built entity what
                    // the spawn packet's flags2 bit 4 already said. See
                    // ZoneDoors.SendSetCollidableWithDoors for why "already said" is not the same
                    // as "took effect".
                    packets.AddRange(ZoneDoors.SpawnExtras(entity));

                    break;

                default:
                    loot++;
                    packets.Add(Lightweight(entity));
                    break;
            }

            // ROUND 42 — loot promotion BEFORE components. Round 39 sent this after them and
            // could overwrite ClientNpcComponent.isWorldItem; round 40 removed it and restored
            // the ~100 ms lightweight interaction throttle. d7 -> db -> eb04 -> eb04 clears the
            // throttle first and leaves the loot-specific world-item component as the final
            // state. Doors retain their own, later promotion below.
            if (entity.Kind == WorldEntityKind.Loot)
            {
                packets.AddRange(ZoneSnappyPickup.SpawnPromote(entity));
            }

            // ROUND 25 — ONE-LINE HOOK (interaction-oracle). The reference calls
            // sendReplicationData immediately after EVERY addLightweightNpc
            // (zoneserver.ts:6387): two Replication.CreateComponent packets that attach
            // ClientNpcComponent + ClientInteractComponent to the entity just built. The interact
            // component is what puts the entity into the client's interaction system — the glow,
            // the [F] prompt, and the Command.InteractionString poll behind it. 2,696 of them in
            // the 19:36 reference session, ZERO in ours. See ZoneReplication.
            packets.AddRange(ZoneReplication.ComponentsFor(session, entity));

            // ROUND 35 — ONE-LINE HOOK (r35-doors). The door's spawn burst now ENDS with one
            // Character.DoorState carrying the door's current state. It does two things: it
            // restates a door somebody else opened (round 33's job, moved here so the live and
            // the --dump-world compositions cannot drift), and it arms the client's swing
            // controller so the FIRST press interpolates instead of teleporting. Last, not
            // beside the lightweight, so the entity is fully built when it lands — the round-23
            // argument, and it also keeps the dump's file indices stable. See ZoneDoors.SpawnArm.
            if (entity.Kind == WorldEntityKind.Door)
            {
                int armed = packets.Count;
                packets.AddRange(ZoneDoors.SpawnArm(entity));

                if (packets.Count > armed && entity.IsOpen)
                {
                    reopened++;
                }

                // ROUND 37 — ONE-LINE HOOK (r37-doors). The promotion to a full NPC rides LAST:
                // it clears the client's "no full data yet" bit, which is what keeps a
                // lightweight door on the low-rate entity update throttle and makes its swing
                // step instead of sweep. See ZoneDoors.SmoothDoorTick; the --dump-world
                // composition below carries the same packet in the same place.
                packets.AddRange(ZoneDoors.SpawnPromote(entity));
            }

            // Counted from what was actually built, not from a table of expected sizes — the byte
            // budget has to track the wire, and a writer that grows must move this number with it.
            int cost = 0;
            for (int index = before; index < packets.Count; index++)
            {
                cost += packets[index].Length;
            }

            bytesThisSweep += cost;

            if (inRing)
            {
                ringSent++;
                ringBytes += cost;
            }
        }

        session.LastStreamX = x;
        session.LastStreamZ = z;
        session.HasStreamed = true;
        session.StreamPending = pending > 0;

        // --- entry-burst accounting --------------------------------------------------------------
        state.LastSweepMs = Environment.TickCount64;
        state.EntrySweeps++;
        state.EntryEntities += sent;
        state.EntryBytes += bytesThisSweep;
        state.EntryLoot += loot;
        state.EntryDoors += doors;
        state.EntryVehicles += vehicles;
        state.RingEntities += ringSent;
        state.RingBytes += ringBytes;

        // --- THE EMPTY-CELL FINGERPRINT (round 22) ----------------------------------------------
        //
        // The user's round-22 report is "the player model disappears when it doesn't have objects
        // around it". That is a claim about ONE server-observable state — nothing in the stream
        // radius — and until this line existed no log could say when a session entered or left it.
        // It prints on the TRANSITION only, so a player standing in a field is silent, and it
        // carries what the client is holding at that moment plus the guard's refusal count, which
        // together are the whole of what this server could possibly have done to the self model.
        bool empty = inRange.Count == 0;

        // A session that arrives into a populated cell is the NORMAL case and says nothing; the
        // first sweep only speaks if it arrives into an empty one.
        if (state.CellEmpty is null && !empty)
        {
            state.CellEmpty = false;
        }
        else if (state.CellEmpty != empty)
        {
            state.CellEmpty = empty;

            Console.WriteLine(
                empty
                    ? $"[WORLD] {session.Remote}    cell-EMPTY at ({x:0.0}, {z:0.0}) - 0 entities "
                        + $"within {MaximumRenderDistance:0} units. The client is holding "
                        + $"{session.SpawnedEntities.Count} entity(s) and "
                        + $"{session.SpawnedPlayers.Count} remote player(s); this server will now "
                        + "send nothing but the clock until something comes into range "
                        + $"(DespawnOutOfRange={DespawnOutOfRange}, self-guard refusals "
                        + $"{ZoneSelfGuard.Refusals})."
                    : $"[WORLD] {session.Remote}    cell-repopulated at ({x:0.0}, {z:0.0}) - "
                        + $"{inRange.Count} entity(s) back in range.");
        }

        if (packets.Count > 0)
        {
            int bytes = packets.Sum(packet => packet.Length);

            // sent/inRange, the way the reference's [STREAM] line reads: sent < inRange means the
            // budget is still draining, sent == inRange with an empty-looking world means the
            // client discarded them, and a low inRange means the world data is the problem. One
            // line answers which without a protocol trace. Byte total is here because a
            // mid-packet desync on 1087 is silent — the size is the only thing a run log can be
            // checked against afterwards (law 10).
            Console.WriteLine(
                $"[WORLD] {session.Remote}    stream pos=({x:0.0}, {y:0.0}, {z:0.0}) "
                    + $"sent {sent}/{inRange.Count} in range (loot {loot}, doors {doors}, "
                    + $"vehicles {vehicles}, {reopened} already-open door(s) restated, "
                    + $"{skippedByAltitude} held back by altitude), "
                    + $"despawned {gone.Count}, {pending} still pending, "
                    + $"spawned total {session.SpawnedEntities.Count}, {packets.Count} packets / "
                    + $"{bytes:N0} bytes");
        }

        // --- the entry-burst verdict ------------------------------------------------------------
        //
        // THE ONE LINE A CLICK TEST IS JUDGED BY. Printed exactly once per entry, on the sweep that
        // clears the last pending entity — which is the moment the player's surroundings are
        // complete and the moment everything queued behind them (remote movement, the proximity
        // panel, match packets) stops waiting. "drained in T s" is wall clock from RELEASED.
        //
        // A session that never fills its render radius — a small world, or a player who walks out
        // of it — reaches pending 0 on its first sweep and reports that honestly.
        if (!state.EntryReported && pending == 0 && state.EntrySweeps > 0)
        {
            state.EntryReported = true;

            double seconds = (Environment.TickCount64 - state.EntryStartMs) / 1000.0;

            Console.WriteLine(
                $"[STREAM] {session.Remote}    entry burst: {state.EntryEntities} entities "
                    + $"({state.EntryLoot} loot, {state.EntryDoors} doors, "
                    + $"{state.EntryVehicles} vehicles), first ring {state.RingEntities} sent sync "
                    + $"({state.RingBytes:N0} B inside {InitialRingUnits:0} units), queue drained "
                    + $"in {seconds:0.00} s over {state.EntrySweeps} sweep(s) / "
                    + $"{state.EntryBytes:N0} bytes"
                    + (state.ThrottledSweeps > 0
                        ? $", {state.ThrottledSweeps} sweep(s) held by the {MinSweepIntervalMs} ms "
                            + "interval floor"
                        : ", interval floor never bound")
                    + $" [NearestFirst={NearestFirst}]");
        }

        return packets;
    }

    /// <summary>Loot and doors: one AddLightweightNpc each, and nothing else.
    ///
    /// <para>
    /// No LightweightToFull promotion, deliberately. The reference sends items and doors as
    /// lightweight only (spawnEntityForClient, zoneserver.ts:6737) and both are fully
    /// interactable that way — the full struct is what the client asks for later, when it wants
    /// one. Promoting all of them here would double an already budgeted packet count for nothing.
    /// </para>
    /// </summary>
    private static byte[] Lightweight(WorldEntity entity) =>
        ZoneNpcs.BuildLightweight(
            entity.CharacterId, entity.TransientId, entity.ModelId, entity.Name,
            entity.X, entity.Y, entity.Z,
            // r22-loot-reachability, ONE ARGUMENT: the kind, so ZoneNpcs can set the two
            // per-kind body fields the capture proves (flags2 = projectileCollision and
            // positionUpdateType = MOVABLE, doors only). See ZoneNpcs.CaptureNpcBodyBytes.
            entity.Rotation, entity.Scale, entity.UseCollision, entity.Kind);

    /// <summary>
    /// <b>Boot self-check for <see cref="DespawnOutOfRange"/>.</b> Offline: no socket, no client,
    /// no registry.
    ///
    /// <para>
    /// The bot rig CANNOT exercise this switch — a <c>--move</c> bot is leashed to +/-40 units of
    /// its spawn and the despawn radius is 180 (loot and doors carry
    /// <c>RenderDistance</c> 150 x the 1.2 hysteresis band), so a bot never walks far enough for a
    /// single <c>Character.RemovePlayer</c> to be computed. The only run that ever produced one is
    /// the real click test. So the switch is proved HERE instead: a session is given a real world
    /// entity as already-spawned, teleported a kilometre away, and swept.
    /// </para>
    /// </summary>
    public static void DespawnSelfCheck()
    {
        if (!ZoneWorldObjects.Populated)
        {
            Console.WriteLine("[WORLD] despawn self-check SKIPPED - no world data loaded");
            return;
        }

        WorldEntity? door = ZoneWorldObjects.FirstOfKind(WorldEntityKind.Door);

        if (door is null)
        {
            Console.WriteLine("[WORLD] despawn self-check SKIPPED - no door in the world");
            return;
        }

        var soe = new Soe.SoeSession(
            new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 4),
            sessionId: 4,
            protocolName: "ExternalGatewayApi_3",
            Soe.SessionParameters.Default,
            useEncryption: false);

        var session = new ZoneSession(
            soe,
            new Login.PlayerCharacter { CharacterId = 0x7100000000000f01UL, Name = "DespawnProbe" });

        session.SpawnedEntities.Add(door.CharacterId);

        // A kilometre away on both axes: far outside the 180-unit despawn radius and far outside
        // the 310-unit spawn radius, so the sweep has exactly one decision to make.
        session.PlayerX = door.X + 1000f;
        session.PlayerZ = door.Z + 1000f;
        session.PlayerY = door.Y;

        bool outOfRange = ZoneWorldObjects.IsOutOfRange(door, session.PlayerX, session.PlayerZ);

        ZoneStreamPacing.StreamState state = ZoneStreamPacing.Of(session);

        // Pre-seed the empty-cell latch: the probe IS standing in an empty cell by construction,
        // and a boot self-check must not print a fingerprint line that a click test would read as
        // a live session.
        state.CellEmpty = true;

        List<byte[]> swept = Pass(session, state);

        int removes = swept.Count(packet => packet.Length > 1 && packet[0] == 0x0f && packet[1] == 0x01);
        bool held = session.SpawnedEntities.Contains(door.CharacterId);

        bool ok = outOfRange
            && (DespawnOutOfRange
                ? removes == 1 && !held
                : removes == 0 && held);

        Console.WriteLine(
            $"[WORLD] despawn self-check {(ok ? "OK" : "WRONG")} - a door 1,414 units behind the "
                + $"player is out of range={outOfRange}; the sweep produced {removes} "
                + $"Character.RemovePlayer packet(s) and the client is still marked as holding it="
                + $"{held} (DespawnOutOfRange={DespawnOutOfRange}). the reference implementation's live server sends "
                + "ZERO RemovePlayer across all seven captured sessions - see DespawnOutOfRange.");
    }

    /// <summary>
    /// Writes one real entity of each kind to disk with its size, for byte-walking against the
    /// client's reader decompiles. Offline: no client, no ports, no session.
    ///
    /// <para>
    /// The entities are drawn from the world the census actually built — not synthesised — so the
    /// dump carries the real rotations, scales and door-definition ids that only exist on this
    /// path. Those three fields are the ONLY thing that distinguishes these packets from the
    /// five hardcoded entities already proven on the wire, which is exactly what makes them worth
    /// a separate check.
    /// </para>
    /// </summary>
    public static void Dump(string directory)
    {
        Directory.CreateDirectory(directory);

        if (!ZoneWorldObjects.Populated)
        {
            Console.WriteLine("[dump] the world is empty — nothing to dump");
            return;
        }

        // One of each. Taken in placement order rather than by proximity to the spawn: the world
        // is built from a fixed seed, so the first of each kind is stable run to run, and there
        // is no vehicle within its own 310-unit render distance of the Z2 spawn to pick anyway.
        foreach (WorldEntityKind kind in Enum.GetValues<WorldEntityKind>())
        {
            WorldEntity? entity = ZoneWorldObjects.FirstOfKind(kind);
            if (entity is null)
            {
                Console.WriteLine($"[dump] no {kind} in the world");
                continue;
            }

            List<byte[]> packets = kind == WorldEntityKind.Vehicle
                ?
                [
                    ZoneVehicles.BuildLightweight(
                        entity.CharacterId, entity.TransientId, entity.ModelId, entity.VehicleId,
                        entity.Name, entity.X, entity.Y, entity.Z, entity.Rotation, entity.UseCollision),
                    ZoneVehicles.FullVehicle(entity.TransientId, entity.CharacterId),
                ]
                : kind == WorldEntityKind.Door
                    // ROUND 23. The door's spawn is no longer one packet: SetCollidable rides
                    // behind it (ZoneDoors.SendSetCollidableWithDoors), so the dump has to carry
                    // it or a dump-diff cannot see the change that made doors solid.
                    // ROUND 25 — ONE-LINE HOOK (interaction-oracle), same as the live streamer
                    // above: the two Replication.CreateComponent packets ride behind every
                    // lightweight, so a --dump-world diff can see them.
                    ? [Lightweight(entity), .. ZoneDoors.SpawnExtras(entity),
                        .. ZoneReplication.ComponentsForDump(entity),
                        .. ZoneDoors.SpawnArm(entity),
                        // ROUND 37 (r37-doors): the LightweightToFullNpc promotion, last — same
                        // place as the live streamer, so the dump can see it.
                        .. ZoneDoors.SpawnPromote(entity)]
                    // ROUND 42: promotion before the components, same as the live streamer. The
                    // ClientNpcComponent world-item flag must be the final write.
                    : [Lightweight(entity), .. ZoneSnappyPickup.SpawnPromote(entity),
                        .. ZoneReplication.ComponentsForDump(entity)];

            for (int index = 0; index < packets.Count; index++)
            {
                byte[] packet = packets[index];
                string path = Path.Combine(
                    directory, $"world_{kind}_{index}_0x{packet[0]:x2}.bin");

                File.WriteAllBytes(path, packet);

                Console.WriteLine(
                    $"[dump] {path} ({packet.Length} bytes) model={entity.ModelId} "
                        + $"transientId={entity.TransientId} useCollision={entity.UseCollision} "
                        + $"pos=({entity.X:0.00}, {entity.Y:0.00}, {entity.Z:0.00}) "
                        + $"rot=({entity.Rotation.X:0.0000}, {entity.Rotation.Y:0.0000}, "
                        + $"{entity.Rotation.Z:0.0000}, {entity.Rotation.W:0.0000}) "
                        + $"scale=({entity.Scale.X:0.00}, {entity.Scale.Y:0.00}, "
                        + $"{entity.Scale.Z:0.00}, {entity.Scale.W:0.00})");
            }
        }

        // The two Character-family packets whose header width was corrected on 2026-08-15 — both
        // are 0f + ONE sub byte + the guid at offset 2. DoorState must come out at exactly 15
        // bytes or the client rejects it outright (its reader is called with allowTrailing = 0);
        // RemovePlayer has no exact-length check, which is precisely why its three-byte version
        // failed silently for so long.
        WorldEntity? sample = ZoneWorldObjects.FirstOfKind(WorldEntityKind.Door);
        if (sample is not null)
        {
            foreach ((string name, byte[] packet) in new (string, byte[])[]
            {
                ("doorstate_open", ZoneDoors.DoorState(sample.CharacterId, true)),
                ("doorstate_close", ZoneDoors.DoorState(sample.CharacterId, false)),

                // ROUND 35 (r35-doors). The packet a PRESS now sends: Character.UpdateCharacterState
                // with states7.doorState, which is what makes the client interpolate the leaf
                // instead of assigning its final angle. gameTime is pinned to 0 here so the dump
                // stays byte-frozen; the live callers pass the server clock. See
                // ZoneDoors.SmoothDoorReply.
                ("characterstate_dooropen",
                    ZoneDoors.CharacterState(sample.CharacterId, true, 0)),
                ("characterstate_doorclose",
                    ZoneDoors.CharacterState(sample.CharacterId, false, 0)),
                ("removeplayer", ZoneInteraction.Remove(sample.CharacterId)),
            })
            {
                string path = Path.Combine(directory, $"world_{name}_0x{packet[0]:x2}.bin");
                File.WriteAllBytes(path, packet);

                Console.WriteLine(
                    $"[dump] {path} ({packet.Length} bytes)  "
                        + Convert.ToHexString(packet).ToLowerInvariant());
            }
        }
    }
}
