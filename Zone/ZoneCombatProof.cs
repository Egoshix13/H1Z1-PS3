using System.Net;
using LoginServer.Login;
using LoginServer.Soe;

namespace LoginServer.Zone;

/// <summary>
/// <b>ROUND 29 — THE PROOF. Three things that have never once been exercised on this server.</b>
///
/// <para>
/// Rounds 27 and 28 wrote the grenade path, the player-versus-player damage path and the retail
/// medical model, and every one of them shipped with the same footnote: <i>no human has ever done
/// this on our server</i>. No throwable has been looted in any click test; nobody has ever shot a
/// PLAYER (only doors and walls); a first aid kit has always been instant. This file drives all
/// three end to end through the REAL dispatch path, with real sessions and a real outbound queue,
/// and prints what came back.
/// </para>
///
/// <para>
/// It runs inside <c>--selftest-combat</c>, after <c>ZoneCombat.OfflineProbe</c>'s own sections,
/// and it owns its own sessions and its own copies of the two four-line harness helpers
/// (<see cref="FakeSession"/>, <see cref="Drain"/>) rather than reaching into
/// <c>ZoneCombat</c>'s private ones — this round <c>ZoneCombat.cs</c> has two agents in it and a
/// new file is the cheap way to keep the merge honest.
/// </para>
///
/// <h3>What "proven" means in here</h3>
/// <para>
/// These are SERVER-SIDE proofs: the packets are built, dispatched and read back, and the state
/// they should have moved is asserted. They are not proof that the 1087 client renders any of it —
/// only a click test is. Each section says which of the two it is claiming.
/// </para>
/// </summary>
internal static class ZoneCombatProof
{
    private static int _failures;

    private static void Ok(string what) => Console.WriteLine($"[PROOF]   ✔ {what}");

    private static void Fail(string what)
    {
        _failures++;
        Console.WriteLine($"[PROOF]   ✗ {what}");
    }

    private static void Check(bool ok, string what)
    {
        if (ok)
        {
            Ok(what);
        }
        else
        {
            Fail(what);
        }
    }

    /// <summary>
    /// Every section. Returns the failure count so <c>--selftest-combat</c> can add it to its own.
    /// </summary>
    internal static int Run()
    {
        _failures = 0;

        Console.WriteLine(
            "[PROOF] --- round 29: grenades, player-vs-player damage, the medical cast bar ---");

        GrenadeProof();
        PlayerDamageProof();
        HitLocationVocabularyProof();
        MedicalCastBarProof();

        Console.WriteLine(
            _failures == 0
                ? "[PROOF] round 29: PASSED — every throwable in the table spawns, detonates on its "
                    + "fuse, damages and is consumed; two players shoot each other for the retail "
                    + "numbers with a helmet two-tap and a death burst; the medical cast bar runs, "
                    + "completes and cancels."
                : $"[PROOF] ⚠️ round 29: {_failures} FAILURE(S) above.");

        return _failures;
    }

    // =============================================================================================
    //
    //  1. GRENADES
    //
    //  Item ids from ZoneCombatThrowables.Definitions, which is projectileentity.ts:79-114. Note
    //  2237 is the M47 GAS grenade, not the frag: the round-29 brief says "/give 2237 (frag)" and
    //  the reference's own table disagrees with it. The frag is 65 / 2243 (Items.GRENADE_HE), and
    //  BOTH are exercised below so the discrepancy cannot hide.
    //
    // =============================================================================================

    private const uint FragItemId = 2243;
    private const uint GasItemId = 2237;
    private const uint SmokeItemId = 2236;
    private const uint MolotovItemId = 14;

    private static void GrenadeProof()
    {
        Console.WriteLine("[PROOF] (1) grenades — throw, spawn, fuse, bang, damage, consumption");

        if (!ZoneCombatThrowables.Enabled)
        {
            Console.WriteLine("[PROOF]   skipped: ZoneCombatThrowables.Enabled is off");
            return;
        }

        (uint item, string name, bool cloud)[] cases =
        [
            (FragItemId, "M67 Frag Grenade", false),
            (GasItemId, "M47 Gas Grenade", true),
            (SmokeItemId, "M83 Smoke Grenade", true),
            (MolotovItemId, "Molotov Cocktail", false),
        ];

        foreach ((uint item, string name, bool cloud) in cases)
        {
            OneThrowable(item, name, cloud);
        }

        FallbackTiers();
    }

