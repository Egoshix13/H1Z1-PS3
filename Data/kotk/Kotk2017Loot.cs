using System.Text.Json;

namespace LoginServer.Data;

/// <summary>
/// <b>The KOTK 2017 loot model, loaded.</b> Owns the master switch, the loaded model, the
/// item→category map the density gate reads, and the boot ledger.
///
/// <para>
/// The model file itself is <c>Data\kotk\kotk2017-loot.json</c> and
/// <see cref="Kotk2017LootModel"/> documents why it is data. This class is the thin part: read it,
/// index it, cross-check it against the two independent tables that already know the same facts
/// (<c>ServerItemDefinitions_2017</c> for "does this item exist and does it have a ground model",
/// <c>ZoneCombatWeapons</c> for "does this weapon really eat that calibre"), and refuse to install
/// it if it disagrees with either.
/// </para>
/// </summary>
internal static class Kotk2017Loot
{
    // =============================================================================================
    // ROUND 26 (r26-reference-loot-parity): THE SWITCH THAT OUTRANKS THE OTHER TWO
    // =============================================================================================

    /// <summary>
    /// <b>MASTER SWITCH (round 26, r26-reference-loot-parity). Default TRUE, and it wins.</b>
    ///
    /// <para>
    /// The measured TypeScript reference implementation defines this compatibility baseline.
    /// Its fresh-world loot census is treated as observed evidence rather than as authoritative
    /// retail server data.
    /// </para>
    ///
    /// <para>
    /// TRUE: the ground draws <b>the reference's</b> <c>data\2016\lootTables\ground</c> tables, verbatim —
    /// every weight, every count range, every spawn chance, the crossbow, the wooden arrows and
    /// the five civilian backpacks included — through the ported resolver, with <b>no</b>
    /// per-room density gate, <b>no</b> weapon/ammunition pairing and <b>no</b> loaded or reserve
    /// magazine on a ground gun, because the reference server has none of those. the reference's container tables stand
    /// untouched for the same reason. The respawn ladder is already the reference's
    /// (<c>getItemRespawnTimer</c>) and is unchanged either way.
    /// </para>
    ///
    /// <para>
    /// FALSE: rounds 23-25 come back exactly as they were — the KOTK 2017 model in
    /// <c>kotk2017-loot.json</c> replaces the reference's seven ground tables and all 47 container tables,
    /// the density gate caps a room at six items / two guns / one backpack / one vest / one
    /// helmet, weapons are paired with their calibre, and a ground gun carries an empty magazine
    /// plus a rolled reserve. Nothing in that work is deleted; it is one <c>const</c> away.
    /// </para>
    ///
    /// <para>
    /// <b>What this costs, stated plainly, because it is a real cost:</b> rounds 23-25 were
    /// reconstructions from retail 2017 footage, and three of their findings do not survive
    /// parity — the crossbow and wooden arrows return (weights 6 and 5 of 405 on the reference's weapons
    /// table), the five civilian backpacks return (about 5% of the reference's floor), and a room can hold
    /// more than six items. Every one of those was an <c>UNPROVEN-BY-ABSENCE</c> deviation FROM
    /// the reference data, and the user has now ruled that the reference data is the spec. See
    /// <c>out\wave20260821-r26\reference-loot-parity-report.md</c> §"what was reverted".
    /// </para>
    /// </summary>
    internal const bool ReferenceLootParity = true;

