using LoginServer.Data;

namespace LoginServer.Zone;

/// <summary>
/// What each gun does: clip size, which ammo it eats, how long it takes to reload, how fast it can
/// refire, how many pellets it throws, and how much a hit is worth.
///
/// <para>
/// <b>Every number here is SOURCED, and the source differs per column — that distinction is the
/// point of this file.</b> Round 20 shipped no weapon table at all and said so in its report,
/// because inventing damage numbers keyed by weapon id "would look far more authoritative than 'we
/// have never seen a hit report'". That reasoning was right about invented numbers and is answered
/// here by not inventing any:
/// </para>
/// <list type="bullet">
/// <item><b>Clip size, ammo item id, reload ms, refire ms, pellets per shot</b> come from
///   <c>data/2016/dataSources/ServerWeaponDefinitions.json</c> — the game's OWN datasheet, joined
///   exactly the way the reference joins it (<c>getWeaponMaxAmmo</c> / <c>getWeaponAmmoId</c> /
///   <c>getWeaponReloadTime</c>, zoneserver.ts:8629-8686: weapon definition to its first
///   FIRE_GROUP to that group's first FIRE_MODE). They were extracted by running that join under
///   node; the extraction is reproducible from
///   <c>tools/tsoracle\combat\weapons.js</c>.</item>
/// <item><b>Damage</b> is the reference server's <c>getProjectileDamage</c> table
///   (zoneserver.ts:5820-5872) verbatim, in the client's 10000-scale. It is a BALANCE number chosen
///   by the h1emu community, not a byte read off a wire — no capture of this project has ever
///   contained a hit. It is therefore marked as the placeholder column and lives behind
///   <see cref="DamageIsReferenceBalance"/> so a future capture can replace it in one place.</item>
/// </list>
///
/// <para>
/// <b>Keyed by weapon-definition id (PARAM1), not by item id.</b> Item 68 (M16A4) and item 2229
/// (AK-47) are ITEMS; their <c>PARAM1</c> column names the weapon definition, and that is what the
/// datasheet, the reference and the client's own fire groups are all keyed on. See
/// <see cref="For"/>.
/// </para>
///
/// <para>
/// <b>Weapon definition 6 is in this table and that is not law-5 traffic.</b> Law 5 forbids
/// sending the client a <c>CreateItem</c> for weapon 6 because the client has no definition for it
/// and desynchronises its item manager. Nothing here is sent to any client — these are server-side
/// numbers used to decide how much a shot hurt. See <c>ZoneWeaponDefinitions.ShippedWeaponDefinitionIds</c>
/// for the set that IS allowed on the wire.
/// </para>
/// </summary>
internal static class ZoneCombatWeapons
{
    /// <summary>
    /// <b>The damage column is the reference's balance table, not captured bytes.</b> Documented as
    /// a switch so the report can name it: false makes every weapon deal
    /// <see cref="DefaultProfile"/>'s 1000, which is the reference's own fallback for an unknown
    /// weapon, and is the shape this server had before this wave (no table at all).
    /// </summary>
    internal static readonly bool DamageIsReferenceBalance = true;

    /// <summary>
    /// One weapon's server-side behaviour.
    /// </summary>
    /// <param name="Name">For logs only.</param>
    /// <param name="ClipSize">AMMO_SLOTS[0].CLIP_SIZE — the magazine.</param>
    /// <param name="AmmoItemId">FIRE_MODE.AMMO_ITEM_ID — the inventory item a reload consumes.</param>
    /// <param name="ReloadMs">FIRE_MODE.RELOAD_TIME_MS.</param>
    /// <param name="RefireMs">FIRE_MODE.REFIRE_TIME_MS — the floor on time between shots.</param>
    /// <param name="Pellets">FIRE_MODE.PELLETS_PER_SHOT — 12 for both shotguns, 0 otherwise.</param>
    /// <param name="Damage">getProjectileDamage, 10000-scale. See <see cref="DamageIsReferenceBalance"/>.</param>
    /// <param name="ShotgunReloadLoop">Shotguns reload one shell at a time and need
    /// <c>Update.ReloadLoopEnd</c> when the loop stops (zoneserver.ts:11200-11245).</param>
    internal readonly record struct WeaponProfile(
        string Name,
        int ClipSize,
        uint AmmoItemId,
        int ReloadMs,
        int RefireMs,
        int Pellets,
        int Damage,
        bool ShotgunReloadLoop);

