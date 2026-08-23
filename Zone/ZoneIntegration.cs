using LoginServer.Login;

namespace LoginServer.Zone;

/// <summary>
/// ROUND 21, INTEGRATION PASS. The one place the eight round-21 subsystems are joined to each
/// other.
///
/// <para>
/// Each of the eight agents shipped its wave into its own files and left a named seam for the
/// others — a settable delegate, a hook list, a replaceable interface — rather than calling into a
/// file it did not own. That was the right call for nine parallel worktrees and it is exactly why,
/// after the merge, the server booted with <c>parachute=FREEFALL</c>, <c>worldResetHooks=0</c>,
/// reloads drawing on a stub ammunition store and gas deaths producing no ragdoll: every seam was
/// present and every seam was empty.
/// </para>
/// <para>
/// <b>Everything that fills those seams lives here and nowhere else.</b> One <see cref="Wire"/>
/// call from <c>Program.cs</c>, above the boot self-checks, so
/// <c>ZoneMatchFlow.SelfCheck</c> reports the wiring rather than predicting it. Where a hook needed
/// something an owner's file did not expose, the addition to that file is minimal, additive, and
/// named in the integration report — the alternative, reimplementing another agent's logic here,
/// is how two servers end up disagreeing about the same state.
/// </para>
/// <para>
/// <b>Read the log, not this file, to know whether it worked.</b> <see cref="Wire"/> prints one
/// <c>[WIRE]</c> line per seam it fills, and every subsystem's own self-check then prints what it
/// sees. A seam that silently did not get filled is the failure mode this whole class exists to
/// make impossible.
/// </para>
/// </summary>
internal static class ZoneIntegration
{
    // =============================================================================================
    //  SWITCHES
    // =============================================================================================

    /// <summary>
    /// <b>MASTER REVERT.</b> False leaves every seam exactly as the merge left it — freefall drop,
    /// no world reset, combat's own inventory-backed ammunition store, no posture gate on a mounted
    /// player. The eight subsystems each keep their own switch; this one is the seam between them.
    /// </summary>
    internal static readonly bool Enabled = true;

    /// <summary>
    /// <b>DROP ALTITUDE — the one reconciled number in this pass.</b>
    ///
    /// <para>
    /// Two sources disagree and both are real:
    /// </para>
    /// <list type="bullet">
    /// <item><b>The TS 1087 track: ground + 700.</b> From the staging spawn that is y = 733.4, and
    /// it is the ONE drop altitude this project has watched a 1087 client accept — 2026-08-14,
    /// click-proven, chute and all. It is what <c>ZoneMatchFlow.DropHeight</c> defaults to.</item>
    /// <item><b>The capture: y = 1500.</b> the captured reference server had three remote players sitting at
    /// exactly y = 1500 and an airborne parachute one frame below them at y = 1499.67
    /// (<c>wave20260820/entities_layouts.md</c>, quoted by the vehicles report). That is the reference's drop
    /// plane, and it is more than twice as high.</item>
    /// </list>
    /// <para>
    /// <b>What ships is 700</b>, because a click-proven altitude beats an observed one when the
    /// thing being tested is whether the player survives the landing, and because 1500 was measured
    /// on the reference's terrain at the reference's drop position — we do not know the reference's ground height there, so we cannot
    /// say whether 1500 is "1,467 above the ground" or "1,000 above a plateau". Flip this to true
    /// to fly the capture's plane instead: the drop then goes to an ABSOLUTE y = 1500 rather than a
    /// relative +700, which is what the capture actually shows.
    /// </para>
    /// </summary>
    // Superseded at merge by ZoneMatchFlow.UseCaptureDropAltitude (see WireParachute).
    internal static bool UseCaptureDropAltitude => ZoneMatchFlow.UseCaptureDropAltitude;

    /// <summary>The capture's drop-plane altitude. Absolute, not relative — see
    /// <see cref="UseCaptureDropAltitude"/>.</summary>
    internal const float CaptureDropPlaneY = 1500f;

