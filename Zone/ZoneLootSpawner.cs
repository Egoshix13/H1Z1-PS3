using LoginServer.Data;

namespace LoginServer.Zone;

/// <summary>
/// <b>the reference implementation's loot LIFECYCLE, ported: respawn and despawn.</b>
///
/// <para>
/// Until round 22 this server's ground loot was built once at boot and then only ever went away:
/// every pickup set <c>WorldEntity.Claimed</c> and nothing ever cleared it, so a map emptied
/// monotonically and the only way to get loot back was to restart the server. the reference server refills.
/// The mechanism is three timers and one bookkeeping set, and they are all in
/// <c>managers/worldobjectmanager.ts</c>:
/// </para>
///
/// <list type="table">
/// <listheader><term>knob</term><description>value and source</description></listheader>
/// <item>
/// <term><c>lootRespawnTimer</c></term>
/// <description>
/// A ladder on the live player count — <c>getItemRespawnTimer</c> :243-260: 75+ players 10 min,
/// 50+ 15 min, 25+ 20 min, 1+ 25 min. (<c>defaultconfig.yaml:94</c> carries 1,200,000 with the
/// comment "30 minutes", which is wrong twice over: it is 20 minutes, and
/// <c>hasCustomLootRespawnTime</c> is <c>false</c> so the ladder overwrites it on the first tick.
/// The ladder is what runs.)
/// </description>
/// </item>
/// <item>
/// <term><c>lootDespawnTimer</c></term>
/// <description>2,400,000 ms — 40 minutes — for an item a SPAWNER produced
/// (<c>defaultconfig.yaml:103</c>).</description>
/// </item>
/// <item>
/// <term><c>itemDespawnTimer</c></term>
/// <description>600,000 ms — 10 minutes — for an item a PLAYER dropped, selected by
/// <c>spawnerId === -1</c> (<c>createDespawnPlan</c>, lootspawn.worker.ts:588-592).</description>
/// </item>
/// <item>
/// <term><c>spawnedLootObjects</c></term>
/// <description>Which spawner slots hold a live item. A refill considers only the ones that do
/// not, so a refill NEVER doubles up a spawner and never re-rolls a spawn a player has not taken
/// (<c>createLootPlan</c>, lootspawn.worker.ts:400). This is
/// <see cref="ZoneWorldObjects.SpawnerOccupied"/>.</description>
/// </item>
/// </list>
///
/// <para>
/// <b>Its clock is a world tick; ours is the position update.</b> the reference's
/// <c>worldObjectManager.run()</c> is called from the server tick. This server has no world tick,
/// and adding one would put loot mutation on a second thread — every comment in
/// <see cref="ZoneWorldObjects"/> and <see cref="PlayerRegistry"/> says that the single SOE gate
/// is the only thing making the lock-free world safe. So the sweep rides the inbound position
/// update, exactly as <c>ZoneWorldStream</c> and <c>ZoneProximity</c> already do, and is rate
/// limited to one pass per <see cref="SweepIntervalMs"/> across ALL sessions. The consequence is
/// named rather than hidden: <b>with nobody connected, nothing respawns.</b> That is a difference
/// from the reference server and it is invisible — the first player to log in triggers the pass they would
/// have arrived to anyway.
/// </para>
///
/// <para>
/// <b>Wire ownership.</b> This class decides WHAT changes and returns the packets for the session
/// that drove the tick; every OTHER session is told on its own next tick, by draining
/// <see cref="ZoneSession.LootRemovalCursor"/> against <see cref="Removals"/>. Nothing here
/// reaches into another session's socket.
/// </para>
/// </summary>
internal static class ZoneLootSpawner
{
    /// <summary>
    /// <b>MASTER OFF-SWITCH (round 22).</b> False restores round 21 exactly: the world is built
    /// once at boot, loot never respawns, ground items never expire and a dropped item lies there
    /// until the match resets. Every other switch in this file is subordinate to it.
    ///
    /// <para>Flip this first if a click test shows items appearing or vanishing under a player's
    /// feet.</para>
    /// </summary>
    internal const bool UseReferenceLootModel = true;

