using System.Collections.Concurrent;
using System.Text.Json;
using LoginServer.Data;

namespace LoginServer.Zone;

// The RetailStagingCompound lever is a const, so one side of every branch below is dead code in
// whichever position it is left. A bisect must not have to decide whether a fresh warning means
// something, so the file is warning-clean in BOTH positions — the same treatment
// ZoneItemDefinitions gives UseFullCatalogue.
#pragma warning disable CS0162

/// <summary>
/// <b>THE RETAIL KOTK PRE-GAME STAGING COMPOUND — where 150 players stand between the loading
/// screen and the drop.</b>
///
/// <para>
/// Round 21 (r21-retail-data) replaces the match-flow agent's placeholder. That agent put the
/// lobby at Z2's ordinary transfer spawn <c>(-32.26, 33.4, 290.21)</c> and wrote, honestly, that
/// "we have no coordinates for it: the capture never saw a lobby, and no port names one". The
/// coordinates were in the zone file the whole time; nobody had looked.
/// </para>
///
/// <para>
/// <b>EVIDENCE CHAIN — how this compound was identified, in the order the evidence was found.</b>
/// </para>
/// <list type="number">
/// <item>
/// <b>The height is the fingerprint.</b> Everything the project knows about the pre-game area sits
/// at y ~ 506. A sweep of all 614,296 placed actors in
/// <c>research/z2_zone\Z2.objects.json</c> for <c>495 &lt;= y &lt;= 520</c> returns
/// <b>1,951 instances and they are all in ONE place</b>: x in [-440.3, -33.1], z in [-4998.4,
/// -4729.8]. Nowhere else on the 16 km map is at that altitude — the rest of Z2 lies between
/// about -33 and +310.
/// </item>
/// <item>
/// <b>The four signs in the retail stills are placed actors, and there is exactly one of each on
/// the whole map</b> (full-file scan, not a sample):
/// <code>
///   Common_Props_BODSigns_BattleRoyale.adr     (-213.53, 506.04, -4868.64)
///   Common_Props_BODSigns_Equipment.adr        (-237.74, 506.10, -4903.11)
///   Common_Props_BODSigns_MedicalSupplies.adr  (-238.29, 505.97, -4843.27)
///   Common_Props_BODSigns_Vehicles.adr         (-268.89, 506.07, -4899.31)
/// </code>
/// <c>out/reference_stills/lobby_area_battleroyale_sign.png</c> and
/// <c>lobby_05_area_equipment_sign.png</c> are photographs of the first two.
/// </item>
/// <item>
/// <b>The helicopter in <c>lobby_04_countdown60_thirdperson.png</c></b> — rotor and tail boom fill
/// the left third of that frame, twenty-odd metres from the camera, with the EQUIPMENT sign on the
/// right. There are three <c>Vehicle_Common_Helicopter01_Grounded01.adr</c> on Z2 and only one is
/// at lobby height: <b>(-240.69, 506.44, -4875.82)</b>, 33 m from the EQUIPMENT sign. The other two
/// are at y = 24.59 and y = -23.48, out in the playable world.
/// </item>
/// <item>
/// <b>It is an airfield.</b> Three <c>Vehicle_C130_Grounded.adr</c> stand on the tarmac east of the
/// fence — (-171.58, 506.48, -4874.74), (-130.08, 508.51, -4771.43), (-91.03, 507.68, -4823.79) —
/// and the runway leaves the compound to the north-east on rising ground:
/// <c>RunwayLights_Start.adr</c> (-33.05, 514.43, -4729.81), then <c>RunwayLights.adr</c> at
/// (77.30, 523.79, -4613.16) and (199.35, 534.21, -4485.88). This is HANDOFF's "menu = one airfield
/// stage", and it is a real place in Z2 rather than a set.
/// </item>
/// <item>
/// <b>It is walled, and the walls match the overview still.</b> 886 fence/blockade/hesco/barrier
/// instances enclose it (<c>City_Structures_Blockade_Fence01</c> x273,
/// <c>Common_Props_MilitaryBase_HescoBarrier</c> x127,
/// <c>City_Structures_Blockade_WallStraightWire01</c> x103, <c>City_Props_ConcreteBarriers</c> x99,
/// plus 19 <c>Blockade_Floodlight01</c>, 49 <c>ShippingContainer01</c> and 88
/// <c>Pileoftires</c>). <c>lobby_06_countdown5_overview.png</c> shows exactly that: concrete
/// blockade walls topped with razor wire, floodlights on posts, shipping containers, tyre piles,
/// an open gravel yard, and mountains beyond the wall.
/// </item>
/// </list>
///
/// <para>
/// <b>WHY THE MENU'S (-32.26, 506.41, 280.21) IS NOT THIS PLACE.</b> It shares the height and
/// nothing else. <see cref="ZoneSendSelf"/>'s own comment says why: those are <b>LoginZone</b>
/// coordinates, "established by parsing LoginZone.zone out of Assets_117.pack" — a separate,
/// menu-only zone with its own origin, its own grounded helicopter at (-15.38, 506.41, 268.69) and
/// its own ground at 506.2. Z2 has nothing whatever at (x ~ -32, z ~ 280, y ~ 506); the ground
/// there is y ~ 33.2 (54 placed actors within 13 m, every one at 33.18-33.22), which is exactly the
/// figure <see cref="ZoneWorldTransfer"/> measured by watching a client fall. The two 506.41s are a
/// coincidence of two zones sharing a ground height, and reading the LoginZone number as a Z2
/// number is what would have put 150 players 470 m above a city.
/// </para>
///
/// <para>
/// <b>HOW THE 150 SPAWN POINTS WERE CHOSEN.</b> Mechanically, from the placed actors — no
/// coordinate below is typed by hand. The generator (<c>scratchpad/r21data/{scan3,spawns2,pick}.py</c>,
/// reproduced in <c>out/wave20260821/retail-data-report.md</c>):
/// </para>
/// <list type="number">
/// <item>take the 1,572 placed actors in x in [-600, 200], z in [-5200, -4600] whose y is in
/// [504, 508.5] — objects standing ON the staging plateau, not ceiling lights above it;</item>
/// <item>walk a 2 m grid over a 110 m disc around the centroid of the four signs and the
/// helicopter, <b>(-239.83, -4878.03)</b>;</item>
/// <item>keep a cell only if at least four plateau actors lie within 25 m — that is what "inside
/// the built compound" has to mean when no navmesh is parsed — and take the ground height as the
/// median y of the twelve nearest of them, requiring it to land in [505.4, 507.3];</item>
/// <item><b>ROUND 27 REPLACED THIS STEP.</b> It used to read "reject the cell if ANY placed actor
/// is within 3 m, which is what keeps a player out of a fence, a container, a tyre pile or the
/// helicopter" — and it did not keep anybody out of the helicopter, because 3 m was measured
/// to the actor's PIVOT and <c>Vehicle_Common_Helicopter01_Grounded01</c> is nineteen metres long.
/// Slot 0 sat 4.29 m from that pivot, passed, and the 21:21 click-test spawned the camera inside
/// the fuselage. The rule is now per-actor — <see cref="RequiredClearance"/>, i.e. that
/// model's own footprint plus the capsule plus, for anything wide enough to hide a camera, the
/// camera boom — and it is tested against EVERY plateau actor within
/// <see cref="VerticalBandMetres"/> of the cell's ground, not against the
/// <c>y in [504, 508.5]</c> subset the ground-height median uses. That second half mattered too:
/// twelve of the round-21 points were inside the old 3 m rule anyway, the worst 0.58 m from a
/// razor-wire wall, because the wall stood on slightly lower ground and the filter hid it;</item>
/// <item>from the 1,387 survivors inside 78 m, take 150 by greedy farthest-point sampling, giving
/// a <b>minimum separation of 5.66 m</b> (round 21: 8.00 m over 2,476 survivors — the yard
/// got smaller when the aircraft started taking up their real size).</item>
/// </list>
/// <para>
/// The generator is <c>out\wave20260821-r27\spawn-clearance\gen-spawns.py</c> and it reads the
/// same <c>Data\kotk\staging-props.json</c> the server does, so the table and the assertion
/// cannot disagree about what "clear" means. It adds 0.5 m of slack on top of the rule, so a table
/// stored to two decimal places is not sitting exactly on the boundary the server checks.
/// </para>
/// <para>
/// Slot order is nearest-the-centre first, so a one-client click-test stands in the middle of the
/// yard beside the helicopter rather than in a corner. The table's y is the MEASURED ground; the
/// 0.2 m every other spawn in this server uses is added by <see cref="ClearanceAboveGround"/> at
/// read time, so the numbers below can be checked straight against the zone file.
/// </para>
///
/// <para>
/// <b>WHAT IS STILL A GUESS.</b> Nothing about the compound's identity — five independent props
/// agree. What is inferred is the exact <i>ground height per cell</i>: Z2's terrain heightmap is
/// not parsed anywhere in this project, so height comes from the props standing on it. A prop whose
/// pivot is not at its base would bias one cell; the median-of-twelve exists to stop one prop doing
/// that. If a player spawns waist-deep or a metre in the air on a click-test, that is this, and the
/// fix is to parse the terrain, not to nudge a number.
/// </para>
/// </summary>
internal static class ZoneStagingCompound
{
    /// <summary>
    /// <b>THE SWITCH.</b> True: transfers land in the retail staging compound above, spread over
    /// <see cref="Spawns"/>. False: the exact pre-round-21 behaviour — every player at Z2's
    /// ordinary transfer spawn (-32.26, 33.4, 290.21), in the city, with no compound at all.
    /// </summary>
    internal const bool RetailStagingCompound = true;

