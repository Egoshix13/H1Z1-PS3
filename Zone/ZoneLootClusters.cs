using LoginServer.Data;

namespace LoginServer.Zone;

/// <summary>
/// <b>ROUND 35 (r35-loot) — USER RULING (b): "ONE AR-15 WITH TWO BOXES NEXT TO IT WITH 30 AMMO IN
/// EACH".</b>
///
/// <para>
/// The 19:53 click-test verdict was "loot on the floor still isn't correct — it's bullets here and
/// there". Round 34 fixed WHAT is on the floor (the KOTK 2017 item set); this class fixes HOW it
/// is arranged. The r34 boot census had already measured the complaint exactly:
/// <c>[WORLD] loot census: ... 18.1% [of non-empty building-interior rooms] hold AMMUNITION AND
/// NOTHING ELSE — that second figure is "a few bullets here and there", measured</c>, against a
/// reference frame from the same line: <c>the living room [holds] an AR-15 + two green
/// boxes + a medkit</c>. (Round 38 correction: that frame is <c>compr.mp4</c>, which
/// <c>docs\retail-ps3\02-footage-timeline.md</c> grades an EMULATOR session, not retail — so it
/// corroborates the SHAPE a client renders, not a retail count.) The ruling and the frame say the
/// same thing, so this is what the ground now builds:
/// </para>
/// <list type="number">
///   <item><b>Every gun is a cluster.</b> A weapon that lands on the floor is flanked by TWO ammo
///   boxes of its own calibre, <see cref="BoxOffsetMetres"/> either side of it, at the gun's own Y
///   (the same surface) and upright.</item>
///   <item><b>There are no loose rounds anywhere.</b> Every ammunition stack in the world — the
///   cluster's two boxes and every stack a table draws on its own — is a BOX: a fixed count per
///   calibre (<see cref="BoxRounds"/>), never the tables' 3-to-15 dribble.</item>
/// </list>
///
/// <para>
/// <b>What is deliberately NOT touched.</b> No table weight, no spawnChance, no draw order and no
/// random stream moves: the boxes are placed AFTER the gun, from their own deterministic stream,
/// and the loose-ammunition count is overridden after the table's own count roll has been made and
/// spent. So the world this builds is r34's world, item for item, PLUS two boxes at each gun —
/// which is why <see cref="ZoneLootParity"/> can still grade every aggregate strictly against the
/// reference implementation census by measuring the world with the cluster boxes taken back out
/// (<see cref="WorldEntity.IsClusterBox"/>), and report the shipped numbers beside it as the
/// ruling's own, named cost.
/// </para>
///
/// <para><b>Switch:</b> <see cref="KotkLootClusters"/>, default ON. OFF gives back the exact 19:53
/// floor.</para>
/// </summary>
internal static class ZoneLootClusters
{
    /// <summary>
    /// <b>THE SWITCH (default ON = the fixed behaviour).</b> OFF = the round-34 floor the user saw
    /// at 19:53: guns and ammunition drawn independently, ammunition in stacks of 3-15 loose
    /// rounds.
    /// </summary>
    internal const bool KotkLootClusters = true;