    /// <summary>Sub-switch: refill empty spawner slots on the respawn timer. False keeps the
    /// despawn sweep (so a map still tidies up) but never puts anything back.</summary>
    internal const bool RespawnEnabled = true;

    /// <summary>Sub-switch: expire old ground items. False keeps refills but never removes, which
    /// on a long-lived server ends with every spawner slot occupied and a map that cannot
    /// change.</summary>
    internal const bool DespawnEnabled = true;

    /// <summary>
    /// Sub-switch: sweep away items a player has already taken. Round 21's <c>Claimed</c> flag
    /// leaves a picked-up item in the world list forever — invisible to clients, but it holds its
    /// spawner slot, so with this false a looted map can never refill however long the respawn
    /// timer runs.
    /// </summary>
    internal const bool ReclaimPickedUpSpawners = true;

    /// <summary>
    /// The respawn ladder, verbatim from <c>getItemRespawnTimer</c> (worldobjectmanager.ts:243).
    /// Milliseconds, keyed by the smallest player count that selects them.
    /// </summary>
    private static readonly (int Players, long Ms)[] RespawnLadder =
    [
        (75, 600_000),
        (50, 900_000),
        (25, 1_200_000),
        (0, 1_500_000),
    ];

    /// <summary>40 minutes. <c>lootDespawnTimer</c>, for anything a spawner produced.</summary>
    private const long WorldItemDespawnMs = 2_400_000;

    /// <summary>10 minutes. <c>itemDespawnTimer</c>, for anything a player dropped
    /// (<c>spawnerId === -1</c>).</summary>
    private const long DroppedItemDespawnMs = 600_000;

    /// <summary>
    /// <c>maxItemDespawnsPerRun</c> (worldobjectmanager.ts:241). A ceiling on one sweep so a
    /// server that has been up for an hour does not delete ten thousand entities inside one
    /// datagram handler.
    /// </summary>
    private const int MaxDespawnsPerSweep = 120;

    /// <summary>
    /// A ceiling on one refill pass, and this server's own — the reference plans its whole refill
    /// on a worker THREAD and applies the plan, so it can afford to walk 166,158 spawner rows in
    /// one go. Here the pass runs inside a datagram handler on the SOE gate. 2,000 draws is a few
    /// milliseconds and a full refill of a stripped map completes over a handful of passes; a
    /// pass that hits the cap schedules the next one immediately instead of waiting out the
    /// timer.
    /// </summary>
    private const int MaxRefillsPerSweep = 2_000;

    /// <summary>Floor between sweeps, milliseconds. The despawn check is cheap but it walks every
    /// ground item; at 10-20 position updates a second per client that is not something to do per
    /// packet.</summary>
    private const long SweepIntervalMs = 5_000;

    /// <summary>
    /// Every ground item removed since boot, in order, append-only. A session drains it from
    /// <see cref="ZoneSession.LootRemovalCursor"/> and is told about the ones it can actually see.
    ///
    /// <para>
    /// Append-only rather than a per-session queue because a session that connects later has
    /// nothing to be told: it never saw any of them, and its cursor starts at the end.
    /// </para>
    /// </summary>
    private static readonly List<ulong> Removals = [];

    private static long LastSweepMs;

    private static long LastRefillMs;

    private static int RefillPasses;

    private static int ItemsRespawned;

    private static int ItemsDespawned;

    private static int SpawnersReclaimed;

    /// <summary>Where the refill walk resumes. A full pass over 166,158 spawner rows is capped at
    /// <see cref="MaxRefillsPerSweep"/> placements, so the walk has to remember where it stopped
    /// or the far end of the file would never be reached.</summary>
    private static int RefillGroupCursor;

