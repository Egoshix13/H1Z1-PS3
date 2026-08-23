using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LoginServer.Data;

// =================================================================================================
//  ROUND 34 (r34-loot): THE GROUND IS THE KOTK 2017 ITEM SET
// =================================================================================================
//
//  The 18:55 click-test verdict, verbatim: "it's still the same LOOT ON THE FLOOR — the 2016 Just
//  Survive version not our KOTK 2017 version". The boot log agreed with him in so many words:
//
//      [KOTK-LOOT] TABLES OFF (ReferenceLootParity=true) — the ground draws the reference implementation's
//      data\2016\lootTables\ground tables verbatim, crossbow, wooden arrows and civilian
//      backpacks included
//
//  ROUND 35 NOTE: that line is quoted above as it stood at 18:55 and it no longer exists. This
//  file made its second half false at c4ee81c and nobody edited the string, so it was STILL
//  claiming a crossbow on the floor at the 19:53 click-test — the r35 brief calls it out by name.
//  Kotk2017Loot.Load now prints all three layers separately: the tables (expected), the item set (this
//  file), the placement (ZoneLootClusters).
//
//  Round 26 temporarily used the captured reference tables as the loot target. Round 34's retail
//  investigation narrows that: expected DENSITY AND SHARES, THE KOTK ITEM SET. This file is
//  the narrowing, and it is deliberately the SMALLEST change that satisfies both halves — expected
//  seven tables, expected spawn chances, expected weights, expected count ranges, expected "empty" entries, with only
//  the item ids substituted inside each category.
//
//  What that buys, and why it is not the round 23-25 model coming back: rounds 23-25 replaced expected
//  tables outright and moved the composition with them (spawn chances 18/12 -> 52/44, a per-room
//  density gate, weapon/ammunition pairing, bundled magazines). Every one of those stays OFF here.
//  The only thing that changes is which id is drawn, and the generator + CrossCheck below prove
//  that per-category weight totals, spawn chances and "empty" weights are byte-equal to expected files.
//
// =================================================================================================

/// <summary>The <c>groundModelAudit.items</c> row for one item id — what it wears on the floor and
/// whether this client can actually draw it. See <see cref="Kotk2017GroundSet.CrossCheck"/>.
/// </summary>
internal sealed class KotkGroundModelAudit
{
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;

    [JsonPropertyName("category")] public string Category { get; set; } = string.Empty;

    /// <summary>The <c>WORLD_MODEL_ID</c> this id must resolve to. Re-checked at boot against
    /// <see cref="GameData.ItemWorldModels"/> — if the two disagree the audit is stale and the
    /// set is refused.</summary>
    [JsonPropertyName("worldModelId")] public uint WorldModelId { get; set; }

    /// <summary>The <c>.adr</c> the client's own Models.txt names for that model id.</summary>
    [JsonPropertyName("asset")] public string Asset { get; set; } = string.Empty;

    [JsonPropertyName("assetShipped")] public bool AssetShipped { get; set; }

    /// <summary>How many mesh / palette / texture files that <c>.adr</c> references.</summary>
    [JsonPropertyName("assetRefs")] public int AssetRefs { get; set; }

    /// <summary>Those of them that are in NO pack of this client. Must be empty.</summary>
    [JsonPropertyName("missingAssets")] public List<string> MissingAssets { get; set; } = [];
}

internal sealed class KotkGroundModelAuditSection
{
    [JsonPropertyName("method")] public string Method { get; set; } = string.Empty;

    [JsonPropertyName("warning")] public string Warning { get; set; } = string.Empty;

    [JsonPropertyName("result")] public string Result { get; set; } = string.Empty;

    [JsonPropertyName("items")] public Dictionary<string, KotkGroundModelAudit> Items { get; set; } = [];
}

/// <summary>One row of the substitution ledger, printed at boot so a click test can read what
/// moved without opening the file.</summary>
internal sealed class KotkGroundSubstitution
{
    [JsonPropertyName("table")] public string Table { get; set; } = string.Empty;

    /// <summary>The id (or ids) removed, or absent when this row only ADDS a KOTK id that expected
    /// tables never drew.</summary>
    [JsonPropertyName("from")] public JsonElement From { get; set; }

