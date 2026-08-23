using System.Text.Json;
using LoginServer.Data;

namespace LoginServer.Zone;

// RetailRandomAirSpawn and StagingZeroDamage are `static readonly`, not `const`, precisely so
// neither position of either switch produces unreachable-code warnings; nothing here needs a
// #pragma.

/// <summary>
/// <b>RETAIL PRE-SEASON 3 SPAWN — you fall out of the sky over a random part of the map, and
/// nothing in the staging camp can hurt you.</b>
///
/// <para>
/// Round 28 (r28-retail-spawn), implementing §B3/§B5 of
/// <c>docs\retail-ps3\00-SPEC.md</c>. Two behaviours live here:
/// </para>
///
/// <list type="number">
/// <item>
/// <b>The air spawn.</b> Retail King of the Kill on this build (0.23.4.161178 = the Game Update
/// 3/8 client, live 2017-03-08 → 04-06) put every player in the air <b>at a random location above
/// the map, inside a bounded spawn area, with the parachute already open</b>. There is no plane, no
/// free-fall phase, and — on THIS build — no relationship between where you spawn and where the
/// first safe zone is.
/// <list type="bullet">
/// <item>"Players begin matches by parachuting in from a random location above the map."
/// (S45, Wikipedia mirror) — SECONDARY.</item>
/// <item>"At the start of a match, you'll parachute in to The Arena with no gear, no weapons, and
/// up to 149 other players." (S26, Daybreak's own King of the Kill guide) — PROVEN cap 150,
/// PROVEN "parachute", no mention of a plane.</item>
/// <item>The spawn area is BOUNDED, and that is proven by the Combat Update's own note eighteen
/// months later: <i>"Initial parachute spawn area increased 25%"</i> (S19, 2017-08-29). You cannot
/// enlarge an area that does not exist. Its SIZE was never published; the default below exposes
/// the whole measured playable rectangle and leaves an environment dial for later evidence.</item>
/// <item>Spawn placement became gas-relative only on 2017-06-29: <i>"Spawn placement is now based
/// on the location of the initial gas ring"</i> (S17). That is three months AFTER this build, so
/// on this build the two are independent — INFERRED from the change.</item>
/// <item>No free-fall: no 2016–2018 Daybreak note mentions a player aircraft or a skydive phase,
/// and Combat Practice (Nov 2017) says "There won't be any parachuting in Combat Practice" (S23) —
/// INFERRED. The emulator footage measured this round spawns the player already mounted on the
/// canopy, which is also what <see cref="ZoneMount.DeployParachute"/> does.</item>
/// </list>
/// The OFF position of <see cref="RetailRandomAirSpawn"/> is the round-24 loot rail
/// (<see cref="ZoneDropPoint"/>): one line across the map through a dense town, re-rolled per
/// match. That rail exists because round 22 measured ZERO item spawners within 1,114 m of the
/// staging compound and a player who dropped straight back down into it saw an empty world for a
/// kilometre. The retail spawn keeps that lesson as a guard rather than as a policy — see
/// <see cref="LootProximityMetres"/>.
/// </item>
/// <item>
/// <b>Zero damage in the staging camp.</b> "Consider this your 'staging area' before a match. You
/// can throw a few punches, but you won't actually be doing any damage." (S26) — PROVEN. The server
/// already suppressed FALL damage for the whole lobby phase (round 23, after a player lost 27 % of
/// their health to the compound's drainage canal 137 log lines before the match dropped). It did
/// not suppress punches, bullets or explosions. <see cref="StagingZeroDamage"/> makes every damage
/// source zero in the pre-match and post-match phases; see
/// <see cref="ZoneMatchFlow.IsDamageSuppressed"/>, which is the single predicate
/// <c>ZoneCombat.ApplyDamage</c> consults.
/// </item>
/// </list>
///
/// <para><b>WHAT THE PLAYER WILL SEE.</b> Press PLAY, stand in Fort Destiny, punch someone and
/// watch their health bar not move; when the countdown ends the screen goes black for a moment and
/// you are hanging under an open canopy over a random part of The Arena — a different part every
/// match, over land, never over Ruby Lake, and not over the same town as the player next to
/// you.</para>
/// </summary>
internal static class ZoneRetailSpawn
{
    // =============================================================================================
    //  SWITCHES
    // =============================================================================================