    /// <summary>
    /// False restores combat's own <c>SessionInventoryAmmoStore</c>. True routes reloads through
    /// the doors-loot agent's <c>ZoneInventoryActions</c>, which is the API that knows about
    /// containers and equipped stacks and which sends the client the ItemDelete /
    /// UpdateEquippedContainer packets that keep the inventory window truthful.
    /// </summary>
    internal static readonly bool UseInventoryAmmoStore = true;

    /// <summary>
    /// False stops the match end writing wins and kills to the account store. The store is written
    /// synchronously at match reset — see <see cref="RecordMatchResults"/> for why that is the
    /// right moment and not merely a convenient one.
    /// </summary>
    internal static readonly bool RecordAccountStats = true;

    // =============================================================================================
    //  THE WIRING
    // =============================================================================================

    private static bool wired;

    /// <summary>
    /// Fills every seam. Called once from <c>Program.cs</c>, ABOVE the boot self-checks and BELOW
    /// the <c>--dump-*</c> early returns: the dumps are byte-diffed against archived runs and their
    /// console output is part of the comparison, so nothing about integration belongs in one.
    /// </summary>
    public static void Wire()
    {
        if (wired)
        {
            return;
        }

        wired = true;

        if (!Enabled)
        {
            Console.WriteLine(
                "[WIRE] ⚠ ZoneIntegration.Enabled is FALSE — the eight round-21 subsystems are "
                    + "merged but NOT joined. Freefall drop, no world reset, no cross-subsystem "
                    + "ammunition. This is the master revert, not a fault.");
            return;
        }

        WireParachute();
        WireCombat();
        WireWorldReset();

        // ROUND 28 (r28-retail-spawn). One line: the retail spawn's boot banner, so a click-test
        // log says which spawn it was running (random air spawn vs the round-24 loot rail), what
        // the spawn area is, whether the water mask loaded, and whether the staging camp is doing
        // damage — before anybody has to read the code.
        ZoneRetailSpawn.Announce();

        Console.WriteLine("[WIRE] round-21 integration complete — see the self-checks below.");
    }

    // ---- 1. the drop ---------------------------------------------------------------------------

    private static void WireParachute()
    {
        ZoneMatchFlow.ParachuteDeployer = ZoneMount.DeployParachute;

        // MERGE NOTE (Fable, round 21): r21-retail-data made the drop altitude a derived constant
        // (ZoneMatchFlow.UseCaptureDropAltitude, default TRUE -> absolute y = 1500) once the
        // staging compound moved to the real Z2 airfield whose ground height IS known (the
        // objection above no longer holds). DropHeight is no longer settable; the revert lever is
        // ZoneMatchFlow.UseCaptureDropAltitude = false (TS track's relative +700).
        float dropY = ZoneMatchFlow.DropAltitudeFrom(ZoneMatch.StagingY);
        Console.WriteLine(
            "[WIRE] parachute: ZoneMatchFlow.ParachuteDeployer -> ZoneMount.DeployParachute "
                + $"(drop to y {dropY:0} from staging ground {ZoneMatch.StagingY:0}; capture's plane sat at "
                + $"{CaptureDropPlaneY:0}; switch ZoneMatchFlow.UseCaptureDropAltitude={ZoneMatchFlow.UseCaptureDropAltitude})");

        // The landing signal comes the other way, from ZoneMount's dismount path — one line in
        // ZoneMount.Dismount, because a delegate would have to be per-session. Fall damage is
        // suppressed from the drop until that dismount plus ZoneMatchFlow's landing grace, gated
        // in ZoneCombat's collision GATE 3. Both are named in the report.
    }

    // ---- 2. combat -----------------------------------------------------------------------------

