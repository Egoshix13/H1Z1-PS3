using LoginServer.Data;

namespace LoginServer.Zone;

/// <summary>
/// <c>--selftest-reach</c> — the round-22 loot-reachability agent's offline proof.
///
/// <para>
/// Three questions, all answered against the REAL world this server builds (seeded, so every run
/// places the same 19,758 items in the same places — <c>ZoneWorldObjects.WorldSeed</c>), with no
/// socket, no client and no bot:
/// </para>
/// <list type="number">
/// <item><b>Does the proximity panel list what is at your feet?</b> Replayed at the exact
/// coordinates the 2026-08-20 19:35 click test logged, where the panel showed 22-32 rows.</item>
/// <item><b>Does the drop land you where the loot is?</b> Counted at the drop point and at both
/// ends of the rail, against the staging airfield it replaces.</item>
/// <item><b>Do the named places resolve?</b> <c>/loot</c> and <c>/tp &lt;name&gt;</c>.</item>
/// </list>
/// </summary>
internal static class ZoneReachSelfTest
{
    /// <summary>
    /// <b>The 2026-08-20 19:35 click test's own coordinates.</b> Every one of these is a
    /// <c>[WORLD] ... stream pos=(x, z)</c> line from <c>a retained server log</c> (PRESERVED, UTF-16LE)
    /// — the positions the server itself recorded the player standing at while the proximity panel
    /// was reporting 23, 22, 32, 25, 3, 4, 1, 0 and 2 items "within 2m".
    ///
    /// <para>
    /// The log records X and Z only, so the player's Y is re-measured here the same way
    /// <see cref="ZoneDropPoint.GroundNear"/> does everywhere else: the median height of the ground
    /// items around the point, which is the floor they were standing on. That is an inference and
    /// it is the only one in this test.
    /// </para>
    /// </summary>
    private static readonly (float X, float Z)[] ClickWalk =
    [
        (-465.7f, -3927.7f), (-470.3f, -3911.2f), (-474.0f, -3899.0f), (-476.9f, -3888.9f),
        (-480.3f, -3875.7f), (-482.6f, -3861.7f), (-482.6f, -3847.4f), (-485.5f, -3807.0f),
        (-581.4f, -3361.2f), (-583.8f, -3348.3f), (-666.5f, -3144.1f), (-765.0f, -2963.9f),
        (-773.1f, -2954.7f),
    ];

    private static int failures;

    public static void Run()
    {
        failures = 0;

        Console.WriteLine();
        Console.WriteLine("=== --selftest-reach : can the player REACH the loot, and does the "
            + "panel list only what is at their feet? ===");
        Console.WriteLine();

        if (!ZoneWorldObjects.Populated)
        {
            Console.WriteLine("[REACH] ⚠ no world data — nothing to test. This is a FAILURE at "
                + "boot and expected only on a tree with no reference data.");
            Console.WriteLine("=== --selftest-reach : SKIPPED (no world) ===");
            return;
        }

        Proximity();
        Drop();
        Places();
        Vehicles();

        Console.WriteLine();
        Console.WriteLine(failures == 0
            ? "=== --selftest-reach : ALL CHECKS PASSED ==="
            : $"=== --selftest-reach : {failures} CHECK(S) FAILED ===");
    }

    // =============================================================================================
    //  1. THE PANEL
    // =============================================================================================