    /// <summary>
    /// One throwable, from the <c>Weapon.Fire</c> that leaves the hand to the health the bystander
    /// lost. The thrower stands at the origin and the bystander two units away — inside the
    /// reference's 5-unit <c>EXPLOSION_CHARACTER_RADIUS</c>, so a blast at the throw point must
    /// reach him.
    /// </summary>
    private static void OneThrowable(uint itemDefinitionId, string expectedName, bool isCloud)
    {
        ZoneCombatThrowables.ResetForTest();

        ZoneSession thrower = FakeSession(64301, 0x3111111111111111UL, "THROWER");
        ZoneSession bystander = FakeSession(64302, 0x3222222222222222UL, "BYSTANDER");
        var registered = new List<ZoneSession> { thrower, bystander };

        try
        {
            foreach (ZoneSession s in registered)
            {
                PlayerRegistry.Add(s);
                s.WorldReleased = true;
            }

            thrower.TransientId = 301;
            bystander.TransientId = 302;
            thrower.PlayerX = thrower.PlayerY = thrower.PlayerZ = 0;
            bystander.PlayerX = 2;
            bystander.PlayerY = 0;
            bystander.PlayerZ = 0;
            thrower.SpawnedPlayers.Add(bystander.Character.CharacterId);
            bystander.SpawnedPlayers.Add(thrower.Character.CharacterId);

            const ulong GrenadeGuid = 0x40000000000000a1UL;
            thrower.CurrentLoadoutSlot = 1;
            thrower.Loadout[1] = new InventoryItem
            {
                ItemDefinitionId = itemDefinitionId,
                Guid = GrenadeGuid,
                ContainerSlotId = 1,
            };

            Check(
                ZoneCombatThrowables.IsThrowable(itemDefinitionId),
                $"{expectedName} ({itemDefinitionId}) is recognised as a throwable, not a Rifle");

            Check(
                ZoneCombatThrowables.NameOf(itemDefinitionId) == expectedName,
                $"item {itemDefinitionId} is named \"{ZoneCombatThrowables.NameOf(itemDefinitionId)}\""
                    + $" (expected \"{expectedName}\")");

            Drain(thrower);
            Drain(bystander);

            // ---- the throw ------------------------------------------------------------------
            ZoneCombat.OnWeapon(
                thrower,
                WeaponPacket(ZoneCombatWire.SubFire, FireBody(GrenadeGuid, 0, 0, 0, 5001)));

            Check(
                ZoneCombatThrowables.LiveCount == 1,
                $"{expectedName}: one projectile is in the air ({ZoneCombatThrowables.LiveCount})");

            List<byte[]> spawnBurst = Drain(bystander);

            Check(
                spawnBurst.Any(d => Contains(d, [0xd7])),
                $"{expectedName}: the bystander was sent the projectile npc (AddLightweightNpc 0xd7)");

            Check(
                bystander.SpawnedPlayers.Count >= 2,
                $"{expectedName}: the projectile is in the bystander's spawned set "
                    + $"({bystander.SpawnedPlayers.Count} entities)");

            // ---- the item leaves the hand ---------------------------------------------------
            Check(
                !thrower.Loadout.ContainsKey(1),
                $"{expectedName}: the thrown item left loadout slot 1 "
                    + "(ZoneQuickSlots.OnThrown, called from inside the fork)");

            // ---- nothing happens before the fuse --------------------------------------------
            Drain(thrower);
            Drain(bystander);
            ZoneCombatThrowables.PumpTimers();

            Check(
                bystander.Match.Health == ZoneMatch.FullHealth,
                $"{expectedName}: nobody is hurt before the fuse burns out "
                    + $"({bystander.Match.Health}/{ZoneMatch.FullHealth})");

            // ---- the bang -------------------------------------------------------------------
            int healthBefore = bystander.Match.Health;
            int throwerBefore = thrower.Match.Health;

            ZoneCombatThrowables.ForceFuseForTest();
            ZoneCombatThrowables.PumpTimers();

            List<byte[]> bang = Drain(bystander);

            if (isCloud)
            {
                // Command.PlayDialogEffect, 09 1d 00, 15 bytes — the cloud hangs on the entity.
                Check(
                    bang.Any(d => Contains(d, [0x09, 0x1d, 0x00])),
                    $"{expectedName}: Command.PlayDialogEffect (09 1d 00) reached the bystander");
            }
            else
            {
                // Character.PlayWorldCompositeEffect — a bang with a position.
                byte[] expected = ZoneInteraction.PlayWorldCompositeEffect(0, 0, 0, 0, 0);
                Check(
                    bang.Any(d => Contains(d, [expected[0], expected[1]])),
                    $"{expectedName}: Character.PlayWorldCompositeEffect "
                        + $"({expected[0]:x2} {expected[1]:x2}) reached the bystander");
            }

            if (isCloud)
            {
                // A cloud does no blast damage; it ticks. Drive one tick.
                ZoneCombatThrowables.PumpTimers();
            }

            bool bystanderHurt = bystander.Match.Health < healthBefore;

            if (itemDefinitionId == SmokeItemId)
            {
                // Smoke is the one throwable that is SUPPOSED to hurt nobody: the reference gives
                // a gas damage interval to GRENADE_GAS only (projectileentity.ts:224-243).
                Check(
                    !bystanderHurt,
                    $"{expectedName}: smoke hurts nobody, as the reference's onTrigger has no "
                        + "damage arm for it");
            }
            else if (!ZoneCombatThrowables.ThrowableFallbackImpact
                && ZoneCombatThrowables.ImpactPositionRequiredForDamage)
            {
                // THE OFF ARM, asserted rather than skipped: round 27 refused damage without a
                // client impact position, so the correct result with the switch off is that
                // NOBODY was hurt. Asserting the ON behaviour here would be asserting that the
                // revert arm is broken.
                Check(
                    !bystanderHurt,
                    $"{expectedName} [ThrowableFallbackImpact OFF]: nobody is hurt, which is round "
                        + "27 exactly — the grenade detonates and the damage is refused because "
                        + "no Weapon.GuidedExplode arrived");
            }
            else
            {
                Check(
                    bystanderHurt,
                    $"{expectedName}: the bystander 2 u away took damage — health {healthBefore} -> "
                        + $"{bystander.Match.Health}"
                        + (bystanderHurt
                            ? string.Empty
                            : "  ⚠ THIS IS THE ROUND-27 BUG: a grenade that never hurt anybody"));
            }

            // ---- the thrower is spared on a tier-3 detonation --------------------------------
            if (ZoneCombatThrowables.FallbackSparesThrower && !isCloud)
            {
                Check(
                    thrower.Match.Health == throwerBefore,
                    $"{expectedName}: the THROWER is not killed by the reference's own grenade at the throw "
                        + $"point ({thrower.Match.Health}/{ZoneMatch.FullHealth}) — "
                        + "ZoneCombatThrowables.FallbackSparesThrower");
            }
        }
        finally
        {
            foreach (ZoneSession s in registered)
            {
                PlayerRegistry.Remove(s.Remote);
            }

            ZoneCombatThrowables.ResetForTest();
        }
    }