    /// <summary>The legacy spawn, kept verbatim so the switch is a revert rather than a rewrite.
    /// See <see cref="ZoneWorldTransfer"/> for how those three numbers were measured.</summary>
    internal const float LegacyX = -32.26f, LegacyY = 33.4f, LegacyZ = 290.21f;

    /// <summary>
    /// <b>ROUND 27 - DEAD, AND THE REASON IT IS DEAD IS THE WHOLE OF THIS ROUND.</b>
    /// Rounds 21-26 demanded 3 m of clear ground around every spawn, measured to a placed actor's
    /// PIVOT with no notion of how big that actor is. Slot 0 sat 4.29 m from
    /// <c>Vehicle_Common_Helicopter01_Grounded01</c> - a nineteen-metre transport helicopter -
    /// passed the test, and put the player under its fuselage with the third-person camera inside
    /// the airframe. See <c>out/wave20260821-r26/click-log/frames/g42.png</c>: the first two
    /// seconds of the lobby are green metal, edge to edge, which is what the user reported as
    /// "I spawn with no character in sight".
    ///
    /// <para>
    /// Superseded by <see cref="RequiredClearance"/>, which is per-actor. Kept as a named constant
    /// because it is the number the shipped table was generated against before round 27 and the
    /// census line quotes both.
    /// </para>
    /// </summary>
    internal const float LegacyPivotClearanceMetres = 3f;

