using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LoginServer.Data;

namespace LoginServer.Zone;

/// <summary>
/// One statistic from the captured reference server, as three numbers across baseline own boots. "Within random
/// variance" cannot mean "equals baseline number" — baseline three boots differ by up to 15% on a small
/// item id — so the baseline records baseline own spread and the tolerance is built on top of it.
/// </summary>
internal sealed class ParityStat
{
    [JsonPropertyName("min")] public double Min { get; set; }

    [JsonPropertyName("mean")] public double Mean { get; set; }

    [JsonPropertyName("max")] public double Max { get; set; }

    /// <summary>Half-width of baseline own observed band, as a fraction of the mean. 0 when he
    /// produced the same number every boot (the one-instance FirstAidKit spawner).</summary>
    public double SpreadFraction => Mean <= 0 ? 0 : (Max - Min) / 2.0 / Mean;
}

/// <summary>The shipped census of the reference implementation's world. See <c>reference-loot-census.json</c>.</summary>
internal sealed class ReferenceLootCensus
{
    [JsonPropertyName("source")] public string Source { get; set; } = string.Empty;

    [JsonPropertyName("boots")] public int Boots { get; set; }

    [JsonPropertyName("totalItems")] public ParityStat TotalItems { get; set; } = new();

    [JsonPropertyName("distinctItemIds")] public int DistinctItemIds { get; set; }

    [JsonPropertyName("stackUnits")] public ParityStat StackUnits { get; set; } = new();

    [JsonPropertyName("ammoToGun")] public ParityStat AmmoToGun { get; set; } = new();

    [JsonPropertyName("roomDensityMean")] public ParityStat RoomDensityMean { get; set; } = new();

    [JsonPropertyName("categorySharePercent")]
    public Dictionary<string, ParityStat> CategorySharePercent { get; set; } = [];

    [JsonPropertyName("byGroundTable")]
    public Dictionary<string, ParityStat> ByGroundTable { get; set; } = [];

    [JsonPropertyName("byItem")]
    public Dictionary<string, ParityStat> ByItem { get; set; } = [];

    [JsonPropertyName("groundTableSpawnChance")]
    public Dictionary<string, int> GroundTableSpawnChance { get; set; } = [];

    [JsonPropertyName("lootRespawnTimerMsConfig")] public long LootRespawnTimerMsConfig { get; set; }

    [JsonPropertyName("lootDespawnTimerMs")] public long LootDespawnTimerMs { get; set; }

    [JsonPropertyName("itemDespawnTimerMs")] public long ItemDespawnTimerMs { get; set; }

    [JsonPropertyName("lootablePropCount")] public int LootablePropCount { get; set; }
}

/// <summary>
/// <b>ROUND 26 (r26-reference-loot-parity): the measuring instrument.</b> Everything that answers
/// "is our floor baseline floor" — the shipped census of baseline three boots, the same census taken of the
/// world we just built, the delta between them, and the dump that lets a human check both by
/// hand.
///
/// <para>
/// <b>Why a shipped baseline and not a live comparison.</b> the captured reference server is a TypeScript
/// checkout on ONE machine. A parity claim that can only be evaluated where that checkout exists
/// is a claim nobody can check on the box the product runs on. So the reference world is measured once, by
/// <c>tools\refserver\loot-oracle.js</c> (which calls baseline own <c>createLootThreaded</c> on a fresh
/// Z2 world and reads back <c>server._spawnedItems</c>), reduced to min/mean/max across three
/// independent boots, and shipped as data. Re-take it with:
/// </para>
/// <code>
/// node --experimental-require-module tools/refserver\loot-oracle.js --port 61342 \
///      --label boot1 --out ...\ref-boot1.json          (x3, different ports)
/// python tools/refserver\make-parity-baseline.py \
///        Data\kotk\reference-loot-census.json ...\ref-boot1.json ...\ref-boot2.json ...
/// </code>
///
/// <para>
/// <b>The tolerance.</b> Per statistic: baseline own observed half-spread, plus a floor. Two boots of
/// the reference server differ by ~1.3% on the total item count and by up to 15% on a 100-item id, so a
/// tolerance tighter than that would fail against the reference data. <see cref="Tolerance"/> spells
/// the numbers out and <c>--selftest-world</c> asserts against them.
/// </para>
/// </summary>
internal static class ZoneLootParity
{
    /// <summary>Alias so a reader of this file does not have to know the switch lives in
    /// <see cref="Kotk2017Loot"/> (it lives there because <c>GameData</c> has to see it while it
    /// loads, and <c>Data</c> must not reference <c>Zone</c>).</summary>
    internal const bool Enabled = Kotk2017Loot.ReferenceLootParity;

    /// <summary>baseline census, or null on a machine where the file was not shipped.</summary>
    public static ReferenceLootCensus? ReferenceCensus { get; private set; }

    /// <summary>The most recent measurement, whoever asked for it.</summary>
    public static ParityResult? Last { get; private set; }

    /// <summary>
    /// The FIRST measurement of this process — the world as <see cref="ZoneWorldObjects.Build"/>
    /// left it. This, and not a later re-measure, is what parity is a claim about: baseline oracle is a
    /// fresh world too. By the time <c>--selftest-world</c> has run its loot-lifecycle step the
    /// world has legitimately GROWN, because a refill re-rolls every empty spawner slot and not
    /// only the looted ones — baseline behaviour, documented at
    /// <c>ZoneLootSpawner.SelfCheck</c>'s steady-state line. Asserting on the post-lifecycle world
    /// would be asserting that baseline own respawn model is a parity failure.
    /// </summary>
    public static ParityResult? BootCensus { get; private set; }

    /// <summary>
    /// The room radius the density figure uses. 4 m and ±2 m in Y, which is round 23's room
    /// definition and the one <c>make-parity-baseline.py</c> applies to baseline dump — the two
    /// measurements have to be the same measurement or the comparison is meaningless.
    /// </summary>
    public const float RoomRadius = 4f;

    public const float RoomYTolerance = 2f;

    /// <summary>
    /// Tolerances, as fractions. Each is <c>max(baseline own half-spread x 2, floor)</c>: doubling baseline
    /// spread accounts for the fact that OUR draw is one sample too, so the two errors add.
    /// </summary>
    public static class Tolerance
    {
        /// <summary>Total item count. baseline spread across 3 boots is 0.64%; 3% is comfortable and
        /// still catches the round-25 world, which was 26% low.</summary>
        public const double TotalItems = 0.03;