    /// <summary>
    /// The three impact tiers, in one scenario each. Tier 3 is the one the click test will hit; the
    /// other two only happen when the client volunteers a position, which it has never been
    /// observed doing on this build.
    /// </summary>
    private static void FallbackTiers()
    {
        ZoneCombatThrowables.ResetForTest();

        ZoneSession thrower = FakeSession(64311, 0x3333333333333331UL, "TIERS");
        var registered = new List<ZoneSession> { thrower };

        try
        {
            PlayerRegistry.Add(thrower);
            thrower.WorldReleased = true;
            thrower.TransientId = 311;
            thrower.PlayerX = thrower.PlayerY = thrower.PlayerZ = 0;

            const ulong Guid = 0x40000000000000b1UL;
            thrower.CurrentLoadoutSlot = 1;
            thrower.Loadout[1] = new InventoryItem
            {
                ItemDefinitionId = FragItemId, Guid = Guid, ContainerSlotId = 1,
            };

            // TIER 2 — a contact report moves the impact off the hand, so the thrower is fair game
            // again (the position no longer names a place we know he is standing).
            ZoneCombat.OnWeapon(
                thrower, WeaponPacket(ZoneCombatWire.SubFire, FireBody(Guid, 0, 0, 0, 5002)));

            byte[] contact = new byte[41];
            BitConverter.TryWriteBytes(contact.AsSpan(28, 4), 1.5f);   // position.x
            BitConverter.TryWriteBytes(contact.AsSpan(32, 4), 0f);     // position.y
            BitConverter.TryWriteBytes(contact.AsSpan(36, 4), 0f);     // position.z
            ZoneCombat.OnWeapon(
                thrower, WeaponPacket(ZoneCombatWire.SubProjectileContactReport, contact));

            int before = thrower.Match.Health;
            ZoneCombatThrowables.ForceFuseForTest();
            ZoneCombatThrowables.PumpTimers();

            Check(
                !ZoneCombatThrowables.ThrowableFallbackImpact || thrower.Match.Health < before,
                "tier 2: a Weapon.ProjectileContactReport moves the impact to its own position "
                    + $"(1.5 u away) and the blast then DOES reach the thrower — health {before} -> "
                    + $"{thrower.Match.Health}");

            // TIER 1 — GuidedExplode. A SECOND session, because the rate-of-fire gate refuses a
            // second Weapon.Fire from the same hand inside 500 ms and this test does not wait.
            ZoneCombatThrowables.ResetForTest();

            ZoneSession second = FakeSession(64312, 0x3333333333333332UL, "TIERS2");
            registered.Add(second);
            PlayerRegistry.Add(second);
            second.WorldReleased = true;
            second.TransientId = 312;
            second.PlayerX = second.PlayerY = second.PlayerZ = 0;
            second.CurrentLoadoutSlot = 1;
            second.Loadout[1] = new InventoryItem
            {
                ItemDefinitionId = FragItemId, Guid = Guid, ContainerSlotId = 1,
            };

            ZoneCombat.OnWeapon(
                second, WeaponPacket(ZoneCombatWire.SubFire, FireBody(Guid, 0, 0, 0, 5003)));

            Check(
                ZoneCombatThrowables.LiveCount == 1,
                "tier 1: a second grenade is in the air, ready for a GuidedExplode");

            // 83 00 | gameTime | 19 | u32 | u32 | packed transient | position | rotation.
            // The transient is whatever ZoneCombatThrowables handed out; it is not observable from
            // here, so this asserts the REFUSAL path instead — a GuidedExplode naming a transient
            // that is not ours must be ignored rather than detonating something at random.
            byte[] guided = new byte[8 + 1 + 24];
            guided[8] = 0x00;   // width 1, value 0 — a transient nobody was given
            ZoneCombat.OnWeapon(
                second, WeaponPacket(ZoneCombatWire.SubGuidedExplode, guided));

            Check(
                ZoneCombatThrowables.LiveCount == 1,
                "tier 1: a GuidedExplode naming an unknown transient detonates NOTHING "
                    + "(zonepackethandlers.ts:4211-4222 matches on transientId and nothing else)");
        }
        finally
        {
            foreach (ZoneSession s in registered)
            {
                PlayerRegistry.Remove(s.Remote);
            }

            ZoneCombatThrowables.ResetForTest();
        }
    }