    /// <summary>
    /// <b>ON (default): the retail random air spawn.</b> Every player gets their own uniform random
    /// point inside the bounded spawn area. OFF: the round-24 loot rail — one line through a dense
    /// town, the whole roster spaced 8 m apart along it (<see cref="ZoneDropPoint"/>).
    ///
    /// <para>Flip with <c>H1Z1_RETAIL_AIR_SPAWN=0</c> so a click-test can bisect the two without a
    /// rebuild.</para>
    /// </summary>
    internal static readonly bool RetailRandomAirSpawn =
        (Environment.GetEnvironmentVariable("H1Z1_RETAIL_AIR_SPAWN") ?? "1")
            is not ("0" or "false" or "FALSE");

    /// <summary>
    /// <b>ON (default): nothing in the staging camp does damage.</b> PROVEN retail behaviour (S26).
    /// OFF restores the round-23 gate, which was fall damage only.
    ///
    /// <para>Flip with <c>H1Z1_STAGING_ZERO_DAMAGE=0</c>.</para>
    /// </summary>
    internal static readonly bool StagingZeroDamage =
        (Environment.GetEnvironmentVariable("H1Z1_STAGING_ZERO_DAMAGE") ?? "1")
            is not ("0" or "false" or "FALSE");

    // =============================================================================================
    //  THE SPAWN AREA
    // =============================================================================================

    /// <summary>
    /// <b>GUESS.</b> The fraction of each axis' extent removed from EACH side of the playable
    /// rectangle to get the spawn area, so the retained width is <c>(1 - 2 × margin)</c> of the
    /// map's. The default is now 0: every land/loot-qualified point in the measured playable
    /// rectangle can be selected, matching the player's expectation of "anywhere on the map".
    ///
    /// <para>
    /// Retail's exact boundary was never published. What IS published is that the area existed and
    /// that Daybreak enlarged it by 25 % in August 2017 (S19). The water and loot guards below
    /// still reject unusable points; <c>H1Z1_SPAWN_MARGIN</c> can restore an inset if later capture
    /// evidence supplies the retail boundary.
    /// </para>
    /// <para><c>H1Z1_SPAWN_MARGIN=0.0</c> spawns over the whole playable rectangle;
    /// <c>=0.25</c> is a tight central box.</para>
    /// </summary>
    internal static readonly float MarginFraction =
        ReadFloat("H1Z1_SPAWN_MARGIN", 0f, 0f, 0.45f);

    /// <summary>
    /// <b>GUESS.</b> Minimum distance between any two players' spawn points, in world units
    /// (= metres on Z2). Retail published nothing; 40 m is far enough that two canopies are not
    /// tangled at spawn (parachute collision is present on this build, S14) and small enough that
    /// 150 of them fit in the area with room to spare. <c>H1Z1_SPAWN_MIN_SEPARATION</c>.
    /// </summary>
    internal static readonly float MinSeparationMetres =
        ReadFloat("H1Z1_SPAWN_MIN_SEPARATION", 40f, 0f, 500f);

    /// <summary>
    /// <b>GUESS, and a guard rather than a rule.</b> A candidate point is rejected when there is no
    /// ground item within this radius. It keeps edge/corner terrain useful while still allowing
    /// every qualified part of the full map to be selected, and prevents the round-22 defect
    /// (dropping into a kilometre of empty world).
    /// <c>H1Z1_SPAWN_LOOT_RADIUS=0</c> disables it.
    /// </summary>
    internal static readonly float LootProximityMetres =
        ReadFloat("H1Z1_SPAWN_LOOT_RADIUS", 400f, 0f, 4_000f);

    /// <summary>
    /// The drop altitude, absolute world Y.
    ///
    /// <para>
    /// <b>1500 is capture-proven</b> for the reference implementation's live server: three in-plane players sat at
    /// y = 1500 and an airborne parachute one frame under it at 1499.67
    /// (<c>entities_layouts.md</c> §1.2). Retail's own number is NOT published and there is no
    /// retail footage on disk to measure it from — <c>02-footage-timeline.md</c>'s verdict is that
    /// all 20 Downloads clips are emulator or ours, so its "41.8 s under canopy" is an emulator
    /// descent from an unknown altitude and cannot fix ours. 1500 therefore stands, and
    /// <c>H1Z1_DROP_ALTITUDE</c> exists so that a measured retail descent can be dialled in later
    /// without a rebuild: at the client's own chute rate, altitude = ground + (rate × seconds).
    /// </para>
    /// </summary>
    internal static readonly float DropAltitude =
        ReadFloat("H1Z1_DROP_ALTITUDE", ZoneMatchFlow.RetailDropAltitude, 100f, 8_000f);

