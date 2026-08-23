namespace LoginServer.Zone;

// DropOnLoot / RailSpread are `static readonly`, not `const`, precisely so neither position of the
// switch produces unreachable-code warnings; nothing here needs a #pragma. SpawnAtDropPoint is
// environment-driven and therefore never constant-folded either.

/// <summary>
/// <b>WHERE THE DROP PUTS YOU — the one thing standing between this server and a lootable match.</b>
///
/// <para>
/// The 2026-08-20 19:35 click test logged, at world entry:
/// </para>
/// <code>
///   [WORLD] stream pos=(-239.8, -4880.0) sent 5/5 in range (loot 0, doors 5, vehicles 0 ...)
///   [LOOT]  InventoryWindow/open — proximity 0 item(s), ProximateItems.List 6 B      x 6
/// </code>
/// <para>
/// Round 21 put the pre-game lobby in the real retail KOTK staging airfield
/// (<see cref="ZoneStagingCompound"/>) and that was right: five independent props identify it and
/// it is the only y ~ 506 region on Z2. But r22-loot-system then measured what nobody had:
/// <c>Z2_items.json</c> places <b>ZERO item spawners within 1,114 metres of it</b>, over all
/// 166,158 rows. The old city spawn had 2,771 within 150 m. <b>Retail gets away with a loot-free
/// lobby because it flies you out of it</b>; our drop lifted the player 994 m straight up and put
/// them back down inside the same walled compound. A player who pressed PLAY and walked saw an
/// empty world for a kilometre.
/// </para>
///
/// <para><b>WHAT THIS FILE DOES.</b> It moves the drop's X/Z — and nothing else. The altitude
/// arithmetic, the packet, the order of the burst and the phase machine in
/// <see cref="ZoneMatchFlow"/> are untouched; <c>DropClient</c> asks this file for a landing X/Z
/// instead of reusing the player's own. That is the smallest change that turns the drop into the
/// thing it is for.</para>
///
/// <para><b>THE RAIL, and exactly how much of it is evidence.</b></para>
/// <list type="bullet">
/// <item>
/// <b>PROVEN — the altitude.</b> y = 1500, absolute, from the reference implementation's live capture: three remote
/// players sit at y = 1500.00 sharing one rotation (they are in the plane) and a parachute
/// (vehicleId 13, model 9374) appears at (3048.44, 1499.67, 1351.47) a fraction of a second later
/// (<c>out/wave20260820/entities_layouts.md</c> §1.2). <see cref="ZoneMatchFlow.RetailDropAltitude"/>
/// already ships it and this file does not touch it.
/// </item>
/// <item>
/// <b>PROVEN — the heading.</b> The one quaternion all three in-plane players share,
/// (0, -0.6442, 0, 0.7648), is <b>-1.39892 rad = -80.15 degrees</b> under this project's fitted yaw
/// convention (<c>heading = atan2(dx, dz)</c>, <see cref="ZoneSendSelf"/>): a forward vector of
/// (-0.9849, +0.1729), almost due -x with a slight +z drift. <b>That is the direction retail's
/// plane was flying while the capture was recorded</b> and it is the axis this file lays its rail
/// along.
/// </item>
/// <item>
/// <b>PROVEN — that retail rails aircraft as a normalised polyline at constant altitude.</b>
/// <c>cCommandPacketDeliveryDisplayInfo (0x09 0x0050)</c> in the capture carries 14 waypoints of
/// <c>{f32 t, f32 x, f32 y, f32 z, f32 w}</c> with <c>t</c> normalised 0..1 and y held CONSTANT at
/// 867.593 (entities_layouts.md §5.6). That is the supply-drop plane, not the player plane, but it
/// establishes the shape.
/// </item>
/// <item>
/// <b>NOT PROVEN — where the line sits, and everything about a flying plane ENTITY.</b> Zero bytes
/// of a player-drop rail exist in 99,904 captured datagrams; <c>0x89 VehicleBase</c> has zero
/// occurrences anywhere; the reference implementation's <c>planerail</c> / <c>kotkdrop</c> console commands never
/// fired during the capture. So <b>nothing here flies a plane</b> — there is no packet to send and
/// inventing one is the layout-invention law 1 forbids. What ships is the drop PLACEMENT: the
/// player appears at 1,500 m over a point on the rail and parachutes (or freefalls) down, which is
/// the one drop this project has watched this client accept.
/// </item>
/// </list>
///
/// <para><b>WHERE THE LINE IS PUT, and why that is a measurement rather than a taste.</b> The rail
/// runs along the captured heading through <see cref="Anchor"/>, and the anchor is the DENSEST
/// PLACE ON THE MAP — derived at boot from the world this server actually built (a 150-metre grid
/// over every ground item, busiest cells first, thinned so no two centres are within 300 m). It
/// moves with the data instead of being coordinates somebody typed. On the shipped Z2 build that
/// is 623 items within 150 m at about (-1463, -2571).</para>
///
/// <para><b>THE TRADE-OFF, stated.</b> Retail flies a plane the length of the map and lets 150
/// people choose when to jump; the spread is the player's decision and the plane is visible in the
/// sky. We have no bytes for either. So the roster is spread mechanically along the rail at a fixed
/// <see cref="RailSpacingMetres"/> interval, up to <see cref="RailSpanMetres"/> for a full 150:
/// everyone still gets their own landing spot, nobody lands on top of anybody, and the middle of
/// the line is the densest town on the map — but the player does not choose it and does not see the
/// plane. A SMALL roster stays tight around the anchor rather than being stretched across a
/// kilometre of forest, so a three-player test lands three people 16 m apart on 760 items; with one
/// client (every click-test this project has run) the spread is zero and the drop lands exactly on
/// the densest loot, which is the behaviour the round-22 brief asked for as the minimum.</para>
/// </summary>
internal static class ZoneDropPoint
{
    // =============================================================================================
    //  SWITCHES
    // =============================================================================================