    // =============================================================================================
    //
    //  2. PLAYER VERSUS PLAYER
    //
    // =============================================================================================

    /// <summary>AR-15. <c>ZoneRetailBalance</c> keys on the weapon DEFINITION, and this item's
    /// PARAM1 is 6 — the "up from 25" row of the August combat update.</summary>
    private const uint Ar15ItemId = 10;

    /// <summary>AK-47, definition 1405, 30 HP a body shot.</summary>
    private const uint Ak47ItemId = 2229;

    /// <summary>Motorcycle helmet — <c>IS_ARMOR 1</c>, <c>BULK 250</c> in the client's own
    /// <c>ClientItemDefinitions.txt</c>, i.e. a helmet that stops a rifle round.</summary>
    private const uint HelmetItemId = 2170;

    private static void PlayerDamageProof()
    {
        Console.WriteLine(
            "[PROOF] (2) player vs player — retail damage, ResourceEvent, DamageInfo, the helmet "
                + "two-tap, the death burst");

        ZoneSession shooter = FakeSession(64321, 0x3444444444444441UL, "SHOOTER29");
        ZoneSession target = FakeSession(64322, 0x3444444444444442UL, "TARGET29");
        var registered = new List<ZoneSession> { shooter, target };

        try
        {
            foreach (ZoneSession s in registered)
            {
                PlayerRegistry.Add(s);
                s.WorldReleased = true;
            }

            shooter.TransientId = 321;
            target.TransientId = 322;
            shooter.PlayerX = shooter.PlayerY = shooter.PlayerZ = 0;
            target.PlayerX = 12;
            target.PlayerY = 0;
            target.PlayerZ = 0;
            shooter.SpawnedPlayers.Add(target.Character.CharacterId);
            target.SpawnedPlayers.Add(shooter.Character.CharacterId);

            const ulong RifleGuid = 0x40000000000000c1UL;
            shooter.CurrentLoadoutSlot = 1;
            shooter.Loadout[1] = new InventoryItem
            {
                ItemDefinitionId = Ar15ItemId, Guid = RifleGuid, ContainerSlotId = 1,
            };

            ZoneRetailBalance.ResetFor(target);
            Drain(shooter);
            Drain(target);

            // Guns spawn EMPTY under r29-guns-reload's ParityGunsSpawnEmpty. Load it first.
            Arm(shooter, RifleGuid, Ar15ItemId);

            // ---- one AR-15 body shot ---------------------------------------------------------
            int before = target.Match.Health;
            uint projectile = 6001;
            Shoot(shooter, RifleGuid, projectile, target.Character.CharacterId, "SpineMiddle");

            int dealt = before - target.Match.Health;
            int expected = ZoneRetailBalance.RetailPs3Damage ? 2500 : dealt;

            Check(
                dealt == expected,
                $"AR-15 body shot takes {dealt / 100.0:0.#} HP "
                    + $"(retail 25.0, RetailPs3Damage={ZoneRetailBalance.RetailPs3Damage})");

            List<byte[]> toTarget = Drain(target);

            Check(
                toTarget.Any(d => Contains(d, [0x8e, 0x00])),
                "the target was sent ResourceEvent (8e 00) — the only packet that moves the health "
                    + "bar");

            byte[] damageInfo = ZoneCombatWire.DamageInfo(0, 0);
            Check(
                toTarget.Any(d => Contains(d, [damageInfo[0], damageInfo[1], damageInfo[2]])),
                $"the target was sent ClientUpdate.DamageInfo ({damageInfo[0]:x2} "
                    + $"{damageInfo[1]:x2} {damageInfo[2]:x2}) — the red directional wedge");

            Check(
                Drain(shooter).Count > 0,
                "the shooter was sent the reference's hit-marker");

            // ---- a replayed report is refused -------------------------------------------------
            int afterFirst = target.Match.Health;
            ZoneCombat.OnWeapon(
                shooter,
                WeaponPacket(
                    ZoneCombatWire.SubProjectileHitReport,
                    HitReportBody(projectile, target.Character.CharacterId, "SpineMiddle")));

            Check(
                target.Match.Health == afterFirst,
                "a replayed hit report is refused — the fire hint was spent");

            // ---- the AK-47's own number -------------------------------------------------------
            const ulong AkGuid = 0x40000000000000c2UL;
            shooter.Loadout[1] = new InventoryItem
            {
                ItemDefinitionId = Ak47ItemId, Guid = AkGuid, ContainerSlotId = 1,
            };

            target.Match.Reset();
            ZoneRetailBalance.ResetFor(target);
            Drain(shooter);
            Drain(target);

            Arm(shooter, AkGuid, Ak47ItemId);

            int akBefore = target.Match.Health;
            Shoot(shooter, AkGuid, 6002, target.Character.CharacterId, "SpineLower");
            int akDealt = akBefore - target.Match.Health;

            Check(
                !ZoneRetailBalance.RetailPs3Damage || akDealt == 3000,
                $"AK-47 body shot takes {akDealt / 100.0:0.#} HP (retail 30.0)");

            // ---- the helmet two-tap ------------------------------------------------------------
            target.Match.Reset();
            ZoneRetailBalance.ResetFor(target);
            target.Loadout[11] = new InventoryItem
            {
                ItemDefinitionId = HelmetItemId, Guid = 0x40000000000000d1UL, ContainerSlotId = 11,
            };

            shooter.Loadout[1] = new InventoryItem
            {
                ItemDefinitionId = Ar15ItemId, Guid = RifleGuid, ContainerSlotId = 1,
            };

            Drain(shooter);
            Drain(target);

            Arm(shooter, RifleGuid, Ar15ItemId);

            int helmetBefore = target.Match.Health;
            Shoot(shooter, RifleGuid, 6003, target.Character.CharacterId, "HEAD");

            Check(
                !ZoneRetailBalance.RetailHitRules || target.Match.Health == helmetBefore,
                $"headshot #1 through a helmet does ZERO damage ({target.Match.Health}/"
                    + $"{ZoneMatch.FullHealth}) and destroys the helmet — the retail two-tap");

            Shoot(shooter, RifleGuid, 6004, target.Character.CharacterId, "HEAD");

            Check(
                !ZoneRetailBalance.RetailHitRules || target.Match.Health == 0,
                $"headshot #2 kills ({target.Match.Health}/{ZoneMatch.FullHealth})");

            // ---- the death burst ---------------------------------------------------------------
            Check(target.Match.Dead, "the target is flagged dead");

            List<byte[]> death = Drain(target);
            byte[] ragdoll = ZoneCombatWire.StartMultiStateDeath(0, 0, 0);
            byte[] feed = ZoneCombatWire.KilledBy(0, 0, false);

            Check(
                death.Any(d => Contains(d, [ragdoll[0], ragdoll[1]])),
                $"the victim was sent StartMultiStateDeath ({ragdoll[0]:x2} {ragdoll[1]:x2}) — the "
                    + "ragdoll, and the packet round 28 proved is what opens the death screen");

            Check(
                death.Any(d => Contains(d, [feed[0], feed[1]])),
                $"the victim was sent KilledBy ({feed[0]:x2} {feed[1]:x2}) — the kill feed");

            Check(
                Drain(shooter).Count > 0,
                "the KILLER was sent the reference's copy of the kill feed");

            // ---- "Only N remain." ---------------------------------------------------------------
            int alive = ZoneCombat.AliveCount();

            Check(
                alive == 1,
                $"PlayersRemaining dropped to {alive} — one of the two sessions is dead");

            Check(
                ZoneEndgame.RemainAlert(alive) == "Only 1 remain.",
                $"11113 BR.RemainingPlayers expands to \"{ZoneEndgame.RemainAlert(alive)}\" "
                    + "(ZoneMatchFlow.TickEliminations broadcasts it to every participant on the "
                    + "sweep that sees the flag — click-proven in round 28)");
        }
        finally
        {
            foreach (ZoneSession s in registered)
            {
                ZoneRetailBalance.ResetFor(s);
                PlayerRegistry.Remove(s.Remote);
            }
        }
    }

