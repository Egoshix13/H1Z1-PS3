using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace LoginServer.Data;

/// <summary>
/// Target-client and reference-server data tables loaded once at boot. The exact 1087 item
/// catalogue is packaged with this C# server; bulk world/oracle tables remain optional and are
/// read in place from the TypeScript tree (see <see cref="DataConfig"/>).
///
/// <para>
/// Every table prints a census line — name, row count, milliseconds. That is not decoration: this
/// project's failures are silent, so the boot log is the only evidence that a table with the
/// right NAME also has rows in it. A table that loads as zero rows and a table that was skipped
/// look identical from the outside otherwise, and both produce an empty packet the client
/// accepts without complaint.
/// </para>
/// <para>
/// Most packet writers still use their hand-curated data (<c>Data\itemDefinitions.json</c> and
/// constants in the Zone\* writers). The explicit exception is ground-item
/// <c>ClientNpcComponent</c>, which reads the target catalogue's <c>NAME_ID</c>; its captured-byte
/// regression lives in <c>ZoneReplication.SelfCheck</c>.
/// </para>
/// </summary>
internal static class GameData
{
    /// <summary>True once <see cref="LoadAll"/> has found the tree and loaded at least one
    /// table. False on a machine with no TS checkout — every table below is then empty and the
    /// server runs on its built-in data.</summary>
    public static bool Available { get; private set; }

    // ---- ^-delimited datasheets ---------------------------------------------------------------

    /// <summary>
    /// The FULL item catalogue from the pinned 2017 client, 73 columns. It is loaded from the
    /// compatibility-gated local copy rather than from the optional TypeScript checkout: entity
    /// replication needs its exact IDs even on a self-contained release. The hand-curated
    /// 48-definition <c>Data\itemDefinitions.json</c> remains the only catalogue data the server
    /// sends proactively; this table is read server-side and does not overwrite the client's
    /// own definitions.
    /// </summary>
    public static Datasheet ClientItemDefinitions { get; private set; } =
        Datasheet.Empty(nameof(ClientItemDefinitions));

    /// <summary>account item id -> the item it converts to. The join that turns an owned skin
    /// into a wearable item id.</summary>
    public static Datasheet AcctItemConversions { get; private set; } =
        Datasheet.Empty(nameof(AcctItemConversions));

    /// <summary>The wardrobe's SLOT rows: SLOT_TYPE 1 = gear, 2 = weapons, and the
    /// STATIC_VIEW_LOCATION string each slot's camera viewpoint is requested with.</summary>
    public static Datasheet SkinItemSlot { get; private set; } = Datasheet.Empty(nameof(SkinItemSlot));

    /// <summary>The wardrobe's CATEGORY rows: PROTOTYPE_ITEM_ID per slot, which is the id the
    /// client sends back in the 0xad31 click.</summary>
    public static Datasheet SkinItemSlotItem { get; private set; } =
        Datasheet.Empty(nameof(SkinItemSlotItem));

    // ---- JSON, kept as raw elements ------------------------------------------------------------
    //
    // These four are held as JsonElement rather than unpacked into records. Their field sets are
    // large, only partly understood, and every wave needs a different corner of them — decoding
    // them into a type now would mean guessing at names that the wire will later disagree with,
    // and a guessed name that never gets read is a lie that survives.

    public static IReadOnlyDictionary<uint, JsonElement> ServerItemDefinitions { get; private set; } =
        new Dictionary<uint, JsonElement>();

    /// <summary>The 2016 cut of the same table. Read for ONE column — see
    /// <see cref="DataConfig.ServerItemDefinitions2016"/> and <see cref="ModelNameOf"/>.</summary>
    public static IReadOnlyDictionary<uint, JsonElement> ServerItemDefinitions2016
    {
        get;
        private set;
    } = new Dictionary<uint, JsonElement>();

    public static IReadOnlyDictionary<uint, JsonElement> ContainerDefinitions { get; private set; } =
        new Dictionary<uint, JsonElement>();

    public static IReadOnlyList<JsonElement> LoadoutSlots { get; private set; } = [];

    public static IReadOnlyList<JsonElement> LoadoutSlotItemClasses { get; private set; } = [];

    public static IReadOnlyList<JsonElement> ItemUseOptions { get; private set; } = [];

    // ---- JSON, unpacked ------------------------------------------------------------------------

    public static DynamicAppearanceTable DynamicAppearance { get; private set; } = new();

    /// <summary>Item spawner placements, grouped by actor definition. This is the floor loot.</summary>
    public static IReadOnlyList<WorldActorGroup> WorldItems { get; private set; } = [];

    public static IReadOnlyList<WorldActorGroup> WorldDoors { get; private set; } = [];

    public static IReadOnlyList<VehicleLocation> VehicleLocations { get; private set; } = [];