    /// <summary>
    /// <b>MASTER OFF-SWITCH.</b> True (default): the match drop lands the roster on the rail over
    /// the map's loot. False: the exact round-21 behaviour — the drop lifts every player straight
    /// up from wherever they stand (the staging airfield) and puts them back down in it, with no
    /// loot inside a kilometre. Flip this first if the drop misbehaves; nothing else in the drop
    /// changed.
    /// </summary>
    internal static readonly bool DropOnLoot = true;

    /// <summary>
    /// True (default): spread the roster along <see cref="RailSpanMetres"/> of the rail, in roster
    /// order, so 150 players do not land in one heap. False: every player drops on
    /// <see cref="Anchor"/> itself. With a single player the two are identical.
    /// </summary>
    internal static readonly bool RailSpread = true;

    /// <summary>
    /// <b>Solo test spawn.</b> Off by default, because the staging airfield is retail-correct and
    /// the drop above is the proper way out of it. Set <c>H1Z1_SPAWN_AT_LOOT=1</c> and the world
    /// transfer puts you on the ground at the drop point instead of in the compound — one keypress
    /// from loot, for testing inventory/pickup/proximity without sitting through a lobby countdown.
    /// <b>It is not retail and the boot line says so.</b>
    /// </summary>
    internal static readonly bool SpawnAtDropPoint =
        (Environment.GetEnvironmentVariable("H1Z1_SPAWN_AT_LOOT") ?? "0") is "1" or "true" or "TRUE";

    /// <summary>
    /// Plane heading in radians — <b>capture-derived</b>, from the in-plane players' shared
    /// quaternion (0, -0.6442, 0, 0.7648). Forward is <c>(sin, cos)</c> of this under the project's
    /// fitted convention: (-0.9849, +0.1729).
    /// </summary>
    internal const float RailHeadingRadians = -1.39892f;

    /// <summary>
    /// How far apart the two ends of the roster land, in world units. <b>UNPROVEN — a choice.</b>
    /// 1,200 m keeps the whole roster inside about two minutes' walk of the densest cluster, which
    /// is what makes the first two minutes of a match a fight over loot rather than a hike. A real
    /// KOTK plane crosses the entire 8 km map; matching that would put the ends of the roster in
    /// empty forest, which is precisely the failure this file exists to remove. Override with
    /// <c>H1Z1_DROP_SPAN=&lt;metres&gt;</c>.
    /// </summary>
    internal static readonly float RailSpanMetres = ReadFloat("H1Z1_DROP_SPAN", 1_200f);

    /// <summary>Metres between one player's landing point and the next, along the rail. Derived,
    /// not typed: a full <see cref="ZoneMatchFlow.MaxPlayers"/> roster spans exactly
    /// <see cref="RailSpanMetres"/>, which puts it at 8 m — the separation
    /// <see cref="ZoneStagingCompound"/>'s 150 derived spawn points already hold.</summary>
    internal static readonly float RailSpacingMetres = RailSpanMetres / (ZoneMatchFlow.MaxPlayers - 1);

    // =============================================================================================
    //  ROUND 24 - A DIFFERENT RAIL EVERY MATCH.
    //
    //  The user, after the 18:19 session: "why am I only landing at Kurama Medical? I should be
    //  randomly spawned in a different location each time."  He is right, and the cause is this
    //  file as round 22 wrote it: Anchor is `Places[0]` - the single densest cell of a world built
    //  from a FIXED seed - and RailHeadingRadians is one capture-derived constant. Every match of
    //  every boot therefore drops on the same square metre on the same bearing.
    //
    //  What retail does is a plane whose line across the map is different every match. We cannot
    //  fly a plane (zero bytes of a drop rail exist in 99,904 captured datagrams), but the LINE is
    //  ours to choose, and choosing it once per match is strictly closer to retail than choosing
    //  it once per build.
    //
    //  The roll is SEEDED FROM THE MATCH NUMBER, so a session is reproducible: the [DROP] line
    //  prints the seed, and H1Z1_DROP_SEED replays it.
    // =============================================================================================

    /// <summary>
    /// True (default): the rail's town, heading and lateral offset are re-rolled at the start of
    /// every match. False: the round-22/23 behaviour - the densest cell and the captured heading,
    /// identical in every match of every boot, which is the "always Kurama Medical" complaint.
    /// <c>H1Z1_DROP_POINT</c> still overrides the centre either way.
    /// </summary>
    internal static readonly bool RandomRailPerMatch = true;

    /// <summary>
    /// How far the rail is allowed to miss the town it was drawn through, in world units. The
    /// offset is applied PERPENDICULAR to the heading, so it is exactly the rail's closest
    /// approach: with 300 the line is guaranteed to pass within 300 m of a dense place, which is
    /// inside a loot item's own 150 m render distance twice over and a few seconds' walk.
    /// </summary>
    internal const float RailTownMissMetres = 300f;