    /// <summary>
    /// The reference's own answer for a weapon it does not recognise: 1000 damage
    /// (<c>getProjectileDamage</c> default), and a 30-round magazine so that an unrecognised gun is
    /// not silently unable to fire. Used whenever <c>PARAM1</c> resolves to nothing known — which,
    /// on a server whose loadout fork is currently disabled, is the common case and must therefore
    /// be harmless rather than fatal.
    /// </summary>
    internal static readonly WeaponProfile DefaultProfile =
        new("UNKNOWN", 30, 0, 2800, 120, 0, 1000, false);

    /// <summary>
    /// Weapon-definition id to profile. Values extracted from
    /// <c>ServerWeaponDefinitions.json</c> (structure/ammo/timing) and
    /// <c>zoneserver.getProjectileDamage</c> (damage).
    ///
    /// <para>
    /// The two shotguns' damage is <c>calculate_falloff</c> in the reference, not a constant —
    /// 1400 at point blank falling to 200 at range for the pump, 2000 to 200 for Nagafen's Rage.
    /// The constant stored here is the CLOSE-RANGE value and <see cref="DamageFor"/> applies the
    /// same falloff the reference does, so the table stays one number per weapon.
    /// </para>
    /// </summary>
    private static readonly Dictionary<uint, WeaponProfile> Profiles = new()
    {
        // id      name                clip  ammo  reload refire pellets damage  loop
        [6] = new("AR15", 30, 1429, 2800, 120, 0, 2500, false),
        [10] = new("AR15_2", 30, 1429, 3200, 125, 0, 2500, false),
        [1405] = new("AK47", 30, 2325, 2800, 145, 0, 2900, false),
        [1374] = new("SHOTGUN", 6, 1511, 800, 750, 12, 1400, true),
        [1450] = new("NAGAFENS_RAGE", 6, 1511, 800, 750, 12, 2000, true),
        [1373] = new("308", 5, 1469, 2400, 1800, 0, 6700, false),
        [1452] = new("REAPER", 6, 1469, 2400, 1700, 0, 14000, false),
        [1388] = new("MAGNUM", 6, 1719, 1700, 450, 0, 3000, false),
        [1400] = new("R380", 7, 1992, 1700, 135, 0, 1500, false),
        [1401] = new("M9", 15, 1998, 1700, 150, 0, 1800, false),
        [1451] = new("PURGE", 15, 1998, 1700, 150, 0, 1800, false),
        [2] = new("1911", 7, 1428, 1700, 200, 0, 2500, false),
        [1448] = new("FROSTBITE", 30, 2325, 3900, 145, 0, 2900, false),
        [1449] = new("BLAZE", 30, 1429, 2800, 120, 0, 2500, false),
        [113] = new("BOW_MAKESHIFT", 1, 112, 1700, 75, 0, 2500, false),
        [1399] = new("BOW_RECURVE", 1, 138, 1700, 75, 0, 2500, false),
        [1387] = new("BOW_WOOD", 1, 112, 1700, 75, 0, 2500, false),
        [1414] = new("CROSSBOW", 1, 112, 2500, 500, 0, 2500, false),

        // Melee. Clip 0 = never fires a projectile, never reloads; damage is the reference's
        // unknown-weapon 1000, halved again by OnMeleeHit (entities/character.ts:2262).
        [9] = new("CROWBAR", 0, 0, 3200, 250, 0, 1000, false),
        [1396] = new("HAMMER", 0, 0, 3200, 500, 0, 1000, false),
        [1415] = new("WRENCH", 0, 0, 3200, 25, 0, 1000, false),
    };