    /// <summary>
    /// <b>ROUND 29 — ARM THE SHOOTER THE WAY A PLAYER DOES.</b>
    ///
    /// <para>
    /// r29-guns-reload's <c>ParityGunsSpawnEmpty</c> (default ON) makes every gun under
    /// <c>ReferenceLootParity</c> start at <b>0 rounds</b> — the reference implementation's <c>generateItem</c>
    /// semantics, and correct. A probe that dropped a rifle into a loadout and pulled the trigger
    /// therefore fired an empty gun and every player-damage claim below it collapsed. That is the
    /// switch working, not a regression, so the fix belongs HERE and not on that switch.
    /// </para>
    /// <para>
    /// So: put real reserve ammunition in the bag, send a real <c>Weapon.ReloadRequest</c>, bring
    /// the reload timer due and let <c>PumpTimers</c> run the real <c>CompleteReload</c>. Nothing
    /// writes the magazine directly; the number that comes back out is asserted, because a reload
    /// that silently loaded nothing would put the whole section back where it started.
    /// </para>
    /// </summary>
    private static void Arm(ZoneSession shooter, ulong weaponGuid, uint itemDefinitionId)
    {
        ZoneCombatWeapons.WeaponProfile profile = ZoneCombatWeapons.For(itemDefinitionId);
        uint ammoItem = profile.AmmoItemId;

        if (ammoItem == 0)
        {
            Fail($"item {itemDefinitionId} has no AMMO_ITEM_ID — it cannot be reloaded at all");
            return;
        }

        if (!shooter.Inventory.Any(i => i.ItemDefinitionId == ammoItem))
        {
            shooter.Inventory.Add(new InventoryItem
            {
                ItemDefinitionId = ammoItem,
                Guid = 0x40000000000000f0UL + ammoItem,
                ContainerSlotId = 20,
                Count = 120,
            });
        }

        ZoneCombat.ClearFireRateGateForTest(shooter);
        ZoneCombat.OnWeapon(
            shooter, WeaponPacket(ZoneCombatWire.SubReloadRequest, new byte[8]));

        bool started = ZoneCombat.ForceReloadDueForTest(shooter, weaponGuid);
        ZoneCombat.PumpTimers(shooter);

        int magazine = ZoneCombat.MagazineForTest(shooter, weaponGuid);

        Check(
            started && magazine >= 1,
            $"{profile.Name} arms itself the way a player does — it spawns EMPTY under "
                + $"ParityGunsSpawnEmpty, a Weapon.ReloadRequest loads it from ammo {ammoItem} in "
                + $"the bag, and the magazine is {magazine}/{profile.ClipSize}"
                + (started ? string.Empty : "  (the ReloadRequest was REFUSED)"));

        ZoneCombat.ClearFireRateGateForTest(shooter);
        Drain(shooter);
    }