    /// <summary>The player capsule's own radius, added to every prop's footprint.</summary>
    internal const float PlayerRadiusMetres = 0.5f;

    /// <summary>
    /// How far the third-person camera trails the character. Measured off the round-26 frames:
    /// in <c>g47.png</c> the character stands about a quarter of the frame height tall with the
    /// ground plane running out ahead - a boom of roughly four metres - and in <c>g42.png</c>,
    /// 4.29 m from the helicopter's pivot, the camera is already inside it.
    ///
    /// <para>
    /// A spawn has to clear the prop by the player's radius <i>plus</i> this, because the thing
    /// that ruins the first two seconds of a match is not the character intersecting geometry -
    /// it is the CAMERA doing so, and the camera is behind the character at a yaw this server does
    /// not choose. Applied only to props at least <see cref="CameraOccluderFootprint"/> wide; a
    /// knee-high crate cannot swallow a camera and demanding four metres from all 1,762 plateau
    /// props would leave no yard to stand in.
    /// </para>
    /// </summary>
    internal const float CameraBoomMetres = 4f;

    /// <summary>Footprint at or above which a prop is treated as able to occlude the trailing
    /// camera. Below it a spawn need only clear the capsule by
    /// <see cref="SmallPropMarginMetres"/>.</summary>
    internal const float CameraOccluderFootprint = 2f;

    /// <summary>Margin demanded around a prop too small to hide the camera.</summary>
    internal const float SmallPropMarginMetres = 1f;

    /// <summary>
    /// A prop whose pivot is more than this far above or below a spawn's ground is not in the way:
    /// it is a ceiling light, a rooftop unit, or a fence on the terrace below. <b>This band is the
    /// second half of the round-27 fix.</b> The round-21 generator filtered the actor set to
    /// <c>y in [504, 508.5]</c> BEFORE testing clearance, so props standing on slightly lower
    /// ground right beside a candidate were invisible to it - which is why twelve of the shipped
    /// 150 were inside the old 3 m rule anyway, the worst of them 0.58 m from a razor-wire wall.
    /// </summary>
    internal const float VerticalBandMetres = 3f;

    /// <summary>Stand-off above the measured ground, the same 0.2 m <see cref="ZoneWorldTransfer"/>
    /// and <see cref="ZoneSendSelf"/> both use: enough that the client settles down onto the ground
    /// instead of starting a fall.</summary>
    internal const float ClearanceAboveGround = 0.2f;

    /// <summary>Centre of the spawn spread, the mean of the 150 points below. The
    /// signs-and-helicopter centroid the generator started from is (-239.83, -4878.03); this is
    /// where the accepted cells actually ended up. Round 27 moved it 6 m north-east, because the
    /// cells immediately around the helicopter are no longer accepted.</summary>
    internal const float CentreX = -234.79f, CentreZ = -4872.87f;

    /// <summary>Radius the 150 points occupy around <see cref="CentreX"/>/<see cref="CentreZ"/>.
    /// </summary>
    internal const float SpreadRadius = 85f;

    /// <summary>One spawn point. <c>Y</c> is the MEASURED ground —
    /// <see cref="ClearanceAboveGround"/> is added on read.</summary>
    internal readonly record struct SpawnPoint(float X, float Y, float Z);