    /// <summary>
    /// Ground loot tables, keyed by the item-spawner actor definition they belong to — the join
    /// key against <see cref="WorldItems"/>. A Z2 spawner group with no entry here spawns
    /// nothing; that is not an error, it is how the reference filters 166,158 placed positions
    /// down to a playable world.
    /// </summary>
    /// <summary>
    /// <b>ROUND 21 (r21-retail-data) — the KOTK loot question, answered.</b>
    ///
    /// <para>
    /// The brief asked whether our ground loot is "the 2016 survival set or KOTK's". It is
    /// <b>KOTK's, and always has been</b> — by placement rather than by folder. There is no
    /// <c>data/2017/lootTables</c> anywhere on this machine and no <c>GAME_MODE</c> column in any
    /// loot table; what makes a table KOTK's is which spawner the 2017 Z2 map PLACES.
    /// <c>Z2_items.json</c> places seven actor definitions and six of the seven are KOTK/BR:
    /// </para>
    /// <code>
    ///   ItemSpawner_KotK_Gear01.adr                 100,250 instances   spawnChance 12
    ///   ItemSpawner_KotK_Weapons01.adr               47,476             spawnChance 18
    ///   ItemSpawner_KotK_FirstAidKit01.adr            9,152             spawnChance 30
    ///   ItemSpawner_KotK_Backpack01.adr               8,839             spawnChance 25
    ///   ItemSpawnerHospital.adr                         364             spawnChance 50
    ///   ItemSpawner_BattleRoyale_Ammo01.adr              76             spawnChance 60
    ///   ItemSpawner_BattleRoyale_FirstAidKit01.adr        1             spawnChance 100
    /// </code>
    /// <para>
    /// The other 48 files in the directory (<c>ItemSpawnerResidential_Tier00</c>,
    /// <c>ItemSpawner_Weapon_Bat01</c>, <c>ItemSpawner_CannedFood</c>, the
    /// <c>ItemSpawner_Z1_MilitaryBase_*</c> set …) are Z1 SURVIVAL tables that Z2 never places;
    /// they were loaded and then joined to nothing. The derived world is already a pure BR item
    /// set — 33 distinct items, no food, no water, no crafting, no melee junk — and the census
    /// <see cref="Zone.ZoneWorldObjects"/> prints at boot is the proof.
    /// </para>
    /// <para>
    /// True (default) therefore does NOT change the loot: it stops loading the 48 dead tables, so
    /// the boot line says 7 instead of 55 and a future map edit that placed a survival spawner
    /// would fail loudly (an unjoined group) instead of quietly seeding cans of beans into a battle
    /// royale. <c>--dump-world</c> is byte-identical in both positions, and that is the evidence
    /// that the 48 really were dead. False restores the old 55.
    /// </para>
    /// </summary>
    internal const bool UseKotkLootTables = true;

    /// <summary>The seven ground tables the 2017 Z2 map actually places, from a full scan of
    /// <c>Z2_items.json</c>'s <c>actorDefinition</c> values (7 groups, 166,158 instances).</summary>
    private static readonly HashSet<string> KotkGroundTables = new(StringComparer.Ordinal)
    {
        "ItemSpawner_KotK_Weapons01.adr",
        "ItemSpawner_KotK_Gear01.adr",
        "ItemSpawner_KotK_Backpack01.adr",
        "ItemSpawner_KotK_FirstAidKit01.adr",
        "ItemSpawner_BattleRoyale_Ammo01.adr",
        "ItemSpawner_BattleRoyale_FirstAidKit01.adr",
        "ItemSpawnerHospital.adr",
    };

    public static IReadOnlyDictionary<string, GroundLootTable> GroundLootTables { get; private set; } =
        new Dictionary<string, GroundLootTable>();

    /// <summary>
    /// <b>ROUND 24 (r24-kotk-containers).</b> Container loot tables — what a searchable prop or an
    /// airdrop crate holds — keyed as <see cref="DataConfig.ContainerLootTables"/> describes
    /// (<c>Fridge</c>, <c>Weapons_Locker</c>, <c>sub/Desk_military</c>, …).
    ///
    /// <para>
    /// <b>Read it before believing it is empty.</b> The reference's own Z2 branch makes containers
    /// unreachable in TWO independent places — <c>worldobjectmanager.ts:36-38</c> sets
    /// <c>Z1_lootableProps = []</c> when <c>USE_Z2_ZONEDATA</c>, and <c>createProps</c>
    /// (<c>:1009</c>) is gated behind <c>server.isSurvival()</c> — so on KOTK the only consumer
    /// left is <c>createAirdropContainer</c> (<c>:853</c>), which indexes this same dictionary by
    /// one of six names. This server has no airdrop yet and places no lootable props, so nothing
    /// draws from here today; it is loaded so that the set is COUNTABLE and so that
    /// <see cref="Kotk2017Loot"/> can replace it before anything ever does.
    /// </para>
    /// </summary>
    public static IReadOnlyDictionary<string, GroundLootTable> ContainerLootTables
    {
        get;
        private set;
    } = new Dictionary<string, GroundLootTable>();

