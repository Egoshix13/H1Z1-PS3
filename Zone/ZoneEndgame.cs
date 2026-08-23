using System.Text;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// <b>ROUND 28 — the retail END of a KOTK match: the death screen, the victory slides, the
/// "Only N remain." alerts and the client-side logout that closes the loop.</b>
///
/// <para>
/// Everything in this file is driven by three client functions that were decompiled on 2026-08-22
/// and are quoted verbatim in the members below:
/// </para>
/// <list type="bullet">
/// <item><c>FUN_14048e3d0</c> — the <c>cf 04</c> DESERIALISER. Eight reads, in this order:
/// <c>u8</c> opcode, <c>s16</c> sub, <c>u32</c> rank (→ +0x18), <c>u8</c> draw (→ +0x1c),
/// <c>String32</c> killer (→ +0x20, via <c>FUN_140468340</c>), <c>u32</c> killerHealth (→ +0x38),
/// <c>u32</c> attackerEntityId (→ +0x3c), <c>u32</c> cause (→ +0x40). Nothing else. That settles
/// the shape our <see cref="ZoneMatchFlow.DeathInfo(uint, bool, string, uint, uint, DeathCause)"/>
/// writer had guessed correctly since round 21.</item>
/// <item><c>FUN_140496980</c> — the <c>cf 04</c> HANDLER. Its very first act after the
/// exact-consume gate is <c>DAT_142b09588 = rank + 1</c>, i.e. <b>the wire rank is 0-BASED and the
/// client adds one before it draws "You placed #N"</b>. Its cause switch is reproduced field for
/// field in <see cref="DeathCause"/> — every case that is not in that enum lands on
/// <c>UI.Results.Rank.Environment</c>.</item>
/// <item><c>FUN_1406dbb2b</c> — one of the two raisers of <c>EVENT_SHOW_DEATH_SCREEN</c>, and the
/// answer to the round-27 open question. See <see cref="WhatOpensTheDeathScreen"/>.</item>
/// </list>
///
/// <para>
/// <b>File ownership.</b> This file is r28-retail-endgame's. The endgame regions of
/// <c>ZoneMatchFlow.cs</c> (elimination, <see cref="ZoneMatchFlow.EndMatch"/>, the Ended hold and
/// the packet writers) call into it; nothing else does. The <see cref="DeathCause"/> enum lives
/// HERE and not in <c>ZoneCombat.cs</c> so that the gas agent and the combat agent can both name a
/// cause without either of them owning the table.
/// </para>
/// </summary>
internal static class ZoneEndgame
{
    // =============================================================================================
    //  SWITCHES
    // =============================================================================================

    /// <summary>
    /// <b>True (default): <c>cf 18 ShowVictoryScreen</c> goes to the WINNER and to nobody
    /// else.</b>
    ///
    /// <para>
    /// Round 21 sent it to every session in the world — arg 1 to the winner, arg 0 to everyone
    /// else — on the theory that the u32 was a placement. It is not: <c>FUN_1404971e0</c> reads the
    /// u32 and passes it straight through as the payload of <c>EVENT_SHOW_VICTORY_SCREEN</c>, and
    /// <c>UIRoot.handleMatchVictory</c> never reads it. What it DOES do is play
    /// <c>UI_KOTK_VICTORY</c>, tear the HUD down (<c>hideHudForMatchEnd</c>, 14 widgets) and open
    /// <c>DEATH_VICTORY_ANIMATION_WINDOW</c> — the chicken-dinner animation. Sending that to the
    /// losers plays the winner's animation on the screen of somebody who came 27th.
    /// </para>
    /// <para>
    /// False restores the round-21 broadcast exactly (arg 1 / arg 0), which is the revert if a
    /// click-test ever shows the losers need it for something.
    /// </para>
    /// </summary>
    internal static readonly bool VictoryToWinnerOnly = true;

    /// <summary>
    /// <b>OFF by default, and this is the one thing in this wave that must be clicked before it
    /// ships.</b>
    ///
    /// <para>
    /// True: at the end of the <see cref="ZoneMatchFlow.EndedHoldSeconds"/> hold every participant
    /// is sent <c>cf 1b</c>. <c>FUN_140497330</c> (decompiled this round, output
    /// <c>out\wave20260822-r28\retail-endgame\decomp_140497330_cf1b.txt</c>) reads the <c>u8</c>
    /// opcode and the <c>s16</c> sub, checks <c>end - cursor &lt; 1</c> — so the packet is
    /// <b>3 bytes, header only</b> — and fires <c>EVENT_LEAVE_MATCH</c> with a null payload.
    /// <c>UIRoot.handleEventEndMatch</c> answers it with
    /// <c>cleanUpMatchData(); closeAllWindows(); UIBindingSystem.Logout()</c>: <b>the client logs
    /// itself out to the title screen and reconnects to the login server.</b> That is retail's
    /// "back to menu", and it is one packet.
    /// </para>
    /// <para>
    /// It is off because the packet is proven and the PATH is not. Nobody has ever watched this
    /// server's login side take a re-login from a client that logged itself out mid-session: the
    /// account row, the character row and the SOE session all have to survive it. The click-test
    /// checklist is in the round-28 report; until somebody runs it, the in-place re-lobby stays.
    /// </para>
    /// </summary>
    internal static readonly bool LeaveMatchOnEnd = false;