    private static void WireCombat()
    {
        // Gas (and anything else that kills from outside the shooting loop) now goes through the
        // real death presentation: ragdoll, kill feed, PlayersRemaining. ZoneMatchFlow.MarkDead
        // sets MatchState.Dead itself and then delegates here; ZoneCombat.Kill sets the same flag
        // again, which is idempotent, and the flow tick still owns the elimination announcement
        // because it watches that flag's rising edge rather than subscribing to anything.
        //
        // NOTE the direction. ZoneCombat.OnPlayerDied is an EVENT combat RAISES; CombatKill is a
        // delegate the match CALLS. Assigning one to the other would compile in neither direction
        // and would be the wrong shape if it did — nothing subscribes to OnPlayerDied here, on
        // purpose: subscribing would re-enter the same path a bullet death already runs.
        ZoneMatchFlow.CombatKill = static (victim, cause) =>
            ZoneCombat.KillFromWorld(victim, killer: null, cause);

        // ROUND 28 — the death SCREEN's data, and the one place the paragraph above needs
        // amending.
        //
        // "Nothing subscribes to OnPlayerDied here, on purpose" was right about re-entrancy and is
        // still right: ZoneEndgame.OnPlayerDied kills nobody, despawns nobody and calls back into
        // no subsystem. All it does is remember WHY this player died — the fact only the caller of
        // the kill knows — and push cf 04 GameMode.DeathInfo to the victim.
        //
        // It has to be HERE, on the event, and not on the match's own 1 Hz elimination sweep,
        // because of what the client does with it. ZoneEndgame.WhatOpensTheDeathScreen has the two
        // decompiles: the death screen is opened by the CLIENT's own character-death path
        // (FUN_1406dbb2b), i.e. by the StartMultiStateDeath / KilledBy packets ZoneCombat.Kill has
        // just sent. cf 04 does not open it — it fills it in, and UIRoot reads the match-result
        // tables when the window OPENS. Riding the event puts cf 04 in the same burst, directly
        // behind the two packets that opened the screen; riding the sweep would put it up to a
        // second later, behind a window that has already drawn its blanks.
        //
        // ZoneMatchFlow.TickEliminations calls the same idempotent entry point as a safety net for
        // a death that never went through combat at all.
        ZoneCombat.OnPlayerDied += ZoneEndgame.OnPlayerDied;

        if (UseInventoryAmmoStore)
        {
            ZoneCombat.Ammo = new InventoryActionsAmmoStore();
        }

        Console.WriteLine(
            "[WIRE] combat: ZoneMatchFlow.CombatKill -> ZoneCombat.KillFromWorld (gas deaths get "
                + "the ragdoll + kill feed); ZoneCombat.OnPlayerDied -> ZoneEndgame.OnPlayerDied "
                + "(cf 04 DeathInfo rides the same burst as the death packets that open the "
                + "client's death screen); fall damage gated on ZoneMatchFlow."
                + "IsFallDamageSuppressed in ZoneCombat's collision GATE 3; ammunition store = "
                + (UseInventoryAmmoStore
                    ? "ZoneInventoryActions (real inventory, all-or-nothing, sends the client its "
                        + "ItemDelete + UpdateEquippedContainer)"
                    : "combat's own SessionInventoryAmmoStore"));
    }

    /// <summary>
    /// Combat's reload ammunition, taken from the doors-loot agent's inventory API instead of
    /// combat's own stub.
    ///
    /// <para>
    /// The two contracts differ in one place and it matters: <c>IAmmoStore.Take</c> is "consume up
    /// to <c>wanted</c> and tell me how many you got", while <c>TryConsumeAmmo</c> is
    /// ALL-OR-NOTHING by design — its own documentation says a false must be read as "the reload
    /// does not happen", never as "reload anyway". This adapter reconciles them the only honest
    /// way: ask how much there is, then demand exactly that much. It never asks for more than it
    /// has been told exists, so the all-or-nothing path only ever fails on a genuine race, and a
    /// failure returns 0 rather than a partial magazine.
    /// </para>
    /// </summary>
    private sealed class InventoryActionsAmmoStore : ZoneCombat.IAmmoStore
    {
        public int Count(ZoneSession session, uint ammoItemDefinitionId) =>
            ZoneInventoryActions.AmmoCount(session, ammoItemDefinitionId);