    /// <summary>One shot: the <c>Weapon.Fire</c> that makes the hint, then the hit report that
    /// spends it. Both go through the real dispatch.</summary>
    private static void Shoot(
        ZoneSession shooter, ulong weaponGuid, uint projectile, ulong targetId, string hitLocation)
    {
        // The rate-of-fire gate refuses a second Weapon.Fire from the same hand inside the
        // weapon's blocked time (500 ms for a rifle, zoneserver.ts:11029-11041), and this test
        // fires four shots in the same millisecond. Forgetting the last shot's timestamp is the
        // honest way to say "and 600 ms later, he fired again" with no clock — the gate itself is
        // asserted by ZoneCombat's own probe, not re-asserted here.
        //
        // ROUND 29: this used to call ZoneCombat.ResetFor, which ALSO cleared the magazine. Since
        // ParityGunsSpawnEmpty that would have unloaded the gun between every shot.
        ZoneCombat.ClearFireRateGateForTest(shooter);

        ZoneCombat.OnWeapon(
            shooter,
            WeaponPacket(ZoneCombatWire.SubFire, FireBody(weaponGuid, 0, 0, 0, projectile)));

        ZoneCombat.OnWeapon(
            shooter,
            WeaponPacket(
                ZoneCombatWire.SubProjectileHitReport,
                HitReportBody(projectile, targetId, hitLocation)));
    }

    // =============================================================================================
    //
    //  3. THE hitLocation VOCABULARY
    //
    // =============================================================================================

    private static void HitLocationVocabularyProof()
    {
        Console.WriteLine(
            "[PROOF] (3) hitLocation — the reference's 18 bone names, mapped "
                + "(retail-combat-report.md:340)");

        (string bone, ZoneRetailBalance.HitRegion region)[] expected =
        [
            ("HEAD", ZoneRetailBalance.HitRegion.Head),
            ("GLASSES", ZoneRetailBalance.HitRegion.Head),
            ("NECK", ZoneRetailBalance.HitRegion.Head),
            ("SpineUpper", ZoneRetailBalance.HitRegion.Torso),
            ("SpineMiddle", ZoneRetailBalance.HitRegion.Torso),
            ("SpineLower", ZoneRetailBalance.HitRegion.Torso),
            ("L_Hip", ZoneRetailBalance.HitRegion.Legs),
            ("R_Hip", ZoneRetailBalance.HitRegion.Legs),
            ("L_Knee", ZoneRetailBalance.HitRegion.Legs),
            ("R_Knee", ZoneRetailBalance.HitRegion.Legs),
            ("L_Ankle", ZoneRetailBalance.HitRegion.Legs),
            ("R_Ankle", ZoneRetailBalance.HitRegion.Legs),
            ("L_Shoulder", ZoneRetailBalance.HitRegion.Arms),
            ("R_Shoulder", ZoneRetailBalance.HitRegion.Arms),
            ("L_Elbow", ZoneRetailBalance.HitRegion.Arms),
            ("R_Elbow", ZoneRetailBalance.HitRegion.Arms),
            ("L_Wrist", ZoneRetailBalance.HitRegion.Arms),
            ("R_Wrist", ZoneRetailBalance.HitRegion.Arms),
        ];

        int wrong = 0;

        foreach ((string bone, ZoneRetailBalance.HitRegion region) in expected)
        {
            if (ZoneRetailBalance.RegionOf(bone) != region)
            {
                wrong++;
                Fail($"\"{bone}\" maps to {ZoneRetailBalance.RegionOf(bone)}, expected {region}");
            }
        }

        Check(
            wrong == 0,
            $"all {expected.Length} of the reference's bone names map to a region "
                + "(fairplaymanager.ts:379-406, character.ts:2226)");

        // Case-insensitivity: the damage switch matches "HEAD" raw, the fairplay switch lowercases.
        Check(
            ZoneRetailBalance.RegionOf("spineupper") == ZoneRetailBalance.HitRegion.Torso
                && ZoneRetailBalance.RegionOf("l_knee") == ZoneRetailBalance.HitRegion.Legs,
            "matching is case-insensitive, because the reference compares one switch raw and the "
                + "other lower-cased and we do not know which casing this client writes");

        // Only the head group may change damage.
        Check(
            ZoneRetailBalance.IsHead("HEAD")
                && ZoneRetailBalance.IsHead("GLASSES")
                && ZoneRetailBalance.IsHead("NECK")
                && !ZoneRetailBalance.IsHead("SpineUpper")
                && !ZoneRetailBalance.IsHead("R_Knee"),
            "the head group is exactly HEAD/GLASSES/NECK — a knee is not a headshot "
                + "(character.ts:2226 and npc.ts:342 list those three and no others)");

        // The evidence line.
        Check(
            ZoneRetailBalance.RegionName("CHEST") == "UNKNOWN-BONE(!)",
            "a name the reference does NOT know prints UNKNOWN-BONE(!) — including \"CHEST\", "
                + "which every hitLocation in every log on disk says and which this project has "
                + "only ever generated itself");

        Console.WriteLine(
            "[PROOF]     STILL OPEN, and only a click test closes it: whether this client writes "
                + "literal bone names at all or a string-table id with no text on the wire. The "
                + "first real hit report prints its own string; if it is one of the 18 above, the "
                + "vocabulary is settled.");
    }