    private static int RefillInstanceCursor;

    /// <summary>Unseeded, deliberately. <see cref="ZoneWorldObjects"/> seeds the BOOT world so two
    /// runs place the same loot in the same places, which is what makes a click test comparable.
    /// A refill happens 25 minutes into a live match; making it deterministic would buy nothing
    /// and would make two servers with the same uptime hold identical loot.</summary>
    private static readonly Random Rng = new();

    /// <summary>
    /// Rides the position update. Returns whatever this session must be told: removals it can see.
    /// New items need no packet from here — the ordinary streaming pass finds them on its next
    /// sweep, because <see cref="ZoneWorldObjects.SpawnLoot"/> indexes them into the spatial grid
    /// before it returns.
    /// </summary>
    public static List<byte[]> OnPositionUpdate(ZoneSession session)
    {
#pragma warning disable CS0162 // unreachable in the OFF position of a const switch, by design
        if (!UseReferenceLootModel || !session.WorldReleased)
        {
            return [];
        }

        long now = ZoneHeartbeat.ServerClockMs;

        if (now - LastSweepMs >= SweepIntervalMs)
        {
            LastSweepMs = now;
            Sweep(now);
        }

        return Drain(session);
#pragma warning restore CS0162
    }

    /// <summary>
    /// Tells this session about ground items that have left the world since it last looked. Only
    /// the ones it was actually sent: a <c>Character.RemovePlayer</c> for an entity the client
    /// never had is a guid it cannot resolve.
    /// </summary>
    private static List<byte[]> Drain(ZoneSession session)
    {
        if (session.LootRemovalCursor >= Removals.Count)
        {
            return [];
        }

        var packets = new List<byte[]>();

        for (int i = session.LootRemovalCursor; i < Removals.Count; i++)
        {
            ulong characterId = Removals[i];

            if (session.SpawnedEntities.Remove(characterId))
            {
                packets.Add(ZoneInteraction.Remove(characterId));
            }

            session.ProximateItems.Remove(characterId);
        }

        session.LootRemovalCursor = Removals.Count;

        if (packets.Count > 0)
        {
            Console.WriteLine(
                $"[LOOT-SPAWN] {session.Remote}    {packets.Count} ground item(s) expired or were "
                    + "taken from under this client — Character.RemovePlayer sent");
        }

        return packets;
    }