    /// <summary>Padding added to every water rectangle before the containment test, so a spawn
    /// never lands on the shoreline pixel. GUESS, 8 m.</summary>
    internal const float WaterEdgePaddingMetres = 8f;

    /// <summary>How many uniform draws a single point gets before the pairwise rule is relaxed for
    /// it. Rejection sampling accepts 86 % of draws at the default margin, so 200 is four orders of
    /// magnitude of headroom; the cap exists only so a pathological world cannot hang the drop.
    /// </summary>
    private const int MaxAttemptsPerPoint = 200;

    /// <summary>The seed dial, shared with <see cref="ZoneDropPoint.RailSeedBase"/> so one
    /// environment variable replays a whole session's drops either way the switch is set.</summary>
    internal static int SeedBase => ZoneDropPoint.RailSeedBase;

    internal readonly record struct Area(float MinX, float MinZ, float MaxX, float MaxZ)
    {
        internal float Width => MaxX - MinX;

        internal float Depth => MaxZ - MinZ;

        internal bool Contains(float x, float z) =>
            x >= MinX && x <= MaxX && z >= MinZ && z <= MaxZ;
    }

    /// <summary>
    /// The bounded spawn area: the world's measured playable rectangle
    /// (<see cref="ZoneDropPoint.PlayableBounds"/> — the extent of every ground item on Z2, which is
    /// x ≈ [-4048, 4072], z ≈ [-3964, 4043]) inset by <see cref="MarginFraction"/> on each side.
    ///
    /// <para>
    /// Deriving it from the LOOT extent rather than from the terrain header does one more useful
    /// thing for free: the retail staging plateau sits at z ≈ -4873, which is 900 m outside the
    /// loot rectangle, so the spawn area can never put a parachuting player back in the
    /// loot-free compound they just left.
    /// </para>
    /// </summary>
    internal static Area SpawnArea
    {
        get
        {
            (float minX, float minZ, float maxX, float maxZ) = ZoneDropPoint.PlayableBounds;

            float insetX = (maxX - minX) * MarginFraction;
            float insetZ = (maxZ - minZ) * MarginFraction;

            return new Area(minX + insetX, minZ + insetZ, maxX - insetX, maxZ - insetZ);
        }
    }

    // =============================================================================================
    //  WATER — the one thing a uniform random point over an 8 km map will otherwise find
    // =============================================================================================

    /// <summary>One axis-aligned water surface, centred on its pivot. <c>HX</c>/<c>HZ</c> are half
    /// extents in world units.</summary>
    internal readonly record struct WaterTile(string Model, float X, float Y, float Z, float HX, float HZ);

    private static WaterTile[]? water;
    private static string waterNote = "not loaded";

    /// <summary>
    /// <b>WHERE Z2'S WATER IS, and how we know.</b>
    ///
    /// <para>
    /// The server had no runtime idea. <c>Z2_items.json</c> is loot spawners, <c>Z2_doors.json</c>
    /// is doors, <c>Z2_vehicleLocations.json</c> is 403 car pads; not one of them says "lake", and
    /// the 165 MB <c>Z2.objects.json</c> does not ship. Two of its 789 placed model types ARE the
    /// water surface: <c>Common_Props_Water_Lake128.adr</c> (276 instances) and
    /// <c>Common_Props_Water_Lake01.adr</c> (1). All 277 have <c>rotationDegrees.y == 0</c>, so
    /// every one is an axis-aligned rectangle, and the base size is PROVEN by the tiling: inside
    /// each scale group the nearest-neighbour spacing is exactly <c>128 × scale</c> (scale 1.0 →
    /// 128.00, scale 1.5 → 192.00, scale 2.56 → 327.3, scale 1.598 → 204.00). 277 rectangles,
    /// 6.88 km² of surface, cut to a 39 KB file by
    /// <c>out\wave20260822-r28\retail-spawn\gen-water-mask.py</c> — the same shape of derived cut
    /// round 27 made for the staging props, and for the same reason.
    /// </para>
    /// <para>
    /// A missing or unreadable file is NOT fatal: the mask is then empty, the boot line says so
    /// loudly, and the spawn falls back to bounds + loot proximity alone. Override the path with
    /// <c>H1Z1_Z2_WATER</c>.
    /// </para>
    /// </summary>
    internal static IReadOnlyList<WaterTile> Water
    {
        get
        {
            if (water is not null)
            {
                return water;
            }

            string path = Environment.GetEnvironmentVariable("H1Z1_Z2_WATER") is { Length: > 0 } fromEnv
                ? fromEnv
                : Path.Combine(AppContext.BaseDirectory, "Data", "kotk", "z2-water.json");

            try
            {
                using FileStream stream = File.OpenRead(path);
                WaterFile file =
                    JsonSerializer.Deserialize<WaterFile>(stream, GameData.SerializerOptions)
                    ?? throw new InvalidDataException("z2-water.json deserialised to null");

                water = [.. file.Tiles.Select(t => new WaterTile(t.M, t.X, t.Y, t.Z, t.Hx, t.Hz))];

                double area = water.Sum(t => 4.0 * t.HX * t.HZ);

                waterNote =
                    $"{water.Length} water tile(s) ({area / 1e6:0.00} km² of surface) from "
                        + $"{file.Source}";
            }
            catch (Exception error)
            {
                water = [];
                waterNote = $"UNAVAILABLE ({error.GetType().Name}: {error.Message}) — spawn points "
                    + "are NOT water-checked this boot";
            }

            return water;
        }
    }