    /// <summary>
    /// <b>THE SECOND LEVER (default OFF = the brief's behaviour), measured and offered rather than
    /// taken.</b> ON, a ground table that draws AMMUNITION on its own places nothing: the only
    /// ammunition in the world is a cluster box beside a gun.
    ///
    /// <para>
    /// The brief says "loose ammo spawns elsewhere become boxes too", so OFF is what ships. But
    /// the measurement it produces has to be in front of whoever reads the boot log, because it is
    /// the one number this round does not improve: the r34 census's own name for the user's
    /// complaint — <c>[the share of non-empty building-interior rooms that] hold AMMUNITION AND
    /// NOTHING ELSE</c> — reads 20.0% with this OFF (it was 18.1% at 19:53) and 0% with it ON,
    /// because a room cannot hold ammunition without a gun once every box belongs to one. The
    /// costs of ON are equally measured and equally real: 6,013 loot spots vanish, interior rooms
    /// that hold nothing go 25.6% -> ~32%, and the houses get emptier. Both worlds are in the
    /// round-35 report; this is a game-feel call for the user, not a correctness one, so it is a
    /// one-word flip and not a decision taken here.
    /// </para>
    ///
    /// <para>
    /// <b>Round 38 decision: stays OFF, on evidence.</b> (1) Retail's own Z2 map data (the
    /// client's <c>Z2_items.json</c>, 166,158 spawners) carries a dedicated ammunition spawner,
    /// <c>ItemSpawner_BattleRoyale_Ammo01.adr</c> — 76 instances against 47,476
    /// <c>KotK_Weapons01</c> — so retail KOTK DID place ammunition on its own, rarely. "Retail has
    /// none" is false, so the brief's trigger for ON is not met. (2) The 6,013 stand-alone boxes
    /// this world holds come from the ammunition rows the reference implementation's wrote into the reference's
    /// <c>KotK_Weapons01</c> / <c>KotK_Gear01</c> tables (untracked files of the reference's own authoring),
    /// i.e. the "loot spec = reference implementation TS server" world the user asked for in round 26. (3) ON was
    /// re-read from round 35's measurement (<c>out\wave20260822-r35\loot\boot-ammoonly.log</c>;
    /// the box SIZE does not change entity counts, so it holds for round 38): 29,298 -> 23,285
    /// ground entities, interior rooms 1.95 -> 1.56 items, EMPTY interior rooms 25.6% -> 38.1%,
    /// ammunition-only rooms 20.0% -> 3.7% — and the drawn-world reference implementation-parity grade goes to
    /// "13 STATISTIC(S) OUT OF BAND" (that log, line 46), which <c>--selftest-world</c> asserts
    /// on. Emptier houses than the reference implementation's AND a failed parity assertion is the wrong trade for
    /// "no lone box of 30". What ships: a lone box is a full magazine now, not five loose rounds.
    /// </para>
    /// </summary>
    internal const bool ClusterAmmoOnly = false;

    /// <summary>ON when a stand-alone ammunition draw should place nothing.</summary>
    public static bool SuppressStandaloneAmmo => KotkLootClusters && ClusterAmmoOnly;

    /// <summary>
    /// How far from the gun each box sits, in world units (= metres). The brief's band is 0.3-0.6;
    /// 0.5 puts the two boxes 1.0 m apart — clear of each other, clear of a rifle lying at any
    /// yaw (a ground rifle model is ~0.9 m end to end, so 0.5 m from its centre is just past the
    /// muzzle), and still inside the client's 2 m proximity-panel ball so the [F] panel lists the
    /// gun and both boxes together.
    /// </summary>
    public const float BoxOffsetMetres = 0.5f;

    /// <summary>Round 35's number: the 19:53 ruling's "30 ammo in each", applied to every calibre
    /// unless a whole magazine will not divide into it — see <see cref="RulingBoxes"/>. Only
    /// the <see cref="KotkRetailAmmoBoxes"/>=false world uses it.</summary>
    public const int RulingBoxRounds = 30;

    /// <summary>
    /// <b>ROUND 38 (r38-loot) — THE SWITCH (default ON = the fixed behaviour): a box is ONE
    /// MAGAZINE (or one tube / one cylinder) of its weapon.</b>
    ///
    /// <para>
    /// The user's words, 08-22: "an AR-15 should have two 30-bullet boxes next to the gun, the
    /// shotgun should have two 6-bullet boxes next to it". Round 35 read the earlier "30 ammo in
    /// each" as a constant and shipped 30 for six calibres and 28 for the two 7-round pistols —
    /// so the shotgun lay beside two boxes of THIRTY shells (five tubes each) and the Magnum
    /// beside two boxes of thirty (five cylinders). The shotgun example fixes the reading: 30 is
    /// the AR-15's magazine, 6 is the shotgun's tube, the box IS the magazine. Sources, per row,
    /// are in <see cref="MagazineBoxes"/>.
    /// </para>
    ///
    /// <para>
    /// OFF gives back round 35's 30/28 table exactly (<see cref="RulingBoxes"/>); nothing else —
    /// two boxes per gun, the 0.5 m flanking geometry, the model audit, the "no loose rounds"
    /// rule, the parity grading — is touched by this switch.
    /// </para>
    /// </summary>
    internal const bool KotkRetailAmmoBoxes = true;