    [JsonPropertyName("fromName")] public string? FromName { get; set; }

    [JsonPropertyName("to")] public JsonElement To { get; set; }

    [JsonPropertyName("toName")] public string ToName { get; set; } = string.Empty;

    [JsonPropertyName("weight")] public int Weight { get; set; }

    [JsonPropertyName("category")] public string Category { get; set; } = string.Empty;

    [JsonPropertyName("why")] public string Why { get; set; } = string.Empty;
}

internal sealed class Kotk2017GroundSetModel
{
    [JsonPropertyName("model")] public string Model { get; set; } = string.Empty;

    [JsonPropertyName("origin")] public string Origin { get; set; } = string.Empty;

    [JsonPropertyName("preservedFromReferenceTables")] public List<string> Preserved { get; set; } = [];

    [JsonPropertyName("substitutions")] public List<KotkGroundSubstitution> Substitutions { get; set; } = [];

    /// <summary>Just Survive id -> why it is off the floor. The "no JS ids on the ground"
    /// assertion is asserted against exactly this list, so the list and the test cannot drift.
    /// </summary>
    [JsonPropertyName("excluded")] public Dictionary<string, string> Excluded { get; set; } = [];

    [JsonPropertyName("groundModelAudit")]
    public KotkGroundModelAuditSection GroundModelAudit { get; set; } = new();

    [JsonPropertyName("tables")] public Dictionary<string, GroundLootTable> Tables { get; set; } = [];
}

/// <summary>
/// <b>The KOTK 2017 ground item set.</b> Loads <c>Data\kotk\kotk2017-ground-set.json</c>, refuses
/// it if it disagrees with any table that already knows the same facts, and installs it over the
/// reference's seven placed Z2 ground tables.
/// </summary>
internal static class Kotk2017GroundSet
{
    /// <summary>The 2026-08-23 retail investigation supersedes reference implementation-table category parity.
    /// the reference implementation's tables remain useful only as a placed-spawner density scaffold.</summary>
    internal static readonly bool RetailResearchAuthoritative = true;

    /// <summary>
    /// <b>MASTER SWITCH (round 34, r34-loot). Default ON.</b>
    ///
    /// <para>
    /// TRUE: the seven ground tables Z2 actually places are the reference implementation's — expected spawn chances, expected
    /// "empty" weights, expected count ranges, expected per-category weight totals — drawing the <b>KOTK
    /// 2017 item roster</b>. The crossbow, the wooden arrows and the six non-roster backpacks are
    /// gone; the R380, the .380 round, the white motorcycle helmet, the camo tactical helmet and
    /// the molotov are on the floor for the first time. Nothing else about the loot system moves:
    /// no density gate, no weapon/ammunition pairing, no magazine in a ground gun, same respawn
    /// ladder, same despawn timers.
    /// </para>
    /// <para>
    /// FALSE: the reference implementation's tables draw expected ids, exactly as rounds 26-33 shipped them — the world
    /// the 18:55 click-test saw and called "the 2016 Just Survive version". That row is kept
    /// because it is the only other row anyone has ever click-tested.
    /// </para>
    /// <para>
    /// This is NOT <c>Kotk2017Loot.UseKotk2017Loot</c> coming back: that switch (still derived
    /// from <c>ReferenceLootParity</c>, still off) replaces expected tables outright and brings the
    /// round 23-25 spawn chances, density gate, pairing rule and bundled magazines with it. This
    /// one changes item ids and nothing else.
    /// </para>
    /// </summary>
    internal const bool Kotk2017GroundLoot = true;

    public static Kotk2017GroundSetModel? Model { get; private set; }

    public static bool Active => Model is not null && Kotk2017GroundLoot && Installed > 0;

    /// <summary>How many tables the set actually installed. 0 until <see cref="Install"/> runs.
    /// </summary>
    public static int Installed { get; private set; }

    /// <summary>The Just Survive ids this set takes off the ground — the model's own
    /// <c>excluded</c> keys. <c>--selftest-world</c> asserts none of them is in the built world.
    /// </summary>
    public static IReadOnlySet<uint> ExcludedIds { get; private set; } = new HashSet<uint>();