    /// <summary>
    /// 150 spawn points inside the compound, derived from the Z2 placements as described in the
    /// class remarks. Ordered centre-outwards.
    /// </summary>
    internal static readonly SpawnPoint[] Spawns =
    [
        new(-233.83f, 506.16f, -4892.03f), new(-227.83f, 506.16f, -4888.03f), new(-223.83f, 506.16f, -4882.03f),
        new(-243.83f, 506.01f, -4894.03f), new(-223.83f, 506.15f, -4872.03f), new(-253.83f, 505.94f, -4888.03f),
        new(-237.83f, 506.14f, -4896.03f), new(-257.83f, 505.95f, -4880.03f), new(-257.83f, 505.96f, -4874.03f),
        new(-255.83f, 505.94f, -4868.03f), new(-233.83f, 506.05f, -4860.03f), new(-225.83f, 506.13f, -4864.03f),
        new(-251.83f, 505.91f, -4894.03f), new(-241.83f, 506.02f, -4858.03f), new(-229.83f, 506.16f, -4896.03f),
        new(-253.83f, 505.95f, -4862.03f), new(-223.83f, 506.16f, -4892.03f), new(-247.83f, 506.01f, -4898.03f),
        new(-217.83f, 506.18f, -4880.03f), new(-261.83f, 505.94f, -4884.03f), new(-241.83f, 506.12f, -4902.03f),
        new(-237.83f, 506.02f, -4854.03f), new(-249.83f, 505.96f, -4856.03f), new(-217.83f, 506.16f, -4888.03f),
        new(-233.83f, 506.14f, -4902.03f), new(-263.83f, 505.96f, -4872.03f), new(-217.83f, 506.13f, -4866.03f),
        new(-231.83f, 506.05f, -4854.03f), new(-257.83f, 505.92f, -4896.03f), new(-213.83f, 506.15f, -4874.03f),
        new(-251.83f, 505.91f, -4902.03f), new(-263.83f, 505.94f, -4866.03f), new(-223.83f, 506.12f, -4856.03f),
        new(-267.83f, 505.96f, -4878.03f), new(-257.83f, 505.96f, -4856.03f), new(-211.83f, 506.21f, -4884.03f),
        new(-267.83f, 505.95f, -4884.03f), new(-223.83f, 506.16f, -4902.03f), new(-263.83f, 505.94f, -4896.03f),
        new(-243.83f, 506.02f, -4848.03f), new(-235.83f, 506.14f, -4908.03f), new(-211.83f, 506.32f, -4890.03f),
        new(-267.83f, 505.94f, -4890.03f), new(-211.83f, 506.13f, -4864.03f), new(-213.83f, 506.20f, -4896.03f),
        new(-249.83f, 506.01f, -4908.03f), new(-229.83f, 506.05f, -4848.03f), new(-241.83f, 506.12f, -4910.03f),
        new(-213.83f, 506.13f, -4858.03f), new(-253.83f, 505.96f, -4848.03f), new(-223.83f, 506.16f, -4908.03f),
        new(-217.83f, 506.16f, -4904.03f), new(-265.83f, 505.95f, -4856.03f), new(-221.83f, 506.05f, -4848.03f),
        new(-215.83f, 506.12f, -4852.03f), new(-229.83f, 506.15f, -4912.03f), new(-247.83f, 506.00f, -4914.03f),
        new(-261.83f, 505.95f, -4848.03f), new(-255.83f, 505.78f, -4912.03f), new(-211.83f, 506.17f, -4906.03f),
        new(-239.83f, 506.12f, -4918.03f), new(-233.83f, 506.14f, -4918.03f), new(-219.83f, 506.14f, -4914.03f),
        new(-225.83f, 506.14f, -4918.03f), new(-269.83f, 505.53f, -4848.03f), new(-211.83f, 506.67f, -4846.03f),
        new(-247.83f, 506.20f, -4922.03f), new(-275.83f, 505.73f, -4906.03f), new(-197.83f, 506.59f, -4896.03f),
        new(-233.83f, 506.22f, -4924.03f), new(-193.83f, 506.61f, -4890.03f), new(-195.83f, 506.86f, -4860.03f),
        new(-253.83f, 505.68f, -4924.03f), new(-215.83f, 505.91f, -4920.03f), new(-209.83f, 506.01f, -4916.03f),
        new(-221.83f, 506.01f, -4924.03f), new(-195.83f, 506.86f, -4852.03f), new(-193.83f, 506.11f, -4904.03f),
        new(-285.83f, 505.91f, -4904.03f), new(-209.83f, 506.01f, -4922.03f), new(-215.83f, 505.91f, -4926.03f),
        new(-189.83f, 506.67f, -4854.03f), new(-187.83f, 506.16f, -4898.03f), new(-265.83f, 505.94f, -4928.03f),
        new(-191.83f, 506.86f, -4844.03f), new(-189.83f, 506.01f, -4910.03f), new(-289.83f, 505.97f, -4910.03f),
        new(-203.83f, 506.38f, -4830.03f), new(-209.83f, 506.01f, -4930.03f), new(-193.83f, 505.70f, -4918.03f),
        new(-279.83f, 505.73f, -4832.03f), new(-197.83f, 506.61f, -4832.03f), new(-271.83f, 505.94f, -4932.03f),
        new(-187.83f, 505.69f, -4916.03f), new(-185.83f, 506.86f, -4842.03f), new(-191.83f, 506.86f, -4834.03f),
        new(-181.83f, 506.86f, -4848.03f), new(-273.83f, 506.36f, -4822.03f), new(-201.83f, 506.35f, -4824.03f),
        new(-277.83f, 505.85f, -4932.03f), new(-235.83f, 506.37f, -4812.03f), new(-267.83f, 505.94f, -4938.03f),
        new(-287.83f, 506.10f, -4926.03f), new(-223.83f, 506.36f, -4812.03f), new(-243.83f, 506.36f, -4810.03f),
        new(-195.83f, 506.36f, -4826.03f), new(-283.83f, 505.80f, -4826.03f), new(-257.83f, 506.38f, -4812.03f),
        new(-185.83f, 506.86f, -4836.03f), new(-229.83f, 506.38f, -4810.03f), new(-179.83f, 505.99f, -4912.03f),
        new(-289.83f, 505.80f, -4830.03f), new(-205.83f, 506.36f, -4816.03f), new(-189.83f, 506.62f, -4828.03f),
        new(-251.83f, 506.37f, -4808.03f), new(-217.83f, 506.38f, -4810.03f), new(-271.83f, 506.38f, -4814.03f),
        new(-275.83f, 505.94f, -4940.03f), new(-179.83f, 506.86f, -4838.03f), new(-199.83f, 506.36f, -4818.03f),
        new(-179.83f, 505.68f, -4918.03f), new(-279.83f, 506.38f, -4818.03f), new(-285.83f, 506.19f, -4934.03f),
        new(-265.83f, 506.38f, -4810.03f), new(-183.83f, 506.61f, -4830.03f), new(-209.83f, 506.36f, -4810.03f),
        new(-309.83f, 507.10f, -4904.03f), new(-287.83f, 505.83f, -4820.03f), new(-225.83f, 506.42f, -4804.03f),
        new(-241.83f, 506.37f, -4802.03f), new(-269.83f, 506.33f, -4948.03f), new(-293.83f, 505.80f, -4824.03f),
        new(-231.83f, 506.39f, -4802.03f), new(-247.83f, 506.36f, -4802.03f), new(-299.83f, 505.61f, -4830.03f),
        new(-271.83f, 506.39f, -4808.03f), new(-173.83f, 505.68f, -4918.03f), new(-217.83f, 506.38f, -4804.03f),
        new(-193.83f, 506.36f, -4816.03f), new(-261.83f, 507.18f, -4804.03f), new(-255.83f, 506.38f, -4802.03f),
        new(-283.83f, 506.19f, -4942.03f), new(-293.83f, 505.96f, -4934.03f), new(-169.83f, 505.99f, -4912.03f),
        new(-187.83f, 506.36f, -4820.03f), new(-201.83f, 506.18f, -4946.03f), new(-201.83f, 506.36f, -4810.03f),
        new(-277.83f, 506.38f, -4810.03f), new(-277.83f, 506.03f, -4946.03f), new(-209.83f, 505.91f, -4950.03f),
    ];