    /// <summary>The round-38 switch as a property, for the selftest's branch (a const in an
    /// <c>if</c> is an unreachable-code warning).</summary>
    public static bool RetailBoxesActive => KotkRetailAmmoBoxes;

    /// <summary>
    /// Beyond this tilt an ammunition box is not "upright" any more, it is on its side. 0.9% of
    /// Z2's 166,158 item spawners carry a pitch or roll past this (they are wall and shelf
    /// mounts); at those the box takes the gun's yaw only. The other 99.1% keep the spawner's own
    /// pitch/roll so a box on a ramp lies ON the ramp — "the same surface", per the brief.
    /// </summary>
    private const float UprightLimitRadians = 0.7853982f; // 45 degrees.

    /// <summary>
    /// <b>ROUND 38 — how many rounds are in a box, per calibre: ONE MAGAZINE, and the sources.</b>
    ///
    /// <para>
    /// The magazine is this client's own <c>AMMO_SLOTS[0].CLIP_SIZE</c>
    /// (<see cref="ZoneCombatWeapons.For"/>, the 41,281-byte <c>WeaponDefinitions</c> blob round
    /// 33 ships verbatim) — the client is the thing that loads the magazine, so its number is the
    /// one a box must fill exactly. Every row is cross-checked against what retail evidence
    /// exists, and <c>--selftest-world</c> asserts row-by-row that the box equals the client's
    /// clip, so the table cannot drift from the blob:
    /// </para>
    /// <list type="bullet">
    ///   <item>AR-15 30 / AK-47 30 / shotgun 6 / Magnum 6 / .308 5: the client blob, the
    ///   retail-PS3 spec B4 (AR-15 30, AK-47 30, Magnum 6 — PROVEN; the .308 is 4 there, the
    ///   client says 5 and the client loads it), and the 2016-17 Steam "H1Z1 Battle Royale Guide"
    ///   (steamcommunity.com/sharedfiles/filedetails/?id=633939226: ".223mm, 30-bullets holder",
    ///   "7.62x39mm, 30 bullets holder", "12 Gauge Buckshot Shell, 6 bullets holder", ".44 Magnum
    ///   Round, 6 bullets holder", "0.308mm, 5-bullets holder"). The user's two examples (AR-15
    ///   30, shotgun 6) are exactly these.</item>
    ///   <item>M9 15: the client blob and spec B4 (PROVEN); the Aug-2017 producer's letter calls
    ///   it "the largest magazine size of all of H1Z1's pistols".</item>
    ///   <item>M1911 7: the client blob and spec B4 (PROVEN). The Aug-2017 Combat Update later
    ///   "upgraded [the M1911] with a ten round magazine" (h1z1.com producer's letter, combat
    ///   update test, August 2017) — this client's blob still says 7, so this client is the
    ///   pre-Combat-Update 2017 build and 7 is what it loads.</item>
    ///   <item>R380 7: the client blob only (the spec says "M9 class", the guides say "a small
    ///   clip size").</item>
    /// </list>
    ///
    /// <para>
    /// <b>What retail does NOT say anywhere found (web, the PS3 spec, the footage docs):</b> how
    /// many rounds a GROUND ammunition pickup held. The only retail counts on record are airdrop
    /// crates (the same Steam guide: "AR15 … ammo (30-60)", "shotgun shells (12-24)", "Hunting
    /// Rifle … ammo (12)") — one or two AR-15 magazines, two to four shotgun tubes — which is at
    /// least consistent with "a box is a magazine", and nothing contradicts it. the reference implementation's
    /// captures hold no ground-loot entity at all (round 34 §7.4, re-swept in round 38), and the reference's
    /// TS source rolls 3-15 loose rounds, which the user rejected twice. So the per-weapon box is
    /// the user's rule, pinned to the client's magazine; the round-38 report carries the table.
    /// </para>
    /// </summary>
    private static readonly Dictionary<uint, AmmoBox> MagazineBoxes = new()
    {
        // ammo id           rounds  weapon                    mag  why
        [1429] = new(30, "AR-15", 10, 30, "one full magazine — the user's own example (30)"),
        [2325] = new(30, "AK-47", 2229, 30, "one full magazine (client blob, spec B4, Steam guide)"),
        [1998] = new(15, "M9", 1997, 15, "one full magazine (client blob, spec B4)"),
        [1719] = new(6, "Magnum", 1718, 6, "one full cylinder (client blob, spec B4, Steam guide)"),
        [1511] = new(6, "Riot Shotgun", 1374, 6, "one full tube — the user's own example (6)"),
        [112] = new(5, "Recurve Bow", 1986, 5, "five-arrow retail recipe quantum"),
        [1428] = new(7, "M1911A1", 2, 7, "one full magazine (client blob 7 = pre-Combat-Update 2017)"),
        [1992] = new(7, "R380", 1991, 7, "one full magazine (client blob)"),
    };