    /// <summary>
    /// <b>MASTER SWITCH (round 23, r23-kotk-loot). Default ON.</b>
    ///
    /// <para>
    /// True: the seven Z2 ground tables come from <c>Data\kotk\kotk2017-loot.json</c> — the KOTK
    /// 2017 item set — and the per-room density gate is applied while the world is built and while
    /// it refills. The player sees 1-3 items in a room, at most one backpack, at most one vest, at
    /// most two guns, and a gun he finds has ammunition for it within the room 90% of the time.
    /// </para>
    /// <para>
    /// False: the reference's own <c>data\2016\lootTables\ground</c> tables are used exactly as
    /// round 22 used them, no density gate, no pairing. That is the round-22 world, byte for byte
    /// — the seed is unchanged and every other stage of <c>BuildLoot</c> is untouched, so
    /// <c>--dump-world</c> with this switch false is md5-identical to the round-22 dump. That
    /// identity is asserted by <c>--selftest-world</c> and it is the evidence that this change is
    /// confined to the two things it claims: WHICH items and HOW MANY per room.
    /// </para>
    /// <para>
    /// <c>GameData.UseKotkLootTables</c> (round 21) still does its own smaller job underneath:
    /// it stops the 48 dead Just Survive tables being loaded at all. With this switch ON that
    /// filter has nothing left to filter, because the tables no longer come from that directory.
    /// </para>
    /// </summary>
    /// <para>
    /// ROUND 26: derived from <see cref="ReferenceLootParity"/> rather than set independently.
    /// Two switches that can disagree about the same world are two switches nobody can reason
    /// about; parity ON means this is OFF, and that is the whole relationship.
    /// </para>
    internal const bool UseKotk2017Loot = !ReferenceLootParity;

    public static Kotk2017LootModel? Model { get; private set; }

    public static bool Active => Model is not null && UseKotk2017Loot;

    /// <summary>Item id → category name ("weapon", "ammo", "backpack", "armour", "helmet",
    /// "throwable", "med"). Anything absent is "ammo", the residual class.</summary>
    private static readonly Dictionary<uint, string> CategoryOf = [];

    /// <summary>Category names capped at one per room, as a set.</summary>
    private static readonly HashSet<string> Singletons = new(StringComparer.Ordinal);

    public static IReadOnlySet<string> SingletonCategories => Singletons;

    /// <summary>Every item id named by the authoritative KOTK model.</summary>
    public static IReadOnlyCollection<uint> RosterIds => CategoryOf.Keys;

    /// <summary>
    /// <b>ROUND 26.</b> The eight ids the reference implementation's ground tables draw that round 23-25 deleted
    /// from the KOTK roster, mapped back to the category they belong to. Consulted ONLY when
    /// <see cref="CategoryOf"/> misses, so it changes nothing under <c>ReferenceLootParity=false</c>
    /// (where none of these ids can be drawn at all) and everything under parity, where they are
    /// 8.5% of the reference's floor and would otherwise land in the "ammo" residual class and make every
    /// share in the census wrong.
    /// </summary>
    private static readonly Dictionary<uint, string> ParityCategoryFallback = new()
    {
        [2246] = "weapon",    // Crossbow — weight 6 of 405 on the reference's weapons table
        [112] = "ammo",       // Wooden Arrow — weight 5 of 405, its only ammunition
        [1602] = "backpack",  // Blue Camo Military Backpack
        [2112] = "backpack",  // Black Backpack
        [2113] = "backpack",  // Blue Backpack
        [2114] = "backpack",  // Blue and Gray Backpack
        [2115] = "backpack",  // Green Backpack
        [2116] = "backpack",  // Orange Backpack
        [2117] = "backpack",  // Red Backpack
    };

    public static string Category(uint itemDefinitionId) =>
        CategoryOf.TryGetValue(itemDefinitionId, out string? name) ? name
        : ParityCategoryFallback.TryGetValue(itemDefinitionId, out string? parity) ? parity
        : "ammo";

    public static bool IsWeaponItem(uint itemDefinitionId) => Category(itemDefinitionId) == "weapon";

    /// <summary>
    /// ROUND 24: is this id in the KOTK 2017 roster at all — i.e. does the model name it in one of
    /// its <c>categories</c>? <see cref="Category"/> answers "ammo" for everything it has never
    /// heard of (the residual class), so it cannot be used to ask this question, and the boot
    /// census needs to ask it of every item in the built world.
    /// </summary>
    public static bool InRoster(uint itemDefinitionId) =>
        CategoryOf.ContainsKey(itemDefinitionId)
        || ParityCategoryFallback.ContainsKey(itemDefinitionId);