    /// <summary>Ground items that must lie within 150 m of the rail's CENTRE - which is where a
    /// solo tester lands - before a rolled offset is accepted. See the loot guard in
    /// <see cref="BeginMatch"/>.</summary>
    internal const int MinItemsUnderRailCentre = 20;

    /// <summary>
    /// Base seed for the per-match roll. <c>H1Z1_DROP_SEED=&lt;n&gt;</c> replays a session's rails
    /// exactly. A live boot draws fresh entropy, while dumps and self-tests retain the historical
    /// constant so their byte-frozen output remains reproducible.
    /// </summary>
    internal static readonly int RailSeedBase =
        ZoneRuntime.ReplayableSeed("H1Z1_DROP_SEED", 0x5A17);

    /// <summary>The rail this match is using: centre, heading, the place it was drawn through, and
    /// the seed that produced it. Null before the first <see cref="BeginMatch"/>.</summary>
    internal readonly record struct Rail(
        float X, float Z, float HeadingRadians, string Through, int Count, float Miss, int Seed);

    private static Rail? rail;

    /// <summary>The live rail, or the round-22 fixed one when the roll is off or has not run.
    /// </summary>
    internal static Rail CurrentRail => rail ?? FixedRail();

    private static Rail FixedRail()
    {
        IReadOnlyList<Place> found = Places;
        (float ax, float az) = Configured is { } pinned
            ? (pinned.X, pinned.Z)
            : found.Count > 0 ? (found[0].X, found[0].Z) : (ZoneMatch.StagingX, ZoneMatch.StagingZ);

        return new Rail(
            ax, az, RailHeadingRadians,
            Configured is not null ? "H1Z1_DROP_POINT" : found.Count > 0 ? found[0].Name : "staging",
            found.Count > 0 ? found[0].Count : 0,
            0f, 0);
    }

    /// <summary>
    /// <b>Rolls the rail for one match.</b> Called from <see cref="ZoneMatchFlow.StartLobby"/> so
    /// the lobby already knows where the plane will go, and again (idempotently) from
    /// <see cref="ZoneMatchFlow.BeginDrop"/>.
    ///
    /// <para>
    /// The construction, in order, and every step is data-driven rather than typed:
    /// </para>
    /// <list type="number">
    /// <item>pick one of the <see cref="Places"/> - the densest cells of the world THIS BOOT built
    /// - uniformly at random. Twelve candidates, so twelve different towns;</item>
    /// <item>pick a heading uniformly in [-pi, pi). Retail's plane crosses the map on a different
    /// bearing every match;</item>
    /// <item>offset the rail's centre PERPENDICULAR to that heading by up to
    /// <see cref="RailTownMissMetres"/>, so the line passes NEAR the town rather than always
    /// through its exact centroid - and, because the offset is perpendicular, that distance IS the
    /// rail's closest approach, which is what makes the "within 300 m of a town" guarantee
    /// arithmetic rather than a hope;</item>
    /// <item>slide the centre back along the heading if either end of a full-roster rail would
    /// leave the world's own playable extent (<see cref="PlayableBounds"/>, measured from the
    /// ground loot rather than assumed).</item>
    /// </list>
    /// <para>
    /// <c>H1Z1_DROP_POINT</c> pins the centre and is honoured here too: with it set, only the
    /// heading is rolled, so a fixed test location still gets a varying approach.
    /// </para>
    /// </summary>
    internal static Rail BeginMatch(int matchNumber)
    {
        if (rail is { Seed: var seen } && seen == RailSeedBase + matchNumber)
        {
            return rail.Value;
        }

        if (!RandomRailPerMatch || !Available)
        {
            rail = FixedRail();
            return rail.Value;
        }

        int seed = RailSeedBase + matchNumber;
        var rng = new Random(seed);

        IReadOnlyList<Place> found = Places;
        Place town = found[rng.Next(found.Count)];

        // 1. heading, anywhere on the compass.
        float heading = (float)((rng.NextDouble() * 2.0 * Math.PI) - Math.PI);

        // 2. the perpendicular miss. Signed, so the rail passes either side of the town.
        float miss = (float)((rng.NextDouble() * 2.0) - 1.0) * RailTownMissMetres;

        float fx = MathF.Sin(heading);
        float fz = MathF.Cos(heading);

        // Perpendicular to (fx, fz) in the X/Z plane.
        float px = fz;
        float pz = -fx;

        float cx = Configured?.X ?? (town.X + (px * miss));
        float cz = Configured?.Z ?? (town.Z + (pz * miss));

        // THE LOOT GUARD. A random offset up to RailTownMissMetres can put the middle of the rail
        // in the field NEXT to a small town, and the middle of the rail is exactly where a solo
        // tester lands. That would reintroduce the empty-world complaint this whole file exists to
        // remove, so the miss is halved until the centre has loot under it. Four scans of the loot
        // snapshot, once per match; Within is a full scan for the reason its own remarks give.
        string missNote = string.Empty;

        if (Configured is null)
        {
            for (int attempt = 0; attempt < 3 && Within(cx, cz, 150f) < MinItemsUnderRailCentre;
                attempt++)
            {
                miss /= 2f;
                cx = town.X + (px * miss);
                cz = town.Z + (pz * miss);
                missNote = $" (miss halved {attempt + 1}x - the first offset had "
                    + $"<{MinItemsUnderRailCentre} item(s) under the rail's centre)";
            }
        }

        // 3. keep both ends of a full roster inside the world. The rail is a line through (cx, cz)
        //    of length RailSpanMetres; sliding the CENTRE along the heading moves both ends
        //    together and cannot change the closest approach to the town, which is perpendicular.
        (float minX, float minZ, float maxX, float maxZ) = PlayableBounds;
        float half = RailSpanMetres / 2f;

        cx = Math.Clamp(cx, minX + (MathF.Abs(fx) * half), maxX - (MathF.Abs(fx) * half));
        cz = Math.Clamp(cz, minZ + (MathF.Abs(fz) * half), maxZ - (MathF.Abs(fz) * half));

        rail = new Rail(cx, cz, heading, town.Name, town.Count, MathF.Abs(miss), seed);

        Console.WriteLine(
            $"[DROP] match #{matchNumber} rail (seed {seed}): through {town.Name} "
                + $"({town.Count:N0} item(s) at {town.X:0}, {town.Z:0}), closest approach "
                + $"{MathF.Abs(miss):0} m, centre ({cx:0.#}, {cz:0.#}), heading "
                + $"{heading:0.0000} rad = {heading * 180f / MathF.PI:0.0} deg, span "
                + $"{RailSpanMetres:0} m{missNote}. H1Z1_DROP_SEED={RailSeedBase} replays this "
                + "sequence; "
                + "H1Z1_DROP_POINT pins the centre.");

        return rail.Value;
    }

