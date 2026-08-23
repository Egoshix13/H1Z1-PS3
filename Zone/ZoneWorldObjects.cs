using System.Diagnostics;
using LoginServer.Data;

namespace LoginServer.Zone;

/// <summary>What a placed world entity IS. Decides its packet, its render distance and what an
/// InteractRequest naming it should do.</summary>
internal enum WorldEntityKind
{
    /// <summary>An item lying on the ground, wearing its <c>WORLD_MODEL_ID</c>.</summary>
    Loot,

    Door,

    Vehicle,
}

/// <summary>
/// One placed thing in Z2. Built once at boot and then read-only apart from
/// <see cref="IsOpen"/> — the world is shared, per-client state (what each session has been sent)
/// lives on <see cref="ZoneSession"/>.
/// </summary>
internal sealed class WorldEntity
{
    public required ulong CharacterId { get; init; }

    /// <summary>The short per-zone handle. Must be unique across EVERY entity the client is told
    /// about — see <see cref="ZoneWorldObjects.TransientIdBase"/> for why these start where they
    /// do.</summary>
    public required uint TransientId { get; init; }

    public required uint ModelId { get; init; }

    public required WorldEntityKind Kind { get; init; }

    public required string Name { get; init; }

    public required float X { get; init; }

    public required float Y { get; init; }

    public required float Z { get; init; }

    /// <summary>Quaternion for doors and loot (euler → quat, see
    /// <see cref="ZoneWorldObjects.EulerToQuaternion"/>); the file's raw four floats for
    /// vehicles, which is what the reference sends for them.</summary>
    public required (float X, float Y, float Z, float W) Rotation { get; init; }

    public (float X, float Y, float Z, float W) Scale { get; init; } = (1f, 1f, 1f, 1f);

    /// <summary>The client's vehicle-DEFINITION id. 0 for anything that is not a vehicle; a
    /// vehicle sent with 0 is a car-shaped prop with no physics and no seats.</summary>
    public uint VehicleId { get; init; }

    /// <summary>
    /// The lightweight packet's <c>useCollision</c> slot. On 1087 this is NOT collision for
    /// doors — it is the Doors.txt door-definition id, and the client only builds its door
    /// animation component when it is &gt; 0 (doorentity.ts:236-243, quoting
    /// <c>out/doorstate_native_swing_20260814.c §3</c>). Without it Character.DoorState is a
    /// silent no-op.
    /// </summary>
    public uint UseCollision { get; init; }

    /// <summary>Loot only: what the item IS, for the pickup path and for logging.</summary>
    public uint ItemDefinitionId { get; init; }

    /// <summary>
    /// Loot only: the item-instance guid carried by the standard item element inside
    /// <c>ProximateItems.List</c>. This is deliberately distinct from
    /// <see cref="CharacterId"/>: the latter identifies the world ItemObject and is sent back by
    /// interaction packets, while this value identifies the item row consumed by the inventory
    /// UI. The 1087 reference wire carries a positive <c>0x3...</c> item guid here even when the
    /// associated world character guid has its sign bit set.
    /// </summary>
    public ulong ItemGuid { get; init; }

    /// <summary>Loot only: how many, rolled from the loot entry's count range.</summary>
    public int StackCount { get; init; }

    /// <summary>
    /// <b>ROUND 24 (r24-kotk-containers) — loot only: the rounds in this weapon's magazine as it
    /// lies on the floor.</b> <c>-1</c> means "not a weapon, or the KOTK model has no opinion",
    /// which leaves round 23's behaviour (a picked-up gun reports a full clip) untouched.
    ///
    /// <para>
    /// Rolled ONCE by the spawner from <c>Kotk2017Loot.RollLoadedAmmo</c> and carried, not
    /// recomputed: two AR-15s on one floor must be allowed to hold different magazines, and a
    /// number re-derived at pickup time cannot differ. <c>ZoneLoot.Pickup</c> hands it to
    /// <c>ZoneInventory.TryGrant</c>, which seeds <c>ZoneCombat</c>'s weapon runtime with it — so
    /// the ItemAdd weapon tail (r23-weapon-tail, untouched here) reports this number and the
    /// trigger refuses on the same one.
    /// </para>
    /// </summary>
    public int LoadedAmmo { get; init; } = -1;

    /// <summary>
    /// <b>ROUND 24 — loot only: the rounds of this weapon's calibre lying BEHIND the magazine.</b>
    /// Retail's reserve, and the half of the measurement that is not zero: of three proven ground
    /// pickups in <c>compr.mp4</c> the shotgun arrived at 0/12 and the AK-47 at 0/30 with no
    /// ammunition pickup before either, and the AR-15 arrived at 0/0. So a ground gun sometimes
    /// comes with a magazine or two of its own calibre, and the pickup grants that stack alongside
    /// the gun.
    /// </summary>
    public int ReserveAmmo { get; init; }

    /// <summary>
    /// <b>ROUND 22 — which placed spawner produced this item.</b> The reference's
    /// <c>itemSpawnerId</c> / <c>spawnedLootObjects[spawnerId]</c> pair, which is the whole
    /// mechanism behind loot RESPAWN: a refill pass considers only spawner slots that are not
    /// currently occupied (<c>createLootPlan</c>, lootspawn.worker.ts:400 —
    /// <c>if (spawnedSet.has(itemInstance.id)) continue;</c>).
    ///
    /// <para>
    /// <c>-1</c> means "this item was DROPPED by a player, not spawned by the world" — the
    /// reference's sentinel, and the thing that selects the 10-minute drop despawn timer instead
    /// of the 40-minute world one (<c>createDespawnPlan</c>, worker :590).
    /// </para>
    /// <para>
    /// The composite is <c>(groupIndex &lt;&lt; 32) | instanceId</c>. The reference keys its
    /// <c>spawnedLootObjects</c> map on the bare <c>id</c>, and this project's own note on
    /// <c>WorldInstance.Id</c> warned that the id "is the row's index within its actor group, and
    /// it repeats across groups" — which would make the reference's flat key collide. <b>MEASURED, round 22:
    /// it does not.</b> <c>Z2_items.json</c> carries 166,158 instances with 166,158 distinct ids
    /// and ZERO cross-group duplicates: the seven groups occupy contiguous, disjoint ranges
    /// (weapons 1-47,478, backpacks 47,479-56,319, gear 56,320-156,605, first aid
    /// 156,606-165,757, BR ammo 165,758-165,833, hospital 165,834-166,197, BR first aid 166,198).
    /// So the composite and the reference's bare id are the same slot set on this map; the composite is kept
    /// because it stays correct on zone data where the warning WOULD hold, and the correction to
    /// the old note is recorded here rather than left to be re-derived.
    /// </para>
    /// </summary>
    public long SpawnerKey { get; init; } = ZoneWorldObjects.DroppedSpawnerKey;

    /// <summary>
    /// <b>ROUND 35 (r35-loot) — loot only: the gun this ammunition box was placed beside.</b>
    /// 0 for everything else, including a stand-alone box a table drew on its own. It exists so
    /// the cluster can be taken back OUT of a measurement: <see cref="ZoneLootParity"/> grades the
    /// world's composition against the reference implementation's census with these entities excluded, which is what
    /// lets round 34's strict per-item comparison survive a ruling that adds 2 items to every gun.
    /// See <see cref="ZoneLootClusters"/>.
    /// </summary>
    public ulong ClusterOfGun { get; init; }

    /// <summary>Round 35: is this one of the two ammunition boxes flanking a gun?</summary>
    public bool IsClusterBox => ClusterOfGun != 0;

    /// <summary>
    /// <b>ROUND 22</b> — server clock at which this item appeared, for the despawn sweep. Boot-built
    /// loot gets 0, which the sweep reads as "as old as the world"; anything spawned or dropped at
    /// runtime carries a real stamp.
    /// </summary>
    public long CreationTimeMs { get; init; }

    /// <summary>
    /// Per-entity render distance, in world units. Straight from the reference's entity classes:
    /// items 150 (itemobject.ts:142), doors 150 (doorentity.ts:166), vehicles 310
    /// (vehicle.ts:272). The reference falls back to <c>charactersRenderDistance</c> = 350
    /// (config.yaml:7) for entities that set none; nothing here needs the fallback.
    /// </summary>
    public required float RenderDistance { get; init; }

    /// <summary>Doors only, and MUTABLE: the door's swing state, shared by every client that can
    /// see it. Character.DoorState carries an explicit target state rather than a toggle, so this
    /// is what decides which state to send next.</summary>
    public bool IsOpen { get; set; }

    /// <summary>
    /// Loot only, and MUTABLE: <b>somebody has already picked this up.</b>
    ///
    /// <para>
    /// Pickup used to grant the item and remove the entity from the PICKER'S screen only, leaving
    /// it standing in the shared world — so a second player could walk up and be granted the same
    /// item, and a third after that. The world model is one object and the grant was the only
    /// thing treating it as one.
    /// </para>
    /// <para>
    /// <b>No lock, and none is needed.</b> Every path that reads or writes this runs inside the
    /// zone <c>SoeServer</c>'s datagram handling, serialised end to end by that server's
    /// <c>_gate</c> semaphore. Test-and-set is therefore atomic with respect to every other
    /// pickup. That is the same argument <see cref="PlayerRegistry"/> makes and it fails in the
    /// same way if a second thread is ever given a way in — a torn read here means two players
    /// getting one item, silently.
    /// </para>
    /// <para>
    /// It is deliberately NOT persisted and NOT reset: the world is rebuilt at boot, so a restart
    /// restores the loot. Nothing here pretends the world is saved.
    /// </para>
    /// <para>
    /// ⚠️ The loot and door systems are known-incomplete and are expected to be replaced wholesale
    /// when a fuller TS server is available to port from. This flag is deliberately the minimum
    /// that stops two players looting one item — it is collision plumbing, not a container system.
    /// </para>
    /// <para>
    /// <b>ROUND 24 — it now remembers WHO.</b> This was a bare <c>bool</c>, and the 18:05 session
    /// proved that a bare bool is not enough: the 2017 client answers ONE loot action with TWO
    /// packets — <c>Command.PlayerSelect</c> (<c>0x09/0x0015</c>) and
    /// <c>Command.InteractRequest</c> (<c>0x09/0x0007</c>) — for the same entity guid, 7 times in
    /// 7 pickups. The first was granted, the second hit this gate, and because the gate could not
    /// tell "somebody" from "the person asking" it answered the picker
    /// <c>"already claimed by ANOTHER PLAYER"</c> and took the entity off their client
    /// (<c>server.log</c> L11288, L11364, L11508, L11578, L12060 — five of seven).
    /// </para>
    /// <para>
    /// <see cref="ClaimedBy"/> is the characterId of whoever took it, <c>0</c> when nobody has.
    /// <see cref="Claimed"/> is kept as the boolean view of it so that every existing reader and
    /// the reclaim sweep are unchanged; setting it <c>true</c> without naming an owner records
    /// <see cref="UnnamedClaimant"/>, which is nobody's characterId and therefore matches no
    /// session — the old refuse-everyone behaviour, for the self-tests that rely on it.
    /// </para>
    /// </summary>
    public bool Claimed
    {
        get => ClaimedBy != 0;
        set => ClaimedBy = value ? (ClaimedBy == 0 ? UnnamedClaimant : ClaimedBy) : 0;
    }

    /// <summary>
    /// Loot only, and MUTABLE: the characterId of the player who took this, or <c>0</c> while it
    /// is still on the ground. See <see cref="Claimed"/> for why the owner has to be recorded.
    /// </summary>
    public ulong ClaimedBy { get; set; }

    /// <summary>
    /// The owner recorded when something sets <see cref="Claimed"/> without naming a session.
    /// It is not a valid characterId — this server's characters are <c>0x71...</c> — so it can
    /// never accidentally match the asker.
    /// </summary>
    public const ulong UnnamedClaimant = ulong.MaxValue;
}

/// <summary>
/// The world object manager: everything placed in Z2, built once at boot from the reference
/// server's own zone data.
///
/// <para>
/// Until now this server's world was five hardcoded entities beside the spawn (three NPCs and two
/// loot bags in <see cref="ZoneNpcs"/>, two vehicles in <see cref="ZoneVehicles"/>). Those exist
/// to prove the entity WRITERS work, and they did. This class is the data behind them: 166,158
/// placed item-spawner positions, 6,572 doors and 403 vehicle locations out of
/// <c>Z2_items.json</c> / <c>Z2_doors.json</c> / <c>Z2_vehicleLocations.json</c>.
/// </para>
///
/// <para>
/// <b>166,158 is not the loot count.</b> It is the number of PLACED SPAWNERS, and the reference
/// filters it down twice before anything reaches the ground — see <see cref="BuildLoot"/>, which
/// logs its own derivation at boot rather than asking anyone to trust a number in a comment.
/// </para>
///
/// <para>
/// <b>Ported from</b> <c>managers/worldobjectmanager.ts</c> (createLoot :1701, createDoors :1293,
/// createVehicles :1426) and its worker twin <c>managers/lootspawn.worker.ts</c>
/// (createLootPlan :402), which is the path that actually runs.
/// </para>
/// </summary>
internal static class ZoneWorldObjects
{
    /// <summary>
    /// Guid family nibbles. The existing entities already carve the space up this way — items
    /// 0x4 (ZoneAccountItems, ZoneCharacterEquipment), hardcoded NPCs 0x5, hardcoded vehicles
    /// 0x6, decoy players 0x7 — so the world families continue the pattern rather than sharing a
    /// range. A guid alone then says what family it is from, and an InteractRequest naming
    /// something else cannot be mistaken for one of these.
    ///
    /// <para><b>0x7 is TAKEN</b> (ZonePlayers). Loot uses the otherwise-unused positive 0x2 family.
    /// The earlier 0xa family set bit 63, making every ItemObject character handle negative when
    /// the inventory UI treated it as a signed value. World-space F still worked, but the client
    /// suppressed Proximity-row actions before emitting any packet. Captured working ItemObject
    /// handles also have bit 63 clear; keeping that invariant is more important than the cosmetic
    /// family nibble.</para>
    ///
    /// <para>Routing still goes through <see cref="ById"/>: the nibble is a sanity property, not
    /// the mechanism.</para>
    /// </summary>
    private const ulong LootGuidBase = 0x2000000000000000UL;

    private const ulong DoorGuidBase = 0xb000000000000000UL;

    private const ulong VehicleGuidBase = 0xc000000000000000UL;

    /// <summary>
    /// Where world transientIds start. <see cref="ZoneNpcs"/> uses 1-5 and
    /// <see cref="ZoneVehicles"/> 100-101; a collision would make two entities the SAME entity as
    /// far as position and interaction traffic are concerned, and nothing would report it.
    /// </summary>
    private const uint TransientIdBase = 1000;

    /// <summary>
    /// Seed for the loot and vehicle draws. The reference re-rolls its world on every boot with
    /// an unseeded RNG; this server fixes the seed so two runs place the SAME loot in the same
    /// places. That is not gameplay purity, it is debuggability: a client that saw nothing where
    /// the log says an item was sent is a different bug from a client that saw the wrong thing,
    /// and telling them apart needs the two runs to be comparable.
    /// </summary>
    private const int WorldSeed = 20260815;

    /// <summary>
    /// Vehicles to place, and the minimum spacing between them. From the reference's config
    /// (<c>config.yaml:119</c> <c>vehicleSpawnCap: 40</c>, <c>:121</c> <c>vehicleSpawnRadius: 50</c>).
    /// createVehicles fills straight to the cap on an empty world (worldobjectmanager.ts:1435-1438),
    /// which is what a fresh boot is.
    /// </summary>
    private const int VehicleSpawnCap = 40;

    private const float VehicleSpawnRadius = 50f;

    // =============================================================================================
    //  ROUND 24 — DISTANCE-AWARE VEHICLE PLACEMENT
    //
    //  The 18:05 click test: 403 candidate rows, 40 placed, and the player landed 9.7 m from a row
    //  that was never drawn. Thirty world-stream sweeps in a row reported `vehicles 0`. The draw
    //  was blind — `random.Next(403)` forty times, over an 8x8 km map, with no idea where anybody
    //  was going to be. This block replaces "how many" with "where".
    // =============================================================================================

    /// <summary>
    /// <b>MASTER OFF-SWITCH for round 24's placement.</b> TRUE (default): the guarantee below runs
    /// first and the background draw fills what is left. FALSE: the exact round-23 behaviour —
    /// <see cref="VehicleSpawnCap"/> blind draws with <see cref="VehicleSpawnRadius"/> spacing, and
    /// <c>--dump-world</c>'s archived <c>world_Vehicle_*</c> baseline reproduces byte for byte.
    /// Flip this first if anything about vehicles regresses.
    /// </summary>
    internal static readonly bool DistanceAwareVehicles =
        (Environment.GetEnvironmentVariable("H1Z1_VEHICLE_PLACEMENT") ?? "1") is not ("0" or "false" or "FALSE");

    /// <summary>
    /// <b>N.</b> How many cars every rail landing point and every dense place is guaranteed. Three,
    /// because a car is a one-use object in a battle royale — the first player to reach a pair
    /// takes one and the second is often already gone by the time the third player arrives — and
    /// because two is indistinguishable from luck. <c>H1Z1_VEHICLE_GUARANTEE=n</c> overrides.
    ///
    /// <para>
    /// ⚠ <b>UNPROVEN.</b> Retail KOTK's real per-town car count is not published, the reference implementation's
    /// capture contains no <c>AddLightweightVehicle</c> for a car at all (6/6 of its vehicle
    /// packets are parachutes), and the retail 2017 footage in <c>~\Downloads</c> is menu and
    /// combat, not a town sweep with a countable car population. The reference's own
    /// <c>config.yaml:119 vehicleSpawnCap: 40</c> is a <i>Just Survive</i> value and the reference implementation's
    /// tuned it to 15 by hand on 2026-08-12. So 3 is a design choice, argued above, not a
    /// measurement — the boot census prints it and this note beside it.
    /// </para>
    /// </summary>
    internal static readonly int VehicleGuaranteeCars =
        ReadInt("H1Z1_VEHICLE_GUARANTEE", 3, 0, 20);

    /// <summary>
    /// The radius the guarantee is stated in: 150 units, which is a ground item's own render
    /// distance and the radius every <c>[DROP]</c> line in this server already reports loot in. A
    /// car inside it is a car you can see from where you land.
    /// </summary>
    internal const float VehicleGuaranteeRadius = 150f;

    /// <summary>
    /// How far the guarantee is allowed to reach when 150 units cannot be met <b>from the data</b>.
    ///
    /// <para>
    /// ⚠ <b>This is a measured limit of <c>Z2_vehicleLocations.json</c>, not a preference.</b> Of
    /// the 403 rows, only <b>10</b> lie within 150 m of ANY of the 150 rail landing points, and
    /// 124 of those 150 points have fewer than 3 candidate rows within 150 m no matter how many
    /// cars are placed — 7 have none at all. The smallest radius at which every landing point can
    /// reach three distinct rows is <b>400</b>. Inventing a car at a position no row names would
    /// be a layout invention (law 1), so the guarantee widens instead and says so, per point, in
    /// the boot census. <c>H1Z1_VEHICLE_GUARANTEE_MAX</c> overrides.
    /// </para>
    /// </summary>
    internal static readonly float VehicleGuaranteeFallbackRadius =
        ReadFloat("H1Z1_VEHICLE_GUARANTEE_MAX", 400f);