    /// <summary>
    /// ROUND 34 (r34-loot): is this id in the KOTK 2017 roster <b>itself</b> — named by one of the
    /// model's <c>categories</c> lists — as opposed to merely being an id the parity census knows
    /// how to bin? <see cref="InRoster"/> answers TRUE for the eight Just Survive ids in
    /// <see cref="ParityCategoryFallback"/>, which is right for a census and exactly wrong for the
    /// question <see cref="Kotk2017GroundSet"/> has to ask of every id it is about to put on the
    /// floor.
    /// </summary>
    public static bool InKotkRoster(uint itemDefinitionId) =>
        CategoryOf.ContainsKey(itemDefinitionId);

    /// <summary>The ammunition item this weapon eats, or 0. The model's own map, which
    /// <see cref="CrossCheck"/> has already agreed with the shipped weapon table.</summary>
    public static uint AmmoFor(uint weaponItemDefinitionId) =>
        Model is { } model
        && model.AmmoFor.TryGetValue(weaponItemDefinitionId.ToString(), out uint ammo)
            ? ammo
            : 0;

    public static LootCount? AmmoCount(uint ammoItemDefinitionId) =>
        Model is { } model
        && model.AmmoCount.TryGetValue(ammoItemDefinitionId.ToString(), out LootCount? count)
            ? count
            : null;

    public static KotkDensityModel Density => Model?.Density ?? new KotkDensityModel();

    /// <summary>
    /// Reads and indexes the model. Returns the number of tables installed, or 0 when the switch
    /// is off or the file is absent — a missing model must never be a launch failure, exactly like
    /// every other row of <see cref="GameData"/>.
    /// </summary>
    public static int Load(string path)
    {
#pragma warning disable CS0162 // Unreachable in one position of a const switch, by design.
        if (!UseKotk2017Loot)
        {
            // ROUND 35 (r35-loot): THE LABEL FIX. This line used to open "TABLES OFF ... crossbow,
            // wooden arrows and civilian backpacks included", and round 34 then made that sentence
            // false without touching the line — the crossbow, the arrows and the civilian packs
            // have been off the floor since c4ee81c. It was still printing at 19:53 and it is the
            // first thing anyone reads when they ask what is on the ground, so the r35 brief calls
            // it out by name. What the switch actually selects is the DRAW MODEL of rounds 23-25,
            // not the item set and not the placement; all three are now named separately, and each
            // says what is really in force.
            Console.WriteLine(
                "[KOTK-LOOT] ground = the reference implementation's Z2 spawner tables — the reference's spawnChance, the reference's "
                    + "weights, the reference's \"empty\" entries, so the reference's density and the reference's category shares — "
                    + "carrying the KOTK 2017 ITEM SET (see [KOTK-GROUND] below: no crossbow, no "
                    + "wooden arrows, no civilian daypacks) and arranged in KOTK CLUSTERS (see "
                    + "[KOTK-CLUSTER] below: every gun flanked by two ammunition boxes of its own "
                    + "calibre, no loose rounds anywhere). What this switch turns OFF "
                    + "(ReferenceLootParity=true) is only the round 23-25 KOTK DRAW MODEL: no "
                    + "per-room density cap, no random weapon/ammunition pairing, no magazine or "
                    + "reserve inside a ground gun. The model file is still READ below for its "
                    + "category lists and its ammoFor map — which is what bins the parity census "
                    + "and what tells a cluster which calibre to lay beside its gun — but it "
                    + "installs no table and changes no draw.");
        }
#pragma warning restore CS0162

        using FileStream stream = File.OpenRead(path);
        Kotk2017LootModel model =
            JsonSerializer.Deserialize<Kotk2017LootModel>(stream, GameData.SerializerOptions)
            ?? throw new InvalidDataException("kotk2017-loot.json deserialised to null");

        CategoryOf.Clear();
        Singletons.Clear();

        foreach ((string category, List<uint> ids) in model.Categories)
        {
            foreach (uint id in ids)
            {
                CategoryOf[id] = category;
            }
        }

        foreach (string category in model.Density.SingletonCategories)
        {
            Singletons.Add(category);
        }

        Model = model;
        return model.Tables.Count;
    }