    /// <summary>Clears the rolled rail, so the next <see cref="BeginMatch"/> re-rolls. For the
    /// self-tests, which run several matches in one process.</summary>
    internal static void ForgetRail()
    {
        rail = null;

        // ROUND 28 — the retail random air spawn caches its own per-match roll, and the self-tests
        // that step several matches through one process must not see the previous match's points.
        ZoneRetailSpawn.Forget();
    }

    private static (float MinX, float MinZ, float MaxX, float MaxZ)? bounds;

    /// <summary>
    /// The world's playable extent, MEASURED from the ground loot this boot placed rather than
    /// assumed from a map size nobody in this project has verified. Z2's staging airfield sits at
    /// z = -4,880, which is already outside the 4,096 half-extent a "8x8 km" reading would give,
    /// so a typed constant here would be wrong in the one direction that matters.
    /// </summary>
    internal static (float MinX, float MinZ, float MaxX, float MaxZ) PlayableBounds
    {
        get
        {
            if (bounds is { } cached)
            {
                return cached;
            }

            if (!ZoneWorldObjects.Populated)
            {
                return (-4_096f, -4_096f, 4_096f, 4_096f);
            }

            float minX = float.MaxValue, minZ = float.MaxValue;
            float maxX = float.MinValue, maxZ = float.MinValue;

            foreach (WorldEntity entity in ZoneWorldObjects.LootSnapshot())
            {
                minX = MathF.Min(minX, entity.X);
                maxX = MathF.Max(maxX, entity.X);
                minZ = MathF.Min(minZ, entity.Z);
                maxZ = MathF.Max(maxZ, entity.Z);
            }

            if (minX > maxX || minZ > maxZ)
            {
                return (-4_096f, -4_096f, 4_096f, 4_096f);
            }

            bounds = (minX, minZ, maxX, maxZ);
            return bounds.Value;
        }
    }

    /// <summary>True when <paramref name="x"/>/<paramref name="z"/> is inside
    /// <see cref="PlayableBounds"/>. The self-test's "every roster position lands on the map"
    /// assertion.</summary>
    internal static bool InPlayableBounds(float x, float z)
    {
        (float minX, float minZ, float maxX, float maxZ) = PlayableBounds;
        return x >= minX && x <= maxX && z >= minZ && z <= maxZ;
    }

    /// <summary>
    /// <c>H1Z1_DROP_POINT=x,y,z</c> — pin the rail's centre. <c>y</c> is accepted and ignored for
    /// the DROP (the drop altitude is the capture's 1500, <see cref="ZoneMatchFlow"/>), but it is
    /// used as the ground height by <see cref="SpawnAtDropPoint"/> and <c>/tp drop</c> when it is
    /// non-zero. Unset (default): <see cref="Anchor"/> is the densest place in the built world.
    /// </summary>
    private static readonly (float X, float Y, float Z)? Configured = ReadDropPoint();

    /// <summary>The <c>H1Z1_DROP_POINT</c> pin, or null. Exposed for
    /// <see cref="ZoneRetailSpawn"/>, whose random spawn honours the same pin.</summary>
    internal static (float X, float Y, float Z)? ConfiguredPoint => Configured;

    // =============================================================================================
    //  THE PLACES
    // =============================================================================================

    /// <summary>One dense place: a name a human can type, an item count, and a centre.</summary>
    internal readonly record struct Place(string Name, int Count, float X, float Y, float Z);

    /// <summary>Grid used to find dense places, world units. 150 is a loot item's own render
    /// distance, so one cell is "what you can see loot in from the middle of it".</summary>
    private const float Cell = 150f;

