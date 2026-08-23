using System.Runtime.CompilerServices;
using LoginServer.Data;


namespace LoginServer.Zone;

/// <summary>
/// <b>RETAIL PRE-SEASON 3 BALANCE — round 28.</b> The numbers the shipped client
/// (0.23.4.161178 = the Game Update 3/8 build, live 2017-03-08 → 04-06) was balanced around,
/// separated from the h1emu reference's own balance table so that either can be selected in one
/// place and a click test can bisect between them.
///
/// <para>
/// <b>What the player will see with the defaults below:</b> an AR-15 body-kills in <b>4</b> shots,
/// an AK-47 in <b>4</b> (3 leaves 10 HP), a hunting rifle in <b>2</b>, a Magnum in <b>4</b>, an
/// M1911 in <b>4</b>, an M9 in <b>6</b>. A rifle headshot on a bare head is lethal; on a helmeted
/// head it is not, and the helmet breaks — the retail "two-tap". A hunting-rifle headshot kills
/// through a helmet. Makeshift armour eats one body shot whole, laminated eats two, and then it is
/// gone. A bandage gives back 10 HP over 10 s after a 3 s wind-up; a first aid kit 60 HP over a
/// minute after 5 s. A bullet wound bleeds, and only a bandage stops it.
/// </para>
///
/// <para>
/// <b>Where the numbers come from, and their grade.</b> Retail weapon damage is not in the client:
/// <c>FireModeDisplayStats.txt</c> ships with its damage columns zeroed and there is no
/// <c>WeaponDefinitions.txt</c> in the 282 extracted 2017 tables — weapon handling is
/// server-authored, which is exactly why the client waits for
/// <c>ReferenceData.WeaponDefinitions</c> over the wire. So the only primary record of the PS3
/// damage values is Daybreak's own August-2017 Combat Update, which states every change as
/// "X (up from Y)" / "X (down from Y)": the <b>Y</b> in each of those lines IS the pre-August
/// value, and between 2017-03-08 and 2017-08-29 the only weapon tuning published was the Magnum
/// range nerf (4/6), the pistol/hunting-rifle recoil revert (4/20) and the shotgun (5/17) — none of
/// which moved a damage number. See <c>docs\retail-ps3\01-web-research.md</c> §4.1 (source S19) and
/// <c>docs\retail-ps3\00-SPEC.md</c> §B4.
/// </para>
///
/// <para>
/// <b>This file changes no bytes the client is handed.</b> The 126-row weapon table in
/// <see cref="ZoneWeaponDefinitions"/> — clip sizes, ammunition ids, reload and refire timings,
/// pellet counts — is the client's own datasheet and stays byte-frozen. Everything here is decided
/// server-side after a <c>ProjectileHitReport</c> arrives, and the only packets it can cause are
/// ones this server already sends (<c>ResourceEvent</c>, <c>Ui.ConfirmHit</c>).
/// </para>
/// </summary>
internal static class ZoneRetailBalance
{
    // =============================================================================================
    //  SWITCHES. `static readonly`, not `const`, so the OFF arm still compiles and the revert is
    //  a one-word edit rather than a deletion.
    // =============================================================================================

    /// <summary>
    /// <b>OFF-SWITCH.</b> True (default): projectile damage comes from <see cref="Rows"/> — the
    /// retail Pre-Season 3 table. False: the previous behaviour, the h1emu reference's balance
    /// table in <c>ZoneCombatWeapons.DamageIsReferenceBalance</c>.
    ///
    /// <para>
    /// The two disagree most on the pistols and the shotgun. The reference gives the M9 1800 and
    /// the R380 1500; retail gives both 1800. The reference gives the .308 6700; retail 6500. The
    /// reference's pump shotgun is 1400/pellet over 12 pellets; retail is ~1500/pellet over 8.
    /// </para>
    /// </summary>
    internal static readonly bool RetailPs3Damage = true;

    /// <summary>
    /// <b>OFF-SWITCH.</b> True (default): helmets and body armour absorb hits per
    /// <see cref="ResolveHit"/>, and a rifle headshot on a bare head is lethal. False: the
    /// round-21 model — the reference's headshot MULTIPLIERS (x4 rifle, x6 sniper, x2 shotgun) and
    /// no armour at all.
    ///
    /// <para>
    /// SECONDARY throughout except the two-tap itself, which is Daybreak's own stated design
    /// ("helmets… two tap to the head", S14) and the laminated bulk of 500, which is PROVEN by the
    /// 6/29 patch that raised it to 1000 (S17) and is what lets this file tell the two armour tiers
    /// apart from the client's own datasheet rather than from a hand-typed id list.
    /// </para>
    /// </summary>
    internal static readonly bool RetailHitRules = true;

    /// <summary>
    /// <b>OFF-SWITCH.</b> True (default): a bandage heals 10 HP over 10 s after a 3 s apply and a
    /// first aid kit 60 HP over 60 s after a 5 s apply, both stopping bleeding; bullet wounds
    /// bleed. False: the round-21 model — the reference's <c>healCount x 100</c> totals granted in
    /// ONE step the instant the item is used, and no bleeding at all.
    /// </summary>
    internal static readonly bool RetailMedical = true;

    // =============================================================================================
    //  SCALE
    // =============================================================================================

    /// <summary>
    /// Health units per hit point. <c>ZoneMatch.FullHealth</c> is <b>10000</b> and retail's health
    /// bar is 100 HP, so one hit point is 100 units.
    ///
    /// <para>
    /// VERIFIED against what the HUD shows today rather than assumed: the login burst's
    /// <c>characterResources</c> block writes health with <c>ZoneMatch.FullHealth</c>
    /// (<c>ZoneSendSelf</c>), <c>ResourceEvent</c> carries the same number, and the round-25 click
    /// test's <c>/hurt 2500</c> moved the bar by exactly a quarter. 10000 units = a full bar =
    /// 100 HP.
    /// </para>
    /// </summary>
    internal const int UnitsPerHp = ZoneMatch.FullHealth / 100;

    /// <summary>Hit points expressed in the client's health units.</summary>
    internal static int Hp(double hitPoints) => (int)Math.Round(hitPoints * UnitsPerHp);

    // =============================================================================================
    //  THE WEAPON TABLE
    // =============================================================================================

    /// <summary>What kind of gun this is, for the hit rules.</summary>
    internal enum Kind
    {
        /// <summary>Not in the retail table.</summary>
        Unknown,

        /// <summary>AR-15, AK-47 — the "rifle" of the two-tap rule.</summary>
        Rifle,

        /// <summary>.308 Hunting Rifle. Its headshot kills through a helmet.</summary>
        HuntingRifle,

        /// <summary>Magnum, M1911, M9, R380.</summary>
        Pistol,

        /// <summary>12GA Pump Shotgun. Damage is per pellet and falls off with range.</summary>
        Shotgun,
    }

    /// <summary>
    /// One retail weapon.
    /// </summary>
    /// <param name="Name">For logs and the boot census.</param>
    /// <param name="BodyHp">Body-shot damage in HIT POINTS, as the patch notes state it.</param>
    /// <param name="ProjectileSpeedMs">Muzzle velocity in m/s. <b>Recorded, not applied</b> — see
    /// <see cref="ProjectileSpeedIsUsed"/>.</param>
    /// <param name="Magazine">Retail magazine size. <b>Recorded, not applied</b>: magazines come
    /// from the client's own byte-frozen weapon table.</param>
    /// <param name="Class">Which hit rule applies.</param>
    /// <param name="Grade">PROVEN / SECONDARY, per column, spelled out.</param>
    internal readonly record struct RetailWeapon(
        string Name,
        double BodyHp,
        int ProjectileSpeedMs,
        int Magazine,
        Kind Class,
        string Grade);