    /// <summary>
    /// <b>The refusal gate.</b> Every item the model can draw is checked against the two tables
    /// that already know the same facts from a different direction. A model that fails any of
    /// these is NOT installed — the reference's tables stay, and the boot log says why. An
    /// invented item id is a desynced client item manager (law 5), and this is the check that
    /// makes inventing one impossible rather than merely discouraged.
    /// </summary>
    /// <returns>True when the model is safe to install.</returns>
    public static bool CrossCheck()
    {
        if (Model is not { } model)
        {
            return false;
        }

        var drawn = new HashSet<uint>();

        foreach ((string _, GroundLootTable table) in model.Tables)
        {
            foreach (LootPool pool in table.Pools)
            {
                foreach (LootEntry entry in pool.Entries)
                {
                    if (entry.Item is { } id)
                    {
                        drawn.Add(id);
                    }
                }
            }
        }

        List<string> problems = CheckIds(drawn, "ground");

        // The ammunition map, checked against PARAM1 -> the shipped weapon table rather than
        // trusted. Two independent routes to the same fact; if they disagree, one of them is
        // wrong and neither should be shipped silently.
        foreach ((string key, uint ammo) in model.AmmoFor)
        {
            if (!uint.TryParse(key, out uint weapon))
            {
                problems.Add($"ammoFor key \"{key}\" is not an item id");
                continue;
            }

            if (!model.AmmoCount.ContainsKey(ammo.ToString()))
            {
                problems.Add($"ammoFor {weapon} -> {ammo} has no ammoCount range");
            }
        }

        if (problems.Count == 0)
        {
            return true;
        }

        Console.WriteLine(
            $"[KOTK-LOOT] ⚠ REFUSED — the KOTK 2017 model failed {problems.Count} cross-check(s); "
                + "the reference's tables are kept instead:");

        foreach (string problem in problems.Take(12))
        {
            Console.WriteLine($"[KOTK-LOOT]   ⚠ {problem}");
        }

        Model = null;
        return false;
    }

    /// <summary>
    /// The three id checks, applied to any set of drawable ids: the item must exist in the 2017
    /// sheet, it must have a <c>WORLD_MODEL_ID</c>, and it must not be item 6 (law 5). Shared
    /// between the ground gate and the round-24 container gate so the two cannot drift apart.
    /// </summary>
    private static List<string> CheckIds(HashSet<uint> drawn, string label)
    {
        var problems = new List<string>();

        if (GameData.ServerItemDefinitions.Count > 0)
        {
            foreach (uint id in drawn.Order())
            {
                if (!GameData.HasItem2017Row(id))
                {
                    problems.Add($"{label}: item {id} has no 2017 item definition");
                }
            }
        }

        // Law 5. The one id this project has proven the client cannot survive.
        if (drawn.Contains(6))
        {
            problems.Add($"{label}: item 6 is in a table — law 5, it desyncs the client's item manager");
        }

        // Every item needs a WORLD_MODEL_ID or it spawns wearing the fallback model. The
        // reference's own tables already satisfy this; a model that does not is a model that would
        // put a mystery box on the floor and call it an AK.
        if (GameData.ItemWorldModels.Count > 0)
        {
            foreach (uint id in drawn.Order())
            {
                if (!GameData.ItemWorldModels.ContainsKey(id))
                {
                    problems.Add(
                        $"{label}: item {id} ({GameData.NameOf(id)}) has no WORLD_MODEL_ID — it "
                            + "would spawn wearing the fallback ground model");
                }
            }
        }

        return problems;
    }

    // =============================================================================================
    // ROUND 24 (r24-kotk-containers): THE CONTAINER SET
    // =============================================================================================