    /// <summary>The reference's own container tables, as loaded, kept beside the installed set so
    /// the boot census can state the KOTK/Just-Survive split as a measurement rather than a
    /// claim.</summary>
    public static IReadOnlyDictionary<string, GroundLootTable> ReferenceContainerLootTables
    {
        get;
        private set;
    } = new Dictionary<string, GroundLootTable>();

    /// <summary>
    /// item definition id -> <c>WORLD_MODEL_ID</c>, the model an item wears lying on the ground.
    /// Read from the 2016 dump because the 2017 one has no such column at all — see
    /// <see cref="DataConfig.ServerItemDefinitions2016"/>. Items missing from this map fall back
    /// to model 9, exactly as <c>worldobjectmanager.ts:791</c> does.
    /// </summary>
    public static IReadOnlyDictionary<uint, uint> ItemWorldModels { get; private set; } =
        new Dictionary<uint, uint>();

    /// <summary>
    /// One numeric column out of a 2016 item definition (<see cref="ServerItemDefinitions2016"/>),
    /// or <paramref name="fallback"/> when the row or the column is missing. Both are ordinary:
    /// not every id has a 2016 row, and the columns differ by item class.
    ///
    /// <para>
    /// Use it only for columns the 2017 dump does not carry — <c>BULK</c> (the inventory's weight
    /// unit), <c>WORLD_MODEL_ID</c>, <c>PICKUP_EFFECT</c>. Anything the 2017 sheet DOES carry
    /// (models, texture aliases, the KOTK catalogue) must come from the 2017 tables instead: the
    /// 2016 rows are stale for those, which is the whole grey-skins saga.
    /// </para>
    /// </summary>
    /// <summary>
    /// One numeric column out of a <b>2017</b> item definition
    /// (<see cref="ServerItemDefinitions"/>, i.e. <c>ServerItemDefinitions_2017.json</c>) — the cut
    /// that matches client build 1087.
    ///
    /// <para>
    /// This is the one to read for anything the client itself resolves: <c>ITEM_TYPE</c>,
    /// <c>ITEM_CLASS</c>, <c>ACTIVE_EQUIP_SLOT_ID</c>, <c>PASSIVE_EQUIP_SLOT_ID</c>,
    /// <c>FLAG_CAN_EQUIP</c>, and <c>PARAM1</c> (which for a weapon is its WEAPON-definition id and
    /// for a container is its container-definition id). <see cref="ItemColumn"/> answers from the
    /// 2016 dump and is right only for the three columns 2017 dropped.
    /// </para>
    /// </summary>
    /// <summary>Does the 2017 item sheet have a row for this id at all? The first thing
    /// <see cref="Kotk2017Loot.CrossCheck"/> asks of every id a KOTK table can draw: an id with no
    /// row is an invented id, and an invented id desyncs the client's item manager.</summary>
    public static bool HasItem2017Row(uint itemDefinitionId) =>
        ServerItemDefinitions.ContainsKey(itemDefinitionId);

    public static uint Item2017Column(uint itemDefinitionId, string column, uint fallback = 0) =>
        ServerItemDefinitions.TryGetValue(itemDefinitionId, out JsonElement row)
            && row.TryGetProperty(column, out JsonElement value)
            && value.TryGetUInt32(out uint result)
                ? result
                : fallback;

    public static uint ItemColumn(uint itemDefinitionId, string column, uint fallback = 0) =>
        ServerItemDefinitions2016.TryGetValue(itemDefinitionId, out JsonElement row)
            && row.TryGetProperty(column, out JsonElement value)
            && value.TryGetUInt32(out uint result)
                ? result
                : fallback;

    /// <summary>
    /// The <see cref="JsonDocument"/>s backing every <see cref="JsonElement"/> handed out above.
    /// A JsonElement is a VIEW into its document — disposing the document invalidates it — so the
    /// documents are held for the life of the process on purpose. Do not "fix" this with a using.
    /// </summary>
    private static readonly List<JsonDocument> RetainedDocuments = [];