    /// <summary>
    /// <b>Keyed by weapon-DEFINITION id (PARAM1), not item id</b> — the same join
    /// <see cref="ZoneCombatWeapons"/> uses, and the one the client's fire groups are keyed on. The
    /// eight weapons this server's KOTK loot actually spawns resolve like this
    /// (item → PARAM1 → row):
    ///
    /// <code>
    ///   item   10  -> def    6   AR-15          item 2229 -> def 1405  AK-47
    ///   item 1373  -> def 1373   .308           item 1374 -> def 1374  12GA Pump
    ///   item 1718  -> def 1388   .44 Magnum     item    2 -> def    2  M1911A1
    ///   item 1997  -> def 1401   M9             item 1991 -> def 1400  R380
    /// </code>
    ///
    /// <para>
    /// The skin variants share their base weapon's row because they ARE the same gun: 1449 Blaze
    /// and 1448 Frostbite are the AR-15 and the AK-47, 1452 The Reaper is the .308, 1450 Nagafen's
    /// Rage is the pump, 1451 The Purge is the M9. Weapon definition <b>10</b> is the sheet's
    /// second AR-15 row (the one with an empty <c>AMMO_SLOTS</c> array) and gets the AR-15's
    /// damage.
    /// </para>
    /// <para>
    /// <b>Hellfire is deliberately absent</b>, and its absence costs nothing here: an unmapped
    /// weapon falls back to the reference balance table rather than failing, so the loot agent
    /// owning what does and does not spawn is not coupled to this file.
    /// </para>
    /// </summary>
    internal static readonly IReadOnlyDictionary<uint, RetailWeapon> Rows =
        new Dictionary<uint, RetailWeapon>
        {
            // AR-15. "22.5 damage (down from 25)" / "800 m/s (up from 375)" — S19.
            [6] = new("AR-15", 25, 375, 30, Kind.Rifle, "PROVEN (S19 'down from 25')"),
            [10] = new("AR-15 (sheet row 2)", 25, 375, 30, Kind.Rifle, "PROVEN (same weapon)"),
            [1449] = new("AR-15 Blaze", 25, 375, 30, Kind.Rifle, "PROVEN (AR-15 skin)"),

            // AK-47. Mar-2017 guide 29/30; Aug lists 625 m/s "(up from 375)" — S19/S39.
            [1405] = new("AK-47", 30, 375, 30, Kind.Rifle, "PROVEN (S19 speed; S39 damage)"),
            [1448] = new("AK-47 Frostbite", 30, 375, 30, Kind.Rifle, "PROVEN (AK-47 skin)"),

            // .308 Hunting Rifle. Guide 65; Aug "1000 m/s (up from 659)" — S19/S39/S40.
            [1373] = new(".308 Hunting Rifle", 65, 659, 4, Kind.HuntingRifle, "PROVEN (S19 speed; S39/S40 damage)"),
            [1452] = new(".308 The Reaper", 65, 659, 4, Kind.HuntingRifle, "PROVEN (.308 skin)"),

            // .44 Magnum. "45 damage (up from 30)" / "350 m/s (down from 375)" — S19.
            [1388] = new(".44 Magnum", 30, 375, 6, Kind.Pistol, "PROVEN (S19 'up from 30')"),

            // M1911A1. "27.5 damage (up from 25)" / "magazine increased to 10 (from 7)" — S19.
            [2] = new("M1911A1", 25, 375, 7, Kind.Pistol, "PROVEN (S19 'up from 25')"),

            // M9. Damage unchanged in August; "400 m/s (up from 375)", "magazine 17 (from 15)".
            [1401] = new("M9", 18, 375, 15, Kind.Pistol, "PROVEN (S19)"),
            [1451] = new("M9 The Purge", 18, 375, 15, Kind.Pistol, "PROVEN (M9 skin)"),

            // R380. PRESENCE on this build is PROVEN (removed 8/29); its damage is not published.
            // Placed in the M9 class, which is what every community guide of the period does.
            [1400] = new("R380", 18, 375, 6, Kind.Pistol, "SECONDARY — M9 class, damage NOT published"),

            // 12GA Pump Shotgun. 8 random pellets is PROVEN (S15); ~15 dmg/pellet is the Jan-2017
            // guide (SECONDARY). BodyHp here is PER PELLET.
            [1374] = new("12GA Pump Shotgun", 15, 250, 6, Kind.Shotgun, "PROVEN pellets (S15) / SECONDARY damage (S40)"),
            [1450] = new("12GA Nagafen's Rage", 15, 250, 6, Kind.Shotgun, "PROVEN pellets / SECONDARY damage (pump skin)"),
        };

    /// <summary>
    /// <b>Projectile speed is RECORDED, NOT APPLIED, and this constant says so in code.</b>
    ///
    /// <para>
    /// 375 m/s for rifles and pistols and 659 m/s for the hunting rifle are PROVEN (S19), but this
    /// server does nothing with bullet speed: hit validation is a DISTANCE test
    /// (<c>ZoneCombat.MaxHitDistance</c> = 350 units, the reference's own gate) and a fire-hint
    /// LIFETIME test (10 s), neither of which is derived from muzzle velocity. Turning the hint
    /// lifetime into <c>distance / speed</c> would be a stricter anti-replay gate, and it is
    /// deliberately NOT done this round: the client's own travel time includes drop and the server
    /// has never seen a real <c>ProjectileHitReport</c> from this client, so a tighter gate would
    /// be a new way to refuse legitimate hits with no evidence that it should.
    /// </para>
    /// </summary>
    internal const bool ProjectileSpeedIsUsed = false;

    /// <summary>The retail row for a weapon-definition id, or null.</summary>
    internal static RetailWeapon? RowFor(uint weaponDefinitionId) =>
        Rows.TryGetValue(weaponDefinitionId, out RetailWeapon row) ? row : null;

    /// <summary>The retail row for an ITEM, by its <c>PARAM1</c>.</summary>
    internal static RetailWeapon? RowForItem(uint itemDefinitionId) =>
        RowFor(ZoneCombatWeapons.WeaponDefinitionIdFor(itemDefinitionId));

    // ---- shotgun falloff ---------------------------------------------------------------------

    /// <summary>Range within which a pellet does its full <see cref="RetailWeapon.BodyHp"/>.
    /// The Jan-2017 guide's "1.5 - 5 m" maximum-damage band (SECONDARY, S40).</summary>
    private const double ShotgunFullDamageRange = 5;

    /// <summary>Range at which a pellet is down to <see cref="ShotgunMinPelletHp"/>. <b>GUESS</b> —
    /// no retail source states the shotgun's falloff distance. Chosen so that the guide's
    /// "range-dependent 1-100" TOTAL damage band is reproduced across the 8 pellets.</summary>
    private const double ShotgunZeroDamageRange = 30;

    /// <summary>Pellet damage at and beyond <see cref="ShotgunZeroDamageRange"/>, in hit points.
    /// 8 x 0.125 = 1 HP, the bottom of the guide's total band. <b>GUESS</b>.</summary>
    private const double ShotgunMinPelletHp = 0.125;

    /// <summary>
    /// Retail pellet count. <b>PROVEN</b> ("8 random pellets", S15) — and <b>recorded, not
    /// applied</b>, for the same reason magazines are: the number of projectiles a shot produces
    /// comes from <c>PELLETS_PER_SHOT</c> in the client's own byte-frozen weapon table, which says
    /// <b>12</b>. Changing it would change bytes the client is handed, which this file may not do.
    /// The census prints the disagreement at every boot so it cannot rot into folklore.
    /// </summary>
    internal const int RetailShotgunPellets = 8;

    // =============================================================================================
    //  DAMAGE
    // =============================================================================================

    /// <summary>
    /// Retail body-shot damage for one projectile of this weapon at this range, in the client's
    /// 10000-scale — or <c>null</c> when the weapon has no retail row, in which case the caller
    /// keeps the reference balance number.
    /// </summary>
    internal static int? BodyDamage(uint weaponDefinitionId, double distance)
    {
        if (!RetailPs3Damage || RowFor(weaponDefinitionId) is not { } row)
        {
            return null;
        }

        if (row.Class != Kind.Shotgun)
        {
            return Hp(row.BodyHp);
        }

        double hp =
            distance <= ShotgunFullDamageRange ? row.BodyHp
            : distance >= ShotgunZeroDamageRange ? ShotgunMinPelletHp
            : row.BodyHp
                - ((distance - ShotgunFullDamageRange)
                    / (ShotgunZeroDamageRange - ShotgunFullDamageRange))
                    * (row.BodyHp - ShotgunMinPelletHp);

        return Hp(hp);
    }

    // =============================================================================================
    //  HIT LOCATION
    // =============================================================================================