    private static void Proximity()
    {
        Console.WriteLine("--- 1. ProximateItems.List at the 19:35 click test's own coordinates ---");
        Console.WriteLine();
        Console.WriteLine("     the walked position         round 21     really inside    inside 2 m");
        Console.WriteLine("     (server.log stream pos)     Near(2m)     2 m of XZ        AND 1 m of Y");
        Console.WriteLine("     ------------------------    ---------    -------------    ------------");

        int worstOld = 0;
        int worstRadius = 0;
        int worstNew = 0;

        foreach ((float x, float z) in ClickWalk)
        {
            float y = ZoneDropPoint.GroundNear(x, z, 0f);

            int old = CountLoot(ZoneWorldObjects.Near(x, z, 2f), x, z, radius: -1f);
            int radiusOnly = CountLoot(ZoneWorldObjects.Near(x, z, 2f), x, z, radius: 2f);
            int fixedCount =
                CountLoot(ZoneWorldObjects.NearWithY(x, y, z, 2f, 1f), x, z, radius: 2f);

            worstOld = Math.Max(worstOld, old);
            worstRadius = Math.Max(worstRadius, radiusOnly);
            worstNew = Math.Max(worstNew, fixedCount);

            Console.WriteLine(
                $"     ({x,8:0.0}, {z,9:0.0})      {old,4} rows    {radiusOnly,6} rows    "
                    + $"{fixedCount,6} rows"
                    + (old >= 20 ? "   <- a 2 m panel listing a 150 m stream" : string.Empty));
        }

        Console.WriteLine();
        Console.WriteLine(
            $"     worst case over the walk: {worstOld} rows before, {worstNew} rows after "
                + $"({(worstOld * 74) + 6:N0} B -> {(worstNew * 74) + 6:N0} B on the wire, per "
                + "client, continuously). The middle column is what the radius half of the fix "
                + $"removes on its own: {worstRadius} row(s) of those {worstOld} were ACTUALLY "
                + "within two metres. The round-21 panel was listing a 150 m stream.");
        Console.WriteLine();

        // The click test logged 22, 23, 25 and a 32 that is ZoneProximity's own MaximumEntries cap
        // — i.e. the real number was 32 or more. Any faithful replay has to reproduce that band.
        //
        // ROUND 23 (r23-kotk-loot) LOWERED THIS NUMBER ON PURPOSE, and the threshold moved with
        // it: 20 -> 15. The round-21 query returns everything the 150 m stream holds around the
        // walked position, so it is a direct read of how dense the WORLD is there — and round 23's
        // per-room density gate thinned exactly that. The worst walked position fell from 22-32 to
        // 19 (`--selftest-world`'s own census: mean 1.42 items in the 2 m panel ball, max 3, where
        // round 22's world reached 15 within 4 m). The assertion's POINT is unchanged and still
        // enormous: the round-21 query returns 19 rows where a two-metre panel must return 0-4,
        // and the second Expect below is the one that states the requirement. If this ever drops
        // below 15, check whether the density gate has been tightened again before assuming the
        // reachability fix regressed.
        Expect(worstOld >= 15,
            $"the round-21 query still returns a whole 150 m stream (worst {worstOld} rows; the "
                + "19:35 click test logged 22-32 on round 21's denser world, and round 23's "
                + "per-room density gate is why it is lower now)");

        Expect(worstNew <= 4,
            $"the round-22 query returns 1-4 rows, as a two-metre panel must (worst {worstNew})");

        Skippable(ZoneProximity.ProximityWithY,
            "ZoneProximity.ProximityWithY is ON, so the shipped panel is the right-hand column");

        // THE MECHANISM, asserted separately from the symptom. Near() ignores the radius it is
        // handed and keeps everything inside the ENTITY's own RenderDistance, so asking for 2 m
        // returns what a 150 m stream returns — whenever the caller's grid cell holds anything at
        // all. (-485.5, -3807.0) is the walked position the click test logged 23 rows at.
        (float px, float pz) = ClickWalk[7];
        int atTwo = ZoneWorldObjects.Near(px, pz, 2f).Count;
        int atOneFifty = ZoneWorldObjects.Near(px, pz, 150f).Count;
        int reallyInsideTwo = CountLoot(ZoneWorldObjects.Near(px, pz, 2f), px, pz, radius: 2f);

        Expect(atTwo > 1 && reallyInsideTwo < atTwo,
            $"the mechanism: Near(2 m) returned {atTwo} entities of which {reallyInsideTwo} are "
                + $"actually within 2 m; Near(150 m) returns {atOneFifty}. The radius argument only "
                + "picks grid cells — the distance test is against entity.RenderDistance");

        // THE Y HALF, independently of the radius half: stand ON a real ground item in the drop
        // town, then six metres above the same spot.
        (float ax, float az) = ZoneDropPoint.Anchor;
        WorldEntity? pile = ZoneWorldObjects.Near(ax, az, 150f)
            .FirstOrDefault(static e => e.Kind == WorldEntityKind.Loot);

        if (pile is not null)
        {
            int sameFloor = CountLoot(
                ZoneWorldObjects.NearWithY(pile.X, pile.Y, pile.Z, 2f, 1f),
                pile.X, pile.Z, radius: 2f);
            int storeyAbove = CountLoot(
                ZoneWorldObjects.NearWithY(pile.X, pile.Y + 6f, pile.Z, 2f, 1f),
                pile.X, pile.Z, radius: 2f);

            Console.WriteLine(
                $"     standing ON a ground item at ({pile.X:0.0}, {pile.Y:0.0}, {pile.Z:0.0}) in "
                    + $"the drop town: {sameFloor} row(s) in the panel; from six metres above the "
                    + $"same spot: {storeyAbove}.");
            Console.WriteLine();

            Expect(sameFloor is >= 1 and <= 8,
                $"standing on a pile fills the panel with what is at your feet ({sameFloor} rows, "
                    + $"{(sameFloor * 74) + 6} B) — not with the building");

            // ROUND 26 (r26-reference-loot-parity), one assertion rewritten — DECLARED in
            // out\wave20260821-r26\reference-loot-parity-report.md.
            //
            // This used to read `storeyAbove < sameFloor`, which is a statement about how much
            // loot the WORLD happens to stack vertically at one coordinate, not about the Y
            // filter. It passed on round 25's world only because the density gate had put three
            // items on that floor; on the reference implementation's tables — which this server now reproduces —
            // that floor holds one, and a strict inequality against a floor of one demands that
            // the storey above be EMPTY, which no filter can guarantee and which the world is
            // entitled to disagree with.
            //
            // What the filter actually promises is the pair below: the item you are standing on
            // is in the result at your own elevation and is GONE from the result six metres up.
            // That is world-content independent, it is what the panel bug was about, and it is
            // strictly stronger than counting rows.
            bool pileAtFeet = ZoneWorldObjects
                .NearWithY(pile.X, pile.Y, pile.Z, 2f, 1f)
                .Any(entity => entity.CharacterId == pile.CharacterId);

            bool pileFromAbove = ZoneWorldObjects
                .NearWithY(pile.X, pile.Y + 6f, pile.Z, 2f, 1f)
                .Any(entity => entity.CharacterId == pile.CharacterId);

            Expect(pileAtFeet && !pileFromAbove,
                $"the Y half alone: the item under your feet is in the panel at your own elevation "
                    + $"({pileAtFeet}) and is filtered OUT six metres up ({pileFromAbove}) — "
                    + $"{sameFloor} row(s) at the feet, {storeyAbove} from above, and the storey "
                    + "above is allowed to hold its own loot");
        }

        Console.WriteLine();
    }