    /// <summary>Which slot each character holds, so a reconnect lands where it stood and two
    /// players never share a point. Keyed on characterId rather than on a ZoneSession field so this
    /// wave adds nothing to another agent's session object.</summary>
    private static readonly ConcurrentDictionary<ulong, int> Assigned = new();

    private static int nextSlot = -1;

    /// <summary>
    /// The spawn for one character, with <see cref="ClearanceAboveGround"/> already added. Assigns
    /// a slot on first call and remembers it. Past 150 players the slots wrap — the roster cap
    /// (<see cref="ZoneMatchFlow.MaxPlayers"/>) is what stops that happening, and wrapping is a
    /// better failure than a crash.
    /// </summary>
    internal static (float X, float Y, float Z) SpawnFor(ulong characterId)
    {
        // r22-loot-reachability, TEST SETTING (H1Z1_SPAWN_AT_LOOT=1, default OFF): put the player
        // on the ground at the drop point instead of in the compound, so inventory / pickup /
        // proximity can be exercised without sitting through a lobby countdown and a 994 m fall.
        // The compound is retail-correct and stays the default; ZoneDropPoint's boot line says
        // loudly when this is on.
        if (ZoneDropPoint.SpawnAtDropPoint && ZoneDropPoint.Available)
        {
            return ZoneDropPoint.StandAtDropPoint();
        }

        if (!RetailStagingCompound)
        {
            return (LegacyX, LegacyY, LegacyZ);
        }

        int slot = Assigned.GetOrAdd(
            characterId,
            _ => (int)((uint)Interlocked.Increment(ref nextSlot) % (uint)Spawns.Length));

        SpawnPoint point = Spawns[slot];
        return (point.X, point.Y + ClearanceAboveGround, point.Z);
    }

