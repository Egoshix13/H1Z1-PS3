using System.Text.Json;
using System.Text.Json.Serialization;

namespace LoginServer.Data;

/// <summary>
/// <b>The KOTK 2017 ground-loot model</b> — the shape of <c>Data\kotk\kotk2017-loot.json</c>.
///
/// <para>
/// <b>Why this file exists at all.</b> Round 21 answered "is our ground loot the 2016 survival set
/// or KOTK's?" with "KOTK's, by placement" — Z2 places seven item spawners and six carry KOTK
/// names, so no whitelist was needed. That answer was correct about the SPAWNERS and wrong about
/// what they draw. The tables they draw from are still
/// <c>data\2016\lootTables\ground\*.json</c> — Just Survive's directory, cut for KOTK by hand by
/// the reference project, and never finished:
/// </para>
/// <list type="bullet">
/// <item>the weapons table still draws a <b>Crossbow</b> and <b>Wooden Arrows</b>, which are not in
/// the retail 2017 roster and whose ammunition is a Just Survive crafting item;</item>
/// <item>the backpack table draws <b>five civilian coloured rucksacks</b> alongside the three
/// military ones — the "survival packs" the user named;</item>
/// <item>the <b>R380</b>, retail KOTK's third pistol, is in NO table at all, and neither is its
/// <b>.380 ammunition</b> or the <b>Molotov Cocktail</b>;</item>
/// <item>and nothing anywhere caps how many items land in one room, which is how a single small
/// house room came to hold sixteen (three backpacks, two vests, three revolvers, an M9 and an
/// AK-47) in the 21:16 click test.</item>
/// </list>
///
/// <para>
/// <b>Why the model is DATA and not a C# table.</b> Same reason <c>itemDefinitions.json</c> and
/// <c>weaponDefinitions.json</c> are: the values are bulk, the provenance of each one is the
/// interesting part, and JSON can carry a <c>why</c> string next to every deviation where a C#
/// dictionary would carry a comment that drifts. The <c>changes</c> array in the file is the
/// evidence ledger, and <see cref="Kotk2017Loot.LogChanges"/> prints it at boot so a click test
/// reads the same ledger the report quotes.
/// </para>
///
/// <para>
/// <b>The tables use the reference's own schema</b> (<see cref="GroundLootTable"/>), so
/// <c>ZoneWorldObjects.BuildLoot</c> and <c>ZoneLootTables</c> need no new code path: the model
/// simply REPLACES the seven tables in <c>GameData.GroundLootTables</c>. Everything the resolver
/// does — pool conditions, <c>"empty"</c> entries, nested tables, count ranges — keeps working
/// unchanged, and turning the master switch off restores the reference's tables byte for byte.
/// </para>
/// </summary>
internal sealed class Kotk2017LootModel
{
    [JsonPropertyName("model")]
    public string Model { get; set; } = string.Empty;

    [JsonPropertyName("origin")]
    public string Origin { get; set; } = string.Empty;

    [JsonPropertyName("density")]
    public KotkDensityModel Density { get; set; } = new();

    /// <summary>Category name → the item ids in it. Drives the per-room singleton caps and the
    /// census. Anything not listed is treated as ammunition (the residual class).</summary>
    [JsonPropertyName("categories")]
    public Dictionary<string, List<uint>> Categories { get; set; } = [];

    /// <summary>Weapon item id → the ammunition item id it eats. Independently cross-checked at
    /// boot against <c>ZoneCombatWeapons.ProfileFor</c>, which reaches the same answer through
    /// <c>PARAM1</c> → the shipped weapon table; a disagreement is printed, loudly.</summary>
    [JsonPropertyName("ammoFor")]
    public Dictionary<string, uint> AmmoFor { get; set; } = [];

    /// <summary>Ammunition item id → the stack size a PAIRED spawn rolls. Taken from the same
    /// item's own count range in the reference's tables, so a paired stack is indistinguishable
    /// from a naturally drawn one.</summary>
    [JsonPropertyName("ammoCount")]
    public Dictionary<string, LootCount> AmmoCount { get; set; } = [];