    /// <summary>Ground loot only, and — when <paramref name="radius"/> is positive — actually
    /// inside it. A negative radius means "count what the query returned", which is the point of
    /// the round-21 column.</summary>
    private static int CountLoot(List<WorldEntity> found, float x, float z, float radius)
    {
        int count = 0;

        foreach (WorldEntity entity in found)
        {
            if (entity.Kind != WorldEntityKind.Loot || entity.Claimed)
            {
                continue;
            }

            if (radius > 0f)
            {
                float dx = entity.X - x;
                float dz = entity.Z - z;

                if ((dx * dx) + (dz * dz) > radius * radius)
                {
                    continue;
                }
            }

            count++;
        }

        // ZoneProximity caps the list at 32 elements; the click test's "32" is that cap, not a
        // measurement. Reproduce the cap so the numbers printed here are the numbers logged.
        return Math.Min(count, 32);
    }

    // =============================================================================================
    //  2. THE DROP
    // =============================================================================================

    private static void Drop()
    {
        Console.WriteLine("--- 2. where the drop puts you ---");
        Console.WriteLine();

        (float sx, float sy, float sz) = ZoneStagingCompound.Centre;
        int atStaging = Within(sx, sz, 150f);
        float nearestToStaging = Nearest(sx, sz);

        Console.WriteLine(
            $"     staging airfield  ({sx,8:0.0}, {sz,9:0.0})   {atStaging,5:N0} items within 150 m"
                + $"   nearest {nearestToStaging:N0} m");

        Expect(atStaging == 0,
            "the retail staging airfield still has ZERO loot within 150 m (it is retail's lobby, "
                + "not a mistake — this is the measurement the whole change exists for)");

        (float ax, float az) = ZoneDropPoint.Anchor;
        int atDrop = Within(ax, az, 150f);

        Console.WriteLine(
            $"     drop point        ({ax,8:0.0}, {az,9:0.0})   {atDrop,5:N0} items within 150 m"
                + $"   nearest {Nearest(ax, az):N0} m");

        Skippable(ZoneDropPoint.DropOnLoot && ZoneDropPoint.Available,
            "ZoneDropPoint is ON and has an anchor, so the shipped drop is the second row");

        Expect(atDrop >= 150,
            $"the drop point has real loot under it ({atDrop:N0} items within 150 m, vs "
                + $"{atStaging} at the staging airfield)");

        // The rail: both ends of a full 150-player roster, and a mid-roster sample.
        foreach (int total in (int[])[1, 2, 150])
        {
            (float x0, float z0) = ZoneDropPoint.RailPoint(0, total);
            (float x1, float z1) = ZoneDropPoint.RailPoint(total - 1, total);

            Console.WriteLine(
                $"     rail, roster {total,3}     first ({x0,7:0}, {z0,8:0}) {Within(x0, z0, 150f),4:N0} items"
                    + $"   last ({x1,7:0}, {z1,8:0}) {Within(x1, z1, 150f),4:N0} items");
        }

        (float soloX, float soloZ) = ZoneDropPoint.RailPoint(0, 1);

        Expect(MathF.Abs(soloX - ax) < 0.01f && MathF.Abs(soloZ - az) < 0.01f,
            "a single player — every click test this project has run — lands exactly on the "
                + "densest place on the map");

        (float e0x, float e0z) = ZoneDropPoint.RailPoint(0, 150);
        (float e1x, float e1z) = ZoneDropPoint.RailPoint(149, 150);
        float span = MathF.Sqrt(((e1x - e0x) * (e1x - e0x)) + ((e1z - e0z) * (e1z - e0z)));

        Expect(MathF.Abs(span - ZoneDropPoint.RailSpanMetres) < 1f,
            $"a 150-player roster is spread over {span:N0} m of rail "
                + $"({ZoneDropPoint.RailSpanMetres:0} configured)");

        (float t0x, float t0z) = ZoneDropPoint.RailPoint(0, 3);
        (float t1x, float t1z) = ZoneDropPoint.RailPoint(2, 3);
        float smallSpan = MathF.Sqrt(((t1x - t0x) * (t1x - t0x)) + ((t1z - t0z) * (t1z - t0z)));

        Expect(MathF.Abs(smallSpan - (2f * ZoneDropPoint.RailSpacingMetres)) < 1f
            && Within(t0x, t0z, 150f) >= 150,
            $"a THREE-player test lands them {smallSpan:0} m apart, still on the dense town "
                + $"({Within(t0x, t0z, 150f):N0} items within 150 m of the first) — the roster is "
                + "spaced at a fixed interval, not stretched to fill the whole rail");

        // The heading is the one part of the line with byte evidence, so it is re-derived here
        // from the capture's quaternion rather than compared against a copied number: yaw =
        // 2*atan2(qy, qw) for a yaw-only quaternion, and forward = (sin yaw, cos yaw) under this
        // project's fitted convention (heading = atan2(dx, dz), ZoneSendSelf). Round 21's report
        // quotes the forward vector as (-0.9849, +0.1729); that is a rounding of this same angle.
        const float CapturedQy = -0.6442f;
        const float CapturedQw = 0.7648f;
        float capturedYaw = 2f * MathF.Atan2(CapturedQy, CapturedQw);
        (float fx, float fz) = ZoneDropPoint.RailForward;

        // 0.005 rad = 0.3 degrees of slack, because the quaternion is published to four decimal
        // places (entities_layouts.md §1.2) and four places is worth about 0.001 rad of yaw.
        Expect(MathF.Abs(capturedYaw - ZoneDropPoint.RailHeadingRadians) < 0.005f,
            $"the rail heading IS the capture's quaternion: 2*atan2({CapturedQy}, {CapturedQw}) = "
                + $"{capturedYaw:0.00000} rad vs the shipped "
                + $"{ZoneDropPoint.RailHeadingRadians:0.00000}");

        Expect(MathF.Abs(fx - MathF.Sin(capturedYaw)) < 0.005f
            && MathF.Abs(fz - MathF.Cos(capturedYaw)) < 0.005f,
            $"the rail flies it: forward ({fx:0.0000}, {fz:0.0000}) = "
                + $"{capturedYaw * 180f / MathF.PI:0.0} degrees");

        // The altitude is ZoneMatchFlow's and must not have moved: the whole change is X/Z only.
        Expect(
            MathF.Abs(ZoneMatchFlow.DropAltitudeFrom(ZoneMatch.StagingY)
                - ZoneMatchFlow.RetailDropAltitude) < 0.01f,
            $"the drop ALTITUDE is untouched at the capture's y = {ZoneMatchFlow.RetailDropAltitude:0}");

        Console.WriteLine();
    }

