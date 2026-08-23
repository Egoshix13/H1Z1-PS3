namespace LoginServer.Data;

/// <summary>
/// Every path into the packaged runtime-data tree, in one place.
///
/// <para>
/// The release carries the 2016/2017 tables required to build the Z2 world under
/// <c>RuntimeData</c>. The pinned client's 441 KB item catalogue is a separate compatibility
/// asset, and the compatibility manifest makes any drift a launch failure.
/// </para>
/// <para>
/// <c>H1Z1_TS_DATA</c> can point at a different compatible tree for research builds. A normal
/// local release needs no machine-specific paths or external repository checkout.
/// </para>
/// </summary>
internal static class DataConfig
{
    /// <summary>
    /// The exact item catalogue shipped by the pinned 1087 client, vendored as a compatibility
    /// asset. Unlike the optional TypeScript data tree, this is always present beside the C#
    /// executable and may therefore be used for wire-critical client identities.
    /// </summary>
    public static string TargetClientItemDefinitions { get; } =
        Path.Combine(
            AppContext.BaseDirectory, "Data", "client", "ClientItemDefinitions_1087.txt");

    /// <summary>
    /// Root of the runtime-data tree. Overridable with <c>H1Z1_TS_DATA</c> without a rebuild.
    /// </summary>
    public static string Root { get; } =
        Environment.GetEnvironmentVariable("H1Z1_TS_DATA") is { Length: > 0 } fromEnvironment
            ? fromEnvironment
            : Path.Combine(AppContext.BaseDirectory, "RuntimeData");

    public static bool RootExists => Directory.Exists(Root);

    /// <summary>2017 = the build this project recreates. Prefer it over 2016 wherever both have
    /// the same table: the 2016 copies are the 1080 protocol's, and the field sets differ.</summary>
    private static string Sources2017 => Path.Combine(Root, "2017", "dataSources");

    private static string ZoneData2017 => Path.Combine(Root, "2017", "zoneData");

    /// <summary>2016 = where the reference keeps the tables it never re-dumped for 2017. Anything
    /// read from here is a 1080-era file being used for 1087 and is worth doubting first when a
    /// field set looks wrong.</summary>
    private static string Sources2016 => Path.Combine(Root, "2016", "dataSources");

    // ---- ^-delimited datasheets (client format: "#*" header row, trailing "^" per line) -------

    public static string AcctItemConversions => Path.Combine(Sources2017, "AcctItemConversions.txt");

    public static string SkinItemSlot => Path.Combine(Sources2017, "SkinItemSlot.txt");

    public static string SkinItemSlotItem => Path.Combine(Sources2017, "SkinItemSlotItem.txt");

    // ---- JSON ---------------------------------------------------------------------------------

    /// <summary>The 2017 cut of the server item definitions, re-dumped by the reference project;
    /// the neighbouring ServerItemDefinitions.json is the 2016 one and is NOT interchangeable.</summary>
    public static string ServerItemDefinitions => Path.Combine(Sources2016, "ServerItemDefinitions_2017.json");

    /// <summary>
    /// The 2016 cut, kept for TWO columns the 2017 one cannot supply: the world-model join
    /// (wave 2c) and the <c>MODEL_NAME</c> floor (wave 2b). Both rationales below are the
    /// original ones and both still hold; they were written independently and agree.
    ///
    /// <para>
    /// It is not a duplicate of the file above: <c>WORLD_MODEL_ID</c> — the model a dropped item
    /// wears on the ground — exists in the 2016 dump and is ABSENT from all 2,658 rows of the
    /// 2017 one (checked column by column, 2026-08-15). The reference server reads this same
    /// file for exactly this reason: <c>zoneserver.ts:425</c> loads
    /// <c>2016/dataSources/ServerItemDefinitions.json</c>, with a 2026-08-13 comment recording
    /// that the wholesale 2017 union was REVERTED because it corrupted rows.
    /// </para>
    /// <para>
    /// The 2016 cut of the same file is also loaded ALONGSIDE the 2017 one and used for exactly one
    /// further thing: <c>MODEL_NAME</c> when the 2017 row leaves it blank.
    /// </para>
    /// <para>
    /// This is not a contradiction of the note above — the two are still not interchangeable, and
    /// nothing else is read from here. The 2017 cut simply does not carry meshes: the reference's
    /// own census counts 98 of 713 apparel rows with a MODEL_NAME, and weapons are worse (item 10
    /// "AR-15" has an empty MODEL_NAME in the 2017 file and <c>Weapon_M16A4_3P.adr</c> in the
    /// 2016 one, which is the model the TS server demonstrably renders for it). The reference
    /// resolves appearance the same way round: its 2017 row wins whenever it is NON-EMPTY, and
    /// the 2016 def is the floor (<c>data/kotkskins.ts resolveKotkAppearance</c>).
    /// </para>
    /// <para>
    /// Nothing else should be read from here. For anything the 2017 sheet also carries — models,
    /// texture aliases, the KOTK catalogue — the 2016 rows are stale (the grey-skins saga).
    /// (Read "models" there as the 2017 NON-EMPTY rows: those still win. The paragraph above is
    /// the narrow exception, the blank ones, and the two notes are consistent.)
    /// </para>
    /// </summary>
    public static string ServerItemDefinitions2016 =>
        Path.Combine(Sources2016, "ServerItemDefinitions.json");