    /// <summary>Slot 0 — the middle of the yard, 3 m from the compound's sign/helicopter centroid.
    /// What anything without a character id gets, and what <see cref="ZoneMatch"/>'s staging
    /// constants mirror.</summary>
    internal static (float X, float Y, float Z) Centre =>
        RetailStagingCompound
            ? (Spawns[0].X, Spawns[0].Y + ClearanceAboveGround, Spawns[0].Z)
            : (LegacyX, LegacyY, LegacyZ);

    /// <summary>Forget a character's slot. Nothing calls it today; it is here so a future match
    /// reset can re-deal the compound without restarting the server.</summary>
    internal static void Release(ulong characterId) => Assigned.TryRemove(characterId, out _);

    // =============================================================================================
    //  ROUND 27 (r27-spawn-clearance) - THE Z2 MAP PROPS, AND WHAT "CLEAR" MEANS.
    //
    //  21:21 session, click-log-report 1b: "I spawn with no character in sight" is the camera
    //  starting inside a parked helicopter (frames g42.png / g44.png). The boot line asserted the
    //  150 spawns were "3 m clear of every placed actor" and that was TRUE - and useless, because
    //  3 m was measured to the actor's PIVOT with no notion of its size, and the helicopter is
    //  nineteen metres long.
    //
    //  This server never had the prop data at runtime: Z2.objects.json is 165 MB and lives in
    //  research/z2_zone. Data\kotk\staging-props.json is the derived 198 KB cut of it -
    //  every placed actor on the staging plateau plus the footprint model - produced by
    //  out\wave20260821-r27\spawn-clearance\gen-staging-props.py and shipped beside the binary,
    //  the same way the KOTK loot model and the reference implementation's loot census are.
    // =============================================================================================

    /// <summary>One Z2 placed actor on the staging plateau, with the horizontal radius its model
    /// occupies around its pivot.</summary>
    internal readonly record struct Prop(string Model, float X, float Y, float Z, float Footprint);

    /// <summary>How far a spawn must be from a prop's PIVOT. The capsule always has to clear the
    /// footprint; anything wide enough to swallow the trailing camera also has to clear
    /// <see cref="CameraBoomMetres"/>. See <see cref="CameraBoomMetres"/> for why the camera and
    /// not the character is the thing being kept out of the scenery.</summary>
    internal static float RequiredClearance(float footprint) =>
        footprint + PlayerRadiusMetres
            + (footprint >= CameraOccluderFootprint ? CameraBoomMetres : SmallPropMarginMetres);

    private static Prop[]? props;
    private static string propsNote = "not loaded";

    /// <summary>
    /// The plateau's placed actors. Empty (with a loud boot line) if the shipped file is missing,
    /// because a server that cannot find its data must still boot - the clearance CENSUS is then
    /// skipped rather than the spawns being changed.
    /// </summary>
    internal static IReadOnlyList<Prop> Props
    {
        get
        {
            if (props is not null)
            {
                return props;
            }

            string path = DataConfig.StagingProps;

            try
            {
                using FileStream stream = File.OpenRead(path);
                StagingPropFile file =
                    JsonSerializer.Deserialize<StagingPropFile>(stream, GameData.SerializerOptions)
                    ?? throw new InvalidDataException("staging-props.json deserialised to null");

                var kept = new List<Prop>(file.Props.Count);

                foreach (StagingPropRow row in file.Props)
                {
                    if (file.Ignore.Exists(k => row.M.Contains(k, StringComparison.Ordinal)))
                    {
                        continue;
                    }

                    // Longest matching substring wins, so
                    // Warehouse01_LowerWall beats _Wall and Helicopter01_Grounded beats nothing.
                    float footprint = file.DefaultFootprint;
                    int matched = -1;

                    foreach ((string key, float radius) in file.Footprints)
                    {
                        if (row.M.Contains(key, StringComparison.Ordinal) && key.Length > matched)
                        {
                            footprint = radius;
                            matched = key.Length;
                        }
                    }

                    kept.Add(new Prop(row.M, row.X, row.Y, row.Z, footprint));
                }

                props = [.. kept];
                propsNote =
                    $"{file.Props.Count:N0} plateau actor(s) from {file.Source}, "
                        + $"{file.Props.Count - props.Length} walked over/under/through, "
                        + $"{props.Length:N0} blocking";
            }
            catch (Exception error)
            {
                props = [];
                propsNote = $"UNAVAILABLE ({error.GetType().Name}: {error.Message})";
            }

            return props;
        }
    }