    // =============================================================================================
    //  3. THE NAMES
    // =============================================================================================

    private static void Places()
    {
        Console.WriteLine("--- 3. /loot and /tp <name> ---");
        Console.WriteLine();

        IReadOnlyList<ZoneDropPoint.Place> found = ZoneDropPoint.Places;

        foreach (ZoneDropPoint.Place place in found)
        {
            Console.WriteLine(
                $"     {place.Name,-8} {place.Count,4} items @ ({place.X,7:0}, {place.Z,8:0})"
                    + $"   ground y {ZoneDropPoint.GroundNear(place.X, place.Z, place.Y):0.0}");
        }

        Console.WriteLine();

        Expect(found.Count >= 6, $"at least six typeable places were derived ({found.Count})");

        Expect(
            found.Zip(found.Skip(1)).All(static pair => pair.First.Count >= pair.Second.Count),
            "they are ordered densest first");

        Expect(
            found.All(a => found.All(b =>
                ReferenceEquals(a.Name, b.Name)
                || a.Name == b.Name
                || ((a.X - b.X) * (a.X - b.X)) + ((a.Z - b.Z) * (a.Z - b.Z)) >= 300f * 300f)),
            "no two are within 300 m of each other (two adjacent busy cells are one town)");

        foreach (string name in (string[])["drop", "spawn", "loot1", "1", "loot6"])
        {
            (float X, float Y, float Z)? target = ZoneDropPoint.Resolve(name, out string label);
            Expect(target is not null, $"/tp {name} resolves ({label})");
        }

        Expect(ZoneDropPoint.Resolve("nowhere", out _) is null,
            "an unknown name resolves to nothing rather than to the origin");

        Expect(ZoneCommands.RegisteredNames.Contains("loot"),
            "the /loot command is registered with the client's AddWorldCommand burst");

        // Not just registered — DRIVEN, through the real 0x09 ExecuteCommand dispatch, with the
        // bytes the client sends. A command that resolves but does not dispatch is exactly the
        // failure the console agent's own self-test exists to catch.
        ZoneSession console = ZoneCommands.SelfTestSession(PermissionLevel.Dev);

        List<byte[]> listing = ZoneCommands.ExecuteCommand(
            console, ZoneAdmin.ExecuteCommandBytes("LOOT", string.Empty));

        // ROUND 27 (r27-console-once): console replies moved to Chat.ChatText only - the
        // reference's single text channel - because sending both drew every line twice on screen.
        Expect(listing.Count > 2 && listing[0][0] == 0x06 && listing[0][1] == 0x05,
            $"/loot dispatches and answers on Chat.ChatText ({listing.Count} packets)");

        List<byte[]> jump = ZoneCommands.ExecuteCommand(
            console, ZoneAdmin.ExecuteCommandBytes("TP", "loot1"));

        Expect(jump.Count >= 1 && jump[0][0] == 0x11 && jump[0][1] == 0x0a,
            $"/tp loot1 dispatches and answers with ClientUpdate.UpdateLocation 11 0a 00 "
                + $"({jump.Count} packets)");

        (float lx, float _, float lz) = ZoneDropPoint.Resolve("loot1", out _)!.Value;

        Expect(MathF.Abs(console.PlayerX - lx) < 0.01f && MathF.Abs(console.PlayerZ - lz) < 0.01f,
            $"and the server's own idea of where that session is moved with it "
                + $"(({console.PlayerX:0}, {console.PlayerZ:0}))");

        Console.WriteLine();
    }