    /// <summary>
    /// <b>Round 35's table, kept verbatim behind <see cref="KotkRetailAmmoBoxes"/>=false.</b>
    ///
    /// <para>
    /// The ruling says 30. The brief says: "for the weapons whose magazine/box size differs, use
    /// the retail PS3 spec (<c>docs\retail-ps3\00-SPEC.md</c>) and say what you chose". The rule
    /// applied here is <b>the ruling's 30 rounds wherever a full magazine divides into 30</b>,
    /// which is six of the eight calibres, <b>and the largest whole number of full magazines below
    /// 30 where it does not</b> — because a box that cannot be emptied into whole magazines leaves
    /// an unloadable remainder sitting in the HUD, which is the "odd number of bullets" feel the
    /// ruling is aimed at in the first place.
    /// </para>
    ///
    /// <para>
    /// Magazine sizes are <c>ZoneCombatWeapons.Profiles</c> — this client's own
    /// <c>AMMO_SLOTS[0].CLIP_SIZE</c>, shipped verbatim in round 33's 41,281-byte
    /// <c>WeaponDefinitions</c> blob — cross-checked against the retail spec's B4 table (AR-15 30,
    /// AK-47 30, hunting rifle 4, Magnum 6, M1911 7, M9 15). The two disagree twice and the
    /// CLIENT wins both times, because the client is the thing that has to reload the magazine:
    /// the hunting rifle is 5 here and 4 in the spec, and the R380 is 7 here where the spec only
    /// says "M9 class".
    /// </para>
    /// </summary>
    private static readonly Dictionary<uint, AmmoBox> RulingBoxes = new()
    {
        // ammo id           rounds  weapon                    mag  why
        [1429] = new(30, "AR-15", 10, 30, "the ruling verbatim — one full magazine"),
        [2325] = new(30, "AK-47", 2229, 30, "the ruling verbatim — one full magazine"),
        [1998] = new(30, "M9", 1997, 15, "the ruling's 30 = two full magazines"),
        [1719] = new(30, "Magnum", 1718, 6, "the ruling's 30 = five full cylinders"),
        [1511] = new(30, "Riot Shotgun", 1374, 6, "the ruling's 30 = five full tubes"),
        [112] = new(5, "Recurve Bow", 1986, 5, "retail research: five-arrow bundle"),
        [1428] = new(28, "M1911A1", 2, 7, "28 = four full magazines; 30 leaves 2 unloadable rounds"),
        [1992] = new(28, "R380", 1991, 7, "28 = four full magazines; 30 leaves 2 unloadable rounds"),
    };

    /// <summary>The live table: one magazine per box (round 38) or round 35's 30/28.</summary>
    private static Dictionary<uint, AmmoBox> Boxes => KotkRetailAmmoBoxes ? MagazineBoxes : RulingBoxes;

    /// <summary>One row of <see cref="Boxes"/>.</summary>
    internal readonly record struct AmmoBox(
        int Rounds, string WeaponName, uint WeaponItemId, int Magazine, string Why);

    public static bool Active => KotkLootClusters;

    /// <summary>Is this id one of the eight KOTK ground calibres?</summary>
    public static bool IsAmmo(uint itemDefinitionId) => Boxes.ContainsKey(itemDefinitionId);