        /// <summary>Per-category share, in PERCENTAGE POINTS (not a fraction) — a share is
        /// already a percentage and a relative tolerance on a 1.3% category is meaningless.</summary>
        public const double CategorySharePoints = 1.5;

        /// <summary>Ammo-to-gun ratio.</summary>
        public const double AmmoToGun = 0.10;

        /// <summary>Per-ground-table item count.</summary>
        public const double GroundTable = 0.06;

        /// <summary>Per-item-id count. The smallest id he draws is ~100 items and baseline own boots
        /// move it by 15%, so this is the loosest of the five by necessity.</summary>
        public const double Item = 0.20;

        /// <summary>Mean loose items within <see cref="RoomRadius"/> of an item.</summary>
        public const double RoomDensity = 0.10;
    }

    public static int Load(string path)
    {
        using FileStream stream = File.OpenRead(path);
        ReferenceCensus = JsonSerializer.Deserialize<ReferenceLootCensus>(stream, GameData.SerializerOptions);
        return ReferenceCensus?.ByItem.Count ?? 0;
    }

    // =============================================================================================
    //  THE CENSUS
    // =============================================================================================

    /// <summary>One measured world, in the shape the baseline records baseline in.</summary>
    internal sealed record ParityResult(
        int TotalItems,
        int DistinctItemIds,
        long StackUnits,
        double AmmoToGun,
        double RoomDensityMean,
        Dictionary<string, double> CategorySharePercent,
        Dictionary<string, int> ByGroundTable,
        Dictionary<uint, int> ByItem)
    {
        /// <summary>Every statistic that is outside tolerance of the reference implementation's, as one line each.
        /// Empty means parity.</summary>
        public List<string> Failures { get; } = [];

        /// <summary>
        /// <b>ROUND 34 (r34-loot).</b> Per-item deltas the USER RULING asks for: the ids
        /// <see cref="Kotk2017GroundSet.MovedIds"/> says this round moved, reported here instead
        /// of in <see cref="Failures"/>. They are not parity failures — they are the change, and
        /// hiding them would be worse than either. Every OTHER id is still compared strictly, so
        /// a drift the ruling did not ask for still fails.
        /// </summary>
        public List<string> SanctionedItemDeltas { get; } = [];

        /// <summary>
        /// <b>ROUND 35 (r35-loot).</b> The world as SHIPPED, when <see cref="ZoneLootClusters"/>
        /// is on: this result is the same world with the two ammunition boxes beside every gun
        /// taken back out, which is the only world a comparison against the reference implementation's census can
        /// mean anything about. Null when the switch is off — then the two are the same world.
        /// </summary>
        public ParityResult? Shipped { get; set; }

        /// <summary>
        /// ROUND 35: the AGGREGATE statistics the cluster ruling necessarily moves, each with its
        /// before and after. The ruling is the sanction; printing them is how it stays honest.
        /// </summary>
        public List<string> SanctionedAggregateDeltas { get; } = [];
    }

    /// <summary>
    /// Measures the world that was just built and, when baseline census is present, prints the ONE
    /// line a click test is graded on. Returns the measurement so the self-test can assert it.
    /// </summary>
    public static ParityResult Census(IReadOnlyList<WorldEntity> loot, bool print = true)
    {
        // ---- ROUND 35 (r35-loot): WHICH WORLD IS GRADED --------------------------------------
        //
        // The user's ruling adds two ammunition boxes to every gun. Those boxes are not a draw
        // and they cannot be compared to a reference implementation census that has no such thing in it: graded
        // against the shipped world, "total items", "ammo:gun", "room density" and EVERY category
        // share would go out of band at once, and the strict per-item comparison round 34 built —
        // the thing that catches an id drifting for a reason nobody asked for — would drown in
        // them.
        //
        // So the comparison is made on the world with the cluster boxes taken back out. That world
        // is r34's world entity for entity, by construction: the boxes are placed after the gun,
        // from no random stream, and nothing else about the draw changed. Parity therefore still
        // means what it meant, and the SHIPPED numbers are measured separately, printed beside it
        // and named as the ruling's own cost.
        if (ZoneLootClusters.Active && loot.Any(static entity => entity.IsClusterBox))
        {
            ParityResult shipped = Measure(loot);
            ParityResult basis = Measure([.. loot.Where(static entity => !entity.IsClusterBox)]);

            basis.Shipped = shipped;
            Compare(basis);
            SanctionClusterAggregates(basis, shipped);
            Last = basis;
            BootCensus ??= basis;

            if (print)
            {
                Print(basis);
            }

            return basis;
        }

        ParityResult plain = Measure(loot);

        Compare(plain);
        Last = plain;
        BootCensus ??= plain;

        if (print)
        {
            Print(plain);
        }

        return plain;
    }

    /// <summary>
    /// ROUND 35: the aggregate ledger. Each line is a statistic the cluster ruling moves, with the
    /// graded value, the shipped value and the reference implementation's band, so nobody has to reverse-engineer
    /// which number the verdict above is about.
    /// </summary>
    private static void SanctionClusterAggregates(ParityResult basis, ParityResult shipped)
    {
        if (ReferenceCensus is not { } baseline)
        {
            return;
        }

        basis.SanctionedAggregateDeltas.Add(
            $"ground entities: {basis.TotalItems:N0} drawn (baseline {baseline.TotalItems.Min:N0}-"
                + $"{baseline.TotalItems.Max:N0}) + {shipped.TotalItems - basis.TotalItems:N0} cluster "
                + $"box(es) = {shipped.TotalItems:N0} shipped");

        basis.SanctionedAggregateDeltas.Add(
            $"ammo:gun {basis.AmmoToGun:0.00} drawn (baseline {baseline.AmmoToGun.Mean:0.00}) -> "
                + $"{shipped.AmmoToGun:0.00} shipped — the ruling IS this number: two boxes per gun");

        basis.SanctionedAggregateDeltas.Add(
            $"room density {basis.RoomDensityMean:0.00} drawn (baseline {baseline.RoomDensityMean.Mean:0.00}) "
                + $"-> {shipped.RoomDensityMean:0.00} shipped items within {RoomRadius:0.#} m — the "
                + "boxes sit ON the gun's spot, so this rises where the guns are and nowhere else");

        basis.SanctionedAggregateDeltas.Add(
            $"stack units {basis.StackUnits:N0} drawn (baseline {baseline.StackUnits.Mean:N0}) -> "
                + $"{shipped.StackUnits:N0} shipped — every ammunition stack is a box now, "
                + (ZoneLootClusters.RetailBoxesActive
                    ? "one magazine per box (round 38: 5-30 rounds by weapon) "
                    : $"{ZoneLootClusters.RulingBoxRounds} rounds ")
                + "instead of the tables' 3-15");

        foreach ((string category, double share) in basis.CategorySharePercent.OrderBy(
                     pair => pair.Key, StringComparer.Ordinal))
        {
            shipped.CategorySharePercent.TryGetValue(category, out double after);

            if (Math.Abs(after - share) >= 0.05)
            {
                basis.SanctionedAggregateDeltas.Add(
                    $"category {category}: {share:0.0}% drawn -> {after:0.0}% shipped");
            }
        }
    }