    /// <summary>How many dense places are kept and made typeable. Six are printed at boot (that is
    /// what the loot census already reported); twelve are kept so <c>/loot</c> has somewhere to go
    /// after the obvious ones.</summary>
    private const int Keep = 12;

    private static IReadOnlyList<Place>? places;

    /// <summary>
    /// The densest places on Z2, derived from the world THIS BOOT built. Cached after the first
    /// call. Empty until <see cref="ZoneWorldObjects"/> has been built.
    ///
    /// <para>
    /// Mechanical, so it moves with the data: bucket every ground item into a 150 m grid, order
    /// cells by count, take each cell's centroid, and skip a cell whose centroid is within 300 m of
    /// one already taken (two adjacent busy cells are one town). This is the same derivation
    /// r22-loot-system printed at boot; that code now calls THIS one, so there is a single copy.
    /// </para>
    /// </summary>
    internal static IReadOnlyList<Place> Places
    {
        get
        {
            if (places is not null)
            {
                return places;
            }

            if (!ZoneWorldObjects.Populated)
            {
                return [];
            }

            return places = Derive(ZoneWorldObjects.LootSnapshot());
        }
    }

    /// <summary>
    /// ROUND-24 HOOK (vehicles-placement), one method. Fills the cache from a loot list the caller
    /// already holds.
    ///
    /// <para>
    /// <see cref="Places"/> is read lazily off <see cref="ZoneWorldObjects.Populated"/>, which is
    /// not set until <c>Build()</c> returns — and the vehicle placer runs INSIDE that build and has
    /// to know where the towns are before it can put cars in them. Same list, same
    /// <see cref="Derive"/>, so the vehicle placer and the drop cannot disagree; and because it
    /// only ever fills an empty cache, calling it changes nothing for anyone who reads
    /// <see cref="Places"/> afterwards.
    /// </para>
    /// </summary>
    internal static void SeedPlaces(List<WorldEntity> loot) => places ??= Derive(loot);

    /// <summary>The derivation, exposed for <see cref="ZoneLootSpawner"/>'s boot census so the two
    /// cannot disagree about where the loot is.</summary>
    internal static IReadOnlyList<Place> Derive(List<WorldEntity> loot)
    {
        var buckets = new Dictionary<(int, int), (int Count, float SumX, float SumY, float SumZ)>();

        foreach (WorldEntity entity in loot)
        {
            var key = ((int)MathF.Floor(entity.X / Cell), (int)MathF.Floor(entity.Z / Cell));
            buckets.TryGetValue(key, out (int Count, float SumX, float SumY, float SumZ) row);
            buckets[key] =
                (row.Count + 1, row.SumX + entity.X, row.SumY + entity.Y, row.SumZ + entity.Z);
        }

        var picked = new List<Place>();

        foreach ((int Count, float SumX, float SumY, float SumZ) row in
            buckets.Values.OrderByDescending(static row => row.Count))
        {
            float cx = row.SumX / row.Count;
            float cz = row.SumZ / row.Count;

            if (picked.Any(p => ((p.X - cx) * (p.X - cx)) + ((p.Z - cz) * (p.Z - cz))
                < Cell * 2f * (Cell * 2f)))
            {
                continue;
            }

            // The centroid's Y is the mean height of the items in the cell — a town on a hillside
            // would skew it, so /tp re-measures locally with GroundNear. Kept here so a Place is
            // self-contained and printable.
            picked.Add(new Place(
                $"loot{picked.Count + 1}", row.Count, cx, row.SumY / row.Count, cz));

            if (picked.Count == Keep)
            {
                break;
            }
        }

        return picked;
    }

    /// <summary>
    /// The centre of the rail: the configured <c>H1Z1_DROP_POINT</c>, or the densest place in the
    /// built world, or — with no world at all — the staging compound, which is the round-21
    /// behaviour and is what the offline dumps get.
    /// </summary>
    internal static (float X, float Z) Anchor
    {
        get
        {
            // ROUND 24: once a match has rolled its rail, THAT is the anchor - including the
            // perpendicular offset that makes the plane pass beside a town instead of over its
            // exact centroid. Before the first roll (boot self-check, offline dumps) this is the
            // round-22 answer, unchanged, so every existing boot line still reads the same.
            if (rail is { } rolled)
            {
                return (rolled.X, rolled.Z);
            }

            if (Configured is { } fixedPoint)
            {
                return (fixedPoint.X, fixedPoint.Z);
            }

            IReadOnlyList<Place> found = Places;
            return found.Count > 0
                ? (found[0].X, found[0].Z)
                : (ZoneMatch.StagingX, ZoneMatch.StagingZ);
        }
    }

    /// <summary>Whether a real loot-bearing anchor was found. False means the world was not built
    /// (offline dumps, <c>--selftest-*</c> before <c>Build</c>) and the drop degrades to round 21.
    /// </summary>
    internal static bool Available => DropOnLoot && (Configured is not null || Places.Count > 0);

    // =============================================================================================
    //  THE RAIL
    // =============================================================================================

    /// <summary>Forward unit vector of the rail — <c>(sin, cos)</c> of the captured heading.
    /// </summary>
    internal static (float X, float Z) RailForward
    {
        get
        {
            float heading = rail?.HeadingRadians ?? RailHeadingRadians;
            return (MathF.Sin(heading), MathF.Cos(heading));
        }
    }