    /// <summary>
    /// The stack an ammunition ground entity carries. Every ammunition entity in the world goes
    /// through here, cluster box and lone stack alike, which is the whole of "no single rounds on
    /// the floor". An id outside the eight (there is none on this floor, but the KOTK roster is
    /// data) keeps whatever the table rolled.
    /// </summary>
    public static int BoxRounds(uint ammoItemDefinitionId, int drawnCount) =>
        Boxes.TryGetValue(ammoItemDefinitionId, out AmmoBox box) ? box.Rounds : Math.Max(drawnCount, 1);

    /// <summary>The box size alone, for the assertions and the boot line. 0 = not a ground
    /// calibre.</summary>
    public static int BoxRoundsOf(uint ammoItemDefinitionId) =>
        Boxes.TryGetValue(ammoItemDefinitionId, out AmmoBox box) ? box.Rounds : 0;

    public static IReadOnlyDictionary<uint, AmmoBox> Table => Boxes;

    /// <summary>
    /// Where the two boxes go: <see cref="BoxOffsetMetres"/> either side of the gun, on the axis
    /// PERPENDICULAR to its yaw, so the flanking pair never lands under a rifle lying along it.
    /// Symmetric on purpose — a gun in a doorway or against a wall then has at most one of its two
    /// boxes on the bad side, never both.
    /// </summary>
    public static ((float X, float Y, float Z) A, (float X, float Y, float Z) B) BoxPositions(
        float x, float y, float z, float yaw)
    {
        float ox = -MathF.Sin(yaw) * BoxOffsetMetres;
        float oz = MathF.Cos(yaw) * BoxOffsetMetres;

        return ((x + ox, y, z + oz), (x - ox, y, z - oz));
    }

    /// <summary>
    /// The box's own euler, before <c>EulerToQuaternion</c>. Yaw follows the gun so the three read
    /// as one set (the second box is turned a further 0.35 rad so a pair does not look like one
    /// object mirrored); pitch and roll are the spawner's, so the box lies on whatever the gun is
    /// lying on — unless that is past <see cref="UprightLimitRadians"/>, in which case the box
    /// stands up rather than lying on its side against a wall.
    /// </summary>
    public static float[] BoxEuler(float[]? spawnerRotation, int which)
    {
        float yaw = spawnerRotation is { Length: > 0 } r ? r[0] : 0f;
        float pitch = spawnerRotation is { Length: > 1 } p ? p[1] : 0f;
        float roll = spawnerRotation is { Length: > 2 } b ? b[2] : 0f;

        if (MathF.Abs(pitch) > UprightLimitRadians || MathF.Abs(roll) > UprightLimitRadians)
        {
            pitch = 0f;
            roll = 0f;
        }

        return [yaw + (which == 1 ? 0.35f : 0f), pitch, roll];
    }

    // =============================================================================================
    //  THE AUDIT — what actually ended up on the floor
    // =============================================================================================

    /// <summary>The measurement <c>--selftest-world</c> asserts on and the boot line prints.</summary>
    internal sealed record ClusterAudit(
        int Guns,
        int GunsWithTwoBoxes,
        int ClusterBoxes,
        int LooseAmmoStacks,
        int LooseRoundStacks,
        int WrongCalibre,
        int Overlapping,
        double MeanBoxDistance,
        double MaxBoxDistance,
        Dictionary<uint, int> BoxSizes)
    {
        public bool EveryGunClustered => Guns == GunsWithTwoBoxes;

        public bool NoLooseRounds => LooseRoundStacks == 0;
    }