        public int Take(
            ZoneSession session, uint ammoItemDefinitionId, int wanted, out List<byte[]> packets)
        {
            packets = [];

            if (wanted < 1)
            {
                return 0;
            }

            int available = ZoneInventoryActions.AmmoCount(session, ammoItemDefinitionId);
            int take = Math.Min(available, wanted);

            if (take < 1)
            {
                return 0;
            }

            if (!ZoneInventoryActions.TryConsumeAmmo(session, ammoItemDefinitionId, take, out packets))
            {
                Console.WriteLine(
                    $"[WIRE] ⚠ {session.Remote} ammo {ammoItemDefinitionId}: AmmoCount said "
                        + $"{available} but TryConsumeAmmo({take}) refused — reload denied. Two "
                        + "readers of one inventory have disagreed; this line is the only place "
                        + "that shows it.");

                packets = [];
                return 0;
            }

            return take;
        }
    }

    // ---- 3. the world reset --------------------------------------------------------------------

    private static void WireWorldReset()
    {
        // Order is deliberate. Vehicles first, because it DISMOUNTS everybody and a rider left
        // seated in a car that has just been un-spawned is the one state no other hook can repair.
        // Accounts last, because it reads the match result and combat's kill counts, and combat's
        // per-session reset is what clears those.
        ZoneMatchFlow.WorldResetHooks.Add(("vehicles", ResetVehicles));
        ZoneMatchFlow.WorldResetHooks.Add(("doors", ZoneDoors.ResetAll));
        ZoneMatchFlow.WorldResetHooks.Add(("loot", ResetLoot));
        ZoneMatchFlow.WorldResetHooks.Add(("accounts", RecordMatchResults));
        ZoneMatchFlow.WorldResetHooks.Add(("combat", ResetCombat));

        Console.WriteLine(
            "[WIRE] world reset: 5 hook(s) — vehicles, doors, loot, accounts, combat. Match 2 is "
                + "no longer played on match 1's opened doors, emptied loot spawns and abandoned "
                + "cars.");
    }

    /// <summary>
    /// Un-claims the boot-built loot, deletes everything that was dropped at runtime, and makes
    /// both facts true on every client that can see them.
    ///
    /// <para>
    /// Two different wire actions, and mixing them up would be invisible. A RUNTIME-dropped item no
    /// longer exists, so its viewers get a removal. A boot-built item still exists and has simply
    /// come back, so its viewers get nothing at all — instead its id is dropped from their
    /// <c>SpawnedEntities</c> set, and the world streamer re-sends it, at its own pace, when they
    /// are next in range. Sending a removal for one of those would delete a thing that is still
    /// there.
    /// </para>
    /// </summary>
    private static void ResetLoot()
    {
        (int unclaimed, List<ulong> removed) = ZoneWorldObjects.ResetLoot();

        var removedSet = new HashSet<ulong>(removed);
        int despawns = 0;

        foreach (ZoneSession viewer in PlayerRegistry.Sessions)
        {
            foreach (ulong id in removed)
            {
                if (viewer.SpawnedEntities.Remove(id))
                {
                    ZonePacketHandler.PushTo(viewer, [ZoneInteraction.Remove(id)]);
                    despawns++;
                }
            }

            // The re-stream half. Anything the player was holding a spawned id for that is NOT in
            // the removed set and is loot has either come back or never went away; forgetting it
            // costs one lightweight packet the next time they are near it and guarantees a
            // re-claimed item is on their screen again.
            viewer.SpawnedEntities.RemoveWhere(
                id => !removedSet.Contains(id)
                    && ZoneWorldObjects.TryGet(id, out WorldEntity entity)
                    && entity.Kind == WorldEntityKind.Loot);
        }

        Console.WriteLine(
            $"[LOOT] match reset: {unclaimed} looted spawn(s) restocked, {removed.Count} "
                + $"runtime-dropped item(s) deleted, {despawns} despawn packet(s) sent");
    }