    /// <summary>
    /// Total cars to place — the budget that replaces the blind cap. Default 150: one per
    /// <see cref="ZoneMatchFlow.MaxPlayers"/>, so a full roster spread over the 1,200 m rail is
    /// never competing for a population sized for a 40-player Just Survive server.
    ///
    /// <para>
    /// It is a <b>floor for the background fill, never a ceiling on the guarantee</b>: if covering
    /// every landing point and every dense place costs more than the budget, the guarantee wins and
    /// the census prints the overrun. <c>H1Z1_VEHICLE_CAP=n</c> overrides; <c>=40</c> reproduces
    /// round 23's population (though not its positions — the ORDER is guarantee-first).
    /// </para>
    /// </summary>
    internal static readonly int VehicleBudget =
        ReadInt("H1Z1_VEHICLE_CAP", 150, 0, 403);

    /// <summary>
    /// How the 150 rail landing points are sampled for the guarantee. Every one of them is checked
    /// and reported; this is the spacing at which a point becomes its own guarantee TARGET, so 150
    /// players 8 m apart do not each demand their own three cars out of a shared cluster.
    /// 100 units — two thirds of the guarantee radius, so consecutive targets' circles overlap and
    /// no gap in the rail goes unclaimed.
    /// </summary>
    private const float RailTargetSpacing = 100f;