    /// <summary>Why <see cref="Props"/> holds what it holds. Populated on first read.</summary>
    internal static string PropsNote
    {
        get
        {
            _ = Props;
            return propsNote;
        }
    }

    private sealed class StagingPropFile
    {
        public string Source { get; set; } = "?";

        public float DefaultFootprint { get; set; } = 1.2f;

        public Dictionary<string, float> Footprints { get; set; } = [];

        public List<string> Ignore { get; set; } = [];

        public List<StagingPropRow> Props { get; set; } = [];
    }

    private sealed class StagingPropRow
    {
        public string M { get; set; } = string.Empty;

        public float X { get; set; }

        public float Y { get; set; }

        public float Z { get; set; }
    }

    /// <summary>
    /// The prop that most nearly blocks one point, or <c>null</c> if nothing does. "Most nearly" is
    /// by MARGIN (distance minus what that prop needs), not by distance: a razor-wire wall 3 m away
    /// is fine and a helicopter 12 m away is not.
    /// </summary>
    internal static (Prop Prop, float Distance, float Required, float Margin)? TightestProp(
        float x, float y, float z)
    {
        (Prop Prop, float Distance, float Required, float Margin)? worst = null;

        foreach (Prop prop in Props)
        {
            if (MathF.Abs(prop.Y - y) > VerticalBandMetres)
            {
                continue;
            }

            float dx = prop.X - x;
            float dz = prop.Z - z;
            float distance = MathF.Sqrt((dx * dx) + (dz * dz));
            float required = RequiredClearance(prop.Footprint);
            float margin = distance - required;

            if (worst is null || margin < worst.Value.Margin)
            {
                worst = (prop, distance, required, margin);
            }
        }

        return worst;
    }

    /// <summary>
    /// Every spawn slot whose 3D neighbourhood contains a prop it does not clear, worst first.
    /// Empty is the passing state, and it is what <c>--selftest-match</c> asserts.
    /// </summary>
    internal static List<(int Slot, Prop Prop, float Distance, float Required, float Margin)>
        ClearanceOffenders()
    {
        var offenders = new List<(int, Prop, float, float, float)>();

        for (int slot = 0; slot < Spawns.Length; slot++)
        {
            SpawnPoint point = Spawns[slot];

            if (TightestProp(point.X, point.Y, point.Z) is { Margin: < 0 } tight)
            {
                offenders.Add((slot, tight.Prop, tight.Distance, tight.Required, tight.Margin));
            }
        }

        offenders.Sort(static (a, b) => a.Item5.CompareTo(b.Item5));
        return offenders;
    }

    /// <summary>The tightest margin over all 150 slots, for the boot census. <c>null</c> when the
    /// prop file is unavailable.</summary>
    internal static (int Slot, Prop Prop, float Distance, float Required, float Margin)? Tightest()
    {
        (int Slot, Prop Prop, float Distance, float Required, float Margin)? worst = null;

        for (int slot = 0; slot < Spawns.Length; slot++)
        {
            SpawnPoint point = Spawns[slot];

            if (TightestProp(point.X, point.Y, point.Z) is not { } tight)
            {
                continue;
            }

            if (worst is null || tight.Margin < worst.Value.Margin)
            {
                worst = (slot, tight.Prop, tight.Distance, tight.Required, tight.Margin);
            }
        }

        return worst;
    }