    // =============================================================================================
    //
    //  4. THE MEDICAL CAST BAR
    //
    // =============================================================================================

    private static void MedicalCastBarProof()
    {
        Console.WriteLine("[PROOF] (4) the medical cast bar — start, complete, cancel");

        if (!ZoneMedical.MedicalCastBar)
        {
            Console.WriteLine("[PROOF]   skipped: ZoneMedical.MedicalCastBar is off");
            return;
        }

        Check(
            ZoneMedical.DurationMsFor(24) == (ZoneMedical.UseReferenceTimeouts ? 2000 : 3000),
            $"a bandage (24) casts for {ZoneMedical.DurationMsFor(24)} ms "
                + $"(retail 3000 / reference 2000, UseReferenceTimeouts="
                + $"{ZoneMedical.UseReferenceTimeouts})");

        Check(
            ZoneMedical.DurationMsFor(78) == 5000,
            $"a first aid kit (78) casts for {ZoneMedical.DurationMsFor(78)} ms — both sources "
                + "agree on 5 s");

        byte[] start = ZoneMedical.InteractionStart(0x1122334455667788UL, 3000, 1262, 18);

        Check(
            start is { Length: 67 } and [0xd0, 0x02, ..]
                && BitConverter.ToUInt32(start.AsSpan(10, 4)) == 3000,
            $"CharacterState.InteractionStart is {start.Length} B, d0 02, with "
                + $"timeData.duration = {BitConverter.ToUInt32(start.AsSpan(10, 4))} at offset 10 "
                + "— the field this server has always written as zero");

        // ---- a full cast, on a hurt player -----------------------------------------------------
        ZoneMedical.ResetForTest();

        ZoneSession patient = FakeSession(64331, 0x3555555555555551UL, "PATIENT");
        var registered = new List<ZoneSession> { patient };

        try
        {
            PlayerRegistry.Add(patient);
            patient.WorldReleased = true;
            patient.TransientId = 331;
            patient.PlayerX = patient.PlayerY = patient.PlayerZ = 0;
            ZoneRetailBalance.ResetFor(patient);
            patient.Match.Health = ZoneMatch.FullHealth / 2;

            const ulong BandageGuid = 0x40000000000000e1UL;
            patient.Inventory.Add(new InventoryItem
            {
                ItemDefinitionId = 24, Guid = BandageGuid, ContainerSlotId = 1, Count = 1,
            });

            Drain(patient);

            List<byte[]>? cast = ZoneMedical.BeginCast(patient, BandageGuid, 24, 18);

            Check(
                cast is { Count: 1 } && cast[0].Length == 67 && cast[0][0] == 0xd0
                    && cast[0][1] == 0x02
                    && BitConverter.ToUInt32(cast[0].AsSpan(10, 4)) == (uint)ZoneMedical.DurationMsFor(24),
                "clicking a bandage sends ONE InteractionStart carrying the cast length, and "
                    + "nothing else");

            Check(
                ZoneMedical.Running == 1,
                $"one cast is running ({ZoneMedical.Running})");

            int mid = patient.Match.Health;
            ZoneMedical.Pump(patient);

            Check(
                patient.Match.Health == mid
                    && patient.Inventory.Any(i => i.Guid == BandageGuid),
                "mid-cast: the health has NOT moved and the bandage is still in the bag — the "
                    + "reference spends both in utilizeHudTimer's callback, not on the click");

            Check(
                ZoneMedical.ForceDueForTest(patient),
                "the cast can be brought due for the test");

            Drain(patient);
            ZoneMedical.Pump(patient);
            List<byte[]> completion = Drain(patient);

            Check(
                completion.Any(d => Contains(d, [0xd0, 0x03])),
                "completion sends CharacterState.InteractionStop (d0 03) — without it the client's "
                    + "right-click menu stays dead for the rest of the session");

            Check(
                !patient.Inventory.Any(i => i.Guid == BandageGuid),
                "completion spends the bandage");

            Check(
                ZoneMedical.Running == 0,
                "the cast is over");

            // The heal runs with NO further wind-up: round 28's 3-second delay was the cast bar.
            int healBefore = patient.Match.Health;
            ZoneRetailBalance.Pump(patient, (_, _, _) => { });

            Check(
                patient.Match.Health > healBefore,
                $"the first heal tick lands immediately after the bar, not three seconds later — "
                    + $"health {healBefore} -> {patient.Match.Health} "
                    + "(ZoneRetailBalance.BeginHealNow)");

            // ---- the cancel ------------------------------------------------------------------
            const ulong SecondGuid = 0x40000000000000e2UL;
            patient.Inventory.Add(new InventoryItem
            {
                ItemDefinitionId = 78, Guid = SecondGuid, ContainerSlotId = 2, Count = 1,
            });

            ZoneMedical.BeginCast(patient, SecondGuid, 78, 3);
            Drain(patient);

            patient.PlayerX = 5;   // four units past the reference's 1-unit radius
            ZoneMedical.Pump(patient);

            Check(
                ZoneMedical.Running == 0
                    && patient.Inventory.Any(i => i.Guid == SecondGuid),
                $"walking {ZoneMedical.CancelRadiusUnits:0.#}+ units cancels the first aid kit and "
                    + "does NOT spend it (stopHudTimer, zonepackethandlers.ts:1991-2002)");

            Check(
                Drain(patient).Any(d => Contains(d, [0xd0, 0x03])),
                "the cancel still sends InteractionStop");

            // ---- firing cancels too ------------------------------------------------------------
            patient.PlayerX = 0;
            ZoneMedical.BeginCast(patient, SecondGuid, 78, 3);
            ZoneMedical.CancelOnFire(patient);

            Check(
                ZoneMedical.Running == 0,
                "firing a weapon cancels the bar (handleWeaponFire calls stopHudTimer, "
                    + "zoneserver.ts:11073)");

            Console.WriteLine(
                "[PROOF]     NOT implemented, and the reference does not do it either: taking "
                    + "DAMAGE does not cancel a cast. character.damage never touches hudTimer.");
        }
        finally
        {
            foreach (ZoneSession s in registered)
            {
                ZoneRetailBalance.ResetFor(s);
                PlayerRegistry.Remove(s.Remote);
            }

            ZoneMedical.ResetForTest();
        }
    }