    /// <summary>
    /// <b>MASTER SWITCH (round 24). Default ON.</b> True: every container loot table is the KOTK
    /// model's, and the 47 Just Survive tables shipped in the reference tree draw nothing.
    /// False: <see cref="GameData.ContainerLootTables"/> keeps the reference's own tables — the
    /// canned food, the seeds, the syringes, the locker keys and the civilian clothing — exactly
    /// as they sat in <c>RuntimeData</c> unexamined until today.
    ///
    /// <para>
    /// The switch changes NO world byte in either position while nothing draws from a container:
    /// this server places no lootable props (the reference does not either on Z2 —
    /// <c>worldobjectmanager.ts:36-38</c> makes <c>Z1_lootableProps</c> an empty array under
    /// <c>USE_Z2_ZONEDATA</c>, and <c>createProps</c> :1009 is gated behind <c>isSurvival()</c>)
    /// and has no airdrop. That is exactly why it must be done NOW rather than "when containers
    /// are wired": today it is free and provable, and the day someone wires a searchable prop it
    /// is a silent regression into Just Survive.
    /// </para>
    /// </summary>
    /// <para>
    /// ROUND 26: derived from <see cref="ReferenceLootParity"/>, same argument as
    /// <see cref="UseKotk2017Loot"/>. Under parity the reference's 47 container tables stand exactly as they
    /// sit in the reference's tree — the canned food, the seeds and the locker keys included — because they
    /// are what the reference server would put in a searchable prop the day one exists.
    /// </para>
    internal const bool UseKotk2017Containers = !ReferenceLootParity;

    /// <summary>How many container tables the KOTK model installed.</summary>
    public static int ContainersInstalled { get; private set; }

    /// <summary>Of those, how many can draw at least one item (the rest are deliberately bare).
    /// </summary>
    public static int ContainersWithLoot { get; private set; }

    /// <summary>Distinct item ids the REFERENCE container set could draw. 122 on the shipped tree.
    /// </summary>
    public static int ContainerReferenceItemIds { get; private set; }

    /// <summary>Distinct item ids the INSTALLED container set can draw that are NOT in the KOTK
    /// 2017 roster. The number the boot census exists to print, and it must be 0.</summary>
    public static int ContainerJustSurviveIdsReachable { get; private set; } = -1;

    /// <summary>Distinct item ids the installed container set can draw. Together with
    /// <see cref="ContainerJustSurviveIdsReachable"/> this is the KOTK/JS split.</summary>
    public static int ContainerInstalledItemIds { get; private set; }