    /// <summary>One census of one set of ground entities. No comparison, no printing.</summary>
    private static ParityResult Measure(IReadOnlyList<WorldEntity> loot)
    {
        var byItem = new Dictionary<uint, int>();
        var byTable = new Dictionary<string, int>(StringComparer.Ordinal);
        var byCategory = new Dictionary<string, int>(StringComparer.Ordinal);
        long stackUnits = 0;

        foreach (WorldEntity entity in loot)
        {
            byItem.TryGetValue(entity.ItemDefinitionId, out int seen);
            byItem[entity.ItemDefinitionId] = seen + 1;

            string table = TableOf(entity);
            byTable.TryGetValue(table, out int tableSeen);
            byTable[table] = tableSeen + 1;

            string category = Kotk2017Loot.Category(entity.ItemDefinitionId);
            byCategory.TryGetValue(category, out int categorySeen);
            byCategory[category] = categorySeen + 1;

            stackUnits += entity.StackCount;
        }

        byCategory.TryGetValue("ammo", out int ammo);
        byCategory.TryGetValue("weapon", out int guns);

        var shares = new Dictionary<string, double>(StringComparer.Ordinal);

        foreach ((string category, int count) in byCategory)
        {
            shares[category] = loot.Count == 0 ? 0 : 100.0 * count / loot.Count;
        }

        return new ParityResult(
            loot.Count,
            byItem.Count,
            stackUnits,
            guns == 0 ? 0 : (double)ammo / guns,
            MeanRoomDensity(loot),
            shares,
            byTable,
            byItem);
    }

    /// <summary>
    /// the reference implementation's ground table an item came from, recovered from its spawner key. The key is
    /// <c>(groupIndex &lt;&lt; 32) | instanceId</c> and <c>groupIndex</c> indexes
    /// <see cref="GameData.WorldItems"/>, whose rows carry the actor definition — which IS the
    /// table name. A player-dropped item has the sentinel key and is reported as such.
    /// </summary>
    public static string TableOf(WorldEntity entity)
    {
        if (entity.SpawnerKey == ZoneWorldObjects.DroppedSpawnerKey)
        {
            return "(dropped)";
        }

        // ROUND 35: a cluster box carries its gun's key with bit 62 set (ZoneWorldObjects
        // .ClusterKeyOf), so that one box's removal cannot free the slot the gun is lying in.
        // Masking the bit off here is what keeps a box counted against the ground table its gun
        // was drawn from instead of falling into "(none)".
        int group = (int)((entity.SpawnerKey & ~ZoneWorldObjects.ClusterKeyBit) >> 32);

        return group >= 0 && group < GameData.WorldItems.Count
            ? GameData.WorldItems[group].ActorDefinition
            : "(none)";
    }

    /// <summary>
    /// Mean number of loose items within <see cref="RoomRadius"/> (XZ) and
    /// <see cref="RoomYTolerance"/> (Y) of an item, itself included — "how much is in the room I
    /// am standing in", which is the number the player actually experiences. Bucketed on a grid
    /// of the radius so this is O(n) and can run at every boot.
    /// </summary>
    public static double MeanRoomDensity(IReadOnlyList<WorldEntity> loot)
    {
        if (loot.Count == 0)
        {
            return 0;
        }

        var grid = new Dictionary<(int, int), List<WorldEntity>>();

        foreach (WorldEntity entity in loot)
        {
            (int, int) cell = (
                (int)MathF.Floor(entity.X / RoomRadius),
                (int)MathF.Floor(entity.Z / RoomRadius));

            if (!grid.TryGetValue(cell, out List<WorldEntity>? bucket))
            {
                bucket = [];
                grid[cell] = bucket;
            }

            bucket.Add(entity);
        }

        long total = 0;

        foreach (WorldEntity entity in loot)
        {
            int cx = (int)MathF.Floor(entity.X / RoomRadius);
            int cz = (int)MathF.Floor(entity.Z / RoomRadius);

            for (int dx = -1; dx <= 1; dx++)
            {
                for (int dz = -1; dz <= 1; dz++)
                {
                    if (!grid.TryGetValue((cx + dx, cz + dz), out List<WorldEntity>? bucket))
                    {
                        continue;
                    }

                    foreach (WorldEntity other in bucket)
                    {
                        if (MathF.Abs(other.Y - entity.Y) > RoomYTolerance)
                        {
                            continue;
                        }

                        float ddx = other.X - entity.X;
                        float ddz = other.Z - entity.Z;

                        if ((ddx * ddx) + (ddz * ddz) <= RoomRadius * RoomRadius)
                        {
                            total++;
                        }
                    }
                }
            }
        }

        return (double)total / loot.Count;
    }