    /// <summary>
    /// Directory of ground loot tables, one JSON per item-spawner actor definition. The FILE NAME
    /// (minus <c>.json</c>) is the join key against <c>Z2_items.json</c>'s
    /// <c>actorDefinition</c> — see <c>loottablemanager.ts:113</c>, which builds the table name
    /// from the relative path, and <c>lootspawn.worker.ts:411</c>,
    /// <c>groundTables[spawnerType.actorDefinition]</c>.
    /// </summary>
    public static string GroundLootTables => Path.Combine(Root, "2016", "lootTables", "ground");

    /// <summary>
    /// <b>ROUND 24 (r24-kotk-containers).</b> Directory of CONTAINER loot tables — what a
    /// searchable prop or an airdrop crate holds. The join key is the path relative to this
    /// directory with <c>.json</c> stripped and <c>\</c> normalised to <c>/</c>, so the thirteen
    /// files under <c>sub\</c> are named <c>sub/Desk_military</c> and so on. That is
    /// <c>loottablemanager.ts:100-112</c> (<c>collectTableNames</c>) exactly, and it matters
    /// because <c>Desk.json</c> defers to <c>sub/Desk_military</c> through a
    /// <c>type: "loot_table"</c> entry.
    ///
    /// <para>
    /// <b>Until round 24 nothing in this server read this directory at all.</b> That was not a
    /// safety: it meant 47 Just Survive tables (122 distinct ids — canned food, seeds, syringes,
    /// locker keys, "Refrigerator Note", civilian clothing) shipped inside <c>RuntimeData</c>
    /// unexamined and unreplaceable, one wired code path away from being the loot a KOTK player
    /// searches. Round 23's report named it as finding #7. The directory is now LOADED, so the
    /// set is countable, and then REPLACED wholesale by the KOTK model — see
    /// <see cref="Kotk2017LootModel.Containers"/>.
    /// </para>
    /// </summary>
    public static string ContainerLootTables => Path.Combine(Root, "2016", "lootTables", "containers");

    /// <summary>
    /// <b>OURS, not the reference's</b> — the KOTK 2017 ground-loot model, shipped next to the
    /// executable like <c>itemDefinitions.json</c> and <c>weaponDefinitions.json</c>.
    ///
    /// <para>
    /// Every other path in this file points INTO the reference checkout, which is optional and read
    /// in place. This one must not: the KOTK model is this project's own answer to "what does a
    /// 2017 King of the Kill room contain", it is derived from the reference tables rather than
    /// copied from them, and a machine without the checkout must still get KOTK loot rather than
    /// falling back to a Just Survive table set it cannot see either. So it lives in
    /// <c>Data\kotk\</c> and is copied to the output directory by the csproj.
    /// </para>
    /// <para>
    /// Overridable with <c>H1Z1_KOTK_LOOT</c> so a click test can point at an edited model without
    /// a rebuild — the same courtesy <see cref="Root"/> gets.
    /// </para>
    /// </summary>
    public static string Kotk2017LootModel { get; } =
        Environment.GetEnvironmentVariable("H1Z1_KOTK_LOOT") is { Length: > 0 } fromKotkEnvironment
            ? fromKotkEnvironment
            : Path.Combine(AppContext.BaseDirectory, "Data", "kotk", "kotk2017-loot.json");

    /// <summary>
    /// <b>ROUND 26 (r26-reference-loot-parity).</b> The measured census of the reference implementation's TS server's
    /// own Z2 ground loot — min/mean/max per item id, per ground table and per category across
    /// three independent fresh-world boots of the reference server. Produced by
    /// <c>tools\refserver\loot-oracle.js</c> + <c>make-parity-baseline.py</c>; the raw boots are
    /// kept under <c>out\wave20260821-r26\reference-loot\ref-dumps\</c>.
    ///
    /// <para>
    /// Shipped next to the executable, like the KOTK model above and for a stronger version of
    /// the same reason: the whole point is that this server can state at boot whether its loot is
    /// the reference's, on a machine that has no TypeScript checkout to compare against. Overridable with
    /// <c>H1Z1_REFERENCE_LOOT_CENSUS</c>.
    /// </para>
    /// </summary>
    public static string ReferenceLootCensus { get; } =
        Environment.GetEnvironmentVariable("H1Z1_REFERENCE_LOOT_CENSUS") is { Length: > 0 } fromCensusEnvironment
            ? fromCensusEnvironment
            : Path.Combine(AppContext.BaseDirectory, "Data", "kotk", "reference-loot-census.json");