    // =============================================================================================

    /// <summary>Ground items within a radius — <see cref="ZoneDropPoint.Within"/>, which does a
    /// full scan because <c>ZoneWorldObjects.Near</c> cannot answer past 150 units (that is half of
    /// what section 1 is about).</summary>
    private static int Within(float x, float z, float radius) =>
        ZoneDropPoint.Within(x, z, radius);

    private static float Nearest(float x, float z)
    {
        float nearest = float.MaxValue;

        foreach (WorldEntity entity in ZoneWorldObjects.LootSnapshot())
        {
            float dx = entity.X - x;
            float dz = entity.Z - z;
            nearest = MathF.Min(nearest, (dx * dx) + (dz * dz));
        }

        return MathF.Sqrt(nearest);
    }

    // =============================================================================================
    //  4. CAN THE PLAYER REACH A CAR? (round 24, vehicles-placement)
    // =============================================================================================

    /// <summary>
    /// The reach question the 18:05 session answered with "no": the player landed on the densest
    /// town on the map and thirty world-stream sweeps in a row reported <c>vehicles 0</c>.
    ///
    /// <para>
    /// This is the loot table above with cars in place of items, measured over the same three
    /// populations — the drop point, the whole rail a full roster comes down on, and every typeable
    /// place — plus the one coordinate the real client's own server log recorded a player standing
    /// at. It asserts against the DATA CEILING as well as against N, because
    /// <c>Z2_vehicleLocations.json</c> does not hold three rows within 150 m of most of the rail
    /// and no placement policy can conjure one.
    /// </para>
    /// </summary>
    private static void Vehicles()
    {
        Console.WriteLine();
        Console.WriteLine("--- 4. can the player reach a CAR? ---");
        Console.WriteLine();

        List<WorldEntity> cars = ZoneWorldObjects.VehicleSnapshot();

        if (cars.Count == 0)
        {
            Console.WriteLine("     no vehicles placed — nothing to measure");
            Expect(false, "the world places at least one vehicle");
            return;
        }

        Skippable(ZoneWorldObjects.DistanceAwareVehicles,
            "ZoneWorldObjects.DistanceAwareVehicles is ON, so the rows below measure the round-24 "
                + "guarantee and not the round-23 blind draw");

        Console.WriteLine(
            $"     {cars.Count} car(s) placed, N={ZoneWorldObjects.VehicleGuaranteeCars} within "
                + $"{ZoneWorldObjects.VehicleGuaranteeRadius:0} m guaranteed, widened to "
                + $"{ZoneWorldObjects.VehicleGuaranteeFallbackRadius:0} m where the data cannot "
                + "supply it");
        Console.WriteLine();
        Console.WriteLine("     where a player is        cars <=150m   nearest   rows in the file");

        Row("the drop point", ZoneDropPoint.Anchor.X, ZoneDropPoint.Anchor.Z);
        Row("the 18:05 landing", -1502.8f, -2536.5f);

        foreach (ZoneDropPoint.Place place in ZoneDropPoint.Places)
        {
            Row(place.Name, place.X, place.Z);
        }

        Console.WriteLine();

        // 1. The drop. One player lands exactly here, and every click test this project runs is
        //    one player.
        (float ax, float az) = ZoneDropPoint.Anchor;
        int atDrop = ZoneWorldObjects.CountVehiclesWithin(
            ax, az, ZoneWorldObjects.VehicleGuaranteeRadius);
        int rowsAtDrop = CandidateRows(ax, az, ZoneWorldObjects.VehicleGuaranteeRadius);

        Expect(
            !ZoneWorldObjects.DistanceAwareVehicles
                || atDrop >= Math.Min(ZoneWorldObjects.VehicleGuaranteeCars, rowsAtDrop),
            $"the drop point has {atDrop} car(s) within "
                + $"{ZoneWorldObjects.VehicleGuaranteeRadius:0} m against "
                + $"{rowsAtDrop} candidate row(s) — the guarantee takes everything the data holds "
                + "there");

        // 2. Every landing point of a full roster is inside a car's own render distance, so the
        //    `vehicles 0` sweep of the 18:05 session cannot happen again anywhere on the rail.
        int roster = ZoneMatchFlow.MaxPlayers;
        int blind = 0;
        float worst = 0f;

        for (int index = 0; index < roster; index++)
        {
            (float x, float z) = ZoneDropPoint.RailPoint(index, roster);
            (_, float distance) = ZoneWorldObjects.NearestVehicle(x, z);

            if (distance > 310f) { blind++; }

            worst = MathF.Max(worst, distance);
        }

        Expect(
            !ZoneWorldObjects.DistanceAwareVehicles || blind == 0,
            $"all {roster} landing points of a full 1,200 m rail have a car within a vehicle's "
                + $"310-unit render distance ({blind} do not; worst nearest car {worst:0} m) — a "
                + "world-stream sweep after the drop cannot report `vehicles 0`");

        // 3. Every typeable place, to the fallback radius.
        int townsShort = ZoneDropPoint.Places.Count(place =>
            ZoneWorldObjects.CountVehiclesWithin(
                place.X, place.Z, ZoneWorldObjects.VehicleGuaranteeFallbackRadius)
                < ZoneWorldObjects.VehicleGuaranteeCars);

        Expect(
            !ZoneWorldObjects.DistanceAwareVehicles || townsShort == 0,
            $"every one of {ZoneDropPoint.Places.Count} typeable places has "
                + $"{ZoneWorldObjects.VehicleGuaranteeCars} car(s) within "
                + $"{ZoneWorldObjects.VehicleGuaranteeFallbackRadius:0} m ({townsShort} short)");

        // 4. The 18:05 coordinate itself — the client's own log line, replayed.
        (WorldEntity? nearestCar, float nearestDistance) =
            ZoneWorldObjects.NearestVehicle(-1502.8f, -2536.5f);

        Expect(
            !ZoneWorldObjects.DistanceAwareVehicles
                || (nearestCar is not null && nearestDistance <= 20f),
            "the 2026-08-21 18:05 landing (-1502.8, 72.6, -2536.5) has a car within 20 m "
                + $"({nearestDistance:0.0} m, "
                + (nearestCar?.Name ?? "none")
                + ") — the file has a row 9.7 m away and the round-23 draw took none of the four "
                + "inside 150 m");

        static void Row(string label, float x, float z)
        {
            (_, float nearest) = ZoneWorldObjects.NearestVehicle(x, z);

            Console.WriteLine(
                $"     {label,-22} {ZoneWorldObjects.CountVehiclesWithin(x, z, ZoneWorldObjects.VehicleGuaranteeRadius),6}"
                    + $"   {nearest,8:0.0} m"
                    + $"   {CandidateRows(x, z, ZoneWorldObjects.VehicleGuaranteeRadius),8}");
        }
    }