    /// <summary>
    /// Empties every seat, deletes every vehicle that was created at runtime (parachutes and
    /// <c>/spawncar</c> cars), and forgets every adopted placed vehicle so the next player to touch
    /// one gets it back at its table position with a full tank, an empty cabin and the engine off.
    ///
    /// <para>
    /// <b>The two hardcoded spawn-area cars are a known partial.</b> They are not in
    /// <c>ZoneWorldObjects</c> — they come from <c>ZoneVehicles.SpawnAreaBurst</c>, which only runs
    /// at world release — so removing them from a client's spawned set would not bring them back.
    /// Their SERVER state resets (seats, engine, fuel); a client that watched one get driven across
    /// the map still sees it there until it reconnects. Named in the report as an open risk.
    /// </para>
    /// </summary>
    private static void ResetVehicles()
    {
        int dismounted = 0;

        foreach (ZoneSession session in PlayerRegistry.Sessions)
        {
            if (session.MountedVehicle == 0)
            {
                continue;
            }

            List<byte[]> packets = ZoneMount.Dismount(session);

            if (packets.Count > 0)
            {
                ZonePacketHandler.PushTo(session, packets);
                dismounted++;
            }
        }

        int deleted = 0;
        int forgotten = 0;

        foreach (VehicleInstance vehicle in ZoneVehicleRegistry.All())
        {
            ulong id = vehicle.CharacterId;
            ZoneVehicleRegistry.Remove(id);

            bool placed = ZoneWorldObjects.TryGet(id, out WorldEntity entity)
                && entity.Kind == WorldEntityKind.Vehicle;

            foreach (ZoneSession viewer in PlayerRegistry.Sessions)
            {
                if (!viewer.SpawnedEntities.Remove(id))
                {
                    continue;
                }

                // Runtime vehicle: gone for good, so everybody is told. Placed vehicle: it is about
                // to be re-streamed at its table position, and the removal is what makes the client
                // forget where it was last driven to.
                ZonePacketHandler.PushTo(viewer, [ZoneInteraction.Remove(id)]);
            }

            if (placed)
            {
                forgotten++;
            }
            else
            {
                deleted++;
            }
        }

        Console.WriteLine(
            $"[VEHICLE] match reset: {dismounted} rider(s) dismounted, {deleted} runtime vehicle(s) "
                + $"deleted (parachutes, /spawncar), {forgotten} placed car(s) forgotten and due to "
                + "re-stream at their table positions");
    }

    /// <summary>
    /// Clears every session's magazines, fire hints and collision accumulator.
    ///
    /// <para>
    /// Health is NOT set here: <c>MatchState.Reset</c> restores it to full a few lines later in
    /// <c>ZoneMatchFlow.RunReset</c>, and two subsystems writing one field is how the number ends
    /// up depending on hook order. What this DOES do is push the client the resource event for that
    /// value, because the reset never re-sends the health bar and a player who died in match 1
    /// would otherwise start match 2 looking at an empty one.
    /// </para>
    /// </summary>
    private static void ResetCombat()
    {
        int reset = 0;

        foreach (ZoneSession session in PlayerRegistry.Sessions)
        {
            ZoneCombat.ResetFor(session);
            reset++;

            if (!session.WorldReleased || !ZoneCombat.SendResourceEvents)
            {
                continue;
            }

            ZonePacketHandler.PushTo(
                session,
                [
                    ZoneCombatWire.ResourceEventUpdate(
                        unchecked((uint)ZoneHeartbeat.ServerClockMs),
                        session.Character.CharacterId,
                        ZoneCombatWire.ResourceHealth,
                        ZoneCombatWire.ResourceHealth,
                        ZoneMatch.FullHealth),
                ]);
        }

        Console.WriteLine($"[COMBAT] match reset: {reset} session(s) cleared, health bars refilled");
    }