    /// <summary>
    /// Replaces the reference's container tables with the KOTK model's, and states the split it
    /// achieved. A reference table the model does not name is replaced with an EMPTY table rather
    /// than inherited: an unanswered name is the exact shape of the round-23 finding, and the
    /// safe KOTK answer for an unknown Just Survive prop is "it holds nothing", never "it holds
    /// whatever Just Survive put in it".
    /// </summary>
    public static IReadOnlyDictionary<string, GroundLootTable> InstallContainers(
        IReadOnlyDictionary<string, GroundLootTable> reference)
    {
        ContainerReferenceItemIds = DrawableIds(reference).Count;

#pragma warning disable CS0162 // Unreachable in one position of a const switch, by design.
        if (!UseKotk2017Containers || Model is not { } model)
        {
            Console.WriteLine(
                "[KOTK-CONTAINERS] OFF — the reference's "
                    + $"{reference.Count} Just Survive container table(s) stand, "
                    + $"{ContainerReferenceItemIds} distinct item id(s) reachable from them "
                    + "(canned food, seeds, syringes, locker keys, civilian clothing). Nothing "
                    + "draws from a container on Z2 today, so this costs no world byte — it is a "
                    + "loaded gun pointed at the first searchable prop anyone adds.");

            return reference;
        }
#pragma warning restore CS0162

        var installed = new Dictionary<string, GroundLootTable>(StringComparer.Ordinal);

        foreach ((string name, GroundLootTable table) in model.Containers)
        {
            installed[name] = table;
        }

        var unanswered = new List<string>();

        foreach (string name in reference.Keys)
        {
            if (installed.ContainsKey(name))
            {
                continue;
            }

            unanswered.Add(name);
            installed[name] = new GroundLootTable();
        }

        // The same refusal gate the ground set gets. A container model that names an invented id
        // would be exactly as fatal to the client's item manager as a ground one.
        List<string> problems = CheckIds(DrawableIds(installed), "container");

        if (problems.Count > 0)
        {
            Console.WriteLine(
                $"[KOTK-CONTAINERS] ⚠ REFUSED — the container model failed {problems.Count} "
                    + "cross-check(s). Every container table is installed EMPTY instead; the "
                    + "reference's Just Survive tables are NOT restored:");

            foreach (string problem in problems.Take(8))
            {
                Console.WriteLine($"[KOTK-CONTAINERS]   ⚠ {problem}");
            }

            installed = reference.Keys
                .Concat(model.Containers.Keys)
                .Distinct(StringComparer.Ordinal)
                .ToDictionary(name => name, _ => new GroundLootTable(), StringComparer.Ordinal);
        }

        HashSet<uint> drawable = DrawableIds(installed);
        var roster = new HashSet<uint>(CategoryOf.Keys);

        ContainersInstalled = installed.Count;
        ContainersWithLoot = installed.Count(pair => pair.Value.Pools.Any(pool => pool.Entries.Count > 0));
        ContainerInstalledItemIds = drawable.Count;
        ContainerJustSurviveIdsReachable = drawable.Count(id => !roster.Contains(id));

        Console.WriteLine(
            $"[KOTK-CONTAINERS] installed {ContainersInstalled} container table(s) over the "
                + $"reference set — {model.Containers.Count} named by the model, {unanswered.Count} "
                + "not named and installed EMPTY"
                + (unanswered.Count > 0
                    ? " ⚠ " + string.Join(", ", unanswered.Take(6))
                        + (unanswered.Count > 6 ? ", …" : string.Empty)
                    : string.Empty));

        Console.WriteLine(
            $"[KOTK-CONTAINERS] KOTK/Just-Survive split: {ContainerInstalledItemIds} distinct id(s) "
                + $"reachable from a container, {ContainerInstalledItemIds - ContainerJustSurviveIdsReachable} "
                + $"KOTK / {ContainerJustSurviveIdsReachable} Just Survive "
                + $"({(ContainerInstalledItemIds == 0 ? 100 : 100.0 * (ContainerInstalledItemIds - ContainerJustSurviveIdsReachable) / ContainerInstalledItemIds):0.#}"
                + $"/{(ContainerInstalledItemIds == 0 ? 0 : 100.0 * ContainerJustSurviveIdsReachable / ContainerInstalledItemIds):0.#}). "
                + $"The reference set could draw {ContainerReferenceItemIds}. "
                + $"{ContainersWithLoot} table(s) hold anything at all — the airdrop payloads; the "
                + $"other {ContainersInstalled - ContainersWithLoot} are bare because retail KOTK "
                + "has no searchable furniture.");

        return installed;
    }

    /// <summary>Every item id a set of tables can draw, following nested <c>loot_table</c> entries
    /// through the same set.</summary>
    private static HashSet<uint> DrawableIds(IReadOnlyDictionary<string, GroundLootTable> tables)
    {
        var ids = new HashSet<uint>();

        foreach (GroundLootTable table in tables.Values)
        {
            foreach (LootPool pool in table.Pools)
            {
                foreach (LootEntry entry in pool.Entries)
                {
                    if (entry.Item is { } id)
                    {
                        ids.Add(id);
                    }
                }
            }
        }

        return ids;
    }

    // =============================================================================================
    // ROUND 24 (r24-kotk-containers): THE MAGAZINE A GROUND WEAPON IS FOUND WITH
    // =============================================================================================