    /// <summary>
    /// The hit locations this server treats as a head. Taken from what the reference's
    /// <c>OnProjectileHit</c> tests and from <c>ZoneCombatWeapons.IsHeadshot</c>, which is what the
    /// round-21..27 path has always used.
    /// </summary>
    private static readonly HashSet<string> HeadLocations =
        new(StringComparer.OrdinalIgnoreCase) { "HEAD", "GLASSES", "NECK" };

    /// <summary>
    /// <b>Limb multiplier: 1.0, and that is a decision, not an omission.</b>
    ///
    /// <para>
    /// The client's <c>ProjectileHitReport</c> carries <c>hitLocation</c> as a
    /// <c>SoeUtil::IString</c> — either a literal bone name or a string-table id with NO text on
    /// the wire (<c>docs\ghidra-knowledge\06-weapon-container-layouts.md</c> §2). This project has
    /// never captured a real one from this client: every <c>hitLocation</c> in every log on disk
    /// (<c>"CHEST"</c> x96, <c>"HEAD"</c> x48, <c>#8192</c> x16) was produced by our own
    /// <c>--selftest-combat</c>. So we do not know the bone-name vocabulary, and no retail source
    /// of the Pre-Season 3 era publishes a limb multiplier either.
    /// </para>
    /// <para>
    /// Inventing one would be a number that looks sourced and is not. Anything that is not a head
    /// therefore takes body damage exactly, and the first real hit report from a click test will
    /// print its location string and settle the vocabulary in one line.
    /// </para>
    /// </summary>
    internal const double LimbMultiplier = 1.0;

    /// <summary>True for a hit location this server reads as the head.</summary>
    internal static bool IsHead(string hitLocation) => HeadLocations.Contains(hitLocation);

    // =============================================================================================
    //
    //  ROUND 29 — THE hitLocation BONE VOCABULARY, MAPPED FROM THE REFERENCE.
    //
    //  retail-combat-report.md:340 left this open: "One real hit report settles whether the client
    //  sends literal bone names or string-table ids, and what a limb is called." The FIRST half is
    //  still open — only a real client can answer it. The SECOND half is not, and it was sitting in
    //  the reference all along.
    //
    //  managers/fairplaymanager.ts:379-406 switches on `hitLocation.toLowerCase()` and enumerates
    //  EVERY name it knows, in four groups. entities/character.ts:2226 and entities/npc.ts:342
    //  switch on the RAW string and match only "HEAD" / "GLASSES" / "NECK", which is why those
    //  three are known to be upper case on the wire and the other fifteen are known only in the
    //  lower-cased form the fairplay switch compares. Matching is therefore case-INSENSITIVE here,
    //  which costs nothing and cannot be wrong in either direction.
    //
    //  NOTHING ABOUT DAMAGE CHANGES. LimbMultiplier is still 1.0 (round 28's decision, above): the
    //  vocabulary tells us what a leg is CALLED, not what a leg is WORTH, and no retail source of
    //  this era publishes a limb multiplier. What this table buys is (a) the log finally names the
    //  region a shot landed in, and (b) a hit location that is NOT one of these 18 is reported as
    //  UNKNOWN — which is exactly the line the next click-test needs, because an unknown name means
    //  either the client uses string-table ids or its bone names differ from the reference's.
    //
    // =============================================================================================

    /// <summary>Which part of a body a <c>hitLocation</c> names.</summary>
    internal enum HitRegion
    {
        /// <summary>Not one of the reference's 18 names — the click-test evidence line.</summary>
        Unknown,

        /// <summary><c>HEAD</c>, <c>GLASSES</c>, <c>NECK</c> — the only group that changes damage.</summary>
        Head,

        /// <summary><c>SpineUpper</c>, <c>SpineMiddle</c>, <c>SpineLower</c>.</summary>
        Torso,

        /// <summary>Hips, knees and ankles, left and right.</summary>
        Legs,

        /// <summary>Shoulders, elbows and wrists, left and right.</summary>
        Arms,
    }

    /// <summary>
    /// All 18 <c>hitLocation</c> strings the reference server recognises, verbatim from
    /// <c>fairplaymanager.ts:379-406</c> (the four <c>pvpStats</c> buckets) and
    /// <c>character.ts:2226</c> (the three that are matched case-sensitively for damage).
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, HitRegion> HitLocationVocabulary =
        new Dictionary<string, HitRegion>(StringComparer.OrdinalIgnoreCase)
        {
            // character.ts:2226 / npc.ts:342 — matched RAW, so these three are upper case on the wire.
            ["HEAD"] = HitRegion.Head,
            ["GLASSES"] = HitRegion.Head,
            ["NECK"] = HitRegion.Head,

            // fairplaymanager.ts:386-389 — pvpStats.spine
            ["SpineUpper"] = HitRegion.Torso,
            ["SpineMiddle"] = HitRegion.Torso,
            ["SpineLower"] = HitRegion.Torso,

            // fairplaymanager.ts:391-397 — pvpStats.legs
            ["L_Hip"] = HitRegion.Legs,
            ["R_Hip"] = HitRegion.Legs,
            ["L_Knee"] = HitRegion.Legs,
            ["R_Knee"] = HitRegion.Legs,
            ["L_Ankle"] = HitRegion.Legs,
            ["R_Ankle"] = HitRegion.Legs,

            // fairplaymanager.ts:399-405 — pvpStats.hands
            ["L_Shoulder"] = HitRegion.Arms,
            ["R_Shoulder"] = HitRegion.Arms,
            ["L_Elbow"] = HitRegion.Arms,
            ["R_Elbow"] = HitRegion.Arms,
            ["L_Wrist"] = HitRegion.Arms,
            ["R_Wrist"] = HitRegion.Arms,
        };

    /// <summary>
    /// The region a <c>hitLocation</c> names, or <see cref="HitRegion.Unknown"/> — which is a
    /// finding, not a failure, and is logged as one.
    /// </summary>
    internal static HitRegion RegionOf(string hitLocation) =>
        !string.IsNullOrEmpty(hitLocation)
            && HitLocationVocabulary.TryGetValue(hitLocation, out HitRegion region)
                ? region
                : HitRegion.Unknown;

    /// <summary>
    /// The region as one printable token for the combat log. An unknown name is shouted, because
    /// the whole point of carrying this table is that the first unrecognised string is evidence.
    /// </summary>
    internal static string RegionName(string hitLocation) => RegionOf(hitLocation) switch
    {
        HitRegion.Head => "HEAD",
        HitRegion.Torso => "torso",
        HitRegion.Legs => "legs",
        HitRegion.Arms => "arms",
        _ => "UNKNOWN-BONE(!)",
    };

    // =============================================================================================
    //  ARMOUR
    // =============================================================================================

    /// <summary>Loadout slot 11 — HEAD. <c>ItemClasses</c> 25000 lands here.</summary>
    private const uint LoadoutSlotHead = 11;

    /// <summary>Loadout slot 38 — ARMOR. <c>ItemClasses.BODY_ARMOR</c> 25041 lands here.</summary>
    private const uint LoadoutSlotArmour = 38;

    /// <summary>
    /// Body-armour tier, decided from the CLIENT'S OWN datasheet rather than a hand-typed id list.
    ///
    /// <para>
    /// Every <c>ITEM_CLASS 25041</c> row in <c>ClientItemDefinitions.txt</c> carries a
    /// <c>BULK</c> and an <c>IS_ARMOR</c>, and they separate the tiers cleanly:
    /// </para>
    /// <code>
    ///   2204 Survivor_Armor_Makeshift_Wood       BULK  50  IS_ARMOR 1   -> makeshift
    ///   2205 Survivor_Armor_Makeshift_WoodMetal  BULK  50  IS_ARMOR 1   -> makeshift
    ///   2271/2274/2477/2545/... (26 rows)        BULK 500  IS_ARMOR 1   -> laminated
    ///   3378                                     BULK 325  IS_ARMOR 1   -> laminated
    ///   2604 Survivor_Armor_Kevlar_Basic         BULK 250  IS_ARMOR 0   -> not armour (cosmetic)
    /// </code>
    /// <para>
    /// <b>BULK 500 for laminated is PROVEN</b> — the 6/29 patch raised it to 1000, which both dates
    /// it and fixes it (S17). <c>IS_ARMOR</c> is the client's own flag and excludes the kevlar
    /// vest, which is a cosmetic on this build. The one in-between row (3378, BULK 325) is treated
    /// as laminated; the cut is at 100, well clear of both clusters.
    /// </para>
    /// </summary>
    internal enum ArmourTier
    {
        /// <summary>Nothing worn in slot 38, or worn but <c>IS_ARMOR 0</c>.</summary>
        None = 0,