    /// <summary>
    /// Writes the match into the account store: matches played, kills, and the win.
    ///
    /// <para>
    /// <b>Why at reset and not at the win banner.</b> The store persists synchronously on every
    /// write (the accounts report's own argument: "match end is exactly when a server gets
    /// restarted"), and the reset runs BEFORE <c>SharedMatch.WinnerName</c> is cleared and BEFORE
    /// <c>MatchState.Reset</c> wipes the per-player flags — so it is the last moment at which the
    /// whole result is still readable, and the first moment at which it is certainly final. Reading
    /// it at <c>EndMatch</c> instead would miss anyone eliminated during the 15-second hold.
    /// </para>
    /// <para>
    /// <b>ROUND 31 — the two gaps this paragraph used to describe are closed.</b> It used to read:
    /// "Damage dealt is written as 0 … Placement is 1 for the winner and 0 (unknown) for everyone
    /// else — the flow does not rank the fallen, and the elimination order is not recorded
    /// anywhere." Both are now recorded, and neither is recorded here:
    /// </para>
    /// <list type="bullet">
    /// <item><description><b>Placement</b> comes from <c>Account.MatchLedger</c>, which is fed one
    /// call per player from <c>ZoneMatchFlow.TickEliminations</c> — the single place in the
    /// server where the <c>false → true</c> edge of <c>MatchState.Dead</c> is seen exactly once.
    /// It is <c>aliveAfterThisDeath + 1</c>, the same quantity the client's own death screen draws
    /// as "#N" (<c>ZoneEndgame.SendDeathInfoOnce</c> sends <c>rank0 = AliveParticipants()</c>), so
    /// the number on the website can never disagree with the number the player saw.</description></item>
    /// <item><description><b>Damage</b> comes from <c>ZoneCombat.DamageToPlayersBy</c>, accumulated
    /// inside <c>ApplyDamage</c> past every gate and clamped to the health the victim actually
    /// lost — not the <c>DamageDealt</c> diagnostic, which counts absorbed, suppressed and overkill
    /// damage.</description></item>
    /// </list>
    /// <para>
    /// This method now does three things: top the ledger up with the survivors' final numbers,
    /// write every row to <see cref="AccountStore"/> as before (nothing about the local account
    /// files changes), and hand the whole match to <c>Account.ResultQueue</c> for the website.
    /// </para>
    /// </summary>
    private static void RecordMatchResults()
    {
        if (!RecordAccountStats)
        {
            return;
        }

        string? winner = SharedMatch.WinnerName;

        // 1. Anybody still standing has never been through the elimination sweep, so their kills
        //    and damage have never reached the ledger. Top them up before it is closed.
        foreach (ZoneSession session in PlayerRegistry.Sessions)
        {
            if (session.WorldReleased && session.Match.InMatch)
            {
                Account.MatchAccounting.NoteAlive(session);
            }
        }

        // 2. Close it. Survivors get their placements, the winner gets 1, and the rows come back
        //    best-first.
        List<Account.MatchLedger.Row> rows = Account.MatchLedger.Finish(winner);

        // 3. The local account files, exactly as before — same call, same store, now with the two
        //    numbers filled in. A row whose character is not in the store (a bot) is a silent
        //    no-op inside RecordMatchResult, which is why there is no filter here.
        int recorded = 0;

        foreach (Account.MatchLedger.Row row in rows)
        {
            AccountStore.RecordMatchResult(
                row.CharacterId,
                row.Kills,
                row.Won,
                placement: Account.MatchLedger.RealResults ? row.Placement : (row.Won ? 1 : 0),
                deaths: row.Won ? 0 : 1,
                damage: Account.MatchLedger.RealResults ? row.Damage : 0);

            recorded++;
        }

        // 4. The website. Queued to disk and retried; a web outage costs nothing here.
        if (Account.MatchLedger.ContractBody(rows, DateTime.UtcNow) is { } body)
        {
            Account.ResultQueue.EnqueueMatchResults(Account.MatchLedger.MatchId, body);
        }
        else if (Account.AccountTicket.WebConfigured)
        {
            Console.WriteLine(
                "[ACCOUNT] match not sent to the website: not one of its players logged in with an "
                    + "lp2 ticket, so there is no account id to file the result under.");
        }

        Console.WriteLine(
            $"[ACCOUNT] match reset: {recorded} result(s) persisted (winner "
                + $"{winner ?? "(nobody)"}) — "
                + (rows.Count == 0
                    ? "no ledger rows"
                    : string.Join(", ", rows.Take(8).Select(
                        r => $"#{r.Placement} {r.CharacterName} {r.Kills}k/{r.Damage}dmg/"
                            + $"{r.SurvivedSeconds}s"))));

        Account.MatchLedger.Clear();
    }
}