    /// <summary>
    /// Where player <paramref name="index"/> of <paramref name="total"/> comes down. The roster is
    /// laid out along the rail, centred on <see cref="Anchor"/>: one player lands ON the anchor,
    /// two land at the ends, 150 land 8 m apart over <see cref="RailSpanMetres"/>.
    /// </summary>
    internal static (float X, float Z) RailPoint(int index, int total)
    {
        (float ax, float az) = Anchor;

        if (!RailSpread || total <= 1)
        {
            return (ax, az);
        }

        // The roster is spaced at a FIXED interval, not stretched to fill the whole span. A
        // 150-player match uses all of RailSpanMetres; a three-player test lands three people
        // sixteen metres apart on the densest town instead of scattering them a kilometre into
        // empty forest, which would be this file's own failure mode. The interval is the span
        // divided by a full roster, which is 8 m — the same separation ZoneStagingCompound's 150
        // derived spawn points hold.
        float span = MathF.Min(RailSpanMetres, (total - 1) * RailSpacingMetres);

        // t in [-0.5, +0.5] across the roster, so the middle of the plane is over the densest loot.
        float t = ((float)index / (total - 1)) - 0.5f;
        (float fx, float fz) = RailForward;
        float along = t * span;

        return (ax + (fx * along), az + (fz * along));
    }

    /// <summary>
    /// The drop X/Z for one player, or <c>null</c> when this file is off or has no anchor — in
    /// which case <see cref="ZoneMatchFlow"/> keeps its round-21 behaviour untouched.
    /// </summary>
    internal static (float X, float Z)? DropXZ(int index, int total)
    {
        // =========================================================================================
        //  ROUND 28 (r28-retail-spawn) — THE RETAIL SPAWN COMES FIRST.
        //
        //  Retail Pre-Season 3 did not fly a line: "Players begin matches by parachuting in from a
        //  random location above the map" (S45), inside a bounded area that Daybreak later
        //  enlarged by 25 % (S19 — you cannot enlarge an area that never existed), with no plane
        //  and no free-fall. So when ZoneRetailSpawn.RetailRandomAirSpawn is ON this file's rail
        //  is not consulted at all; the rail stays rolled and printed because /matchstatus and the
        //  boot line read it, and because flipping H1Z1_RETAIL_AIR_SPAWN=0 must restore round 24
        //  exactly.
        //
        //  The rail is NOT deleted for a second reason: it is the only spawn this project has ever
        //  click-proven, and it carries the round-22 lesson (ZERO loot spawners within 1,114 m of
        //  the staging compound) as a guarantee rather than as a probability. ZoneRetailSpawn
        //  keeps that lesson as its loot-proximity guard.
        // =========================================================================================
        if (ZoneRetailSpawn.PointFor(index, total) is { } retail)
        {
            return retail;
        }

        return Available ? RailPoint(index, total) : null;
    }

    // =============================================================================================
    //  GROUND HEIGHT — for /tp and the solo spawn, where a wrong Y means falling through the map
    // =============================================================================================

    /// <summary>
    /// A usable standing height at <paramref name="x"/>/<paramref name="z"/>. Z2's terrain
    /// heightmap is not parsed anywhere in this project, so height comes from the things standing
    /// ON the terrain: the median Y of the ground items nearest the point, plus half a metre.
    /// Ground loot lies on floors, so the median is the floor. This is the same technique — and
    /// the same caveat — as <see cref="ZoneStagingCompound"/>'s spawn heights.
    ///
    /// <para>
    /// Returns <paramref name="fallback"/> when the world holds nothing near the point.
    /// </para>
    /// </summary>
    internal static float GroundNear(float x, float z, float fallback = 0f)
    {
        if (!ZoneWorldObjects.Populated)
        {
            return fallback;
        }

        var ys = new List<float>();

        foreach (WorldEntity entity in ZoneWorldObjects.Near(x, z, 40f))
        {
            if (entity.Kind != WorldEntityKind.Loot)
            {
                continue;
            }

            float dx = entity.X - x;
            float dz = entity.Z - z;

            if ((dx * dx) + (dz * dz) <= 40f * 40f)
            {
                ys.Add(entity.Y);
            }
        }

        if (ys.Count == 0)
        {
            return fallback;
        }

        ys.Sort();
        return ys[ys.Count / 2] + 0.5f;
    }

    /// <summary>The full drop point as a place to STAND — used by <see cref="SpawnAtDropPoint"/>
    /// and <c>/tp drop</c>.</summary>
    internal static (float X, float Y, float Z) StandAtDropPoint()
    {
        (float x, float z) = Anchor;

        float y = Configured is { Y: var configuredY } && configuredY != 0f
            ? configuredY
            : GroundNear(x, z, ZoneMatch.StagingY);

        return (x, y, z);
    }

    // =============================================================================================
    //  CONSOLE — /loot and /tp <name>
    // =============================================================================================

    /// <summary>
    /// <c>/loot</c> (MODERATOR) — list the densest places, or teleport to one.
    /// <c>/loot</c> lists; <c>/loot 3</c> or <c>/loot loot3</c> goes there.
    /// </summary>
    internal static List<byte[]> LootCommand(ZoneSession session, string[] args)
    {
        IReadOnlyList<Place> found = Places;

        if (found.Count == 0)
        {
            return ZoneAdmin.Say("no world data is loaded, so there is nowhere to send you");
        }

        if (args.Length == 0)
        {
            return ZoneAdmin.Say(
                $"the {found.Count} densest places on Z2 — /loot <n> or /tp <name>",
                found.Select(p =>
                    $"{p.Name,-7} {p.Count,4} items @ ({p.X:0}, {p.Z:0})"
                        + $"  {Distance(session, p):N0} m away"));
        }

        return Go(session, args[0]);
    }