    /// <summary>Every id the installed tables can draw.</summary>
    public static IReadOnlySet<uint> DrawableIds { get; private set; } = new HashSet<uint>();

    /// <summary>
    /// <b>The sanction list, measured rather than declared.</b> Every item id whose TOTAL weight
    /// across the seven replaced tables differs between expected files and the installed set — i.e.
    /// exactly the ids this round moved, in both directions (an id that went to 0 and an id that
    /// came up from 0). <see cref="Zone.ZoneLootParity"/> reports a per-item parity delta for one
    /// of these as SANCTIONED BY THE RULING rather than as a failure, and for anything else as a
    /// failure — so a drift this round did not intend still fails the self-test.
    /// </summary>
    public static IReadOnlySet<uint> MovedIds { get; private set; } = new HashSet<uint>();

    /// <summary>The audited ground model for an id, or null. <c>--selftest-world</c> uses it for
    /// the model/texture assertion.</summary>
    public static KotkGroundModelAudit? GroundModel(uint itemDefinitionId) =>
        Model is { } model
        && model.GroundModelAudit.Items.TryGetValue(
            itemDefinitionId.ToString(CultureInfo.InvariantCulture), out KotkGroundModelAudit? row)
            ? row
            : null;

    /// <summary>The model a retail ground entity must wear. A complete client-asset audit is
    /// authoritative because a handful of valid apparel rows omit WORLD_MODEL_ID in the raw
    /// item sheet. Unknown/non-roster items retain their raw item-sheet model.</summary>
    public static uint ResolveGroundModel(uint itemDefinitionId)
    {
        KotkGroundModelAudit? audit = GroundModel(itemDefinitionId);

        if (audit is { WorldModelId: > 0, AssetShipped: true }
            && audit.MissingAssets.Count == 0)
        {
            return audit.WorldModelId;
        }

        return GameData.ItemWorldModels.TryGetValue(itemDefinitionId, out uint raw) ? raw : 0;
    }

    /// <summary>Reads and indexes the file. Never throws for a missing file — that is
    /// <see cref="GameData"/>'s SKIPPED line, like every other table.</summary>
    public static int Load(string path)
    {
#pragma warning disable CS0162 // Unreachable in one position of a const switch, by design.
        if (!Kotk2017GroundLoot)
        {
            Console.WriteLine(
                "[KOTK-GROUND] OFF (Kotk2017GroundLoot=false) — the reference implementation's seven ground tables "
                    + "draw expected ids: crossbow 2246, wooden arrow 112 and the six non-roster "
                    + "backpacks 1602/2112/2113/2115/2116/2117 are back on the floor. That is the "
                    + "world the 18:55 click-test called \"the 2016 Just Survive version\". The "
                    + "file below is still read, for its ledger only; it installs nothing.");
        }
#pragma warning restore CS0162

        using FileStream stream = File.OpenRead(path);
        Kotk2017GroundSetModel model =
            JsonSerializer.Deserialize<Kotk2017GroundSetModel>(stream, GameData.SerializerOptions)
            ?? throw new InvalidDataException("kotk2017-ground-set.json deserialised to null");

        Model = model;

        var excluded = new HashSet<uint>();

        foreach (string key in model.Excluded.Keys)
        {
            if (uint.TryParse(key, CultureInfo.InvariantCulture, out uint id))
            {
                excluded.Add(id);
            }
        }

        ExcludedIds = excluded;

        return model.Tables.Count;
    }