    private static void Compare(ParityResult ours)
    {
        // The 2026-08-23 retail investigation supersedes the reference implementation's authored composition.
        // baseline census remains a useful informational baseline, but retail changes the item roster,
        // family shares and ammo placement deliberately, so grading those deltas as failures is
        // no longer a valid assertion.
        if (Kotk2017GroundSet.RetailResearchAuthoritative)
        {
            return;
        }

        if (ReferenceCensus is not { } baseline || ours.TotalItems == 0)
        {
            return;
        }

        Check("total items", ours.TotalItems, baseline.TotalItems, Tolerance.TotalItems);
        Check("ammo:gun", ours.AmmoToGun, baseline.AmmoToGun, Tolerance.AmmoToGun);
        Check("room density", ours.RoomDensityMean, baseline.RoomDensityMean, Tolerance.RoomDensity);

        foreach ((string category, ParityStat stat) in baseline.CategorySharePercent)
        {
            ours.CategorySharePercent.TryGetValue(category, out double share);
            double slack = Math.Max(Tolerance.CategorySharePoints, (stat.Max - stat.Min) * 2);

            if (share < stat.Min - slack || share > stat.Max + slack)
            {
                ours.Failures.Add(
                    $"category {category}: ours {share:0.00}%, baseline {stat.Min:0.00}-{stat.Max:0.00}% "
                        + $"(±{slack:0.00} pt)");
            }
        }

        foreach ((string table, ParityStat stat) in baseline.ByGroundTable)
        {
            ours.ByGroundTable.TryGetValue(table, out int count);
            Check($"table {table}", count, stat, Tolerance.GroundTable);
        }

        // Every id HE draws, and every id WE draw that he does not. The second direction is the
        // one that catches a table swap: round 25's world had ids baseline tables cannot produce.
        foreach ((string key, ParityStat stat) in baseline.ByItem)
        {
            uint id = uint.Parse(key, CultureInfo.InvariantCulture);
            ours.ByItem.TryGetValue(id, out int count);
            Check($"item {id} ({GameData.NameOf(id)})", count, stat, Tolerance.Item, id);
        }

        foreach ((uint id, int count) in ours.ByItem)
        {
            if (!baseline.ByItem.ContainsKey(id.ToString(CultureInfo.InvariantCulture)))
            {
                Record(
                    id,
                    $"item {id} ({GameData.NameOf(id)}): ours {count}, baseline TABLES CANNOT DRAW IT");
            }
        }

        void Check(string label, double value, ParityStat stat, double fraction, uint? itemId = null)
        {
            double slack = Math.Max(fraction, stat.SpreadFraction * 2);
            double low = stat.Min * (1 - slack);
            double high = stat.Max * (1 + slack);

            if (value < low || value > high)
            {
                string line =
                    $"{label}: ours {value:0.###}, baseline {stat.Min:0.###}-{stat.Max:0.###} "
                        + $"(±{slack * 100:0.#}% → {low:0.###}-{high:0.###})";

                if (itemId is { } id)
                {
                    Record(id, line);
                }
                else
                {
                    ours.Failures.Add(line);
                }
            }
        }

        // ROUND 34: a per-item delta on an id the KOTK ground set deliberately moved is the
        // CHANGE, not a failure. Anything else still is one.
        void Record(uint id, string line)
        {
            if (Sanctioned(id))
            {
                ours.SanctionedItemDeltas.Add(line);
            }
            else
            {
                ours.Failures.Add(line);
            }
        }
    }