    /// <summary>
    /// <b>True (default): the match's own sentences are the 2017 client's locale text, not
    /// ours.</b>
    ///
    /// <para>
    /// <c>ClientUpdate.TextAlert 11 31 00</c> carries a <b>STRING</b>, not a locale id (see
    /// <see cref="ZoneMatchFlow.TextAlert"/>) — the client renders whatever bytes arrive — so the
    /// slot expansion has to happen here. These three are the retail wordings, resolved from
    /// <c>en_us_data.dat</c> by the round-28 research pass (<c>docs\retail-ps3\03-client-match-flow.md</c> §2):
    /// </para>
    /// <list type="bullet">
    /// <item>11124 <c>BR.AnnounceWinner</c> — "[*slot0*] has won the match!" → <see cref="WinnerAlert"/></item>
    /// <item>11113 <c>BR.RemainingPlayers</c> — "Only #count([*slot0*]) remain." → <see cref="RemainAlert"/></item>
    /// <item>11118 <c>BR.Proceed</c> — "Proceed to the safe area marked on your map." → <see cref="ProceedAlert"/></item>
    /// </list>
    /// <para>
    /// False restores round 21's invented sentences ("&lt;name&gt; wins!", "You have been
    /// eliminated.", and no proceed line). "Game already started." and "Match is full." are NOT
    /// affected by this switch either way: those two are <b>capture-proven strings</b> the reference implementation's
    /// live server sent on this exact opcode, and a capture beats a locale guess.
    /// </para>
    /// </summary>
    internal static readonly bool LocaleTextAlerts = true;

    /// <summary>
    /// <b>True (default): a kill by another player carries that player's character id, truncated
    /// to 32 bits, in <c>cf 04</c>'s <c>attackerEntityId</c>.</b> UNPROVEN, and cheap to revert.
    ///
    /// <para>
    /// The client uses the field as a key into its own entity hash table —
    /// <c>DAT_142b06ec0 + 0x1c8 + (id &amp; 0x3ff) * 8</c>, walking the <c>+0x268</c> chain and
    /// comparing <c>*(u32 *)(entity + 0x260)</c> — and on a hit sets <c>GameMode.KillerItem</c> to
    /// that entity's display name (<c>FUN_140b36340</c>) and <c>GameMode.KillerItemIcon</c> to
    /// <c>entity + 0x28</c>. That table is keyed by a <b>32-bit runtime entity id</b>, and this
    /// server's characters are 64-bit guids, so the low dword may well miss. <b>A miss is
    /// harmless</b>: the loop simply runs off the end of the bucket and the two observables keep
    /// their previous values — the exact-consume gate has already passed, and "KILLED BY &lt;name&gt;"
    /// comes from the String32 beside it, not from this field.
    /// </para>
    /// <para>
    /// False sends 0 for every death. Note that 0 is not neutral for two causes: with
    /// <c>attackerEntityId == 0</c> the handler writes <c>KillerItem = "explosion"</c> for cause
    /// <see cref="DeathCause.Explosion"/> and <c>"vehicle"</c> for <see cref="DeathCause.Vehicle"/>,
    /// which is exactly what those two want — so those two always send 0 regardless of this
    /// switch.
    /// </para>
    /// </summary>
    internal static readonly bool AttackerEntityIdFromKiller = true;

    /// <summary>
    /// The cause code a plain player kill (bullet, melee) travels under: <b>0x4d
    /// GameModeKillCondition</b>, whose <c>UI.Results.Rank.*</c> sentence is locale 13183
    /// <b>"You have died!"</b>.
    ///
    /// <para>
    /// <b>Why not a "player weapon" code: there is not one.</b> <c>FUN_140496980</c>'s switch was
    /// decompiled in full this round and has exactly eleven cases — 0x11, 0x3e, 0x42, 0x43, 0x48,
    /// 0x49, 0x4a, 0x4b, 0x4c, 0x4d, 0x52 — plus a default that resolves
    /// <c>UI.Results.Rank.Environment</c> (12603, "You died from the environment."). The results
    /// TABLE has rows named "Player Weapon" and "Player Vehicle" (12524/12525), so retail's own
    /// enum is wider than this switch; whatever value it used for a gunshot therefore fell through
    /// to Environment on THIS build. 0x4d is the only case that produces a sentence a shot player
    /// would accept, so it is what we send, and it is a named constant so that a future capture of
    /// a real gunshot death can replace it with one line.
    /// </para>
    /// </summary>
    internal const DeathCause PlayerKillCause = DeathCause.GameModeKillCondition;

    // =============================================================================================
    //  WHAT ACTUALLY OPENS THE DEATH SCREEN  (the round-27 open question, settled)
    // =============================================================================================