        /// <summary>Makeshift (wood, wood+metal). Absorbs one body shot.</summary>
        Makeshift = 1,

        /// <summary>Laminated. Absorbs two body shots.</summary>
        Laminated = 2,
    }

    /// <summary>BULK at or below this is makeshift; above it, laminated.</summary>
    private const uint MakeshiftBulkCeiling = 100;

    /// <summary>Body shots a tier absorbs before it is destroyed. SECONDARY (S41: "1st hit on
    /// armor → 0 damage … Armor breaks"; "2nd hit on armor → … Armor breaks").</summary>
    internal static int AbsorbsOf(ArmourTier tier) => tier switch
    {
        ArmourTier.Makeshift => 1,
        ArmourTier.Laminated => 2,
        _ => 0,
    };

    /// <summary>The armour tier of an ITEM, from the client's datasheet.</summary>
    internal static ArmourTier TierOf(uint itemDefinitionId)
    {
        // The KOTK recipe result is deliberately the one-shot tier even though its client row
        // has BULK 325.  The bulk split below describes the older Just Survive armour rows; it
        // cannot classify the PS3 Makeshift Armor recipe on its own.
        if (itemDefinitionId == 3378)
        {
            return ArmourTier.Makeshift;
        }

        if (itemDefinitionId == 0
            || GameData.Item2017Column(itemDefinitionId, "ITEM_CLASS") != 25041
            || GameData.Item2017Column(itemDefinitionId, "IS_ARMOR") == 0)
        {
            return ArmourTier.None;
        }

        return GameData.Item2017Column(itemDefinitionId, "BULK") <= MakeshiftBulkCeiling
            ? ArmourTier.Makeshift
            : ArmourTier.Laminated;
    }

    /// <summary>
    /// True when this item is a HELMET — <c>ITEM_CLASS 25000</c> with the client's own
    /// <c>IS_ARMOR</c> flag set. The flag matters: slot 11 also holds hats and masks, and a beanie
    /// must not stop a rifle round. (Every real helmet row carries <c>IS_ARMOR 1</c> and
    /// <c>BULK 250</c>.)
    /// </summary>
    internal static bool IsHelmet(uint itemDefinitionId) =>
        itemDefinitionId != 0
        && GameData.Item2017Column(itemDefinitionId, "ITEM_CLASS") == 25000
        && GameData.Item2017Column(itemDefinitionId, "IS_ARMOR") != 0;

    // =============================================================================================
    //  PER-SESSION STATE
    // =============================================================================================

    /// <summary>
    /// A player's armour, bleeding and healing. Deliberately NOT inside
    /// <c>ZoneCombat.CombatState</c>: this file is the round-28 addition and keeping its state with
    /// it means the whole retail model can be reverted by flipping three switches without leaving
    /// dead fields in another round's type.
    /// </summary>
    internal sealed class RetailState
    {
        /// <summary>Body shots the worn armour can still absorb. -1 = not yet resolved for the
        /// item currently worn.</summary>
        public int ArmourAbsorbsLeft { get; set; } = -1;

        /// <summary>The item id the <see cref="ArmourAbsorbsLeft"/> count belongs to, so that
        /// picking up a fresh vest resets it and re-wearing a broken one does not.</summary>
        public uint ArmourItemId { get; set; }

        /// <summary>False once a helmet has eaten a rifle headshot.</summary>
        public bool HelmetIntact { get; set; } = true;

        /// <summary>The helmet item the <see cref="HelmetIntact"/> flag belongs to.</summary>
        public uint HelmetItemId { get; set; }

        /// <summary>Bleed severity, 0 (none) to <see cref="MaxBleedSeverity"/>.</summary>
        public int Bleed { get; set; }

        /// <summary>Server clock at which the next bleed tick is due.</summary>
        public long NextBleedTickMs { get; set; }

        /// <summary>Server clock of the last severity increment — see
        /// <see cref="BleedIncrementCooldownMs"/>.</summary>
        public long LastWoundAtMs { get; set; }

        /// <summary>Hits taken on armour since the last bleed increment — the 50 % armour bleed
        /// reduction, counted rather than rolled so a self-test is deterministic.</summary>
        public int ArmourBleedParity { get; set; }

        /// <summary>Health units still to be granted by the consumable being applied.</summary>
        public int HealUnitsLeft { get; set; }

        /// <summary>Health units granted per tick (one tick a second).</summary>
        public int HealPerTick { get; set; }

        /// <summary>Server clock at which the next heal tick is due — the apply time is the gap
        /// between the item being consumed and this first tick.</summary>
        public long NextHealTickMs { get; set; }

        /// <summary>For logs.</summary>
        public string HealName { get; set; } = string.Empty;
    }

    private static readonly ConditionalWeakTable<ZoneSession, RetailState> States = [];

    internal static RetailState StateOf(ZoneSession session) =>
        States.GetValue(session, _ => new RetailState());

    /// <summary>Drops a session's retail state — called from <c>ZoneCombat.ResetFor</c> so a
    /// respawn starts with whole armour, no bleed and no half-applied bandage.</summary>
    internal static void ResetFor(ZoneSession session) => States.Remove(session);

    // ---- worn equipment ------------------------------------------------------------------------

    private static uint WornItem(ZoneSession session, uint loadoutSlot) =>
        session.Loadout.TryGetValue(loadoutSlot, out InventoryItem? item) && !item.Projected
            ? item.ItemDefinitionId
            : 0;

    /// <summary>The armour tier this session is wearing right now, with its absorb budget
    /// refreshed if the item in the slot has changed since the last hit.</summary>
    internal static (ArmourTier Tier, int Left) Armour(ZoneSession session)
    {
        RetailState state = StateOf(session);
        uint worn = WornItem(session, LoadoutSlotArmour);
        ArmourTier tier = TierOf(worn);

        if (state.ArmourItemId != worn || state.ArmourAbsorbsLeft < 0)
        {
            state.ArmourItemId = worn;
            state.ArmourAbsorbsLeft = AbsorbsOf(tier);
        }

        return (tier, Math.Max(0, state.ArmourAbsorbsLeft));
    }

    /// <summary>True when this session is wearing an unbroken helmet.</summary>
    internal static bool Helmet(ZoneSession session)
    {
        RetailState state = StateOf(session);
        uint worn = WornItem(session, LoadoutSlotHead);

        if (state.HelmetItemId != worn)
        {
            state.HelmetItemId = worn;
            state.HelmetIntact = true;
        }

        return IsHelmet(worn) && state.HelmetIntact;
    }

    // =============================================================================================
    //  THE HIT RULE
    // =============================================================================================

    /// <summary>What a single projectile did.</summary>
    /// <param name="Damage">Health units to take off, after armour.</param>
    /// <param name="Headshot">For the hitmarker's bit 1.</param>
    /// <param name="DamagedArmour">Armour or a helmet absorbed this hit — hitmarker bit 2.</param>
    /// <param name="BrokeArmour">…and it was destroyed by it — hitmarker bit 3.</param>
    /// <param name="Why">One line for the log.</param>
    internal readonly record struct HitOutcome(
        int Damage, bool Headshot, bool DamagedArmour, bool BrokeArmour, string Why);