    /// <summary>How many rows of <c>Z2_vehicleLocations.json</c> — placed or not — lie within
    /// <paramref name="radius"/> of a point. The ceiling every assertion above is stated against:
    /// where this is below N, the map has no answer and neither can the placer.</summary>
    private static int CandidateRows(float x, float z, float radius) =>
        GameData.VehicleLocations.Count(row =>
            ((row.X - x) * (row.X - x)) + ((row.Z - z) * (row.Z - z)) <= radius * radius);

    /// <summary>
    /// An assertion about a SWITCH POSITION rather than about behaviour. Off is a supported
    /// position — that is what a switch is for — so it reports SKIP, not FAIL. A red self-test on
    /// the revert position makes the revert look broken, which is the one thing a revert must not
    /// look like. (Same treatment r22-loot-system gave its lifecycle section.)
    /// </summary>
    private static void Skippable(bool on, string what)
    {
        if (on)
        {
            Console.WriteLine($"  OK   {what}");
            return;
        }

        Console.WriteLine($"  SKIP {what} — it is OFF, so the columns above are the measurement "
            + "of what OFF does, and everything below is measured against the world, not against "
            + "the switch");
    }

    private static void Expect(bool condition, string what)
    {
        if (condition)
        {
            Console.WriteLine($"  OK   {what}");
            return;
        }

        failures++;
        Console.WriteLine($"  FAIL {what}");
    }
}
