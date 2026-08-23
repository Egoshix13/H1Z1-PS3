using System.Text.Json;
using System.Text.Json.Serialization;

namespace LoginServer.Data;

// ---------------------------------------------------------------------------------------------
// dynamicappearance_1087.json — the skin tables. Three sections, joined on
// SHADER_PARAMETER_GROUP_ID:
//
//   ITEM_APPEARANCE_DEFINITIONS   item id  -> model id + shader_parameter_group_id
//   SHADER_SEMANTIC_DEFINITIONS   group id -> which semantic slots that group fills
//   SHADER_PARAMETER_DEFINITIONS  group id -> the values, one row per semantic
//
// The JSON key names are the datasheet COLUMN names and are load-bearing, so every property is
// pinned with [JsonPropertyName] rather than left to a naming policy. See ZoneDynamicAppearance
// for what the wire shape does with these, in particular that ITEM_APPEARANCE_DATA is SIX u32s.
// ---------------------------------------------------------------------------------------------

internal sealed class DynamicAppearanceTable
{
    [JsonPropertyName("ITEM_APPEARANCE_DEFINITIONS")]
    public List<ItemAppearanceDefinition> ItemAppearanceDefinitions { get; set; } = [];

    [JsonPropertyName("SHADER_SEMANTIC_DEFINITIONS")]
    public List<ShaderSemanticDefinition> ShaderSemanticDefinitions { get; set; } = [];

    [JsonPropertyName("SHADER_PARAMETER_DEFINITIONS")]
    public List<ShaderParameterDefinition> ShaderParameterDefinitions { get; set; } = [];

    public int TotalRows =>
        ItemAppearanceDefinitions.Count
            + ShaderSemanticDefinitions.Count
            + ShaderParameterDefinitions.Count;
}

/// <summary>The doubled-id pattern the weapon table also uses: an outer <c>ID</c> and the same id
/// again inside the data object. Both go on the wire.</summary>
internal sealed class ItemAppearanceDefinition
{
    [JsonPropertyName("ID")]
    public uint Id { get; set; }

    [JsonPropertyName("ITEM_APPEARANCE_DATA")]
    public ItemAppearanceData Data { get; set; } = new();
}

internal sealed class ItemAppearanceData
{
    [JsonPropertyName("ID")]
    public uint Id { get; set; }

    [JsonPropertyName("ITEM_ID")]
    public uint ItemId { get; set; }

    [JsonPropertyName("MODEL_ID")]
    public uint ModelId { get; set; }

    [JsonPropertyName("GENDER_ID")]
    public uint GenderId { get; set; }

    /// <summary>Between GENDER_ID and SHADER_PARAMETER_GROUP_ID, and the field the 1080 schema
    /// omits. Dropping it desynchronises the 1087 reader from element #1 — see commit 2c6b5b8.</summary>
    [JsonPropertyName("CLIENT_REQUIREMENT_ID")]
    public uint ClientRequirementId { get; set; }

    [JsonPropertyName("SHADER_PARAMETER_GROUP_ID")]
    public uint ShaderParameterGroupId { get; set; }
}

internal sealed class ShaderSemanticDefinition
{
    [JsonPropertyName("SHADER_PARAMETER_GROUP_ID")]
    public uint ShaderParameterGroupId { get; set; }

    [JsonPropertyName("SHADER_PARAMETER_GROUP")]
    public List<ShaderSemanticEntry> Semantics { get; set; } = [];
}

internal sealed class ShaderSemanticEntry
{
    [JsonPropertyName("SHADER_SEMANTIC_ID")]
    public uint ShaderSemanticId { get; set; }
}

internal sealed class ShaderParameterDefinition
{
    [JsonPropertyName("ID")]
    public uint Id { get; set; }

    [JsonPropertyName("SHADER_PARAMETER_DATA")]
    public ShaderParameterData Data { get; set; } = new();
}