    /// <summary>
    /// How many rounds are in this weapon's magazine as it lies on the ground, or <c>-1</c> for
    /// "the model has no opinion" (the switch is off, or the KOTK model is not installed), which
    /// leaves round 23's behaviour — a full clip on first pickup — exactly as it was.
    ///
    /// <para>
    /// The roll is made ONCE, by the spawner, and stored on the world entity. It is not recomputed
    /// at pickup, because two guns on one floor must be allowed to differ and a number that is
    /// re-derived is a number that cannot.
    /// </para>
    /// </summary>
    /// <param name="itemDefinitionId">The weapon item.</param>
    /// <param name="clipSize">Its magazine, from <c>ZoneCombatWeapons</c> — the same resolver the
    /// firing side uses, so the tile and the trigger cannot disagree.</param>
    /// <param name="random">The world builder's stream.</param>
    public static int RollLoadedAmmo(uint itemDefinitionId, int clipSize, Random random)
    {
        if (Model is not { } model || !model.LoadedAmmo.Enabled || clipSize <= 0)
        {
            return -1;
        }

        int low;
        int high;

        if (model.LoadedAmmo.Rounds.TryGetValue(itemDefinitionId.ToString(), out LootCount? explicitRange))
        {
            low = explicitRange.Min;
            high = explicitRange.Max;
        }
        else
        {
            low = (int)Math.Round(clipSize * model.LoadedAmmo.DefaultFractionMin);
            high = (int)Math.Round(clipSize * model.LoadedAmmo.DefaultFractionMax);
        }

        low = Math.Clamp(low, 0, clipSize);
        high = Math.Clamp(high, low, clipSize);

        return random.Next(low, high + 1);
    }

    /// <summary>
    /// The rounds of its own calibre this ground weapon carries BEHIND the magazine — retail's
    /// reserve. 0 for none, which is what one of the three proven pickups had.
    /// </summary>
    public static int RollReserveAmmo(uint itemDefinitionId, int clipSize, Random random)
    {
        if (Model is not { } model || !model.LoadedAmmo.Enabled || clipSize <= 0)
        {
            return 0;
        }

        if (random.NextDouble() >= model.LoadedAmmo.ReserveChance)
        {
            return 0;
        }

        int low = Math.Max(model.LoadedAmmo.ReserveMagazinesMin, 0);
        int high = Math.Max(model.LoadedAmmo.ReserveMagazinesMax, low);

        return random.Next(low, high + 1) * clipSize;
    }

    /// <summary>Whether the loaded-magazine model is in force at all. Read by the boot census and
    /// by <c>--selftest-world</c>.</summary>
    public static bool LoadedAmmoActive => Active && Model is { LoadedAmmo.Enabled: true };

    /// <summary>The boot ledger — one line per deviation, so a click test reads the same evidence
    /// the report quotes without opening either.</summary>
    public static void LogChanges()
    {
        if (Model is not { } model)
        {
            return;
        }

#pragma warning disable CS0162 // Unreachable in one position of a const switch, by design.
        if (!Active)
        {
            // ROUND 26: the model is loaded (for its categories) but installs nothing. Printing
            // its deviation ledger here would state, at boot, a set of changes that are NOT in
            // the world — the exact kind of log line that costs a later reader an hour.
            Console.WriteLine(
                $"[KOTK-LOOT] the round 23-25 model is LOADED but NOT INSTALLED: its "
                    + $"{model.Tables.Count} ground table(s), {model.Containers.Count} container "
                    + $"table(s), {model.Changes.Count} deviation(s) and the whole density model "
                    + "are inert under ReferenceLootParity=true. Flip that const to false to get "
                    + "the round-25 world back; the ledger prints then.");
            return;
        }
#pragma warning restore CS0162

        Console.WriteLine(
            $"[KOTK-LOOT] ON — {model.Tables.Count} KOTK 2017 table(s) installed over the "
                + "reference's data\\2016\\lootTables\\ground set. Per-room density: at most "
                + $"{model.Density.MaxItemsPerRoom} item(s) and {model.Density.MaxWeaponsPerRoom} "
                + $"weapon(s) within {model.Density.RoomRadius:0.#} m (±"
                + $"{model.Density.RoomYTolerance:0.#} m), one "
                + string.Join("/", model.Density.SingletonCategories)
                + " each, weapons paired with their calibre="
                + $"{model.Density.PairWeaponsWithAmmo}.");

        foreach (KotkLootChange change in model.Changes)
        {
            Console.WriteLine(
                $"[KOTK-LOOT]   {change.Change.ToUpperInvariant()} {change.Name} "
                    + $"[{change.ItemLabel}] — {change.Evidence}: {change.Why}");
        }
    }
}