    /// <summary>One pass: reclaim, despawn, then refill. That order matters — reclaiming and
    /// despawning are what FREE the slots the refill is allowed to use, so doing them first means
    /// a stripped map starts coming back on the same pass rather than the next one.</summary>
#pragma warning disable CS0162 // the sub-switches are consts: one arm is unreachable in each position
    private static void Sweep(long now)
    {
        int reclaimed = 0;
        int despawned = 0;

        List<WorldEntity> loot = ZoneWorldObjects.LootSnapshot();

        foreach (WorldEntity entity in loot)
        {
            if (despawned >= MaxDespawnsPerSweep)
            {
                break;
            }

            // A picked-up item is gone from every client already (ZoneLoot broadcast its removal)
            // but round 21 left it in the world list holding its spawner slot. Take it out.
            if (ReclaimPickedUpSpawners && entity.Claimed)
            {
                if (ZoneWorldObjects.RemoveLoot(entity))
                {
                    reclaimed++;
                }

                continue;
            }

            if (!DespawnEnabled)
            {
                continue;
            }

            // CreationTimeMs 0 = built at boot. The reference stamps every spawn with Date.now()
            // and a freshly-booted world is genuinely age zero, so boot loot is treated as having
            // appeared at server start rather than in 1970 — otherwise the first sweep after boot
            // would delete the entire map.
            long age = now - (entity.CreationTimeMs == 0 ? BootClockMs : entity.CreationTimeMs);
            long limit = entity.SpawnerKey == ZoneWorldObjects.DroppedSpawnerKey
                ? DroppedItemDespawnMs
                : WorldItemDespawnMs;

            if (age < limit)
            {
                continue;
            }

            if (ZoneWorldObjects.RemoveLoot(entity))
            {
                Removals.Add(entity.CharacterId);
                despawned++;
            }
        }

        SpawnersReclaimed += reclaimed;
        ItemsDespawned += despawned;

        if (reclaimed > 0 || despawned > 0)
        {
            Console.WriteLine(
                $"[LOOT-SPAWN] sweep: {reclaimed} looted spawner slot(s) reclaimed, {despawned} "
                    + $"item(s) expired ({ZoneWorldObjects.OccupiedSpawnerCount:N0} spawner slot(s) "
                    + "still occupied)");
        }

        if (!RespawnEnabled)
        {
            return;
        }

        long timer = RespawnTimerMs();

        if (now - LastRefillMs < timer)
        {
            return;
        }

        int placed = Refill(now);
        ItemsRespawned += placed;
        RefillPasses++;

        // A pass that filled its budget has more to do: leave LastRefillMs where it was so the
        // next sweep continues immediately instead of waiting out another 25 minutes.
        if (placed < MaxRefillsPerSweep)
        {
            LastRefillMs = now;
            RefillGroupCursor = 0;
            RefillInstanceCursor = 0;
        }

        if (placed > 0)
        {
            Console.WriteLine(
                $"[LOOT-SPAWN] refill #{RefillPasses}: {placed:N0} item(s) respawned into empty "
                    + $"spawner slots (timer {timer / 60_000} min at {PlayerRegistry.Count} "
                    + $"player(s), {(placed >= MaxRefillsPerSweep ? "budget hit — continues next sweep" : "pass complete")})");
        }
    }
#pragma warning restore CS0162

    /// <summary>
    /// The reference's <c>createLootPlan</c>, restricted to the slots that are empty. Same spawn
    /// chance, same table, same condition evaluator, same weighted draw as the boot build — the
    /// only difference is the skip on an occupied slot and the per-pass budget.
    /// </summary>
    private static int Refill(long now)
    {
        if (GameData.WorldItems.Count == 0 || GameData.GroundLootTables.Count == 0)
        {
            return 0;
        }

        int placed = 0;

        for (; RefillGroupCursor < GameData.WorldItems.Count; RefillGroupCursor++, RefillInstanceCursor = 0)
        {
            WorldActorGroup group = GameData.WorldItems[RefillGroupCursor];

            if (!GameData.GroundLootTables.TryGetValue(group.ActorDefinition, out GroundLootTable? table))
            {
                continue;
            }

            for (; RefillInstanceCursor < group.Instances.Count; RefillInstanceCursor++)
            {
                if (placed >= MaxRefillsPerSweep)
                {
                    return placed;
                }

                WorldInstance instance = group.Instances[RefillInstanceCursor];
                long key = ZoneWorldObjects.SpawnerKeyOf(RefillGroupCursor, instance.Id);

                if (ZoneWorldObjects.SpawnerOccupied(key))
                {
                    continue;
                }

                if (Rng.Next(100) + 1 > table.SpawnChance)
                {
                    continue;
                }

                var context = new LootContext(instance.X, instance.Y, instance.Z, 12, null);
                List<LootEntry> entries = ZoneLootTables.EligibleEntries(table.Pools, context, Rng);

                if (entries.Count == 0)
                {
                    continue;
                }

                ResolvedLoot? resolved =
                    ZoneLootTables.Resolve(ZoneLootTables.PickWeighted(entries, Rng), context, Rng);

                if (resolved is not { } draw)
                {
                    continue;
                }

                // ROUND 23 (r23-kotk-loot): the refill obeys the same per-room cap the boot build
                // obeyed. Without this the first respawn tick would rebuild exactly the pile the
                // boot build refused to build — and worse, it would do it in the rooms players
                // had just emptied, which are the rooms they are standing in.
                if (ZoneWorldObjects.Rooms is { } rooms
                    && !rooms.Allows(instance.X, instance.Y, instance.Z, draw.ItemDefinitionId, out _))
                {
                    continue;
                }

                // ROUND 26: the same getRandomSkin the reference's createLootThreaded applies, so a refilled
                // room and a boot-built room draw from the same id set. Without it the world
                // would drift away from the reference's composition the longer it ran.
                uint refillId = ZoneLootTables.RandomSkin(draw.ItemDefinitionId, Rng);

                // ROUND 35, second lever (default OFF): see ZoneLootClusters.ClusterAmmoOnly. The
                // refill has to obey it for the same reason it obeys the round-23 room cap —
                // otherwise the first respawn tick rebuilds exactly what the boot build refused.
                if (ZoneLootClusters.SuppressStandaloneAmmo && ZoneLootClusters.IsAmmo(refillId))
                {
                    continue;
                }

                WorldEntity spawned = ZoneWorldObjects.SpawnLoot(
                    key,
                    refillId,
                    draw.Count,
                    instance.X,
                    instance.Y,
                    instance.Z,
                    ZoneWorldObjects.EulerToQuaternion(instance.Rotation),
                    now);

                // ROUND 35 (USER RULING b): a respawned gun arrives with its two ammunition boxes
                // exactly like a boot-built one. Without this the floor would drift back to loose
                // rounds one refill at a time over a long match.
                placed += ZoneWorldObjects.PlaceClusterBoxes(
                    spawned, instance.Rotation, now, indexNow: true);

                placed++;
            }
        }

        return placed;
    }