    /// <summary>The evidence ledger: one row per deviation from the reference's tables, each with
    /// its evidence class (PROVEN / UNPROVEN-BY-ABSENCE / DERIVED / REFUSED) and why.</summary>
    [JsonPropertyName("changes")]
    public List<KotkLootChange> Changes { get; set; } = [];

    /// <summary>Actor definition (the <c>Z2_items.json</c> join key, <c>.adr</c> included) → the
    /// table it draws. Same schema as the reference's ground tables.</summary>
    [JsonPropertyName("tables")]
    public Dictionary<string, GroundLootTable> Tables { get; set; } = [];

    /// <summary>
    /// <b>ROUND 24 (r24-kotk-containers).</b> Weapon item id → the rounds already in the magazine
    /// when that weapon is lying on the ground. See
    /// <see cref="Kotk2017Loot.RollLoadedAmmo"/> for how it is rolled and
    /// <c>kotk2017-loot.json</c>'s <c>loadedAmmo.note</c> for the retail measurement behind the
    /// ranges. A weapon with no row here spawns with the fall-back the model's
    /// <c>loadedAmmo.default</c> names.
    /// </summary>
    [JsonPropertyName("loadedAmmo")]
    public KotkLoadedAmmoModel LoadedAmmo { get; set; } = new();

    /// <summary>
    /// <b>ROUND 24 (r24-kotk-containers).</b> The KOTK answer for every container table the
    /// reference ships, keyed exactly as <see cref="GameData.ContainerLootTables"/> keys them
    /// (<c>Fridge</c>, <c>Weapons_Locker</c>, <c>sub/Desk_military</c>, …).
    ///
    /// <para>
    /// A row with an empty <c>pools</c> list is a table that KOTK deliberately gives NOTHING —
    /// that is the honest port for a Just Survive dresser, not an omission, and the <c>why</c>
    /// string on the matching <see cref="Changes"/> row says which evidence retires it. A row
    /// with pools is a container KOTK really reaches: on Z2 that is the airdrop, and only the
    /// airdrop (<c>worldobjectmanager.ts:853 createAirdropContainer</c>).
    /// </para>
    /// </summary>
    [JsonPropertyName("containers")]
    public Dictionary<string, GroundLootTable> Containers { get; set; } = [];
}

/// <summary>
/// <b>The magazine a ground weapon is found with.</b> Round 23 shipped rifles that picked up with
/// a full clip by accident — <c>ZoneCombat.StartWeaponsLoaded</c> hands any weapon the combat
/// system has not seen before <c>profile.ClipSize</c> rounds, and the ItemAdd weapon tail
/// (r23-weapon-tail) reports exactly that number. Nothing about the ITEM ON THE FLOOR had an
/// opinion, so every gun in the world was identical and full.
///
/// <para>
/// This model gives the spawner the opinion. The value it rolls is written onto the world entity,
/// carried through the pickup into <c>ZoneCombat</c>'s runtime, and therefore reported by the
/// existing tail — it FEEDS that path rather than duplicating it.
/// </para>
/// </summary>
internal sealed class KotkLoadedAmmoModel
{
    [JsonPropertyName("note")]
    public string Note { get; set; } = string.Empty;

    /// <summary>Master switch for the whole feature, in data. False restores round 23's behaviour
    /// (every ground weapon reports a full clip on pickup).</summary>
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    /// <summary>Fractions of the weapon's own clip size, used for any weapon with no explicit
    /// row. Expressed as a fraction rather than a round count so a weapon this model has never
    /// heard of still gets a sane magazine.</summary>
    [JsonPropertyName("defaultFractionMin")]
    public double DefaultFractionMin { get; set; } = 0.5;

    [JsonPropertyName("defaultFractionMax")]
    public double DefaultFractionMax { get; set; } = 1.0;

    /// <summary>Weapon item id (as a string key) → an explicit round range. Beats the fractions.
    /// </summary>
    [JsonPropertyName("rounds")]
    public Dictionary<string, LootCount> Rounds { get; set; } = [];