internal sealed class ShaderParameterData
{
    /// <summary>A NAME in the datasheet ("DecalTintShadow"), not the numeric semantic id the
    /// wire carries. Resolving one to the other is the consumer's problem, not the loader's.</summary>
    [JsonPropertyName("SEMANTIC")]
    public string Semantic { get; set; } = string.Empty;

    [JsonPropertyName("FLOAT1_DEFAULT")]
    public float Float1 { get; set; }

    [JsonPropertyName("FLOAT2_DEFAULT")]
    public float Float2 { get; set; }

    [JsonPropertyName("FLOAT3_DEFAULT")]
    public float Float3 { get; set; }

    [JsonPropertyName("FLOAT4_DEFAULT")]
    public float Float4 { get; set; }

    [JsonPropertyName("unknownDword1")]
    public uint UnknownDword1 { get; set; }

    [JsonPropertyName("BOOLEAN_DEFAULT")]
    public bool BooleanDefault { get; set; }

    [JsonPropertyName("TEXTURE_DEFAULT")]
    public string TextureDefault { get; set; } = string.Empty;

    [JsonPropertyName("SHADER_VALUE_TYPE_ID")]
    public uint ShaderValueTypeId { get; set; }
}

// ---------------------------------------------------------------------------------------------
// Z2 world data. Z2_items.json and Z2_doors.json share one shape: an array of actor definitions,
// each with its own array of placed instances. Z2_vehicleLocations.json is a flat array.
//
// Vectors are kept as the raw float arrays the files carry rather than unpacked into named
// fields. position is a vec4 whose w is 1 and rotation's four components are NOT a quaternion in
// these files — the first element is the yaw the reference reads as `orientation`. Naming them
// x/y/z/w here would invite reading the rotation as one.
// ---------------------------------------------------------------------------------------------

internal sealed class WorldActorGroup
{
    [JsonPropertyName("actorDefinition")]
    public string ActorDefinition { get; set; } = string.Empty;

    [JsonPropertyName("instances")]
    public List<WorldInstance> Instances { get; set; } = [];
}

internal sealed class WorldInstance
{
    [JsonPropertyName("position")]
    public float[]? Position { get; set; }

    [JsonPropertyName("rotation")]
    public float[]? Rotation { get; set; }

    /// <summary>Present on doors, absent on item spawners.</summary>
    [JsonPropertyName("scale")]
    public float[]? Scale { get; set; }

    /// <summary>Present on item spawners, absent on doors. NOT a world guid — it is the row's
    /// index within its actor group, and it repeats across groups.</summary>
    [JsonPropertyName("id")]
    public uint Id { get; set; }

    public float X => Position is { Length: > 0 } p ? p[0] : 0f;

    public float Y => Position is { Length: > 1 } p ? p[1] : 0f;

    public float Z => Position is { Length: > 2 } p ? p[2] : 0f;

    /// <summary>Yaw, in radians. The first rotation component — the same one
    /// Z2_vehicleLocations.json spells out as <c>orientation</c>.</summary>
    public float Orientation => Rotation is { Length: > 0 } r ? r[0] : 0f;
}

// ---------------------------------------------------------------------------------------------
// Ground loot tables — data\2016\lootTables\ground\*.json, one file per item-spawner actor.
//
// These decide which of Z2_items.json's 166,158 placed spawner positions actually hold anything:
// a spawner whose actorDefinition has no table here spawns NOTHING AT ALL, and one that does
// still rolls SpawnChance per instance and can then draw an "empty" entry. See
// ZoneWorldObjects.BuildLoot for the derivation and the numbers.
// ---------------------------------------------------------------------------------------------

internal sealed class GroundLootTable
{
    /// <summary>Percent, 0-100. Rolled once per placed spawner instance:
    /// <c>1 + floor(random × 100) &lt;= SpawnChance</c> keeps it (lootspawn.worker.ts:417-418).</summary>
    [JsonPropertyName("spawnChance")]
    public int SpawnChance { get; set; }