    /// <summary>Internal (round 23) so <see cref="Kotk2017Loot"/> reads the KOTK model with the
    /// same tolerances every other table here is read with — one place that knows how this
    /// project spells JSON.</summary>
    internal static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    /// <summary>
    /// Loads everything, logging a census line per table. The packaged target item catalogue is
    /// mandatory and may throw after the compatibility gate; optional reference-tree data never
    /// throws out of this method — a missing or malformed table costs that table and is logged.
    /// </summary>
    public static void LoadAll()
    {
        var total = Stopwatch.StartNew();

        // Wire-critical, target-local data. CompatibilityBootstrap has already checked its exact
        // length and SHA-256 before this point, so a malformed or absent sheet is a launch error,
        // not an optional reference-data miss.
        ClientItemDefinitions = Datasheet.Load(
            nameof(ClientItemDefinitions), DataConfig.TargetClientItemDefinitions);
        _clientItemsById = null;
        Console.WriteLine(
            $"[DATA] target ClientItemDefinitions: {ClientItemDefinitions.RowCount:N0} rows / "
                + $"{ClientItemDefinitions.Columns.Count} columns from the packaged 1087 sheet");

        if (!DataConfig.RootExists)
        {
            Console.WriteLine(
                $"[DATA] reference data tree NOT FOUND at {DataConfig.Root} — optional world and "
                    + "oracle tables below are empty; the packaged target item catalogue remains "
                    + "loaded. Set H1Z1_TS_DATA to the reference server's data directory to load "
                    + "the optional tables.");
            return;
        }

        Console.WriteLine($"[DATA] reading in place from {DataConfig.Root}");

        int loaded = 0;
        int skipped = 0;
        long rows = 0;

        void Load(string name, string path, Func<string, int> load)
        {
            // Directories count: GroundLootTables is a folder of one JSON per spawner type, not a
            // single file, and it has to log the same SKIPPED line as everything else when the
            // reference checkout is absent.
            if (!File.Exists(path) && !Directory.Exists(path))
            {
                skipped++;
                Console.WriteLine($"[DATA] {name}: SKIPPED — not found at {path}");
                return;
            }

            var timer = Stopwatch.StartNew();

            try
            {
                int count = load(path);
                timer.Stop();

                loaded++;
                rows += count;
                Console.WriteLine($"[DATA] {name}: {count:N0} rows in {timer.ElapsedMilliseconds:N0} ms");
            }
            catch (Exception ex)
            {
                skipped++;
                Console.WriteLine(
                    $"[DATA] {name}: FAILED after {timer.ElapsedMilliseconds:N0} ms — "
                        + $"{ex.GetType().Name}: {ex.Message}");
            }
        }

        Load(nameof(AcctItemConversions), DataConfig.AcctItemConversions, path =>
        {
            AcctItemConversions = Datasheet.Load(nameof(AcctItemConversions), path);
            return AcctItemConversions.RowCount;
        });

        Load(nameof(SkinItemSlot), DataConfig.SkinItemSlot, path =>
        {
            SkinItemSlot = Datasheet.Load(nameof(SkinItemSlot), path);
            return SkinItemSlot.RowCount;
        });

        Load(nameof(SkinItemSlotItem), DataConfig.SkinItemSlotItem, path =>
        {
            SkinItemSlotItem = Datasheet.Load(nameof(SkinItemSlotItem), path);
            return SkinItemSlotItem.RowCount;
        });

        Load(nameof(ServerItemDefinitions), DataConfig.ServerItemDefinitions, path =>
        {
            ServerItemDefinitions = LoadKeyedObject(path);
            return ServerItemDefinitions.Count;
        });

        Load(nameof(ServerItemDefinitions2016), DataConfig.ServerItemDefinitions2016, path =>
        {
            ServerItemDefinitions2016 = LoadKeyedObject(path);
            return ServerItemDefinitions2016.Count;
        });

        Load(nameof(ContainerDefinitions), DataConfig.ContainerDefinitions, path =>
        {
            ContainerDefinitions = LoadKeyedObject(path);
            return ContainerDefinitions.Count;
        });

        Load(nameof(LoadoutSlots), DataConfig.LoadoutSlots, path =>
        {
            LoadoutSlots = LoadElementArray(path);
            return LoadoutSlots.Count;
        });

        Load(nameof(LoadoutSlotItemClasses), DataConfig.LoadoutSlotItemClasses, path =>
        {
            LoadoutSlotItemClasses = LoadElementArray(path);
            return LoadoutSlotItemClasses.Count;
        });

        Load(nameof(ItemUseOptions), DataConfig.ItemUseOptions, path =>
        {
            ItemUseOptions = LoadElementArray(path);
            return ItemUseOptions.Count;
        });

        Load(nameof(DynamicAppearance), DataConfig.DynamicAppearance, path =>
        {
            DynamicAppearance = LoadJson<DynamicAppearanceTable>(path);

            // Broken out because the three sections fail independently and law 7 turns on the
            // semantic count specifically: sending SHADER_SEMANTIC_DEFINITIONS empty WIPES the
            // client's index, so "did the semantics load" is worth its own line.
            Console.WriteLine(
                $"[DATA]   item appearances {DynamicAppearance.ItemAppearanceDefinitions.Count:N0}, "
                    + $"shader semantics {DynamicAppearance.ShaderSemanticDefinitions.Count:N0}, "
                    + $"shader parameters {DynamicAppearance.ShaderParameterDefinitions.Count:N0}");

            return DynamicAppearance.TotalRows;
        });

        Load(nameof(WorldItems), DataConfig.WorldItems, path =>
        {
            WorldItems = LoadJson<List<WorldActorGroup>>(path);
            Console.WriteLine(
                $"[DATA]   {WorldItems.Count:N0} actor definitions, "
                    + $"{WorldItems.Sum(group => group.Instances.Count):N0} placed instances");
            return WorldItems.Count;
        });

        Load(nameof(WorldDoors), DataConfig.WorldDoors, path =>
        {
            WorldDoors = LoadJson<List<WorldActorGroup>>(path);
            Console.WriteLine(
                $"[DATA]   {WorldDoors.Count:N0} actor definitions, "
                    + $"{WorldDoors.Sum(group => group.Instances.Count):N0} placed instances");
            return WorldDoors.Count;
        });

        Load(nameof(VehicleLocations), DataConfig.VehicleLocations, path =>
        {
            VehicleLocations = LoadJson<List<VehicleLocation>>(path);
            return VehicleLocations.Count;
        });

        // A DIRECTORY rather than a file, so the existence check Load() does is the directory's.
        Load(nameof(GroundLootTables), DataConfig.GroundLootTables, path =>
        {
            var tables = new Dictionary<string, GroundLootTable>(StringComparer.Ordinal);
            var skipped = new List<string>();

            // The key is the file name with ".json" stripped and nothing else — it has to come
            // out as "ItemSpawner_KotK_Gear01.adr", including the .adr, because that is verbatim
            // what Z2_items.json calls the spawner. Path.GetFileNameWithoutExtension would strip
            // ".adr" as well and silently join NOTHING.
            foreach (string file in Directory.EnumerateFiles(path, "*.json"))
            {
                string key = Path.GetFileName(file)[..^".json".Length];

                if (UseKotkLootTables && !KotkGroundTables.Contains(key))
                {
                    skipped.Add(key);
                    continue;
                }

                tables[key] = LoadJson<GroundLootTable>(file);
            }

            GroundLootTables = tables;

            if (UseKotkLootTables)
            {
                Console.WriteLine(
                    $"[DATA] GroundLootTables: KOTK set — {tables.Count} table(s) loaded, "
                        + $"{skipped.Count} Z1-survival table(s) skipped (UseKotkLootTables=true). "
                        + "The skipped ones are NOT placed anywhere on Z2, so this changes no "
                        + "world byte; it makes the KOTK-ness structural instead of accidental.");
            }

            return tables.Count;
        });

        // ---- ROUND 24 (r24-kotk-containers) -----------------------------------------------------
        // The container set, loaded for the first time. RECURSIVE, and the key keeps the relative
        // path: loottablemanager.ts:100-112 names sub\Desk_military.json "sub/Desk_military", and
        // Desk.json defers to exactly that string through a type:"loot_table" entry. Flattening
        // the names would break thirteen nested references silently.
        Load(nameof(ContainerLootTables), DataConfig.ContainerLootTables, path =>
        {
            var tables = new Dictionary<string, GroundLootTable>(StringComparer.Ordinal);

            foreach (string file in Directory.EnumerateFiles(path, "*.json", SearchOption.AllDirectories))
            {
                string key = Path.GetRelativePath(path, file)[..^".json".Length]
                    .Replace('\\', '/');

                tables[key] = LoadJson<GroundLootTable>(file);
            }

            ReferenceContainerLootTables = tables;
            ContainerLootTables = tables;
            return tables.Count;
        });

        // ---- ROUND 23 (r23-kotk-loot) -----------------------------------------------------------
        // Deliberately AFTER GroundLootTables and BEFORE ItemWorldModels is not possible in one
        // pass: the cross-check needs ItemWorldModels to answer "does this item have a ground
        // model". So the model is READ here and INSTALLED below, once every table it depends on
        // is in memory. Two steps, both logged.
        Load("Kotk2017LootModel", DataConfig.Kotk2017LootModel, Kotk2017Loot.Load);

        // ---- ROUND 26 (r26-reference-loot-parity) --------------------------------------------------
        // the reference implementation's measured world. Not a table anything DRAWS from — a yardstick the boot
        // census and --selftest-world hold our built world against.
        Load("ReferenceLootCensus", DataConfig.ReferenceLootCensus, Zone.ZoneLootParity.Load);

        Load(nameof(ItemWorldModels), DataConfig.ServerItemDefinitions2016, path =>
        {
            JsonDocument document = ParseRetained(path);
            var models = new Dictionary<uint, uint>();

            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                if (uint.TryParse(property.Name, out uint id)
                    && property.Value.TryGetProperty("WORLD_MODEL_ID", out JsonElement model)
                    && model.TryGetUInt32(out uint modelId)
                    && modelId != 0)
                {
                    models[id] = modelId;
                }
            }

            ItemWorldModels = models;
            return models.Count;
        });