    /// <summary>
    /// Walks the built world and answers the two questions the ruling asks, GEOMETRICALLY rather
    /// than from bookkeeping: for every gun on the floor, are there exactly two ammunition stacks
    /// of ITS calibre within reach, are they a box each, and is any ammunition stack anywhere a
    /// loose count instead of a box.
    /// </summary>
    public static ClusterAudit Audit(IReadOnlyList<WorldEntity> loot)
    {
        // A cell side of 1 unit; a cluster box is 0.5 away, so the 3x3 block around a gun's cell
        // always contains both of its boxes.
        var grid = new Dictionary<(int, int), List<WorldEntity>>();

        foreach (WorldEntity entity in loot)
        {
            (int, int) cell = ((int)MathF.Floor(entity.X), (int)MathF.Floor(entity.Z));

            if (!grid.TryGetValue(cell, out List<WorldEntity>? bucket))
            {
                bucket = [];
                grid[cell] = bucket;
            }

            bucket.Add(entity);
        }

        int guns = 0;
        int clustered = 0;
        int boxes = 0;
        int loose = 0;
        int looseRounds = 0;
        int wrongCalibre = 0;
        int overlapping = 0;
        double distanceTotal = 0;
        double distanceMax = 0;
        int distanceCount = 0;
        var sizes = new Dictionary<uint, int>();

        foreach (WorldEntity entity in loot)
        {
            if (entity.IsClusterBox)
            {
                boxes++;
            }
            else if (IsAmmo(entity.ItemDefinitionId))
            {
                loose++;
            }

            if (IsAmmo(entity.ItemDefinitionId))
            {
                sizes.TryGetValue(entity.ItemDefinitionId, out int seen);
                sizes[entity.ItemDefinitionId] = seen + 1;

                if (entity.StackCount != BoxRoundsOf(entity.ItemDefinitionId))
                {
                    looseRounds++;
                }
            }

            if (!Kotk2017Loot.IsWeaponItem(entity.ItemDefinitionId)
                || Kotk2017Loot.AmmoFor(entity.ItemDefinitionId) == 0)
            {
                continue;
            }

            guns++;

            uint calibre = Kotk2017Loot.AmmoFor(entity.ItemDefinitionId);
            int mine = 0;

            foreach (WorldEntity other in Near(grid, entity.X, entity.Z))
            {
                if (!other.IsClusterBox || other.ClusterOfGun != entity.CharacterId)
                {
                    continue;
                }

                mine++;

                if (other.ItemDefinitionId != calibre)
                {
                    wrongCalibre++;
                }

                float dx = other.X - entity.X;
                float dz = other.Z - entity.Z;
                double distance = Math.Sqrt((dx * dx) + (dz * dz));

                distanceTotal += distance;
                distanceMax = Math.Max(distanceMax, distance);
                distanceCount++;

                if (distance < 0.05 || Math.Abs(other.Y - entity.Y) > 0.01)
                {
                    overlapping++;
                }
            }

            if (mine == 2)
            {
                clustered++;
            }
        }

        return new ClusterAudit(
            guns,
            clustered,
            boxes,
            loose,
            looseRounds,
            wrongCalibre,
            overlapping,
            distanceCount == 0 ? 0 : distanceTotal / distanceCount,
            distanceMax,
            sizes);
    }

    private static IEnumerable<WorldEntity> Near(
        Dictionary<(int, int), List<WorldEntity>> grid, float x, float z)
    {
        int cx = (int)MathF.Floor(x);
        int cz = (int)MathF.Floor(z);

        for (int dx = -1; dx <= 1; dx++)
        {
            for (int dz = -1; dz <= 1; dz++)
            {
                if (!grid.TryGetValue((cx + dx, cz + dz), out List<WorldEntity>? bucket))
                {
                    continue;
                }

                foreach (WorldEntity entity in bucket)
                {
                    yield return entity;
                }
            }
        }
    }

    // =============================================================================================
    //  BOOT
    // =============================================================================================