    /// <summary>
    /// <b>ROUND 26.</b> The three timers, read-only, for the parity census and
    /// <c>--selftest-world</c>: they are the reference implementation's <c>config.yaml</c> values and the assertion
    /// that they still are belongs somewhere a reader will see it. No behaviour attached.
    /// </summary>
    public static long RespawnTimerForCensusMs => RespawnTimerMs();

    public static long WorldItemDespawnForCensusMs => WorldItemDespawnMs;

    public static long DroppedItemDespawnForCensusMs => DroppedItemDespawnMs;

    /// <summary>The ladder, evaluated against the live player count.</summary>
    private static long RespawnTimerMs()
    {
        int players = PlayerRegistry.Count;

        foreach ((int threshold, long ms) in RespawnLadder)
        {
            if (players >= threshold)
            {
                return ms;
            }
        }

        return RespawnLadder[^1].Ms;
    }

    /// <summary>The server clock at the moment the world was built. Boot loot is aged from here,
    /// not from zero — see <see cref="Sweep"/>.</summary>
    private static long BootClockMs;

    /// <summary>
    /// Called once, right after <see cref="ZoneWorldObjects.Build"/>. Anchors the despawn clock
    /// and prints the loot metrics a click test is compared against.
    /// </summary>
    public static void SelfCheck()
    {
        BootClockMs = ZoneHeartbeat.ServerClockMs;
        LastRefillMs = BootClockMs;
        LastSweepMs = BootClockMs;

        ZoneLootTables.SelfCheck();

#pragma warning disable CS0162
        if (!UseReferenceLootModel)
        {
            Console.WriteLine(
                "[LOOT-SPAWN] OFF (UseReferenceLootModel=false) — the world is built once and never "
                    + "refills; picked-up loot holds its spawner slot for the life of the process. "
                    + "That is round 21's behaviour.");
            return;
        }

        Console.WriteLine(
            $"[LOOT-SPAWN] ON — respawn ladder {string.Join(" / ", RespawnLadder.Select(static row => $"{row.Players}+ players {row.Ms / 60_000} min"))}; "
                + $"world items expire after {WorldItemDespawnMs / 60_000} min, dropped items after "
                + $"{DroppedItemDespawnMs / 60_000} min; sweep every {SweepIntervalMs / 1000} s, "
                + $"max {MaxDespawnsPerSweep} despawn(s) and {MaxRefillsPerSweep:N0} refill(s) a pass "
                + $"(RespawnEnabled={RespawnEnabled}, DespawnEnabled={DespawnEnabled}, "
                + $"ReclaimPickedUpSpawners={ReclaimPickedUpSpawners})");

        // The surprising half of the reference's model, stated at boot so nobody has to discover it in a
        // click test: a refill re-rolls EVERY spawner slot that is empty, not only the ones a
        // player emptied. 166,158 placed slots, ~11.9% of which convert, means the world grows
        // toward a steady state well above what boot produced — occupancy converges on
        // q·L / (1 + q·L) where q is the per-pass conversion and L the item lifetime in refill
        // periods (40 min / 25 min = 1.6). That is ~16% of placements, about 26,600 items.
        {
            int booted = ZoneWorldObjects.LootSnapshot().Count;
            long placements = GameData.WorldItems.Sum(static group => (long)group.Instances.Count);

            if (placements > 0)
            {
                double q = (double)booted / placements;
                double lifetimes = (double)WorldItemDespawnMs / RespawnTimerMs();
                double steady = q * lifetimes / (1 + (q * lifetimes));

                Console.WriteLine(
                    $"[LOOT-SPAWN] a refill re-rolls EVERY empty spawner slot, not just looted ones "
                        + $"(createLootPlan :400) — {placements:N0} placements at {q * 100:0.0}% "
                        + $"conversion and a {lifetimes:0.0}x item lifetime converge on ~"
                        + $"{steady * placements:N0} ground items, up from the {booted:N0} this boot "
                        + "built. That is the reference's behaviour, not drift; UseReferenceLootModel=false freezes "
                        + "the world at the boot figure.");
            }
        }

        Console.WriteLine(
            "[LOOT-SPAWN] ⚠ UNPROVEN: every number above is from the reference's TypeScript "
                + "(worldobjectmanager.ts + defaultconfig.yaml). The packet capture contains NO "
                + "ground-loot entity and NO ProximateItems packet at all — the reference's recorded player "
                + "was in the skydive at y≈1500 for all 37 s of in-world capture — so nothing in "
                + "this file has a wire oracle. See loot-system-report.md §1.");

        Density();
#pragma warning restore CS0162
    }