    /// <summary>
    /// <b>ANSWER: not <c>cf 04</c>. The client opens its own death screen when the LOCAL
    /// CHARACTER dies; <c>cf 04</c> only fills the boxes in.</b>
    ///
    /// <para>
    /// Both raisers of <c>EVENT_SHOW_DEATH_SCREEN</c> named by the dispatch table
    /// (<c>FUN_140c7b2f0</c>) were decompiled on 2026-08-22 and neither is in the <c>0xcf</c>
    /// family:
    /// </para>
    /// <list type="number">
    /// <item><b><c>FUN_140c20b90</c></b> (<c>decomp_140c20b90.txt</c>) is a state-machine setter:
    /// it releases the old state object at <c>this + 0x1b8</c>, stores the new one, and — only when
    /// the new state is the singleton <c>DAT_143c14e88</c> — raises
    /// <c>EVENT_SHOW_DEATH_SCREEN</c>. No packet parsing anywhere in it.</item>
    /// <item><b><c>FUN_1406dbb2b</c></b> (<c>decomp_1406dbb2b.txt</c>) is the local player's death
    /// routine. It fires the script hook <c>FUN_140cfda10(…, "OnPlayerDeath", 0, 0)</c>, pushes a
    /// state-6 record into the client's own array, and chooses between two UI events on
    /// <c>*(int *)(DAT_142b06f18 + 0x9c58)</c>: <b>0 → <c>EVENT_SHOW_DEATH_SCREEN</c></b>,
    /// non-zero → <c>EVENT_GROUP_MEMBER_DEATH</c>. Again: no packet parsing.</item>
    /// </list>
    /// <para>
    /// <b>Bonus, and it retires a second UNKNOWN.</b> <c>0x9c58</c> is the same offset the
    /// <c>cf 18</c> handler gates on (<c>FUN_1404971e0</c>: <c>if (*(int *)(DAT_142b06f18 + 0x9c58)
    /// == 0)</c>, decompiled this round). One field, two consumers, and in <c>FUN_1406dbb2b</c> its
    /// non-zero branch is literally <c>EVENT_GROUP_MEMBER_DEATH</c> — so
    /// <b><c>pcData + 0x9c58</c> is "this player is in a group"</b>, and it is 0 in solos. The
    /// round-27 note "unknown flag, INFERRED not already on a results screen" can be closed:
    /// <c>cf 18</c> is gated on NOT being in a team, which is why the solo victory screen works and
    /// why <c>cf 1a</c> exists for the team case.
    /// </para>
    /// <para>
    /// <b>What this means for the server, and it is the whole reason the order below is
    /// load-bearing:</b> the packets that make the client's local character die —
    /// <c>Character.StartMultiStateDeath</c> and <c>Character.KilledBy</c>, which
    /// <see cref="ZoneCombat"/> has sent since round 21 — are what opens the screen. <c>cf 04</c>
    /// must therefore ride in the SAME burst, immediately behind them, so that
    /// <c>UIRoot.handleOpenWidget</c>'s <c>updateMatchResults()</c> reads a populated
    /// <c>MatchResult</c> / <c>GameModeInfo</c> table rather than an empty one. That is exactly
    /// where <see cref="OnPlayerDied"/> hangs: on <c>ZoneCombat.OnPlayerDied</c>, which fires on
    /// the last line of <c>ZoneCombat.Kill</c> — after both death packets, in the same tick.
    /// </para>
    /// </summary>
    internal const string WhatOpensTheDeathScreen =
        "the client's own character-death path (FUN_1406dbb2b), not cf 04; order is "
            + "StartMultiStateDeath -> KilledBy -> cf 04 -> cf 09";

    // =============================================================================================
    //  PER-DEATH RECORD
    // =============================================================================================

    /// <summary>What we know about one player's death, captured at the moment it happened.</summary>
    private sealed record Death(DeathCause Cause, string KillerName, uint KillerHealth, uint AttackerEntityId);

    /// <summary>
    /// Deaths this match, and the sessions whose <c>cf 04</c> has already gone out.
    ///
    /// <para>
    /// It lives here rather than on <c>MatchState</c> deliberately: <c>MatchState</c> is in
    /// <c>ZoneMatch.cs</c>, which r28-retail-gas owns this wave, and three added properties there
    /// would be three merge conflicts for state only this file reads. Cleared by
    /// <see cref="Reset"/> from <c>ZoneMatchFlow.RunReset</c>.
    /// </para>
    /// </summary>
    private static readonly Dictionary<ZoneSession, Death> Deaths = [];

    private static readonly HashSet<ZoneSession> DeathInfoSent = [];

    /// <summary>Forget every death. Called once per match reset.</summary>
    internal static void Reset()
    {
        Deaths.Clear();
        DeathInfoSent.Clear();
    }

    /// <summary>Forget one session (they disconnected, or the match reset around them).</summary>
    internal static void Forget(ZoneSession session)
    {
        Deaths.Remove(session);
        DeathInfoSent.Remove(session);
    }

    /// <summary>
    /// <b>The wiring seam.</b> <c>ZoneIntegration.WireCombat</c> subscribes this to
    /// <c>ZoneCombat.OnPlayerDied</c>, which is raised on the last line of <c>ZoneCombat.Kill</c> —
    /// after <c>StartMultiStateDeath</c> and <c>KilledBy</c> have already been pushed to the
    /// victim. See <see cref="WhatOpensTheDeathScreen"/> for why that ordering is the point.
    ///
    /// <para>
    /// It does not re-enter combat and it does not announce the elimination: the flow tick still
    /// owns that, off the rising edge of <c>MatchState.Dead</c>. All this does is remember WHY the
    /// player died — the one fact only the killer's caller knows — and push the death screen's
    /// data behind the packets that opened it.
    /// </para>
    /// </summary>
    internal static void OnPlayerDied(ZoneSession victim, ZoneSession? killer, string cause)
    {
        Note(victim, killer, cause);
        SendDeathInfoOnce(victim);
    }