    /// <summary>
    /// The boot block. It replaces guesswork about the floor with the measurement, and it names
    /// the ground MODEL each box wears — the round-34 audit of THIS client's own
    /// <c>Models.txt</c>, re-read here rather than re-asserted, because "correct client ground
    /// models" is half of what the brief asks for and a box that renders as a white pill is the
    /// same complaint in a different costume.
    /// </summary>
    public static void PrintBootBlock(IReadOnlyList<WorldEntity> loot)
    {
        if (!Active)
        {
            Console.WriteLine(
                "[KOTK-CLUSTER] OFF (KotkLootClusters=false) — guns and ammunition are drawn "
                    + "independently and ammunition lands in the tables' own 3-to-15 round stacks. "
                    + "That is the floor of the 19:53 click-test, which the user rejected.");
            return;
        }

        ClusterAudit audit = Audit(loot);

        Console.WriteLine(
            $"[KOTK-CLUSTER] ON — KOTK cluster placement (USER RULING b). "
                + $"{audit.GunsWithTwoBoxes:N0} of {audit.Guns:N0} gun(s) on the floor carry TWO "
                + $"ammunition boxes of their own calibre, {BoxOffsetMetres:0.##} m either side "
                + $"(measured mean {audit.MeanBoxDistance:0.###} m, max {audit.MaxBoxDistance:0.###} m, "
                + $"{audit.Overlapping} overlapping or off-surface, {audit.WrongCalibre} wrong "
                + $"calibre). {audit.ClusterBoxes:N0} cluster box(es) + {audit.LooseAmmoStacks:N0} "
                + $"stand-alone box(es) = every ammunition entity in the world, and "
                + $"{audit.LooseRoundStacks} of them is a loose count rather than a box.");

        List<string> rows = [];

        foreach ((uint ammoId, AmmoBox box) in Boxes.OrderByDescending(pair => pair.Value.Rounds)
                     .ThenBy(pair => pair.Key))
        {
            audit.BoxSizes.TryGetValue(ammoId, out int placed);
            rows.Add(
                $"{GameData.NameOf(ammoId)} x{box.Rounds} ({box.WeaponName} mag {box.Magazine}, "
                    + $"{placed:N0} on the floor)");
        }

        Console.WriteLine($"[KOTK-CLUSTER] box sizes: {string.Join("; ", rows)}");

        List<string> models = [];

        foreach (uint ammoId in Boxes.Keys.Order())
        {
            KotkGroundModelAudit? model = Kotk2017GroundSet.GroundModel(ammoId);
            models.Add(
                model is null
                    ? $"{ammoId} NOT AUDITED"
                    : $"{GameData.NameOf(ammoId)} -> model {model.WorldModelId} {model.Asset} "
                        + (model.AssetShipped && model.MissingAssets.Count == 0
                            ? $"({model.AssetRefs} asset ref(s), 0 missing)"
                            : $"⚠ {model.MissingAssets.Count} MISSING"));
        }

        Console.WriteLine($"[KOTK-CLUSTER] ground models, from THIS client's Models.txt: {string.Join("; ", models)}");
    }

    // =============================================================================================
    //  THE RENDERED PLACEMENT LISTING (the "picture" a frame cannot give)
    // =============================================================================================