    /// <summary>
    /// <c>/tp &lt;name&gt;</c> — the named-destination form of the existing three-number
    /// <c>/tp x y z</c>. Names are <c>drop</c> (the rail's centre), <c>spawn</c> (the staging
    /// airfield), and <c>loot1</c>..<c>loot12</c>.
    /// </summary>
    internal static List<byte[]> TeleportCommand(ZoneSession session, string[] args) =>
        Go(session, args.Length > 0 ? args[0] : "drop");

    private static List<byte[]> Go(ZoneSession session, string token)
    {
        (float X, float Y, float Z)? target = Resolve(token, out string label);

        if (target is not { } destination)
        {
            IReadOnlyList<Place> found = Places;
            return ZoneAdmin.Say(
                $"no place called \"{token}\" — try: drop, spawn, "
                    + string.Join(", ", found.Select(static p => p.Name)));
        }

        session.PlayerX = destination.X;
        session.PlayerY = destination.Y;
        session.PlayerZ = destination.Z;
        session.HasPlayerPosition = true;

        Console.WriteLine(
            $"[ADMIN] {session.Remote} /tp {token} -> {label} "
                + $"({destination.X:0.##}, {destination.Y:0.##}, {destination.Z:0.##})");

        // triggerLoadingScreen: true, because every one of these is a map-crossing jump and the
        // reference raises it past 250 units (commands.ts:1355).
        List<byte[]> packets =
            [ZoneCommands.UpdateLocation(destination.X, destination.Y, destination.Z, true)];

        packets.AddRange(ZoneAdmin.Say(
            $"teleported to {label} ({destination.X:0}, {destination.Y:0}, {destination.Z:0})"));

        return packets;
    }

    /// <summary>Name (or 1-based index) to a place to stand. Null when the name is unknown.
    /// </summary>
    internal static (float X, float Y, float Z)? Resolve(string token, out string label)
    {
        string name = token.Trim().ToLowerInvariant();

        if (name is "drop" or "rail" or "densest")
        {
            (float dx, float dy, float dz) = StandAtDropPoint();
            label = "the drop point";
            return (dx, dy, dz);
        }

        if (name is "spawn" or "lobby" or "staging" or "airfield")
        {
            (float sx, float sy, float sz) = ZoneStagingCompound.Centre;
            label = "the staging airfield";
            return (sx, sy, sz);
        }

        IReadOnlyList<Place> found = Places;

        if (int.TryParse(name, out int index) && index >= 1 && index <= found.Count)
        {
            Place numbered = found[index - 1];
            label = $"{numbered.Name} ({numbered.Count} items)";
            return (numbered.X, GroundNear(numbered.X, numbered.Z, numbered.Y), numbered.Z);
        }

        foreach (Place place in found)
        {
            if (place.Name == name)
            {
                label = $"{place.Name} ({place.Count} items)";
                return (place.X, GroundNear(place.X, place.Z, place.Y), place.Z);
            }
        }

        label = string.Empty;
        return null;
    }

    private static float Distance(ZoneSession session, Place place)
    {
        if (!session.HasPlayerPosition)
        {
            return 0f;
        }

        float dx = place.X - session.PlayerX;
        float dz = place.Z - session.PlayerZ;
        return MathF.Sqrt((dx * dx) + (dz * dz));
    }

    // =============================================================================================
    //  BOOT
    // =============================================================================================