    /// <summary>
    /// Records the cause of one death without sending anything. Public so a subsystem that knows
    /// better than <see cref="Classify"/> can say so — call it BEFORE the kill.
    /// </summary>
    internal static void Note(ZoneSession victim, ZoneSession? killer, string cause)
    {
        DeathCause code = Classify(cause, killer is not null);

        // attackerEntityId: 0 is MEANINGFUL for explosion and vehicle (the handler substitutes the
        // literal strings "explosion" / "vehicle" for KillerItem when it is 0), so those two never
        // carry an id even when a player threw the grenade. Everything else carries the killer's
        // low dword if we have one. See AttackerEntityIdFromKiller.
        uint attacker =
            killer is null
            || code is DeathCause.Explosion or DeathCause.Vehicle
            || !AttackerEntityIdFromKiller
                ? 0u
                : unchecked((uint)killer.Character.CharacterId);

        Deaths[victim] = new Death(
            code,
            killer?.Character.Name ?? string.Empty,
            (uint)Math.Max(0, killer?.Match.Health ?? 0),
            attacker);
    }

    /// <summary>Records a cause directly, for a caller that already has the code.</summary>
    internal static void Note(ZoneSession victim, DeathCause cause) =>
        Deaths[victim] = new Death(cause, string.Empty, 0, 0);

    /// <summary>
    /// Maps this server's human-readable cause strings onto the client's <see cref="DeathCause"/>
    /// codes.
    ///
    /// <para>
    /// The strings are not invented: collision deaths arrive as
    /// <c>ZoneCombatWire.CauseName(hit.CauseOfDamage)</c>, i.e. the client's OWN
    /// <c>Collision.Damage</c> enum — <c>WeaponDamage</c> / <c>VehicleCollision</c> /
    /// <c>ToxicGas</c> / <c>ExplosiveDamage</c> / <c>FallDamage</c> — and the gas path names itself
    /// "toxic gas". The order below matters: a "Gas Grenade" is an explosion, not the ring.
    /// </para>
    /// </summary>
    internal static DeathCause Classify(string cause, bool hasKiller)
    {
        string c = (cause ?? string.Empty).ToLowerInvariant();

        if (c.Contains("grenade") || c.Contains("explosi") || c.Contains("bomb"))
        {
            return c.Contains("bombing run") ? DeathCause.BombingRun : DeathCause.Explosion;
        }

        if (c.Contains("gas"))
        {
            return DeathCause.Gas;
        }

        if (c.Contains("fall") || c.Contains("collision damage"))
        {
            return DeathCause.Falling;
        }

        if (c.Contains("vehicle"))
        {
            return DeathCause.Vehicle;
        }

        if (c.Contains("fire") || c.Contains("burn") || c.Contains("flame"))
        {
            return DeathCause.Fire;
        }

        if (c.Contains("disconnect") || c.Contains("kicked") || c.Contains("timed out"))
        {
            return DeathCause.PlayerDisconnected;
        }

        if (c.Contains("out of bounds") || c.Contains("starting area"))
        {
            return DeathCause.StartingAreaViolation;
        }

        // A gunshot, a melee hit, /hurt, /slay, /suicide, "selftest" — everything that is a plain
        // "you died". hasKiller does not change the code (there IS no player-weapon case, see
        // PlayerKillCause); it changes only whether a killer name rides along, which Note handles.
        _ = hasKiller;
        return PlayerKillCause;
    }

    // =============================================================================================
    //  THE PACKETS
    // =============================================================================================

    /// <summary>
    /// Sends this player's <c>cf 04</c> exactly once per death, with the rank the client will draw
    /// as <c>rank + 1</c>.
    ///
    /// <para>
    /// <b>The rank is the number of players still alive AFTER this death, and that is 0-based on
    /// the wire.</b> Round 21 sent <c>alive + 1</c>, so a player who died with four others still
    /// standing was shown "You placed #6" instead of #5. <c>FUN_140496980</c>'s first statement is
    /// <c>DAT_142b09588 = rank + 1</c> — there is no ambiguity left in it.
    /// </para>
    /// </summary>
    internal static bool SendDeathInfoOnce(ZoneSession victim)
    {
        if (!ZoneMatchFlow.SendDeathInfo || !DeathInfoSent.Add(victim))
        {
            return false;
        }

        Death death = Deaths.TryGetValue(victim, out Death? known)
            ? known
            : new Death(PlayerKillCause, string.Empty, 0, 0);

        int rank0 = Math.Max(0, ZoneMatchFlow.AliveParticipants());

        ZonePacketHandler.PushTo(
            victim,
            [
                ZoneMatchFlow.DeathInfo(
                    (uint)rank0,
                    draw: false,
                    death.KillerName,
                    death.KillerHealth,
                    death.AttackerEntityId,
                    death.Cause),
            ]);

        Console.WriteLine(
            $"[zone] {victim.Remote}    [MATCH] cf 04 DeathInfo -> {victim.Character.Name}: rank0="
                + $"{rank0} (the client draws \"#{rank0 + 1}\"), cause=0x{(uint)death.Cause:x2} "
                + $"{death.Cause} -> {Sentence(death.Cause)}"
                + (death.KillerName.Length == 0
                    ? string.Empty
                    : $", killer \"{death.KillerName}\" at {death.KillerHealth} health, "
                        + $"attackerEntityId 0x{death.AttackerEntityId:x8}"));

        return true;
    }