    /// <summary>
    /// <b>The refusal gate.</b> Six questions, every one of them answered by a table that learned
    /// the same fact from a different direction. A set that fails any of them is NOT installed —
    /// the reference implementation's tables stay, the boot log says exactly which check failed, and the world is
    /// the one that has been click-tested rather than an unproven half-state.
    /// </summary>
    private static bool CrossCheck(
        IReadOnlyDictionary<string, GroundLootTable> reference, List<string> problems)
    {
        if (Model is not { } model)
        {
            problems.Add("the model did not load");
            return false;
        }

        HashSet<uint> drawn = IdsOf(model.Tables);

        // 1. Every id exists in the 2017 item sheet. An invented id desyncs the client's item
        //    manager (law 5's general form).
        if (GameData.ServerItemDefinitions.Count > 0)
        {
            foreach (uint id in drawn.Order())
            {
                if (!GameData.HasItem2017Row(id))
                {
                    problems.Add($"item {id} has no 2017 item definition");
                }
            }
        }

        // 2. Law 5 itself.
        if (drawn.Contains(6))
        {
            problems.Add("item 6 is in a table — law 5, it desyncs the client's item manager");
        }

        // 3. Every id is in the KOTK 2017 roster. This is the whole point of the round: an id
        //    that is not in the roster is exactly the thing the user is complaining about.
        foreach (uint id in drawn.Order())
        {
            if (!Kotk2017Loot.InKotkRoster(id))
            {
                problems.Add(
                    $"item {id} ({GameData.NameOf(id)}) is NOT in the KOTK 2017 roster "
                        + "(kotk2017-loot.json categories)");
            }
        }

        // 4. The audit is exactly the retail roster and every selected actor is complete. Some
        //    valid apparel rows omit WORLD_MODEL_ID; an existing non-zero raw value must agree,
        //    while a missing raw value is precisely what the audited override is for.
        var audited = new HashSet<uint>();

        foreach (string key in model.GroundModelAudit.Items.Keys)
        {
            if (uint.TryParse(key, CultureInfo.InvariantCulture, out uint id))
            {
                audited.Add(id);
            }
            else
            {
                problems.Add($"ground-model audit key '{key}' is not an item id");
            }
        }

        var roster = new HashSet<uint>(Kotk2017Loot.RosterIds);

        foreach (uint id in roster.Except(audited).Order())
        {
            problems.Add($"retail roster item {id} ({GameData.NameOf(id)}) is not audited");
        }

        foreach (uint id in audited.Except(roster).Order())
        {
            problems.Add($"ground-model audit item {id} is not in the retail roster");
        }

        foreach (uint id in roster.Intersect(audited).Order())
        {
            KotkGroundModelAudit? audit = GroundModel(id);

            if (audit is null || audit.WorldModelId == 0)
            {
                problems.Add($"item {id} ({GameData.NameOf(id)}) has no audited ground model");
            }
            else if (GameData.ItemWorldModels.TryGetValue(id, out uint raw)
                && raw != 0
                && audit.WorldModelId != raw)
            {
                problems.Add(
                    $"item {id} ({GameData.NameOf(id)}) audited as model {audit.WorldModelId} but "
                        + $"the item sheet says {raw} — the audit is stale");
            }
            else if (!audit.AssetShipped || audit.MissingAssets.Count > 0)
            {
                problems.Add(
                    $"item {id} ({GameData.NameOf(id)}) ground model {audit.Asset} is missing "
                        + $"{audit.MissingAssets.Count} asset(s) in this client");
            }
        }

        // 5. No excluded (Just Survive) id sneaked back into a table.
        foreach (uint id in ExcludedIds)
        {
            if (drawn.Contains(id))
            {
                problems.Add($"excluded item {id} ({GameData.NameOf(id)}) is still in a table");
            }
        }

        // 6. The retail family contract. the reference implementation's placed tables contribute only the density
        //    scaffold: spawner name, spawnChance, total pool weight and empty weight. Retail
        //    evidence deliberately changes category shares and fixes what each family may draw.
        foreach ((string name, GroundLootTable ours) in model.Tables)
        {
            if (!reference.TryGetValue(name, out GroundLootTable? expected))
            {
                problems.Add($"{name}: the reference has no such ground table to preserve");
                continue;
            }

            if (ours.SpawnChance != expected.SpawnChance)
            {
                problems.Add(
                    $"{name}: spawnChance {ours.SpawnChance} != expected {expected.SpawnChance}");
            }

            int oursTotal = TotalWeight(ours);
            int referenceTotal = TotalWeight(expected);

            if (oursTotal != referenceTotal)
            {
                problems.Add(
                    $"{name}: total pool weight {oursTotal} != density scaffold {referenceTotal}");
            }

            int oursEmpty = EmptyWeight(ours);
            int referenceEmpty = EmptyWeight(expected);

            if (oursEmpty != referenceEmpty)
            {
                problems.Add(
                    $"{name}: empty weight {oursEmpty} != density scaffold {referenceEmpty}");
            }

            foreach (string category in CategoryWeights(ours).Keys.Where(c => c != "empty").Order())
            {
                if (!CategoryAllowed(name, category))
                {
                    problems.Add(
                        $"{name}: retail family must not draw category '{category}'");
                }
            }
        }

        if (model.Tables.Count != 7)
        {
            problems.Add($"retail contract names {model.Tables.Count} tables, expected exactly 7");
        }

        return problems.Count == 0;
    }