    /// <summary>
    /// <b>ROUND 34 (r34-loot).</b> The KOTK 2017 GROUND SET: the reference implementation's seven placed Z2
    /// ground tables with the KOTK 2017 item roster substituted in, weight for weight and category
    /// for category, plus the substitution ledger and the per-item ground-model/texture audit that
    /// <see cref="Kotk2017GroundSet"/> refuses to install without.
    ///
    /// <para>
    /// Ours, not the reference's, for the same reason as <see cref="Kotk2017LootModel"/>: it is
    /// this project's answer to the user's ruling, derived from the reference's tables rather than copied from
    /// them. Overridable with <c>H1Z1_KOTK_GROUND_SET</c> so a click test can bisect an edited set
    /// without a rebuild.
    /// </para>
    /// </summary>
    public static string Kotk2017GroundSet { get; } =
        Environment.GetEnvironmentVariable("H1Z1_KOTK_GROUND_SET") is { Length: > 0 } fromGroundSetEnvironment
            ? fromGroundSetEnvironment
            : Path.Combine(AppContext.BaseDirectory, "Data", "kotk", "kotk2017-ground-set.json");

    /// <summary>
    /// <b>ROUND 27 (r27-spawn-clearance).</b> Every Z2 placed actor on the retail staging plateau,
    /// with the horizontal footprint model the spawn-clearance test uses.
    ///
    /// <para>
    /// It exists because the full zone dump does not ship: <c>research/z2_zone\Z2.objects.json</c>
    /// is 165 MB of 614,296 placed instances, and this server had no idea at runtime that the
    /// staging compound contains a parked helicopter. The 21:21 click-test spawned the camera
    /// inside it (<c>out\wave20260821-r26\click-logrames\g42.png</c>) while the boot line
    /// truthfully claimed every spawn was "3 m clear of every placed actor" — 3 m to a
    /// NINETEEN-METRE aircraft's pivot.
    /// </para>
    /// <para>
    /// The derived cut is 198 KB, is regenerated by
    /// <c>out\wave20260821-r27\spawn-clearance\gen-staging-props.py</c>, and carries the
    /// footprint radii and the walk-over/under list alongside the actors, so the generator that
    /// picks the 150 spawn points and the server that asserts them cannot disagree about what
    /// "clear" means. Overridable with <c>H1Z1_STAGING_PROPS</c>.
    /// </para>
    /// </summary>
    public static string StagingProps { get; } =
        Environment.GetEnvironmentVariable("H1Z1_STAGING_PROPS") is { Length: > 0 } fromPropsEnvironment
            ? fromPropsEnvironment
            : Path.Combine(AppContext.BaseDirectory, "Data", "kotk", "staging-props.json");

    /// <summary>
    /// <b>ROUND 35 (r35-vehicle).</b> Every Z2 placed actor whose model family has a
    /// <c>PFX_Damage_*</c> composite effect in the client's own
    /// <c>ActorCompositeEffectDefinitions.xml</c> — 35 families, 65,362 instances, each row
    /// <c>[terrainObjectId, x, y, z]</c>. Derived from the 165 MB <c>Z2.objects.json</c> by
    /// <c>out\wave20260822-r35    /// <c>out\wave20260822-r35\vehicle\gen-destructibles.py</c>. Shipped because the server had
    /// no runtime knowledge that a fence existed, so a car could never break one. Overridable
    /// with <c>H1Z1_Z2_DESTRUCTIBLES</c>. See <see cref="Zone.ZoneDestructibles"/>.
    /// </summary>
    public static string Destructibles { get; } =
        Environment.GetEnvironmentVariable("H1Z1_Z2_DESTRUCTIBLES") is { Length: > 0 } fromDestructiblesEnvironment
            ? fromDestructiblesEnvironment
            : Path.Combine(AppContext.BaseDirectory, "Data", "kotk", "z2-destructibles.json");

    public static string DynamicAppearance => Path.Combine(Sources2017, "dynamicappearance_1087.json");

    public static string ContainerDefinitions => Path.Combine(Sources2016, "ContainerDefinitions.json");

    public static string LoadoutSlots => Path.Combine(Sources2016, "LoadoutSlots.json");

    public static string LoadoutSlotItemClasses => Path.Combine(Sources2016, "LoadoutSlotItemClasses.json");

    public static string ItemUseOptions => Path.Combine(Sources2016, "ItemUseOptions.json");

    // ---- Z2 world -----------------------------------------------------------------------------

    public static string WorldItems => Path.Combine(ZoneData2017, "Z2_items.json");

    public static string WorldDoors => Path.Combine(ZoneData2017, "Z2_doors.json");

    public static string VehicleLocations => Path.Combine(ZoneData2017, "Z2_vehicleLocations.json");
}