    internal static string WaterNote
    {
        get
        {
            _ = Water;
            return waterNote;
        }
    }

    /// <summary>True when (x, z) is inside any water rectangle, grown by
    /// <see cref="WaterEdgePaddingMetres"/>.</summary>
    internal static bool IsOverWater(float x, float z)
    {
        foreach (WaterTile tile in Water)
        {
            if (MathF.Abs(x - tile.X) <= tile.HX + WaterEdgePaddingMetres
                && MathF.Abs(z - tile.Z) <= tile.HZ + WaterEdgePaddingMetres)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>True when the point is somewhere a player can usefully land: inside the spawn area,
    /// not over water, and with ground loot within <see cref="LootProximityMetres"/>.</summary>
    internal static bool IsLandable(float x, float z, out string why)
    {
        if (!SpawnArea.Contains(x, z))
        {
            why = "outside the spawn area";
            return false;
        }

        if (IsOverWater(x, z))
        {
            why = "over water";
            return false;
        }

        if (LootProximityMetres > 0f
            && ZoneWorldObjects.Populated
            && ZoneDropPoint.Within(x, z, LootProximityMetres) == 0)
        {
            why = $"no ground item within {LootProximityMetres:0} m";
            return false;
        }

        why = string.Empty;
        return true;
    }

    // =============================================================================================
    //  THE POINTS
    // =============================================================================================

    internal readonly record struct Roll(
        int MatchNumber, int Seed, int Count, float MinPairwise, int Relaxed, Area Area);

    private static (float X, float Z)[] points = [];
    private static Roll? roll;

    /// <summary>The roll this match is flying, or null before the first one.</summary>
    internal static Roll? Current => roll;

    /// <summary>Drops the cached points so the next <see cref="PointFor"/> re-rolls. The self-tests
    /// use it; so does <see cref="ZoneDropPoint.ForgetRail"/>.</summary>
    internal static void Forget()
    {
        roll = null;
        points = [];
    }

    /// <summary>
    /// Rolls <paramref name="count"/> spawn points for <paramref name="matchNumber"/>, seeded, and
    /// prints the <c>[DROP]</c> line. Idempotent: called again with the same match number and count
    /// it returns the same points.
    /// </summary>
    internal static Roll BeginMatch(int matchNumber, int count)
    {
        count = Math.Clamp(count, 1, ZoneMatchFlow.MaxPlayers);

        if (roll is { } cached && cached.MatchNumber == matchNumber && cached.Count >= count)
        {
            return cached;
        }

        int seed = SeedBase + matchNumber;
        var rng = new Random(seed);
        Area area = SpawnArea;

        var chosen = new List<(float X, float Z)>(count);
        int relaxed = 0;

        // The H1Z1_DROP_POINT pin stays exactly what it was: every player at one point, which is
        // what a solo tester who wants to be somewhere specific asks for. It bypasses the area, the
        // water test and the pairwise rule on purpose — it is a debug pin, not a spawn policy.
        if (ZoneDropPoint.ConfiguredPoint is { } pinned)
        {
            for (int i = 0; i < count; i++)
            {
                chosen.Add((pinned.X, pinned.Z));
            }

            points = [.. chosen];
            roll = new Roll(matchNumber, seed, count, 0f, 0, area);

            Console.WriteLine(
                $"[DROP] retail random air spawn: PINNED by H1Z1_DROP_POINT to "
                    + $"({pinned.X:0.#}, {pinned.Z:0.#}) — all {count} player(s) at one point, "
                    + "no area, no water test, no separation");

            return roll.Value;
        }

        float minSquared = MinSeparationMetres * MinSeparationMetres;
        int waterRejects = 0, lootRejects = 0, closeRejects = 0;

        for (int i = 0; i < count; i++)
        {
            (float X, float Z) best = default;
            bool placed = false;

            for (int attempt = 0; attempt < MaxAttemptsPerPoint; attempt++)
            {
                float x = area.MinX + ((float)rng.NextDouble() * area.Width);
                float z = area.MinZ + ((float)rng.NextDouble() * area.Depth);

                if (IsOverWater(x, z))
                {
                    waterRejects++;
                    continue;
                }

                if (LootProximityMetres > 0f
                    && ZoneWorldObjects.Populated
                    && ZoneDropPoint.Within(x, z, LootProximityMetres) == 0)
                {
                    lootRejects++;
                    continue;
                }

                // Remember the first point that is on land even if it is too close to a neighbour:
                // a relaxed point on land beats a perfectly spaced point in a lake.
                if (!placed)
                {
                    best = (x, z);
                    placed = true;
                }

                if (minSquared <= 0f || TooClose(chosen, x, z, minSquared) is false)
                {
                    best = (x, z);
                    goto accepted;
                }

                closeRejects++;
            }

            if (!placed)
            {
                // Nothing on land in 200 draws. Fall back to the area centre rather than leaving a
                // player without a point; the boot line will be shouting about the water mask.
                best = ((area.MinX + area.MaxX) / 2f, (area.MinZ + area.MaxZ) / 2f);
            }
            else
            {
                relaxed++;
            }

        accepted:
            chosen.Add(best);
        }

        points = [.. chosen];
        roll = new Roll(matchNumber, seed, count, MinSeparationMetres, relaxed, area);

        float worst = float.MaxValue;

        for (int i = 0; i < points.Length; i++)
        {
            for (int j = i + 1; j < points.Length; j++)
            {
                float dx = points[i].X - points[j].X;
                float dz = points[i].Z - points[j].Z;
                worst = MathF.Min(worst, MathF.Sqrt((dx * dx) + (dz * dz)));
            }
        }

        Console.WriteLine(
            $"[DROP] retail random air spawn: match #{matchNumber} area x∈[{area.MinX:0}, "
                + $"{area.MaxX:0}] z∈[{area.MinZ:0}, {area.MaxZ:0}] "
                + $"({area.Width / 1000f:0.00} × {area.Depth / 1000f:0.00} km, "
                + $"{MarginFraction * 100f:0.#} % margin), {count} player(s) → {points.Length} "
                + $"point(s), min pairwise {(points.Length > 1 ? $"{worst:0.0}" : "n/a")} m "
                + $"(floor {MinSeparationMetres:0}), seed {seed}, altitude y={DropAltitude:0}. "
                + $"Rejected {waterRejects} over water / {lootRejects} loot-poor / {closeRejects} "
                + $"too close"
                + (relaxed > 0 ? $"; {relaxed} point(s) had the separation relaxed" : string.Empty)
                + $". H1Z1_DROP_SEED={SeedBase} replays this sequence.");

        return roll.Value;
    }

    private static bool TooClose(List<(float X, float Z)> taken, float x, float z, float minSquared)
    {
        foreach ((float px, float pz) in taken)
        {
            float dx = px - x;
            float dz = pz - z;

            if ((dx * dx) + (dz * dz) < minSquared)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// This player's spawn point. <paramref name="index"/> is their roster slot;
    /// <paramref name="total"/> is the roster size, used only to size the roll the first time it is
    /// asked for.
    /// </summary>
    internal static (float X, float Z)? PointFor(int index, int total)
    {
        if (!RetailRandomAirSpawn)
        {
            return null;
        }

        if (roll is null || points.Length < Math.Max(1, total))
        {
            _ = BeginMatch(SharedMatch.MatchNumber, Math.Max(1, total));
        }

        return points.Length == 0
            ? null
            : points[((index % points.Length) + points.Length) % points.Length];
    }

    // =============================================================================================
    //  THE LOBBY TABLE (spec §B3, item 3)
    // =============================================================================================

    /// <summary>One row of <see cref="RetailLobbyTable"/>.</summary>
    /// <param name="Name">Which row this is, for the boot line.</param>
    /// <param name="LobbySeconds">Length of the staging countdown.</param>
    /// <param name="MinPlayers">Below this the countdown HOLDS at full length.</param>
    /// <param name="BannerSeconds">The <c>cf 14</c> "Match starts in N seconds." banner steps.</param>
    /// <param name="WaitingLabel">Countdown widget label while holding (13198 "Waiting for
    /// players...").</param>
    /// <param name="CountingLabel">Countdown widget label while counting (13356 "Starting game
    /// ...").</param>
    /// <param name="Grade">Evidence grade of the row as a whole.</param>
    internal readonly record struct LobbyRow(
        string Name,
        int LobbySeconds,
        int MinPlayers,
        int[] BannerSeconds,
        uint WaitingLabel,
        uint CountingLabel,
        string Grade);

    /// <summary>
    /// <b>ONE TABLE for every lobby number, so a measured retail row can be dropped in without
    /// touching the state machine.</b>
    ///
    /// <para>
    /// <b>The ON row is deliberately identical to the OFF row, and here is why.</b> The spec asked
    /// for retail's staging length, min-player policy, banner cadence and countdown labels to come
    /// from frame measurement. The footage agent finished this round and its verdict is that
    /// <b>none of the twenty clips in Downloads is retail 2017</b>: every match-flow clip is an
    /// h1emu-family EMULATOR session (the 22 reference_stills too), and <c>test1_19_9mb</c> is the
    /// captured reference server. So there is no measured retail lobby number in existence on this disk, and
    /// none was ever published — the only primary statement about lobby length in the whole record
    /// is a policy, not a number: <i>"The main point was to keep matches going as quickly as
    /// possible with as little time in between as possible."</i> (S12, Apr 2017).
    /// </para>
    /// <para>
    /// The emulator DID show a cadence — banners at 60 / 30 / 10 / <b>5</b> s with the green
    /// "Waiting for players… NN" widget reading two seconds behind each banner — and the 5 s step is
    /// the one thing in it that costs nothing to adopt. It ships as
    /// <see cref="RetailFiveSecondBanner"/>, default OFF, graded GUESS, because an emulator's
    /// choice is not retail's.
    /// </para>
    /// <para>
    /// What the CLIENT fixes either way (PROVEN, <c>03-client-match-flow.md</c> C3/C11): the
    /// countdown label must be slotless and &gt; 0 or the widget is a no-op; the queue dialog is a
    /// client-side 1 Hz timer that auto-accepts at 0; nothing in the client's own data holds a
    /// lobby length (<c>ClientTimerDefinitions.txt</c> is empty), so the number is ours to choose.
    /// </para>
    /// </summary>
    /// <summary>
    /// 13198 <c>Match.WaitingForPlayers</c> "Waiting for players...". A <c>const</c> because
    /// <see cref="ZoneMatchFlow"/> pattern-matches on it when it names the widget's label for
    /// <c>/matchstatus</c>, and C# pattern constants must be compile-time. Both rows of the table
    /// carry it; a future row that wanted a DIFFERENT label would have to turn that switch
    /// expression into an if-chain, which is the only thing this const costs.
    /// </summary>
    internal const uint LobbyWaitingLabel = 13198;

    /// <summary>13356 <c>SyncTeleport.StartingMatch</c> "Starting game ...". See
    /// <see cref="LobbyWaitingLabel"/> for why it is a const.</summary>
    internal const uint LobbyCountingLabel = 13356;

    internal static readonly LobbyRow[] RetailLobbyTable =
    [
        new(
            Name: "OFF — the reference implementation's-server / round-24 lobby",
            LobbySeconds: 120,
            MinPlayers: 1,
            BannerSeconds: [60, 30, 10],
            WaitingLabel: LobbyWaitingLabel,
            CountingLabel: LobbyCountingLabel,
            Grade: "PROVEN client-side (labels render; C3), GUESS numbers"),

        new(
            Name: "ON — retail Pre-Season 3",
            LobbySeconds: 120,
            MinPlayers: 1,
            BannerSeconds: [60, 30, 10],
            WaitingLabel: LobbyWaitingLabel,
            CountingLabel: LobbyCountingLabel,
            Grade: "retail lobby length / min players / banner cadence UNPUBLISHED and NOT "
                + "measurable (no retail footage exists on disk — 02-footage-timeline.md §1); "
                + "Daybreak said only 'keep matches going as quickly as possible' (S12). Row = OFF "
                + "row until a retail capture or a dated note supplies a number."),
    ];

    /// <summary>The row in force. Both rows carry the same numbers this round — see the table's
    /// remarks — so this selects a NAME and a GRADE for the boot line, not a behaviour.</summary>
    internal static LobbyRow Lobby => RetailLobbyTable[RetailRandomAirSpawn ? 1 : 0];

    /// <summary>
    /// <b>OFF (default), GUESS.</b> Adds a fourth "Match starts in 5 seconds." banner step. The
    /// emulator footage measured this round sends 60 / 30 / 10 / 5; retail's cadence is unpublished
    /// and our three steps are what every click-test so far has seen. <c>H1Z1_BANNER_5=1</c>.
    /// </summary>
    internal static readonly bool RetailFiveSecondBanner =
        (Environment.GetEnvironmentVariable("H1Z1_BANNER_5") ?? "0") is "1" or "true" or "TRUE";

    /// <summary>The banner steps actually used, longest first — the table's row plus the optional
    /// 5 s step.</summary>
    internal static int[] BannerSeconds =>
        RetailFiveSecondBanner ? [.. Lobby.BannerSeconds, 5] : Lobby.BannerSeconds;

    // =============================================================================================
    //  SPEC B5 - VEHICLES AND AIRDROPS
    // =============================================================================================

    /// <summary>
    /// <b>THE FOUR RETAIL VEHICLE TYPES, and why nothing here places them.</b>
    ///
    /// <para>
    /// "off-roaders, police cars, trucks, and ATVs are all able to be entered and driven, but keep
    /// your eye on the gas gauge!" (S26, Daybreak's own King of the Kill guide) - PROVEN, all four
    /// present on this build. They already are: <c>Z2_vehicleLocations.json</c>'s 403 pads carry
    /// vehicleId 1 x165 (Off-Roader), 2 x113 (Pickup), 3 x43 (Police Car), 5 x82 (ATV), and
    /// <c>ZoneWorldObjects.VehicleModelFor</c> maps all four to their models (10060 / 9258 / 9301 /
    /// 9588). <c>--selftest-match</c> now asserts that the placer's 150-car draw contains at least
    /// one of each rather than trusting the draw; on the shipped world it comes out 62 / 43 / 22 /
    /// 23.
    /// </para>
    /// <para>
    /// <b>Counts stay ours.</b> Retail never published one. What is published is that per-type
    /// spawn caps existed and moved - "More ATVs added to map edges" (12/6/2016), "ATV spawn count
    /// doubled in The Arena", "Off-roader, pickup truck, police car spawn caps raised 17%"
    /// (2017-08-29, S19/S30) - which proves the mechanism and no number. Our 150 cap and its dials
    /// (<c>H1Z1_VEHICLE_CAP</c>, <c>H1Z1_VEHICLE_GUARANTEE</c>, <c>H1Z1_VEHICLE_PLACEMENT</c>) are
    /// unchanged by this round.
    /// </para>
    /// <para>
    /// <b>NOT modelled, and deliberately.</b> (a) The <b>ATV needed a key or a hotwire</b> until
    /// 2017-08-29 ("ATV no longer requires a key", S19) - PROVEN for this build, and not
    /// implemented here: our vehicles have no key/hotwire model at all, so adding one for the ATV
    /// alone would make it the only unusable car. Logged as a known deviation rather than a bug.
    /// (b) Vehicle degradation, torque loss and the vehicle-health HUD are the <b>2017-04-06</b>
    /// update (S9) and are correctly ABSENT from this build. (c) Turbo is present (S1) and this
    /// server already sends it (<c>ZoneVehicles.TurboBoost</c>). (d)
    /// <c>ZoneVehicles</c>'s two hardcoded cars (Offroader + Pickup) are a no-world-data fallback
    /// that <c>SkipFallbackWhenWorldCovers</c> suppresses whenever the real pads load; they are not
    /// the pool and are left alone so the world dumps stay byte-frozen.
    /// </para>
    /// </summary>
    internal const bool RetailVehicleTypesDocumented = true;

    /// <summary>
    /// <b>OFF, and this round does not turn it on.</b> The retail facts, recorded so nobody
    /// re-researches them:
    ///
    /// <list type="bullet">
    /// <item><b>Automatic, never player-called.</b> Airdrop Tickets were phased out on 2016-09-20
    /// and the remaining ones were converted to Scrap during the 2017-01-25 downtime ("Airdrop
    /// Tickets have been phased out and will be converted during downtime to Scrap", S1) - PROVEN.
    /// On this build an airdrop is something the server decides.</item>
    /// <item><b>A plane delivers it.</b> "The airdrop plane and drop itself now move slightly
    /// faster" (2017-11-15, S22) - PROVEN that a plane existed before that date.</item>
    /// <item><b>One crate, with a smoke flare.</b> "The airdrop crate smoke flare should render at
    /// a longer distance" (2017-04-20, S14) - PROVEN flare. One crate per drop until Feb 2018
    /// ("up to 3 drops instead of 1", S24) - INFERRED for PS3.</item>
    /// <item><b>A bomber strafes near it</b> ("bombers pass by and fire bombs in a straight line",
    /// S24) - SECONDARY for this build.</item>
    /// <item><b>Cadence and trigger were never published</b>, and no retail footage exists on disk
    /// to measure one (02-footage-timeline.md). That is why this stays off: an invented drop
    /// schedule would be a number nobody could bisect.</item>
    /// <item><b>The wire shape is already known</b> if it is ever wanted: the supply-drop plane is
    /// <c>cCommandPacketDeliveryDisplayInfo (0x09 0x0050)</c>, 14 waypoints of
    /// <c>{f32 t, f32 x, f32 y, f32 z, f32 w}</c> with <c>t</c> normalised 0..1 and y held constant
    /// at 867.593 in the reference implementation's capture (entities_layouts.md 5.6) - PROVEN bytes.</item>
    /// </list>
    /// </summary>
    internal const bool RetailAirdrops = false;

    // =============================================================================================
    //  BOOT LINE
    // =============================================================================================

    /// <summary>Printed once at boot, next to the other world lines, so a click-test log says which
    /// spawn it was running before anybody has to read the code.</summary>
    internal static void Announce()
    {
        Console.WriteLine(
            "[DROP] retail spawn: RetailRandomAirSpawn "
                + (RetailRandomAirSpawn
                    ? "ON — every player parachutes from their own random point inside a bounded "
                        + "area (retail PS3: S45/S19/S17, SECONDARY/INFERRED)"
                    : "OFF — the round-24 loot rail (one line through a dense town)")
                + $"; StagingZeroDamage {(StagingZeroDamage ? "ON — punches, bullets and falls all "
                    + "do 0 in the staging camp (PROVEN, S26)" : "OFF — fall damage only")}"
                + $"; altitude y={DropAltitude:0} (capture-proven 1500 unless H1Z1_DROP_ALTITUDE)"
                + $"; lobby row \"{Lobby.Name}\" {Lobby.LobbySeconds}s, minPlayers "
                + $"{Lobby.MinPlayers}, banners [{string.Join("/", BannerSeconds)}]");

        Console.WriteLine($"[DROP] water mask: {WaterNote}");

        if (Water.Count == 0)
        {
            Console.WriteLine(
                "[DROP] ⚠ NO WATER MASK — a random air spawn can put a player over a lake. "
                    + "Regenerate Data\\kotk\\z2-water.json with "
                    + "out\\wave20260822-r28\\retail-spawn\\gen-water-mask.py, or point "
                    + "H1Z1_Z2_WATER at it.");
        }

        if (ZoneWorldObjects.Populated)
        {
            Area area = SpawnArea;

            Console.WriteLine(
                $"[DROP] spawn area x∈[{area.MinX:0}, {area.MaxX:0}] z∈[{area.MinZ:0}, "
                    + $"{area.MaxZ:0}] = {area.Width / 1000f:0.00} × {area.Depth / 1000f:0.00} km "
                    + $"({MarginFraction * 100f:0.#} % of each extent removed per side, GUESS); "
                    + $"separation floor {MinSeparationMetres:0} m (GUESS), loot guard "
                    + $"{LootProximityMetres:0} m");
        }
    }

    // =============================================================================================
    //  ENV HELPERS
    // =============================================================================================

    private static float ReadFloat(string name, float fallback, float min, float max) =>
        float.TryParse(
            Environment.GetEnvironmentVariable(name),
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out float value) && value >= min && value <= max
            ? value
            : fallback;

    private sealed class WaterFile
    {
        public string Source { get; set; } = "?";

        public List<WaterRow> Tiles { get; set; } = [];
    }

    private sealed class WaterRow
    {
        public string M { get; set; } = string.Empty;

        public float X { get; set; }

        public float Y { get; set; }

        public float Z { get; set; }

        public float Hx { get; set; }

        public float Hz { get; set; }
    }
}