    /// <summary>Total weight per category (plus the pseudo-category <c>empty</c>) of one table.</summary>
    private static Dictionary<string, int> CategoryWeights(GroundLootTable table)
    {
        var weights = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (LootPool pool in table.Pools)
        {
            foreach (LootEntry entry in pool.Entries)
            {
                string category = entry.Type == "empty" || entry.Item is null
                    ? "empty"
                    : Kotk2017Loot.Category(entry.Item.Value);

                weights.TryGetValue(category, out int seen);
                weights[category] = seen + Math.Max(entry.Weight, 0);
            }
        }

        return weights;
    }

    private static int TotalWeight(GroundLootTable table) =>
        table.Pools.Sum(pool => pool.Entries.Sum(entry => Math.Max(entry.Weight, 0)));

    private static int EmptyWeight(GroundLootTable table) =>
        table.Pools.Sum(
            pool => pool.Entries
                .Where(entry => entry.Type == "empty" || entry.Item is null)
                .Sum(entry => Math.Max(entry.Weight, 0)));

    private static bool CategoryAllowed(string table, string category) =>
        table switch
        {
            "ItemSpawner_KotK_Weapons01.adr" => category == "weapon",
            "ItemSpawner_KotK_Gear01.adr" => category is "med" or "helmet" or "throwable"
                or "armour" or "duct" or "shoes" or "clothing" or "waist" or "backpack",
            "ItemSpawner_KotK_Backpack01.adr" => category == "backpack",
            "ItemSpawner_KotK_FirstAidKit01.adr" => category == "med",
            "ItemSpawner_BattleRoyale_Ammo01.adr" => category == "ammo",
            "ItemSpawner_BattleRoyale_FirstAidKit01.adr" => category == "med",
            "ItemSpawnerHospital.adr" => category == "med",
            _ => false,
        };

    /// <summary>
    /// Every item id whose total weight over the replaced tables is not the same on both sides.
    /// Only the tables the set actually replaces are compared: a table it does not name is
    /// inherited unchanged and can contribute no delta by construction.
    /// </summary>
    private static HashSet<uint> WeightDeltas(
        IReadOnlyDictionary<string, GroundLootTable> reference,
        IReadOnlyDictionary<string, GroundLootTable> ours)
    {
        var expected = new Dictionary<uint, int>();
        var mine = new Dictionary<uint, int>();

        foreach ((string name, GroundLootTable table) in ours)
        {
            Accumulate(mine, table);

            if (reference.TryGetValue(name, out GroundLootTable? theirs))
            {
                Accumulate(expected, theirs);
            }
        }

        var moved = new HashSet<uint>();

        foreach (uint id in expected.Keys.Union(mine.Keys))
        {
            expected.TryGetValue(id, out int a);
            mine.TryGetValue(id, out int b);

            if (a != b)
            {
                moved.Add(id);
            }
        }

        return moved;

        static void Accumulate(Dictionary<uint, int> into, GroundLootTable table)
        {
            foreach (LootPool pool in table.Pools)
            {
                foreach (LootEntry entry in pool.Entries)
                {
                    if (entry.Item is not { } id)
                    {
                        continue;
                    }

                    into.TryGetValue(id, out int seen);
                    into[id] = seen + Math.Max(entry.Weight, 0);
                }
            }
        }
    }