    /// <summary>Weapon-definition ids whose fire is a 12-pellet spread — the two shotguns.</summary>
    internal const uint ShotgunDefinitionId = 1374;

    internal const uint NagafensRageDefinitionId = 1450;

    /// <summary>Weapon-definition id of the .308 and the Reaper, the two sniper-modifier weapons.</summary>
    internal const uint Sniper308DefinitionId = 1373;

    /// <summary>
    /// The profile for an ITEM, by resolving its <c>PARAM1</c> weapon-definition id — exactly the
    /// join <c>getWeaponMaxAmmo</c> and related joins do (<c>getItemDefinition(id).PARAM1</c>).
    /// </summary>
    internal static WeaponProfile For(uint itemDefinitionId)
    {
        // ROUND 27: a grenade is not a gun and must stop being logged as one. The 21:21 session
        // printed `item 2237 resolves to Rifle (clip 1, ammo item 2237, 1000 dmg)` for a gas
        // grenade, because a throwable's weapon definition is not in the gun table and it fell
        // through to the ANIMATION_SET_NAME of whatever row it landed on. The numbers here are
        // the reference's own throwable shape: a one-round chamber that the reload refills out of
        // nothing (zoneserver.ts:11151) and no ammunition item at all.
        if (ZoneCombatThrowables.IsThrowable(itemDefinitionId))
        {
            return ThrowableProfile with { Name = ZoneCombatThrowables.NameOf(itemDefinitionId) };
        }

        return ByDefinition(WeaponDefinitionIdFor(itemDefinitionId));
    }

    /// <summary>A throwable's server-side shape: one in the chamber, no ammo item, no pellets, and
    /// the blast damage lives in <see cref="ZoneCombatThrowables"/> rather than here.</summary>
    internal static readonly WeaponProfile ThrowableProfile =
        new("throwable", 1, 0, 0, 500, 0, 0, false);

    /// <summary>
    /// <b>OFF-SWITCH (round 22).</b> True (default): clip size, ammo item id, reload ms, refire ms
    /// and pellets come from the weapon table this server now actually SHIPS
    /// (<see cref="ZoneWeaponDefinitions.Rows"/>) — the same rows the client receives, joined the
    /// way <c>getWeaponClipSize</c> / <c>getWeaponAmmoId</c> / <c>getWeaponReloadTime</c> join
    /// them. False: the round-21 hand-copied 21-weapon <see cref="Profiles"/> table below, which
    /// stays as the revert and as the cross-check.
    ///
    /// <para>
    /// Why this matters beyond tidiness: the curated table covered 21 weapon definitions, the
    /// shipped table covers 126. Every gun outside those 21 used to fall back to
    /// <see cref="DefaultProfile"/> — a 30-round magazine and no ammo id — so a Magnum reloaded
    /// like a rifle and ate nothing. The damage column is NOT affected: it is still the
    /// reference's balance table, because the datasheet has no damage in it.
    /// </para>
    /// </summary>
    internal const bool UseShippedWeaponTable = true;