    /// <summary>
    /// <b>The retail hit rule.</b> Resolves one projectile against one victim, consuming armour.
    ///
    /// <list type="number">
    /// <item><b>Head, hunting rifle</b> → lethal, helmet or not ("100 % with or without helmet",
    ///   S39/S40).</item>
    /// <item><b>Head, rifle or pistol, no intact helmet</b> → lethal (S39 "Damage (Helmet) 25/30"
    ///   is the helmeted case; the bare case is listed as 100).</item>
    /// <item><b>Head, rifle or pistol, intact helmet</b> → the helmet absorbs the shot and is
    ///   destroyed. The second one kills: the retail "two tap".</item>
    /// <item><b>Head, shotgun</b> → treated as a body pellet. A single pellet cannot be a
    ///   "headshot" in the two-tap sense and no retail source says otherwise, so the eight of them
    ///   simply add up.</item>
    /// <item><b>Body, armour with absorbs left</b> → 0 damage, one absorb spent; at 0 the armour
    ///   is destroyed.</item>
    /// <item><b>Anything else</b> → the table's body damage x <see cref="LimbMultiplier"/>.</item>
    /// </list>
    ///
    /// <para>
    /// Returns <c>null</c> when <see cref="RetailHitRules"/> is off or the weapon has no retail
    /// row, and the caller then keeps the round-21 multiplier model unchanged.
    /// </para>
    /// </summary>
    internal static HitOutcome? ResolveHit(
        ZoneSession victim, uint weaponDefinitionId, string hitLocation, double distance)
    {
        if (!RetailHitRules || RowFor(weaponDefinitionId) is not { } row)
        {
            return null;
        }

        int body = BodyDamage(weaponDefinitionId, distance) ?? Hp(row.BodyHp);
        bool head = IsHead(hitLocation);

        if (head && row.Class == Kind.HuntingRifle)
        {
            return new HitOutcome(
                ZoneMatch.FullHealth, true, false, false,
                "hunting-rifle headshot — lethal through a helmet (S39/S40)");
        }

        if (head && row.Class != Kind.Shotgun)
        {
            if (!Helmet(victim))
            {
                return new HitOutcome(
                    ZoneMatch.FullHealth, true, false, false, "headshot, no helmet — lethal");
            }

            StateOf(victim).HelmetIntact = false;
            return new HitOutcome(
                0, true, true, true,
                "headshot ABSORBED by the helmet, which is destroyed — the retail two-tap (S14)");
        }

        (ArmourTier tier, int left) = Armour(victim);

        if (!head && tier != ArmourTier.None && left > 0)
        {
            RetailState state = StateOf(victim);
            state.ArmourAbsorbsLeft = left - 1;
            bool broke = state.ArmourAbsorbsLeft == 0;

            return new HitOutcome(
                0, false, true, broke,
                $"body shot ABSORBED by {tier} armour"
                    + (broke ? ", which is destroyed" : $" ({state.ArmourAbsorbsLeft} absorb(s) left)"));
        }

        int damage = (int)Math.Round(body * (head ? 1.0 : LimbMultiplier));

        return new HitOutcome(
            damage, head, false, false,
            $"{row.Name} {(head ? "head pellet" : "body")} {damage / (double)UnitsPerHp:0.#} HP"
                + (row.Class == Kind.Shotgun ? $" at {distance:0.#} u" : string.Empty));
    }

    // =============================================================================================
    //  BLEEDING
    // =============================================================================================

    /// <summary>
    /// <c>ResourceIds.BLEEDING</c> / <c>ResourceTypes.BLEEDING</c>, both <b>21</b> (enums.ts
    /// 490/505). The login burst already writes a bleeding row into <c>characterResources</c> with
    /// value 0 (<c>ZoneSendSelf</c>), so the HUD has somewhere to put the number and this is the
    /// packet that moves it.
    /// </summary>
    internal const uint BleedingResourceId = 21;

    /// <summary>
    /// Five severity states. <b>PROVEN that there were five on this build</b>: the June-2016 post
    /// says "5 levels of severity of bleeding" and the August-2017 Combat Update says "Bleed
    /// mechanic simplified to three states (from five)" — so five is the count in the window this
    /// client ships in (S36, S19).
    /// </summary>
    internal const int MaxBleedSeverity = 5;

    /// <summary>
    /// Health units lost per second per severity state. <b>GUESS</b>, and the loudest one in this
    /// file: no retail source publishes the bleed rate. 0.5 HP/s/state makes state 1 a nuisance
    /// (30 s to lose 15 HP) and state 5 an emergency (2.5 HP/s), which is the shape every
    /// description of the mechanic implies without ever giving a number.
    /// </summary>
    internal static readonly int BleedUnitsPerSecondPerState = Hp(0.5);

    /// <summary>
    /// Armour halves bleeding — the August note "bypasses 50 % armor bleed reduction" implies the
    /// reduction existed before it (INFERRED, S19). Counted rather than rolled: with armour worn,
    /// every SECOND qualifying hit raises severity.
    /// </summary>
    internal static readonly bool ArmourHalvesBleed = true;

    /// <summary>
    /// A bullet wound starts, or worsens, bleeding. Called from <c>ZoneCombat.ApplyDamage</c> for
    /// projectile and explosion damage only — gas and falls do not bleed.
    /// </summary>
    /// <summary>
    /// Shortest gap between two severity increments. <b>GUESS</b>, and it exists for a concrete
    /// reason rather than for feel: a shotgun blast is EIGHT to TWELVE separate projectiles, each
    /// arriving as its own <c>ProjectileHitReport</c>, so without this one trigger pull would take
    /// a player from no bleeding to the maximum in a single frame. One second is the same cadence
    /// as the drain itself.
    /// </summary>
    internal const long BleedIncrementCooldownMs = 1_000;

    internal static void Wound(ZoneSession victim, bool wearingArmour)
    {
        if (!RetailMedical)
        {
            return;
        }

        RetailState state = StateOf(victim);
        long woundedAt = ZoneHeartbeat.ServerClockMs;

        if (state.LastWoundAtMs != 0 && woundedAt - state.LastWoundAtMs < BleedIncrementCooldownMs)
        {
            return;
        }

        if (wearingArmour && ArmourHalvesBleed)
        {
            state.ArmourBleedParity++;

            if (state.ArmourBleedParity % 2 != 0)
            {
                return;
            }
        }

        int before = state.Bleed;
        state.Bleed = Math.Min(MaxBleedSeverity, state.Bleed + 1);
        state.LastWoundAtMs = woundedAt;

        if (state.Bleed == before)
        {
            return;
        }

        if (state.NextBleedTickMs == 0)
        {
            state.NextBleedTickMs = ZoneHeartbeat.ServerClockMs + 1_000;
        }

        Console.WriteLine(
            $"[BALANCE] {victim.Character.Name} is bleeding — severity {before} -> {state.Bleed}"
                + $" of {MaxBleedSeverity} ({state.Bleed * BleedUnitsPerSecondPerState} units/s)");

        SendBleed(victim, state.Bleed);
    }

    /// <summary>Stops bleeding outright — what a bandage does.</summary>
    internal static void StopBleeding(ZoneSession session)
    {
        RetailState state = StateOf(session);

        if (state.Bleed == 0)
        {
            return;
        }

        Console.WriteLine(
            $"[BALANCE] {session.Character.Name} bleeding stopped (was severity {state.Bleed})");

        state.Bleed = 0;
        state.ArmourBleedParity = 0;
        state.NextBleedTickMs = 0;
        state.LastWoundAtMs = 0;
        SendBleed(session, 0);
    }

    private static void SendBleed(ZoneSession session, int severity) =>
        ZonePacketHandler.PushTo(
            session,
            [
                ZoneCombatWire.ResourceEventUpdate(
                    unchecked((uint)ZoneHeartbeat.ServerClockMs),
                    session.Character.CharacterId,
                    BleedingResourceId,
                    BleedingResourceId,
                    (uint)severity),
            ]);

    // =============================================================================================
    //  MEDICAL
    // =============================================================================================

    /// <summary>
    /// One consumable, retail Pre-Season 3.
    /// </summary>
    /// <param name="Name">For logs.</param>
    /// <param name="TotalHp">Hit points restored in total.</param>
    /// <param name="OverSeconds">Seconds the healing takes.</param>
    /// <param name="ApplySeconds">Wind-up before the first point arrives.</param>
    /// <param name="StopsBleed">Whether it clears bleeding.</param>
    internal readonly record struct Medical(
        string Name, double TotalHp, int OverSeconds, double ApplySeconds, bool StopsBleed);

    /// <summary>
    /// SECONDARY throughout (S41, a Pre-Season-3-era community guide quoted verbatim in
    /// <c>01-web-research.md</c> §4.2): Field Bandage "10 HP in over 10 seconds, it takes 3 seconds
    /// to apply"; Tactical First Aid Kit "60 HP in over 1 minute, it takes 5 seconds to apply".
    ///
    /// <para>
    /// Gauze is given the bandage's row and the BR med kit the first aid kit's, because they are
    /// the same two things under KOTK names. The Dressed Bandage has no retail row and is
    /// deliberately absent — it keeps the reference's instant 30 HP.
    /// </para>
    /// </summary>
    internal static readonly IReadOnlyDictionary<uint, Medical> Medicals =
        new Dictionary<uint, Medical>
        {
            [24] = new("Field Bandage", 10, 10, 3, true),
            [1751] = new("Gauze", 10, 10, 3, true),
            [78] = new("Tactical First Aid Kit", 60, 60, 5, true),
            [2423] = new("Field Bandage", 10, 10, 3, true),
            [2424] = new("Tactical First Aid Kit", 60, 60, 5, true),
            [3375] = new("Procoagulant", 5, 1, 1, true),
        };