    /// <summary>
    /// The winner's two packets: <c>cf 18 {0}</c> and the <c>cf 04</c> that makes the wrap-up
    /// slides say "You won!".
    ///
    /// <para>
    /// <c>cf 04 {rank0 = 0}</c> draws "You placed #1"; cause
    /// <see cref="DeathCause.EndOfMatchWinner"/> (0x48) resolves
    /// <c>UI.Results.Rank.EndOfMatchWinner</c> = locale 12600 <b>"You won!"</b> into
    /// <c>GameMode.KillerResist</c>, which is the field the stats slide prints as the cause of
    /// death. Without it the winner's slide reads whatever the last <c>cf 04</c> left there — for a
    /// player who never died, an empty string.
    /// </para>
    /// <para>
    /// The <c>cf 18</c> arg is <b>0</b>. <c>FUN_1404971e0</c> passes the u32 through as the
    /// <c>EVENT_SHOW_VICTORY_SCREEN</c> payload and <c>UIRoot.handleMatchVictory</c> never reads
    /// it; round 21's "1 = winner, 0 = loser" was a guess about a field nobody consumes, and it
    /// went to the losers too. See <see cref="VictoryToWinnerOnly"/>.
    /// </para>
    /// </summary>
    internal static List<byte[]> VictoryPacketsFor(ZoneSession winner)
    {
        var packets = new List<byte[]>();

        if (ZoneMatchFlow.SendVictoryScreen)
        {
            packets.Add(ZoneMatchFlow.VictoryScreen(VictoryToWinnerOnly ? 0u : 1u));
        }

        if (ZoneMatchFlow.SendDeathInfo && DeathInfoSent.Add(winner))
        {
            packets.Add(
                ZoneMatchFlow.DeathInfo(
                    0,
                    draw: false,
                    string.Empty,
                    // No killer, so no killer health. The client prints this field only inside
                    // 12604 ("%0 had %2 health left."), which needs a killer NAME to render at
                    // all — inventing the winner's own health here would be data with no source.
                    0,
                    0,
                    DeathCause.EndOfMatchWinner));
        }

        return packets;
    }

    /// <summary>
    /// The <c>cf 04</c> for somebody who was still ALIVE when the match ended without them winning
    /// — a forced <c>/endmatch</c>, or (when this server grows one) a match clock running out.
    /// Cause <see cref="DeathCause.EndOfMatchRemaining"/> (0x4a) → locale 12595, "You died when
    /// the match ended … remaining"; <see cref="DeathCause.EndOfMatchExpired"/> (0x4b) → 12594 is
    /// the timer variant and is what a real match clock would send.
    /// </summary>
    internal static List<byte[]> SurvivorEndPacketsFor(ZoneSession survivor, int rank0, DeathCause cause)
    {
        if (!ZoneMatchFlow.SendDeathInfo || !DeathInfoSent.Add(survivor))
        {
            return [];
        }

        return
        [
            ZoneMatchFlow.DeathInfo(
                (uint)Math.Max(0, rank0),
                draw: false,
                string.Empty,
                0,
                0,
                cause),
        ];
    }

    /// <summary>
    /// <c>GameMode.LeaveMatch 0xcf1b00</c> — <b>3 bytes, header only.</b>
    ///
    /// <para>
    /// <c>FUN_140497330</c>: reads <c>u8</c> then <c>s16</c>, gates on
    /// <c>end - cursor &lt; 1</c> (so ANY payload byte silently kills the packet), then raises
    /// <c>EVENT_LEAVE_MATCH</c> through <c>FUN_140955580(dispatcher, name, 0, 0)</c> — a null
    /// payload, unlike <c>cf 18</c>'s. <c>UIRoot.handleEventEndMatch</c> →
    /// <c>exitMatch()</c> → <c>UIBindingSystem.Logout()</c>.
    /// </para>
    /// </summary>
    internal static byte[] LeaveMatch()
    {
        var w = new PacketWriter(4);
        ZoneMatch.WriteGasOpcodePublic(w, 0x001b);
        return w.ToArray();
    }

    // =============================================================================================
    //  THE SENTENCES  (locale text, expanded server-side — TextAlert carries a STRING)
    // =============================================================================================

    /// <summary>11124 <c>BR.AnnounceWinner</c>, "[*slot0*] has won the match!", with slot0 filled
    /// in. Round 21 said "&lt;name&gt; wins!", which is not text this client ships.</summary>
    internal static string WinnerAlert(string name) =>
        LocaleTextAlerts ? $"{name} has won the match!" : $"{name} wins!";

    /// <summary>11113 <c>BR.RemainingPlayers</c>, "Only #count([*slot0*]) remain." The
    /// <c>#count(...)</c> wrapper is the client's plural helper and expands to the bare number, so
    /// server-side that is "Only N remain.".</summary>
    internal static string RemainAlert(int remaining) => $"Only {remaining} remain.";