    /// <summary>Boot line. Prints what the report claims so a click-test can check it without
    /// reading source.</summary>
    public static void SelfCheck()
    {
        if (!RetailStagingCompound)
        {
            Console.WriteLine(
                "[MATCH] staging compound: DISABLED (ZoneStagingCompound.RetailStagingCompound="
                    + $"false) — transfers land at the legacy Z2 city spawn ({LegacyX:0.##}, "
                    + $"{LegacyY:0.##}, {LegacyZ:0.##})");
            return;
        }

        float minY = float.MaxValue;
        float maxY = float.MinValue;
        float minSeparationSquared = float.MaxValue;

        foreach (SpawnPoint point in Spawns)
        {
            minY = MathF.Min(minY, point.Y);
            maxY = MathF.Max(maxY, point.Y);
        }

        for (int i = 0; i < Spawns.Length; i++)
        {
            for (int j = i + 1; j < Spawns.Length; j++)
            {
                float dx = Spawns[i].X - Spawns[j].X;
                float dz = Spawns[i].Z - Spawns[j].Z;
                minSeparationSquared = MathF.Min(minSeparationSquared, (dx * dx) + (dz * dz));
            }
        }

        Console.WriteLine(
            $"[MATCH] staging compound: {Spawns.Length} spawn points around "
                + $"({CentreX:0.##}, {CentreZ:0.##}), radius {SpreadRadius:0}"
                + $" — retail KOTK airfield, ground y {minY:0.00}..{maxY:0.00}, min separation "
                + $"{MathF.Sqrt(minSeparationSquared):0.0} m. Clearance is per-prop as of round "
                + "27 — see the [SPAWN] lines below, which are the ones that answer \"am I "
                + "standing inside the helicopter\"");
        Console.WriteLine(
            "[MATCH] staging compound evidence: BODSigns_BattleRoyale (-213.53, 506.04, -4868.64), "
                + "BODSigns_Equipment (-237.74, 506.10, -4903.11), Helicopter01_Grounded "
                + "(-240.69, 506.44, -4875.82), 3x C130_Grounded, 886 fence/blockade instances — "
                + "the only y~506 region on Z2");

        // ---- ROUND 27: the clearance census, against Z2's OWN PROPS -------------------------
        Console.WriteLine($"[SPAWN] Z2 staging props: {PropsNote}");

        if (Props.Count == 0)
        {
            Console.WriteLine(
                $"[SPAWN] \u26a0 clearance census SKIPPED - {DataConfig.StagingProps} could not be "
                    + "read, so this boot cannot say whether any spawn is inside a map prop. That "
                    + "is the 21:21 defect (camera inside the parked helicopter, click-log frames "
                    + "g42/g44) and it is now unverifiable rather than fixed. Rebuild, or set "
                    + "H1Z1_STAGING_PROPS.");
            return;
        }

        List<(int Slot, Prop Prop, float Distance, float Required, float Margin)> offenders =
            ClearanceOffenders();

        (int Slot, Prop Prop, float Distance, float Required, float Margin)? tight = Tightest();

        if (offenders.Count == 0)
        {
            Console.WriteLine(
                $"[SPAWN] clearance OK - all {Spawns.Length} spawn point(s) clear every Z2 map "
                    + "prop by that prop's OWN size, not by a flat 3 m to its pivot"
                    + (tight is { } t
                        ? $". Tightest: slot {t.Slot} is {t.Distance:0.00} m from "
                            + $"{t.Prop.Model} (footprint {t.Prop.Footprint:0.0} m, needs "
                            + $"{t.Required:0.00} m, margin +{t.Margin:0.00} m)"
                        : string.Empty));
        }
        else
        {
            Console.WriteLine(
                $"[SPAWN] \u26a0 {offenders.Count} of {Spawns.Length} spawn point(s) are INSIDE a "
                    + "Z2 map prop's footprint - a player there sees scenery, not their character "
                    + "(21:21 session, click-log frames g42/g44):");

            foreach ((int slot, Prop prop, float distance, float required, float margin) in
                offenders.Take(10))
            {
                SpawnPoint point = Spawns[slot];

                Console.WriteLine(
                    $"[SPAWN]   slot {slot,3} ({point.X:0.##}, {point.Z:0.##}) is "
                        + $"{distance:0.00} m from {prop.Model} at ({prop.X:0.##}, {prop.Z:0.##}) "
                        + $"- footprint {prop.Footprint:0.0} m needs {required:0.00} m, short by "
                        + $"{-margin:0.00} m");
            }

            if (offenders.Count > 10)
            {
                Console.WriteLine($"[SPAWN]   ... and {offenders.Count - 10} more");
            }

            Console.WriteLine(
                "[SPAWN]   regenerate the table with "
                    + "out\\wave20260821-r27\\spawn-clearance\\gen-spawns.py --emit");
        }

        // What the old rule would have said about the SAME table, so the census is a comparison
        // rather than an assertion: rounds 21-26 measured 3 m to a pivot and passed the helicopter.
        int wouldPassOldRule = 0;

        foreach (Prop prop in Props)
        {
            if (prop.Footprint + PlayerRadiusMetres > LegacyPivotClearanceMetres)
            {
                wouldPassOldRule++;
            }
        }

        Console.WriteLine(
            $"[SPAWN] the pre-r27 rule ({LegacyPivotClearanceMetres:0} m to any pivot) was blind to "
                + $"{wouldPassOldRule:N0} of {Props.Count:N0} blocking prop(s) whose own footprint "
                + $"already exceeds it - including the {Props.Count(q => q.Footprint >= 8f)} "
                + "aircraft/trailer/building-shell rows. Camera boom "
                + $"{CameraBoomMetres:0} m, capsule {PlayerRadiusMetres:0.0} m, vertical band "
                + $"\u00b1{VerticalBandMetres:0} m.");
    }
}

#pragma warning restore CS0162