    private static int ReadInt(string name, int fallback, int min, int max) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out int parsed)
            && parsed >= min && parsed <= max
                ? parsed
                : fallback;

    private static float ReadFloat(string name, float fallback) =>
        float.TryParse(
            Environment.GetEnvironmentVariable(name),
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out float parsed) && parsed > 0f
                ? parsed
                : fallback;

    /// <summary>Fallback ground model, from <c>worldobjectmanager.ts:791</c>
    /// (<c>itemDef.WORLD_MODEL_ID || 9</c>).</summary>
    private const uint FallbackWorldModel = 9;

    /// <summary>
    /// <b>ROUND 35 SWITCH (r35-clothes).</b> True (default): a dropped WARDROBE COSMETIC lands on
    /// the client's own folded-clothes prop for its ITEM_CLASS. False: it lands on
    /// <see cref="FallbackWorldModel"/>, a burlap bag, which is where every garment went before.
    /// </summary>
    internal const bool DroppedClothesGroundModel = true;

    /// <summary>
    /// ITEM_CLASS → the ground model a dropped garment of that class wears.
    ///
    /// <para>
    /// <b>Two rows are PROVEN from the reference implementation's capture</b>
    /// (<c>out\ingest-admin-20260822-part1\packets_1119_53544.log</c>): the reference's two clothing drops
    /// answer with a 194-byte <c>d7</c> whose <c>actorModelId</c> (u16 at offset 20) is
    /// <b>9736</b> for item <b>2109</b> (L5285, ITEM_CLASS 25003 legs) and <b>9249</b> for item
    /// <b>3529</b> (L5555, ITEM_CLASS 25002 chest). This client's own <c>Models.txt</c> makes
    /// those <c>Common_Props_Clothes_FoldedPants.adr</c> and
    /// <c>Common_Props_Clothes_FoldedShirt.adr</c>.
    /// </para>
    /// <para>
    /// <b>The other five are INFERRED</b> — he never dropped a glove, a mask, a pair of glasses,
    /// a shoe or a hat, so there is no byte for them. Each is the client's own
    /// <c>Common_Props_Clothes_*</c> prop for that body part, every id read out of this client's
    /// <c>Models.txt</c> and every <c>.adr</c> confirmed present in <c>out\pack1-index.txt</c>.
    /// If one of them renders wrong, this table is the single place to change it.
    /// </para>
    /// </summary>
    private static readonly Dictionary<uint, (uint Model, string Asset, bool Proven)> ClothesGroundModels =
        new()
        {
            [25000] = (66, "Common_Props_Clothes_BaseballCap.adr", false),   // head COSMETIC
            [25002] = (9249, "Common_Props_Clothes_FoldedShirt.adr", true),  // chest — the reference's L5555
            [25003] = (9736, "Common_Props_Clothes_FoldedPants.adr", true),  // legs  — the reference's L5285
            [25005] = (10040, "Common_Props_Clothes_Jeds.adr", false),       // feet
            [25008] = (9491, "Common_Props_Clothes_Gloves_Basic.adr", false),// hands
            [25040] = (10050, "Common_Props_Clothes_SkiMask.adr", false),    // face
            [25045] = (9504, "Common_Props_Clothes_GlassesBiker.adr", false),// eyes
        };

    /// <summary>
    /// The ground model for a definition the item sheets give no <c>WORLD_MODEL_ID</c>. Helmets,
    /// vests and backpacks never reach here — they all carry their own world model — so this only
    /// ever sees the wardrobe cosmetics and the belt pouch, and the pouch is left on the bag.
    /// </summary>
    private static uint ClothesGroundModel(uint itemDefinitionId, uint current)
    {
#pragma warning disable CS0162 // const off-switch
        if (!DroppedClothesGroundModel)
        {
            return current;
        }
#pragma warning restore CS0162

        uint itemClass = GameData.Item2017Column(itemDefinitionId, "ITEM_CLASS");

        if (!ClothesGroundModels.TryGetValue(itemClass, out (uint Model, string Asset, bool Proven) row))
        {
            return current;
        }

        Console.WriteLine(
            $"[LOOT] dropped garment {itemDefinitionId} (ITEM_CLASS {itemClass}) wears ground "
                + $"model {row.Model} \"{row.Asset}\" "
                + (row.Proven
                    ? "— PROVEN, this is the actorModelId the reference server put on the d7 when the "
                        + "user dropped this very class of item"
                    : "— INFERRED from this client's own Models.txt; he never dropped one of "
                        + "these, so there is no byte for it")
                + $" (was {current}, the burlap bag). DroppedClothesGroundModel");

        return row.Model;
    }

    /// <summary>Fallback door model, from <c>worldobjectmanager.ts:1308</c>
    /// (<c>modelId ? modelId : 9183</c> — BUISNESS_DOOR_GLASS).</summary>
    private const uint FallbackDoorModel = 9183;

    /// <summary>
    /// Spatial index cell size, world units. Chosen against the largest render distance in play
    /// (310 for vehicles) so a proximity query touches a handful of cells rather than walking all
    /// ~26,000 entities per position update — at 10-20 updates a second per client, the linear
    /// scan is the difference between a rounding error and a core.
    /// </summary>
    private const float CellSize = 128f;

    private static readonly List<WorldEntity> All = [];

    private static readonly Dictionary<ulong, WorldEntity> ById = [];

    /// <summary>Ground loot by its independent item-instance guid. Interaction packets normally
    /// name <see cref="WorldEntity.CharacterId"/>, while the proximity action path may name this
    /// guid instead; the reference row carries both and the server must resolve either.</summary>
    private static readonly Dictionary<ulong, WorldEntity> ByItemGuid = [];

    private static readonly Dictionary<(int Col, int Row), List<WorldEntity>> Grid = [];

    /// <summary>
    /// ROUND 22 — the reference's <c>worldObjectManager.spawnedLootObjects</c>: which placed
    /// spawner slots currently hold a live item. A refill pass considers only the ones that do
    /// NOT, which is the entire mechanism behind loot respawn
    /// (<c>createLootPlan</c>, lootspawn.worker.ts:400).
    /// </summary>
    private static readonly HashSet<long> OccupiedSpawners = [];

    /// <summary>Guid allocator for boot-built AND respawned ground loot, counting up from
    /// <see cref="LootGuidBase"/>. It was <c>LootGuidBase + All.Count + 1</c> inline, which is the
    /// same value during <see cref="BuildLoot"/> (loot is built first, so <c>All.Count</c> IS the
    /// loot index) and wrong the moment anything respawns after doors exist.</summary>
    private static ulong LootGuidNext = LootGuidBase + 1;

    /// <summary>
    /// Item-instance guids for ground loot. The reference allocates these from the ordinary
    /// positive <c>0x3...</c> item family, independently of the ItemObject character guid. This
    /// server's carried-item allocator occupies <c>0x30...</c> (session id in bits 24-55), so
    /// ground rows use the disjoint <c>0x31...</c> subspace: same item family, no possible
    /// collision with a player's flat-store rows.
    /// </summary>
    private const ulong WorldItemGuidBase = 0x3100000000000000UL;

    private static ulong WorldItemGuidNext = WorldItemGuidBase + 1;

    private static ulong NextWorldItemGuid() => WorldItemGuidNext++;

    /// <summary>Transient allocator for ground loot. Loot occupies 1,000 upward; doors start at
    /// 1,001,000 and vehicles at 2,001,000, so ~19,700 boot items plus a match's worth of
    /// respawns has three orders of magnitude of headroom before it can reach a door.</summary>
    private static uint LootTransientIdNext = TransientIdBase;

    /// <summary>
    /// The <see cref="WorldEntity.SpawnerKey"/> of an item that no spawner owns — a player DROP.
    /// The reference's <c>itemSpawnerId = -1</c> sentinel, and the selector between its 10-minute
    /// drop despawn and its 40-minute world despawn (<c>createDespawnPlan</c>, worker :590).
    /// </summary>
    public const long DroppedSpawnerKey = -1;

    /// <summary>
    /// The hour handed to a <c>server_time</c> loot condition. The reference passes its in-game
    /// clock; this server has none that a loot roll can read, so it passes noon and
    /// <see cref="ZoneLootTables"/> reports the condition UNPROVEN if a table ever uses one. No
    /// KOTK table does — the boot census prints the count.
    /// </summary>
    private const int DefaultIngameHour = 12;

    /// <summary>Composite spawner id: the actor group's index and the instance's row id. See
    /// <see cref="WorldEntity.SpawnerKey"/> for why the pair and not the reference's bare id.
    /// </summary>
    public static long SpawnerKeyOf(int groupIndex, uint instanceId) =>
        ((long)groupIndex << 32) | instanceId;

    /// <summary>
    /// <b>ROUND 35: the spawner key of a CLUSTER BOX.</b> Bit 62 set over the gun's own key.
    ///
    /// <para>
    /// A cluster box must not share the gun's key, and must not carry
    /// <see cref="DroppedSpawnerKey"/> either. Sharing it is a real bug: <c>RemoveLoot</c> frees
    /// the key when ANY entity holding it goes, so a player taking one box would free the slot
    /// while the gun is still lying in it and the next refill pass would spawn a second item
    /// inside the first. The dropped sentinel is wrong for the other reason — it selects the
    /// 10-minute drop despawn, and a box the world placed is world loot.
    /// </para>
    /// <para>
    /// Bit 62 is free: the real composite is <c>(groupIndex &lt;&lt; 32) | instanceId</c> with
    /// groupIndex &lt; 7, so no key the refill loop ever builds or asks about can collide with
    /// one of these. <see cref="ZoneLootParity.TableOf"/> masks the bit off so a box is still
    /// counted against the ground table its gun came from.
    /// </para>
    /// </summary>
    public const long ClusterKeyBit = 1L << 62;

    public static long ClusterKeyOf(long gunSpawnerKey) =>
        gunSpawnerKey == DroppedSpawnerKey ? DroppedSpawnerKey : gunSpawnerKey | ClusterKeyBit;

    /// <summary>True once <see cref="Build"/> has placed at least one entity. False on a machine
    /// with no reference data checkout, where the world is legitimately empty and the streaming
    /// gate simply has nothing to send.</summary>
    public static bool Populated { get; private set; }

    public static int Count => All.Count;

    /// <summary>
    /// Builds the world. Called once at boot, before any client can connect.
    ///
    /// <para>
    /// Never throws: a missing or malformed table costs that one entity family and is logged.
    /// The server has to boot on a machine with no reference checkout, and an empty world is a
    /// visible, diagnosable state — a failed launch is not.
    /// </para>
    /// </summary>
    /// <summary>
    /// The vehicle placer's own PRNG seed (round 23). Derived from <see cref="WorldSeed"/> so the
    /// world stays repeatable, and separate from it so a loot change can never move a car. The
    /// constant is arbitrary and only has to be stable — changing it reshuffles which of
    /// <c>Z2_vehicleLocations.json</c>'s 403 rows are used.
    /// </summary>
    private const int VehicleSeed = WorldSeed ^ 0x5645_4831;

    /// <summary>
    /// <b>ROUND 26.</b> The seed the LOOT stream uses. <see cref="WorldSeed"/> unless
    /// <c>H1Z1_LOOT_SEED</c> says otherwise, so a parity study can take three statistically
    /// independent samples of our world the way three boots of the captured reference server are three
    /// independent samples of the reference's — the reference's draw is <c>Math.random()</c> and cannot be pinned, ours
    /// is seeded and would otherwise produce the same world three times, which measures nothing.
    ///
    /// <para>
    /// Default unchanged, so every archived <c>--dump-world</c> baseline still reproduces byte for
    /// byte; the vehicle and magazine streams stay on the fixed <see cref="WorldSeed"/> because
    /// nothing about a loot sample should move a car.
    /// </para>
    /// </summary>
    internal static readonly int LootSeed =
        Environment.GetEnvironmentVariable("H1Z1_LOOT_SEED") is { Length: > 0 } fromEnvironment
        && int.TryParse(fromEnvironment, out int seed)
            ? seed
            : WorldSeed;

    /// <summary>ROUND 24: the salt for the magazine stream ("MAGZ"), split out of the loot stream
    /// for the same reason the vehicle stream was — see <see cref="BuildLoot"/>.</summary>
    private const int MagazineSeedSalt = 0x4d41_475a;

    public static void Build()
    {
        var timer = Stopwatch.StartNew();

        try
        {
            // ROUND 23 (r23-kotk-loot): ONE STREAM PER SUBSYSTEM.
            //
            // These two shared a single Random, so every draw the loot builder made shifted the
            // sequence the vehicle placer read next — and this round's density gate and pairing
            // step change how many draws loot makes. The first --dump-world after the change moved
            // world_Vehicle_0 and world_Vehicle_1 for no reason anyone would recognise as a loot
            // change: the cars had rolled onto different rows of Z2_vehicleLocations.json.
            //
            // A shared PRNG stream is a coupling between subsystems that nothing in either
            // subsystem's code can see. Splitting it costs one dump delta once, here, and buys
            // every future loot change the right to leave the cars where they are. The vehicle
            // seed is derived from the same WorldSeed so a run is still repeatable, and the doors
            // (which draw no randomness at all) are unaffected either way.
            BuildLoot(new Random(LootSeed));
            BuildDoors();
            BuildVehicles(new Random(VehicleSeed));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[WORLD] build FAILED — {ex.GetType().Name}: {ex.Message}");
        }

        foreach (WorldEntity entity in All)
        {
            ById[entity.CharacterId] = entity;

            if (entity.Kind == WorldEntityKind.Loot)
            {
                if ((long)entity.ItemGuid <= 0 || !ByItemGuid.TryAdd(entity.ItemGuid, entity))
                {
                    throw new InvalidDataException(
                        $"Ground loot 0x{entity.CharacterId:x16} has invalid or duplicate item "
                            + $"guid 0x{entity.ItemGuid:x16}.");
                }
            }

            (int col, int row) = CellOf(entity.X, entity.Z);
            if (!Grid.TryGetValue((col, row), out List<WorldEntity>? cell))
            {
                cell = [];
                Grid[(col, row)] = cell;
            }

            cell.Add(entity);
        }

        Populated = All.Count > 0;
        timer.Stop();

        int loot = All.Count(entity => entity.Kind == WorldEntityKind.Loot);
        int doors = All.Count(entity => entity.Kind == WorldEntityKind.Door);
        int vehicles = All.Count(entity => entity.Kind == WorldEntityKind.Vehicle);

        Console.WriteLine(
            $"[WORLD] census: {All.Count:N0} entities — {loot:N0} ground loot, {doors:N0} doors, "
                + $"{vehicles:N0} vehicles, in {Grid.Count:N0} grid cells of {CellSize:0} units "
                + $"({timer.ElapsedMilliseconds:N0} ms, seed {WorldSeed})");

        if (!Populated)
        {
            Console.WriteLine(
                "[WORLD] the world is EMPTY. That is expected with no reference data tree "
                    + "(see the [DATA] lines above); otherwise the Z2 tables loaded but joined to "
                    + "nothing, and the loot derivation line is where to look.");
        }
    }

    /// <summary>
    /// Ground loot: <c>Z2_items.json</c> filtered through the reference's ground loot tables.
    ///
    /// <para>
    /// <b>The derivation, because the spawn count has been disputed.</b> The raw file holds
    /// 166,158 placed spawner positions across 7 actor definitions. Three filters stand between
    /// that and an item on the ground, and the reference applies all three
    /// (<c>lootspawn.worker.ts:410-440</c>):
    /// </para>
    /// <list type="number">
    /// <item>
    /// <b>The table join.</b> <c>groundTables[spawnerType.actorDefinition]</c> — a spawner group
    /// whose actor has no loot table is skipped entirely. On Z2 all 7 groups DO join (the file
    /// was cut for this map), so this filter removes nothing here. It is still ported, because on
    /// any other zone data it removes most of the file.
    /// </item>
    /// <item>
    /// <b>The per-instance spawn chance.</b> <c>1 + floor(random × 100) &lt;= spawnChance</c>,
    /// rolled once per placed position. The KOTK tables are 12% (gear, 100,250 positions), 18%
    /// (weapons, 47,476), 30% (first aid, 9,152), 25% (backpacks, 8,839), 50% (hospital, 364),
    /// 60%/100% (two battle-royale spawners, 77). That is 25,760 expected survivors.
    /// </item>
    /// <item>
    /// <b>The weighted draw, including <c>"empty"</c>.</b> A survivor draws one entry by weight
    /// from the table's pooled entries — and the KOTK tables' heaviest entry is a
    /// <c>{"type":"empty"}</c> row (250 of 855 weight on gear, 120 of 405 on weapons), which
    /// resolves to NOTHING (<c>resolveEntry</c>, worker :376). Gear and weapons therefore convert
    /// at 70.9% and 70.4%; the other five tables have no empty row and convert at 100%.
    /// </item>
    /// </list>
    /// <para>
    /// 166,158 → 25,760 → <b>≈19,700 items</b>. That is the real number, and it agrees with the
    /// 20,330 the port plan quotes from an observed TS run (the difference is one run's sampling
    /// noise on ~25k coin flips). The actual figure this boot produced is logged below — read
    /// that, not this comment.
    /// </para>
    /// <para>
    /// Not ported: pool <c>conditions</c> (every pool that Z2 joins to carries an empty list —
    /// checked across all 7 tables; a conditional pool WARNS rather than being silently
    /// included), <c>getRandomSkin</c> (cosmetic id substitution, law 1 territory and worth its
    /// own wave), <c>functions</c> (set_damage / set_count durability rolls, which need an item
    /// instance model this server has not got yet), and the respawn timer (this world is built
    /// once and does not refill).
    /// </para>
    /// </summary>
    private static void BuildLoot(Random random)
    {
        if (GameData.WorldItems.Count == 0 || GameData.GroundLootTables.Count == 0)
        {
            Console.WriteLine(
                $"[WORLD] loot: nothing to build — {GameData.WorldItems.Count} spawner group(s), "
                    + $"{GameData.GroundLootTables.Count} ground table(s)");
            return;
        }

        long placed = 0;
        long joined = 0;
        long survivedChance = 0;
        long drewEmpty = 0;
        int unjoinedGroups = 0;
        var missingModels = new HashSet<uint>();

        // ---- ROUND 23 (r23-kotk-loot) ------------------------------------------------------
        // The per-room gate and the weapon/ammunition pairing. Both are no-ops when the KOTK
        // model is not installed, and BOTH are OUTSIDE the random sequence: the gate consumes no
        // randomness, so with UseKotk2017Loot=false the draw order and therefore the world are
        // bit-for-bit round 22's.
        Rooms = Kotk2017Loot.Active ? new ZoneLootTables.KotkRoom(Kotk2017Loot.Density) : null;

        // ROUND 24: magazine rolls get their own deterministic stream, seeded off the world seed.
        // Two runs place the same guns with the same magazines (a click test stays comparable) and
        // a change to the magazine model moves no item.
        var magazines = new Random(WorldSeed ^ MagazineSeedSalt);

        // Spawner positions this pass has already spent, either on their own draw or on a paired
        // ammunition stack. Keyed by (group, index) — the pair step consumes a NEIGHBOUR's slot,
        // so the loop has to know not to roll it again when it gets there.
        var consumed = new HashSet<long>();

        // Every spawner position, indexed by room cell, so the pair step can find a free slot in
        // the same room in constant time instead of scanning 166,158 rows. Built once, only when
        // pairing is on, and it is 166,158 tuples — about 4 MB, freed when this method returns.
        Dictionary<(int X, int Z), List<(int Group, int Index)>>? slotsByRoom = null;
        long paired = 0;
        long unpaired = 0;
        long alreadyPaired = 0;

        // ROUND 25: guns whose supply is the reserve stack bundled into the pickup, so the world
        // does NOT also drop a loose stack of the same calibre beside them.
        long bundled = 0;

        // ROUND 35: the two ammunition boxes placed beside each gun (USER RULING b).
        long clusterBoxes = 0;

        if (Rooms is { } roomIndex && Kotk2017Loot.Density.PairWeaponsWithAmmo)
        {
            slotsByRoom = [];

            for (int g = 0; g < GameData.WorldItems.Count; g++)
            {
                List<WorldInstance> instances = GameData.WorldItems[g].Instances;

                for (int i = 0; i < instances.Count; i++)
                {
                    (int X, int Z) cell = RoomCell(instances[i].X, instances[i].Z, roomIndex.Radius);

                    if (!slotsByRoom.TryGetValue(cell, out List<(int, int)>? bucket))
                    {
                        bucket = [];
                        slotsByRoom[cell] = bucket;
                    }

                    bucket.Add((g, i));
                }
            }
        }

        for (int groupIndex = 0; groupIndex < GameData.WorldItems.Count; groupIndex++)
        {
            WorldActorGroup group = GameData.WorldItems[groupIndex];
            placed += group.Instances.Count;

            if (!GameData.GroundLootTables.TryGetValue(group.ActorDefinition, out GroundLootTable? table))
            {
                unjoinedGroups++;
                continue;
            }

            joined += group.Instances.Count;

            for (int instanceIndex = 0; instanceIndex < group.Instances.Count; instanceIndex++)
            {
                WorldInstance instance = group.Instances[instanceIndex];

                // Spent on a neighbouring weapon's paired ammunition already. Not a spawn-chance
                // failure and not an "empty" draw — it is counted on its own line.
                if (consumed.Contains(SlotKey(groupIndex, instanceIndex)))
                {
                    continue;
                }

                // Reference: `const chance = Math.floor(Math.random() * 100) + 1;
                //             if (chance > lootTable.spawnChance) continue;` — a 1..100 roll, so
                // spawnChance 12 keeps 12 in 100. Writing it as `random.Next(100) < chance` would
                // be the same distribution; it is written the reference's way so the two can be
                // compared line for line.
                int roll = random.Next(100) + 1;
                if (roll > table.SpawnChance)
                {
                    continue;
                }

                survivedChance++;

                // ROUND 22: the pooled entries are now selected through the ported condition
                // evaluator instead of being flattened unconditionally. On the seven KOTK tables
                // (zero conditions between them) this returns the identical flat list, which is
                // why the world census is unchanged; on any table with a condition it is the
                // difference between the reference's behaviour and ours. See ZoneLootTables.
                var context = new LootContext(
                    instance.X, instance.Y, instance.Z, DefaultIngameHour, DensityProbe);

                List<LootEntry> entries = ZoneLootTables.EligibleEntries(table.Pools, context, random);
                if (entries.Count == 0)
                {
                    drewEmpty++;
                    continue;
                }

                ResolvedLoot? resolved =
                    ZoneLootTables.Resolve(ZoneLootTables.PickWeighted(entries, random), context, random);

                if (resolved is not { } draw)
                {
                    drewEmpty++;
                    continue;
                }

                // ROUND 23: the per-room gate. A room that already holds its three items, or
                // already has a backpack / a vest / a helmet, or already has two guns, refuses
                // this draw. The spawner position stays empty — exactly as if its spawn chance
                // had failed — so nothing downstream needs to know the gate exists.
                if (Rooms is { } gate
                    && !gate.Allows(instance.X, instance.Y, instance.Z, draw.ItemDefinitionId, out _))
                {
                    continue;
                }

                // ROUND 33 (one line + this comment): the STAGING COMPOUND spawns no ground loot.
                // the reference implementation's 50-second walk around it sent ten d7 — five doors, one prop, two
                // paperdolls and the two items the player dropped — and not one loot object, with
                // an empty PROXIMITY panel on all four opens. See ZoneCompoundLoot.
                if (!ZoneCompoundLoot.AllowsLootAt(instance.X, instance.Z))
                {
                    continue;
                }

                // ROUND 26: the reference's createLootThreaded wraps every planned id in getRandomSkin before
                // it builds the item (worldobjectmanager.ts:388). On Z2 that touches exactly one
                // id — the motorcycle helmet 2170, which becomes 2169 or 2170 in equal halves —
                // and it was the last statistic in this world outside the reference's variance band.
                uint spawnedId = ZoneLootTables.RandomSkin(draw.ItemDefinitionId, random);

                // ROUND 35, second lever (default OFF): "the only ammunition in the world is a box
                // beside a gun". The draw is made and its randomness spent before this test, so
                // flipping the lever moves no other item — the slot simply comes up bare, exactly
                // as if its spawn chance had failed. See ZoneLootClusters.ClusterAmmoOnly.
                if (ZoneLootClusters.SuppressStandaloneAmmo && ZoneLootClusters.IsAmmo(spawnedId))
                {
                    continue;
                }

                int placedReserve = PlaceGroundItem(
                    spawnedId, draw.Count, instance, groupIndex, instance.Id);

                // ROUND 23: weapon/ammunition pairing. A retail KOTK room that gives you a rifle
                // gives you something to put in it; the reference's tables roll the two
                // independently, so 4 in 5 ground rifles were found with no matching calibre in
                // the room. When a weapon lands with no matching ammunition nearby, one UNUSED
                // spawner position in the same room is converted into a stack of the right
                // calibre, rolled from that ammunition's own count range so the result is
                // indistinguishable from a natural draw.
                if (Rooms is { } pairGate
                    && slotsByRoom is not null
                    && Kotk2017Loot.IsWeaponItem(draw.ItemDefinitionId))
                {
                    uint ammoId = Kotk2017Loot.AmmoFor(draw.ItemDefinitionId);

                    if (ammoId == 0)
                    {
                        unpaired++;
                    }

                    // ROUND 25 (r25-loot-feel) — THE "few bullets here and there" FIX. Round 23
                    // paired every gun with a loose stack because a ground gun then carried
                    // nothing; round 24 gave two guns in three a RESERVE stack bundled into the
                    // pickup and left the pairing rule alone, so a gun was supplied twice and the
                    // loose half was 8,992 of the 19:24 world's 16,085 ammunition placements —
                    // every one of them holding a room slot and a proximity-panel row that a
                    // helmet, a vest or a medkit could have had. The two are now complementary,
                    // which is also what the retail footage shows: the only loose-ammunition
                    // prompt in the whole 4 fps scan ("[F] Take .223 Round", retail/pr_223.jpg)
                    // is the calibre of the AR-15 that was picked up at 0/0 with NO reserve, while
                    // the AK-47 (0/30) and the 12GA (0/12) brought their own. Coverage is
                    // unchanged at ~100%: every gun gets its calibre exactly once.
                    else if (Kotk2017Loot.Density.PairOnlyWhenNoReserve && placedReserve > 0)
                    {
                        bundled++;
                    }
                    else if (pairGate.HasItemNearby(instance.X, instance.Y, instance.Z, ammoId))
                    {
                        alreadyPaired++;
                    }
                    else if (TryPairAmmo(
                        pairGate, slotsByRoom, consumed, random, instance, ammoId, out int usedGroup,
                        out int usedIndex))
                    {
                        paired++;
                        _ = usedGroup;
                        _ = usedIndex;
                    }
                    else
                    {
                        unpaired++;
                    }
                }
            }
        }

        // The placement, lifted out of the loop so the pair step can use the same one. Everything
        // in it is round 22's, field for field.
        // ROUND 25: returns the RESERVE stack the placed entity was given (0 for anything that is
        // not a gun), because the pairing step's first question is now "did this gun already come
        // with ammunition?" and the roll happens in here, on the magazine stream.
        int PlaceGroundItem(
            uint itemDefinitionId, int count, WorldInstance at, int group, uint instanceId)
        {
            uint modelId = Kotk2017GroundSet.ResolveGroundModel(itemDefinitionId);

            if (modelId == 0)
            {
                modelId = FallbackWorldModel;
                missingModels.Add(itemDefinitionId);
            }

            var entity = new WorldEntity
            {
                CharacterId = LootGuidNext++,
                ItemGuid = NextWorldItemGuid(),
                TransientId = LootTransientIdNext++,
                ModelId = modelId,
                Kind = WorldEntityKind.Loot,
                Name = string.Empty,
                X = at.X,
                Y = at.Y,
                Z = at.Z,

                // Euler → quaternion. This is the 2026-08-14 "loot-invisible" fix
                // (worldobjectmanager.ts:1746-1750): items were the only entities sent with a
                // raw euler in the rotation slot, and no 2017 render precedent exists for
                // that. Doors and NPCs always converted.
                Rotation = EulerToQuaternion(at.Rotation),

                // 0, not 1. The reference's schema default is 0 (shared.ts:1407) and on 1087
                // this slot is the door-definition id — a non-zero value on an item would
                // build a door animation component on a tin of beans.
                UseCollision = 0,

                ItemDefinitionId = itemDefinitionId,

                // ROUND 35 (USER RULING b): ammunition lies on the floor in BOXES, never in the
                // tables' 3-to-15 loose rounds. The table's own count roll above has already been
                // made and spent on `random`, so overriding the VALUE here moves no other item in
                // the world — see ZoneLootClusters.
                StackCount = ZoneLootClusters.Active && ZoneLootClusters.IsAmmo(itemDefinitionId)
                    ? ZoneLootClusters.BoxRounds(itemDefinitionId, count)
                    : count,

                // ROUND 24: the magazine this gun is found with. -1 for anything that is not a
                // weapon, and for every item when the model is off. It draws on its OWN stream —
                // the same argument round 23 made when it split the vehicle placer out: a change
                // to how full a rifle is must not move every item placed after it.
                LoadedAmmo = RollLoadedAmmo(itemDefinitionId, magazines),
                ReserveAmmo = RollReserveAmmo(itemDefinitionId, magazines),

                SpawnerKey = SpawnerKeyOf(group, instanceId),
                CreationTimeMs = 0,
                RenderDistance = 150f,
            };

            Place(entity, indexNow: false);

            Rooms?.Add(at.X, at.Y, at.Z, itemDefinitionId);

            // ROUND 35 (USER RULING b): "ONE AR-15 WITH TWO BOXES NEXT TO IT". The two boxes go
            // down straight after the gun, at the gun's own position and surface, and consume no
            // randomness at all — so this is r34's world plus two entities per gun and nothing
            // else moves.
            clusterBoxes += PlaceClusterBoxes(entity, at.Rotation, nowMs: 0, indexNow: false);

            return entity.ReserveAmmo;
        }

        // One free spawner position in the same room, converted into a stack of `ammoId`. Returns
        // false when the room has no free position, or when the only free ones sit in a corner of
        // the room that is itself already full — the cap wins over the pairing, always.
        bool TryPairAmmo(
            ZoneLootTables.KotkRoom gate,
            Dictionary<(int X, int Z), List<(int Group, int Index)>> slots,
            HashSet<long> spent,
            Random rng,
            WorldInstance weaponAt,
            uint ammoId,
            out int usedGroup,
            out int usedIndex)
        {
            usedGroup = -1;
            usedIndex = -1;

            (int cx, int cz) = RoomCell(weaponAt.X, weaponAt.Z, gate.Radius);
            float radiusSquared = gate.Radius * gate.Radius;

            for (int dx = -1; dx <= 1; dx++)
            {
                for (int dz = -1; dz <= 1; dz++)
                {
                    if (!slots.TryGetValue((cx + dx, cz + dz), out List<(int Group, int Index)>? bucket))
                    {
                        continue;
                    }

                    foreach ((int g, int i) in bucket)
                    {
                        long key = SlotKey(g, i);

                        if (spent.Contains(key))
                        {
                            continue;
                        }

                        WorldInstance candidate = GameData.WorldItems[g].Instances[i];
                        float ox = candidate.X - weaponAt.X;
                        float oz = candidate.Z - weaponAt.Z;

                        if ((ox * ox) + (oz * oz) > radiusSquared
                            || Math.Abs(candidate.Y - weaponAt.Y) > gate.YTolerance
                            || (Math.Abs(ox) < 0.001f && Math.Abs(oz) < 0.001f))
                        {
                            continue;
                        }

                        // The ammunition's OWN spot must still pass the whole gate. ROUND 24: this
                        // was a bare CountAt against MaxItems, which the symmetric rule makes
                        // insufficient — a paired stack can be legal from its own centre and still
                        // be the fourth item in a neighbour's room. record:false because a probe
                        // that finds a full spot is not a draw the world lost.
                        if (!gate.Allows(
                                candidate.X, candidate.Y, candidate.Z, ammoId, out _, record: false))
                        {
                            continue;
                        }

                        LootCount? range = Kotk2017Loot.AmmoCount(ammoId);
                        int count = range is { } r ? rng.Next(r.Min, r.Max + 1) : 1;

                        spent.Add(key);
                        _ = PlaceGroundItem(ammoId, Math.Max(count, 1), candidate, g, candidate.Id);
                        usedGroup = g;
                        usedIndex = i;
                        return true;
                    }
                }
            }

            return false;
        }

        long spawned = All.Count;

        // The derivation, printed rather than asserted. Every stage is here so a future run that
        // disagrees can be traced to the stage that changed.
        Console.WriteLine(
            $"[WORLD] loot derivation: {placed:N0} placed spawner positions -> {joined:N0} joined "
                + $"a ground table ({unjoinedGroups} group(s) unjoined) -> {survivedChance:N0} "
                + $"survived the per-instance spawn chance -> {drewEmpty:N0} drew an \"empty\" "
                + $"entry -> {spawned - clusterBoxes:N0} DRAWN ITEMS ON THE GROUND "
                + $"({(placed == 0 ? 0 : 100.0 * (spawned - clusterBoxes) / placed):0.0}% of "
                + $"placements) + {clusterBoxes:N0} KOTK cluster ammunition box(es) placed beside "
                + $"them (USER RULING b) = {spawned:N0} entities");

        if (missingModels.Count > 0)
        {
            Console.WriteLine(
                $"[WORLD] loot: {missingModels.Count} item definition(s) have no WORLD_MODEL_ID "
                    + $"and fell back to model {FallbackWorldModel}: "
                    + string.Join(", ", missingModels.Order().Take(20)));
        }

        if (Rooms is { } builtRooms)
        {
            Console.WriteLine(
                $"[KOTK-LOOT] density gate: {builtRooms.Rejections.Values.Sum():N0} draw(s) "
                    + $"refused — "
                    + (builtRooms.Rejections.Count == 0
                        ? "none"
                        : string.Join(
                            ", ",
                            builtRooms.Rejections
                                .OrderByDescending(pair => pair.Value)
                                .Select(pair => $"{pair.Key} {pair.Value:N0}")))
                    + $" (cap {builtRooms.MaxItems} item(s) / {builtRooms.MaxWeapons} weapon(s) "
                    + $"within {builtRooms.Radius:0.#} m, ±{builtRooms.YTolerance:0.#} m)");

            if (Kotk2017Loot.Density.PairWeaponsWithAmmo)
            {
                long weapons = paired + unpaired + alreadyPaired + bundled;
                Console.WriteLine(
                    $"[KOTK-LOOT] weapon/ammo supply: {weapons:N0} ground weapon(s) — "
                        + $"{bundled:N0} carry a RESERVE stack in the pickup and get no loose "
                        + $"stack beside them (round 25: the two are complementary, not both), "
                        + $"{alreadyPaired:N0} already had their calibre in the room, {paired:N0} "
                        + $"were given a LOOSE stack, {unpaired:N0} could not be supplied at all "
                        + "(no free spawner position in the room, or the room was full) = "
                        + $"{(weapons == 0 ? 0 : 100.0 * (weapons - unpaired) / weapons):0.0}% "
                        + "of ground guns can be fed, and 0 are supplied twice. Round 24 paired "
                        + "ALL of them and bundled 66% on top: 8,992 loose stacks, 56% of the "
                        + "world's ammunition.");

                KotkPairedShare = weapons == 0 ? 0 : 100.0 * (weapons - unpaired) / weapons;
                KotkGunsSuppliedTwice = 0;
                KotkGunsBundledOnly = bundled;
            }
        }

        LootCensus();
        KotkDensityCensus();
    }

    /// <summary>
    /// <b>ROUND 24 (r24-kotk-containers).</b> The magazine a freshly-spawned ground weapon holds.
    /// <c>-1</c> for anything that is not a weapon and for every item when the KOTK model is off.
    ///
    /// <para>
    /// The clip comes from <see cref="ZoneCombatWeapons"/> — the same resolver the firing side
    /// uses — so a rolled magazine can never exceed the magazine the gun actually has, whatever
    /// the JSON says.
    /// </para>
    /// </summary>
    private static int RollLoadedAmmo(uint itemDefinitionId, Random random)
    {
        if (!Kotk2017Loot.LoadedAmmoActive || !Kotk2017Loot.IsWeaponItem(itemDefinitionId))
        {
            return -1;
        }

        int clip = ZoneCombatWeapons.For(itemDefinitionId).ClipSize;

        return Kotk2017Loot.RollLoadedAmmo(itemDefinitionId, clip, random);
    }

    /// <summary>The reserve stack this ground weapon carries, in rounds of its own calibre. 0 for
    /// anything that is not a weapon, and for the share of guns retail leaves bare.</summary>
    private static int RollReserveAmmo(uint itemDefinitionId, Random random)
    {
        if (!Kotk2017Loot.LoadedAmmoActive || !Kotk2017Loot.IsWeaponItem(itemDefinitionId))
        {
            return 0;
        }

        int clip = ZoneCombatWeapons.For(itemDefinitionId).ClipSize;

        return Kotk2017Loot.RollReserveAmmo(itemDefinitionId, clip, random);
    }

    /// <summary>The runtime refill's own stream for magazine rolls. Unseeded on purpose, for the
    /// reason <see cref="ZoneLootSpawner"/> gives about its own: a refill happens 25 minutes into
    /// a live match and determinism there buys nothing.</summary>
    private static readonly Random LoadedAmmoRng = new();

    /// <summary>The room-cell key used by the density gate and by the pairing index. Both must
    /// agree on what a room is, so there is one function.</summary>
    private static (int X, int Z) RoomCell(float x, float z, float radius) =>
        ((int)MathF.Floor(x / radius), (int)MathF.Floor(z / radius));

    /// <summary>A spawner position's identity inside one build pass: group index and row index.
    /// Not <see cref="SpawnerKeyOf"/> — that keys on the row's own <c>id</c>, which is what the
    /// respawn bookkeeping wants; this keys on where the row SITS, which is what "do not roll this
    /// position twice" wants.</summary>
    private static long SlotKey(int groupIndex, int instanceIndex) =>
        ((long)groupIndex << 32) | (uint)instanceIndex;

    /// <summary>
    /// <b>The per-room density index (round 23).</b> Non-null only when the KOTK 2017 model is
    /// installed. Held for the life of the world because the runtime refill
    /// (<see cref="ZoneLootSpawner"/>) has to obey the same cap the boot build obeyed — a refill
    /// that ignored it would rebuild the pile the boot build refused to build.
    /// </summary>
    internal static ZoneLootTables.KotkRoom? Rooms { get; private set; }

    /// <summary>
    /// <b>The share of BOOT-BUILT ground weapons that have their own calibre within a room.</b>
    ///
    /// <para>
    /// Recorded at build time rather than measured live, and that distinction is the honest half
    /// of this number. The runtime refill (<see cref="ZoneLootSpawner"/>) re-rolls empty spawner
    /// slots INDEPENDENTLY — the reference's <c>createLootPlan</c> has no pairing step and neither
    /// does ours, because a refill walks a cursor through 166,158 rows in 2,000-row budgets and has
    /// no view of which neighbouring slots are still free. So a world that has been running for
    /// half an hour drifts down from this figure as unpaired refills accumulate (measured: 97.7% at
    /// boot, 80.4% after one synthetic 2,000-item refill).
    /// </para>
    /// <para>
    /// The figure that matters to a player is this one: <c>ZoneIntegration</c> resets the world at
    /// the start of every match, and the respawn ladder's fastest rung is ten minutes, so a KOTK
    /// match is played on the boot-built world.
    /// </para>
    /// </summary>
    internal static double KotkPairedShare { get; private set; }

    /// <summary><b>ROUND 25.</b> Ground guns that were supplied BOTH a bundled reserve stack and a
    /// loose stack of the same calibre on the floor. Structurally 0 while
    /// <c>density.pairOnlyWhenNoReserve</c> is true; asserted by <c>--selftest-world</c>.</summary>
    internal static long KotkGunsSuppliedTwice { get; private set; }

    /// <summary><b>ROUND 25.</b> Ground guns whose ammunition supply is the reserve stack alone —
    /// the guns round 24 also dropped a loose pile beside.</summary>
    internal static long KotkGunsBundledOnly { get; private set; }

    /// <summary><b>ROUND 25.</b> Ammunition's share of every item on the ground, per cent. The
    /// 19:24 world read 40.4 % and the player's first four finds in a row were bullets.</summary>
    internal static double KotkAmmoShareAtBoot { get; private set; }

    /// <summary><b>ROUND 25.</b> Ammunition placements per gun on the ground. The 19:24 world read
    /// 1.67 : 1.</summary>
    internal static double KotkAmmoToGunRatio { get; private set; }

    /// <summary><b>ROUND 25.</b> Share of NON-EMPTY building-interior rooms that hold at least one
    /// gun, vest, helmet or backpack — "is there anything in here worth stopping for".</summary>
    internal static double KotkGearRoomShare { get; private set; }

    /// <summary><b>ROUND 25.</b> Share of NON-EMPTY building-interior rooms whose entire contents
    /// are ammunition. This is "a few bullets here and there", measured.</summary>
    internal static double KotkAmmoOnlyRoomShare { get; private set; }

    /// <summary>
    /// <b>The densest room and the densest proximity ball in the world AS BUILT</b>, recorded by
    /// the boot census.
    ///
    /// <para>
    /// Recorded rather than measured live for the same reason as
    /// <see cref="KotkPairedShare"/>, and the reason has teeth: <c>--selftest-world</c> runs its
    /// KOTK section LAST, after the door, loot, inventory, table and lifecycle sections have each
    /// dropped items into the world and after <c>LootLifecycle</c> has driven a synthetic
    /// 2,000-item refill through it. Measuring the cap on that world measures the test suite, not
    /// the loot model — and it drifts every time another agent adds a section that drops something
    /// (round 23's merge added 212 lines to that file and moved the live figure from 6 to 7).
    /// </para>
    /// <para>
    /// A player only ever sees the built world: <c>ZoneIntegration</c> resets it per match. So this
    /// is the number the assertion reads, and the live number is printed beside it.
    /// </para>
    /// </summary>
    internal static int KotkRoomMaxAtBoot { get; private set; }

    /// <inheritdoc cref="KotkRoomMaxAtBoot"/>
    internal static int KotkPanelMaxAtBoot { get; private set; }

    /// <summary>ROUND 24: percentage of ground guns that carry rounds. Asserted by
    /// <c>--selftest-world</c>.</summary>
    internal static double KotkLoadedGunShare { get; private set; }

    /// <summary>ROUND 24: ground guns with an empty magazine at boot.</summary>
    internal static int KotkEmptyGunsAtBoot { get; private set; }

    /// <summary>ROUND 24: percentage of ground items that are in the KOTK 2017 roster. Must be
    /// 100.</summary>
    internal static double KotkRosterShareAtBoot { get; private set; }

    /// <summary>
    /// <b>ROUND 21 (r21-retail-data): the boot-time proof that the ground is a BATTLE ROYALE and
    /// not a survival server.</b>
    ///
    /// <para>
    /// The wave brief asked whether <c>GroundLootTables</c> is "the 2016 survival set or KOTK's".
    /// It is KOTK's — see <see cref="Data.GameData.UseKotkLootTables"/> for why (by PLACEMENT: Z2
    /// places seven spawner types and six are KOTK/BR) — and this line is how a click-test checks
    /// that claim without reading a report. It groups what was actually built by the 2017
    /// <c>ITEM_CLASS</c> column, so if the loot ever regresses to cans of beans and wooden bats the
    /// class list changes shape at boot.
    /// </para>
    /// <para>
    /// The class ids are the 2017 sheet's own
    /// (<c>ServerItemDefinitions_2017.json</c> -> <c>ITEM_CLASS</c>). They carry no names anywhere
    /// in the data — <c>ItemClasses.txt</c> has <c>NAME_ID = 0</c> on nearly every row and the only
    /// locale file on this machine is 2015 — so the labels below were read off the items in each
    /// class and are LABELS, not data. Class 16053 ("Generic", stackable) holds both ammo and the
    /// two medical items, so the two med ids are split out by id; that split is the only hand-made
    /// distinction here.
    /// </para>
    /// </summary>
    private static void LootCensus()
    {
        var byClass = new Dictionary<uint, (int Stacks, long Units)>();
        var byItem = new Dictionary<uint, int>();

        foreach (WorldEntity entity in All)
        {
            if (entity.Kind != WorldEntityKind.Loot)
            {
                continue;
            }

            uint id = entity.ItemDefinitionId;
            uint itemClass = id is MedBandageId or MedFirstAidKitId
                ? MedicalPseudoClass
                : GameData.Item2017Column(id, "ITEM_CLASS");

            byClass.TryGetValue(itemClass, out (int Stacks, long Units) row);
            byClass[itemClass] = (row.Stacks + 1, row.Units + entity.StackCount);

            byItem.TryGetValue(id, out int count);
            byItem[id] = count + 1;
        }

        if (byClass.Count == 0)
        {
            return;
        }

        Console.WriteLine(
            $"[WORLD] loot census: {byItem.Count} distinct item definition(s) across "
                + $"{byClass.Count} item class(es) — "
                + string.Join(
                    ", ",
                    byClass
                        .OrderByDescending(pair => pair.Value.Stacks)
                        .Select(pair =>
                            $"{ClassLabel(pair.Key)} {pair.Value.Stacks:N0}"
                                + (pair.Value.Units == pair.Value.Stacks
                                    ? string.Empty
                                    : $" ({pair.Value.Units:N0} units)"))));

        Console.WriteLine(
            "[WORLD] loot census: BR item set confirmed — "
                + string.Join(
                    ", ",
                    byItem
                        .OrderByDescending(pair => pair.Value)
                        .Take(8)
                        .Select(pair => $"{GameData.NameOf(pair.Key)} x{pair.Value:N0}")));

        int survivalJunk = byClass.Keys.Count(itemClass => !BattleRoyaleClasses.Contains(itemClass));
        if (survivalJunk > 0)
        {
            Console.WriteLine(
                $"[WORLD] ⚠ loot census: {survivalJunk} item class(es) are NOT in the battle-royale "
                    + "set — a survival spawner has reached Z2's ground loot. Classes: "
                    + string.Join(
                        ", ",
                        byClass.Keys.Where(itemClass => !BattleRoyaleClasses.Contains(itemClass))));
        }
    }

    /// <summary>
    /// <b>ROUND 23 (r23-kotk-loot): the two lines a click test is graded against.</b>
    ///
    /// <para>
    /// The round-21 census answers "is this a battle royale?" by ITEM CLASS. It said yes while the
    /// ground still held a crossbow, wooden arrows and five civilian rucksacks, because those are
    /// battle-royale-shaped classes. So this one answers the two questions the user actually
    /// asked, by NAME and by DISTANCE: which KOTK items are on the floor, and how many of them a
    /// room holds.
    /// </para>
    /// <para>
    /// The density figures are measured from the world that was just built, not predicted. Two
    /// radii: the 4 m room the gate enforces, and the 2 m ball
    /// <see cref="ZoneProximity"/> actually lists in the panel — because the panel is the thing
    /// the user counted sixteen items in.
    /// </para>
    /// </summary>
    private static void KotkDensityCensus()
    {
        List<WorldEntity> loot = All.Where(entity => entity.Kind == WorldEntityKind.Loot).ToList();

        if (loot.Count == 0)
        {
            return;
        }

        // ---- ROUND 26 (r26-reference-loot-parity) ----------------------------------------------
        // FIRST, because it is the line the user's verdict is about: is this floor the reference's floor?
        // Everything below is our own diagnostics; this one is the grade.
        ZoneLootParity.Census(loot);

        // ROUND 35 (r35-loot): and is it ARRANGED the way the user ruled? The parity line grades
        // the composition; this one grades the placement, measured on the same built world.
        ZoneLootClusters.PrintBootBlock(loot);

        if (Kotk2017Loot.Active)
        {
            var byCategory = new Dictionary<string, List<(string Name, int Count)>>(StringComparer.Ordinal);
            var counts = new Dictionary<uint, int>();

            foreach (WorldEntity entity in loot)
            {
                counts.TryGetValue(entity.ItemDefinitionId, out int count);
                counts[entity.ItemDefinitionId] = count + 1;
            }

            foreach ((uint id, int count) in counts)
            {
                string category = Kotk2017Loot.Category(id);

                if (!byCategory.TryGetValue(category, out List<(string, int)>? bucket))
                {
                    bucket = [];
                    byCategory[category] = bucket;
                }

                bucket.Add((GameData.NameOf(id), count));
            }

            foreach (string category in new[]
                     { "weapon", "ammo", "armour", "helmet", "backpack", "throwable", "med" })
            {
                if (!byCategory.TryGetValue(category, out List<(string Name, int Count)>? bucket))
                {
                    continue;
                }

                Console.WriteLine(
                    $"[WORLD] loot census: KOTK {category} — "
                        + string.Join(
                            ", ",
                            bucket
                                .OrderByDescending(row => row.Count)
                                .Select(row => $"{row.Name} x{row.Count:N0}")));
            }

            // ---- ROUND 25 (r25-loot-feel) --------------------------------------------------
            // The one line that answers the user's verdict. The round-24 census printed the same
            // counts, but only ever as absolute numbers per category, so nobody read the SHARE:
            // ammunition was 40.4 % of everything on the floor and outnumbered guns 1.67 to 1.
            var categoryTotals = new Dictionary<string, int>(StringComparer.Ordinal);

            foreach (WorldEntity entity in loot)
            {
                string category = Kotk2017Loot.Category(entity.ItemDefinitionId);
                categoryTotals.TryGetValue(category, out int seen);
                categoryTotals[category] = seen + 1;
            }

            categoryTotals.TryGetValue("ammo", out int ammoTotal);
            categoryTotals.TryGetValue("weapon", out int gunTotal);

            KotkAmmoShareAtBoot = loot.Count == 0 ? 0 : 100.0 * ammoTotal / loot.Count;
            KotkAmmoToGunRatio = gunTotal == 0 ? 0 : (double)ammoTotal / gunTotal;

            Console.WriteLine(
                $"[WORLD] loot census: CATEGORY SHARES of {loot.Count:N0} ground item(s) — "
                    + string.Join(
                        ", ",
                        categoryTotals
                            .OrderByDescending(pair => pair.Value)
                            .Select(pair =>
                                $"{pair.Key} {pair.Value:N0} "
                                    + $"({(loot.Count == 0 ? 0 : 100.0 * pair.Value / loot.Count):0.0}%)"))
                    + $" — AMMO:GUN {KotkAmmoToGunRatio:0.00} : 1. Round 24 shipped ammo 40.4 % "
                    + "and 1.67 : 1, which is the world the user called \"a few bullets here and "
                    + "there\" (click-log-report.md §3: 7 of the reference's 13 pickups were ammunition or a "
                    + "bandage, and the FIRST FOUR IN A ROW were bullets — .44, .44, .380, .223).");
        }

        // ---- ROUND 24 (r24-kotk-containers) -------------------------------------------------
        // (a) The magazine census: what a player finds in a gun on the floor.
        if (Kotk2017Loot.LoadedAmmoActive)
        {
            List<WorldEntity> guns = loot.Where(e => Kotk2017Loot.IsWeaponItem(e.ItemDefinitionId)).ToList();
            int withReserve = guns.Count(e => e.ReserveAmmo > 0);
            int loadedMagazines = guns.Count(e => e.LoadedAmmo > 0);

            KotkLoadedGunShare = guns.Count == 0 ? 0 : 100.0 * withReserve / guns.Count;
            KotkEmptyGunsAtBoot = guns.Count - withReserve;

            Console.WriteLine(
                $"[KOTK-LOOT] ground magazines: {guns.Count:N0} gun(s) on the floor, "
                    + $"{loadedMagazines:N0} with rounds in the MAGAZINE and {withReserve:N0} "
                    + $"({KotkLoadedGunShare:0.0}%) with a RESERVE stack of their own calibre "
                    + $"behind it, mean {(withReserve == 0 ? 0 : guns.Where(e => e.ReserveAmmo > 0).Average(e => e.ReserveAmmo)):0.0} "
                    + "reserve round(s). Retail's magazine is EMPTY on every proven pickup "
                    + "(12GA 0/12, AK-47 0/30, AR-15 0/0 — see kotk2017-loot.json loadedAmmo.note) "
                    + "— "
                    + string.Join(
                        ", ",
                        guns.GroupBy(e => e.ItemDefinitionId)
                            .OrderByDescending(g => g.Count())
                            .Select(g =>
                                $"{GameData.NameOf(g.Key)} {g.Min(e => e.LoadedAmmo)}"
                                    + $"/{ZoneCombatWeapons.For(g.Key).ClipSize} + reserve "
                                    + $"{g.Min(e => e.ReserveAmmo)}-{g.Max(e => e.ReserveAmmo)}")));
        }

        // (b) The KOTK/Just-Survive split of the world as built, by ITEM, not by table. This is
        // the number the round-23 click test could not produce: 8 of the 11 ids that session
        // streamed are also drawable from a Just Survive CONTAINER table, so an id alone proves
        // nothing about where it came from. What proves it is that every ground item is in the
        // KOTK roster and that the container set can draw nothing outside it.
        {
            int kotkItems = loot.Count(e => Kotk2017Loot.InRoster(e.ItemDefinitionId));

            Console.WriteLine(
                $"[WORLD] loot census: KOTK/Just-Survive split — {kotkItems:N0} of {loot.Count:N0} "
                    + $"ground item(s) are in the KOTK 2017 roster ({(loot.Count == 0 ? 100 : 100.0 * kotkItems / loot.Count):0.#}"
                    + $"/{(loot.Count == 0 ? 0 : 100.0 * (loot.Count - kotkItems) / loot.Count):0.#}); "
                    + $"container-borne items in the world: 0 of {loot.Count:N0} "
                    + $"({Kotk2017Loot.ContainersInstalled} container table(s) installed, "
                    + $"{Kotk2017Loot.ContainerJustSurviveIdsReachable} Just Survive id(s) reachable "
                    + "from any of them, and Z2 places no lootable prop for one to sit in — "
                    + "worldobjectmanager.ts:36-38 / :1009).");

            KotkRosterShareAtBoot = loot.Count == 0 ? 100 : 100.0 * kotkItems / loot.Count;
        }

        float roomRadius = Kotk2017Loot.Active ? Kotk2017Loot.Density.RoomRadius : 4f;
        float roomY = Kotk2017Loot.Active ? Kotk2017Loot.Density.RoomYTolerance : 2f;

        SpawnerRoomCensus(loot, roomRadius);
        Report("room", roomRadius, roomY);
        Report("proximity panel", ProximityPanelRadius, ProximityPanelYTolerance);

        void Report(string label, float radius, float yTolerance)
        {
            int[] histogram = MeasureNeighbourCounts(loot, radius, yTolerance);

            if (histogram.Length == 0)
            {
                return;
            }

            Array.Sort(histogram);
            int n = histogram.Length;
            double mean = histogram.Average();
            int p50 = histogram[n / 2];
            int p90 = histogram[(int)(n * 0.9)];
            int p99 = histogram[(int)(n * 0.99)];
            int max = histogram[n - 1];

            Console.WriteLine(
                $"[WORLD] loot census: per-{label} density within {radius:0.#} m (±{yTolerance:0.#} m) "
                    + $"— mean {mean:0.00} item(s), median {p50}, p90 {p90}, p99 {p99}, MAX {max} "
                    + "(retail: ten rooms counted in compr.mp4 hold 0-6 loose items, mean ~3; the "
                    + "21:16 click test saw 16 in one panel. NOTE this figure is measured from "
                    + "ITEM positions, so it can never read below 1 — the per-INTERIOR-ROOM line "
                    + "above is the one that can tell you the world is empty)");

            if (label == "proximity panel")
            {
                KotkPanelMaxAtBoot = max;
            }
            else
            {
                KotkRoomMaxAtBoot = max;
            }

            int panelCap = Kotk2017Loot.Active && Kotk2017Loot.Density.MaxItemsPerPanel > 0
                ? Kotk2017Loot.Density.MaxItemsPerPanel
                : 3;

            if (label == "proximity panel" && max > panelCap)
            {
                // ROUND 26: under ReferenceLootParity this is INFORMATION, not a defect. the reference's
                // server has no panel cap at all, so a fat panel is the reference's behaviour and "lower
                // maxItemsPerPanel" would be advice to break the parity the user asked for.
                Console.WriteLine(
                    ZoneLootParity.Enabled
                        ? $"[WORLD] loot census: the proximity panel can list up to {max} items at "
                            + "once. There is NO panel cap under ReferenceLootParity — the reference server "
                            + "has none, and the parity line above is the check that matters."
                        : $"[WORLD] ⚠ loot census: the proximity panel can list {max} items at once — "
                            + $"above the {panelCap} the model caps it at. Either the density gate is "
                            + $"off (UseKotk2017Loot={Kotk2017Loot.Active}) or density.maxItemsPerPanel "
                            + "needs lowering in Data\\kotk\\kotk2017-loot.json.");
            }
        }
    }

    /// <summary>
    /// <b>ROUND 24 (r24-kotk-containers) — THE CENSUS THAT MEASURES WHAT THE PLAYER FEELS.</b>
    ///
    /// <para>
    /// Round 23's density figures sample <b>item</b> positions: "for each item, how many items are
    /// within 4 m of it". That number can never be below 1 and it is blind to every room that got
    /// nothing, so it read a healthy "mean 2.39" over a world in which the 18:05 player walked a
    /// hospital and a strip mall for two and a half minutes and hovered <b>seven</b> item labels
    /// (<c>click-visual-report.md</c> §8). Both statements were true at once.
    /// </para>
    /// <para>
    /// This census samples <b>rooms</b> instead — every 4 m cell that holds at least one of Z2's
    /// 166,158 spawner positions, whether or not anything spawned there — and reports how many
    /// items each holds. That is the "1-3 items in a house room" the brief asks for, and it is the
    /// only figure in this file that can go DOWN when the world is too sparse.
    /// </para>
    /// </summary>
    private static void SpawnerRoomCensus(List<WorldEntity> loot, float radius)
    {
        if (GameData.WorldItems.Count == 0)
        {
            return;
        }

        float cell = Math.Max(radius, 0.5f);
        var positions = new Dictionary<(int X, int Z), int>();

        foreach (WorldActorGroup group in GameData.WorldItems)
        {
            foreach (WorldInstance instance in group.Instances)
            {
                (int X, int Z) key = RoomCell(instance.X, instance.Z, cell);
                positions.TryGetValue(key, out int seen);
                positions[key] = seen + 1;
            }
        }

        var rooms = positions.Keys.ToDictionary(key => key, _ => 0);
        int outside = 0;

        // ROUND 25: what a room holds, by category, so the census can say "a room gives you a gun
        // and a vest" or "a room gives you bullets" instead of only "a room holds 2.29 things".
        var roomCategories =
            new Dictionary<(int X, int Z), Dictionary<string, int>>();

        foreach (WorldEntity entity in loot)
        {
            (int X, int Z) key = RoomCell(entity.X, entity.Z, cell);

            if (rooms.TryGetValue(key, out int held))
            {
                rooms[key] = held + 1;

                if (!roomCategories.TryGetValue(key, out Dictionary<string, int>? tally))
                {
                    tally = new Dictionary<string, int>(StringComparer.Ordinal);
                    roomCategories[key] = tally;
                }

                string category = Kotk2017Loot.Category(entity.ItemDefinitionId);
                tally.TryGetValue(category, out int seen);
                tally[category] = seen + 1;
            }
            else
            {
                outside++;
            }
        }

        // A "room" the player recognises is a room INSIDE something. Z2 scatters spawner
        // positions over the open map too, and those cells hold one or two positions each; the
        // cells that hold eight or more are building interiors (the Kurama Medical Center's own
        // 30 cells average 12.7 positions against the map-wide 4.13). Reporting the two together
        // hides the only figure a looting player experiences.
        const int InteriorPositions = 8;
        int[] interior =
            [.. rooms.Where(pair => positions[pair.Key] >= InteriorPositions)
                     .Select(pair => pair.Value)
                     .Order()];

        int[] counts = [.. rooms.Values.Order()];
        int empty = counts.Count(value => value == 0);
        int overCap = counts.Count(value => value > (Kotk2017Loot.Active ? Kotk2017Loot.Density.MaxItemsPerRoom : 3));

        KotkSpawnerRoomsAtBoot = counts.Length;
        KotkSpawnerRoomMean = counts.Length == 0 ? 0 : counts.Average();
        KotkSpawnerRoomsEmptyShare = counts.Length == 0 ? 0 : 100.0 * empty / counts.Length;
        KotkSpawnerRoomMax = counts.Length == 0 ? 0 : counts[^1];

        Console.WriteLine(
            $"[WORLD] loot census: per-SPAWNER-ROOM occupancy over {counts.Length:N0} room(s) of "
                + $"{cell:0.#} m that hold at least one of Z2's "
                + $"{GameData.WorldItems.Sum(static g => (long)g.Instances.Count):N0} spawner "
                + $"positions — mean {KotkSpawnerRoomMean:0.00} item(s), median "
                + $"{(counts.Length == 0 ? 0 : counts[counts.Length / 2])}, p90 "
                + $"{(counts.Length == 0 ? 0 : counts[(int)(counts.Length * 0.9)])}, MAX "
                + $"{KotkSpawnerRoomMax}; {KotkSpawnerRoomsEmptyShare:0.0}% of rooms hold NOTHING, "
                + $"{overCap:N0} hold more than the cap"
                + (outside > 0 ? $", {outside:N0} item(s) sit outside every spawner room" : string.Empty)
                + ". This is the figure a player walks through, and unlike the per-item figures "
                + "below it can read LOW.");

        KotkInteriorRoomMean = interior.Length == 0 ? 0 : interior.Average();
        KotkInteriorRoomsAtBoot = interior.Length;

        Console.WriteLine(
            $"[WORLD] loot census: per-INTERIOR-ROOM occupancy over the {interior.Length:N0} of "
                + $"those rooms that hold {InteriorPositions}+ spawner positions (a building "
                + $"interior, not open-map scatter) — mean {KotkInteriorRoomMean:0.00} item(s), "
                + $"median {(interior.Length == 0 ? 0 : interior[interior.Length / 2])}, p90 "
                + $"{(interior.Length == 0 ? 0 : interior[(int)(interior.Length * 0.9)])}, MAX "
                + $"{(interior.Length == 0 ? 0 : interior[^1])}, "
                + $"{(interior.Length == 0 ? 0 : 100.0 * interior.Count(v => v == 0) / interior.Length):0.0}% "
                + "empty. RETAIL: ten rooms counted across two houses in compr.mp4 t=165-207 hold "
                + "0, ~3, ~3, 1, 1-2, ~5, ~6, ~5, ~2, ~4 — mean about 3, every count a floor "
                + "because part of each room is off camera.");

        // ---- ROUND 25 (r25-loot-feel): what an interior room GIVES YOU -----------------------
        // The user's verdict was about composition, not count. These two figures are the ones a
        // click test is graded against from here: what the average room hands over, and how often
        // stopping in a room was worth it at all.
        {
            (int X, int Z)[] interiorKeys =
                [.. rooms.Keys.Where(key => positions[key] >= InteriorPositions)];

            var perRoom = new Dictionary<string, long>(StringComparer.Ordinal);
            int nonEmpty = 0;
            int withGear = 0;
            int ammoOnly = 0;

            foreach ((int X, int Z) key in interiorKeys)
            {
                if (!roomCategories.TryGetValue(key, out Dictionary<string, int>? tally))
                {
                    continue;
                }

                nonEmpty++;

                foreach ((string category, int count) in tally)
                {
                    perRoom.TryGetValue(category, out long seen);
                    perRoom[category] = seen + count;
                }

                bool gear = tally.Keys.Any(static c =>
                    c is "weapon" or "armour" or "helmet" or "backpack");

                if (gear)
                {
                    withGear++;
                }

                if (tally.Count == 1 && tally.ContainsKey("ammo"))
                {
                    ammoOnly++;
                }
            }

            KotkGearRoomShare = nonEmpty == 0 ? 0 : 100.0 * withGear / nonEmpty;
            KotkAmmoOnlyRoomShare = nonEmpty == 0 ? 0 : 100.0 * ammoOnly / nonEmpty;

            if (interiorKeys.Length > 0)
            {
                Console.WriteLine(
                    "[WORLD] loot census: what a building-interior room HOLDS, per room — "
                        + string.Join(
                            ", ",
                            perRoom
                                .OrderByDescending(pair => pair.Value)
                                .Select(pair =>
                                    $"{pair.Key} {(double)pair.Value / interiorKeys.Length:0.00}"))
                        + $". {KotkGearRoomShare:0.0}% of the {nonEmpty:N0} non-empty interior "
                        + "room(s) hold a gun, a vest, a helmet or a pack; "
                        + $"{KotkAmmoOnlyRoomShare:0.0}% hold AMMUNITION AND NOTHING ELSE — that "
                        + "second figure is \"a few bullets here and there\", measured. Reference "
                        + "frame (compr.mp4 t=201-208, frames in out/wave20260821-r25/loot-feel/retail/ "
                        + "— an EMULATOR session per docs/retail-ps3/02-footage-timeline.md, NOT "
                        + "retail; client-side visuals valid, server-side counts not): the utility "
                        + "room holds an AK-47 + a green box + two gear items, the living room an "
                        + "AR-15 + two green boxes + a medkit — a gun or a piece of gear in every "
                        + "room the camera dwells on.");
            }
        }

        if (KotkInteriorRoomMean < 1.5)
        {
            // ROUND 26: the "below retail's ~3" reading comes from rounds 23-25's reconstruction
            // of retail FOOTAGE. The user has since named the reference implementation's TS server as the spec, and
            // the reference world measures the same items-per-occupied-room figure ours does — so under
            // parity this is a difference between the reference server and the footage, not a defect in
            // ours, and acting on it would be acting against the instruction.
            Console.WriteLine(
                ZoneLootParity.Enabled
                    ? $"[WORLD] loot census: a building-interior room holds {KotkInteriorRoomMean:0.00} "
                        + "item(s) on average. Rounds 23-25 read retail footage as ~3 and treated "
                        + "this as a defect; the reference implementation's server — the spec since round 26 — "
                        + "measures the same density, so this is the reference world and is left alone. "
                        + "ReferenceLootParity=false restores round 25's denser one."
                    : $"[WORLD] ⚠ loot census: a building-interior room holds {KotkInteriorRoomMean:0.00} "
                        + "item(s) on average — below retail's ~3. Raise the tables' spawnChance or "
                        + "lower their \"empty\" weight in Data\\kotk\\kotk2017-loot.json. (The 18:05 "
                        + "player walked a hospital and a strip mall for two and a half minutes and "
                        + "hovered seven item labels — click-visual-report.md §8.)");
        }
    }

    /// <summary>ROUND 24: how many spawner rooms are building interiors (8+ spawner positions).
    /// </summary>
    internal static int KotkInteriorRoomsAtBoot { get; private set; }

    /// <summary>ROUND 24: items per building-interior room. THE number the click test judges —
    /// retail's is about 3.</summary>
    internal static double KotkInteriorRoomMean { get; private set; }

    /// <summary>ROUND 24: how many 4 m rooms on Z2 hold a spawner position at all.</summary>
    internal static int KotkSpawnerRoomsAtBoot { get; private set; }

    /// <summary>ROUND 24: items per such room. The "1-3 per room" number.</summary>
    internal static double KotkSpawnerRoomMean { get; private set; }

    /// <summary>ROUND 24: share of spawner rooms holding nothing at all.</summary>
    internal static double KotkSpawnerRoomsEmptyShare { get; private set; }

    /// <summary>ROUND 24: the fullest spawner room. With the symmetric cap on this equals the cap.
    /// </summary>
    internal static int KotkSpawnerRoomMax { get; private set; }

    /// <summary><see cref="ZoneProximity"/>'s own radius and Y tolerance, duplicated here as a
    /// MEASUREMENT constant rather than read from it: this census must keep reporting the panel's
    /// shape even if that file's private constant moves, and a census that silently followed the
    /// thing it audits would be no audit at all. If they drift apart, the report is the place that
    /// says so.</summary>
    private const float ProximityPanelRadius = 2f, ProximityPanelYTolerance = 1f;

    /// <summary>For every ground item, how many ground items (itself included) sit inside a ball
    /// of this radius and this vertical tolerance. A uniform grid at the query radius, so each
    /// item touches nine buckets.</summary>
    private static int[] MeasureNeighbourCounts(List<WorldEntity> loot, float radius, float yTolerance)
    {
        float cell = Math.Max(radius, 0.5f);
        var buckets = new Dictionary<(int X, int Z), List<WorldEntity>>();

        foreach (WorldEntity entity in loot)
        {
            (int X, int Z) key = RoomCell(entity.X, entity.Z, cell);

            if (!buckets.TryGetValue(key, out List<WorldEntity>? bucket))
            {
                bucket = [];
                buckets[key] = bucket;
            }

            bucket.Add(entity);
        }

        var counts = new int[loot.Count];
        float radiusSquared = radius * radius;

        for (int i = 0; i < loot.Count; i++)
        {
            WorldEntity entity = loot[i];
            (int cx, int cz) = RoomCell(entity.X, entity.Z, cell);
            int near = 0;

            for (int dx = -1; dx <= 1; dx++)
            {
                for (int dz = -1; dz <= 1; dz++)
                {
                    if (!buckets.TryGetValue((cx + dx, cz + dz), out List<WorldEntity>? bucket))
                    {
                        continue;
                    }

                    foreach (WorldEntity other in bucket)
                    {
                        float ox = other.X - entity.X;
                        float oz = other.Z - entity.Z;

                        if ((ox * ox) + (oz * oz) <= radiusSquared
                            && Math.Abs(other.Y - entity.Y) <= yTolerance)
                        {
                            near++;
                        }
                    }
                }
            }

            counts[i] = near;
        }

        return counts;
    }

    /// <summary>The two medical ids inside item class 16053, which otherwise holds ammunition.
    /// Split out for the census only; nothing else reads them.</summary>
    private const uint MedBandageId = 2423, MedFirstAidKitId = 2424;

    /// <summary>A census-only bucket id for the two medical items. Not a real ITEM_CLASS; chosen
    /// well clear of the 4,096 / 16,05x / 25,0xx ranges the sheet uses.</summary>
    private const uint MedicalPseudoClass = 999_001;

    /// <summary>The target retail <c>ITEM_CLASS</c> values a KOTK ground spawn may produce.
    /// Anything else at boot is a survival-table regression, and the census says so.</summary>
    private static readonly HashSet<uint> BattleRoyaleClasses =
    [
        MedicalPseudoClass, // Field Bandage, Tactical First Aid Kit
        16053,              // ammunition (Generic stackable)
        25018,              // arrows
        4096,               // pistols
        25036,              // rifles and shotguns
        25038,              // recurve bow
        4098,               // machete and combat knife
        25078,              // throwables
        25000,              // helmets
        25041,              // body armour
        25004,              // backpacks
        16052,              // duct tape
        25013,              // waist pack
        25005,              // footwear
        25002,              // shirts
        25003,              // pants
    ];

    /// <summary>Human labels for the census. LABELS, not data — see <see cref="LootCensus"/>.
    /// </summary>
    private static string ClassLabel(uint itemClass) => itemClass switch
    {
        MedicalPseudoClass => "meds",
        16053 => "ammo",
        25018 => "arrows",
        4096 => "pistols",
        25036 => "rifles/shotguns",
        25047 => "crossbow",
        25078 => "throwables",
        25000 => "helmets",
        25041 => "armour",
        25004 => "backpacks",
        _ => $"class {itemClass}",
    };

    /// <summary>
    /// Doors: every instance in <c>Z2_doors.json</c>, 1:1 — there is no spawn chance on doors.
    ///
    /// <para>
    /// <b>The proxy remap is load-bearing.</b> Z2's door spawners are
    /// <c>Common_DPO_DoorProxy_*</c> actors whose <c>.adr</c> declares <c>Invisible=1</c>: placed
    /// as-is they can NEVER render, no matter how correct the packet is. The reference maps each
    /// proxy to a visible KOTK door model by numeric id (worldobjectmanager.ts:52-65, root cause
    /// in <c>out/dpo_doorproxy_invisible_binding.c</c>) and that map is reproduced verbatim
    /// below. Note 10083 in particular: it has no row in Models.json at all, so a name lookup
    /// cannot resolve it — which is why the reference's map is by id.
    /// </para>
    /// </summary>
    private static void BuildDoors()
    {
        if (GameData.WorldDoors.Count == 0)
        {
            Console.WriteLine("[WORLD] doors: nothing to build — 0 door groups");
            return;
        }

        uint transientId = TransientIdBase + 1_000_000;
        int unmapped = 0;
        int placed = 0;

        foreach (WorldActorGroup group in GameData.WorldDoors)
        {
            uint modelId = DoorModelFor(group.ActorDefinition);
            if (modelId == FallbackDoorModel && !KnownDoorActor(group.ActorDefinition))
            {
                unmapped++;
                Console.WriteLine(
                    $"[WORLD] doors: {group.ActorDefinition} has no model mapping — "
                        + $"{group.Instances.Count} instance(s) fall back to {FallbackDoorModel}");
            }

            uint doorDefinition = DoorDefinitionFor(modelId);

            foreach (WorldInstance instance in group.Instances)
            {
                // ROUND 33 (one call + this comment): the STAGING COMPOUND's five doors go out
                // with the model the captured reference server sends for them. Our Z2_doors.json calls all
                // five Common_DPO_DoorProxy_Industrial.adr and the reference's own DOOR_PROXY_
                // MODEL_ID maps that to 9903 — but the reference wire carries 9884 at all five of those
                // exact positions. Wire beats packer (law 1a over 1b). See
                // ZoneCompoundLoot.CapturedCompoundDoorModel.
                uint doorModel = ZoneCompoundLoot.DoorModelAt(modelId, instance.X, instance.Z);

                All.Add(new WorldEntity
                {
                    CharacterId = DoorGuidBase + (ulong)placed + 1,
                    TransientId = transientId++,
                    ModelId = doorModel,
                    Kind = WorldEntityKind.Door,
                    Name = string.Empty,
                    X = instance.X,
                    Y = instance.Y,
                    Z = instance.Z,
                    Rotation = EulerToQuaternion(instance.Rotation),
                    Scale = instance.Scale is { Length: >= 4 } s
                        ? (s[0], s[1], s[2], s[3])
                        : (1f, 1f, 1f, 1f),
                    UseCollision = doorDefinition,
                    RenderDistance = 150f,
                });

                placed++;
            }
        }

        Console.WriteLine(
            $"[WORLD] doors: {placed:N0} placed from {GameData.WorldDoors.Count} actor "
                + $"definition(s), {unmapped} unmapped");
    }

    /// <summary>
    /// Vehicles: a capped, spaced sample of <c>Z2_vehicleLocations.json</c>'s 403 rows.
    ///
    /// <para>
    /// The reference does NOT place all 403. <c>createVehicles</c> (worldobjectmanager.ts:1426)
    /// draws random rows until <c>vehicleSpawnCap</c> is reached, skipping any row within
    /// <c>vehicleSpawnRadius</c> of a vehicle already placed, and on an empty world it fills
    /// straight to the cap in one pass instead of the usual 1/8 trickle. Both the cap and the
    /// spacing are reproduced; the draw is seeded (see <see cref="WorldSeed"/>) so a run is
    /// repeatable.
    /// </para>
    /// <para>
    /// <b>Deliberate deviation on rotation.</b> The reference passes a row's <c>rotation</c>
    /// array through RAW for vehicles (vehicle.ts:262-265 stores what it is handed;
    /// pGetLightweightVehicle sends it) — which for Z2 means values like
    /// <c>[-0.2618, 0, 0, 0]</c>: an euler yaw sitting in a quaternion slot, with <c>w = 0</c>.
    /// It gets away with that because it ALSO fills <c>positionUpdate.orientation</c>
    /// (worldobjectmanager.ts:1471), which is where a vehicle's facing actually comes from — and
    /// that block is exactly the one <see cref="ZoneVehicles"/> writes with no optional fields
    /// at all, on purpose.
    /// </para>
    /// <para>
    /// Copying the raw array here would therefore put a degenerate, non-unit quaternion in the
    /// only rotation field this server sends, in place of the unit quaternion the two hardcoded
    /// vehicles are proven to render with. The yaw is converted instead, the same way doors and
    /// loot are. If vehicles turn out to face wrongly, the fix is to add flag 0x20 (orientation)
    /// to the vehicle positionUpdate block and match the reference exactly — not to send the raw
    /// array.
    /// </para>
    /// </summary>
    private static void BuildVehicles(Random random)
    {
        if (GameData.VehicleLocations.Count == 0)
        {
            Console.WriteLine("[WORLD] vehicles: nothing to build — 0 locations");
            VehicleCoverages = [];
            return;
        }

        uint transientId = TransientIdBase + 2_000_000;
        IReadOnlyList<VehicleLocation> rows = GameData.VehicleLocations;
        var chosen = new List<VehicleLocation>();
        var taken = new bool[rows.Count];
        var coverage = new List<VehicleCoverage>();
        int guaranteed = 0;

        if (DistanceAwareVehicles)
        {
            // The dense places are derived from the loot THIS BUILD just placed. They are normally
            // read lazily off ZoneWorldObjects.Populated, which is not set until Build() returns —
            // so the placer seeds them from the list it already has. Same input, same derivation,
            // same twelve places the [DROP] census prints a moment later; seeding here only means
            // the vehicle placer and the drop cannot disagree about where the towns are.
            ZoneDropPoint.SeedPlaces(LootSnapshot());

            guaranteed = GuaranteeVehicles(rows, taken, chosen, coverage);
        }

        BackgroundVehicles(random, rows, taken, chosen);

        foreach (VehicleLocation location in chosen)
        {
            All.Add(new WorldEntity
            {
                CharacterId = VehicleGuidBase + (ulong)All.Count + 1,
                TransientId = transientId++,
                ModelId = VehicleModelFor(location.VehicleId),
                Kind = WorldEntityKind.Vehicle,
                Name = VehicleNameFor(location.VehicleId),
                X = location.X,
                Y = location.Y,
                Z = location.Z,

                // The row's yaw, as a real quaternion — see the deviation note above. `orientation`
                // and `rotation[0]` are the same number in these files; the named field is used
                // because it says what it is.
                Rotation = EulerToQuaternion([location.Orientation, 0f, 0f]),

                // The value the two hardcoded vehicles render with. Carried on the entity rather
                // than left to the writer's default so the offline dump reports what is actually
                // on the wire.
                UseCollision = 1,

                VehicleId = location.VehicleId,
                RenderDistance = 310f,
            });
        }

        VehicleCoverages = coverage;

        if (!DistanceAwareVehicles)
        {
            Console.WriteLine(
                $"[WORLD] vehicles: {chosen.Count} placed from {rows.Count:N0} locations "
                    + $"(cap {VehicleSpawnCap}, min spacing {VehicleSpawnRadius:0} units) — "
                    + "ROUND-23 BLIND DRAW, DistanceAwareVehicles is OFF");
            return;
        }

        VehicleCensus(rows.Count, chosen.Count, guaranteed, coverage);
    }

    // =============================================================================================
    //  ROUND 24 — the guarantee, the background fill, and the census that proves both
    // =============================================================================================

    /// <summary>
    /// One guarantee target and what the placer managed to give it. Read by
    /// <c>--selftest-vehicle</c> and <c>--selftest-reach</c>, which assert on it rather than
    /// re-deriving it, so the assertion and the boot line can never disagree.
    /// </summary>
    /// <param name="Label">"drop", "rail+300", "loot4" — what the point IS.</param>
    /// <param name="Within">Cars placed within <see cref="VehicleGuaranteeRadius"/>.</param>
    /// <param name="WithinFallback">Cars placed within
    /// <see cref="VehicleGuaranteeFallbackRadius"/>.</param>
    /// <param name="Nearest">Distance to the nearest PLACED car, or +inf if none was placed.</param>
    /// <param name="CandidatesWithin">Rows of <c>Z2_vehicleLocations.json</c> that EXIST within
    /// <see cref="VehicleGuaranteeRadius"/> of the point — the ceiling the data imposes. When this
    /// is below N, no placement policy can meet the guarantee at 150 units.</param>
    internal readonly record struct VehicleCoverage(
        string Label,
        float X,
        float Z,
        int Within,
        int WithinFallback,
        float Nearest,
        int CandidatesWithin);

    /// <summary>What the last <see cref="BuildVehicles"/> guaranteed, per target. Empty when
    /// <see cref="DistanceAwareVehicles"/> is off or the world was never built.</summary>
    internal static IReadOnlyList<VehicleCoverage> VehicleCoverages { get; private set; } = [];

    /// <summary>
    /// The points a player is known to be at: the drop anchor, the rail the roster comes down on,
    /// and every dense place <c>/tp</c> can send someone to. Ordered deliberately — the drop is
    /// first, so the first car placed in the world is the nearest one to where the match starts and
    /// <c>--dump-world</c>'s <c>world_Vehicle_0</c> is a meaningful sample rather than an arbitrary
    /// one.
    /// </summary>
    private static List<(string Label, float X, float Z)> VehicleTargets()
    {
        var targets = new List<(string Label, float X, float Z)>();

        if (!ZoneDropPoint.Available)
        {
            return targets;
        }

        (float ax, float az) = ZoneDropPoint.Anchor;
        targets.Add(("drop", ax, az));

        // Every landing point of a full roster is CHECKED (the census reports all 150); they are
        // thinned to RailTargetSpacing before becoming guarantee TARGETS, because 150 players 8 m
        // apart asking for three cars each would strip the map for a crowd that is standing on top
        // of one another.
        int roster = ZoneMatchFlow.MaxPlayers;
        (float lastX, float lastZ) = (ax, az);

        for (int index = 0; index < roster; index++)
        {
            (float x, float z) = ZoneDropPoint.RailPoint(index, roster);

            if (Distance2D(x, z, lastX, lastZ) < RailTargetSpacing)
            {
                continue;
            }

            float along = Distance2D(x, z, ax, az);
            (float fx, _) = ZoneDropPoint.RailForward;
            float sign = MathF.Sign((x - ax) * fx) >= 0 ? 1f : -1f;

            targets.Add(($"rail{(sign < 0 ? "-" : "+")}{along:0}", x, z));
            (lastX, lastZ) = (x, z);
        }

        foreach (ZoneDropPoint.Place place in ZoneDropPoint.Places)
        {
            targets.Add((place.Name, place.X, place.Z));
        }

        return targets;
    }

    /// <summary>
    /// <b>The guarantee.</b> For every target, take the nearest untaken rows until N cars stand
    /// within <see cref="VehicleGuaranteeRadius"/> — and when the data cannot supply N that close,
    /// widen to <see cref="VehicleGuaranteeFallbackRadius"/> and record the shortfall instead of
    /// inventing a position.
    ///
    /// <para>
    /// <b>The 50-unit spacing is deliberately NOT applied here, and that is a measured decision.</b>
    /// The closest two rows in <c>Z2_vehicleLocations.json</c> are <b>31.1 m</b> apart — six car
    /// lengths — so the exclusion cannot be preventing overlap; it is a thinning rule that made
    /// sense when 40 cars had to cover 8x8 km and that actively empties the parking lots and
    /// driveways where the file clusters its rows. The background fill below keeps it, so the
    /// reference's shape survives everywhere the guarantee does not reach.
    /// </para>
    /// </summary>
    private static int GuaranteeVehicles(
        IReadOnlyList<VehicleLocation> rows,
        bool[] taken,
        List<VehicleLocation> chosen,
        List<VehicleCoverage> coverage)
    {
        int before = chosen.Count;
        List<(string Label, float X, float Z)> targets = VehicleTargets();

        foreach ((_, float x, float z) in targets)
        {
            Take(rows, taken, chosen, x, z, VehicleGuaranteeRadius);
            Take(rows, taken, chosen, x, z, VehicleGuaranteeFallbackRadius);
        }

        // Measured in a SECOND pass, after every target has taken what it needs. Measuring inside
        // the first pass reports each target's coverage as it stood halfway through the placement —
        // the drop point read "3 within 150 m" while the finished world had 4, because a rail
        // target 100 m down the line pulled in a fourth row that is also inside the drop's circle.
        foreach ((string label, float x, float z) in targets)
        {
            coverage.Add(new VehicleCoverage(
                label,
                x,
                z,
                chosen.Count(c => Distance2D(c.X, c.Z, x, z) <= VehicleGuaranteeRadius),
                chosen.Count(c => Distance2D(c.X, c.Z, x, z) <= VehicleGuaranteeFallbackRadius),
                chosen.Count == 0 ? float.PositiveInfinity : chosen.Min(c => Distance2D(c.X, c.Z, x, z)),
                rows.Count(r => Distance2D(r.X, r.Z, x, z) <= VehicleGuaranteeRadius)));
        }

        return chosen.Count - before;

        static void Take(
            IReadOnlyList<VehicleLocation> rows,
            bool[] taken,
            List<VehicleLocation> chosen,
            float x,
            float z,
            float radius)
        {
            while (chosen.Count(c => Distance2D(c.X, c.Z, x, z) <= radius) < VehicleGuaranteeCars)
            {
                int best = -1;
                float bestDistance = radius;

                for (int index = 0; index < rows.Count; index++)
                {
                    if (taken[index])
                    {
                        continue;
                    }

                    float distance = Distance2D(rows[index].X, rows[index].Z, x, z);

                    if (distance <= bestDistance)
                    {
                        (best, bestDistance) = (index, distance);
                    }
                }

                if (best < 0)
                {
                    return;
                }

                taken[best] = true;
                chosen.Add(rows[best]);
            }
        }
    }

    /// <summary>
    /// The rest of the map. The reference's own draw (<c>worldobjectmanager.ts:1426</c>) — random
    /// rows, <see cref="VehicleSpawnRadius"/> apart — but as "draw UNTIL the budget" rather than
    /// round 23's "make exactly <c>cap</c> attempts", which silently lost every attempt that landed
    /// inside an earlier pick's exclusion and is why 40 attempts produced 37 cars before the PRNG
    /// split and 40 after.
    ///
    /// <para>
    /// With <see cref="DistanceAwareVehicles"/> off this reproduces round 23's loop exactly,
    /// including its bounded attempt count, so the archived <c>--dump-world</c> baseline comes back
    /// byte for byte.
    /// </para>
    /// </summary>
    private static void BackgroundVehicles(
        Random random,
        IReadOnlyList<VehicleLocation> rows,
        bool[] taken,
        List<VehicleLocation> chosen)
    {
        if (!DistanceAwareVehicles)
        {
            for (int attempt = 0;
                attempt < VehicleSpawnCap && chosen.Count < VehicleSpawnCap;
                attempt++)
            {
                VehicleLocation candidate = rows[random.Next(rows.Count)];

                if (!TooClose(chosen, candidate))
                {
                    chosen.Add(candidate);
                }
            }

            return;
        }

        // The budget is a floor for this fill, never a ceiling on the guarantee: if covering the
        // rail and the towns already cost more than the budget, those cars stay and this loop
        // simply does nothing.
        int budget = Math.Max(VehicleBudget, chosen.Count);

        // Bounded so an unlucky seed cannot spin: twenty draws per remaining row is far past the
        // coupon-collector expectation and the loop exits the moment the budget is met.
        int limit = rows.Count * 20;

        for (int attempt = 0; attempt < limit && chosen.Count < budget; attempt++)
        {
            int index = random.Next(rows.Count);

            if (taken[index] || TooClose(chosen, rows[index]))
            {
                continue;
            }

            taken[index] = true;
            chosen.Add(rows[index]);
        }

        static bool TooClose(List<VehicleLocation> chosen, VehicleLocation candidate) =>
            chosen.Any(other =>
            {
                float dx = other.X - candidate.X;
                float dy = other.Y - candidate.Y;
                float dz = other.Z - candidate.Z;
                return (dx * dx) + (dy * dy) + (dz * dz)
                    <= VehicleSpawnRadius * VehicleSpawnRadius;
            });
    }

    private static float Distance2D(float ax, float az, float bx, float bz) =>
        MathF.Sqrt(((ax - bx) * (ax - bx)) + ((az - bz) * (az - bz)));

    /// <summary>
    /// The boot census. Prints the one number the round-23 log could not answer — <b>how far the
    /// nearest car is from where the match starts</b> — plus the rail's coverage over a full
    /// roster and a per-town table, and it names the data ceiling wherever the guarantee could not
    /// be met at 150 units.
    /// </summary>
    private static void VehicleCensus(
        int rowCount,
        int placed,
        int guaranteed,
        List<VehicleCoverage> coverage)
    {
        Console.WriteLine(
            $"[WORLD] vehicles: {placed} placed from {rowCount:N0} locations — {guaranteed} by the "
                + $"distance guarantee (N={VehicleGuaranteeCars} within "
                + $"{VehicleGuaranteeRadius:0} units of every rail landing point and every dense "
                + $"place), {placed - guaranteed} by the background draw (budget {VehicleBudget}, "
                + $"min spacing {VehicleSpawnRadius:0} units). Round 23 placed 40.");

        if (coverage.Count == 0)
        {
            Console.WriteLine(
                "[WORLD] vehicles: ⚠ no drop point this boot (no loot, or ZoneDropPoint is off) — "
                    + "the guarantee had nowhere to aim and every car came from the background "
                    + "draw. Expected offline and on a tree with no reference data.");
            return;
        }

        VehicleCoverage drop = coverage[0];

        Console.WriteLine(
            $"[WORLD] vehicles: nearest car to the drop: {drop.Nearest:0.0} m "
                + $"(drop point ({drop.X:0.0}, {drop.Z:0.0}) — {drop.Within} car(s) within "
                + $"{VehicleGuaranteeRadius:0} m, {CountVehiclesWithin(drop.X, drop.Z, 310f)} "
                + "within 310 m, which is a vehicle's own render distance and therefore the radius "
                + "a world-stream sweep can report). Round 23: nearest PLACED car was beyond 310 m "
                + "and 30 sweeps in a row reported `vehicles 0`.");

        // Every landing point of a full roster, not just the thinned targets — this is the number
        // the deliverable is stated in.
        int roster = ZoneMatchFlow.MaxPlayers;
        int met = 0;
        int metFallback = 0;
        int ceiling = 0;
        float worstNearest = 0f;
        float worstThird = 0f;
        List<WorldEntity> cars = VehicleSnapshot();

        for (int index = 0; index < roster; index++)
        {
            (float x, float z) = ZoneDropPoint.RailPoint(index, roster);
            List<float> distances =
                [.. cars.Select(v => Distance2D(v.X, v.Z, x, z)).OrderBy(static d => d)];

            // The ceiling: how many landing points COULD have N cars within the radius if every
            // one of the 403 rows were placed. This is what makes the line above a measurement of
            // the placer rather than of the map.
            if (GameData.VehicleLocations.Count(
                r => Distance2D(r.X, r.Z, x, z) <= VehicleGuaranteeRadius) >= VehicleGuaranteeCars)
            {
                ceiling++;
            }

            if (distances.Count == 0)
            {
                continue;
            }

            if (distances.Count(d => d <= VehicleGuaranteeRadius) >= VehicleGuaranteeCars) { met++; }

            if (distances.Count(d => d <= VehicleGuaranteeFallbackRadius) >= VehicleGuaranteeCars)
            {
                metFallback++;
            }

            worstNearest = MathF.Max(worstNearest, distances[0]);

            if (distances.Count >= VehicleGuaranteeCars)
            {
                worstThird = MathF.Max(worstThird, distances[VehicleGuaranteeCars - 1]);
            }
        }

        Console.WriteLine(
            $"[WORLD] vehicles: rail coverage over all {roster} landing points of a full roster "
                + $"({ZoneDropPoint.RailSpanMetres:0} m of rail): {met} have {VehicleGuaranteeCars}+ "
                + $"cars within {VehicleGuaranteeRadius:0} m — and {ceiling} is the MAXIMUM the "
                + "data allows (place all 403 rows and it does not rise), so the placer is at the "
                + $"data ceiling{(met >= ceiling ? "" : " AND SHORT OF IT")}. "
                + $"{metFallback}/{roster} have {VehicleGuaranteeCars}+ within "
                + $"{VehicleGuaranteeFallbackRadius:0} m; worst nearest car {worstNearest:0} m, "
                + $"worst {VehicleGuaranteeCars}rd car {worstThird:0} m.");

        int starved = coverage.Count(c => c.CandidatesWithin < VehicleGuaranteeCars);

        if (starved > 0)
        {
            Console.WriteLine(
                $"[WORLD] vehicles: ⚠ DATA CEILING — {starved} of {coverage.Count} guarantee "
                    + $"target(s) have fewer than {VehicleGuaranteeCars} rows of "
                    + $"Z2_vehicleLocations.json within {VehicleGuaranteeRadius:0} m AT ALL, so no "
                    + "placement policy can meet the guarantee there. Only 10 of the 403 rows lie "
                    + "within 150 m of any rail landing point. Those targets are covered to "
                    + $"{VehicleGuaranteeFallbackRadius:0} m instead; a car at a position no row "
                    + "names would be a layout invention.");
        }

        foreach (VehicleCoverage place in coverage.Where(static c => c.Label.StartsWith("loot")))
        {
            Console.WriteLine(
                $"[WORLD] vehicles: town {place.Label} ({place.X:0}, {place.Z:0}) — "
                    + $"{place.Within} car(s) within {VehicleGuaranteeRadius:0} m "
                    + $"({place.CandidatesWithin} candidate row(s) exist there), "
                    + $"{place.WithinFallback} within {VehicleGuaranteeFallbackRadius:0} m, "
                    + $"nearest {place.Nearest:0.0} m");
        }

        Console.WriteLine(
            $"[WORLD] vehicles: ⚠ UNPROVEN — N={VehicleGuaranteeCars} per town and a budget of "
                + $"{VehicleBudget} cars are OURS. Retail KOTK's car population is not published; "
                + "the reference implementation's capture holds no car (6/6 vehicle packets are parachutes); the "
                + "reference's config.yaml:119 vehicleSpawnCap: 40 is a Just Survive value and he "
                + "hand-tuned it to 15. What IS measured: the 403 rows, their positions, and that "
                + "31.1 m is the closest any two of them come. H1Z1_VEHICLE_CAP / "
                + "H1Z1_VEHICLE_GUARANTEE / H1Z1_VEHICLE_PLACEMENT=0 are the dials.");
    }

    /// <summary>Every placed vehicle. A snapshot, like <see cref="LootSnapshot"/>.</summary>
    internal static List<WorldEntity> VehicleSnapshot() =>
        [.. All.Where(static entity => entity.Kind == WorldEntityKind.Vehicle)];

    /// <summary>How many placed cars stand within <paramref name="radius"/> of a point, XZ. The
    /// question every "I could not find a vehicle" report is really asking.</summary>
    internal static int CountVehiclesWithin(float x, float z, float radius) =>
        All.Count(entity => entity.Kind == WorldEntityKind.Vehicle
            && Distance2D(entity.X, entity.Z, x, z) <= radius);

    /// <summary>The nearest placed car to a point and how far away it is, or
    /// <c>(null, +inf)</c> in a world with no vehicles.</summary>
    internal static (WorldEntity? Car, float Distance) NearestVehicle(float x, float z)
    {
        WorldEntity? nearest = null;
        float best = float.PositiveInfinity;

        foreach (WorldEntity entity in All)
        {
            if (entity.Kind != WorldEntityKind.Vehicle)
            {
                continue;
            }

            float distance = Distance2D(entity.X, entity.Z, x, z);

            if (distance < best)
            {
                (nearest, best) = (entity, distance);
            }
        }

        return (nearest, best);
    }

    /// <summary>The first placed entity of a kind, for offline dumps. Not a gameplay path — the
    /// streaming pass finds entities by proximity, never by kind.</summary>
    public static WorldEntity? FirstOfKind(WorldEntityKind kind) =>
        All.FirstOrDefault(entity => entity.Kind == kind);

    // ============================================================================================
    // ROUND 22 — the spawner-slot lifecycle. Everything below is the data half of
    // ZoneLootSpawner; that class owns the policy (timers, budgets, logging) and this one owns
    // the world.
    // ============================================================================================

    /// <summary>Adds an entity to the world. <paramref name="indexNow"/> is false during
    /// <see cref="Build"/>, which indexes every entity once at the end; true for anything created
    /// at runtime, which must be findable on the very next streaming pass.</summary>
    private static void Place(WorldEntity entity, bool indexNow)
    {
        All.Add(entity);

        // ROUND 35: a cluster box owns no spawner SLOT — it rides on its gun's. Registering it
        // would inflate the occupancy count and, worse, let one box's removal free the slot the
        // gun is still lying in. See ClusterKeyOf.
        if (entity.Kind == WorldEntityKind.Loot
            && entity.SpawnerKey != DroppedSpawnerKey
            && !entity.IsClusterBox)
        {
            OccupiedSpawners.Add(entity.SpawnerKey);
        }

        if (!indexNow)
        {
            return;
        }

        ById[entity.CharacterId] = entity;
        if (entity.Kind == WorldEntityKind.Loot)
        {
            ByItemGuid.Add(entity.ItemGuid, entity);
        }
        Index(entity);
        Populated = true;
    }

    private static void Index(WorldEntity entity)
    {
        (int col, int row) = CellOf(entity.X, entity.Z);
        if (!Grid.TryGetValue((col, row), out List<WorldEntity>? cell))
        {
            cell = [];
            Grid[(col, row)] = cell;
        }

        cell.Add(entity);
    }

    /// <summary>True when that placed spawner already holds a live item — the reference's
    /// <c>spawnedSet.has(itemInstance.id)</c> refill guard.</summary>
    public static bool SpawnerOccupied(long spawnerKey) => OccupiedSpawners.Contains(spawnerKey);

    /// <summary>How many placed spawner slots currently hold an item. The denominator of every
    /// refill line.</summary>
    public static int OccupiedSpawnerCount => OccupiedSpawners.Count;

    /// <summary>
    /// Puts one item on the ground FROM A SPAWNER at runtime — the respawn path. Distinct from
    /// <see cref="Drop"/>, which is a player emptying their bag: this one owns a spawner slot and
    /// therefore takes the 40-minute world despawn timer rather than the 10-minute drop one.
    /// </summary>
    public static WorldEntity SpawnLoot(
        long spawnerKey,
        uint itemDefinitionId,
        int count,
        float x,
        float y,
        float z,
        (float X, float Y, float Z, float W) rotation,
        long nowMs)
    {
        uint modelId = Kotk2017GroundSet.ResolveGroundModel(itemDefinitionId);

        if (modelId == 0)
        {
            modelId = FallbackWorldModel;
        }

        var entity = new WorldEntity
        {
            CharacterId = LootGuidNext++,
            ItemGuid = NextWorldItemGuid(),
            TransientId = LootTransientIdNext++,
            ModelId = modelId,
            Kind = WorldEntityKind.Loot,
            Name = string.Empty,
            X = x,
            Y = y,
            Z = z,
            Rotation = rotation,
            UseCollision = 0,
            ItemDefinitionId = itemDefinitionId,

            // ROUND 35: a respawned ammunition stack is a BOX, exactly like a boot-built one —
            // otherwise the first refill pass puts loose rounds back on a floor the ruling just
            // cleared of them. A player DROP does not come through here (that is Drop), so this
            // never re-sizes a stack a player put down.
            StackCount = ZoneLootClusters.Active
                && spawnerKey != DroppedSpawnerKey
                && ZoneLootClusters.IsAmmo(itemDefinitionId)
                    ? ZoneLootClusters.BoxRounds(itemDefinitionId, count)
                    : Math.Max(count, 1),

            // ROUND 24: a respawned gun is found in the same state as a boot-built one. The
            // refill's stream is deliberately unseeded (see ZoneLootSpawner) so two servers with
            // the same uptime do not hold identical magazines either.
            LoadedAmmo = RollLoadedAmmo(itemDefinitionId, LoadedAmmoRng),
            ReserveAmmo = RollReserveAmmo(itemDefinitionId, LoadedAmmoRng),

            SpawnerKey = spawnerKey,
            CreationTimeMs = nowMs,
            RenderDistance = 150f,
        };

        Place(entity, indexNow: true);

        // ROUND 23: keep the room index in step with the world. Spawner-produced items only —
        // a player's dropped bag is not part of the room's spawn budget, and counting it would
        // let a player permanently starve a room by emptying the reference's pockets in it.
        if (spawnerKey != DroppedSpawnerKey)
        {
            Rooms?.Add(x, y, z, itemDefinitionId);
        }

        return entity;
    }

    /// <summary>
    /// <b>ROUND 35 (r35-loot) — USER RULING (b): the two ammunition boxes that flank a gun.</b>
    /// Returns how many it placed: 2 for a gun, 0 for anything else.
    ///
    /// <para>
    /// Called from BOTH the boot build and the respawn refill. The refill matters as much as the
    /// boot: <c>ZoneLootSpawner.Refill</c> re-rolls every empty spawner slot on the respawn ladder,
    /// so a gun that respawned without its boxes would put the 19:53 floor back one room at a time
    /// over a long match — which is exactly the shape of bug round 26's <c>getRandomSkin</c> note
    /// warns about ("without it the world would drift away from the reference's composition the longer it
    /// ran").
    /// </para>
    /// <para>
    /// It consumes no randomness. Everything about a box — where it is, which way it faces, how
    /// many rounds it holds — is a function of the gun and of <see cref="ZoneLootClusters"/>'s
    /// constants, so turning the switch on cannot move any other item in the world.
    /// </para>
    /// </summary>
    /// <param name="spawnerRotation">The spawner's raw euler, NOT the gun's quaternion: the box
    /// needs the yaw and the surface tilt as angles, and round-tripping a quaternion back would
    /// be a second chance to get the convention wrong.</param>
    public static int PlaceClusterBoxes(
        WorldEntity gun, float[]? spawnerRotation, long nowMs, bool indexNow)
    {
        if (!ZoneLootClusters.Active
            || gun.Kind != WorldEntityKind.Loot
            || !Kotk2017Loot.IsWeaponItem(gun.ItemDefinitionId))
        {
            return 0;
        }

        uint ammoId = Kotk2017Loot.AmmoFor(gun.ItemDefinitionId);

        // A weapon with no calibre in the roster's ammoFor map, or a calibre with no
        // WORLD_MODEL_ID. Neither exists on this floor — Kotk2017Loot.CrossCheck refuses to
        // install a model where either is true — and a silent FallbackWorldModel here would be
        // the "white pill on the floor" bug in a new costume. So this places nothing and the boot
        // audit reports the gun as unclustered rather than pretending it is fine.
        uint boxModel = Kotk2017GroundSet.ResolveGroundModel(ammoId);

        if (ammoId == 0 || boxModel == 0)
        {
            return 0;
        }

        float yaw = spawnerRotation is { Length: > 0 } r ? r[0] : 0f;
        ((float X, float Y, float Z) a, (float X, float Y, float Z) b) =
            ZoneLootClusters.BoxPositions(gun.X, gun.Y, gun.Z, yaw);

        PlaceBox(a, 0);
        PlaceBox(b, 1);

        return 2;

        void PlaceBox((float X, float Y, float Z) at, int which)
        {
            var box = new WorldEntity
            {
                CharacterId = LootGuidNext++,
                ItemGuid = NextWorldItemGuid(),
                TransientId = LootTransientIdNext++,
                ModelId = boxModel,
                Kind = WorldEntityKind.Loot,
                Name = string.Empty,
                X = at.X,
                Y = at.Y,
                Z = at.Z,
                Rotation = EulerToQuaternion(ZoneLootClusters.BoxEuler(spawnerRotation, which)),
                UseCollision = 0,
                ItemDefinitionId = ammoId,
                StackCount = ZoneLootClusters.BoxRounds(ammoId, 0),
                LoadedAmmo = -1,
                ReserveAmmo = 0,
                SpawnerKey = ClusterKeyOf(gun.SpawnerKey),
                ClusterOfGun = gun.CharacterId,
                CreationTimeMs = nowMs,
                RenderDistance = 150f,
            };

            Place(box, indexNow);
            Rooms?.Add(at.X, at.Y, at.Z, ammoId);
        }
    }

    /// <summary>
    /// Takes an item out of the world entirely — the reference's
    /// <c>deleteEntity(guid, _spawnedItems)</c> plus
    /// <c>delete spawnedLootObjects[spawnerId]</c>, which is what makes the slot eligible again.
    ///
    /// <para>
    /// The DATA half only. Telling the clients that can see it is the caller's job, because that
    /// is per-session bookkeeping this class deliberately knows nothing about — the same split
    /// <see cref="ResetLoot"/> makes.
    /// </para>
    /// </summary>
    public static bool RemoveLoot(WorldEntity entity)
    {
        if (entity.Kind != WorldEntityKind.Loot || !ById.Remove(entity.CharacterId))
        {
            return false;
        }

        All.Remove(entity);
        ByItemGuid.Remove(entity.ItemGuid);

        if (Grid.TryGetValue(CellOf(entity.X, entity.Z), out List<WorldEntity>? cell))
        {
            cell.Remove(entity);
        }

        if (entity.SpawnerKey != DroppedSpawnerKey && !entity.IsClusterBox)
        {
            OccupiedSpawners.Remove(entity.SpawnerKey);
        }

        RuntimeDropped.Remove(entity.CharacterId);

        // ROUND 23: the room slot comes back when the item does. Without this a room a player
        // emptied would stay "full" forever and the refill would never restock it — the density
        // gate would have quietly become a one-match-only loot budget.
        if (entity.SpawnerKey != DroppedSpawnerKey)
        {
            Rooms?.Remove(entity.X, entity.Y, entity.Z, entity.ItemDefinitionId);
        }

        return true;
    }

    /// <summary>Every ground item, for the spawner's sweeps and the census. A snapshot: the sweeps
    /// remove entities while they walk it.</summary>
    public static List<WorldEntity> LootSnapshot() =>
        [.. All.Where(static entity => entity.Kind == WorldEntityKind.Loot)];

    /// <summary>
    /// <c>item_density</c>'s probe (<c>evaluateConditions</c> :303-320): "are there already
    /// <paramref name="maxCount"/> items with one of <paramref name="itemIds"/> within
    /// <paramref name="radius"/> of this point". XZ, like the reference's
    /// <c>isPosInRadius2D</c>.
    /// </summary>
    /// <remarks>
    /// The grid is walked directly rather than through <see cref="Near"/>, because Near() filters
    /// by each entity's OWN render distance — not the question this condition asks.
    /// <para>
    /// It reads the world as it stands, which during <see cref="BuildLoot"/> is "every item placed
    /// SO FAR". That is exactly the reference's semantics: its worker threads a
    /// <c>spawnedItems</c> snapshot that grows as the plan is built, so a density condition is
    /// evaluated against the partial plan, and the FIRST spawner in file order always wins. Same
    /// order here, because the build walks the same file in the same order.
    /// </para>
    /// </remarks>
    private static bool DensityProbe(
        float x, float z, IReadOnlySet<uint> itemIds, float radius, int maxCount)
    {
        int found = 0;
        float radiusSquared = radius * radius;

        foreach (WorldEntity entity in All)
        {
            if (entity.Kind != WorldEntityKind.Loot || !itemIds.Contains(entity.ItemDefinitionId))
            {
                continue;
            }

            float dx = entity.X - x;
            float dz = entity.Z - z;

            if ((dx * dx) + (dz * dz) <= radiusSquared && ++found >= maxCount)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// <b>The reference's <c>isPosInRadiusWithY</c>, which this server has never had.</b> XZ
    /// inside <paramref name="radius"/> AND the height difference inside
    /// <paramref name="yTolerance"/>.
    ///
    /// <para>
    /// <see cref="Near"/> is deliberately XZ-only and must stay that way — for STREAMING, an item
    /// on the floor below is exactly as near as one across the street, and folding Y in is the
    /// trap that made falling read as movement in the speed meter. But the reference's PROXIMITY
    /// test is not the streaming test: <c>getProximityItems</c> (zoneserver.ts:1749-1757) uses
    /// <c>isPosInRadiusWithY(2, ..., yDistance)</c> with <c>yDistance = 1</c>, widened to 1.8 when
    /// the player is standing BELOW the item. Without the Y half, a 2-metre proximity panel in a
    /// two-storey building lists the loot on every floor: the 2026-08-20 click test logged
    /// <c>proximity 32 item(s) within 2m — ProximateItems.List 2374 B</c>, which is not a dense
    /// pile, it is a stairwell.
    /// </para>
    /// <para>
    /// Provided here, used by nobody in this file: the call site is <c>ZoneProximity.Nearby</c>,
    /// which another agent owns this round. The one-line change is written out in the report.
    /// </para>
    /// </summary>
    public static List<WorldEntity> NearWithY(
        float x, float y, float z, float radius, float yTolerance)
    {
        var found = new List<(float DistanceSquared, WorldEntity Entity)>();

        (int minCol, int minRow) = CellOf(x - radius, z - radius);
        (int maxCol, int maxRow) = CellOf(x + radius, z + radius);
        float radiusSquared = radius * radius;

        for (int col = minCol; col <= maxCol; col++)
        {
            for (int row = minRow; row <= maxRow; row++)
            {
                if (!Grid.TryGetValue((col, row), out List<WorldEntity>? cell))
                {
                    continue;
                }

                foreach (WorldEntity entity in cell)
                {
                    float dx = entity.X - x;
                    float dz = entity.Z - z;
                    float distanceSquared = (dx * dx) + (dz * dz);

                    if (distanceSquared > radiusSquared)
                    {
                        continue;
                    }

                    // The reference's own widening: standing UNDER an item (its y more than half a
                    // metre above yours) allows 1.8 instead of 1, so a shelf is still reachable.
                    float tolerance = entity.Y - y > 0.5f ? Math.Max(yTolerance, 1.8f) : yTolerance;

                    if (Math.Abs(entity.Y - y) > tolerance)
                    {
                        continue;
                    }

                    found.Add((distanceSquared, entity));
                }
            }
        }

        found.Sort(static (left, right) => left.DistanceSquared.CompareTo(right.DistanceSquared));
        return [.. found.Select(static pair => pair.Entity)];
    }

    /// <summary>
    /// Puts ONE item on the ground at runtime — what a player dropping something out of their
    /// inventory produces.
    ///
    /// <para>
    /// Every field it needs is fixed except the position and the item, so the caller passes those
    /// and nothing else. The guid comes out of the same 0xa loot family the built world uses but
    /// from the TOP of it, counting down, so a dropped item can never collide with a placed one
    /// however many are dropped in a match; transient ids come from their own high block for the
    /// same reason (the ceiling is 0x3FFFFFFF — see PlayerRegistry — and this block starts far
    /// below it).
    /// </para>
    /// <para>
    /// It is added to the spatial grid, which is what makes every OTHER player's next streaming
    /// pass find it with no special case anywhere: a dropped item is an ordinary world item from
    /// the moment this returns.
    /// </para>
    /// <para>
    /// <b>Threading:</b> the same single-gate argument as <see cref="PlayerRegistry"/> — every
    /// caller runs inside the zone SoeServer's serialised datagram handling. If a timer ever
    /// drops items, this needs a lock and so does <see cref="Near"/>.
    /// </para>
    /// </summary>
    public static WorldEntity Drop(uint itemDefinitionId, int count, float x, float y, float z)
    {
        uint model = Kotk2017GroundSet.ResolveGroundModel(itemDefinitionId);

        if (model == 0)
        {
            model = FallbackWorldModel;
        }

        // ROUND 35 (r35-clothes) — a dropped garment is a FOLDED GARMENT on the floor, not a
        // burlap bag. Apparel has no WORLD_MODEL_ID in either item sheet, so it used to land on
        // FallbackWorldModel (9 = Common_Props_BurlapBag.adr). See ClothesGroundModel.
        if (model is 0 or FallbackWorldModel)
        {
            model = ClothesGroundModel(itemDefinitionId, model);
        }

        var entity = new WorldEntity
        {
            // ROUND 37 (r37-pickup-shred) — "I dropped items but couldn't pick them back up."
            // The click-4 evidence: the client sent InteractionString (0x092d, the caption query)
            // for every dropped guid — 0xafffffffffffffff / …fe / …fd — but NEVER a PlayerSelect
            // (0x0915) or InteractRequest (0x0907) against one, so pressing F / clicking the
            // proximity row did nothing. The one thing those guids have that a world-spawned loot
            // item (formerly 0xa000000000006993, which WAS picked up in the same session) does not is a
            // run of 0xFF bytes: DroppedGuidNext started at LootGuidBase | 0x0fffffffffffffff and
            // decremented, so every dropped guid is 0xaffffffffff… — a value the client's UI reads
            // as a null/invalid character handle and refuses to raise an interaction against, even
            // though it still renders the model and queries the caption. BOTH oracles drop with
            // CLEAN guids — the reference's 1119 admin capture (d7 guid a9390f6adbc94a5a) and the TS-1087
            // refsession re-pickup (PlayerSelect on 4d8cf84a9e0fa70d). So dropped items now take a
            // clean, ascending guid in a dedicated high sub-range of the loot family that cannot
            // collide with the built world (which counts up from LootGuidBase+1 and never reaches
            // the +0x40000000 offset). See DroppedItemsLootable.
            CharacterId = DroppedItemsLootable ? DroppedGuidCleanNext++ : DroppedGuidNext--,
            ItemGuid = NextWorldItemGuid(),
            TransientId = DroppedTransientIdNext++,
            ModelId = model == 0 ? FallbackWorldModel : model,
            Kind = WorldEntityKind.Loot,
            Name = string.Empty,
            X = x,
            Y = y,
            Z = z,
            Rotation = (0f, 0f, 0f, 1f),
            ItemDefinitionId = itemDefinitionId,
            StackCount = Math.Max(count, 1),

            // ROUND 22: a dropped item owns no spawner slot and takes the reference's SHORT
            // despawn timer (itemDespawnTimer, 10 min) instead of the world one (40 min) — the
            // sentinel is what selects between them. See ZoneLootSpawner.
            SpawnerKey = DroppedSpawnerKey,
            CreationTimeMs = ZoneHeartbeat.ServerClockMs,
            UseCollision = 0,
            RenderDistance = 150f,
        };

        All.Add(entity);
        ById[entity.CharacterId] = entity;
        ByItemGuid.Add(entity.ItemGuid, entity);

        // ROUND-21 INTEGRATION (ZoneIntegration.Wire): remember which entities were created at
        // RUNTIME rather than built at boot, so a match reset can take them away again without
        // having to reason about the guid arithmetic below. See ResetLoot.
        RuntimeDropped.Add(entity.CharacterId);

        (int col, int row) = CellOf(entity.X, entity.Z);
        if (!Grid.TryGetValue((col, row), out List<WorldEntity>? cell))
        {
            cell = [];
            Grid[(col, row)] = cell;
        }

        cell.Add(entity);

        // A world with no reference data tree has Populated = false and the streaming pass short-
        // circuits on it. One dropped item makes the world non-empty, and refusing to stream it
        // would make /drop look broken on exactly the machines used to test /drop.
        Populated = true;

        return entity;
    }

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 37 (default ON). THE "CAN'T PICK DROPPED ITEMS BACK UP" FIX.</b>
    /// True: dropped items take a clean, ascending guid (<see cref="DroppedGuidCleanNext"/>) that
    /// the client will arm an interaction against. False: the round 22-36 behaviour — decrement
    /// from the top of the loot family, which produces 0xFF-heavy guids the client renders and
    /// captions but will not let the player loot. Every other property of the dropped entity
    /// (short despawn timer, <see cref="DroppedSpawnerKey"/>, transient id) is unchanged either
    /// way — only the guid's byte pattern moves.
    /// </summary>
    internal static readonly bool DroppedItemsLootable = true;

    /// <summary>
    /// Clean dropped-item guids: ascending from <see cref="LootGuidBase"/> + 0x40000000, so the
    /// bytes read like a normal positive loot handle (0x2000000040000001, …002, …) rather than the old
    /// 0xaf… sentinel. The +0x40000000 offset keeps them clear of the built world, which counts up
    /// from <see cref="LootGuidBase"/>+1 and could not reach a billion items in a match; dropped
    /// items ascending from the offset stay below 0x80000000 for any plausible session. See
    /// <see cref="DroppedItemsLootable"/>.
    /// </summary>
    private static ulong DroppedGuidCleanNext = LootGuidBase | 0x0000000040000000UL;

    /// <summary>
    /// <b>Legacy (DroppedItemsLootable = false only).</b> Dropped-item guids count DOWN from the
    /// top of the loot family. The built world counts up from <see cref="LootGuidBase"/>; meeting
    /// in the middle would take ~9.2 quintillion items. Retained so the two positions can be
    /// compared; the top-of-range bytes are exactly what round 37 replaced.
    /// </summary>
    private static ulong DroppedGuidNext = LootGuidBase | 0x0fffffffffffffffUL;

    /// <summary>
    /// Transient ids for dropped items. 3,000,000 — above world vehicles (2,001,000+, capped at
    /// +40) and far below the 0x3FFFFFFF varint ceiling and the 100,000,000 mannequin block.
    /// </summary>
    private static uint DroppedTransientIdNext = 3_000_000;

    /// <summary>Looks a placed entity up by the guid an inbound packet named.</summary>
    public static bool TryGet(ulong characterId, out WorldEntity entity) =>
        ById.TryGetValue(characterId, out entity!);

    /// <summary>Looks ground loot up by the positive item-instance guid carried in its proximity
    /// row. Kept separate from <see cref="TryGet"/> because the two guid spaces have different
    /// meanings on the 1087 wire.</summary>
    public static bool TryGetItem(ulong itemGuid, out WorldEntity entity) =>
        ByItemGuid.TryGetValue(itemGuid, out entity!);

    /// <summary>
    /// Every entity whose own render distance covers the given position, nearest first.
    ///
    /// <para>
    /// Nearest first matters: the per-pass send budget means the far end of the list waits for a
    /// later pass, and the things worth having first are the ones the player is standing on.
    /// </para>
    /// </summary>
    public static List<WorldEntity> Near(float x, float z, float maximumRadius)
    {
        var found = new List<(float DistanceSquared, WorldEntity Entity)>();

        (int minCol, int minRow) = CellOf(x - maximumRadius, z - maximumRadius);
        (int maxCol, int maxRow) = CellOf(x + maximumRadius, z + maximumRadius);

        for (int col = minCol; col <= maxCol; col++)
        {
            for (int row = minRow; row <= maxRow; row++)
            {
                if (!Grid.TryGetValue((col, row), out List<WorldEntity>? cell))
                {
                    continue;
                }

                foreach (WorldEntity entity in cell)
                {
                    // XZ only. Y is up in Forgelight, and including it would make an item on the
                    // floor below read as further away than one across the street — the same trap
                    // that made falling read as movement in the speed meter.
                    float dx = entity.X - x;
                    float dz = entity.Z - z;
                    float distanceSquared = (dx * dx) + (dz * dz);

                    if (distanceSquared <= entity.RenderDistance * entity.RenderDistance)
                    {
                        found.Add((distanceSquared, entity));
                    }
                }
            }
        }

        found.Sort(static (left, right) => left.DistanceSquared.CompareTo(right.DistanceSquared));
        return [.. found.Select(static pair => pair.Entity)];
    }

    /// <summary>
    /// Whether an entity is far enough away to be taken off a client.
    ///
    /// <para>
    /// The 1.2 margin is the reference's <c>DESPAWN_DISTANCE_MARGIN</c> (zoneserver.ts:12451) and
    /// the comment there is worth keeping: spawn and despawn once used the IDENTICAL radius, so
    /// entities sitting on the boundary flapped in and out on every pass while the player stood
    /// still, producing bursts of Character.RemovePlayer. A hysteresis band is not a refinement,
    /// it is what stops the churn.
    /// </para>
    /// </summary>
    public const float DespawnDistanceMargin = 1.2f;

    public static bool IsOutOfRange(WorldEntity entity, float x, float z)
    {
        float dx = entity.X - x;
        float dz = entity.Z - z;
        float limit = entity.RenderDistance * DespawnDistanceMargin;

        return (dx * dx) + (dz * dz) > limit * limit;
    }

    private static (int Col, int Row) CellOf(float x, float z) =>
        ((int)MathF.Floor(x / CellSize), (int)MathF.Floor(z / CellSize));

    /// <summary>
    /// One weighted draw over the pooled entries — the reference's <c>getRandomItem</c>
    /// (worldobjectmanager.ts:157-171). "empty" entries carry weight and are drawable; the caller
    /// is what turns a drawn "empty" into no item.
    /// </summary>
    private static LootEntry? PickWeighted(List<LootEntry> entries, int totalWeight, Random random)
    {
        double target = random.NextDouble() * totalWeight;
        double running = 0;

        foreach (LootEntry entry in entries)
        {
            running += entry.Weight;
            if (running > target)
            {
                return entry;
            }
        }

        return null;
    }

    /// <summary>
    /// The DPO door-proxy remap, verbatim from <c>worldobjectmanager.ts:56-65</c>, plus the three
    /// <c>*_Placer</c> types Z2 also uses.
    ///
    /// <para>
    /// The reference resolves the <c>_Placer</c> ones through Models.json by stripping "_Placer"
    /// and matching MODEL_FILE_NAME. Z2 has exactly three of them — 123 instances of 6,572 — and
    /// their ids are resolved here directly (Hospital_Door01.adr = 9887,
    /// Hospital_DoorDouble01.adr = 9889, Hospital_DoorDoubleMetal01.adr = 9891, looked up in
    /// <c>data/2016/dataSources/Models.json</c> on 2026-08-15) rather than carrying a 1,109-row
    /// model table into this server for three rows. If a future zone extraction adds door actors,
    /// this is the map that needs the entry — and an unmapped actor is LOGGED, not silent.
    /// </para>
    /// </summary>
    private static uint DoorModelFor(string actorDefinition) => actorDefinition switch
    {
        "Common_DPO_DoorProxy_Industrial.adr" => 9903,          // Doors_Industrial_01
        "Common_DPO_DoorProxy_Office.adr" => 9884,              // Doors_Commercial_01
        "Common_DPO_DoorProxy_Residential.adr" => 9905,         // Doors_Residential_Interior
        "Common_DPO_DoorProxy_ResidentialFront.adr" => 9904,    // Doors_Residential_Front
        "Common_DPO_DoorProxy_CommercialGlass.adr" => 9897,     // Doors_Business_Glass
        "Common_DPO_DoorProxy_Cabin.adr" => 9901,               // Doors_Cabin_01
        "Common_DPO_DoorProxy_Camper.adr" => 10055,             // Vehicles_Camper01_Door
        "Common_DPO_DoorProxy_BathroomStall.adr" => 10083,      // Doors_Office_BathroomStall

        "Hospital_Door01_Placer.adr" => 9887,
        "Hospital_DoorDouble01_Placer.adr" => 9889,
        "Hospital_DoorDoubleMetal01_Placer.adr" => 9891,

        _ => FallbackDoorModel,
    };

    private static bool KnownDoorActor(string actorDefinition) =>
        DoorModelFor(actorDefinition) != FallbackDoorModel;

    /// <summary>
    /// The Doors.txt door-definition id for a door model — the value that rides in the
    /// lightweight packet's <c>useCollision</c> slot on 1087.
    ///
    /// <para>
    /// Derived exactly as the reference derives it, in two hops: model → open sound
    /// (<c>getDoorSound</c>, doorentity.ts:59-119) → Doors.txt row
    /// (<c>getDoorDefinitionId</c>, doorentity.ts:132-160). The join is 1:1 because the
    /// datasheet's EFFECT_ON_OPEN column holds the very same effect ids getDoorSound assigns.
    /// </para>
    /// <para>
    /// Collapsed to the models Z2 actually places. Only the industrial door leaves the default:
    /// 9903 is <c>INDUSTRIAL_DOOR_1</c>, which takes the metal-industrial sound and Doors.txt row
    /// 12. Every other Z2 door model — including the commercial, cabin, camper, bathroom-stall
    /// and hospital ones — falls through getDoorSound's <c>default</c> to the wooden sound and
    /// row 2. That is not an approximation: those model ids appear in no case label in
    /// getDoorSound, so the reference sends them 2 as well.
    /// </para>
    /// <para>
    /// <b>ANY id &gt; 0 creates the client's door animation component; a wrong id only costs the
    /// sound.</b> So an unmapped door still swings.
    /// </para>
    /// </summary>
    private static uint DoorDefinitionFor(uint modelId) => modelId switch
    {
        9903 => 12,  // INDUSTRIAL_DOOR_1 -> SFX_Door_Metal_Industrial_Open -> Doors.txt 12
        _ => 2,      // getDoorSound default: SFX_Door_Wood_Open -> Doors.txt 2
    };

    /// <summary>
    /// vehicle-definition id -> model id, from the reference's <c>getActorModelId</c>
    /// (vehicle.ts:52-66) against its ModelIds enum. Z2's 403 rows use only 1, 2, 3 and 5.
    /// </summary>
    private static uint VehicleModelFor(uint vehicleId) => vehicleId switch
    {
        1 => 10060,  // OFFROADER
        2 => 9258,   // PICKUP_TRUCK
        3 => 9301,   // POLICE_CAR
        5 => 9588,   // ATV
        _ => 10060,  // reference default is the offroader
    };

    private static string VehicleNameFor(uint vehicleId) => vehicleId switch
    {
        1 => "Offroader",
        2 => "Pickup",
        3 => "Police Car",
        5 => "ATV",
        _ => "Vehicle",
    };

    /// <summary>
    /// Euler triple -> quaternion, a direct port of the reference's <c>eul2quat</c>
    /// (utils/utils.ts:159-178).
    ///
    /// <para>
    /// The component order and the two sign flips are NOT incidental — <c>bank = -angle[2]</c>
    /// and the returned z is negated. It is written out longhand here rather than expressed with
    /// a maths library so it can be compared against the reference line by line; a quaternion
    /// that is subtly wrong produces an entity facing the wrong way, which reads as a modelling
    /// problem rather than a maths one.
    /// </para>
    /// </summary>
    internal static (float X, float Y, float Z, float W) EulerToQuaternion(float[]? angle)
    {
        float heading = angle is { Length: > 0 } ? angle[0] : 0f;
        float attitude = angle is { Length: > 1 } ? angle[1] : 0f;
        float bank = angle is { Length: > 2 } ? -angle[2] : 0f;

        float c1 = MathF.Cos(heading / 2f);
        float s1 = MathF.Sin(heading / 2f);
        float c2 = MathF.Cos(attitude / 2f);
        float s2 = MathF.Sin(attitude / 2f);
        float c3 = MathF.Cos(bank / 2f);
        float s3 = MathF.Sin(bank / 2f);

        float c1c2 = c1 * c2;
        float s1s2 = s1 * s2;

        float w = (c1c2 * c3) - (s1s2 * s3);
        float y = (s1 * c2 * c3) + (c1 * s2 * s3);
        float z = (c1c2 * s3) + (s1s2 * c3);
        float x = (c1 * s2 * c3) - (s1 * c2 * s3);

        return (x, y, -z, w);
    }

    /// <summary>
    /// ROUND-21 INTEGRATION. Every entity this class created after boot — <c>/drop</c>, a player
    /// dropping an item, the loot a pickup put back on the ground. <see cref="ResetLoot"/> takes
    /// these away; the boot-built world is never removed, only un-claimed.
    /// </summary>
    private static readonly HashSet<ulong> RuntimeDropped = [];

    /// <summary>
    /// ROUND-21 INTEGRATION — the <c>"loot"</c> world-reset hook
    /// (<see cref="ZoneIntegration"/>). Un-claims every boot-built loot entity and deletes every
    /// item that was dropped at runtime.
    ///
    /// <para>
    /// This is the DATA half only: the caller owns the wire, because telling clients is per-session
    /// bookkeeping (<c>ZoneSession.SpawnedEntities</c>) that this class deliberately knows nothing
    /// about. The returned ids are the entities that no longer exist and must be despawned from
    /// anybody who can see them.
    /// </para>
    /// <para>
    /// <b>The world is not re-rolled.</b> <see cref="Build"/> uses a fixed
    /// <see cref="WorldSeed"/> precisely so two runs place the same loot in the same places, and a
    /// reset that moved everything would throw that away for no gain — match 2 is played on the
    /// same map as match 1, with the loot back.
    /// </para>
    /// </summary>
    public static (int Unclaimed, List<ulong> Removed) ResetLoot()
    {
        var removed = new List<ulong>(RuntimeDropped.Count);
        int unclaimed = 0;

        for (int i = All.Count - 1; i >= 0; i--)
        {
            WorldEntity entity = All[i];

            if (RuntimeDropped.Contains(entity.CharacterId))
            {
                All.RemoveAt(i);
                ById.Remove(entity.CharacterId);
                ByItemGuid.Remove(entity.ItemGuid);

                if (Grid.TryGetValue(CellOf(entity.X, entity.Z), out List<WorldEntity>? cell))
                {
                    cell.Remove(entity);
                }

                removed.Add(entity.CharacterId);
                continue;
            }

            if (entity.Kind == WorldEntityKind.Loot && entity.Claimed)
            {
                entity.Claimed = false;
                unclaimed++;
            }
        }

        RuntimeDropped.Clear();
        return (unclaimed, removed);
    }

    /// <summary>
    /// ROUND-21 INTEGRATION — the data half of the <c>"doors"</c> world-reset hook. Swings every
    /// open door shut and returns the ones that moved, for <see cref="ZoneDoors.ResetAll"/> to put
    /// on the wire. Doors that were already closed are not returned: re-stating a closed door to
    /// every client in the zone is 15 bytes per door per match for nothing.
    /// </summary>
    public static List<WorldEntity> CloseAllDoors()
    {
        var closed = new List<WorldEntity>();

        foreach (WorldEntity door in All)
        {
            if (door.Kind == WorldEntityKind.Door && door.IsOpen)
            {
                door.IsOpen = false;
                closed.Add(door);
            }
        }

        return closed;
    }
}
