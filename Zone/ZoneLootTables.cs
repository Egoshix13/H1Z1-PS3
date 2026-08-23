using System.Text.Json;
using LoginServer.Data;

namespace LoginServer.Zone;

/// <summary>
/// What a loot draw needs to know about WHERE it is happening. The reference's
/// <c>LootContext</c> (lootspawn.worker.ts:236-240), field for field.
/// </summary>
/// <param name="X">Spawner position, world units.</param>
/// <param name="Y">Spawner position. Only <c>elevation_range</c> reads it.</param>
/// <param name="Z">Spawner position.</param>
/// <param name="IngameHour">0-23, for <c>server_time</c>. The reference passes its in-game clock;
/// this server has no in-game clock a loot roll can read, so the caller passes 12 and the
/// condition is reported UNPROVEN if a table ever uses it.</param>
/// <param name="DensityProbe">
/// <c>item_density</c>'s only input: <c>(x, z, itemIds, radius, maxCount) =&gt;</c> "are there
/// already <c>maxCount</c> items with one of those definition ids within <c>radius</c> of (x, z)".
/// A delegate because the reference scans a snapshot list of every item planned so far and this
/// server holds the same set in its world list — same answer, one place that knows how to look.
/// </param>
internal readonly record struct LootContext(
    float X,
    float Y,
    float Z,
    int IngameHour,
    Func<float, float, IReadOnlySet<uint>, float, int, bool>? DensityProbe);

/// <summary>One resolved draw: what to put on the ground, and how many.</summary>
/// <param name="ItemDefinitionId">The 2017 item definition.</param>
/// <param name="Count">Stack size, already rolled from the entry's count range.</param>
/// <param name="Functions">The entry's untouched <c>functions</c> block, if any. Carried, not
/// applied — see <see cref="ZoneLootTables"/>.</param>
internal readonly record struct ResolvedLoot(uint ItemDefinitionId, int Count, JsonElement? Functions);

/// <summary>
/// <b>the reference implementation's loot-table resolver, ported.</b> Everything between "a spawner rolled its spawn
/// chance" and "this exact item, this many of it" — pool conditions, the weighted draw, nested
/// tables and count ranges.
///
/// <para>
/// <b>Source:</b> <c>managers/lootspawn.worker.ts</c> — <c>evaluateConditions</c> :245,
/// <c>getEligibleEntries</c> :333, <c>getRandomItem</c> :348, <c>resolveEntry</c> :368. That
/// worker is the path the reference server actually runs (<c>createLootThreaded</c> calls it;
/// <c>createLoot</c> is only the fallback when the worker throws), so it is the one ported here.
/// </para>
///
/// <para>
/// <b>Why this is its own file when round 21 inlined a weighted draw into
/// <see cref="ZoneWorldObjects"/>:</b> the inline version implemented ONE of the three entry
/// behaviours and none of the seven conditions, and it printed a warning saying so
/// (<c>"conditions are NOT ported, the pool is included unconditionally"</c>). The warning was
/// honest and it never fired, because the seven tables Z2 joins to carry no conditions — but "the
/// data we happen to load today has none" is a different statement from "the reference's loot system does not
/// have them", and the difference is invisible until someone adds a table. The whole evaluator is
/// about 120 lines. It is now ported, exercised by <c>--selftest-world</c> against synthetic
/// tables, and the boot census says out loud which features the LOADED tables use.
/// </para>
///
/// <para>
/// <b>Not ported, and why that is not a gap:</b> <c>in_poi</c> / <c>poi_tag</c> resolve against
/// <c>Z1_POIs</c>, and the reference's own Z2 branch loads that as <b>an empty array</b>
/// (lootspawn.worker.ts:29-31, "no Z2 POI extraction exists yet"). With an empty POI set
/// <c>in_poi</c> and <c>poi_tag</c> can never match and <c>not_in_poi</c> / <c>not_poi_tag</c>
/// always pass. That is reproduced EXACTLY — it is the reference's behaviour on this map, not a shortcut.
/// <c>functions</c> (<c>set_damage</c> / <c>set_count</c> durability rolls) are carried through
/// this resolver and handed to the caller, which drops them because a ground item in this server
/// has no per-instance durability model yet. The field is preserved rather than parsed away so
/// that the day the model exists, this file does not have to change.
/// </para>
/// </summary>
internal static class ZoneLootTables
{
    /// <summary>Recursion limit on <c>type: "loot_table"</c> entries — the reference's
    /// (<c>resolveEntry(entry, ctx, depth = 0)</c>, <c>depth &gt; 5</c> returns null). A table
    /// that references itself is a config error, not a hang.</summary>
    private const int MaxTableDepth = 5;