    /// <summary>11118 <c>BR.Proceed</c>, verbatim — no slots, nothing to expand.</summary>
    internal const string ProceedAlert = "Proceed to the safe area marked on your map.";

    /// <summary>The English sentence the client will print for a cause, purely so the server log
    /// says what the player is about to read. From <c>UI.Results.Rank.*</c>, resolved
    /// 2026-08-22.</summary>
    internal static string Sentence(DeathCause cause) => cause switch
    {
        DeathCause.Falling => "\"Your quick drop had a sudden stop.\" (12597)",
        DeathCause.Fire => "\"You were burned to a crisp.\" (12599)",
        DeathCause.Gas => "\"Your lungs burst from choking on toxic gas.\" (12598)",
        DeathCause.BombingRun => "\"You got bombed.\" (12593)",
        DeathCause.EndOfMatchWinner => "\"You won!\" (12600)",
        DeathCause.PlayerDisconnected => "\"You died when disconnected.\" (12601)",
        DeathCause.EndOfMatchRemaining => "\"You died when the match ended.\" (12595)",
        DeathCause.EndOfMatchExpired => "\"…remaining time expiring.\" (12594)",
        DeathCause.StartingAreaViolation => "\"You died from being out of bounds.\" (12602)",
        DeathCause.GameModeKillCondition => "\"You have died!\" (13183)",
        DeathCause.IgnitionDetonation => "\"You were detonated.\" (13660)",
        DeathCause.Explosion => "no UI.Results.Rank case -> \"You died from the environment.\" "
            + "(12603); KillerItem = \"explosion\"",
        DeathCause.Vehicle => "no UI.Results.Rank case -> \"You died from the environment.\" "
            + "(12603); KillerItem = \"vehicle\"",
        _ => "\"You died from the environment.\" (12603, the switch default)",
    };

    // =============================================================================================
    //  BOOT LINE
    // =============================================================================================

    internal static void SelfCheck() =>
        Console.WriteLine(
            $"[MATCH] r28 endgame: deathInfo={ZoneMatchFlow.SendDeathInfo} (rank 0-BASED — the "
                + "client draws wire+1, FUN_140496980's first statement is DAT_142b09588 = rank+1) "
                + $"victoryWinnerOnly={VictoryToWinnerOnly} "
                + $"endedHold={ZoneMatchFlow.EndedHoldSeconds}s (client slides are 7+10+10 = 27 s "
                + "and are CLIENT-timed) "
                + $"leaveMatch={LeaveMatchOnEnd} (cf 1b = "
                + $"{Convert.ToHexString(LeaveMatch()).ToLowerInvariant()}, fires EVENT_LEAVE_MATCH "
                + "-> UIBindingSystem.Logout) "
                + $"localeAlerts={LocaleTextAlerts} "
                + $"attackerId={(AttackerEntityIdFromKiller ? "killer guid low dword" : "0")}. "
                + "The death SCREEN is opened by the client's own character-death path "
                + "(FUN_1406dbb2b), not by cf 04 — cf 04 only fills it in, so it rides behind "
                + "StartMultiStateDeath/KilledBy in the same burst.");

    // =============================================================================================
    //  SELF-TEST  (called from ZoneMatchFlow.SelfTest, so --selftest-match covers it)
    // =============================================================================================