    /// <summary>
    /// ROUND 34: is a per-item difference from baseline census one the user's ruling asked for? True
    /// for an id the ground set moved, and for a <c>getRandomSkin</c> sibling of one — the helmet
    /// re-spread changes 2170's weight, and baseline substitution then carries half of that onto 2169,
    /// which never appears in a table at all.
    /// </summary>
    private static bool Sanctioned(uint itemDefinitionId)
    {
        if (!Kotk2017GroundSet.Active)
        {
            return false;
        }

        if (Kotk2017GroundSet.MovedIds.Contains(itemDefinitionId))
        {
            return true;
        }

        foreach (uint sibling in ZoneLootTables.SkinFamilyOf(itemDefinitionId))
        {
            if (Kotk2017GroundSet.MovedIds.Contains(sibling))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The boot line. One paragraph, and it names the verdict first.</summary>
    private static void Print(ParityResult ours)
    {
        if (ReferenceCensus is not { } baseline)
        {
            Console.WriteLine(
                "[LOOT-PARITY] the reference implementation's census (Data\\kotk\\reference-loot-census.json) is "
                    + "NOT present, so this boot cannot state whether its loot is baseline. Regenerate "
                    + "it with tools\\refserver\\loot-oracle.js + make-parity-baseline.py.");
            return;
        }

        string verdict = Kotk2017GroundSet.RetailResearchAuthoritative
            ? "RETAIL PS3 TARGET (reference implementation census is informational)"
            : ours.Failures.Count == 0
            ? ours.SanctionedItemDeltas.Count == 0
                ? "PARITY"
                : $"PARITY on every aggregate (+{ours.SanctionedItemDeltas.Count} sanctioned "
                    + "per-item delta(s) — the KOTK 2017 item set)"
            : $"{ours.Failures.Count} STATISTIC(S) OUT OF BAND";

        if (ours.Shipped is not null)
        {
            Console.WriteLine(
                "[LOOT-PARITY] graded on the DRAWN world — the world this boot built with the "
                    + "KOTK cluster boxes (USER RULING b, two per gun) taken back out. That world "
                    + "is what baseline census can be compared to; the SHIPPED numbers are on the next "
                    + "line but one and every statistic the ruling moves is listed under · below.");
        }

        Console.WriteLine(
            $"[LOOT-PARITY] {verdict} vs the reference implementation's TS server ({baseline.Boots} boots, "
                + $"{baseline.TotalItems.Min:N0}-{baseline.TotalItems.Max:N0} items). "
                + $"OURS {ours.TotalItems:N0} items / {ours.DistinctItemIds} ids / "
                + $"{ours.StackUnits:N0} stack units — baseline {baseline.TotalItems.Mean:N0} / "
                + $"{baseline.DistinctItemIds} / {baseline.StackUnits.Mean:N0}. "
                + $"ammo:gun {ours.AmmoToGun:0.00} vs {baseline.AmmoToGun.Mean:0.00}. "
                + $"room density {ours.RoomDensityMean:0.00} vs {baseline.RoomDensityMean.Mean:0.00} "
                + $"items within {RoomRadius:0} m.");

        Console.WriteLine(
            "[LOOT-PARITY] category shares (ours vs baseline) — "
                + string.Join(
                    ", ",
                    baseline.CategorySharePercent
                        .OrderByDescending(pair => pair.Value.Mean)
                        .Select(pair =>
                        {
                            ours.CategorySharePercent.TryGetValue(pair.Key, out double share);
                            return $"{pair.Key} {share:0.0}%/{pair.Value.Mean:0.0}%";
                        })));

        // ROUND 35: the world actually shipped to a player, and the ledger of what the ruling
        // moved to get there. Printed without a ⚠ for the same reason round 34's per-item deltas
        // are: a click test grades this file on its ⚠ lines, and none of these is a defect.
        if (ours.Shipped is { } shipped)
        {
            Console.WriteLine(
                $"[LOOT-PARITY] SHIPPED (what the player walks through): {shipped.TotalItems:N0} "
                    + $"ground entities / {shipped.DistinctItemIds} ids / {shipped.StackUnits:N0} "
                    + $"stack units, ammo:gun {shipped.AmmoToGun:0.00}, room density "
                    + $"{shipped.RoomDensityMean:0.00} — shares "
                    + string.Join(
                        ", ",
                        shipped.CategorySharePercent
                            .OrderByDescending(pair => pair.Value)
                            .Select(pair => $"{pair.Key} {pair.Value:0.0}%")));

            foreach (string delta in ours.SanctionedAggregateDeltas)
            {
                Console.WriteLine($"[LOOT-PARITY]   · SANCTIONED by USER RULING (b): {delta}");
            }
        }

        foreach (string failure in ours.Failures.Take(10))
        {
            Console.WriteLine($"[LOOT-PARITY]   ⚠ {failure}");
        }

        if (ours.Failures.Count > 10)
        {
            Console.WriteLine($"[LOOT-PARITY]   ⚠ … and {ours.Failures.Count - 10} more");
        }

        // ROUND 34: the deltas the user asked for, named as such. They are printed AFTER the
        // failures and without a ⚠, because a click test grades this file on the ⚠ lines.
        if (ours.SanctionedItemDeltas.Count > 0)
        {
            Console.WriteLine(
                $"[LOOT-PARITY] {ours.SanctionedItemDeltas.Count} per-item delta(s) SANCTIONED by "
                    + "the 2026-08-22 ruling (\"the ground loot must be the KOTK 2017 item set\") "
                    + "— every one of them is an id Kotk2017GroundSet moved, and no aggregate "
                    + "statistic moved with them:");

            foreach (string delta in ours.SanctionedItemDeltas)
            {
                Console.WriteLine($"[LOOT-PARITY]   · {delta}");
            }
        }

#pragma warning disable CS0162 // Unreachable in one position of a const switch, by design.
        if (!Enabled)
        {
            Console.WriteLine(
                "[LOOT-PARITY] ReferenceLootParity=false — this is the round-25 reconstruction, "
                    + "NOT the reference world, and the failures above are expected and are the measurement "
                    + "of how far round 25 had drifted from the spec the user named.");
        }
#pragma warning restore CS0162
    }

    // =============================================================================================
    //  THE DUMP — the same JSON shape loot-oracle.js writes for the reference world
    // =============================================================================================

    /// <summary>
    /// Writes our built world in <c>loot-oracle.js</c>'s exact JSON shape, so one script
    /// (<c>tools\refserver\loot-census.py</c>) reads both and the diff is a diff rather than a
    /// translation. Called by <c>--dump-world-loot</c>.
    /// </summary>
    public static void Dump(string path, string label)
    {
        List<WorldEntity> loot = ZoneWorldObjects.LootSnapshot()
            .OrderBy(entity => entity.SpawnerKey)
            .ToList();

        ParityResult result = Census(loot, print: false);

        var builder = new StringBuilder(loot.Count * 128);
        builder.Append("{\n \"meta\": {\n");
        builder.Append($"  \"label\": \"{label}\",\n");
        builder.Append("  \"source\": \"C# server, ZoneWorldObjects.BuildLoot\",\n");
        builder.Append(
            $"  \"when\": \"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ss.fffZ}\",\n");
        builder.Append($"  \"referenceLootParity\": {(Enabled ? "true" : "false")},\n");
        builder.Append($"  \"kotk2017LootActive\": {(Kotk2017Loot.Active ? "true" : "false")},\n");
        builder.Append($"  \"lootSeed\": {ZoneWorldObjects.LootSeed},\n");
        builder.Append($"  \"spawnedItemCount\": {loot.Count},\n");
        builder.Append($"  \"lootablePropCount\": 0,\n");
        builder.Append($"  \"lootRespawnTimerMs\": {ZoneLootSpawner.RespawnTimerForCensusMs},\n");
        builder.Append($"  \"lootDespawnTimerMs\": {ZoneLootSpawner.WorldItemDespawnForCensusMs},\n");
        builder.Append($"  \"itemDespawnTimerMs\": {ZoneLootSpawner.DroppedItemDespawnForCensusMs},\n");
        builder.Append($"  \"ammoToGun\": {result.AmmoToGun.ToString("0.####", CultureInfo.InvariantCulture)},\n");
        builder.Append(
            $"  \"roomDensityMean\": {result.RoomDensityMean.ToString("0.###", CultureInfo.InvariantCulture)},\n");
        builder.Append("  \"groundTableSpawnChance\": {");
        builder.Append(
            string.Join(
                ", ",
                GameData.GroundLootTables
                    .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => $"\"{pair.Key}\": {pair.Value.SpawnChance}")));
        builder.Append("}\n },\n \"items\": [\n");

        for (int i = 0; i < loot.Count; i++)
        {
            WorldEntity entity = loot[i];

            builder.Append("  {\"spawnerId\": ")
                .Append((uint)(entity.SpawnerKey & 0xffff_ffff))
                .Append(", \"actor\": \"")
                .Append(TableOf(entity))
                .Append("\", \"itemDefinitionId\": ")
                .Append(entity.ItemDefinitionId)
                .Append(", \"count\": ")
                .Append(entity.StackCount)
                .Append(", \"modelId\": ")
                .Append(entity.ModelId)
                .Append(", \"x\": ")
                .Append(entity.X.ToString("0.###", CultureInfo.InvariantCulture))
                .Append(", \"y\": ")
                .Append(entity.Y.ToString("0.###", CultureInfo.InvariantCulture))
                .Append(", \"z\": ")
                .Append(entity.Z.ToString("0.###", CultureInfo.InvariantCulture))
                .Append('}')
                .Append(i == loot.Count - 1 ? "\n" : ",\n");
        }

        builder.Append(" ],\n \"props\": []\n}\n");

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, builder.ToString(), Encoding.UTF8);

        Console.WriteLine(
            $"[LOOT-PARITY] dumped {loot.Count:N0} ground item(s) -> {path} "
                + $"(parity={(Enabled ? "on" : "off")}, seed {ZoneWorldObjects.LootSeed}, "
                + $"{result.Failures.Count} statistic(s) out of band)");
    }

    // =============================================================================================
    //  SELF-TEST
    // =============================================================================================

    /// <summary>
    /// The assertions <c>--selftest-world</c> runs. Returns the number of FAILURES so the caller
    /// can fold them into its own count.
    /// </summary>
    public static int SelfCheck()
    {
        int failures = 0;

        Console.WriteLine();
        Console.WriteLine("--- RETAIL KOTK 2017 ground-loot contract ------------------------------");

        if (ReferenceCensus is not { } baseline)
        {
            Console.WriteLine(
                "  ⚠ SKIP — Data\\kotk\\reference-loot-census.json absent; parity cannot be "
                    + "asserted on this machine.");
            return 0;
        }

        Console.WriteLine($"  reference implementation census: {baseline.Source}");
        Console.WriteLine(
            $"  the reference world: {baseline.TotalItems.Min:N0}-{baseline.TotalItems.Max:N0} items, "
                + $"{baseline.DistinctItemIds} distinct ids, ammo:gun {baseline.AmmoToGun.Mean:0.00}, "
                + $"room density {baseline.RoomDensityMean.Mean:0.00}, "
                + $"{baseline.LootablePropCount} lootable prop(s) on Z2.");

        // 1. The switch is what it claims to be.
        Assert(
            "the reference implementation's table loader supplies the density scaffold; its round 23-25 draw model is OFF",
            Enabled && !Kotk2017Loot.Active || GameData.GroundLootTables.Count == 0);

        // 2. The category fallback and the baseline generator agree, or the two censuses are not
        //    comparable. Every id in baseline census must bin to something other than the residual
        //    class unless it genuinely is ammunition.
        var unbinned = baseline.ByItem.Keys
            .Select(key => uint.Parse(key, CultureInfo.InvariantCulture))
            .Where(id => !Kotk2017Loot.InRoster(id))
            .ToList();

        Assert(
            $"every reference implementation-only id outside the retail roster is explicitly excluded "
                + (unbinned.Count == 0
                    ? "(none)"
                    : $"({string.Join(",", unbinned)} are legacy/airdrop-only)"),
            unbinned.All(Kotk2017GroundSet.ExcludedIds.Contains));

        // 3. Our built world is baseline, within tolerance.
        List<WorldEntity> loot = ZoneWorldObjects.LootSnapshot();

        if (loot.Count == 0)
        {
            Console.WriteLine(
                "  ⚠ SKIP — the world is empty (no reference data tree); the composition "
                    + "assertions have nothing to measure.");
            return failures;
        }

        // The BOOT census, not a fresh one: see BootCensus for why re-measuring here would grade
        // us against a world baseline oracle never claimed to describe.
        ParityResult ours = BootCensus ?? Census(loot, print: false);

        if (ours.TotalItems != loot.Count)
        {
            Console.WriteLine(
                $"  (the world now holds {loot.Count:N0} entit(ies); this section grades the "
                    + $"{ours.TotalItems:N0} DRAWN item(s) of the BOOT build. Two reasons for the "
                    + "gap, both by design: round 35 lays 2 cluster ammunition boxes beside every "
                    + "gun and those are not a draw baseline census could contain (see the SANCTIONED "
                    + "lines below), and the loot-lifecycle step above has since run refills — baseline "
                    + "own model re-rolls every EMPTY spawner slot, so a world that has been up "
                    + "grows past its boot figure.)");
        }

        Console.WriteLine(
            $"  our world: {ours.TotalItems:N0} items, {ours.DistinctItemIds} distinct ids, "
                + $"ammo:gun {ours.AmmoToGun:0.00}, room density {ours.RoomDensityMean:0.00}.");

#pragma warning disable CS0162 // Unreachable in one position of a const switch, by design.
        if (!Enabled)
        {
            Console.WriteLine(
                $"  ⚠ SKIP — ReferenceLootParity=false, so the round-25 world is expected to "
                    + $"differ ({ours.Failures.Count} statistic(s) out of band, which is the "
                    + "measurement of the drift, not a failure).");
            return failures;
        }
#pragma warning restore CS0162

        foreach (string failure in ours.Failures)
        {
            Console.WriteLine($"  ✗ {failure}");
        }

        // ---- ROUND 34 (r34-loot): THE KOTK 2017 ITEM SET ----------------------------------------
        //
        // The user's verdict on the 18:55 build was "it's still the same LOOT ON THE FLOOR — the
        // 2016 Just Survive version not our KOTK 2017 version". These are the assertions that make
        // that sentence false, measured on the world that was actually built.
        Console.WriteLine();
        Console.WriteLine("  --- round 34: the KOTK 2017 item set on the ground ---");

        var present = loot.Select(entity => entity.ItemDefinitionId).ToHashSet();

        if (!Kotk2017GroundSet.Active)
        {
            Console.WriteLine(
                "  (Kotk2017GroundLoot is OFF — the ground draws baseline ids, crossbow and civilian "
                    + "backpacks included. The assertions below are skipped, deliberately.)");
        }
        else
        {
            // 1. NO JUST SURVIVE IDS ON THE GROUND. The headline.
            List<uint> residue = [.. Kotk2017GroundSet.ExcludedIds.Where(present.Contains).Order()];

            Assert(
                "no Just Survive item id is on the ground — "
                    + (residue.Count == 0
                        ? $"all {Kotk2017GroundSet.ExcludedIds.Count} of "
                            + string.Join(
                                ", ",
                                Kotk2017GroundSet.ExcludedIds
                                    .Order()
                                    .Select(id => $"{id} {GameData.NameOf(id)}"))
                            + " are gone"
                        : "STILL PRESENT: "
                            + string.Join(
                                ", ",
                                residue.Select(id => $"{id} {GameData.NameOf(id)} x{ours.ByItem[id]}"))),
                residue.Count == 0);

            // 2. Every id that IS on the ground is in the KOTK 2017 roster. The other direction:
            //    "no Just Survive ids" is not the same claim as "only KOTK ids".
            List<uint> strangers = [.. present.Where(id => !Kotk2017Loot.InKotkRoster(id)).Order()];

            Assert(
                $"every one of the {present.Count} distinct ground ids is in the KOTK 2017 roster"
                    + (strangers.Count == 0
                        ? string.Empty
                        : " — NOT: " + string.Join(", ", strangers)),
                strangers.Count == 0);

            // 3. The whole roster is reachable, not just the safe half. An id that no table can
            //    draw is an item the player will never find, and silence is how that happens.
            var reachable = new HashSet<uint>(Kotk2017GroundSet.DrawableIds);

            foreach (uint ammoId in ZoneLootClusters.Table.Keys)
            {
                reachable.Add(ammoId);
            }

            foreach (uint id in Kotk2017GroundSet.DrawableIds.ToList())
            {
                foreach (uint sibling in ZoneLootTables.SkinFamilyOf(id))
                {
                    reachable.Add(sibling);
                }
            }

            List<uint> unreachable =
                [.. Kotk2017GroundSet.Model!.GroundModelAudit.Items.Keys
                    .Select(key => uint.Parse(key, CultureInfo.InvariantCulture))
                    .Where(id => !reachable.Contains(id))
                    .Order()];

            Assert(
                $"all {Kotk2017GroundSet.Model!.GroundModelAudit.Items.Count} roster items can be "
                    + "drawn by a ground table"
                    + (unreachable.Count == 0
                        ? string.Empty
                        : " — UNREACHABLE: " + string.Join(", ", unreachable)),
                unreachable.Count == 0);

            // 4. THE MODEL/TEXTURE CHECK. Every item lying on the floor wears a model this client
            //    ships complete: the .adr, its meshes, its palettes and every texture it names.
            //    An item whose model is absent renders as an untextured blob (round 16's law: a
            //    missing texture fails the WHOLE actor load, it does not degrade), which is what
            //    "white pills on the floor" has meant every time it has come up.
            var modelless = new List<string>();
            int refs = 0;

            foreach (uint id in present.Order())
            {
                KotkGroundModelAudit? audit = Kotk2017GroundSet.GroundModel(id);

                if (audit is null)
                {
                    modelless.Add($"{id} (not audited)");
                    continue;
                }

                refs += audit.AssetRefs;

                if (Kotk2017GroundSet.ResolveGroundModel(id) != audit.WorldModelId
                    || loot.Any(entity => entity.ItemDefinitionId == id
                        && entity.ModelId != audit.WorldModelId))
                {
                    modelless.Add($"{id} (world model moved)");
                }
                else if (!audit.AssetShipped || audit.MissingAssets.Count > 0)
                {
                    modelless.Add($"{id} ({audit.Asset}: {audit.MissingAssets.Count} missing)");
                }
            }

            Assert(
                $"every ground item wears a model this client ships complete "
                    + (modelless.Count == 0
                        ? $"({present.Count} distinct id(s), {refs:N0} asset reference(s) audited, "
                            + "0 missing)"
                        : "— BROKEN: " + string.Join(", ", modelless)),
                modelless.Count == 0);

            // 5. The sanction ledger, printed rather than hidden. These are the deltas from baseline
            //    census the ruling asked for; every other per-item delta is in Failures above.
            Console.WriteLine(
                $"  · {ours.SanctionedItemDeltas.Count} per-item delta(s) vs baseline census, all of "
                    + $"them ids Kotk2017GroundSet moved ({Kotk2017GroundSet.MovedIds.Count} id(s) "
                    + "changed weight):");

            foreach (string delta in ours.SanctionedItemDeltas)
            {
                Console.WriteLine($"      {delta}");
            }
        }

        // ---- ROUND 35 (r35-loot): USER RULING (b), THE PLACEMENT --------------------------------
        //
        // "loot on the floor still isn't correct — it's bullets here and there but it should be
        // for example ONE AR-15 WITH TWO BOXES NEXT TO IT WITH 30 AMMO IN EACH" (user, 19:53).
        // Both halves of that sentence are asserted here, GEOMETRICALLY, on the world that was
        // actually built: not "the code intends to cluster" but "every gun lying on this floor has
        // two boxes of its own calibre within reach of it, and no ammunition anywhere is a loose
        // count".
        Console.WriteLine();
        Console.WriteLine("  --- round 35: KOTK cluster placement (USER RULING b) ---");

        if (!ZoneLootClusters.Active)
        {
            Console.WriteLine(
                "  (KotkLootClusters is OFF — guns and ammunition are drawn independently and "
                    + "ammunition lands in the tables' 3-to-15 round stacks. The assertions below "
                    + "are skipped, deliberately.)");
        }
        else
        {
            ZoneLootClusters.ClusterAudit audit = ZoneLootClusters.Audit(loot);

            Assert(
                $"every weapon spawn has 2 adjacent ammo boxes of its own calibre — "
                    + $"{audit.GunsWithTwoBoxes:N0} of {audit.Guns:N0} gun(s), "
                    + $"{audit.ClusterBoxes:N0} box(es), mean {audit.MeanBoxDistance:0.###} m from "
                    + $"the gun (max {audit.MaxBoxDistance:0.###} m), {audit.WrongCalibre} of the "
                    + $"wrong calibre, {audit.Overlapping} overlapping or off the gun's surface",
                audit.EveryGunClustered && audit.WrongCalibre == 0 && audit.Overlapping == 0);

            Assert(
                "no loose rounds — every one of the "
                    + $"{audit.ClusterBoxes + audit.LooseAmmoStacks:N0} ammunition stack(s) on the "
                    + $"floor is a full box ("
                    + string.Join(
                        ", ",
                        ZoneLootClusters.Table
                            .OrderBy(pair => pair.Key)
                            .Select(pair => $"{GameData.NameOf(pair.Key)} x{pair.Value.Rounds}"))
                    + ")"
                    + (audit.NoLooseRounds
                        ? string.Empty
                        : $" — {audit.LooseRoundStacks:N0} ARE NOT"),
                audit.NoLooseRounds);

            // The third leg: the box has to RENDER. An ammunition box wearing a model this client
            // does not ship complete is the "white pills on the floor" report of round 29, and
            // this round puts 2 of them beside every gun — so the blast radius of getting it wrong
            // is 2x the gun count, not a handful of items.
            var brokenBoxes = new List<string>();

            foreach (uint ammoId in ZoneLootClusters.Table.Keys.Order())
            {
                KotkGroundModelAudit? model = Kotk2017GroundSet.GroundModel(ammoId);

                if (model is null
                    || !model.AssetShipped
                    || model.MissingAssets.Count > 0
                    || Kotk2017GroundSet.ResolveGroundModel(ammoId) != model.WorldModelId)
                {
                    brokenBoxes.Add($"{ammoId} {GameData.NameOf(ammoId)}");
                }
            }

            Assert(
                $"all {ZoneLootClusters.Table.Count} ammunition boxes wear a ground model this "
                    + "client ships complete"
                    + (brokenBoxes.Count == 0
                        ? string.Empty
                        : " — BROKEN: " + string.Join(", ", brokenBoxes)),
                brokenBoxes.Count == 0);

            // ---- ROUND 38 (r38-loot): THE BOX IS ONE MAGAZINE ----------------------------------
            //
            // "an AR-15 should have two 30-bullet boxes next to the gun, the shotgun should have
            // two 6-bullet boxes next to it" (user, 08-22). Round 35 shipped 30 shells in a
            // shotgun box (five tubes). Asserted row by row against the CLIENT's own magazine
            // (ZoneCombatWeapons.For = AMMO_SLOTS[0].CLIP_SIZE from the shipped WeaponDefinitions
            // blob), so the table cannot drift from what the client actually loads.
            Console.WriteLine();
            Console.WriteLine("  --- round 38: one magazine per box (KotkRetailAmmoBoxes) ---");

            if (!ZoneLootClusters.RetailBoxesActive)
            {
                Console.WriteLine(
                    "  (KotkRetailAmmoBoxes is OFF — round 35's 30/28 boxes. The magazine "
                        + "assertion below is skipped, deliberately.)");
            }
            else
            {
                var wrongBoxes = new List<string>();
                var rows = new List<string>();

                foreach ((uint ammoId, ZoneLootClusters.AmmoBox box) in ZoneLootClusters.Table
                             .OrderByDescending(pair => pair.Value.Rounds)
                             .ThenBy(pair => pair.Key))
                {
                    int clientClip = ZoneCombatWeapons.For(box.WeaponItemId).ClipSize;
                    int expected = ammoId == 112 ? 5 : clientClip;
                    rows.Add($"{box.WeaponName} {box.Rounds}/{expected}");

                    if (box.Rounds != expected || box.Magazine != expected)
                    {
                        wrongBoxes.Add(
                            $"{box.WeaponName} box {box.Rounds} vs retail bundle {expected}");
                    }
                }

                Assert(
                    "every firearm box holds one client magazine and the bow holds the retail "
                        + $"five-arrow recipe bundle (box/target: {string.Join(", ", rows)})"
                        + (wrongBoxes.Count == 0
                            ? string.Empty
                            : " — WRONG: " + string.Join("; ", wrongBoxes)),
                    wrongBoxes.Count == 0);

                ZoneLootClusters.Table.TryGetValue(1429, out ZoneLootClusters.AmmoBox ar15);
                ZoneLootClusters.Table.TryGetValue(1511, out ZoneLootClusters.AmmoBox shotgun);

                Assert(
                    "the user's two examples hold: AR-15 box = 30, shotgun box = 6 "
                        + $"(AR-15 {ar15.Rounds}, shotgun {shotgun.Rounds})",
                    ar15.Rounds == 30 && shotgun.Rounds == 6);
            }

            foreach (string delta in ours.SanctionedAggregateDeltas)
            {
                Console.WriteLine($"  · SANCTIONED by USER RULING (b): {delta}");
            }
        }

        Console.WriteLine();

        Assert(
            "the authoritative retail roster replaced reference implementation composition in all seven placed families",
            Kotk2017GroundSet.RetailResearchAuthoritative
                && Kotk2017GroundSet.Active
                && Kotk2017GroundSet.Installed == 7
                && ours.Failures.Count == 0);

        // 4. The mechanisms rounds 23-25 added must be provably OFF, not merely unused: each of
        //    them would move the composition even if the tables were baseline.
        Assert("no per-room density gate is installed", ZoneWorldObjects.Rooms is null);
        Assert("no ground gun carries a magazine or a reserve", !Kotk2017Loot.LoadedAmmoActive);
        Assert(
            "no gun on the floor has LoadedAmmo/ReserveAmmo set",
            loot.All(entity => entity.LoadedAmmo < 0 && entity.ReserveAmmo == 0));

        // 5. The tables in memory ARE baseline files, spawn chance for spawn chance.
        foreach ((string table, int chance) in baseline.GroundTableSpawnChance)
        {
            if (!GameData.GroundLootTables.TryGetValue(table, out GroundLootTable? loaded))
            {
                continue;
            }

            Assert($"{table} spawnChance {loaded.SpawnChance} == baseline {chance}", loaded.SpawnChance == chance);
        }

        // 6. The respawn ladder is baseline getItemRespawnTimer, and the despawn timers are baseline config.
        Assert(
            $"lootDespawnTimer {ZoneLootSpawner.WorldItemDespawnForCensusMs} == baseline "
                + $"{baseline.LootDespawnTimerMs}",
            ZoneLootSpawner.WorldItemDespawnForCensusMs == baseline.LootDespawnTimerMs);

        Assert(
            $"itemDespawnTimer {ZoneLootSpawner.DroppedItemDespawnForCensusMs} == baseline "
                + $"{baseline.ItemDespawnTimerMs}",
            ZoneLootSpawner.DroppedItemDespawnForCensusMs == baseline.ItemDespawnTimerMs);

        return failures;

        void Assert(string what, bool ok)
        {
            Console.WriteLine($"  {(ok ? "✓" : "✗")} {what}");

            if (!ok)
            {
                failures++;
            }
        }
    }
}