    /// <summary>
    /// <b>The metric a click test is judged on.</b> How much loot is actually reachable from where
    /// the player STARTS, which is the question "is the looting any good?" reduces to. Printed at
    /// boot so the next click can be compared against this run without re-deriving anything.
    /// </summary>
    private static void Density()
    {
        List<WorldEntity> loot = ZoneWorldObjects.LootSnapshot();

        if (loot.Count == 0)
        {
            return;
        }

        (float x, float _, float z) = (ZoneMatch.StagingX, ZoneMatch.StagingY, ZoneMatch.StagingZ);

        float nearest = float.MaxValue;
        var rings = new int[ReachRings.Length];

        foreach (WorldEntity entity in loot)
        {
            float dx = entity.X - x;
            float dz = entity.Z - z;
            float distance = MathF.Sqrt((dx * dx) + (dz * dz));

            if (distance < nearest)
            {
                nearest = distance;
            }

            for (int i = 0; i < ReachRings.Length; i++)
            {
                if (distance <= ReachRings[i])
                {
                    rings[i]++;
                }
            }
        }

        Console.WriteLine(
            $"[LOOT-SPAWN] reach from the spawn point ({x:0.0}, {z:0.0}): "
                + string.Join(
                    ", ",
                    ReachRings.Select((radius, i) => $"{rings[i]:N0} within {radius:0} m"))
                + $" — nearest ground item {nearest:N0} m away");

        if (rings[0] == 0)
        {
            Console.WriteLine(
                $"[LOOT-SPAWN] ⚠ THERE IS NO LOOT WITHIN {ReachRings[0]:0} m OF THE SPAWN POINT. "
                    + $"The nearest ground item is {nearest:N0} m away — a player who presses PLAY "
                    + "and walks will see an empty world until they have crossed that. This is not "
                    + "a loot-table fault: Z2_items.json places NO item spawner near the retail "
                    + "KOTK staging airfield, because retail flies you out of it. "
                    + (ZoneDropPoint.DropOnLoot
                        ? "The r22 drop now flies you out too — see the [DROP] lines below."
                        : "ZoneDropPoint.DropOnLoot=false, so the walk is the game."));
        }

        Hotspots(loot, x, z);
    }