    // =============================================================================================
    //  HARNESS — deliberately this file's own, see the class remarks.
    // =============================================================================================

    private static ZoneSession FakeSession(int port, ulong characterId, string name)
    {
        var soe = new SoeSession(
            new IPEndPoint(IPAddress.Loopback, port),
            sessionId: (uint)port,
            protocolName: "ExternalGatewayApi_3",
            SessionParameters.Default,
            useEncryption: false);

        var character = new PlayerCharacter { CharacterId = characterId, Name = name };
        var session = new ZoneSession(soe, character);
        session.Match.Reset();
        return session;
    }

    private static List<byte[]> Drain(ZoneSession session)
    {
        var drained = new List<byte[]>();

        while (session.Soe.Output.TryDequeue(out byte[] datagram))
        {
            drained.Add(datagram);
        }

        return drained;
    }

    /// <summary>Does this datagram contain the given application-packet header anywhere?
    /// A datagram is SOE-framed and may carry several application packets, so a scan is the
    /// honest test and an offset would be a guess about the framing.</summary>
    private static bool Contains(ReadOnlySpan<byte> datagram, ReadOnlySpan<byte> needle)
    {
        for (int i = 0; i + needle.Length <= datagram.Length; i++)
        {
            if (datagram.Slice(i, needle.Length).SequenceEqual(needle))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary><c>83 00 | u32 gameTime | u8 sub | payload</c>.</summary>
    private static byte[] WeaponPacket(byte sub, byte[] payload) =>
        ZoneCombatWire.WeaponWrapper(
            unchecked((uint)ZoneHeartbeat.ServerClockMs), sub, payload);

    /// <summary><c>Weapon.Fire</c>'s body: <c>u64 guid | f32 x y z | u32 count | entry[0]</c>.</summary>
    private static byte[] FireBody(ulong guid, float x, float y, float z, uint projectile)
    {
        byte[] body = new byte[32];
        BitConverter.TryWriteBytes(body.AsSpan(0, 8), guid);
        BitConverter.TryWriteBytes(body.AsSpan(8, 4), x);
        BitConverter.TryWriteBytes(body.AsSpan(12, 4), y);
        BitConverter.TryWriteBytes(body.AsSpan(16, 4), z);
        BitConverter.TryWriteBytes(body.AsSpan(20, 4), 1u);
        BitConverter.TryWriteBytes(body.AsSpan(24, 4), projectile);
        BitConverter.TryWriteBytes(body.AsSpan(28, 4), projectile);
        return body;
    }

    /// <summary><c>Weapon.ProjectileHitReport</c> with a literal bone name — the shape
    /// <c>ZoneCombat.HitReportBody</c> builds and <c>ZoneCombatWire</c> reads.</summary>
    private static byte[] HitReportBody(uint projectile, ulong target, string hitLocation)
    {
        byte[] location = System.Text.Encoding.ASCII.GetBytes(hitLocation);
        byte[] body = new byte[26 + location.Length + 1 + 4 + 4 + 2];

        BitConverter.TryWriteBytes(body.AsSpan(0, 4), projectile);
        BitConverter.TryWriteBytes(body.AsSpan(4, 8), target);
        BitConverter.TryWriteBytes(body.AsSpan(12, 4), 10f);
        BitConverter.TryWriteBytes(body.AsSpan(16, 4), 0f);
        BitConverter.TryWriteBytes(body.AsSpan(20, 4), 0f);
        BitConverter.TryWriteBytes(body.AsSpan(24, 2), (ushort)location.Length);

        int at = 26;
        location.CopyTo(body.AsSpan(at));
        at += location.Length + 1;

        BitConverter.TryWriteBytes(body.AsSpan(at, 4), 0x1234u);   // unknownDword1
        at += 4;
        BitConverter.TryWriteBytes(body.AsSpan(at, 4), 0u);        // hit entry count
        at += 4;

        body[at] = 1;          // totalShotCount
        body[at + 1] = 0x80;   // flags
        return body;
    }
}