    /// <summary>Boot line. Called after the world is built, so <see cref="Places"/> is real.
    /// </summary>
    public static void SelfCheck()
    {
        // Live-only: archived dumps/self-tests keep their frozen transcripts, while an operator
        // gets the two exact replay knobs needed to reproduce this boot's placement.
        if (!ZoneRuntime.DeterministicOffline)
        {
            string dropSource = string.IsNullOrWhiteSpace(
                Environment.GetEnvironmentVariable("H1Z1_DROP_SEED"))
                    ? "fresh live entropy"
                    : "H1Z1_DROP_SEED override";
            string gasSource = string.IsNullOrWhiteSpace(
                Environment.GetEnvironmentVariable("H1Z1_GAS_SEED"))
                    ? "fresh live entropy"
                    : "H1Z1_GAS_SEED override";

            Console.WriteLine(
                $"[MATCH-RNG] drop base {RailSeedBase} ({dropSource}); gas base "
                    + $"{ZoneMatch.GasSeed} ({gasSource}). H1Z1_DROP_SEED={RailSeedBase} and "
                    + $"H1Z1_GAS_SEED={ZoneMatch.GasSeed} replay this boot exactly.");
        }

        if (!DropOnLoot)
        {
            Console.WriteLine(
                "[DROP] OFF (ZoneDropPoint.DropOnLoot=false) — the match drop lifts every player "
                    + "straight up from the staging airfield and puts them back down in it. There "
                    + "is no loot within 1,114 m of that compound; the walk is the game.");
            return;
        }

        if (!Available)
        {
            Console.WriteLine(
                "[DROP] ⚠ no world data — the drop falls back to round 21 (straight up from where "
                    + "the player stands). Expected offline (--dump-*); a fault at boot.");
            return;
        }

        (float ax, float az) = Anchor;
        (float fx, float fz) = RailForward;
        (float ex1, float ez1) = RailPoint(0, 2);
        (float ex2, float ez2) = RailPoint(1, 2);

        int within150 = Within(ax, az, 150f);
        int within300 = Within(ax, az, 300f);

        Console.WriteLine(
            $"[DROP] ON — landing at ({ax:0.#}, {az:0.#}) from y={ZoneMatchFlow.RetailDropAltitude:0}"
                + $": {within150:N0} ground item(s) within 150 m, {within300:N0} within 300 m"
                + (Configured is null
                    ? " (the densest place in the world this boot built)"
                    : " (H1Z1_DROP_POINT)"));

        Console.WriteLine(
            $"[DROP] rail: heading {RailHeadingRadians:0.0000} rad = {RailHeadingRadians * 180f / MathF.PI:0.0}° "
                + $"(CAPTURE-DERIVED, the in-plane players' quaternion), forward ({fx:0.000}, {fz:0.000}), "
                + $"roster spread {(RailSpread ? $"{RailSpacingMetres:0.0} m per player, up to "
                    + $"{RailSpanMetres:0} m for a full {ZoneMatchFlow.MaxPlayers}" : "OFF — everybody on the anchor")} "
                + $"(two players land at ({ex1:0}, {ez1:0}) and ({ex2:0}, {ez2:0}))");

        Console.WriteLine(
            "[DROP] ⚠ UNPROVEN: the rail's POSITION and SPAN are ours, not retail's — zero bytes of "
                + "a player-drop rail exist in 99,904 captured datagrams and 0x89 VehicleBase has "
                + "zero occurrences, so NO PLANE ENTITY FLIES: the player appears at 1,500 m over "
                + "the rail and parachutes down. The altitude (1500) and the heading are capture-"
                + "proven. H1Z1_DROP_POINT=x,y,z pins the centre; H1Z1_DROP_SPAN sets the spread.");

        IReadOnlyList<Place> found = Places;

        Console.WriteLine(
            $"[DROP] typeable places ({found.Count}): drop, spawn, "
                + string.Join(", ", found.Take(6).Select(p => $"{p.Name}={p.Count}@({p.X:0},{p.Z:0})"))
                + (found.Count > 6 ? ", ..." : string.Empty)
                + " — /loot lists them, /tp <name> goes there");

        if (SpawnAtDropPoint)
        {
            (float sx, float sy, float sz) = StandAtDropPoint();
            Console.WriteLine(
                $"[DROP] ⚠ H1Z1_SPAWN_AT_LOOT=1 — the world transfer spawns you ON THE GROUND at "
                    + $"({sx:0.#}, {sy:0.#}, {sz:0.#}) instead of in the retail staging airfield. "
                    + "This is a TEST setting, not retail: it skips the lobby and the drop.");
        }
    }

    /// <summary>
    /// Ground items within <paramref name="radius"/> of a point.
    ///
    /// <para>
    /// <b>Deliberately a full scan of <see cref="ZoneWorldObjects.LootSnapshot"/> rather than a
    /// grid query.</b> <see cref="ZoneWorldObjects.Near"/> cannot answer this question past 150
    /// units: it uses the radius it is handed only to choose grid cells and then tests against the
    /// ENTITY's own <c>RenderDistance</c>, so <c>Near(x, z, 300)</c> silently returns the same set
    /// as <c>Near(x, z, 150)</c> — the other half of the defect
    /// <see cref="ZoneProximity.ProximityWithY"/> documents. A census that ran through it would
    /// print "762 within 150 m, 762 within 300 m" and be wrong twice. This runs at boot and in
    /// <c>--selftest-reach</c> only, over 19,758 items.
    /// </para>
    /// </summary>
    internal static int Within(float x, float z, float radius)
    {
        if (!ZoneWorldObjects.Populated)
        {
            return 0;
        }

        int count = 0;
        float radiusSquared = radius * radius;

        foreach (WorldEntity entity in ZoneWorldObjects.LootSnapshot())
        {
            float dx = entity.X - x;
            float dz = entity.Z - z;

            if ((dx * dx) + (dz * dz) <= radiusSquared)
            {
                count++;
            }
        }

        return count;
    }

    // =============================================================================================
    //  HELPERS
    // =============================================================================================

    private static float ReadFloat(string name, float fallback) =>
        float.TryParse(
            Environment.GetEnvironmentVariable(name),
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out float parsed)
            ? parsed
            : fallback;

    private static (float X, float Y, float Z)? ReadDropPoint()
    {
        string? raw = Environment.GetEnvironmentVariable("H1Z1_DROP_POINT");

        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string[] parts = raw.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length < 3
            || !float.TryParse(parts[0], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float x)
            || !float.TryParse(parts[1], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float y)
            || !float.TryParse(parts[2], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float z))
        {
            Console.WriteLine(
                $"[DROP] ⚠ H1Z1_DROP_POINT=\"{raw}\" is not \"x,y,z\" — ignored, falling back to "
                    + "the densest place in the built world");
            return null;
        }

        return (x, y, z);
    }
}