    /// <summary>The retail medical row for an item, or null.</summary>
    internal static Medical? MedicalFor(uint itemDefinitionId) =>
        RetailMedical && Medicals.TryGetValue(itemDefinitionId, out Medical row) ? row : null;

    /// <summary>
    /// Starts a heal-over-time. Returns true when it took the job, in which case the caller must
    /// NOT also add health itself.
    /// </summary>
    internal static bool BeginHeal(ZoneSession session, uint itemDefinitionId) =>
        BeginHeal(session, itemDefinitionId, applyDelay: true);

    /// <summary>
    /// <b>ROUND 29.</b> The same heal, with <b>no wind-up</b> — the first tick lands immediately.
    ///
    /// <para>
    /// For <see cref="ZoneMedical"/>, which has just spent <c>ApplySeconds</c> running a visible
    /// cast bar. Leaving the delay in as well would make a bandage take three seconds of bar and
    /// then three more seconds of nothing before the first point of health arrived.
    /// </para>
    /// </summary>
    internal static bool BeginHealNow(ZoneSession session, uint itemDefinitionId) =>
        BeginHeal(session, itemDefinitionId, applyDelay: false);

    private static bool BeginHeal(ZoneSession session, uint itemDefinitionId, bool applyDelay)
    {
        if (MedicalFor(itemDefinitionId) is not { } row)
        {
            return false;
        }

        RetailState state = StateOf(session);
        long now = ZoneHeartbeat.ServerClockMs;

        state.HealUnitsLeft = Hp(row.TotalHp);
        state.HealPerTick = Math.Max(1, Hp(row.TotalHp) / Math.Max(1, row.OverSeconds));
        state.NextHealTickMs = applyDelay ? now + (long)(row.ApplySeconds * 1000) : now;
        state.HealName = row.Name;

        if (row.StopsBleed)
        {
            StopBleeding(session);
        }

        Console.WriteLine(
            $"[BALANCE] {session.Character.Name} applies {row.Name} — {row.TotalHp:0} HP over "
                + $"{row.OverSeconds} s, first tick in "
                + $"{(applyDelay ? $"{row.ApplySeconds:0.#} s" : "0 s (the cast bar already ran it)")} "
                + $"({state.HealPerTick} units/tick)");

        return true;
    }

    // =============================================================================================
    //  THE PUMP
    // =============================================================================================

    /// <summary>
    /// One second of bleeding and one second of healing. Driven from
    /// <c>ZoneCombat.PumpTimers</c>, which every inbound tunnelled packet from this session calls —
    /// the same reason the reload timer lives there: this server has no timer thread and the
    /// outbound queues are not locked.
    ///
    /// <para>
    /// Bleeding is applied THROUGH <c>ZoneCombat</c>'s damage path, not by writing
    /// <c>Match.Health</c> here, so god mode, the death packets, <c>OnPlayerDied</c> and
    /// PlayersRemaining behave identically however a player died.
    /// </para>
    /// </summary>
    internal static void Pump(ZoneSession session, Action<ZoneSession, int, string> applyDamage)
    {
        if (!RetailMedical || !States.TryGetValue(session, out RetailState? state))
        {
            return;
        }

        long now = ZoneHeartbeat.ServerClockMs;

        if (state.Bleed > 0 && state.NextBleedTickMs != 0 && now >= state.NextBleedTickMs)
        {
            state.NextBleedTickMs = now + 1_000;
            applyDamage(
                session,
                state.Bleed * BleedUnitsPerSecondPerState,
                $"bleeding (severity {state.Bleed}/{MaxBleedSeverity})");
        }

        if (state.HealUnitsLeft > 0 && now >= state.NextHealTickMs)
        {
            state.NextHealTickMs = now + 1_000;

            if (HealTick(session, state) is { } packet)
            {
                ZonePacketHandler.PushTo(session, [packet]);
            }
        }
    }

    /// <summary>
    /// One second of healing: moves the health, returns the <c>ResourceEvent</c> that tells the
    /// client, or null when there was nothing to grant. Separated from <see cref="Pump"/> so that
    /// <see cref="CompleteHealNow"/> can collect the packets instead of pushing them.
    /// </summary>
    private static byte[]? HealTick(ZoneSession session, RetailState state)
    {
        int units = Math.Min(state.HealPerTick, state.HealUnitsLeft);
        state.HealUnitsLeft -= units;

        MatchState match = session.Match;

        if (match.Dead)
        {
            state.HealUnitsLeft = 0;
            return null;
        }

        int before = match.Health;
        match.Health = Math.Min(ZoneMatch.FullHealth, match.Health + units);

        if (match.Health == before)
        {
            return null;
        }

        Console.WriteLine(
            $"[BALANCE] {session.Character.Name} {state.HealName} tick +{units} — health "
                + $"{before} -> {match.Health}/{ZoneMatch.FullHealth}"
                + $" ({state.HealUnitsLeft} units still to come)");

        return ZoneCombatWire.ResourceEventUpdate(
            unchecked((uint)ZoneHeartbeat.ServerClockMs),
            session.Character.CharacterId,
            ZoneCombatWire.ResourceHealth,
            ZoneCombatWire.ResourceHealth,
            (uint)match.Health);
    }

    /// <summary>
    /// <b>SELF-TESTS ONLY.</b> Runs every outstanding heal tick at once and RETURNS the
    /// <c>ResourceEvent</c> packets rather than pushing them, so an offline check can assert on the
    /// finished total without a clock. A no-op — an empty list — when nothing is healing, which is
    /// what it returns whenever <see cref="RetailMedical"/> is off.
    /// </summary>
    internal static List<byte[]> CompleteHealNow(ZoneSession session)
    {
        var packets = new List<byte[]>();

        if (!States.TryGetValue(session, out RetailState? state))
        {
            return packets;
        }

        while (state.HealUnitsLeft > 0)
        {
            if (HealTick(session, state) is not { } packet)
            {
                break;
            }

            packets.Add(packet);
        }

        state.NextHealTickMs = 0;
        return packets;
    }

    // =============================================================================================
    //  BOOT CENSUS
    // =============================================================================================

    /// <summary>
    /// Prints, at every boot, exactly which weapons the retail table covers and which fall back to
    /// the reference balance — over BOTH populations that matter: the 126 weapon definitions this
    /// server ships to the client, and the handful of weapon ITEMS its KOTK loot can actually put
    /// in a player's hands. A weapon in the second list that is not in the retail table is a real
    /// gap; one in the first that is not is usually a Z1 survival gun that KOTK never spawns.
    /// </summary>
    internal static void Census()
    {
        IReadOnlyDictionary<uint, ZoneWeaponDefinitions.WeaponTableRow> shipped =
            ZoneWeaponDefinitions.Rows;

        var unmapped = new Dictionary<string, int>(StringComparer.Ordinal);
        int mapped = 0;

        foreach (KeyValuePair<uint, ZoneWeaponDefinitions.WeaponTableRow> pair in shipped)
        {
            if (Rows.ContainsKey(pair.Key))
            {
                mapped++;
                continue;
            }

            // ANIMATION_SET_NAME is the only name the shipped table carries and it is a CLASS name
            // ("Pistol", "Rifle") shared by dozens of rows, so the census counts by class rather
            // than printing "Pistol" twelve times and looking like a bug.
            string name = pair.Value.AnimationSetName.Length > 0
                ? pair.Value.AnimationSetName
                : "(unnamed)";

            unmapped[name] = unmapped.GetValueOrDefault(name) + 1;
        }

        int unmappedCount = unmapped.Values.Sum();

        Console.WriteLine(
            $"[BALANCE] retail PS3: {mapped} weapons mapped, {unmappedCount} unmapped ("
                + string.Join(
                    ", ",
                    unmapped.OrderByDescending(p => p.Value).Select(p => $"{p.Key} x{p.Value}"))
                + ") — unmapped weapons keep the reference balance table. These are the Z1-survival "
                + "guns and the bows/melee the KOTK loot never spawns; the playable list below is "
                + "the one that must be complete.");

        // The guns the KOTK loot model actually spawns, plus the starter rifle. This is the list a
        // player can be shot with, so an unmapped entry here is a defect rather than a note.
        var playable = new List<uint> { 68 };

        if (Kotk2017Loot.Model is { } model)
        {
            foreach (string key in model.AmmoFor.Keys)
            {
                if (uint.TryParse(key, out uint itemId))
                {
                    playable.Add(itemId);
                }
            }
        }

        var lines = new List<string>();
        int gaps = 0;

        foreach (uint itemId in playable.Distinct().OrderBy(i => i))
        {
            uint def = ZoneCombatWeapons.WeaponDefinitionIdFor(itemId);

            if (RowFor(def) is { } row)
            {
                lines.Add(
                    $"item {itemId}->def {def} {row.Name} {row.BodyHp:0.#} HP"
                        + (row.Class == Kind.Shotgun ? "/pellet" : string.Empty));
            }
            else
            {
                gaps++;
                lines.Add($"item {itemId}->def {def} NO RETAIL ROW");
            }
        }

        Console.WriteLine(
            $"[BALANCE] retail PS3 playable guns ({lines.Count}, {gaps} without a retail row): "
                + string.Join("; ", lines));

        Console.WriteLine(
            $"[BALANCE] retail PS3 switches: RetailPs3Damage={RetailPs3Damage} "
                + $"RetailHitRules={RetailHitRules} RetailMedical={RetailMedical}; "
                + $"1 HP = {UnitsPerHp} units, full bar = {ZoneMatch.FullHealth}; "
                + $"limb multiplier {LimbMultiplier:0.0} (GUESS-free: no retail source names one); "
                + $"bleed {MaxBleedSeverity} states at {BleedUnitsPerSecondPerState} units/s each "
                + "(GUESS); projectile speeds recorded, not applied.");

        if (shipped.TryGetValue(1374, out ZoneWeaponDefinitions.WeaponTableRow pump)
            && pump.Pellets != RetailShotgunPellets)
        {
            Console.WriteLine(
                $"[BALANCE]   note: the shipped pump-shotgun row fires {pump.Pellets} pellets, "
                    + $"retail Pre-Season 3 fired {RetailShotgunPellets}. The pellet count is the "
                    + "CLIENT's byte-frozen datasheet and is not changed here; per-pellet damage "
                    + "is the retail number, so a point-blank body shot is lethal either way.");
        }
    }

    // =============================================================================================
    //  SELF-TEST
    // =============================================================================================

    /// <summary>
    /// Asserts the whole retail model against the table above, with no sockets and no sessions in
    /// the registry. Returns the failure count, which <c>--selftest-combat</c> adds to its own.
    /// </summary>
    internal static int SelfTest(Func<int, ZoneSession> makeSession)
    {
        int failures = 0;

        void Check(string what, bool ok, string detail)
        {
            if (ok)
            {
                Console.WriteLine($"[BALANCE]   ✔ {what}");
            }
            else
            {
                Console.WriteLine($"[BALANCE]   ⚠️ FAILED: {what} — {detail}");
                failures++;
            }
        }

        // Every section below is guarded by its own switch. With a switch OFF the retail model is
        // not merely inactive, it is absent — BodyDamage and ResolveHit return null and Wound and
        // BeginHeal do nothing — so asserting retail numbers would be asserting that the OFF arm
        // behaves like the ON arm, which is exactly what the switch exists to prevent. The OFF arm
        // is proved instead: by the fallbacks in section 9, which run either way, and by
        // ZoneCombat's own .308 6700-vs-6500 discriminator.
        void Skipped(string section, string which) =>
            Console.WriteLine($"[BALANCE]   — {section} skipped: {which} is off (the revert arm)");

        // ---- 1. the damage table, expressed as "how many shots to kill" ------------------------
        (uint Def, string Name, int Shots)[] shotsToKill =
        [
            (6, "AR-15", 4),
            (1405, "AK-47", 4),
            (1373, ".308 Hunting Rifle", 2),
            (1388, ".44 Magnum", 4),
            (2, "M1911A1", 4),
            (1401, "M9", 6),
            (1400, "R380", 6),
        ];

        foreach ((uint def, string name, int expected) in shotsToKill)
        {
            if (!RetailPs3Damage)
            {
                break;
            }

            int? per = BodyDamage(def, 10);
            int shots = per is > 0 ? (int)Math.Ceiling(ZoneMatch.FullHealth / (double)per) : -1;

            Check(
                $"{name}: {per} units/body shot, {shots} to kill",
                shots == expected,
                $"expected {expected} shots, got {shots} (per shot {per})");
        }

        // ---- 2. the shotgun's falloff ------------------------------------------------------------
        if (!RetailPs3Damage)
        {
            Skipped("damage table and shotgun falloff", nameof(RetailPs3Damage));
        }

        int? point = BodyDamage(1374, 1);
        int? far = BodyDamage(1374, 100);

        if (RetailPs3Damage)
        {
            Check(
            $"12GA pellet {point} units point-blank, {far} at 100 u; {RetailShotgunPellets} pellets "
                + $"= {point * RetailShotgunPellets} units close in",
                point == Hp(15) && far == Hp(ShotgunMinPelletHp)
                    && point * RetailShotgunPellets > ZoneMatch.FullHealth,
                $"point={point} far={far}");
        }

        // ---- 3-6. THE HIT RULES ------------------------------------------------------------------
        if (!RetailHitRules)
        {
            Skipped("helmets, armour and headshots", nameof(RetailHitRules));
        }
        else
        {

        // ---- 3. helmets: the two-tap --------------------------------------------------------------
        ZoneSession helmeted = makeSession(1);
        helmeted.Loadout[LoadoutSlotHead] = new InventoryItem
        {
            ItemDefinitionId = 2170, Guid = 0xaa01, ContainerSlotId = LoadoutSlotHead, Count = 1,
        };

        HitOutcome? first = ResolveHit(helmeted, 6, "HEAD", 10);
        HitOutcome? second = ResolveHit(helmeted, 6, "HEAD", 10);

        Check(
            "helmet (item 2170) absorbs the first AR-15 headshot and breaks; the second is lethal",
            first is { Damage: 0, BrokeArmour: true } && second is { Damage: ZoneMatch.FullHealth },
            $"first={first} second={second}");

        // ---- 4. the hunting rifle ignores it -----------------------------------------------------
        ZoneSession helmeted2 = makeSession(2);
        helmeted2.Loadout[LoadoutSlotHead] = new InventoryItem
        {
            ItemDefinitionId = 2170, Guid = 0xaa02, ContainerSlotId = LoadoutSlotHead, Count = 1,
        };

        HitOutcome? sniper = ResolveHit(helmeted2, 1373, "HEAD", 40);

        Check(
            "a .308 headshot kills through a helmet",
            sniper is { Damage: ZoneMatch.FullHealth },
            $"got {sniper}");

        // ---- 5. a bare head ------------------------------------------------------------------------
        ZoneSession bare = makeSession(3);

        Check(
            "an AR-15 headshot on a bare head is lethal",
            ResolveHit(bare, 6, "HEAD", 10) is { Damage: ZoneMatch.FullHealth },
            "not lethal");

        Check(
            "a hat that is not IS_ARMOR does not stop a headshot",
            !IsHelmet(2814) && IsHelmet(2170),
            $"IsHelmet(2814 santa-hat recipe)={IsHelmet(2814)} IsHelmet(2170 motorcycle)={IsHelmet(2170)}");

        // ---- 6. body armour -------------------------------------------------------------------------
        Check(
            "the retail recipe result 3378 and 2204/2205 are makeshift; 2271 is laminated; "
                + "2604 kevlar is not armour",
            TierOf(2204) == ArmourTier.Makeshift
                && TierOf(2205) == ArmourTier.Makeshift
                && TierOf(3378) == ArmourTier.Makeshift
                && TierOf(2271) == ArmourTier.Laminated
                && TierOf(2604) == ArmourTier.None,
            $"2204={TierOf(2204)} 2205={TierOf(2205)} 3378={TierOf(3378)} "
                + $"2271={TierOf(2271)} 2604={TierOf(2604)}");

        ZoneSession makeshift = makeSession(4);
        makeshift.Loadout[LoadoutSlotArmour] = new InventoryItem
        {
            ItemDefinitionId = 2204, Guid = 0xbb01, ContainerSlotId = LoadoutSlotArmour, Count = 1,
        };

        HitOutcome? m1 = ResolveHit(makeshift, 6, "CHEST", 10);
        HitOutcome? m2 = ResolveHit(makeshift, 6, "CHEST", 10);

        Check(
            "makeshift armour eats one body shot and breaks; the second lands in full",
            m1 is { Damage: 0, BrokeArmour: true } && m2 is { Damage: 2500 },
            $"m1={m1} m2={m2}");

        ZoneSession laminated = makeSession(5);
        laminated.Loadout[LoadoutSlotArmour] = new InventoryItem
        {
            ItemDefinitionId = 2271, Guid = 0xbb02, ContainerSlotId = LoadoutSlotArmour, Count = 1,
        };

        HitOutcome? l1 = ResolveHit(laminated, 1405, "CHEST", 10);
        HitOutcome? l2 = ResolveHit(laminated, 1405, "CHEST", 10);
        HitOutcome? l3 = ResolveHit(laminated, 1405, "CHEST", 10);

        Check(
            "laminated armour eats two body shots and breaks on the second; the third lands in full",
            l1 is { Damage: 0, BrokeArmour: false }
                && l2 is { Damage: 0, BrokeArmour: true }
                && l3 is { Damage: 3000 },
            $"l1={l1} l2={l2} l3={l3}");

        }

        // ---- 7-8. MEDICAL AND BLEEDING ------------------------------------------------------------
        if (!RetailMedical)
        {
            Skipped("heal-over-time and bleeding", nameof(RetailMedical));
        }
        else
        {

        // ---- 7. medical -------------------------------------------------------------------------------
        ZoneSession patient = makeSession(6);
        patient.Match.Health = 5000;

        Check(
            "the KOTK Field Bandage/TFAK rows match the legacy medical arithmetic, and "
                + "Procoagulant is +5 HP after a 1 s apply",
            MedicalFor(24) is { TotalHp: 10, OverSeconds: 10, ApplySeconds: 3 }
                && MedicalFor(78) is { TotalHp: 60, OverSeconds: 60, ApplySeconds: 5 }
                && MedicalFor(2423) is
                    { TotalHp: 10, OverSeconds: 10, ApplySeconds: 3, StopsBleed: true }
                && MedicalFor(2424) is
                    { TotalHp: 60, OverSeconds: 60, ApplySeconds: 5, StopsBleed: true }
                && MedicalFor(3375) is
                    { TotalHp: 5, OverSeconds: 1, ApplySeconds: 1, StopsBleed: true },
            $"24={MedicalFor(24)} 78={MedicalFor(78)} 2423={MedicalFor(2423)} "
                + $"2424={MedicalFor(2424)} 3375={MedicalFor(3375)}");

        BeginHeal(patient, 24);
        RetailState healState = StateOf(patient);

        Check(
            $"the bandage's first tick is {healState.NextHealTickMs - ZoneHeartbeat.ServerClockMs} "
                + "ms away (the 3 s apply) and nothing has healed yet",
            patient.Match.Health == 5000
                && healState.HealUnitsLeft == Hp(10)
                && healState.HealPerTick == Hp(1),
            $"health={patient.Match.Health} left={healState.HealUnitsLeft} per={healState.HealPerTick}");

        List<byte[]> healPackets = CompleteHealNow(patient);

        Check(
            $"ten bandage ticks healed exactly 10 HP (5000 -> {patient.Match.Health}) and sent "
                + $"{healPackets.Count} ResourceEvent(s)",
            patient.Match.Health == 6000
                && healState.HealUnitsLeft == 0
                && healPackets.Count == 10
                && healPackets.TrueForAll(p => p.Length == 82 && p[0] == 0x8e && p[1] == 0x00),
            $"health={patient.Match.Health} left={healState.HealUnitsLeft} "
                + $"packets={healPackets.Count}");

        // ---- 8. bleeding ------------------------------------------------------------------------------
        // The 1 s cooldown is zeroed between calls on purpose: this section is asserting the
        // severity ladder, and BleedIncrementCooldownMs is asserted separately below.
        ZoneSession bleeder = makeSession(7);
        RetailState bleedState = StateOf(bleeder);
        Wound(bleeder, false);
        bleedState.LastWoundAtMs = 0;
        Wound(bleeder, false);

        Check(
            $"two bullet wounds put bleeding at severity {bleedState.Bleed} of {MaxBleedSeverity}",
            bleedState.Bleed == 2,
            $"severity={bleedState.Bleed}");

        int drained = 0;
        bleedState.NextBleedTickMs = 1;   // any clock in the past; 0 means "not bleeding yet"
        Pump(bleeder, (_, amount, _) => drained += amount);

        Check(
            $"one bleed tick at severity 2 costs {drained} units",
            drained == 2 * BleedUnitsPerSecondPerState,
            $"drained={drained}");

        BeginHeal(bleeder, 24);

        Check(
            "a bandage stops the bleeding",
            bleedState.Bleed == 0,
            $"severity={bleedState.Bleed}");

        ZoneSession coagulated = makeSession(11);
        coagulated.Match.Health = 5000;
        Wound(coagulated, false);
        bool coagulating = BeginHealNow(coagulated, 3375);
        List<byte[]> coagPackets = CompleteHealNow(coagulated);

        Check(
            "Procoagulant stops all bleeding and restores exactly 5 HP after its cast",
            coagulating
                && StateOf(coagulated).Bleed == 0
                && coagulated.Match.Health == 5500
                && coagPackets.Count == 1,
            $"started={coagulating}, bleed={StateOf(coagulated).Bleed}, health="
                + $"{coagulated.Match.Health}, packets={coagPackets.Count}");

        for (int i = 0; i < MaxBleedSeverity + 3; i++)
        {
            bleedState.LastWoundAtMs = 0;
            Wound(bleeder, false);
        }

        Check(
            $"bleeding saturates at {MaxBleedSeverity}",
            bleedState.Bleed == MaxBleedSeverity,
            $"severity={bleedState.Bleed}");

        ZoneSession armoured = makeSession(8);
        RetailState armouredState = StateOf(armoured);

        for (int i = 0; i < 4; i++)
        {
            armouredState.LastWoundAtMs = 0;
            Wound(armoured, true);
        }

        Check(
            "armour halves bleeding: four wounds through armour = severity 2",
            armouredState.Bleed == 2,
            $"severity={armouredState.Bleed}");

        // The shotgun guard: a 12-pellet blast is 12 Wound calls in the same millisecond and must
        // raise the severity ONCE, not to the maximum.
        ZoneSession blasted = makeSession(10);

        for (int pellet = 0; pellet < 12; pellet++)
        {
            Wound(blasted, false);
        }

        Check(
            "twelve shotgun pellets in one millisecond raise bleeding by ONE, not to the maximum",
            StateOf(blasted).Bleed == 1,
            $"severity={StateOf(blasted).Bleed}");

        }

        // ---- 9. the switches are honest — this one runs whatever their positions --------------------
        ZoneSession fallback = makeSession(9);

        Check(
            "an unmapped weapon (crossbow, definition 1414) has no retail row and falls back",
            BodyDamage(1414, 10) is null && ResolveHit(fallback, 1414, "CHEST", 10) is null,
            "the fallback is not clean");

        Check(
            $"with RetailPs3Damage={RetailPs3Damage} the AR-15's retail row "
                + $"{(RetailPs3Damage ? "answers" : "is silent")}",
            RetailPs3Damage == BodyDamage(6, 10).HasValue,
            $"BodyDamage(6) = {BodyDamage(6, 10)}");

        Check(
            $"with RetailHitRules={RetailHitRules} ResolveHit "
                + $"{(RetailHitRules ? "answers" : "is silent")}",
            RetailHitRules == ResolveHit(fallback, 6, "CHEST", 10).HasValue,
            "the hit rule does not follow its switch");

        Check(
            $"with RetailMedical={RetailMedical} a bandage "
                + $"{(RetailMedical ? "schedules ticks" : "is left to the round-21 one-step heal")}",
            RetailMedical == BeginHeal(fallback, 24),
            "the medical model does not follow its switch");

        return failures;
    }
}