    /// <summary>
    /// Byte-level assertions for everything this file writes. Offline, no sessions, no sockets —
    /// the state-machine half is in <c>ZoneMatchFlow.SelfTest</c>'s solo leg.
    /// </summary>
    internal static int SelfTest()
    {
        Console.WriteLine(
            "[MATCH] --- R28 ENDGAME: cf 04 shape/rank/cause, cf 18 arg, cf 1b bytes, locale "
                + "sentences");

        int failures = 0;

        // ---- cf 04: the exact field order FUN_14048e3d0 reads --------------------------------
        byte[] gas = ZoneMatchFlow.DeathInfo(4, false, string.Empty, 0, 0, DeathCause.Gas);

        failures += Expect(
            gas.Length == 24,
            $"cf 04 with an empty killer name is 24 B (3 header + 4 rank + 1 draw + 4 strlen + 0 "
                + $"+ 4 health + 4 attacker + 4 cause) — got {gas.Length}");

        failures += Expect(
            gas[0] == 0xcf && gas[1] == 0x04 && gas[2] == 0x00,
            "cf 04 header is cf 04 00 (u8 opcode + s16 LE sub)");

        failures += Expect(
            BitConverter.ToUInt32(gas, 3) == 4,
            "rank sits at offset 3 and is 0-BASED — 4 on the wire draws \"You placed #5\"");

        failures += Expect(gas[7] == 0, "draw is the u8 at offset 7");

        failures += Expect(
            BitConverter.ToUInt32(gas, 8) == 0,
            "the killer String32's length prefix is at offset 8");

        failures += Expect(
            BitConverter.ToUInt32(gas, 20) == 0x42,
            $"cause is the LAST u32 and a gas death is 0x42 — got "
                + $"0x{BitConverter.ToUInt32(gas, 20):x2}");

        failures += Expect(
            Convert.ToHexString(gas).ToLowerInvariant()
                == "cf04000400000000000000000000000000000000" + "42000000",
            "the whole gas-death packet is cf04000400000000000000000000000000000000 42000000");

        // ---- cf 04: a bullet kill carries the killer, the reference's health and the reference's entity id ------------
        byte[] shot = ZoneMatchFlow.DeathInfo(
            0, false, "Killer", 3742, 0xdeadbeef, PlayerKillCause);

        failures += Expect(
            shot.Length == 30,
            $"cf 04 with a 6-character killer name is 30 B — got {shot.Length}");

        failures += Expect(
            BitConverter.ToUInt32(shot, 3) == 0,
            "the winner/last-place rank 0 on the wire draws \"#1\"");

        failures += Expect(
            Encoding.UTF8.GetString(shot, 12, 6) == "Killer",
            "the killer name is a String32 (u32 length then the bytes, no terminator)");

        failures += Expect(
            BitConverter.ToUInt32(shot, 18) == 3742,
            "killerHealth follows the string — the client prints it as \"%2 health left\"");

        failures += Expect(
            BitConverter.ToUInt32(shot, 22) == 0xdeadbeef,
            "attackerEntityId follows killerHealth");

        failures += Expect(
            BitConverter.ToUInt32(shot, 26) == 0x4d,
            "a player kill travels as 0x4d GameModeKillCondition -> 13183 \"You have died!\" "
                + "(FUN_140496980 has NO player-weapon case; anything else falls to Environment)");

        // ---- every cause code we can emit is one the client's switch actually has -------------
        (DeathCause Cause, uint Code)[] proven =
        [
            (DeathCause.Falling, 0x11),
            (DeathCause.Vehicle, 0x0d),
            (DeathCause.Explosion, 0x23),
            (DeathCause.Fire, 0x3e),
            (DeathCause.Gas, 0x42),
            (DeathCause.BombingRun, 0x43),
            (DeathCause.EndOfMatchWinner, 0x48),
            (DeathCause.PlayerDisconnected, 0x49),
            (DeathCause.EndOfMatchRemaining, 0x4a),
            (DeathCause.EndOfMatchExpired, 0x4b),
            (DeathCause.StartingAreaViolation, 0x4c),
            (DeathCause.GameModeKillCondition, 0x4d),
            (DeathCause.IgnitionDetonation, 0x52),
        ];

        foreach ((DeathCause cause, uint code) in proven)
        {
            failures += Expect(
                (uint)cause == code,
                $"DeathCause.{cause} is 0x{code:x2} — FUN_140496980 case 0x{code:x2}");
        }

        // ---- the classifier lands each of this server's own cause strings correctly -----------
        (string Text, bool Killer, DeathCause Want)[] classify =
        [
            ("toxic gas", false, DeathCause.Gas),
            ("ToxicGas", false, DeathCause.Gas),
            ("FallDamage", false, DeathCause.Falling),
            ("VehicleCollision", false, DeathCause.Vehicle),
            ("ExplosiveDamage", false, DeathCause.Explosion),
            ("Fragmentation Grenade", true, DeathCause.Explosion),
            ("Gas Grenade", true, DeathCause.Explosion),
            ("AR-15 headshot", true, PlayerKillCause),
            ("/hurt", false, PlayerKillCause),
            ("kicked: idle", false, DeathCause.PlayerDisconnected),
        ];

        foreach ((string text, bool killer, DeathCause want) in classify)
        {
            DeathCause got = Classify(text, killer);

            failures += Expect(
                got == want,
                $"\"{text}\" classifies as {want} (0x{(uint)want:x2}) — got {got}");
        }

        // ---- cf 18 ---------------------------------------------------------------------------
        byte[] victory = ZoneMatchFlow.VictoryScreen(VictoryToWinnerOnly ? 0u : 1u);

        failures += Expect(victory.Length == 7, $"cf 18 is 7 B — got {victory.Length}");

        failures += Expect(
            Convert.ToHexString(victory).ToLowerInvariant() == "cf180000000000",
            "cf 18 with arg 0 is cf 18 00 | 00 00 00 00");

        failures += Expect(
            VictoryToWinnerOnly,
            "VictoryToWinnerOnly is ON — cf 18 opens DEATH_VICTORY_ANIMATION_WINDOW and must not "
                + "play the chicken dinner on a loser's screen");

        // ---- cf 1b ---------------------------------------------------------------------------
        byte[] leave = LeaveMatch();

        failures += Expect(
            leave.Length == 3 && leave[0] == 0xcf && leave[1] == 0x1b && leave[2] == 0x00,
            $"cf 1b is header-only, 3 B, cf 1b 00 — got "
                + $"{Convert.ToHexString(leave).ToLowerInvariant()} ({leave.Length} B). "
                + "FUN_140497330 gates on end-cursor<1 after the u8+s16, so one payload byte "
                + "would drop it in silence");

        failures += Expect(
            !LeaveMatchOnEnd,
            "LeaveMatchOnEnd ships OFF — the packet is proven, the re-login path is not");

        // ---- the sentences ---------------------------------------------------------------------
        failures += Expect(
            WinnerAlert("Bob") == "Bob has won the match!",
            $"11124 expands to \"Bob has won the match!\" — got \"{WinnerAlert("Bob")}\"");

        failures += Expect(
            RemainAlert(9) == "Only 9 remain.",
            $"11113 expands to \"Only 9 remain.\" — got \"{RemainAlert(9)}\"");

        failures += Expect(
            ProceedAlert == "Proceed to the safe area marked on your map.",
            "11118 is verbatim");

        failures += Expect(
            LocaleTextAlerts,
            "LocaleTextAlerts is ON — the invented sentences are gone");

        // ---- the hold ---------------------------------------------------------------------------
        failures += Expect(
            ZoneMatchFlow.EndedHoldSeconds >= 27,
            $"the Ended hold is {ZoneMatchFlow.EndedHoldSeconds}s, and it must be >= 27 — the "
                + "client's own slide timers are UI.ShowVictory 7 s + UI.MatchWrapUpSlide1 10 s + "
                + "UI.MatchWrapUpSlide2 10 s and the server cannot shorten them");

        return failures;
    }