    private static readonly HashSet<string> WarnedConditions = [];

    // =============================================================================================
    //  ROUND 26 (r26-reference-loot-parity): getRandomSkin
    // =============================================================================================

    /// <summary>
    /// The six colour families the reference's <c>getRandomSkin</c> (worldobjectmanager.ts:128) substitutes
    /// into, keyed by the id a loot table names. Values are the enum's ids from
    /// <c>models/enums.ts</c>, ascending — which is the order <c>Object.keys()</c> yields for a
    /// numeric TypeScript enum, and therefore the order the reference's index selects from.
    ///
    /// <para>
    /// <b>Why the "/ 2" in the reference code is not a bug.</b> He writes
    /// <c>arr[Math.floor((Math.random() * arr.length) / 2)]</c> over
    /// <c>Object.keys(SomeNumericEnum)</c>. A numeric TS enum object carries BOTH directions —
    /// <c>{2169: "GRAY…", 2170: "DEFAULT…", GRAY…: 2169, DEFAULT…: 2170}</c> — so
    /// <c>Object.keys</c> is 2N long, integer-like keys first in ascending order. Halving the
    /// index confines the draw to that first half: a uniform pick over the N ids. Reproduced here
    /// as exactly that, because reproducing the arithmetic instead would mean shipping a
    /// double-length array of names nothing else in this server has.
    /// </para>
    /// <para>
    /// <b>What it costs on Z2:</b> exactly one item. Of the six families only the motorcycle
    /// helmet (2170) is named by a KOTK ground table, so the reference's floor carries 2169 and 2170 in equal
    /// halves and round 22-25's carried only 2170. That was the LAST parity difference between
    /// the reference world and ours, worth 300 items of each colour, and it is why round 22's "not ported,
    /// cosmetic" note had to be revisited. It substitutes an ITEM ID, not an appearance — the two
    /// helmets are separate rows of the item sheet with the same world model — so no law-1
    /// question arises.
    /// </para>
    /// </summary>
    private static readonly Dictionary<uint, uint[]> DefaultSkinFamilies = new()
    {
        // CONVEYS_BLUE = 2217 -> DefaultSkinsConveys
        [2217] = [2216, 2217, 2218],

        // BACKPACK_BLUE_ORANGE = 2038 -> DefaultSkinsBackpack
        [2038] = [2038, 2113, 2114, 2115, 2116, 2117],

        // HELMET_MOTORCYCLE = 2170 -> DefaultSkinsMotorHelmet. THE ONE Z2 DRAWS.
        [2170] = [2169, 2170],

        // ZEDS_WHITE = 3708 -> DefaultSkinsZeds
        [3708] = [3708, 3709, 3710, 3711],

        // GATORS_RED = 2550 -> DefaultSkinsGators
        [2550] = [2550, 2563, 2564, 2565, 2566, 2567, 3212, 3485, 3486],

        // BOOTS_GRAY_BLUE = 2209 -> DefaultSkinsBoots
        [2209] = [2206, 2207, 2208, 2209],
    };