        // ---- ROUND 23 (r23-kotk-loot): install the KOTK model over the reference's tables ------
        //
        // Every table it needs is now in memory, so the cross-check can run for real. It compares
        // the model against ServerItemDefinitions_2017 (does every id exist), ItemWorldModels
        // (does every id have a ground model) and law 5 (is item 6 anywhere). Only a model that
        // passes all three is installed; a model that fails is discarded and the reference's own
        // tables are kept, so a bad edit to kotk2017-loot.json costs KOTK-ness, never a boot.
        // ROUND 26: `Active` and not `Model is not null` — the model is now READ even under
        // ReferenceLootParity (its category lists are what the parity census bins both worlds
        // into), so "we have a model" no longer means "install it". `Active` is the switch.
        if (Kotk2017Loot.Active && Kotk2017Loot.CrossCheck())
        {
            var installed = new Dictionary<string, GroundLootTable>(StringComparer.Ordinal);
            var unplaced = new List<string>();
            var replaced = new List<string>();

            foreach ((string actor, GroundLootTable table) in Kotk2017Loot.Model!.Tables)
            {
                installed[actor] = table;

                if (GroundLootTables.ContainsKey(actor))
                {
                    replaced.Add(actor);
                }
                else
                {
                    unplaced.Add(actor);
                }
            }

            // A reference table the model does NOT name would silently keep drawing Just Survive
            // items, which is the whole bug. Name it rather than inherit it.
            List<string> abandoned = GroundLootTables.Keys.Where(k => !installed.ContainsKey(k)).ToList();

            GroundLootTables = installed;

            Console.WriteLine(
                $"[KOTK-LOOT] installed {installed.Count} table(s) over the reference set — "
                    + $"{replaced.Count} replaced, {unplaced.Count} not placed on Z2, "
                    + $"{abandoned.Count} reference table(s) dropped"
                    + (abandoned.Count > 0 ? ": " + string.Join(", ", abandoned) : string.Empty));

            Kotk2017Loot.LogChanges();

            // ---- ROUND 24 (r24-kotk-containers) -------------------------------------------------
            // The container set is replaced in the same breath and by the same gate. Every
            // reference table name must be answered by the model — an unanswered name would keep
            // drawing Just Survive the day a container path is wired, which is the whole finding.
            ContainerLootTables = Kotk2017Loot.InstallContainers(ReferenceContainerLootTables);
        }