    /// <summary>
    /// <b>Where the loot actually is.</b> The densest places on Z2, measured from the built world
    /// and printed at boot.
    ///
    /// <para>
    /// This is not decoration. The one thing standing between this server and a lootable match is
    /// that the drop plane does not fly yet, so a player lands back on the loot-free staging
    /// airfield. Whoever wires the rail needs a line through the loot, and whoever types
    /// <c>tp</c> into the dev console needs somewhere to go; both are this list. It is derived
    /// mechanically — a 150-metre grid over the ground items, the busiest cells first, thinned so
    /// no two reported centres are within 300 m of each other — so it moves with the world instead
    /// of being a set of coordinates somebody once wrote down.
    /// </para>
    /// </summary>
    private static void Hotspots(List<WorldEntity> loot, float spawnX, float spawnZ)
    {
        const float Cell = 150f;
        const int Report = 6;

        // r22-loot-reachability: the derivation moved to ZoneDropPoint.Derive, unchanged (150 m
        // grid, busiest cells first, centres thinned to 300 m apart). It lives there because the
        // DROP now aims at these places and /tp names them, and two copies of "where the loot is"
        // that could disagree is exactly the drift a boot census exists to catch.
        List<ZoneDropPoint.Place> picked = [.. ZoneDropPoint.Derive(loot).Take(Report)];

        Console.WriteLine(
            $"[LOOT-SPAWN] densest {picked.Count} place(s) on Z2 (items within {Cell:0} m, centres "
                + $"at least {Cell * 2:0} m apart): "
                + string.Join(
                    ", ",
                    picked.Select(p =>
                        $"{p.Count} @ ({p.X:0}, {p.Z:0}) "
                            + $"[{MathF.Sqrt(((p.X - spawnX) * (p.X - spawnX)) + ((p.Z - spawnZ) * (p.Z - spawnZ))):N0} m from spawn]")));
    }

    /// <summary>Rings the reach census reports, world units. 150 is an item's own render distance
    /// — inside it a player can SEE loot; 1,000 is about three minutes on foot.</summary>
    private static readonly float[] ReachRings = [150f, 300f, 600f, 1_000f];

    /// <summary>Numbers for <c>--selftest-world</c> and the report.</summary>
    public static (int Passes, int Respawned, int Despawned, int Reclaimed) Counters =>
        (RefillPasses, ItemsRespawned, ItemsDespawned, SpawnersReclaimed);

    /// <summary>Offline hook for <c>--selftest-world</c>: run one sweep at a caller-chosen clock
    /// so the timers can be exercised without waiting 25 minutes.</summary>
    public static void SweepForTest(long nowMs) => Sweep(nowMs);

    /// <summary>Offline hook for <c>--selftest-world</c>: pretend the world was built this long
    /// ago, so the despawn arithmetic can be driven past its limits.</summary>
    public static void SetClocksForTest(long bootMs, long lastRefillMs)
    {
        BootClockMs = bootMs;
        LastRefillMs = lastRefillMs;
        RefillGroupCursor = 0;
        RefillInstanceCursor = 0;
    }

    /// <summary>Offline hook for <c>--selftest-world</c>: how many removals are queued for
    /// sessions to drain.</summary>
    public static int PendingRemovals => Removals.Count;
}