    [JsonPropertyName("pools")]
    public List<LootPool> Pools { get; set; } = [];
}

internal sealed class LootPool
{
    /// <summary>
    /// Pool-level gates (POI membership, random chance, elevation band, item density, in-game
    /// hour). EVERY pool of every table that Z2 actually joins to carries an empty list — verified
    /// 2026-08-15 across all seven matched actor definitions, re-verified round 22 and now printed
    /// at boot by <c>ZoneLootTables.SelfCheck</c>.
    ///
    /// <para>
    /// ROUND 22: the evaluator IS ported now (<c>ZoneLootTables.EvaluateConditions</c>, from
    /// <c>lootspawn.worker.ts:245</c>). Before, a conditional pool was included unconditionally
    /// behind a warning; that was correct for the data we load and wrong for any data we do not.
    /// </para>
    /// </summary>
    [JsonPropertyName("conditions")]
    public List<JsonElement> Conditions { get; set; } = [];

    /// <summary>
    /// How many draws this pool contributes (<c>{"min":n,"max":m}</c>). Absent means one. Only the
    /// reference's CONTAINER tables use it today (<c>createContainerLootPlan</c>, worker :472);
    /// ported so a ground table that grows one behaves instead of silently rolling once.
    /// </summary>
    [JsonPropertyName("rolls")]
    public LootCount? Rolls { get; set; }

    [JsonPropertyName("entries")]
    public List<LootEntry> Entries { get; set; } = [];
}

internal sealed class LootEntry
{
    /// <summary>Absent means "item" (<c>entry.type ?? "item"</c>, lootspawn.worker.ts:374).
    /// <c>"empty"</c> resolves to NOTHING and is how a table expresses "this spawner rolled but
    /// came up bare" — it carries real weight (250 of 855 on the KOTK gear table) and dropping
    /// it would over-spawn the world by 40%.</summary>
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("item")]
    public uint? Item { get; set; }

    [JsonPropertyName("weight")]
    public int Weight { get; set; }

    [JsonPropertyName("count")]
    public LootCount? Count { get; set; }

    /// <summary>The table a <c>type: "loot_table"</c> entry defers to. Resolved recursively,
    /// depth-limited to 5 (<c>resolveEntry</c>, lootspawn.worker.ts:368-390).</summary>
    [JsonPropertyName("table")]
    public string? Table { get; set; }

    /// <summary>
    /// The entry's <c>functions</c> block (<c>set_damage</c> / <c>set_count</c> durability rolls)
    /// kept as raw JSON. CARRIED, not applied: a ground item in this server has no per-instance
    /// durability model yet, and parsing the block away would mean rewriting this record the day
    /// one exists. No KOTK ground table uses it — the boot census says so.
    /// </summary>
    [JsonPropertyName("functions")]
    public JsonElement? Functions { get; set; }

    /// <summary>True for the entries that can actually put an item on the ground.</summary>
    public bool IsItem => (Type ?? "item") == "item" && Item is not null;
}

internal sealed class LootCount
{
    [JsonPropertyName("min")]
    public int Min { get; set; }

    [JsonPropertyName("max")]
    public int Max { get; set; }
}

internal sealed class VehicleLocation
{
    [JsonPropertyName("id")]
    public uint Id { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("vehicleId")]
    public uint VehicleId { get; set; }

    [JsonPropertyName("position")]
    public float[]? Position { get; set; }

    [JsonPropertyName("rotation")]
    public float[]? Rotation { get; set; }

    [JsonPropertyName("orientation")]
    public float Orientation { get; set; }

    public float X => Position is { Length: > 0 } p ? p[0] : 0f;

    public float Y => Position is { Length: > 1 } p ? p[1] : 0f;

    public float Z => Position is { Length: > 2 } p ? p[2] : 0f;
}