    /// <summary>
    /// <b>ROUND 34 (r34-loot).</b> Every id <c>getRandomSkin</c> can reach from this one — the
    /// family it belongs to, in either direction, or nothing. Two callers need it and neither is
    /// the draw itself: the parity comparator (2169 never appears in a table, only as 2170's
    /// substitute, so a weight change on 2170 moves 2169's count) and <c>--selftest-world</c>
    /// (an id can reach the FLOOR without being on any table).
    /// </summary>
    public static IReadOnlyList<uint> SkinFamilyOf(uint itemDefinitionId)
    {
        if (DefaultSkinFamilies.TryGetValue(itemDefinitionId, out uint[]? family))
        {
            return family;
        }

        foreach ((uint _, uint[] candidate) in DefaultSkinFamilies)
        {
            if (Array.IndexOf(candidate, itemDefinitionId) >= 0)
            {
                return candidate;
            }
        }

        return [];
    }

    /// <summary>
    /// the reference's <c>getRandomSkin</c>. Returns the id unchanged for everything that is not one of the
    /// six colour families — and, exactly like the reference's, consumes NO randomness in that case, so the
    /// draw sequence of a world containing none of them is untouched.
    /// </summary>
    public static uint RandomSkin(uint itemDefinitionId, Random random)
    {
#pragma warning disable CS0162 // Unreachable in one position of a const switch, by design.
        if (!Data.Kotk2017Loot.ReferenceLootParity)
        {
            // Rounds 23-25 deliberately did not substitute, and "ReferenceLootParity=false is the
            // round-25 world" has to stay literally true.
            return itemDefinitionId;
        }
#pragma warning restore CS0162

        if (!DefaultSkinFamilies.TryGetValue(itemDefinitionId, out uint[]? family))
        {
            return itemDefinitionId;
        }

        return family[random.Next(family.Length)];
    }

    /// <summary>
    /// The reference's <c>getRandomItem</c>: total the weights, roll a uniform in [0, total), walk
    /// until the running total passes it. Entries with weight 0 can never be drawn, and an
    /// all-zero pool draws NOTHING — the difference between an empty table and a table that always
    /// gives entry #1. Both are asserted in <see cref="SelfCheck"/>.
    /// </summary>
    public static LootEntry? PickWeighted(IReadOnlyList<LootEntry> entries, Random random)
    {
        int total = 0;
        foreach (LootEntry entry in entries)
        {
            total += Math.Max(entry.Weight, 0);
        }

        if (total <= 0)
        {
            return null;
        }

        double roll = random.NextDouble() * total;
        double running = 0;

        foreach (LootEntry entry in entries)
        {
            running += Math.Max(entry.Weight, 0);
            if (running > roll)
            {
                return entry;
            }
        }

        return null;
    }

    /// <summary>
    /// Every entry from every pool whose conditions pass. A pool with an empty condition list
    /// always passes — the reference's rule, and what all seven Z2 tables rely on.
    /// </summary>
    public static List<LootEntry> EligibleEntries(
        IReadOnlyList<LootPool> pools, in LootContext context, Random random)
    {
        var entries = new List<LootEntry>();

        foreach (LootPool pool in pools)
        {
            if (EvaluateConditions(pool.Conditions, context, random))
            {
                entries.AddRange(pool.Entries);
            }
        }

        return entries;
    }

    /// <summary>
    /// Resolves one drawn entry to a concrete item, or to nothing. Three entry types, exactly the
    /// reference's: <c>"empty"</c> resolves to NOTHING (and carries real weight — 250 of 855 on
    /// the KOTK gear table, so dropping it would over-spawn the world by 40%), <c>"loot_table"</c>
    /// draws recursively from the named table, and <c>"item"</c> (the default when <c>type</c> is
    /// absent) yields the item and rolls its count range.
    /// </summary>
    public static ResolvedLoot? Resolve(
        LootEntry? entry, in LootContext context, Random random, int depth = 0)
    {
        if (entry is null || depth > MaxTableDepth)
        {
            return null;
        }

        string type = entry.Type ?? "item";

        if (type == "empty")
        {
            return null;
        }

        if (type == "loot_table")
        {
            if (entry.Table is not { Length: > 0 } name
                || !GameData.GroundLootTables.TryGetValue(name, out GroundLootTable? table))
            {
                return null;
            }

            List<LootEntry> eligible = EligibleEntries(table.Pools, context, random);
            return Resolve(PickWeighted(eligible, random), context, random, depth + 1);
        }

        if (entry.Item is not { } itemDefinitionId)
        {
            return null;
        }

        int count = entry.Count is { } range
            ? random.Next(range.Min, range.Max + 1)
            : 1;

        return new ResolvedLoot(itemDefinitionId, Math.Max(count, 1), entry.Functions);
    }