    /// <summary>
    /// The profile for a weapon-definition id (PARAM1), structural columns from the shipped
    /// reference table and damage from the balance table.
    /// </summary>
    internal static WeaponProfile ByDefinition(uint weaponDefinitionId)
    {
        Profiles.TryGetValue(weaponDefinitionId, out WeaponProfile curated);
        bool known = Profiles.ContainsKey(weaponDefinitionId);

#pragma warning disable CS0162 // One arm is unreachable by design: this is the off-switch.
        if (!UseShippedWeaponTable)
        {
            return known ? curated : DefaultProfile;
        }
#pragma warning restore CS0162

        if (!ZoneWeaponDefinitions.Rows.TryGetValue(
                weaponDefinitionId, out ZoneWeaponDefinitions.WeaponTableRow row))
        {
            return known ? curated : DefaultProfile;
        }

        return new WeaponProfile(
            known ? curated.Name : (row.AnimationSetName.Length > 0 ? row.AnimationSetName : "WEAPON"),
            // Weapon 10 (the second AR-15 row) is the one weapon in the sheet with an EMPTY
            // AMMO_SLOTS array — no clip, no ammo id — so the sheet cannot say how it reloads.
            // A sheet zero means "not stated", not "zero rounds", and the curated value is kept
            // where there is one. Melee weapons keep 0 because their curated value is 0 too.
            row.ClipSize > 0 ? row.ClipSize : (known ? curated.ClipSize : row.ClipSize),
            row.AmmoItemId != 0 ? row.AmmoItemId : (known ? curated.AmmoItemId : 0),
            // A datasheet zero means "the sheet does not say", not "instant" — keep the curated
            // or default timing rather than letting a gun reload in 0 ms.
            row.ReloadMs > 0 ? row.ReloadMs : (known ? curated.ReloadMs : DefaultProfile.ReloadMs),
            row.RefireMs > 0 ? row.RefireMs : (known ? curated.RefireMs : DefaultProfile.RefireMs),
            row.Pellets,
            known ? curated.Damage : DefaultProfile.Damage,
            row.Pellets >= 2);
    }

    /// <summary>
    /// Boot cross-check: every weapon definition the round-21 table curated by hand is compared
    /// against the same weapon's row in the table this server now ships, and any disagreement is
    /// printed. A silent difference here would mean the hand-copied numbers and the bytes the
    /// client holds disagree about the same gun.
    /// </summary>
    internal static void SelfCheck()
    {
        IReadOnlyDictionary<uint, ZoneWeaponDefinitions.WeaponTableRow> rows =
            ZoneWeaponDefinitions.Rows;

        if (rows.Count == 0)
        {
            Console.WriteLine(
                "[COMBAT] weapon table: the shipped weapon table is empty — every gun falls back to "
                    + $"the curated {Profiles.Count}-weapon table and then to DefaultProfile.");
            return;
        }

        var mismatches = new List<string>();
        int missing = 0;

        foreach (KeyValuePair<uint, WeaponProfile> curated in Profiles)
        {
            if (!rows.TryGetValue(curated.Key, out ZoneWeaponDefinitions.WeaponTableRow row))
            {
                missing++;
                continue;
            }

            var deltas = new List<string>();

            if (row.ClipSize != curated.Value.ClipSize)
            {
                deltas.Add($"clip {curated.Value.ClipSize}->{row.ClipSize}");
            }

            if (row.AmmoItemId != curated.Value.AmmoItemId)
            {
                deltas.Add($"ammo {curated.Value.AmmoItemId}->{row.AmmoItemId}");
            }

            if (row.ReloadMs != curated.Value.ReloadMs && row.ReloadMs > 0)
            {
                deltas.Add($"reload {curated.Value.ReloadMs}->{row.ReloadMs}");
            }

            if (row.RefireMs != curated.Value.RefireMs && row.RefireMs > 0)
            {
                deltas.Add($"refire {curated.Value.RefireMs}->{row.RefireMs}");
            }

            if (row.Pellets != curated.Value.Pellets)
            {
                deltas.Add($"pellets {curated.Value.Pellets}->{row.Pellets}");
            }

            if (deltas.Count > 0)
            {
                mismatches.Add($"{curated.Key} {curated.Value.Name}: {string.Join(", ", deltas)}");
            }
        }

        Console.WriteLine(
            $"[COMBAT] weapon table: {rows.Count} weapon definition(s) joined to fire group -> fire "
                + $"mode; {Profiles.Count} curated row(s) cross-checked, {mismatches.Count} "
                + $"disagreement(s), {missing} curated id(s) absent from the shipped table"
                + (mismatches.Count == 0 ? " — the hand-copied numbers and the shipped bytes agree" : string.Empty));

        foreach (string m in mismatches)
        {
            Console.WriteLine($"[COMBAT]   ⚠ curated vs shipped: {m}");
        }
    }

    /// <summary>An item's weapon-definition id, or 0 if the item is not a weapon.</summary>
    internal static uint WeaponDefinitionIdFor(uint itemDefinitionId) =>
        GameData.Item2017Column(itemDefinitionId, "PARAM1");