    private static int Expect(bool condition, string what)
    {
        Console.WriteLine($"[MATCH]   {(condition ? "✔" : "✗")} {what}");
        return condition ? 0 : 1;
    }
}

/// <summary>
/// <b>The client's <c>cf 04</c> cause codes, complete.</b> Every case in <c>FUN_140496980</c>'s
/// switch and nothing else — the switch's default resolves <c>UI.Results.Rank.Environment</c>
/// (locale 12603, "You died from the environment."), so any value not listed here is "environment".
///
/// <para>
/// The value selects the sentence the wrap-up slide prints as the cause of death, through
/// <c>GameMode.KillerResist</c> = the locale id of <c>UI.Results.Rank.&lt;name&gt;</c>. Two of them
/// additionally steer <c>GameMode.KillerItem</c> when <c>attackerEntityId</c> is 0:
/// <see cref="Explosion"/> writes the literal string "explosion" and <see cref="Vehicle"/> writes
/// "vehicle".
/// </para>
/// <para>
/// <b>This enum lives in ZoneEndgame.cs on purpose.</b> The round-28 brief offered the gas agent
/// <c>ZoneCombat.DeathCause.Gas</c> in its own file; putting the whole table here instead means
/// there is exactly one of it. Callers name <c>DeathCause.Gas</c>, unqualified.
/// </para>
/// </summary>
internal enum DeathCause : uint
{
    /// <summary>Not a case in the switch — the default, <c>UI.Results.Rank.Environment</c>
    /// (12603).</summary>
    Environment = 0x00,

    /// <summary>0x0d. Not in the cause switch (so the sentence is Environment), but the handler
    /// tests it explicitly: with <c>attackerEntityId == 0</c> it sets
    /// <c>GameMode.KillerItem = "vehicle"</c>.</summary>
    Vehicle = 0x0d,

    /// <summary>0x11 → <c>UI.Results.Rank.Falling</c> (12597, "Your quick drop had a sudden
    /// stop.").</summary>
    Falling = 0x11,

    /// <summary>0x23. Like <see cref="Vehicle"/>: not in the sentence switch, but with
    /// <c>attackerEntityId == 0</c> the handler sets
    /// <c>GameMode.KillerItem = "explosion"</c>.</summary>
    Explosion = 0x23,

    /// <summary>0x3e → <c>UI.Results.Rank.Fire</c> (12599, "You were burned to a crisp.").</summary>
    Fire = 0x3e,

    /// <summary>0x42 → <c>UI.Results.Rank.Gas</c> (12598, "Your lungs burst from choking on toxic
    /// gas."). <b>The ring's code.</b></summary>
    Gas = 0x42,

    /// <summary>0x43 → <c>UI.Results.Rank.BombingRun</c> (12593, "You got bombed.").</summary>
    BombingRun = 0x43,

    /// <summary>0x48 → <c>UI.Results.Rank.EndOfMatchWinner</c> (12600, <b>"You won!"</b>). Sent to
    /// the winner beside <c>cf 18</c>.</summary>
    EndOfMatchWinner = 0x48,

    /// <summary>0x49 → <c>UI.Results.Rank.PlayerDisconnected</c> (12601).</summary>
    PlayerDisconnected = 0x49,

    /// <summary>0x4a → <c>UI.Results.Rank.EndOfMatchRemaining</c> (12595) — alive when the match
    /// was ended.</summary>
    EndOfMatchRemaining = 0x4a,

    /// <summary>0x4b → <c>UI.Results.Rank.EndOfMatchExpired</c> (12594) — alive when the match
    /// CLOCK ran out.</summary>
    EndOfMatchExpired = 0x4b,

    /// <summary>0x4c → <c>UI.Results.Rank.StartingAreaViolation</c> (12602, "You died from being
    /// out of bounds.").</summary>
    StartingAreaViolation = 0x4c,

    /// <summary>0x4d → <c>UI.Results.Rank.GameModeKillCondition</c> (13183, "You have died!").
    /// See <see cref="ZoneEndgame.PlayerKillCause"/> for why this is what a gunshot travels
    /// under.</summary>
    GameModeKillCondition = 0x4d,

    /// <summary>0x52 → <c>UI.Results.Rank.Ignition.Detonation</c> (13660, "You were
    /// detonated.") — the Ignition game mode, not BR.</summary>
    IgnitionDetonation = 0x52,
}