    /// <summary>
    /// The probability that a ground weapon carries a RESERVE stack of its own calibre — the half
    /// of the retail measurement that is not zero. Two of the three proven retail pickups arrived
    /// with a magazine or two behind them (12GA 0/12, AK-47 0/30) and the third with nothing
    /// (AR-15 0/0), with no ammunition pickup in the prompt scan before any of them.
    /// </summary>
    [JsonPropertyName("reserveChance")]
    public double ReserveChance { get; set; }

    /// <summary>How many magazines' worth the reserve stack holds when there is one. The count is
    /// expressed in MAGAZINES rather than rounds so a shotgun gets 6-12 and a rifle 30-60 from one
    /// number, which is exactly the shape of the two observations.</summary>
    [JsonPropertyName("reserveMagazinesMin")]
    public int ReserveMagazinesMin { get; set; } = 1;

    [JsonPropertyName("reserveMagazinesMax")]
    public int ReserveMagazinesMax { get; set; } = 2;
}

/// <summary>
/// The per-room density gate. See <c>ZoneLootTables.KotkRoom</c> for the implementation and
/// <c>Data\kotk\kotk2017-loot.json</c>'s <c>density.note</c> for the retail measurement it is
/// calibrated against.
/// </summary>
internal sealed class KotkDensityModel
{
    [JsonPropertyName("note")]
    public string Note { get; set; } = string.Empty;

    /// <summary>Horizontal radius, world units, of what counts as "one room". 4 m: the reference
    /// spawner positions cluster at 4.23 per 5 x 5 x 3 m cell, so a 4 m ball is one room and not
    /// one house.</summary>
    [JsonPropertyName("roomRadius")]
    public float RoomRadius { get; set; } = 4f;

    /// <summary>Vertical tolerance. 2 m keeps the floor above out of the same room — the exact
    /// complaint in loot-system-report.md §3.3.</summary>
    [JsonPropertyName("roomYTolerance")]
    public float RoomYTolerance { get; set; } = 2f;

    [JsonPropertyName("maxItemsPerRoom")]
    public int MaxItemsPerRoom { get; set; } = 3;

    [JsonPropertyName("maxWeaponsPerRoom")]
    public int MaxWeaponsPerRoom { get; set; } = 2;

    /// <summary>Categories capped at ONE per room. "No three backpacks in one room", in data.
    /// </summary>
    [JsonPropertyName("singletonCategories")]
    public List<string> SingletonCategories { get; set; } = [];

    /// <summary>When a weapon lands in a room with no matching ammunition, convert one unused
    /// spawner position in the same room into a stack of the right calibre.</summary>
    [JsonPropertyName("pairWeaponsWithAmmo")]
    public bool PairWeaponsWithAmmo { get; set; } = true;

    /// <summary>
    /// <b>ROUND 25 (r25-loot-feel). The single largest cause of "a few bullets here and there".</b>
    ///
    /// <para>
    /// Round 23 added the pairing rule when a ground gun carried no ammunition of its own: a gun
    /// with nothing to put in it is a paperweight, so every gun got a loose stack of its calibre
    /// dropped in the same room. Round 24 then ALSO gave two ground guns in three a reserve stack
    /// bundled into the pickup (retail-proven: 12GA 0/12, AK-47 0/30). Nobody removed the first
    /// rule, so a gun was supplied twice — and the loose half of that supply is
    /// <b>8,992 of the world's 16,085 ammunition placements</b>, every one of them occupying a
    /// room slot and a proximity-panel row that a helmet, a vest or a medkit could have had.
    /// </para>
    /// <para>
    /// True (default) makes the two complementary: a gun that already carries a reserve is left
    /// alone, and only the bare ones (the AR-15 at <c>0/0</c>) get a loose stack beside them. That
    /// is also what the retail footage shows — the only loose-ammunition prompt in the whole 4 fps
    /// scan, <c>[F] Take .223 Round</c> (retail/pr_223.jpg), is the calibre of the AR-15
    /// that was taken with an empty reserve. Every gun still gets its calibre exactly once.
    /// </para>
    /// <para>False restores round 24's double supply.</para>
    /// </summary>
    [JsonPropertyName("pairOnlyWhenNoReserve")]
    public bool PairOnlyWhenNoReserve { get; set; } = true;