    /// <summary>True when this weapon-definition id is one this table knows — a log-only
    /// distinction between "an AK-47 hit you" and "something we could not identify hit you".</summary>
    internal static bool IsKnown(uint weaponDefinitionId) =>
        Profiles.ContainsKey(weaponDefinitionId)
            || ZoneWeaponDefinitions.Rows.ContainsKey(weaponDefinitionId);

    /// <summary>
    /// The damage one projectile from this weapon does at this range, in the 10000-scale.
    ///
    /// <para>
    /// Straight from <c>getProjectileDamage</c>, including the shotguns' distance falloff. The
    /// reference's <c>calculate_falloff(distance, minDamage, maxDamage, minRange, maxRange)</c>
    /// interpolates linearly between <c>maxDamage</c> at <c>minRange</c> and <c>minDamage</c> at
    /// <c>maxRange</c>, clamped at both ends.
    /// </para>
    /// </summary>
    internal static int DamageFor(uint itemDefinitionId, double distance)
    {
        uint weaponDefinitionId = WeaponDefinitionIdFor(itemDefinitionId);

        // ROUND 28 — RETAIL PRE-SEASON 3 FIRST. ZoneRetailBalance.BodyDamage returns null when its
        // switch is off or the weapon has no retail row (bows, the crossbow, melee, and the ~105
        // Z1-survival guns KOTK never spawns), and the reference balance table below then answers
        // exactly as it did before. See ZoneRetailBalance for the "up from / down from" evidence.
        if (ZoneRetailBalance.BodyDamage(weaponDefinitionId, distance) is { } retail)
        {
            return retail;
        }

        if (!DamageIsReferenceBalance)
        {
            return DefaultProfile.Damage;
        }

        if (!Profiles.TryGetValue(weaponDefinitionId, out WeaponProfile profile))
        {
            return DefaultProfile.Damage;
        }

        return weaponDefinitionId switch
        {
            ShotgunDefinitionId => Falloff(distance, 200, profile.Damage, 1, 12),
            NagafensRageDefinitionId => Falloff(distance, 200, profile.Damage, 3, 20),
            _ => profile.Damage,
        };
    }

    /// <summary><c>calculate_falloff</c> (utils/utils.ts), used only by the two shotguns.</summary>
    private static int Falloff(double distance, int minDamage, int maxDamage, double minRange, double maxRange)
    {
        if (distance <= minRange)
        {
            return maxDamage;
        }

        if (distance >= maxRange)
        {
            return minDamage;
        }

        double t = (distance - minRange) / (maxRange - minRange);
        return (int)Math.Round(maxDamage - (t * (maxDamage - minDamage)));
    }

    /// <summary>
    /// The armour/helmet multipliers <c>Character.OnProjectileHit</c> applies on top of the base
    /// projectile damage (entities/character.ts:2199-2241). Headshots multiply; body shots are
    /// reduced by armour, which this server does not model yet — so the body path returns 1 and the
    /// gap is stated rather than approximated.
    /// </summary>
    internal static double HitLocationMultiplier(uint itemDefinitionId, string hitLocation)
    {
        bool headshot = hitLocation is "HEAD" or "GLASSES" or "NECK";

        if (!headshot)
        {
            return 1.0;
        }

        uint weaponDefinitionId = WeaponDefinitionIdFor(itemDefinitionId);

        return weaponDefinitionId switch
        {
            ShotgunDefinitionId or NagafensRageDefinitionId => 2.0,  // headshotDmgMultiplierShotgun
            Sniper308DefinitionId => 6.0,                            // headshotDmgMultiplierSniper
            _ => 4.0,                                                // headshotDmgMultiplierDefault
        };
    }

    /// <summary>True for the two hit locations the reference treats as a headshot.</summary>
    internal static bool IsHeadshot(string hitLocation) =>
        hitLocation is "HEAD" or "GLASSES" or "NECK";
}