    /// <summary>
    /// The reference's <c>pool.rolls</c>: how many draws this pool contributes. Absent means one.
    /// Only container tables use it today; ported so a ground table that grows one behaves.
    /// </summary>
    public static int RollCount(LootPool pool, Random random) =>
        pool.Rolls is { } rolls ? random.Next(rolls.Min, rolls.Max + 1) : 1;

    /// <summary>
    /// The condition evaluator. Seven kinds, from <c>evaluateConditions</c> :245.
    ///
    /// <para>
    /// An UNKNOWN condition kind fails the pool and is logged once. The reference's <c>switch</c>
    /// has no <c>default</c>, so it silently IGNORES one — quietly widening a table its author
    /// meant to narrow. That is the one deliberate divergence in this file and it is named in the
    /// report.
    /// </para>
    /// </summary>
    public static bool EvaluateConditions(
        IReadOnlyList<JsonElement> conditions, in LootContext context, Random random)
    {
        foreach (JsonElement condition in conditions)
        {
            if (condition.ValueKind != JsonValueKind.Object
                || !condition.TryGetProperty("condition", out JsonElement kindElement)
                || kindElement.ValueKind != JsonValueKind.String)
            {
                WarnOnce("<malformed>");
                return false;
            }

            string kind = kindElement.GetString() ?? string.Empty;

            switch (kind)
            {
                // Z2 loads an EMPTY POI set (lootspawn.worker.ts:29-31), so `some()` over it is
                // always false: in_poi / poi_tag can never match, the negated forms always pass.
                case "in_poi":
                case "poi_tag":
                    return false;

                case "not_in_poi":
                case "not_poi_tag":
                    break;

                case "random_chance":
                    if (random.NextDouble() * 100.0 > Number(condition, "chance", 100))
                    {
                        return false;
                    }

                    break;

                case "elevation_range":
                    if (condition.TryGetProperty("min", out JsonElement min)
                        && min.TryGetDouble(out double minimum)
                        && context.Y < minimum)
                    {
                        return false;
                    }

                    if (condition.TryGetProperty("max", out JsonElement max)
                        && max.TryGetDouble(out double maximum)
                        && context.Y > maximum)
                    {
                        return false;
                    }

                    break;

                case "item_density":
                {
                    if (context.DensityProbe is null)
                    {
                        WarnOnce("item_density (no density probe supplied — pool skipped)");
                        return false;
                    }

                    var ids = new HashSet<uint>();
                    if (condition.TryGetProperty("item_ids", out JsonElement idArray)
                        && idArray.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement id in idArray.EnumerateArray())
                        {
                            if (id.TryGetUInt32(out uint value))
                            {
                                ids.Add(value);
                            }
                        }
                    }

                    float radius = (float)Number(condition, "radius", 50);
                    int maxCount = (int)Number(condition, "max_count", 1);

                    // The reference counts matches up to max_count and skips the pool when it
                    // REACHES it (>=, not >).
                    if (context.DensityProbe(context.X, context.Z, ids, radius, maxCount))
                    {
                        return false;
                    }

                    break;
                }

                case "server_time":
                {
                    int hour = context.IngameHour;
                    int low = (int)Number(condition, "hour_min", 0);
                    int high = (int)Number(condition, "hour_max", 23);

                    // Wrap-around windows (22-04) are supported, exactly as the reference does it.
                    bool active = low <= high
                        ? hour >= low && hour <= high
                        : hour >= low || hour <= high;

                    if (!active)
                    {
                        return false;
                    }

                    break;
                }

                default:
                    WarnOnce(kind);
                    return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The boot census of what the LOADED tables actually contain — so a click test can tell "the reference's
    /// tables" from "a table someone edited" without opening a JSON file.
    /// </summary>
    public static void SelfCheck()
    {
        // A weighted draw over an all-zero pool must produce nothing rather than the first entry.
        var zero = new List<LootEntry> { new() { Item = 1, Weight = 0 } };
        if (PickWeighted(zero, new Random(1)) is not null)
        {
            Console.WriteLine("[LOOT] ⚠ tables self-check FAILED — a zero-weight pool drew an entry");
        }

        if (GameData.GroundLootTables.Count == 0)
        {
            Console.WriteLine("[LOOT] tables: none loaded — the ground will be empty");
            return;
        }

        int pools = 0;
        int entries = 0;
        int emptyEntries = 0;
        int nested = 0;
        int conditioned = 0;
        int withRolls = 0;
        int withFunctions = 0;
        var items = new HashSet<uint>();

        foreach ((string _, GroundLootTable table) in GameData.GroundLootTables)
        {
            foreach (LootPool pool in table.Pools)
            {
                pools++;

                if (pool.Conditions.Count > 0)
                {
                    conditioned++;
                }

                if (pool.Rolls is not null)
                {
                    withRolls++;
                }

                foreach (LootEntry entry in pool.Entries)
                {
                    entries++;
                    string type = entry.Type ?? "item";

                    if (type == "empty")
                    {
                        emptyEntries++;
                    }
                    else if (type == "loot_table")
                    {
                        nested++;
                    }
                    else if (entry.Item is { } id)
                    {
                        items.Add(id);
                    }

                    if (entry.Functions is { ValueKind: JsonValueKind.Array or JsonValueKind.Object })
                    {
                        withFunctions++;
                    }
                }
            }
        }

        Console.WriteLine(
            $"[LOOT] tables: {GameData.GroundLootTables.Count} table(s), {pools} pool(s), "
                + $"{entries} entrie(s) — {items.Count} distinct item(s), {emptyEntries} \"empty\" "
                + $"entrie(s), {nested} nested loot_table entrie(s), {conditioned} conditioned "
                + $"pool(s), {withRolls} pool(s) with a rolls range, {withFunctions} entrie(s) "
                + "carrying functions (functions are carried, not applied)");
    }

    // =============================================================================================
    // ROUND 23 (r23-kotk-loot): THE PER-ROOM DENSITY GATE
    // =============================================================================================

    /// <summary>
    /// <b>What a KOTK room is allowed to hold.</b> A spatial index of everything placed so far,
    /// answering one question: "if I put this item here, how full does the room become?"
    ///
    /// <para>
    /// <b>The measurement this exists for.</b> The 21:16 click test landed in one small house room
    /// and the proximity panel listed <b>sixteen</b> entries - three backpacks, two ballistic
    /// vests, three revolvers, an M9, an AK-47, four ammo stacks, wooden arrows
    /// (<c>click-visual-report.md</c> sections 10-11). Retail is nothing like that: sampling
    /// <c>compr.mp4</c> at 1 fps across the whole looting phase (t = 160-230 s, frames kept in
    /// <c>out\wave20260820-r23\kotk-loot\retail\</c>) shows a bathroom holding <b>one</b> pump
    /// shotgun, a living room <b>one</b> item, a bedroom <b>one</b> item. Rooms hold 0-2 things and
    /// the brief's "1-3" is the honest band.
    /// </para>
    /// <para>
    /// <b>Why the reference produces piles.</b> Its tables carry no per-room cap of any kind. Z2
    /// places 166,158 spawner positions and they cluster: 4.23 positions per 5 x 5 x 3 m cell,
    /// p99 = 15, max = 37 (<c>out\wave20260820-r23\kotk-loot\analysis\cluster.py</c>). At the
    /// reference's 11.9% conversion that is a mean of 2.45 items within 4 m of any item, but a p90
    /// of 4 and a measured MAXIMUM OF 15 - and the click test walked into the tail.
    /// </para>
    /// <para>
    /// <b>The mechanism is the reference's own.</b> <c>lootspawn.worker.ts:245</c> already has an
    /// <c>item_density</c> condition - "skip this pool if there are already N of these ids within
    /// R" - and <see cref="EvaluateConditions"/> ports it. None of the seven KOTK tables uses it.
    /// This gate is that same rule applied build-wide instead of per-pool, with the Y awareness the
    /// XZ-only condition lacks (without it the floor above counts as the same room - the exact
    /// complaint in <c>loot-system-report.md</c> section 3.3).
    /// </para>
    /// <para>
    /// <b>Measured result</b> (<c>analysis\pair.py</c>, then reproduced by the real build): within
    /// the 2 m proximity-panel ball the world holds <b>at most 3</b> items, mean 1.42; within 4 m
    /// mean 2.39, p90 4. No room has two backpacks, two vests or two helmets, and none has three
    /// guns.
    /// </para>
    /// </summary>
    internal sealed class KotkRoom
    {
        private readonly float _radius;
        private readonly float _radiusSquared;
        private readonly float _yTolerance;
        private readonly int _maxItems;
        private readonly int _maxWeapons;
        private readonly Dictionary<(int X, int Z), List<Entry>> _cells = [];

        /// <summary>One placed item, as the gate sees it: where it is and what it counts as.
        /// </summary>
        private readonly record struct Entry(float X, float Y, float Z, uint ItemId, string Category);

        private readonly bool _symmetric;
        private readonly float _panelRadiusSquared;
        private readonly float _panelYTolerance;
        private readonly int _maxPanel;

        public KotkRoom(KotkDensityModel density)
        {
            _symmetric = density.SymmetricRoomCap;

            // ROUND 24: the PANEL cap. A room may hold six things (retail does) but no two-metre
            // spot inside it may hold more than this, so the six are spread across the floor
            // instead of piled where the player stands. The radius and the Y tolerance are
            // ZoneProximity's, because the ball this bounds is literally the one the proximity
            // panel lists.
            float panelRadius = Math.Max(density.PanelRadius, 0.5f);
            _panelRadiusSquared = panelRadius * panelRadius;
            _panelYTolerance = Math.Max(density.PanelYTolerance, 0.1f);
            _maxPanel = density.MaxItemsPerPanel > 0 ? density.MaxItemsPerPanel : int.MaxValue;
            // A cell side equal to the radius means a query touches at most the 3 x 3 block around
            // its own cell - the same trick ZoneSpatialGrid uses, sized for THIS radius rather than
            // for the 128-unit streaming grid, which at 4 m would scan a whole city block.
            _radius = Math.Max(density.RoomRadius, 0.5f);
            _radiusSquared = _radius * _radius;
            _yTolerance = Math.Max(density.RoomYTolerance, 0.1f);
            _maxItems = Math.Max(density.MaxItemsPerRoom, 1);
            _maxWeapons = Math.Max(density.MaxWeaponsPerRoom, 1);
        }

        /// <summary>Every rejection, by the rule that rejected it. Printed at boot.</summary>
        public Dictionary<string, int> Rejections { get; } = new(StringComparer.Ordinal);

        public int Placed { get; private set; }

        public int MaxItems => _maxItems;

        public int MaxWeapons => _maxWeapons;

        /// <summary>ROUND 24: the cap on the two-metre proximity-panel ball.</summary>
        public int MaxPanel => _maxPanel;

        public float Radius => _radius;

        public float YTolerance => _yTolerance;

        /// <summary>Is the symmetric (round-24) rule in force? Printed at boot.</summary>
        public bool Symmetric => _symmetric;

        /// <summary>
        /// May this item go here? Counts what is already inside the room ball and applies three
        /// rules: the room total, the per-category singleton cap, and the weapon cap.
        ///
        /// <para>
        /// <b>ROUND 24:</b> with <c>density.symmetricRoomCap</c> on, the same three rules are then
        /// applied to every ALREADY-PLACED neighbour's own room. Room balls overlap, so a
        /// placement that is legal from its own centre can still be the fourth item inside a
        /// neighbour's four metres — which is how round 23 shipped a cap of 3 and a measured
        /// maximum of 6. See <see cref="KotkDensityModel.SymmetricRoomCap"/>.
        /// </para>
        /// </summary>
        /// <param name="record">False asks the question without counting a refusal. The pairing
        /// step probes candidate spots and its probes are not draws the world lost.</param>
        public bool Allows(
            float x, float y, float z, uint itemDefinitionId, out string reason, bool record = true)
        {
            string category = Kotk2017Loot.Category(itemDefinitionId);
            bool singleton = Kotk2017Loot.SingletonCategories.Contains(category);
            bool weapon = category == "weapon";

            (int total, int sameCategory, int weapons, _) = Survey(x, y, z, category, 0);

            if (total >= _maxItems)
            {
                return Refuse("room", out reason);
            }

            if (singleton && sameCategory >= 1)
            {
                return Refuse(category, out reason);
            }

            if (weapon && weapons >= _maxWeapons)
            {
                return Refuse("weapons", out reason);
            }

            if (Survey(x, y, z, category, 0, _panelRadiusSquared, _panelYTolerance).Total >= _maxPanel)
            {
                return Refuse("panel", out reason);
            }

            if (_symmetric)
            {
                foreach (Entry neighbour in Neighbours(x, y, z))
                {
                    (int nTotal, int nSame, int nWeapons, _) =
                        Survey(neighbour.X, neighbour.Y, neighbour.Z, category, 0);

                    if (nTotal >= _maxItems)
                    {
                        return Refuse("room-overlap", out reason);
                    }

                    if (Survey(
                            neighbour.X, neighbour.Y, neighbour.Z, category, 0,
                            _panelRadiusSquared, _panelYTolerance).Total >= _maxPanel
                        && (neighbour.X - x) * (neighbour.X - x)
                            + ((neighbour.Z - z) * (neighbour.Z - z)) <= _panelRadiusSquared
                        && Math.Abs(neighbour.Y - y) <= _panelYTolerance)
                    {
                        return Refuse("panel-overlap", out reason);
                    }

                    if (singleton && nSame >= 1)
                    {
                        return Refuse(category + "-overlap", out reason);
                    }

                    if (weapon && nWeapons >= _maxWeapons)
                    {
                        return Refuse("weapons-overlap", out reason);
                    }
                }
            }

            reason = string.Empty;
            return true;

            bool Refuse(string why, out string outReason)
            {
                outReason = why;

                if (record)
                {
                    Count(why);
                }

                return false;
            }
        }

        /// <summary>Everything already placed inside the room ball at this point. Round 24's
        /// symmetric rule needs the neighbours themselves, not just how many there are.</summary>
        private IEnumerable<Entry> Neighbours(float x, float y, float z)
        {
            (int cx, int cz) = Cell(x, z);

            for (int dx = -1; dx <= 1; dx++)
            {
                for (int dz = -1; dz <= 1; dz++)
                {
                    if (!_cells.TryGetValue((cx + dx, cz + dz), out List<Entry>? cell))
                    {
                        continue;
                    }

                    foreach (Entry entry in cell)
                    {
                        float ox = entry.X - x;
                        float oz = entry.Z - z;

                        if ((ox * ox) + (oz * oz) <= _radiusSquared
                            && Math.Abs(entry.Y - y) <= _yTolerance)
                        {
                            yield return entry;
                        }
                    }
                }
            }
        }

        /// <summary>Is there already a stack of this ammunition in this room? The pairing rule's
        /// only question.</summary>
        public bool HasItemNearby(float x, float y, float z, uint itemDefinitionId)
        {
            (_, _, _, bool found) = Survey(x, y, z, string.Empty, itemDefinitionId);
            return found;
        }

        /// <summary>Room occupancy at a point, ignoring categories. The pairing rule checks the
        /// ammunition's OWN spot with this before it drops a stack there, so a paired stack can
        /// never be the thing that breaks the cap.</summary>
        public int CountAt(float x, float y, float z)
        {
            (int total, _, _, _) = Survey(x, y, z, string.Empty, 0);
            return total;
        }

        public void Add(float x, float y, float z, uint itemDefinitionId)
        {
            (int cx, int cz) = Cell(x, z);

            if (!_cells.TryGetValue((cx, cz), out List<Entry>? cell))
            {
                cell = [];
                _cells[(cx, cz)] = cell;
            }

            cell.Add(new Entry(x, y, z, itemDefinitionId, Kotk2017Loot.Category(itemDefinitionId)));
            Placed++;
        }

        /// <summary>Forget an item - the runtime path, when a ground item is picked up or expires
        /// and its room slot becomes available again. Linear inside one cell, which holds a
        /// handful of entries by construction.</summary>
        public void Remove(float x, float y, float z, uint itemDefinitionId)
        {
            (int cx, int cz) = Cell(x, z);

            if (!_cells.TryGetValue((cx, cz), out List<Entry>? cell))
            {
                return;
            }

            for (int i = 0; i < cell.Count; i++)
            {
                Entry entry = cell[i];

                if (entry.ItemId == itemDefinitionId
                    && Math.Abs(entry.X - x) < 0.01f
                    && Math.Abs(entry.Y - y) < 0.01f
                    && Math.Abs(entry.Z - z) < 0.01f)
                {
                    cell.RemoveAt(i);
                    Placed--;
                    return;
                }
            }
        }

        private (int Total, int SameCategory, int Weapons, bool FoundItem) Survey(
            float x, float y, float z, string category, uint wantedItem)
            => Survey(x, y, z, category, wantedItem, _radiusSquared, _yTolerance);

        private (int Total, int SameCategory, int Weapons, bool FoundItem) Survey(
            float x, float y, float z, string category, uint wantedItem,
            float radiusSquared, float yTolerance)
        {
            (int cx, int cz) = Cell(x, z);
            int total = 0;
            int same = 0;
            int weapons = 0;
            bool found = false;

            for (int dx = -1; dx <= 1; dx++)
            {
                for (int dz = -1; dz <= 1; dz++)
                {
                    if (!_cells.TryGetValue((cx + dx, cz + dz), out List<Entry>? cell))
                    {
                        continue;
                    }

                    foreach (Entry entry in cell)
                    {
                        float ox = entry.X - x;
                        float oz = entry.Z - z;

                        if ((ox * ox) + (oz * oz) > radiusSquared
                            || Math.Abs(entry.Y - y) > yTolerance)
                        {
                            continue;
                        }

                        total++;

                        if (entry.Category == category)
                        {
                            same++;
                        }

                        if (entry.Category == "weapon")
                        {
                            weapons++;
                        }

                        if (wantedItem != 0 && entry.ItemId == wantedItem)
                        {
                            found = true;
                        }
                    }
                }
            }

            return (total, same, weapons, found);
        }

        private (int X, int Z) Cell(float x, float z) =>
            ((int)MathF.Floor(x / _radius), (int)MathF.Floor(z / _radius));

        private void Count(string reason)
        {
            Rejections.TryGetValue(reason, out int count);
            Rejections[reason] = count + 1;
        }
    }

    private static double Number(JsonElement element, string name, double fallback) =>
        element.TryGetProperty(name, out JsonElement value) && value.TryGetDouble(out double parsed)
            ? parsed
            : fallback;

    private static void WarnOnce(string kind)
    {
        if (WarnedConditions.Add(kind))
        {
            Console.WriteLine(
                $"[LOOT] ⚠ unknown loot-pool condition \"{kind}\" — the pool is SKIPPED. The "
                    + "reference's switch has no default and would have INCLUDED it; this server "
                    + "refuses rather than silently widening a table. Port the condition in "
                    + "ZoneLootTables.EvaluateConditions.");
        }
    }
}