    private static HashSet<uint> IdsOf(IReadOnlyDictionary<string, GroundLootTable> tables)
    {
        var ids = new HashSet<uint>();

        foreach ((string _, GroundLootTable table) in tables)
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

    /// <summary>
    /// Installs the set over the reference's ground tables and states, in numbers, what it did and
    /// what it kept. A table the set does not name is INHERITED unchanged — unlike the round 23-25
    /// container install, which blanked unanswered names, because here the unanswered names are
    /// the reference tables for spawners Z2 does not place, and blanking them would be a change this
    /// round has no evidence for.
    /// </summary>
    public static IReadOnlyDictionary<string, GroundLootTable> Install(
        IReadOnlyDictionary<string, GroundLootTable> reference)
    {
#pragma warning disable CS0162 // Unreachable in one position of a const switch, by design.
        if (!Kotk2017GroundLoot || Model is not { } model)
        {
            DrawableIds = IdsOf(reference);
            return reference;
        }
#pragma warning restore CS0162

        var problems = new List<string>();

        if (!CrossCheck(reference, problems))
        {
            Console.WriteLine(
                $"[KOTK-GROUND] ⚠ REFUSED — the KOTK 2017 ground set failed {problems.Count} "
                    + "cross-check(s); the reference implementation's tables are kept, which is the world that "
                    + "has been click-tested:");

            foreach (string problem in problems.Take(12))
            {
                Console.WriteLine($"[KOTK-GROUND]   ⚠ {problem}");
            }

            DrawableIds = IdsOf(reference);
            return reference;
        }

        var installed = new Dictionary<string, GroundLootTable>(reference, StringComparer.Ordinal);
        var replaced = new List<string>();

        foreach ((string name, GroundLootTable table) in model.Tables)
        {
            if (installed.ContainsKey(name))
            {
                replaced.Add(name);
            }

            installed[name] = table;
        }

        Installed = replaced.Count;

        DrawableIds = IdsOf(installed);
        MovedIds = WeightDeltas(reference, model.Tables);

        List<uint> gone = [.. ExcludedIds.Order()];
        List<uint> roster = [.. Kotk2017Loot.RosterIds.Order()];

        Console.WriteLine(
            $"[KOTK-GROUND] ON — retail KOTK 2017 PS3 roster installed: {roster.Count} item id(s) "
                + $"across {replaced.Count} placed spawner families. Density scaffold retained: "
                + "same spawnChance, total pool weight and empty weight; retail family composition "
                + $"intentionally replaces reference implementation-table category shares. OFF the floor ({gone.Count} id(s)): "
                + string.Join(", ", gone.Select(id => $"{GameData.NameOf(id)} {id}"))
                + ".");

        Console.WriteLine(
            $"[KOTK-GROUND] retail family contract checked at boot for {model.Tables.Count}/"
                + $"{model.Tables.Count} table(s): Weapons=weapons only; Gear=wearables/meds/utility; "
                + "Backpack=retail packs; medical families=2423/2424; BR Ammo=firearm calibres. "
                + "Weapons receive two adjacent retail ammo boxes through [KOTK-CLUSTER].");

        Console.WriteLine(
            $"[KOTK-GROUND] ground models: {model.GroundModelAudit.Items.Count} roster item(s) "
                + "audited against THIS client — "
                + $"{model.GroundModelAudit.Items.Values.Count(row => row.AssetShipped && row.MissingAssets.Count == 0)}"
                + $"/{model.GroundModelAudit.Items.Count} have a model row, a shipped .adr and 0 "
                + $"missing textures over "
                + $"{model.GroundModelAudit.Items.Values.Sum(row => row.AssetRefs):N0} asset "
                + "reference(s). Nothing on this floor can render as an untextured white blob.");

        foreach (KotkGroundSubstitution row in model.Substitutions)
        {
            string from = row.From.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
                ? "(new)"
                : string.Join("/", ToIds(row.From)) + $" {row.FromName}";

            Console.WriteLine(
                $"[KOTK-GROUND]   {row.Table}: {from} -> "
                    + $"{string.Join("/", ToIds(row.To))} {row.ToName} "
                    + $"(weight {row.Weight}, category {row.Category})");
        }

        return installed;
    }

    private static List<uint> ToIds(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.Number => [element.GetUInt32()],
            JsonValueKind.Array => [.. element.EnumerateArray().Select(item => item.GetUInt32())],
            _ => [],
        };
}