        // ---- ROUND 34 (r34-loot): the KOTK 2017 GROUND SET ---------------------------------------
        //
        // USER RULING 2026-08-22: the ground loot must be the KOTK 2017 ITEM SET, and the reference's density
        // and category shares may stay. Both halves at once, so this runs LAST and over whatever
        // the block above left in GroundLootTables: it rewrites the seven tables Z2 places with the
        // KOTK roster while keeping each table's spawnChance, "empty" weight and per-category
        // weight totals identical to the reference's — which is the pair of numbers "density and shares" means.
        // It is read here, after ItemWorldModels, because its cross-check needs the world-model
        // join to prove that every id it is about to put on the floor has a model this client can
        // actually draw.
        Load(nameof(Kotk2017GroundSet), DataConfig.Kotk2017GroundSet, Kotk2017GroundSet.Load);

        GroundLootTables = Kotk2017GroundSet.Install(GroundLootTables);

        total.Stop();
        Available = loaded > 0;

        Console.WriteLine(
            $"[DATA] {loaded} table(s) loaded, {skipped} skipped, {rows:N0} rows total "
                + $"in {total.ElapsedMilliseconds:N0} ms");
    }

    /// <summary>
    /// <see cref="ClientItemDefinitions"/> indexed by ID, built on first use. The catalogue is
    /// 2,419 rows and the wardrobe looks items up per click and per dress, so a linear scan would
    /// be a scan too many.
    /// </summary>
    private static Dictionary<uint, string[]>? _clientItemsById;

    private static Dictionary<uint, string[]> ClientItemsById =>
        _clientItemsById ??= ClientItemDefinitions.RowCount > 0
            ? ClientItemDefinitions.ById("ID")
            : [];

    /// <summary>
    /// An item's mesh, resolved the way the reference resolves it (<c>resolveKotkAppearance</c>):
    /// the client's own 2017 datasheet row wins whenever it is NON-EMPTY, the 2016 server
    /// definition is the floor, and an empty answer means "attach nothing".
    ///
    /// <para>
    /// The priority is not a preference, it is a correctness rule with a worked example behind
    /// it. Item 2364: the 2016 defs say <c>Legs_Pants_SkinnyLeg.adr</c> with alias
    /// "whiteanarchy", the client's own 2017 sheet says <c>Legs_Pants_LeggingsNoTint.adr</c> with
    /// "Leggings_Plain" — and "whiteanarchy" is not even a valid variant of the mesh the client
    /// actually attaches. Where the two disagree the 2017 sheet is byte authority. But a blanket
    /// "2017 wins" would UN-RENDER ~450 wearables, because most 2017 rows leave the column blank
    /// (the reference's census: 98 of 713 apparel rows carry a MODEL_NAME).
    /// </para>
    /// <para>
    /// ONE EXCEPTION, and it is a real regression guard: a handful of 2017 rows BAKE the gender
    /// into the string (<c>SurvivorMale_Head_Mask_UncleSam.adr</c>) where the 2016 def carries the
    /// templated <c>Survivor&lt;gender&gt;_...</c>. Both name the same mesh family and the client
    /// ships both halves of the pair, so taking the baked string verbatim would hang the MALE mesh
    /// on every female character. When the two agree modulo the gender token, the TEMPLATED
    /// spelling wins: strictly more general, and it preserves a substitution that already works.
    /// </para>
    /// <para>
    /// The <c>&lt;gender&gt;</c> token is left in place. Substituting it is the caller's job,
    /// because only the caller knows whose body is being dressed.
    /// </para>
    /// </summary>
    public static string ModelNameOf(uint itemDefinitionId)
    {
        string model2017 = ClientColumn(itemDefinitionId, "MODEL_NAME");
        string model2016 = ServerItemDefinitions2016.TryGetValue(itemDefinitionId, out JsonElement row)
            ? StringField(row, "MODEL_NAME") ?? string.Empty
            : string.Empty;

        bool preferTemplated2016 =
            model2017.Length > 0
            && model2016.Length > 0
            && !model2017.Contains("<gender>", StringComparison.Ordinal)
            && model2016.Contains("<gender>", StringComparison.Ordinal)
            && ModelKey(model2017) == ModelKey(model2016);

        if (model2017.Length > 0 && !preferTemplated2016)
        {
            return model2017;
        }

        return model2016;
    }

    /// <summary>
    /// The same resolution, with the <c>&lt;gender&gt;</c> token SPENT — the form every wire
    /// writer wants, because a raw <c>Survivor&lt;gender&gt;_…adr</c> is not a path any asset pack
    /// contains.
    ///
    /// <para>
    /// Round 22. The overload above deliberately leaves the token in place ("substituting it is
    /// the caller's job, because only the caller knows whose body is being dressed") — and three
    /// callers were not doing the job at all (<c>ZoneInventory</c> ×2, <c>ZoneInventoryActions</c>),
    /// putting the literal template on the wire for a picked-up backpack, while the callers that
    /// DID do it (<c>ZoneWardrobe</c> ×2, <c>ZoneMannequin</c>) all hardcoded "Male". This overload
    /// is the one both sets should use. See <see cref="GenderModels"/> for where the gender comes
    /// from and why it comes from there.
    /// </para>
    /// </summary>
    /// <param name="gender">1 male, 2 female — <see cref="GenderModels.GenderOf"/> of the
    /// character's ACTOR MODEL, so the mesh can never disagree with the body it hangs on.</param>
    public static string ModelNameOf(uint itemDefinitionId, uint gender) =>
        GenderModels.Resolve(ModelNameOf(itemDefinitionId), gender, itemDefinitionId);

    /// <summary>
    /// The per-MESH texture variant name, resolved the same way and with the same caveat: an
    /// alias may only travel with its own mesh.
    ///
    /// <para>
    /// The client's own row wins whenever it has one — INCLUDING the literal string "Default",
    /// which some items really do carry, and which retail renders untinted. When the 2017 alias is
    /// empty the 2016 alias is kept ONLY if the 2016 definition described the SAME mesh that
    /// <see cref="ModelNameOf"/> just resolved; otherwise it is the item-2364 bug, an alias the
    /// resolved mesh has no variant for, which the client silently drops back to the base texture.
    /// Everything else answers "Default".
    /// </para>
    /// </summary>
    public static string TextureAliasOf(uint itemDefinitionId)
    {
        string alias2017 = ClientColumn(itemDefinitionId, "TEXTURE_ALIAS");
        if (alias2017.Length > 0)
        {
            return alias2017;
        }

        if (!ServerItemDefinitions2016.TryGetValue(itemDefinitionId, out JsonElement row))
        {
            return "Default";
        }

        string alias2016 = StringField(row, "TEXTURE_ALIAS") ?? string.Empty;
        string model2016 = StringField(row, "MODEL_NAME") ?? string.Empty;

        return alias2016.Length > 0 && ModelKey(model2016) == ModelKey(ModelNameOf(itemDefinitionId))
            ? alias2016
            : "Default";
    }

    /// <summary>
    /// The equipment (rendering) slot the item is worn in. The 2016 definition stays PRIMARY —
    /// the reference checked all 686 shared apparel ids and found ZERO disagreements with the
    /// client's own sheet — and the 2017 row is the fallback for the ids the 2016 file has never
    /// heard of.
    /// </summary>
    public static uint PassiveEquipSlotOf(uint itemDefinitionId)
    {
        if (ServerItemDefinitions2016.TryGetValue(itemDefinitionId, out JsonElement row)
            && row.TryGetProperty("PASSIVE_EQUIP_SLOT_ID", out JsonElement slot)
            && slot.TryGetUInt32(out uint value)
            && value != 0)
        {
            return value;
        }

        return uint.TryParse(
            ClientColumn(itemDefinitionId, "PASSIVE_EQUIP_SLOT_ID"), out uint fallback)
                ? fallback
                : 0;
    }

    /// <summary>The item's display name, for log lines only. Never on the wire.</summary>
    public static string NameOf(uint itemDefinitionId) =>
        ServerItemDefinitions2016.TryGetValue(itemDefinitionId, out JsonElement row2016)
            && StringField(row2016, "NAME") is { Length: > 0 } name2016
                ? name2016
                : ServerItemDefinitions.TryGetValue(itemDefinitionId, out JsonElement row2017)
                    ? StringField(row2017, "NAME") ?? "?"
                    : "?";

    /// <summary>One cell of the client's own 2017 catalogue row, trimmed, or "".</summary>
    public static string ClientColumn(uint itemDefinitionId, string column) =>
        ClientItemsById.TryGetValue(itemDefinitionId, out string[]? row)
            && ClientItemDefinitions.HasColumn(column)
                ? ClientItemDefinitions.String(row, column).Trim()
                : string.Empty;

    /// <summary>
    /// The target client's own localized display-string id for an item. Ground-item
    /// <c>ClientNpcComponent</c> replication consumes this value; zero is not an innocuous
    /// cosmetic fallback there because it leaves the client's world-item identity incomplete.
    /// </summary>
    public static uint NameIdOf(uint itemDefinitionId) =>
        uint.TryParse(
            ClientColumn(itemDefinitionId, "NAME_ID"),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out uint nameId)
                ? nameId
                : 0;

    /// <summary>
    /// Comparison key for two .adr names that may express the gender differently — the 2016 defs
    /// template it while a handful of 2017 rows bake it in. Used to decide whether a 2016 alias
    /// is still meaningful for the mesh actually resolved.
    /// </summary>
    private static string ModelKey(string modelName) =>
        modelName
            .Trim()
            .ToLowerInvariant()
            .Replace("<gender>", string.Empty, StringComparison.Ordinal)
            .Replace("female", string.Empty, StringComparison.Ordinal)
            .Replace("male", string.Empty, StringComparison.Ordinal);

    private static string? StringField(JsonElement row, string name) =>
        row.ValueKind == JsonValueKind.Object
            && row.TryGetProperty(name, out JsonElement value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()?.Trim()
                : null;

    /// <summary>
    /// A JSON object whose KEYS are the row ids — the shape ServerItemDefinitions_2017.json and
    /// ContainerDefinitions.json both use. Held as views into one retained document rather than
    /// cloned per row: 4.9 MB of item definitions is ~4,000 rows, and a detached JsonDocument
    /// each would cost far more than the file.
    /// </summary>
    private static Dictionary<uint, JsonElement> LoadKeyedObject(string path)
    {
        JsonDocument document = ParseRetained(path);
        var byId = new Dictionary<uint, JsonElement>();

        foreach (JsonProperty property in document.RootElement.EnumerateObject())
        {
            if (uint.TryParse(property.Name, out uint id))
            {
                byId[id] = property.Value;
            }
        }

        return byId;
    }

    private static List<JsonElement> LoadElementArray(string path)
    {
        JsonDocument document = ParseRetained(path);
        return [.. document.RootElement.EnumerateArray()];
    }

    private static JsonDocument ParseRetained(string path)
    {
        using FileStream stream = File.OpenRead(path);
        JsonDocument document = JsonDocument.Parse(stream);
        RetainedDocuments.Add(document);
        return document;
    }

    /// <summary>Deserialises straight off the file stream. The 13.7 MB Z2_items.json is the
    /// reason: reading it into a string first would cost 27 MB of UTF-16 before parsing even
    /// starts, and the object graph it produces is a fraction of that.</summary>
    private static T LoadJson<T>(string path)
        where T : new()
    {
        using FileStream stream = File.OpenRead(path);
        return JsonSerializer.Deserialize<T>(stream, SerializerOptions) ?? new T();
    }
}