    /// <summary>
    /// A plan view of the busiest clusters, in text. The 19:53 recording could not name a floor
    /// item (round 34 §7.6: small window, no [F] prompt in shot), so the artefact that shows what
    /// changed is this listing — every entity of a cluster with its id, its stack, its ground
    /// model and its offset from the gun, drawn to scale on a 0.25 m grid.
    /// </summary>
    public static string Render(IReadOnlyList<WorldEntity> loot, int clusters)
    {
        var text = new System.Text.StringBuilder();

        text.AppendLine("KOTK ground-loot cluster placement — rendered from the built world");
        text.AppendLine("==================================================================");
        text.AppendLine();
        text.AppendLine(
            $"switch KotkLootClusters={Active}, KotkRetailAmmoBoxes={RetailBoxesActive}, box offset "
                + $"{BoxOffsetMetres:0.##} m, boxes = "
                + (RetailBoxesActive
                    ? "ONE MAGAZINE each ("
                        + string.Join(
                            ", ",
                            Boxes.OrderByDescending(pair => pair.Value.Rounds)
                                .ThenBy(pair => pair.Key)
                                .Select(pair => $"{pair.Value.WeaponName} {pair.Value.Rounds}"))
                        + ")"
                    : $"ruling box {RulingBoxRounds} rounds (28 for the 7-round pistols)"));
        text.AppendLine();

        List<WorldEntity> guns =
            [.. loot.Where(entity => Kotk2017Loot.IsWeaponItem(entity.ItemDefinitionId))
                .OrderBy(entity => entity.CharacterId)];

        var byGun = new Dictionary<ulong, List<WorldEntity>>();

        foreach (WorldEntity entity in loot)
        {
            if (!entity.IsClusterBox)
            {
                continue;
            }

            if (!byGun.TryGetValue(entity.ClusterOfGun, out List<WorldEntity>? bucket))
            {
                bucket = [];
                byGun[entity.ClusterOfGun] = bucket;
            }

            bucket.Add(entity);
        }

        int shown = 0;
        int stride = Math.Max(1, guns.Count / Math.Max(clusters, 1));

        for (int i = 0; i < guns.Count && shown < clusters; i += stride, shown++)
        {
            WorldEntity gun = guns[i];
            byGun.TryGetValue(gun.CharacterId, out List<WorldEntity>? boxes);
            boxes ??= [];

            text.AppendLine(
                $"--- cluster {shown + 1}: {GameData.NameOf(gun.ItemDefinitionId)} "
                    + $"({gun.ItemDefinitionId}) at ({gun.X:0.##}, {gun.Y:0.##}, {gun.Z:0.##}) "
                    + $"[{ZoneLootParity.TableOf(gun)}]");

            foreach (WorldEntity box in boxes.OrderBy(entity => entity.CharacterId))
            {
                float dx = box.X - gun.X;
                float dz = box.Z - gun.Z;
                float dy = box.Y - gun.Y;

                text.AppendLine(
                    $"      {GameData.NameOf(box.ItemDefinitionId)} ({box.ItemDefinitionId}) "
                        + $"x{box.StackCount}  model {box.ModelId}  offset "
                        + $"({dx:+0.00;-0.00}, {dy:+0.00;-0.00}, {dz:+0.00;-0.00}) = "
                        + $"{MathF.Sqrt((dx * dx) + (dz * dz)):0.###} m");
            }

            text.AppendLine(Plan(gun, boxes));
            text.AppendLine();
        }

        ClusterAudit audit = Audit(loot);

        text.AppendLine("summary");
        text.AppendLine("-------");
        text.AppendLine($"guns on the floor .................. {audit.Guns:N0}");
        text.AppendLine($"guns with exactly two boxes ........ {audit.GunsWithTwoBoxes:N0}");
        text.AppendLine($"cluster boxes ...................... {audit.ClusterBoxes:N0}");
        text.AppendLine($"stand-alone boxes .................. {audit.LooseAmmoStacks:N0}");
        text.AppendLine($"ammunition stacks that are NOT a box {audit.LooseRoundStacks:N0}");
        text.AppendLine($"boxes of the wrong calibre ......... {audit.WrongCalibre:N0}");
        text.AppendLine($"boxes overlapping / off-surface .... {audit.Overlapping:N0}");
        text.AppendLine(
            $"box distance from the gun .......... mean {audit.MeanBoxDistance:0.###} m, "
                + $"max {audit.MaxBoxDistance:0.###} m");

        return text.ToString();
    }

    /// <summary>A 0.25 m-per-cell plan view of one cluster, seen from above.</summary>
    private static string Plan(WorldEntity gun, List<WorldEntity> boxes)
    {
        const int Half = 4;              // +/- 1.0 m
        const float Cell = 0.25f;

        var canvas = new char[(Half * 2) + 1, (Half * 2) + 1];

        for (int r = 0; r <= Half * 2; r++)
        {
            for (int c = 0; c <= Half * 2; c++)
            {
                canvas[r, c] = '.';
            }
        }

        Mark(gun, 'G');

        char label = 'a';

        foreach (WorldEntity box in boxes.OrderBy(entity => entity.CharacterId))
        {
            Mark(box, label++);
        }

        var text = new System.Text.StringBuilder();

        for (int r = 0; r <= Half * 2; r++)
        {
            text.Append("      ");

            for (int c = 0; c <= Half * 2; c++)
            {
                text.Append(canvas[r, c]).Append(' ');
            }

            if (r == Half)
            {
                text.Append("   G = the gun, a/b = its ammunition boxes, one cell = 0.25 m");
            }

            if (r < Half * 2)
            {
                text.AppendLine();
            }
        }

        return text.ToString();

        void Mark(WorldEntity entity, char glyph)
        {
            int c = Half + (int)MathF.Round((entity.X - gun.X) / Cell);
            int r = Half - (int)MathF.Round((entity.Z - gun.Z) / Cell);

            if (r >= 0 && r <= Half * 2 && c >= 0 && c <= Half * 2)
            {
                canvas[r, c] = glyph;
            }
        }
    }
}