    /// <summary>
    /// <b>ROUND 24 (r24-kotk-containers). The fix for "cap 3, measured MAX 6".</b>
    ///
    /// <para>
    /// Round 23 asked one question per placement — "how full is the ball around the spot I am
    /// about to use?" — and room balls OVERLAP. A at (0,0), B at (3,0), C at (6,0): each new
    /// placement sees at most two neighbours and is allowed, and B ends up with three items inside
    /// its own 4 m ball plus itself. The boot census measures every ITEM-CENTRED ball, so it read
    /// <b>6</b> against a cap of 3, and the round-23 report explained that away as "geometry, not a
    /// leak". It is a leak: the player standing at B sees B's ball.
    /// </para>
    /// <para>
    /// True (default) makes the rule symmetric — a placement is refused when it would push ANY
    /// already-placed neighbour's own room over the cap. The cap then means what it says and the
    /// measured maximum equals it. False restores round 23's one-sided test exactly.
    /// </para>
    /// </summary>
    [JsonPropertyName("symmetricRoomCap")]
    public bool SymmetricRoomCap { get; set; } = true;

    /// <summary>
    /// <b>ROUND 24 — the cap on the ball the PROXIMITY PANEL lists.</b> A retail room holds up to
    /// six loose items, but they are spread across the floor: the player's panel never lists a
    /// pile. Round 22's complaint was a panel with sixteen rows in it. So the room cap says how
    /// much a room may hold and this one says how much may be in arm's reach of any one spot.
    /// 0 disables it.
    /// <para>
    /// <b>ROUND 25:</b> 3 -> 4. The bound was ours; the reference oracle proves 4 is what this
    /// client is served. In the reference session under out/refsessions/20260821-193623 the
    /// click-proven TS-1087 server sent a <b>302-byte</b> <c>ProximateItems.List</c> at
    /// t=106.261 - <b>four</b> rows - and its <c>config.yaml:5 proximityItemsDistance: 2</c> is
    /// our radius exactly. Its whole distribution over 45 sends is 0x31 / 1x8 / 2x3 / 3x2 / 4x1;
    /// ours over the 19:24 session was 0x26 / 1x31 / 2x20 / 3x5. Our panel was already FULLER
    /// than the reference's, so the panel is not why the loot felt thin - the composition was.
    /// </para>
    /// </summary>
    [JsonPropertyName("maxItemsPerPanel")]
    public int MaxItemsPerPanel { get; set; } = 4;

    /// <summary><c>ZoneProximity</c>'s own radius. The ball this bounds is literally the one the
    /// panel lists.</summary>
    [JsonPropertyName("panelRadius")]
    public float PanelRadius { get; set; } = 2f;

    [JsonPropertyName("panelYTolerance")]
    public float PanelYTolerance { get; set; } = 1f;
}

/// <summary>One row of the evidence ledger. Printed at boot by
/// <see cref="Kotk2017Loot.LogChanges"/>.</summary>
internal sealed class KotkLootChange
{
    [JsonPropertyName("change")]
    public string Change { get; set; } = string.Empty;

    /// <summary>A single id, an array of ids, or null (for a REFUSED row that names no id).
    /// Kept raw because the file uses all three shapes.</summary>
    [JsonPropertyName("item")]
    public JsonElement Item { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("evidence")]
    public string Evidence { get; set; } = string.Empty;

    [JsonPropertyName("why")]
    public string Why { get; set; } = string.Empty;

    public string ItemLabel => Item.ValueKind switch
    {
        JsonValueKind.Number => Item.GetUInt32().ToString(),
        JsonValueKind.Array => string.Join("/", Item.EnumerateArray().Select(x => x.GetUInt32())),
        _ => "-",
    };
}
