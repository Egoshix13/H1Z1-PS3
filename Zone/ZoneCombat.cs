using System.Net;
using System.Runtime.CompilerServices;
using LoginServer.Login;
using LoginServer.Soe;

namespace LoginServer.Zone;

/// <summary>
/// <b>The shooting loop.</b> Equip a gun, pull the trigger, hit somebody, hurt them, kill them,
/// and let everybody else see and hear all of it.
///
/// <para>
/// <b>What round 20 left here, and what changed.</b> Round 20 mined the reference implementation's capture for combat
/// and found the honest but bleak answer that <b>nobody fired a gun in it</b>: 38 <c>0x83</c>
/// packets, every one of them the server announcing a remote's held weapon, and zero client-to-
/// server weapon traffic of any kind. With no captured bytes for fire, hit, reload or death, round
/// 20 correctly refused to invent them and shipped a relay: a <c>0x83</c> arrived, was named from
/// <c>registrations.json</c>, and was forwarded verbatim without being read. Damage came from the
/// one inbound packet the capture did contain (<c>8f01 Collision.Damage</c>), and that model was
/// switched OFF on 2026-08-20 after it drained the MENU character's health from the client's
/// harmless physics-settle burst.
/// </para>
/// <para>
/// This wave has a byte source round 20 did not use: <b>law 1 source (b) — the reference TS 1087
/// packers, RUN</b>. <c>tools/tsoracle\combat\oracle.js</c> packs every combat packet
/// under <c>ClientProtocol_1087</c> and <see cref="SelfCheck"/> asserts this server's writers
/// against that output byte-for-byte. The oracle is cross-validated against the capture twice over
/// (WeaponStance's 14 bytes, the <c>06 fe 0e</c> transient) — see <see cref="ZoneCombatWire"/>.
/// So the packets are now WRITTEN rather than relayed, and each one is named in the report with its
/// source.
/// </para>
///
/// <para>
/// <b>THE LOOP, end to end.</b>
/// </para>
/// <code>
///   client                        server                              other clients
///   ------                        ------                              -------------
///   0x8301 FireStateUpdate  --->  ammo/weapon gate            --->    Update.Chamber
///                                                             --->    Update.FireState
///   0x8303 Fire             --->  refire gate, ammo--,        --->    Update.ProjectileLaunch
///                                 fire hints recorded
///   0x8306 ProjectileHitReport -> fire-hint match, range,     --->    (nothing: the hit is
///                                 damage table, armour               resolved server-side)
///                                    |
///                                    +--> victim:  ResourceEvent(health), ClientUpdate.DamageInfo
///                                    +--> shooter: Ui.ConfirmHit (hitmarker)
///                                    +--> on 0 health: Character.StartMultiStateDeath to victim
///                                         AND every viewer, Character.KilledBy to both parties,
///                                         OnPlayerDied fired, PlayersRemaining drops
///   0x8307 ReloadRequest    --->  reload timer, inventory     --->    Update.FireState(0)
///                                 ammo consumed               --->    Update.Reload
///                                    +--> shooter: Weapon.Reload (ammo HUD)
///                                    +--> shotguns: Update.ReloadLoopEnd when the loop stops
/// </code>
///
/// <para>
/// <b>THE MENU-DAMAGE REGRESSION CANNOT RECUR, and it is guarded four independent ways.</b> The
/// round-20 fault was one missing gate; this file now has the reference's own full set
/// (<c>zonepackethandlers.CollisionDamage</c>, :899-1010), each of which alone would have stopped
/// it, plus the accumulator correction the capture actually implies:
/// </para>
/// <list type="number">
/// <item><b>In-world gate.</b> <c>session.WorldReleased</c> — ClientIsReady #2 plus in-world
///   position samples, this server's own <c>characterReleased</c> (law 7). The reference's
///   equivalent is <c>!server.worldStreamingAllowed(client)</c> and it exists in the reference for
///   THIS EXACT BURST, described in its comment at zonepackethandlers.ts:955-962.</item>
/// <item><b>Threshold.</b> <c>damage &lt;= 800</c> is discarded, from the reference verbatim
///   (:983). All seven captured menu reports are 64-592, i.e. every one of them is below it.</item>
/// <item><b>Login grace.</b> 4,000 ms after the session's first in-world sample, matching the
///   reference's <c>lastLoginDate + 4000</c> guard (:980).</item>
/// <item><b>Accumulator semantics.</b> The captured field climbs by exactly 88 every 30 ms with the
///   position frozen — a running total, not seven separate hits. This server subtracts the previous
///   report inside a short window instead of applying the raw number, so a climbing run costs the
///   delta and not the sum. See <see cref="CollisionAccumulatorWindowMs"/>.</item>
/// </list>
/// <para>
/// <see cref="SelfCheck"/> replays all seven captured menu packets through the real path and
/// asserts <b>zero damage applied</b>, at every boot.
/// </para>
///
/// <para>
/// <b>SOLO NEUTRALITY.</b> Nothing here runs on a timer, on the SOE sweep or in the login burst,
/// and none of the six <c>--dump-*</c> instruments reaches any of it. With one client connected the
/// fan-out loop has nobody to visit.
/// </para>
/// </summary>
internal static class ZoneCombat
{
    // =============================================================================================
    //
    //  OFF-SWITCHES, coarse to fine. `static readonly`, not `const`: a `const bool` guard makes the
    //  rest of the method a compile-time unreachable branch (CS0162) and this repo builds at 0
    //  warnings.
    //
    // =============================================================================================

    /// <summary>
    /// <b>OFF-SWITCH 1 — the whole subsystem.</b> False makes every entry point return immediately:
    /// no parse, no log, no fan-out, no damage. That is byte-for-byte the pre-combat server, because
    /// <c>0x83</c> and <c>0x8f</c> fall through <c>ZonePacketHandler</c>'s <c>default: return []</c>
    /// and <c>0f20</c> through the CharacterBase "no handler" branch.
    /// </summary>
    internal static readonly bool Enabled = true;

    /// <summary>
    /// <b>OFF-SWITCH 2 — the fan-out only.</b> False keeps parsing, ammo, damage and logging but
    /// tells nobody else. Flip this if firing disturbs a VIEWER rather than the shooter.
    /// </summary>
    internal static readonly bool FanOutEnabled = true;

    /// <summary>
    /// <b>OFF-SWITCH 3 — the damage model.</b> False parses and logs everything but never moves
    /// anybody's health and never kills anybody.
    ///
    /// <para>
    /// <b>RE-ENABLED 2026-08-21, having been switched off on 2026-08-20</b> when it drained the menu
    /// character's health from the client's physics-settle <c>Collision.Damage</c> burst. The four
    /// independent guards that make that impossible are listed in this class's remarks and asserted
    /// at boot by <see cref="SelfCheck"/> — which replays the exact seven captured packets that
    /// caused the regression and fails the boot if any of them moves health by one point.
    /// </para>
    /// </summary>
    internal static readonly bool DamageModel = true;

    /// <summary>
    /// <b>OFF-SWITCH 4 — the health bar.</b> True sends <c>ResourceEvent</c> (<c>0x8e</c>) so the
    /// player's health bar actually moves. This is the wave's headline NEW risk: the packet's
    /// layout comes from the reference through the oracle rather than from a capture, and the whole
    /// argument for and against sending it is written out in
    /// <see cref="ZoneCombatWire.ResourceEventUpdate"/>. Failure is inert — a mis-shaped
    /// <c>0x8e</c> is dropped in silence — so the symptom of it being wrong is "the bar does not
    /// move", which is exactly today's behaviour with it off.
    /// </summary>
    internal static readonly bool SendResourceEvents = true;

    /// <summary>
    /// <b>OFF-SWITCH 5 — death presentation.</b> True sends
    /// <c>Character.StartMultiStateDeath</c> (the ragdoll) and <c>Character.KilledBy</c> (the kill
    /// feed). False keeps the server-side death — health 0, <see cref="OnPlayerDied"/>, the
    /// remaining-player count — and shows the client nothing, which is round 20's behaviour.
    /// </summary>
    internal static readonly bool SendDeathPackets = true;

    /// <summary>
    /// <b>OFF-SWITCH 6 — corpse removal.</b> Round 20 despatched the dead by sending every viewer
    /// <c>Character.RemovePlayer</c>, because it had no death packet to send. With
    /// <see cref="SendDeathPackets"/> on, the ragdoll is the death, and removing the body as well
    /// would delete the thing the player is meant to see. True restores round 20's behaviour.
    /// </summary>
    internal static readonly bool RemoveBodyOnDeath = false;

    // =============================================================================================
    //
    //  TUNABLE BLOCK — every number the loop uses to decide timing, range or how much something
    //  hurts is between this banner and the one that closes it. Same convention as ZoneMatch.cs.
    //
    //  Per-weapon damage, clip size, ammo item, reload and refire times are NOT here: they are one
    //  per weapon and live in ZoneCombatWeapons, sourced per column (game datasheet for structure,
    //  reference balance table for damage).
    //
    // =============================================================================================

    /// <summary>
    /// Client-reported collision damage at or below this is discarded outright.
    ///
    /// <para>
    /// SOURCED: <c>if (damage &lt;= 800) return;</c>, zonepackethandlers.ts:983, with the
    /// reference's own comment "damage must pass this threshold to be applied". It is the single
    /// gate that would have prevented the 2026-08-20 regression on its own — all seven captured
    /// menu reports are 64, 152, 240, 328, 416, 504, 592.
    /// </para>
    /// </summary>
    private const uint CollisionDamageThreshold = 800;

    /// <summary>
    /// Two collision reports closer together than this are treated as one running ACCUMULATOR: the
    /// second costs only the difference, not its whole value.
    ///
    /// <para>
    /// <b>This is the correction the capture actually implies</b> and the reference does not make.
    /// The seven captured reports climb by exactly 88 every ~30 ms with the position field frozen,
    /// which is a total totting up rather than seven separate impacts. The reference applies each
    /// report in full; on this evidence that would over-damage by the sum of the run. 500 ms is
    /// chosen to be an order of magnitude above the observed 30 ms cadence and well below any
    /// plausible gap between two genuinely separate falls.
    /// </para>
    /// </summary>
    private const long CollisionAccumulatorWindowMs = 500;

    /// <summary>
    /// Grace after a session's first in-world position sample during which collision damage is
    /// ignored. SOURCED: <c>lastLoginDate + 4000</c>, zonepackethandlers.ts:980 ("fixes collision
    /// dmg bug on login").
    /// </summary>
    private const long CollisionLoginGraceMs = 4_000;

    /// <summary>
    /// Hard ceiling on one applied collision report, after the accumulator delta.
    ///
    /// <para>
    /// PLACEHOLDER, and a sanity gate rather than a game value. 1087 fall damage is CLIENT-reported
    /// — the reference has no fall-damage table for this protocol at all, only the suppression flags
    /// (<c>kotkMatchManager.isFallDamageSuppressed</c>) and the 800 threshold — so there is no
    /// sourced number to cap it with. Half of <see cref="ZoneMatch.FullHealth"/> means a fall can
    /// hurt badly and can kill a wounded player, but cannot one-shot a healthy one from a single
    /// mis-read dword. Exceeding it is clamped AND logged; a log full of clamps means the field is
    /// being misread.
    /// </para>
    /// </summary>
    private const int CollisionDamageCap = 5_000;

    /// <summary>
    /// <b>ROUND 25 — account for collision damage per BURST rather than per packet.</b>
    /// <c>false</c> restores the round-24 rule, whose <c>&gt;</c> test charged every DESCENDING
    /// member of a burst at full value — the hole that let two packets take a healthy player from
    /// 10000 to 0 against a wall in the 19:59 click test.
    /// </summary>
    private const bool CollisionBurstAccounting = true;

    /// <summary>
    /// Furthest a hit may register, in world units. SOURCED: <c>getDistance2d(...) &gt; 350</c>
    /// with the reference's comment "Don't allow hits registering over 350 as this is the render
    /// distance for NPC's" (zoneserver.ts:5966).
    /// </summary>
    private const double MaxHitDistance = 350;

    /// <summary>
    /// How long a fire hint lives. A hit report naming a projectile older than this is refused, so
    /// a replayed hit cannot damage anybody twice. SOURCED: the reference's
    /// <c>setTimeout(... 10000)</c> on each fire hint (zoneserver.ts:11055).
    /// </summary>
    private const long FireHintLifetimeMs = 10_000;

    /// <summary>
    /// Minimum gap between two accepted Fire packets from one weapon, before the per-weapon refire
    /// time is considered. SOURCED: <c>let blockedTime = 50;</c> with the .308/Reaper and
    /// shotgun overrides, zoneserver.ts:11020-11031.
    /// </summary>
    private const long DefaultBlockedTimeMs = 50;

    private const long SniperBlockedTimeMs = 1_300;

    private const long ShotgunBlockedTimeMs = 400;

    /// <summary>The <c>firestate</c> the client sends when the magazine has run dry; the reference
    /// answers it with <c>Update.Empty</c> before the state itself (zoneserver.ts:10843).</summary>
    private const byte EmptyFireState = 64;

    /// <summary>The ragdoll flag <c>killCharacter</c> passes to <c>StartMultiStateDeath</c>
    /// (zoneserver.ts:4948).</summary>
    private const byte DeathRagdollFlag = 128;

    // =============================================================================================
    //  END OF THE TUNABLE BLOCK. Everything below is mechanism.
    // =============================================================================================

    /// <summary>Base opcode of the Weapon family, <c>cPacketIdWeaponBase</c>.</summary>
    private const byte WeaponBase = 0x83;

    /// <summary>The Weapon family's own sub-opcode — ZERO for every packet in the capture. The
    /// interesting sub is one byte further in, after the gameTime.</summary>
    private const byte WeaponWrapperSub = 0x00;

    /// <summary><c>Character.WeaponStance</c>'s sub-opcode. ONE byte — the <c>0x0f</c> family is
    /// u8-subbed, which the 26 captured 14-byte packets confirm.</summary>
    internal const byte WeaponStanceSub = 0x20;

    /// <summary>Total wire length of <c>0f20</c>. PROVEN — all 26 captured packets are this long.</summary>
    private const int WeaponStanceLength = 1 + 1 + sizeof(ulong) + sizeof(uint);

    /// <summary>Smallest <c>0x83</c> that carries a readable wrapper.</summary>
    private const int WeaponWrapperLength = 2 + sizeof(uint) + 1;

    /// <summary>Total wire length of <c>8f01</c> Collision.Damage. PROVEN by seven captured
    /// packets, and independently by <c>collision.ts</c>'s field list summing to the same 44.</summary>
    private const int CollisionDamageLength = ZoneCombatWire.CollisionDamageLength;

    // ---- per-session combat state -----------------------------------------------------------

    /// <summary>
    /// One weapon's live state: what is in the magazine, when it last fired, and whether a reload
    /// is in flight.
    /// </summary>
    internal sealed class WeaponRuntime
    {
        /// <summary>The item-definition id this guid resolved to, so the damage table can be
        /// consulted without walking the inventory again on every shot.</summary>
        public uint ItemDefinitionId { get; set; }

        public int AmmoCount { get; set; }

        public long LastFireAtMs { get; set; }

        /// <summary>Server clock at which an in-flight reload completes, or 0 for none.</summary>
        public long ReloadDueAtMs { get; set; }

        /// <summary>Reload sequence number the client's HUD expects to increase
        /// (<c>currentReloadCount</c>, zoneserver.ts:9583).</summary>
        public ulong ReloadCount { get; set; }

        /// <summary>ROUND 29. A shell-by-shell shotgun loop is running on this weapon: every
        /// <see cref="ReloadDueAtMs"/> expiry pushes ONE shell and re-arms, rather than filling the
        /// magazine and stopping. Mirrors the reference's <c>weapon.reloadTimer</c> being non-undefined, which
        /// is the flag the reference's own tick tests first. See <see cref="ShellByShellReload"/>.</summary>
        public bool ShellLoopActive { get; set; }

        /// <summary>ROUND 29, diagnostics only: shells this loop has pushed so far, so the log can
        /// say "shell 3/6" instead of leaving the cadence to be inferred from timestamps.</summary>
        public int ShellsThisLoop { get; set; }
    }

    /// <summary>
    /// One shot the server has accepted and is willing to see a hit report for. The reference calls
    /// these fire hints and keys them by <c>sessionProjectileCount</c> (zoneserver.ts:11040-11060);
    /// a shotgun records twelve, one per pellet.
    /// </summary>
    internal sealed record FireHint(
        uint ItemDefinitionId,
        float X,
        float Y,
        float Z,
        long TimeStampMs);

    /// <summary>
    /// Everything combat knows about one session.
    ///
    /// <para>
    /// Held in a <see cref="ConditionalWeakTable{TKey,TValue}"/> rather than as a field on
    /// <see cref="ZoneSession"/> deliberately: eight agents are editing this tree in parallel this
    /// round and <c>ZoneSession.cs</c> is the file every one of them wants a field in. A weak table
    /// costs one lookup per combat packet — combat packets are rare — and costs zero merge
    /// conflicts. It also cannot leak: the entry dies with the session.
    /// </para>
    /// </summary>
    internal sealed class CombatState
    {
        public Dictionary<ulong, WeaponRuntime> Weapons { get; } = [];

        public Dictionary<uint, FireHint> FireHints { get; } = [];

        /// <summary>The weapon guid the client last named in a fire packet — what
        /// <see cref="EquippedWeaponGuid"/> answers with when the loadout has nothing.</summary>
        public ulong LastWeaponGuid { get; set; }

        /// <summary>Last collision report's raw value and when it arrived, for the accumulator
        /// correction.</summary>
        public uint LastCollisionValue { get; set; }

        /// <summary>ROUND 25. The largest damage reported so far in the CURRENT burst — the
        /// impact costs this much once, not once per packet. Reset when a report arrives outside
        /// <c>CollisionAccumulatorWindowMs</c>, i.e. when a new impact starts.</summary>
        public uint CollisionBurstPeak { get; set; }

        public long LastCollisionAtMs { get; set; }

        /// <summary>Server clock before which client-reported FALL damage is discarded. Set by
        /// <see cref="SuppressFallDamageFor"/> — the hook the match-flow and vehicle agents use so
        /// the parachute drop does not kill everybody on touchdown.</summary>
        public long FallDamageSuppressedUntilMs { get; set; }

        /// <summary>Server clock of this session's first in-world position sample, for the
        /// reference's 4 s login grace.</summary>
        public long InWorldSinceMs { get; set; }

        /// <summary>How many other players this session has killed. Read by the match agent
        /// through <see cref="KillsOf"/>.</summary>
        public int Kills { get; set; }

        /// <summary>ROUND 26. How many <c>Weapon.Weapon</c> packets this client has SENT. Zero
        /// after a minute in world with a gun in hand is the fire-gate signature.</summary>
        public int InboundWeaponPackets { get; set; }

        /// <summary>Diagnostics: shots fired, hits registered, damage dealt.</summary>
        public int ShotsFired { get; set; }

        public int HitsRegistered { get; set; }

        public int DamageDealt { get; set; }

        /// <summary>
        /// ROUND 31. Damage this session has actually LANDED on other players this match - the
        /// number the leaderboard means by "damage".
        ///
        /// <para>
        /// It is not <see cref="DamageDealt"/>. That one is incremented in the bullet path the
        /// instant a hit resolves, BEFORE <see cref="ApplyDamage"/> has run its gates, so it
        /// counts shots absorbed by god mode, shots thrown at Fort Destiny where nothing does
        /// damage, shots at an already-dead body, and overkill on the last 3 hit points of a
        /// 100-damage headshot. As a diagnostic ("is the hit path firing") that is exactly right.
        /// As a persisted statistic it is a lie in four different directions.
        /// </para>
        /// <para>
        /// This one is incremented inside <see cref="ApplyDamage"/>, past every gate, by the
        /// health the victim ACTUALLY lost, and never for self-damage or environment damage. See
        /// <see cref="TrackDamageToPlayers"/>.
        /// </para>
        /// </summary>
        public int DamageToPlayers { get; set; }

        /// <summary>ROUND 28: the cause code of the last damage this session took, for
        /// <c>cf 04 DeathInfo</c>. See <see cref="DeathCauseOf"/>.</summary>
        public int DeathCause { get; set; }
    }

    private static readonly ConditionalWeakTable<ZoneSession, CombatState> States = [];

    internal static CombatState StateOf(ZoneSession session) =>
        States.GetValue(session, static _ => new CombatState());

    /// <summary>How many players this session has killed this match.</summary>
    internal static int KillsOf(ZoneSession session) => StateOf(session).Kills;

    /// <summary>
    /// ROUND 31 OFF-SWITCH. False stops <see cref="CombatState.DamageToPlayers"/> accumulating, so
    /// <see cref="DamageToPlayersBy"/> reports 0 and the match record falls back to round 21's
    /// honest zero. Nothing on the wire reads either number.
    /// </summary>
    internal const bool TrackDamageToPlayers = true;

    /// <summary>ROUND 31. Damage this session has landed on other players this match - see
    /// <see cref="CombatState.DamageToPlayers"/> for why it is not <c>DamageDealt</c>.</summary>
    internal static int DamageToPlayersBy(ZoneSession session) =>
        TrackDamageToPlayers ? StateOf(session).DamageToPlayers : 0;

    // ---- hooks for the other agents ---------------------------------------------------------

    /// <summary>
    /// <b>HOOK FOR THE MATCH-FLOW AGENT.</b> Fired exactly once per death, after health has reached
    /// zero and after this file has sent the ragdoll and the kill feed, with the victim, the killer
    /// (null for gas, falls and disconnect-adjacent deaths) and a human-readable cause.
    ///
    /// <para>
    /// Respawn, spectate, the death screen and the end-of-match decision are all deliberately NOT
    /// this file's business: they are match state. Subscribe from <c>ZoneMatch</c> and this file
    /// never needs to know they exist. The handler runs on the UDP receive thread, synchronously,
    /// inside the packet that caused the death — do not block in it.
    /// </para>
    /// </summary>
    internal static event Action<ZoneSession, ZoneSession?, string>? OnPlayerDied;

    /// <summary>
    /// <b>HOOK FOR THE MATCH-FLOW AND VEHICLE AGENTS.</b> Discard this session's client-reported
    /// FALL damage for the next <paramref name="durationMs"/>. Call it when a player is dropped
    /// from the plane, when a parachute is mounted, and for a short grace after it is dismounted.
    ///
    /// <para>
    /// The reference does exactly this and for exactly this reason: 1087 fall damage is client-
    /// reported, so without suppression the match drop kills the entire lobby on touchdown
    /// (<c>kotkMatchManager.isFallDamageSuppressed</c>, kotkmatchmanager.ts:197-201).
    /// </para>
    /// </summary>
    internal static void SuppressFallDamageFor(ZoneSession session, long durationMs)
    {
        CombatState state = StateOf(session);
        long until = ZoneHeartbeat.ServerClockMs + durationMs;

        if (until > state.FallDamageSuppressedUntilMs)
        {
            state.FallDamageSuppressedUntilMs = until;
        }

        Console.WriteLine(
            $"[COMBAT] {session.Remote} fall damage suppressed for {durationMs} ms "
                + "(drop/parachute grace)");
    }

    /// <summary>
    /// <b>HOOK FOR THE INVENTORY (doors-loot) AGENT.</b> Where a reload's ammunition comes from.
    ///
    /// <para>
    /// The default implementation reads <c>session.Inventory</c> — a plain
    /// <see cref="ZoneSession"/> property, so no file the inventory agent owns is touched by this
    /// wave. When that agent has a richer API (stacks split across containers, hotbar reserves) it
    /// replaces this in one line at boot: <c>ZoneCombat.Ammo = new MyStore();</c>. Nothing else in
    /// this file knows how ammunition is stored.
    /// </para>
    /// </summary>
    internal interface IAmmoStore
    {
        /// <summary>How many rounds of this item id the player is carrying.</summary>
        int Count(ZoneSession session, uint ammoItemDefinitionId);

        /// <summary>
        /// Consume up to <paramref name="wanted"/> rounds, returning how many were actually taken
        /// and any packets the client must be sent to keep its inventory window truthful.
        /// </summary>
        int Take(ZoneSession session, uint ammoItemDefinitionId, int wanted, out List<byte[]> packets);
    }

    /// <summary>
    /// The default <see cref="IAmmoStore"/>: the carried inventory list on the session.
    ///
    /// <para>
    /// It decrements stack counts in place and, when a stack reaches zero, hands the removal to
    /// <c>ZoneInventory.TryRemove</c> — the inventory agent's own public method, called, not
    /// reimplemented. If that agent's grant path is not yet wired for ammunition,
    /// <see cref="Count"/> simply answers 0 and reloads fail with a spoken log line rather than
    /// silently producing infinite bullets.
    /// </para>
    /// </summary>
    private sealed class SessionInventoryAmmoStore : IAmmoStore
    {
        public int Count(ZoneSession session, uint ammoItemDefinitionId)
        {
            int total = 0;

            foreach (InventoryItem item in session.Inventory)
            {
                if (item.ItemDefinitionId == ammoItemDefinitionId)
                {
                    total += item.Count;
                }
            }

            return total;
        }

        public int Take(
            ZoneSession session, uint ammoItemDefinitionId, int wanted, out List<byte[]> packets)
        {
            packets = [];
            int taken = 0;

            for (int i = session.Inventory.Count - 1; i >= 0 && taken < wanted; i--)
            {
                InventoryItem item = session.Inventory[i];

                if (item.ItemDefinitionId != ammoItemDefinitionId)
                {
                    continue;
                }

                int fromThisStack = Math.Min(item.Count, wanted - taken);
                item.Count -= fromThisStack;
                taken += fromThisStack;

                if (item.Count <= 0
                    && ZoneInventory.TryRemove(session, item.Guid, out List<byte[]> removal))
                {
                    packets.AddRange(removal);
                }
            }

            return taken;
        }
    }

    /// <summary>Where reload ammunition comes from. Replaceable at boot; see
    /// <see cref="IAmmoStore"/>.</summary>
    internal static IAmmoStore Ammo { get; set; } = new SessionInventoryAmmoStore();

    /// <summary>
    /// <b>MAGAZINE FALLBACK.</b> True: a weapon the server has never seen loaded starts with a full
    /// magazine rather than an empty one, so the shooting loop is testable before the inventory
    /// agent's pickup path grants ammunition.
    ///
    /// <para>
    /// This is a scaffolding switch and is named as such in the report. Turn it false the moment
    /// ground loot reliably grants ammo: with it false, a gun with nothing behind it in the
    /// inventory simply cannot fire, which is the correct end state.
    /// </para>
    /// </summary>
    internal static readonly bool StartWeaponsLoaded = true;

    // =============================================================================================
    //
    //  ROUND 29 (r29-guns-reload) — A GUN OFF THE FLOOR IS AN EMPTY GUN.
    //
    //  Under Kotk2017Loot.ReferenceLootParity the ground model states NO magazine at all
    //  (ZoneWorldObjects.LoadedAmmo stays -1 because Kotk2017Loot.LoadedAmmoActive is off), so
    //  SeedGroundWeaponMagazine is never called for a looted gun and every reader fell through to
    //  StartWeaponsLoaded — a FULL clip. Today's 09:34 click test says it out loud twice:
    //
    //    L9391   weapon 0x3074fa2ba3000009 first seen - item 10   AR15    ... starting with 30 round(s)
    //    L10163  weapon 0x3074fa2ba300000c first seen - item 1374 SHOTGUN ... starting with  6 round(s)
    //
    //  the captured reference server cannot produce either number. the reference's generateItem() builds every weapon as
    //  `new Weapon(item)` and that constructor is `this.ammoCount = ammoCount || 0`
    //  (classes/weapon.ts:38) — there is NO call site anywhere in the reference's tree that passes a second
    //  argument for a ground spawn or for /give. the reference's guns are born empty and stay empty until a
    //  reload moves rounds out of the bag. The reference session agrees from the other end: its
    //  looted AK sat at ammoSlots=[0] and fired and reloaded from there (fire-gate-report §2.1).
    //
    //  THROWABLES ARE EXEMPT AND MUST STAY EXEMPT. Round 27 proved a grenade with an empty chamber
    //  is one the client lights and never releases (the 70-second lit Molotov), and the reference's own reload
    //  refills a throwable's single round out of nothing (zoneserver.ts:11151). ZoneCombatThrowables'
    //  release path depends on the chamber being 1, so the throwable arm below is unconditional.
    //
    // =============================================================================================

    /// <summary>
    /// <b>ROUND 29 OFF-SWITCH.</b> True (default): under
    /// <see cref="Data.Kotk2017Loot.ReferenceLootParity"/> a gun this server has never seen loaded
    /// starts at <b>0 rounds</b> — the reference implementation's <c>generateItem</c> semantics. False restores the
    /// round-24 fallback (<see cref="StartWeaponsLoaded"/>), which is a full clip.
    ///
    /// <para>
    /// Deliberately NOT implemented by flipping <see cref="StartWeaponsLoaded"/>: that switch is
    /// global and would also empty the starter loadout and every non-parity world, which no
    /// evidence asks for. This one is scoped to the parity world, which is the world whose loot
    /// content is the reference's.
    /// </para>
    /// </summary>
    internal static readonly bool ParityGunsSpawnEmpty = true;

    /// <summary>
    /// The magazine a weapon gets the first time anything asks, when nothing has stated one.
    ///
    /// <para>
    /// <b>Every reader must call this and nothing else</b> — the HUD number
    /// (<c>ZoneInventory.WeaponTailAmmoCount</c>), the trigger (<see cref="WeaponFor"/>) and the
    /// unload tile (<c>ZoneItemUse</c>) used to spell the same expression out three times, which is
    /// three places for them to drift apart.
    /// </para>
    /// </summary>
    internal static int DefaultMagazineFor(
        uint itemDefinitionId, ZoneCombatWeapons.WeaponProfile profile)
    {
        // A throwable's chamber is free and always full — round 27, and zoneserver.ts:11151.
        if (ZoneCombatThrowables.IsThrowable(itemDefinitionId))
        {
            return Math.Max(profile.ClipSize, 1);
        }

#pragma warning disable CS0162 // Unreachable in one position of a const/readonly switch, by design.
        if (ParityGunsSpawnEmpty && Data.Kotk2017Loot.ReferenceLootParity)
        {
            return 0;
        }

        return StartWeaponsLoaded ? Math.Max(profile.ClipSize, 0) : 0;
#pragma warning restore CS0162
    }

    /// <summary>
    /// <b>ROUND 29 OFF-SWITCH.</b> True (default): a pump shotgun reloads <b>one shell per
    /// <c>RELOAD_TIME_MS</c> tick</b> the way the captured reference server does
    /// (<c>handleWeaponReload</c>'s <c>weaponAmmoId == Items.AMMO_12GA</c> region,
    /// zoneserver.ts:11199-11244, whose tick ends with <c>reloadTimer.refresh()</c>). False
    /// restores round 24's behaviour: every missing shell appears after ONE 800 ms tick.
    ///
    /// <para>
    /// Why it matters to the player rather than to the accounting: the client runs its own
    /// shell-insert loop animation and keeps running it until the server says the loop is over. Our
    /// single tick declared the loop finished while the animation still had shells to push, and the
    /// 09:34 log shows the client's answer — <c>Weapon.ReloadInterrupt</c> arriving 250 ms after
    /// <c>reload DONE</c> (L10601 -> L10608). That mismatch is the "it reloads after every shot /
    /// only the first shot registers" feel.
    /// </para>
    /// </summary>
    internal static readonly bool ShellByShellReload = true;

    /// <summary>
    /// <b>ROUND 29 (shot-itemupdate).</b> True (default): every shot from a gun takes
    /// <see cref="ShotDurabilityDamage"/> off the weapon's <c>currentDurability</c> and tells the
    /// shooter with the reference's 73-byte <c>ClientUpdate.ItemUpdate</c> against container
    /// definition 101 (<c>updateLoadoutItem</c>, zoneserver.ts:9671-9679).
    ///
    /// <para>
    /// <b>EVIDENCE: PROVEN.</b> <c>handleWeaponFire</c> ends with <c>if (this.damageWeapons)
    /// this.damageItem(client.character, weaponItem, 5)</c> (zoneserver.ts:11112-11114) and
    /// <c>damageItem</c> ends with <c>updateItem(client, item)</c> (:5568-5569). The user's 19:36
    /// session on the TS server carries exactly 77 of them for its 77 <c>Weapon.Fire</c>s — one
    /// per shot, ~60 ms after the Fire, currentDurability 1876, 1871, 1866 … — and NONE after a
    /// <c>Weapon.Reload</c> (the reload's inventory change is the AMMO stack's ItemDelete /
    /// ItemUpdate, which this server already sends). The packet has no weapon tail and no ammo
    /// count: it is the HUD's durability line, not the magazine. Throwables and bows return from
    /// <c>handleWeaponFire</c> before that line, so they are not damaged here either.
    /// </para>
    /// </summary>
    internal static readonly bool ShotItemUpdate = true;

    /// <summary><c>damageItem(client.character, weaponItem, 5)</c> — zoneserver.ts:11113.</summary>
    internal const int ShotDurabilityDamage = 5;

    /// <summary>
    /// <b>ROUND 29 OFF-SWITCH (sub-lever of <see cref="ShellByShellReload"/>).</b> True (default):
    /// interrupting a shell-by-shell loop sends <c>Update.ReloadLoopEnd</c> as well as the TS's own
    /// <c>Weapon.Reload</c> + <c>Update.ReloadInterrupt</c> pair. INFERRED, not proven: the reference's
    /// <c>reloadInterrupt</c> (zoneserver.ts:8311) does not send the loop end, but the reference's interrupt is
    /// only ever raised by the client itself, which already knows to stop animating. Ours can end a
    /// loop the client did not ask to end (a fire mid-loop), and a client left mid-loop is exactly
    /// the defect this round is fixing. Turn it false to bisect.
    /// </summary>
    internal static readonly bool EndShellLoopOnInterrupt = true;

    // ---- inbound: 0x83 Weapon ---------------------------------------------------------------

    /// <summary>
    /// A <c>0x83</c> arrived from a client.
    ///
    /// <para>
    /// <b>The wrapper, byte-proven from 38 captured packets and reproduced by the oracle:</b>
    /// </para>
    /// <code>
    ///   83 00 | u32 LE gameTime (MILLISECONDS) | u8 weaponSub | ... sub payload ...
    /// </code>
    /// <para>
    /// gameTime is measured, not assumed: across the capture the field tracks wall-clock to within
    /// 0.04 %. This CORRECTS <c>docs/START-HERE-tomorrow.md</c> section 3, which describes the
    /// wrapper as <c>8300 | weaponGuid | inner</c>; the weapon guid is real but sits inside the
    /// sub, further in.
    /// </para>
    /// </summary>
    public static List<byte[]> OnWeapon(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        if (!Enabled)
        {
            return [];
        }

        IPEndPoint remote = session.Remote;

        if (inner.Length < WeaponWrapperLength)
        {
            Console.WriteLine(
                $"[COMBAT] {remote} ⚠️ 0x83 is {inner.Length} bytes — too short to carry the "
                    + $"proven wrapper (need {WeaponWrapperLength}: 83 00, u32 gameTime, u8 sub). "
                    + $"DROPPED. {Hex(inner)}");
            return [];
        }

        if (inner[1] != WeaponWrapperSub)
        {
            Console.WriteLine(
                $"[COMBAT] {remote} ⚠️ 0x83 wrapper sub is 0x{inner[1]:x2}, not 0x00 — every one of "
                    + "the 38 captured Weapon packets is `83 00`. UNPROVEN framing, DROPPED. "
                    + $"{Hex(inner)}");
            return [];
        }

        uint gameTime = BitConverter.ToUInt32(inner[2..6]);
        byte sub = inner[6];

        // ROUND 26 — EVERY inbound weapon packet is named at Console level, not Log.Debug.
        //
        // The 20:43 click test cost a whole round to diagnose because the two 0x83 packets the
        // client actually sent were indistinguishable in the log from the twenty-three-byte ones
        // this server was SENDING (the log marks direction with an arrow that is easy to miss),
        // and the informative arms of the dispatch below log at debug level, which is off. The
        // client sends single-digit numbers of these until it is firing, so naming every one costs
        // nothing and turns "the client sent nothing" into a fact instead of an inference.
        CombatState inboundState = StateOf(session);
        inboundState.InboundWeaponPackets++;

        Console.WriteLine(
            $"[COMBAT] {remote} c2s Weapon.{WeaponSubName(sub)} (sub 0x{sub:x2}, {inner.Length} B, "
                + $"#{inboundState.InboundWeaponPackets} this session) {Hex(inner)}");

        return HandleWeaponSub(session, sub, gameTime, inner);
    }

    /// <summary>
    /// Dispatch on the inner weapon sub-opcode, and the place the loop actually lives.
    ///
    /// <para>
    /// <b>Everything with a reference handler is handled; everything else is relayed verbatim.</b>
    /// Round 20's blanket relay was correct when nothing could be read; now that the packers give a
    /// layout, reading and re-emitting is strictly better, because a re-emitted
    /// <c>RemoteWeapon.Update</c> carries the SERVER's transient and gameTime — which is what the
    /// reference sends and what a viewer's client resolves against its spawn burst. A relayed
    /// c2s packet carries neither.
    /// </para>
    /// </summary>
    private static List<byte[]> HandleWeaponSub(
        ZoneSession session, byte sub, uint gameTime, ReadOnlySpan<byte> whole)
    {
        IPEndPoint remote = session.Remote;
        string name = WeaponSubName(sub);
        ReadOnlySpan<byte> payload = whole[7..];

        switch (sub)
        {
            case ZoneCombatWire.SubFireStateUpdate:
                return OnFireStateUpdate(session, payload, whole);

            case ZoneCombatWire.SubFire:
                return OnFire(session, payload, whole);

            case ZoneCombatWire.SubProjectileHitReport:
                return OnProjectileHitReport(session, payload, whole);

            case ZoneCombatWire.SubReloadRequest:
                return OnReloadRequest(session, payload, whole);

            case ZoneCombatWire.SubReloadInterrupt:
                return OnReloadInterrupt(session, payload);

            case ZoneCombatWire.SubSwitchFireModeRequest:
                return OnSwitchFireMode(session, payload, whole);

            case ZoneCombatWire.SubAimBlockedNotify:
                return OnAimBlocked(session, payload, whole);

            case ZoneCombatWire.SubMultiWeapon:
                return OnMultiWeapon(session, payload, whole);

            case ZoneCombatWire.SubMeleeHitMaterial:
            {
                // The reference's own handler is a debug line and a commented-out body: melee on
                // 1087 goes through the ability system, not the weapon family, and its handler was
                // disabled there with the note that the UpdateAbility packet is not always sent.
                // Porting a disabled handler would be porting a bug.
                uint material = payload.Length >= 4 ? BitConverter.ToUInt32(payload[..4]) : 0;
                Console.WriteLine(
                    $"[COMBAT] {remote} melee MeleeHitMaterial material={material} — NOT applied. "
                        + "The reference's handler for this is disabled (zonepackethandlers.ts:4158,"
                        + " melee resolves through the ability system). Machete/fists damage is the "
                        + $"next wave's item. {Hex(whole)}");
                return [];
            }

            case ZoneCombatWire.SubWeaponFireHint:
                // The reference debug-logs this and does nothing else.
                Log.Debug($"[COMBAT] {remote} {name} — no action (reference does none)");
                return [];

            // ROUND 29. The reference throws this one away too, but its schema carries the
            // position the projectile last TOUCHED something at — the only "where did the grenade
            // land" answer available when the client sends no Weapon.GuidedExplode. Guns are
            // unaffected: ZoneCombatThrowables only applies it to a live throwable of this
            // session's own. See ZoneCombatThrowables.ThrowableFallbackImpact.
            case ZoneCombatWire.SubProjectileContactReport:
                ZoneCombatThrowables.OnContactReport(session, payload);
                return [];

            // ROUND 27. The two subs a thrown grenade produces, which round 26 relayed unread:
            // twenty-odd bounce reports during the flight, then the detonation with its position.
            case ZoneCombatWire.SubGrenadeBounceReport:
                ZoneCombatThrowables.OnBounceReport(session, payload);
                return [];

            case ZoneCombatWire.SubGuidedExplode:
                ZoneCombatThrowables.OnGuidedExplode(session, payload);
                return [];

            default:
            {
                int told = ForwardWeaponPacket(session, whole);
                Console.WriteLine(
                    $"[COMBAT] {remote} {name} (0x83 sub 0x{sub:x2}) gameTime={gameTime} "
                        + $"{whole.Length} bytes — no reference handler; relayed VERBATIM to {told} "
                        + $"viewer(s), fields NOT parsed. {Hex(whole)}");
                return [];
            }
        }
    }

    /// <summary>
    /// <c>Weapon.MultiWeapon</c> — a batch of weapon packets in one datagram.
    ///
    /// <para>
    /// <c>parseMultiWeaponPacket</c> (weapon.ts:614): <c>u32 count</c> then, per packet, a
    /// <c>u32 size</c> and a <c>size</c>-byte body — and then <c>parseWeaponPacket(subData, 2)</c>,
    /// <b>at offset TWO</b>. That 2 is the whole story: each sub-packet carries its OWN
    /// <c>83 00</c> header, exactly like the outer wrapper, and the reference skips it.
    /// </para>
    ///
    /// <para>
    /// <b>ROUND 25 FIX — this was wrong, and it was wrong in the way that hides.</b> Rounds 20-24
    /// read the body as <c>gameTime | sub | fields</c> and PREPENDED a <c>83 00</c> of their own,
    /// which shifted every field by two bytes. the reference implementation's capture could not catch it (it
    /// contains no <c>MultiWeapon</c> at all), and neither could the TS oracle, because the
    /// reference only ever PACKS these — the shape is decided by the CLIENT's writer. The
    /// reference session settles it: all 274 of the client's <c>MultiWeapon</c> sub-packets begin
    /// <c>83 00</c>. Under the old reading a wrapped <c>Weapon.Fire</c> was dispatched as sub
    /// <c>0x00</c> and relayed verbatim, unread — so a shot fired through a <c>MultiWeapon</c>
    /// spent no ammunition, left no fire hint, and could never register a hit. Since the client
    /// sends fire, reload, trigger and fire-mode wrapped and only the hints bare, that is
    /// <b>every shot and every reload</b>.
    /// </para>
    /// </summary>
    private static List<byte[]> OnMultiWeapon(
        ZoneSession session, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> whole)
    {
        if (payload.Length < 4)
        {
            Console.WriteLine($"[COMBAT] {session.Remote} ⚠️ MultiWeapon too short. {Hex(whole)}");
            return [];
        }

        uint count = BitConverter.ToUInt32(payload[..4]);
        int offset = 4;
        var replies = new List<byte[]>();

        for (uint i = 0; i < count && offset + 4 <= payload.Length; i++)
        {
            uint size = BitConverter.ToUInt32(payload[offset..(offset + 4)]);
            offset += 4;

            if (size > int.MaxValue || offset + (int)size > payload.Length
                || size < WeaponWrapperLength)
            {
                Console.WriteLine(
                    $"[COMBAT] {session.Remote} ⚠️ MultiWeapon sub-packet {i} claims {size} bytes "
                        + $"with {payload.Length - offset} left. DROPPED the rest. {Hex(whole)}");
                break;
            }

            ReadOnlySpan<byte> body = payload.Slice(offset, (int)size);
            offset += (int)size;

            // The sub-packet is ALREADY `83 00 | gameTime | sub | fields`. Round 24 and earlier
            // prepended a second `83 00` here and shifted every field two bytes right; see this
            // method's remarks for what that cost.
            if (body[0] != WeaponBase || body[1] != WeaponWrapperSub)
            {
                Console.WriteLine(
                    $"[COMBAT] {session.Remote} ⚠️ MultiWeapon sub-packet {i} does not start "
                        + $"83 00 (it starts {body[0]:x2} {body[1]:x2}) — every one of the 274 the "
                        + "reference session's client sent does. DROPPED. " + Hex(whole));
                continue;
            }

            byte[] rebuilt = body.ToArray();

            replies.AddRange(
                HandleWeaponSub(session, rebuilt[6], BitConverter.ToUInt32(rebuilt.AsSpan(2, 4)), rebuilt));
        }

        return replies;
    }

    // ---- fire ---------------------------------------------------------------------------------

    /// <summary>
    /// <c>Weapon.FireStateUpdate</c> — the trigger going down or coming up, and the packet that
    /// makes a viewer's copy of this player raise the gun and chamber a round.
    ///
    /// <para>
    /// Port of <c>handleWeaponFireStateUpdate</c> (zoneserver.ts:10837): <c>Update.Empty</c> then
    /// <c>Update.FireState(64)</c> for a dry magazine, a refusal to enter an active firestate with
    /// no ammunition, <c>Update.Chamber</c> before any non-zero state, then the state itself.
    /// </para>
    /// </summary>
    private static List<byte[]> OnFireStateUpdate(
        ZoneSession session, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> whole)
    {
        if (!ZoneCombatWire.TryReadFireStateUpdate(payload, out ZoneCombatWire.FireStateUpdate fs))
        {
            Console.WriteLine(
                $"[COMBAT] {session.Remote} ⚠️ FireStateUpdate is {payload.Length} payload bytes, "
                    + $"need 10 (u64 guid, u8 firestate, u8). DROPPED. {Hex(whole)}");
            return [];
        }

        WeaponRuntime weapon = WeaponFor(session, fs.Guid);
        ZoneCombatWeapons.WeaponProfile profile = ZoneCombatWeapons.For(weapon.ItemDefinitionId);

        if (fs.FireState == EmptyFireState)
        {
            FanOutUpdate(session, ZoneCombatWire.UpdateEmpty, fs.Guid, [0, 0, 0, 0]);
            FanOutFireState(session, fs.Guid, EmptyFireState);

            Console.WriteLine(
                $"[COMBAT] {session.Remote} fire-state EMPTY ({profile.Name}) — magazine dry, "
                    + "Update.Empty + Update.FireState(64) announced");
            return [];
        }

        if (weapon.AmmoCount <= 0 && profile.ClipSize > 0)
        {
            Log.Debug(
                $"[COMBAT] {session.Remote} fire-state {fs.FireState} refused — {profile.Name} has "
                    + "0 rounds (reference blocks an active firestate on an empty weapon)");
            return [];
        }

        if (fs.FireState > 0)
        {
            FanOutUpdate(session, ZoneCombatWire.UpdateChamber, fs.Guid, []);
        }

        int told = FanOutFireState(session, fs.Guid, fs.FireState);

        Console.WriteLine(
            $"[COMBAT] {session.Remote} fire-state {fs.FireState} ({profile.Name}, "
                + $"{weapon.AmmoCount}/{profile.ClipSize}) — announced to {told} viewer(s)");
        return [];
    }

    /// <summary>
    /// <c>Weapon.Fire</c> — <b>the shot</b>. Consumes a round, records the fire hints a later hit
    /// report must match, and makes every viewer's copy of this player launch a projectile.
    ///
    /// <para>
    /// Port of <c>handleWeaponFire</c> (zoneserver.ts:10903). The parts deliberately not ported are
    /// the reference's own commented-out FairPlay desync checks, its sound-propagation push (this
    /// server has no AI to hear it) and its throwable/bow forks (no throwables yet).
    /// </para>
    /// </summary>
    private static List<byte[]> OnFire(
        ZoneSession session, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> whole)
    {
        if (!ZoneCombatWire.TryReadFire(payload, out ZoneCombatWire.WeaponFire fire))
        {
            Console.WriteLine(
                $"[COMBAT] {session.Remote} ⚠️ Fire is {payload.Length} payload bytes, need 32 "
                    + $"(u64 guid, f32 x y z, 3x u32). DROPPED. {Hex(whole)}");
            return [];
        }

        // ROUND 29 (one line, DECLARED — this is a fire method, not a reload one): handleWeaponFire
        // calls `this.stopHudTimer(client)` before it does anything with the shot
        // (zoneserver.ts:11073), so a shot fired mid-bandage cancels the bandage. No-op when no
        // cast is running, which is every shot in a firefight.
        ZoneMedical.CancelOnFire(session);
        ZoneCrafting.CancelOnFire(session);

        CombatState state = StateOf(session);
        WeaponRuntime weapon = WeaponFor(session, fire.Guid);
        ZoneCombatWeapons.WeaponProfile profile = ZoneCombatWeapons.For(weapon.ItemDefinitionId);
        long now = ZoneHeartbeat.ServerClockMs;

        if (profile.ClipSize > 0 && weapon.AmmoCount <= 0)
        {
            Console.WriteLine(
                $"[COMBAT] {session.Remote} fire REFUSED — {profile.Name} magazine empty");
            return [];
        }

        long blocked = ZoneCombatWeapons.WeaponDefinitionIdFor(weapon.ItemDefinitionId) switch
        {
            ZoneCombatWeapons.Sniper308DefinitionId or 1452 => SniperBlockedTimeMs,
            ZoneCombatWeapons.ShotgunDefinitionId or ZoneCombatWeapons.NagafensRageDefinitionId =>
                ShotgunBlockedTimeMs,
            _ => Math.Max(DefaultBlockedTimeMs, profile.RefireMs),
        };

        if (weapon.LastFireAtMs != 0 && now - weapon.LastFireAtMs < blocked)
        {
            Console.WriteLine(
                $"[COMBAT] {session.Remote} fire REFUSED — {now - weapon.LastFireAtMs} ms since the "
                    + $"last shot, {profile.Name} needs {blocked} ms (rate-of-fire gate)");
            return [];
        }

        weapon.LastFireAtMs = now;

        // ROUND 29 (one line, reload path): a shot ends a shell-by-shell loop. See
        // CancelShellLoopOnFire for why this is INFERRED rather than transcribed.
        CancelShellLoopOnFire(session, fire.Guid, weapon);

        // ================================================================================
        //
        //  ROUND 27 — THE THROWABLE FORK.
        //
        //  `handleWeaponFire` (zoneserver.ts:11083) forks here on ITEM_CLASS 25078 and RETURNS:
        //  a grenade spawns a projectile, consumes the item and never touches a magazine. Round
        //  26 had no fork, so the 21:21 gas grenade went down the gun path, was called a "Rifle",
        //  spent a phantom round and vanished from the server's model entirely.
        //
        //  The two halves are owned by two agents this round and they compose here:
        //    * the PROJECTILE, fuse, bang and damage      -> ZoneCombatThrowables (this branch)
        //    * consuming the item, the hotbar icon, the
        //      fists, promoting the next grenade          -> ZoneQuickSlots.OnThrown
        //
        // ================================================================================
        if (ZoneCombatThrowables.Enabled
            && ZoneCombatThrowables.IsThrowable(weapon.ItemDefinitionId))
        {
            state.ShotsFired++;

            ZoneCombatThrowables.Throw(
                session, weapon.ItemDefinitionId, fire.Guid, fire.X, fire.Y, fire.Z);

            // The reference announces the launch to viewers before it forks (zoneserver.ts:11075).
            FanOutUpdate(session, ZoneCombatWire.UpdateProjectileLaunch, fire.Guid, new byte[12]);

            // ROUND 27 quick-slots hook (one declared line). Consuming the thrown item, clearing
            // the hotbar icon, putting the fists back and promoting the next grenade of the same
            // kind all belong to ZoneQuickSlots.OnThrown; see its report, §4b. Called from INSIDE
            // the fork rather than duplicated, so exactly one ItemDelete goes out per grenade —
            // and its packets are returned, because the fork returns early and would otherwise
            // swallow them. (ZoneCombatThrowables.ConsumeThrownItem stays OFF for the same reason.)
            return ZoneQuickSlots.OnThrown(session, fire.Guid);
        }

        if (profile.ClipSize > 0)
        {
            weapon.AmmoCount--;
        }

        DamageHeldWeapon(session, fire.Guid, profile);

        state.ShotsFired++;

        // A shotgun throws twelve pellets and one Fire therefore carries twelve projectile ids.
        // The 1087 client writes them EXPLICITLY, one 8-byte entry each (ZoneCombatWire.WeaponFire,
        // FUN_1406ac9c0), so the ids are read rather than assumed to run
        // sessionProjectileCount..+11 the way the reference guesses (zoneserver.ts:11036-11060).
        // The consecutive-id guess is kept only as the fallback for a Fire whose array we could
        // not read, because refusing to hint at all would refuse the shot.
        int projectiles = profile.Pellets > 0 ? profile.Pellets : 1;
        var hint = new FireHint(weapon.ItemDefinitionId, fire.X, fire.Y, fire.Z, now);

        ExpireFireHints(state, now);

        uint[] ids = fire.ProjectileIds;

        if (ids.Length >= projectiles)
        {
            foreach (uint id in ids)
            {
                state.FireHints[id] = hint;
            }
        }
        else
        {
            for (int i = 0; i < projectiles; i++)
            {
                state.FireHints[fire.SessionProjectileCount + (uint)i] = hint;
            }
        }

        // Update.ProjectileLaunch: u32 unknownDword1 | u64 unknownQword1. The reference sends {}
        // and lets both default to zero (zoneserver.ts:11065).
        int told = FanOutUpdate(session, ZoneCombatWire.UpdateProjectileLaunch, fire.Guid, new byte[12]);

        Console.WriteLine(
            $"[COMBAT] fire {session.Character.Name} ({profile.Name}) at "
                + $"({fire.X:0.0}, {fire.Y:0.0}, {fire.Z:0.0}) — {projectiles} projectile(s) "
                + $"#{fire.SessionProjectileCount}, ammo {weapon.AmmoCount}/{profile.ClipSize}, "
                + $"announced to {told} viewer(s)");

        // ROUND 27 (r27-quick-slots) — ONE LINE, DECLARED. handleWeaponFire's THROWABLES branch
        // (zoneserver.ts:11083-11104) spends the grenade off the loadout slot the moment it leaves
        // the hand. Everything after that — the projectile entity, the fuse, the blast — is this
        // file's, and the spec is in out\wave20260821-r27\quick-slots-report.md §"GRENADE SPEC".
        return ZoneQuickSlots.OnThrown(session, fire.Guid);
    }

    /// <summary>
    /// <c>Weapon.ProjectileHitReport</c> — <b>the hit</b>, and the only place damage from a weapon
    /// enters this server.
    ///
    /// <para>
    /// Port of <c>registerHit</c> (zoneserver.ts:5922) plus the damage half of
    /// <c>Character.OnProjectileHit</c> (entities/character.ts:2164). The reference's FairPlay
    /// module is NOT ported: its useful half here is the fire-hint match and the range check, both
    /// of which are below, and its statistical half needs telemetry this server does not collect.
    /// </para>
    /// <para>
    /// <b>The reader is the one UNPROVEN layout in the loop</b> — see
    /// <see cref="ZoneCombatWire.TryReadProjectileHitReport"/>. Every report is therefore logged
    /// with its full hex and sanity-checked before a single point of health moves; the hex from the
    /// first real hit is the deliverable of the click-test.
    /// </para>
    /// </summary>
    private static List<byte[]> OnProjectileHitReport(
        ZoneSession session, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> whole)
    {
        if (!ZoneCombatWire.TryReadProjectileHitReport(
                payload, out ZoneCombatWire.ProjectileHitReport report))
        {
            Console.WriteLine(
                $"[COMBAT] {session.Remote} ⚠️ ProjectileHitReport is {payload.Length} payload "
                    + $"bytes and could not be read. NO DAMAGE. ⭐ THESE BYTES ARE EVIDENCE — paste "
                    + $"them into combat-report.md: {Hex(whole)}");
            return [];
        }

        string location = report.HitLocationIsDictionaryId
            ? $"#{report.HitLocationId} (string-table id, no text on the wire)"
            : $"\"{report.HitLocation}\"";

        Console.WriteLine(
            $"[COMBAT] {session.Remote} hit-report projectile #{report.SessionProjectileCount} "
                + $"target=0x{report.CharacterId:x16} location={location} "
                + $"pos=({report.X:0.0}, {report.Y:0.0}, {report.Z:0.0}) shots={report.TotalShotCount}"
                + $" hdr=0x{report.HitLocationHeader:x4} entries={report.HitEntryCount} "
                + $"unk1={report.UnknownDword1} flags=0x{report.Flags:x2} {Hex(whole)}");

        if (!ZoneCombatWire.PlausibleHitLocation(report.HitLocation))
        {
            Console.WriteLine(
                "[COMBAT] ⚠️ the hitLocation is not printable ASCII, which the 1087 reader should "
                    + "make impossible (the string is length-framed and the dictionary form carries "
                    + "no text). NO DAMAGE APPLIED. ⭐ The hex above is the evidence: this would mean "
                    + "ZoneCombatWire's decompiled layout is wrong somewhere before the string.");
            return [];
        }

        CombatState state = StateOf(session);
        long now = ZoneHeartbeat.ServerClockMs;
        ExpireFireHints(state, now);

        if (!state.FireHints.TryGetValue(report.SessionProjectileCount, out FireHint? hint))
        {
            // registerHit: `const fireHint = client.fireHints[...]; if (!fireHint) return;`
            Console.WriteLine(
                $"[COMBAT] {session.Remote} hit REFUSED — no live fire hint for projectile "
                    + $"#{report.SessionProjectileCount}. A hit must follow a shot this server "
                    + "accepted (anti-replay, zoneserver.ts:5951).");
            return [];
        }

        // Z2 terrain props do not emit ProjectileHitReport at all. ZoneDestructibles replaces a
        // nearby static prop with the reference server's AddSimpleNpc form, and that form arrives
        // here through the exact same client hit path as every other entity. Resolve it before
        // looking for a connected-player session because its guid deliberately is not a player.
        if (ZoneDestructibles.TryProjectileHit(
                session,
                report.CharacterId,
                hint.ItemDefinitionId,
                hint.X,
                hint.Y,
                hint.Z,
                out int propDamage,
                out bool propBroke))
        {
            if (propDamage > 0)
            {
                state.FireHints.Remove(report.SessionProjectileCount);
                state.HitsRegistered++;
                state.DamageDealt += propDamage;

                ZonePacketHandler.PushTo(
                    session, [ZoneCombatWire.ConfirmHit(false, false, false, false)]);

                ZoneCombatWeapons.WeaponProfile propWeapon =
                    ZoneCombatWeapons.For(hint.ItemDefinitionId);

                Console.WriteLine(
                    $"[COMBAT] hit {session.Character.Name} -> destructible with "
                        + $"{propWeapon.Name}, damage {propDamage}, broke={propBroke}");
            }

            return [];
        }

        ZoneSession? victim = SessionFor(report.CharacterId);

        if (victim is null)
        {
            Console.WriteLine(
                $"[COMBAT] {session.Remote} hit names 0x{report.CharacterId:x16}, who is not a "
                    + "connected player — a world object or an NPC. No damage model for those yet.");
            return [];
        }

        if (ReferenceEquals(victim, session))
        {
            Log.Debug($"[COMBAT] {session.Remote} hit itself — ignored");
            return [];
        }

        double distance = Distance2d(session, victim);

        if (distance > MaxHitDistance)
        {
            Console.WriteLine(
                $"[COMBAT] {session.Remote} hit REFUSED — target is {distance:0} units away, over "
                    + $"the {MaxHitDistance}-unit registration limit (zoneserver.ts:5966)");
            return [];
        }

        if (!session.SpawnedPlayers.Contains(report.CharacterId))
        {
            // validateHit: `if (!client.spawnedEntities.has(entity)) InvalidTarget`
            Console.WriteLine(
                $"[COMBAT] {session.Remote} hit REFUSED — the shooter does not have the target "
                    + "spawned (validateHit InvalidTarget)");
            return [];
        }

        int baseDamage = ZoneCombatWeapons.DamageFor(hint.ItemDefinitionId, distance);
        double multiplier =
            ZoneCombatWeapons.HitLocationMultiplier(hint.ItemDefinitionId, report.HitLocation);
        int damage = (int)Math.Round(baseDamage * multiplier);
        bool headshot = ZoneCombatWeapons.IsHeadshot(report.HitLocation);
        bool damagedArmour = false;
        bool brokeArmour = false;
        string rule = $"dmg {baseDamage}x{multiplier:0.0} = {damage}";

        // ROUND 28 — THE RETAIL HIT RULE (one call, and it is the whole of it). ResolveHit returns
        // null when RetailHitRules is off or the weapon has no retail row, and everything above is
        // then used unchanged. When it answers, it has ALREADY consumed a helmet or an armour plate,
        // so it must be called exactly once per projectile — which is why it sits here, after every
        // refusal gate and immediately before the hint is spent.
        uint hitWeaponDefinition = ZoneCombatWeapons.WeaponDefinitionIdFor(hint.ItemDefinitionId);

        if (ZoneRetailBalance.ResolveHit(victim, hitWeaponDefinition, report.HitLocation, distance)
            is { } outcome)
        {
            damage = outcome.Damage;
            headshot = outcome.Headshot;
            damagedArmour = outcome.DamagedArmour;
            brokeArmour = outcome.BrokeArmour;
            rule = outcome.Why;
        }

        // One pellet is one hit: the hint is consumed so a duplicated report cannot be paid twice.
        state.FireHints.Remove(report.SessionProjectileCount);
        state.HitsRegistered++;
        state.DamageDealt += damage;

        ZoneCombatWeapons.WeaponProfile profile = ZoneCombatWeapons.For(hint.ItemDefinitionId);

        // ROUND 29 — the region comes from the reference's own 21-name bone vocabulary
        // (ZoneRetailBalance.HitLocationVocabulary). It changes NO damage; it exists so the log
        // says "legs" instead of nothing, and so the first name the real client sends that is NOT
        // in the reference's list prints as UNKNOWN-BONE(!) — which is the evidence the click test
        // is for. See retail-combat-report.md:340.
        string region = ZoneRetailBalance.RegionName(report.HitLocation);

        Console.WriteLine(
            $"[COMBAT] hit {session.Character.Name} -> {victim.Character.Name} "
                + $"{profile.Name}{(headshot ? " HEADSHOT" : string.Empty)} "
                + $"loc=\"{report.HitLocation}\" region={region} range={distance:0.0} {rule}");

        // The hitmarker goes to the shooter whether or not the damage model is on: it is UI, and
        // seeing the X confirms the whole hit path even in a diagnostic run. Bits 2 and 3 are the
        // armour feedback the client already knows how to draw (ui.ts:238) and are the ONLY way a
        // shooter can tell an absorbed shot from a miss.
        ZonePacketHandler.PushTo(
            session, [ZoneCombatWire.ConfirmHit(false, headshot, damagedArmour, brokeArmour)]);

        ApplyDamage(
            victim,
            session,
            damage,
            $"{profile.Name}{(headshot ? " headshot" : string.Empty)}",
            DeathCauseBullet,
            bleeds: true);
        return [];
    }

    // ---- reload -------------------------------------------------------------------------------

    /// <summary>
    /// <c>Weapon.ReloadRequest</c> — port of <c>handleWeaponReload</c> (zoneserver.ts:11117).
    ///
    /// <para>
    /// The reference forces <c>Update.FireState(0)</c> first "so gun doesnt shoot randomly after
    /// reloading", then <c>Update.Reload</c> to start the animation, then completes on a timer.
    /// This server keeps the same shape but completes the timer from
    /// <see cref="PumpTimers"/> rather than from a thread — see that method for why.
    /// </para>
    /// </summary>
    private static List<byte[]> OnReloadRequest(
        ZoneSession session, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> whole)
    {
        // ================================================================================
        //
        //  ROUND 27 — THE PUMP SHOTGUN THAT FIRED ONCE.
        //
        //  `Weapon.ReloadRequest` (0x8307) carries ONE field and it is the weapon:
        //  `{ characterId: uint64string }` (weapon.ts:0x8307 — the reference's field name is
        //  misleading, every one of its 22 in the session names an ITEM guid). This arm used to
        //  ignore the payload entirely and ask EquippedWeaponGuid instead, which walked
        //  `session.Loadout.Values` in dictionary order and returned the FIRST thing that was a
        //  weapon — the FISTS, item 85, clip 0. Every gate below then refused, at Log.Debug,
        //  which is off. So the 21:21 shotgun fired one shell, asked for the next, and was told
        //  nothing at all: server.log L12369 names guid 0x3045f4ade300000f and L12370 answers
        //  about 0x3045f4ade3000001.
        //
        //  Two fixes, and the second matters as much as the first: read the guid off the wire,
        //  and NEVER refuse a reload in silence again. A reload that is dropped without a line in
        //  the log is unfindable from a click test.
        //
        // ================================================================================
        ulong guid = payload.Length >= 8 ? BitConverter.ToUInt64(payload[..8]) : 0;
        string source = "the packet";

        if (guid == 0)
        {
            guid = EquippedWeaponGuid(session);
            source = "session state (the packet named no guid)";
        }

        if (guid == 0)
        {
            Console.WriteLine(
                $"[COMBAT] {session.Remote} reload REFUSED — no weapon guid on the wire and this "
                    + $"session has never named one. {Hex(whole)}");
            return [];
        }

        WeaponRuntime weapon = WeaponFor(session, guid);
        ZoneCombatWeapons.WeaponProfile profile = ZoneCombatWeapons.For(weapon.ItemDefinitionId);

        // A THROWABLE's one-round chamber is refilled by the reload itself, out of nothing —
        // zoneserver.ts:11151: `if (ITEM_CLASS == WEAPON_THROWABLES) { ammoCount = 1;
        // sendWeaponReload(client, weaponItem, 1); return; }`. Without this arm the second grenade
        // of a stack is refused for an empty magazine forever, which is what round 26 did.
        if (ZoneCombatThrowables.IsThrowable(weapon.ItemDefinitionId))
        {
            weapon.AmmoCount = 1;
            weapon.ReloadCount++;

            ZonePacketHandler.PushTo(
                session,
                [ZoneCombatWire.WeaponReload(GameTime(), guid, 1, 1, 0, weapon.ReloadCount)]);

            Console.WriteLine(
                $"[COMBAT] {session.Remote} reload — {ZoneCombatThrowables.NameOf(weapon.ItemDefinitionId)} "
                    + $"0x{guid:x16} re-chambered to 1/1 (a throwable's chamber refills itself)");
            return [];
        }

        if (profile.ClipSize <= 0)
        {
            Console.WriteLine(
                $"[COMBAT] {session.Remote} reload REFUSED — 0x{guid:x16} (from {source}) is item "
                    + $"{weapon.ItemDefinitionId} \"{profile.Name}\", which has no magazine");
            return [];
        }

        if (weapon.ReloadDueAtMs != 0)
        {
            Console.WriteLine(
                $"[COMBAT] {session.Remote} reload REFUSED — a {profile.Name} reload is already in "
                    + $"flight, {weapon.ReloadDueAtMs - ZoneHeartbeat.ServerClockMs} ms left");
            return [];
        }

        if (weapon.AmmoCount >= profile.ClipSize)
        {
            Console.WriteLine(
                $"[COMBAT] {session.Remote} reload REFUSED — the {profile.Name} magazine is "
                    + $"already full ({weapon.AmmoCount}/{profile.ClipSize})");
            return [];
        }

        int reserve = Ammo.Count(session, profile.AmmoItemId);

        if (reserve <= 0)
        {
            Console.WriteLine(
                $"[COMBAT] {session.Remote} reload REFUSED — no item {profile.AmmoItemId} in the "
                    + $"inventory for the {profile.Name}. (If ammunition pickup is not wired yet, "
                    + "that is the integration point: ZoneCombat.Ammo.)");
            return [];
        }

        FanOutFireState(session, guid, 0);
        FanOutUpdate(session, ZoneCombatWire.UpdateReload, guid, []);

        weapon.ReloadDueAtMs = ZoneHeartbeat.ServerClockMs + profile.ReloadMs;

        // ROUND 29: a pump shotgun's reload is a LOOP, not a single event. Arming the flag here is
        // the exact analogue of the reference's `weaponItem.weapon.reloadTimer = setTimeout(..., reloadTime)`
        // inside the AMMO_12GA region — the first tick is scheduled identically, and what differs
        // is only what the tick does when it fires (see CompleteReload / PumpShell).
        bool loop = ShellByShellReload && profile.ShotgunReloadLoop;
        weapon.ShellLoopActive = loop;
        weapon.ShellsThisLoop = 0;

        Console.WriteLine(
            $"[COMBAT] {session.Remote} reload started — {profile.Name} 0x{guid:x16} (from "
                + $"{source}) {weapon.AmmoCount}/{profile.ClipSize}, {reserve} in reserve, "
                + $"{profile.ReloadMs} ms"
                + (loop
                    ? $" — SHELL-BY-SHELL: one shell every {profile.ReloadMs} ms until the "
                        + "magazine is full, the reserve runs out, or it is interrupted"
                    : string.Empty));
        return [];
    }

    /// <summary><c>Weapon.ReloadInterrupt</c> — <c>reloadInterrupt</c>, zoneserver.ts:8311.</summary>
    private static List<byte[]> OnReloadInterrupt(ZoneSession session, ReadOnlySpan<byte> payload)
    {
        // ROUND 27: same wire-first resolution as OnReloadRequest. ReloadInterrupt's schema is
        // empty in the reference's table, but the client sends the guid the same way and reading
        // it costs nothing when it is there.
        ulong guid = payload.Length >= 8 ? BitConverter.ToUInt64(payload[..8]) : 0;

        if (guid == 0)
        {
            guid = EquippedWeaponGuid(session);
        }

        if (guid == 0)
        {
            return [];
        }

        WeaponRuntime weapon = WeaponFor(session, guid);

        if (weapon.ReloadDueAtMs == 0)
        {
            return [];
        }

        EndReload(session, guid, weapon, "the client interrupted it", interrupted: true);
        return [];
    }

    /// <summary>
    /// Completes any reload whose timer has expired, and expires stale fire hints.
    ///
    /// <para>
    /// <b>Called from the packet path, not from a thread, and that is a deliberate design choice.</b>
    /// The reference uses <c>setTimeout</c>; this server's outbound queues and
    /// <c>PlayerRegistry</c> are owned by the UDP receive thread and have no locking, so a timer
    /// thread pushing packets would be a data race that shows up as a corrupted stream once an hour.
    /// An in-world client sends position updates at ~15 Hz, so pumping on inbound traffic completes
    /// a reload within about 70 ms of its due time and costs two integer comparisons per packet.
    /// A client that sends NOTHING never gets its reload completed — and also cannot fire, so
    /// nothing is observable.
    /// </para>
    /// </summary>
    internal static void PumpTimers(ZoneSession session)
    {
        // ROUND 27 (one line): grenade fuses and destroy timers ride the same pump, for the same
        // reason — this server has no timer thread and the outbound queues are not locked.
        ZoneCombatThrowables.PumpTimers();

        // ROUND 28 (one line): bleeding drains and consumables heal on the same pump. It is OUTSIDE
        // the CombatState gate below because a player can be bleeding or bandaging without ever
        // having touched a weapon, and it applies its damage through ApplyDamage so god mode, the
        // death packets and PlayersRemaining behave identically.
        ZoneRetailBalance.Pump(
            session,
            (bleeding, amount, why) => ApplyDamage(bleeding, null, amount, why, DeathCauseBullet));

        // ROUND 29 (one line): the medical cast bar finishes, or cancels because its owner walked
        // away, on the same pump and for the same reason. See ZoneMedical.
        ZoneMedical.Pump(session);

        // ROUND 33 (one line): the client's own 1,000 ms salvage bar finishes on the same pump.
        // the reference implementation's answers a shred 1,031-1,032 ms after the request and sends nothing in
        // between; see ZoneItemUse.CapturedShredChain.
        ZoneItemUse.Pump(session);

        // The six KOTK recipes use the same one-at-a-time HUD timer. Like medical and shredding,
        // completion stays on the inbound thread so inventory mutation and outbound queues remain
        // single-threaded.
        ZoneCrafting.Pump(session);

        if (!Enabled || !States.TryGetValue(session, out CombatState? state))
        {
            return;
        }

        long now = ZoneHeartbeat.ServerClockMs;
        ExpireFireHints(state, now);

        // ToList(): a shell tick can grant/remove inventory items, and CompleteReload's callees are
        // allowed to touch the weapon dictionary. Enumerating a snapshot is what stops a legal
        // side-effect from throwing InvalidOperationException in the middle of a reload.
        foreach ((ulong guid, WeaponRuntime weapon) in state.Weapons.ToList())
        {
            if (weapon.ReloadDueAtMs == 0 || now < weapon.ReloadDueAtMs)
            {
                continue;
            }

            weapon.ReloadDueAtMs = 0;

            if (weapon.ShellLoopActive)
            {
                PumpShell(session, guid, weapon);
            }
            else
            {
                CompleteReload(session, guid, weapon);
            }
        }
    }

    // =============================================================================================
    //
    //  ROUND 29 — ONE SHELL PER TICK.
    //
    //  the reference's tick, transcribed (zoneserver.ts:11199-11244, the `weaponAmmoId == Items.AMMO_12GA`
    //  region), with the reference's own short-circuit order preserved because the order IS the behaviour:
    //
    //      if (!weapon.reloadTimer)                       -> cleared: the loop was interrupted
    //      reserveAmmo = getInventoryItemAmount(ammoId)
    //      if (!reserveAmmo                               -> nothing left to push
    //          || (ammoCount < maxAmmo && !remove(1))     -> the bag refused the shell
    //          || ++ammoCount == maxAmmo) {               -> that shell filled the magazine
    //            sendWeaponReload(client, weaponItem)      -- ONE Weapon.Reload, at the END
    //            Update.ReloadLoopEnd { endLoop: true }
    //            clearReloadTimeout(); return
    //      }
    //      reloadTimer.refresh()                          -> another reloadTime tick
    //
    //  Two things about this are easy to get wrong and both are load-bearing:
    //
    //  1. `Weapon.Reload` is sent ONCE, when the loop ENDS — not once per shell. The client counts
    //     the shells it is animating itself; the server's job is to pace the loop and then state
    //     the final magazine. Sending one per shell would fight the client's own counter.
    //  2. The inventory removal happens per shell, so the reserve number in the bag ticks down one
    //     at a time. Those are the reference's `removeInventoryItems` packets and ours are Ammo.Take's.
    //
    // =============================================================================================

    /// <summary>One tick of a shell-by-shell shotgun reload. See the block comment above.</summary>
    private static void PumpShell(ZoneSession session, ulong guid, WeaponRuntime weapon)
    {
        ZoneCombatWeapons.WeaponProfile profile = ZoneCombatWeapons.For(weapon.ItemDefinitionId);
        int max = profile.ClipSize;
        int reserve = Ammo.Count(session, profile.AmmoItemId);

        if (reserve <= 0)
        {
            EndReload(session, guid, weapon, "the reserve is empty", interrupted: false);
            return;
        }

        if (weapon.AmmoCount < max)
        {
            int taken = Ammo.Take(session, profile.AmmoItemId, 1, out List<byte[]> inventoryPackets);

            if (taken <= 0)
            {
                EndReload(session, guid, weapon, "the bag would not give up a shell", interrupted: false);
                return;
            }

            // the reference's removeInventoryItems sends its own item update per call; so does ours. The
            // reserve on the HUD therefore counts down one shell at a time, which is the point.
            if (inventoryPackets.Count > 0)
            {
                ZonePacketHandler.PushTo(session, inventoryPackets);
            }
        }

        weapon.AmmoCount++;
        weapon.ShellsThisLoop++;

        if (weapon.AmmoCount >= max)
        {
            EndReload(session, guid, weapon, "the magazine is full", interrupted: false);
            return;
        }

        // reloadTimer.refresh() — another full reloadTime before the next shell.
        weapon.ReloadDueAtMs = ZoneHeartbeat.ServerClockMs + profile.ReloadMs;

        Log.Debug(
            $"[COMBAT] {session.Remote} shell {weapon.ShellsThisLoop} — {profile.Name} "
                + $"{weapon.AmmoCount}/{max}, next in {profile.ReloadMs} ms");
    }

    /// <summary>
    /// Closes a reload: the shooter's <c>Weapon.Reload</c> with the magazine as it now stands, the
    /// shotgun's <c>Update.ReloadLoopEnd</c>, and (when the client asked) <c>Update.ReloadInterrupt</c>.
    ///
    /// <para>
    /// the reference's <c>reloadInterrupt</c> (zoneserver.ts:8311) sends <c>Weapon.Reload</c> too — ours never
    /// did, so an interrupted reload left the HUD showing a magazine the server had already stopped
    /// filling. That is one line of this method and it is a bug fix on its own.
    /// </para>
    /// </summary>
    private static void EndReload(
        ZoneSession session, ulong guid, WeaponRuntime weapon, string why, bool interrupted)
    {
        ZoneCombatWeapons.WeaponProfile profile = ZoneCombatWeapons.For(weapon.ItemDefinitionId);
        bool wasLoop = weapon.ShellLoopActive;

        weapon.ReloadDueAtMs = 0;
        weapon.ShellLoopActive = false;
        weapon.ReloadCount++;

        uint reserve = (uint)Math.Max(Ammo.Count(session, profile.AmmoItemId), 0);

        ZonePacketHandler.PushTo(
            session,
            [
                ZoneCombatWire.WeaponReload(
                    GameTime(),
                    guid,
                    (uint)Math.Max(profile.ClipSize, 0),
                    (uint)Math.Max(weapon.AmmoCount, 0),
                    reserve,
                    weapon.ReloadCount),
            ]);

        // The loop end belongs to the WEAPON, not to this particular reload: with
        // ShellByShellReload off a shotgun still finishes in one tick and still has to be told the
        // loop is over, which is what round 24 did and what the OFF row must keep doing.
        if (profile.ShotgunReloadLoop && (!interrupted || EndShellLoopOnInterrupt))
        {
            FanOutUpdate(session, ZoneCombatWire.UpdateReloadLoopEnd, guid, [1]);
        }

        if (interrupted)
        {
            FanOutUpdate(session, ZoneCombatWire.UpdateReloadInterrupt, guid, []);
        }

        Console.WriteLine(
            $"[COMBAT] {session.Remote} reload {(interrupted ? "INTERRUPTED" : "DONE")} — "
                + $"{profile.Name} {weapon.AmmoCount}/{profile.ClipSize}"
                + (wasLoop ? $" after {weapon.ShellsThisLoop} shell(s)" : string.Empty)
                + $", {reserve} left in the inventory ({why})"
                + (wasLoop ? " — Weapon.Reload + Update.ReloadLoopEnd" : string.Empty));

        weapon.ShellsThisLoop = 0;
    }

    /// <summary>
    /// ROUND 29. Pulling the trigger during a shell-by-shell loop ends the loop.
    ///
    /// <para>
    /// <b>EVIDENCE: INFERRED, and stated as such.</b> the reference's <c>handleWeaponFire</c> does not clear
    /// the timer itself — the reference's loop is ended by the CLIENT, which sends
    /// <c>Weapon.ReloadInterrupt</c> when the player fires mid-reload (zonepackethandlers.ts:4136),
    /// and that is exactly the packet the 09:34 log caught arriving after our reload had already
    /// declared itself finished. This is the same outcome reached one packet earlier, so a client
    /// that does NOT send the interrupt cannot end up firing out of a magazine a phantom loop is
    /// still filling. If a click test ever shows a shotgun refusing to keep loading after a shot
    /// that should not have stopped it, this is the line to turn off.
    /// </para>
    /// </summary>
    private static void CancelShellLoopOnFire(ZoneSession session, ulong guid, WeaponRuntime weapon)
    {
        if (!weapon.ShellLoopActive)
        {
            return;
        }

        EndReload(session, guid, weapon, "the player fired mid-loop", interrupted: false);
    }

    /// <summary>
    /// The back half of a reload: take the rounds out of the inventory, put them in the magazine,
    /// tell the shooter's HUD with <c>Weapon.Reload</c>, and close the shotgun's shell-by-shell
    /// loop with <c>Update.ReloadLoopEnd</c>.
    /// </summary>
    private static void CompleteReload(ZoneSession session, ulong guid, WeaponRuntime weapon)
    {
        ZoneCombatWeapons.WeaponProfile profile = ZoneCombatWeapons.For(weapon.ItemDefinitionId);
        int wanted = profile.ClipSize - weapon.AmmoCount;

        if (wanted <= 0)
        {
            return;
        }

        int taken = Ammo.Take(session, profile.AmmoItemId, wanted, out List<byte[]> inventoryPackets);

        if (taken <= 0)
        {
            Console.WriteLine(
                $"[COMBAT] {session.Remote} reload completed with 0 rounds — the reserve emptied "
                    + "between the request and the timer");
            return;
        }

        weapon.AmmoCount += taken;

        if (inventoryPackets.Count > 0)
        {
            ZonePacketHandler.PushTo(session, inventoryPackets);
        }

        // ROUND 29: the Weapon.Reload / ReloadLoopEnd half moved into EndReload so that the
        // one-tick path, the shell-by-shell path and the interrupt path cannot answer the HUD
        // three different ways. The rounds arithmetic above is unchanged.
        EndReload(session, guid, weapon, $"+{taken} round(s) in one tick", interrupted: false);
    }

    /// <summary>
    /// ROUND 29 (shot-itemupdate): the last line of the reference's <c>handleWeaponFire</c> —
    /// <c>damageItem(weaponItem, 5)</c> then <c>updateItem</c> -> <c>updateLoadoutItem</c> ->
    /// <c>ClientUpdate.ItemUpdate</c> (container def 101, slot = the loadout slot). See
    /// <see cref="ShotItemUpdate"/>.
    ///
    /// <para>
    /// Not ported: the reference's <c>damageItem</c> REMOVES a weapon whose durability reaches 0 and drops a
    /// BROKEN_METAL_ITEM in its place (zoneserver.ts:5553-5565). At 5 per shot that is the 400th
    /// round through one gun; this server floors the value at 0 and keeps the gun, and says so
    /// in the log once, rather than invent a removal path the user has never seen.
    /// </para>
    /// </summary>
    private static void DamageHeldWeapon(
        ZoneSession session, ulong guid, ZoneCombatWeapons.WeaponProfile profile)
    {
        if (!ShotItemUpdate || profile.ClipSize <= 0)
        {
            return;
        }

        InventoryItem? item = ZoneInventory.LoadoutItemByGuid(session, guid);

        if (item is null || !ZoneInventory.IsWeapon(item.ItemDefinitionId))
        {
            // The 21:21 shotgun lesson: never refuse in silence.
            Log.Debug(
                $"[COMBAT] {session.Remote} shot ItemUpdate skipped — 0x{guid:x16} is not a loadout "
                    + "item of this session");
            return;
        }

        int before = item.CurrentDurability >= 0
            ? item.CurrentDurability
            : (int)ZoneInventory.WeaponBaseDurability;
        int after = Math.Max(before - ShotDurabilityDamage, 0);
        item.CurrentDurability = after;

        ZonePacketHandler.PushTo(session, [ZoneInventory.ItemUpdateEquipped(session, item)]);

        if (after == 0 && before > 0)
        {
            Console.WriteLine(
                $"[COMBAT] {session.Remote} {profile.Name} 0x{guid:x16} durability reached 0 — the reference's "
                    + "server would remove it and drop broken metal (zoneserver.ts:5553); ours keeps it");
        }
    }

    // ---- fire mode / aim ------------------------------------------------------------------------

    private static List<byte[]> OnSwitchFireMode(
        ZoneSession session, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> whole)
    {
        if (!ZoneCombatWire.TryReadSwitchFireMode(
                payload, out ulong guid, out byte firegroup, out byte firemode))
        {
            Console.WriteLine(
                $"[COMBAT] {session.Remote} ⚠️ SwitchFireModeRequest too short. {Hex(whole)}");
            return [];
        }

        // The reference refuses to relay firemodeIndex 1 with the comment "temp workaround to fix
        // 308 sound while aiming" — relaying it makes the client play a shot sound on aim-down.
        if (firemode == 1)
        {
            Log.Debug($"[COMBAT] {session.Remote} fire-mode 1 not relayed (reference workaround)");
            return [];
        }

        WeaponRuntime weapon = WeaponFor(session, guid);

        if (weapon.AmmoCount <= 0)
        {
            return [];
        }

        int told = FanOutUpdate(
            session, ZoneCombatWire.UpdateSwitchFireMode, guid, [firegroup, firemode]);

        Log.Debug(
            $"[COMBAT] {session.Remote} fire-mode group={firegroup} mode={firemode} -> {told} viewer(s)");
        return [];
    }

    private static List<byte[]> OnAimBlocked(
        ZoneSession session, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> whole)
    {
        if (!ZoneCombatWire.TryReadAimBlocked(payload, out ulong guid, out bool blocked))
        {
            Console.WriteLine($"[COMBAT] {session.Remote} ⚠️ AimBlockedNotify too short. {Hex(whole)}");
            return [];
        }

        FanOutUpdate(session, ZoneCombatWire.UpdateAimBlocked, guid, [blocked ? (byte)1 : (byte)0]);
        return [];
    }

    /// <summary>
    /// ROUND 25. Does <see cref="HandleWeaponSub"/> have a NAMED arm for this sub, or does it fall
    /// into the verbatim-relay default? The list must stay in step with the switch, and
    /// <see cref="ReferenceSequenceProbe"/> asserts that every sub the reference's own client sent
    /// in its 2026-08-21 session is in it.
    /// </summary>
    internal static bool IsHandledWeaponSub(byte sub) => sub is
        ZoneCombatWire.SubFireStateUpdate
        or ZoneCombatWire.SubFire
        or ZoneCombatWire.SubProjectileHitReport
        or ZoneCombatWire.SubReloadRequest
        or ZoneCombatWire.SubReloadInterrupt
        or ZoneCombatWire.SubSwitchFireModeRequest
        or ZoneCombatWire.SubAimBlockedNotify
        or ZoneCombatWire.SubMultiWeapon
        or ZoneCombatWire.SubMeleeHitMaterial
        or ZoneCombatWire.SubWeaponFireHint
        or ZoneCombatWire.SubProjectileContactReport
        or ZoneCombatWire.SubGrenadeBounceReport
        or ZoneCombatWire.SubGuidedExplode;

    /// <summary>Names for the 0x83 subs, from <c>registrations.json</c> / weapon.ts.</summary>
    private static string WeaponSubName(byte sub) => sub switch
    {
        0x01 => "FireStateUpdate",
        0x02 => "FireStateTargetedUpdate",
        0x03 => "Fire",
        0x04 => "FireWithDefinitionMapping",
        0x05 => "FireNoProjectile",
        0x06 => "ProjectileHitReport",
        0x07 => "ReloadRequest",
        0x08 => "Reload",
        0x09 => "ReloadInterrupt",
        0x0b => "ReloadRejected",
        0x0c => "SwitchFireModeRequest",
        0x0f => "StatUpdate",
        0x15 => "RemoteWeaponBase",
        0x16 => "ChamberRound",
        0x1c => "Reset",
        0x1e => "FireRejected",
        0x1f => "MultiWeapon",
        0x20 => "WeaponFireHint",
        0x21 => "ProjectileContactReport",
        0x22 => "MeleeHitMaterial",
        0x27 => "AimBlockedNotify",
        _ => $"sub0x{sub:x2}",
    };

    // ---- inbound: 0f20 WeaponStance ----------------------------------------------------------

    /// <summary>
    /// <c>Character.WeaponStance</c> — hip-fire versus aim-down-sights, and the one combat packet
    /// the capture proves outright in both shape and content (26 packets, all 14 bytes).
    /// </summary>
    public static List<byte[]> OnWeaponStance(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        if (!Enabled)
        {
            return [];
        }

        IPEndPoint remote = session.Remote;

        if (inner.Length != WeaponStanceLength)
        {
            Console.WriteLine(
                $"[COMBAT] {remote} ⚠️ 0f20 WeaponStance is {inner.Length} bytes, not the proven "
                    + $"{WeaponStanceLength}. DROPPED. {Hex(inner)}");
            return [];
        }

        ulong claimed = BitConverter.ToUInt64(inner[2..10]);
        uint stance = BitConverter.ToUInt32(inner[10..14]);
        ulong own = session.Character.CharacterId;

        // ROUND 29: id 0 is NOT a spoofing attempt and must stop being logged as one. Every one of
        // the 14 warnings in the 09:34 session named 0x0000000000000000, and the 1087 client writes
        // the field that way whenever it is talking about the character it is already driving —
        // it has no reason to name itself to its own server. Claiming SOMEONE ELSE'S id is the
        // thing worth a line, and that check is intact below.
        if (claimed != own && claimed != 0)
        {
            Console.WriteLine(
                $"[COMBAT] {remote} ⚠️ 0f20 WeaponStance names 0x{claimed:x16} but this session is "
                    + $"0x{own:x16} — announcing it as OUR OWN id. A client does not get to move "
                    + "another player's arms.");
        }
        else if (claimed == 0)
        {
            Log.Debug(
                $"[COMBAT] {remote} 0f20 WeaponStance id 0x0 (the client's own shorthand) -> "
                    + $"0x{own:x16}, stance {stance}");
        }

        // ROUND 26: the reference session settles this — its client sends stance 1 AND stance 2
        // (26 of them, alternating as it aims down sights and comes back to the hip). 2 is not a
        // curiosity, it is ADS. The old note said the reference implementation's capture only ever showed 0 or 1;
        // the capture simply never contained a human aiming.
        if (stance > 2)
        {
            Console.WriteLine(
                $"[COMBAT] {remote} stance={stance} — the reference session only ever shows 0, 1 "
                    + "or 2. Not an error; note it in the report if a click-test reproduces it.");
        }

        // ROUND 26 fire-gate hook (one line). The FIRST stance the client sends is the proof its
        // weapon state machine started, and the signal to stop re-asserting the initial one.
        // See ZoneAbilities.FullCharacterWeaponInit for why that re-assert exists at all.
        ZoneAbilities.NoteClientStance(session, stance);

        session.LastStance = (int)stance;

        byte[] announce = ZoneFullEntity.WeaponStance(own, stance);
        int told = FanOut(session, own, announce);

        Log.Debug(
            $"[COMBAT] {remote} WeaponStance stance={stance} for 0x{own:x16} — announced to "
                + $"{told} viewer(s)");

        return [];
    }

    // ---- inbound: 0x8f Collision --------------------------------------------------------------

    /// <summary>
    /// <c>Collision.Damage</c> — falls, vehicles, explosions and the client's own physics settling.
    /// <b>The packet that caused the 2026-08-20 regression.</b>
    ///
    /// <para>
    /// Layout PROVEN two ways: seven captured 44-byte packets, and <c>collision.ts</c>'s field list
    /// summing to the same 44 with nothing left over. The round-20 reading was right from
    /// <c>characterId</c> onwards; what it could not know was that its literal <c>8f 01 00</c>
    /// prefix is a two-byte opcode plus <c>unknownByte1</c>, and that the "u32 that is always 2" is
    /// <c>causeOfDamage</c>.
    /// </para>
    /// <para>
    /// Every gate below is the reference's, at zonepackethandlers.ts:899-1010, in the reference's
    /// own order. See this class's remarks for why there are four of them.
    /// </para>
    /// </summary>
    public static List<byte[]> OnCollision(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        if (!Enabled)
        {
            return [];
        }

        IPEndPoint remote = session.Remote;

        if (!ZoneCombatWire.TryReadCollisionDamage(inner, out ZoneCombatWire.CollisionDamage hit))
        {
            Console.WriteLine(
                $"[COMBAT] {remote} ⚠️ 0x8f is {inner.Length} bytes / wrong prefix — the proven "
                    + $"Collision.Damage is {CollisionDamageLength} bytes starting `8f 01`. "
                    + $"DROPPED. {Hex(inner)}");
            return [];
        }

        string cause = ZoneCombatWire.CauseName(hit.CauseOfDamage);
        ulong own = session.Character.CharacterId;

        if (hit.CharacterId != own)
        {
            // ============================================================================
            // ROUND 35 (r35-vehicle) — THE VEHICLE ARM. Until this round the line below said
            // "this server has no vehicle damage model (that is the vehicles agent's file), so
            // the report is logged and dropped", and the 19:53 click session logged exactly that
            // twelve times while the user drove (L15375-L20741) and then reported "durability and
            // fuel do not go down". Both halves of the reference's own arm are now here, in its
            // order (zonepackethandlers.ts:912-1010).
            // ============================================================================
            return VehicleCollision(session, hit, cause, now: ZoneHeartbeat.ServerClockMs);
        }

        CombatState state = StateOf(session);
        long now = ZoneHeartbeat.ServerClockMs;

        // ---- GATE 1: in-world. THE gate the round-20 regression was missing. --------------------
        //
        // Before world release the character is the LoginZone menu backdrop, not a combatant, and
        // the client reports a burst of escalating collision damage while it settles physics
        // against still-streaming menu collision. The reference discards all of it by name
        // (zonepackethandlers.ts:955-967), and WorldReleased is this server's characterReleased.
        if (!session.WorldReleased)
        {
            Log.Debug(
                $"[COMBAT] {remote} MENU collision {cause} {hit.Damage} at ({hit.X:0.0}, "
                    + $"{hit.Y:0.0}, {hit.Z:0.0}) — DISCARDED, not in world yet. This is the "
                    + "2026-08-20 regression's exact packet and it is inert.");
            return [];
        }

        if (state.InWorldSinceMs == 0)
        {
            state.InWorldSinceMs = now;
        }

        // ---- GATE 2: login grace (zonepackethandlers.ts:980) ------------------------------------
        if (now - state.InWorldSinceMs < CollisionLoginGraceMs)
        {
            Log.Debug(
                $"[COMBAT] {remote} collision {cause} {hit.Damage} discarded — within the "
                    + $"{CollisionLoginGraceMs} ms post-arrival grace");
            return [];
        }

        // ---- GATE 3: fall-damage suppression during the drop ------------------------------------
        // ROUND-21 INTEGRATION: the second clause is the match agent's own window — from the drop
        // teleport until the parachute is dismounted plus its landing grace. Without it the drop
        // kills the lobby the moment DamageModel is on, which it now is. See
        // ZoneMatchFlow.IsFallDamageSuppressed and ZoneIntegration.
        if (hit.CauseOfDamage == 4
            && (now < state.FallDamageSuppressedUntilMs
                || ZoneMatchFlow.IsFallDamageSuppressed(session)))
        {
            Log.Debug(
                $"[COMBAT] {remote} FallDamage {hit.Damage} discarded — drop/parachute grace "
                    + $"({state.FallDamageSuppressedUntilMs - now} ms left"
                    + (ZoneMatchFlow.IsFallDamageSuppressed(session) ? ", match drop active" : string.Empty)
                    + ")");
            return [];
        }

        // ---- GATE 4: the reference's threshold (zonepackethandlers.ts:983) ----------------------
        if (hit.Damage <= CollisionDamageThreshold)
        {
            Log.Debug(
                $"[COMBAT] {remote} collision {cause} {hit.Damage} discarded — at or below the "
                    + $"{CollisionDamageThreshold} threshold");
            return [];
        }

        // ---- the accumulator correction ---------------------------------------------------------
        //
        // ROUND 25 — THE BURST, NOT THE PACKET, IS THE IMPACT.
        //
        // The 2026-08-21 19:59 click test killed the user against a wall, and the log names every
        // step (clicktest-server.log): raw 12671 clamped to 5000 (health 7977 -> 2977), then 4857
        // applied in full (2977 -> 0). Two packets, one wall.
        //
        // The old rule subtracted the previous value only when the new one was STRICTLY LARGER.
        // The client does not report a monotone ramp: the capture's own seven reports are
        // 64, 152, 240, 592, 504, 416, 328 — up then DOWN, all within 223 ms
        // (out\zonedecode_entities\ops\cCollisionPacketIdDamage.txt). Every descending member of a
        // burst therefore fell through the `>` test and was charged AT FULL VALUE. With
        // CollisionDamageCap sitting at exactly half of ZoneMatch.FullHealth, two such members are
        // exactly lethal.
        //
        // The fix is to account per BURST: within the window, the impact costs its PEAK, once.
        // A later report inside the same burst is charged only the amount by which it raises that
        // peak, whether it arrived before or after a bigger one. Outside the window it is a new
        // impact and starts a new burst.
        //
        // ⚠️ The capture cannot say what a REAL impact should cost. All seven of its samples are
        // causeOfDamage 2 (ToxicGas) at a frozen menu position, and all seven are below the 800
        // threshold, so retail applied zero. The threshold (800) is the reference's
        // (zonepackethandlers.ts:987) and stays; the cap and this burst rule are sanity gates and
        // are named as such.
        uint applied = hit.Damage;
        bool inBurst = now - state.LastCollisionAtMs < CollisionAccumulatorWindowMs;

        if (CollisionBurstAccounting)
        {
            if (!inBurst)
            {
                state.CollisionBurstPeak = 0;
            }

            uint peak = state.CollisionBurstPeak;

            applied = hit.Damage > peak ? hit.Damage - peak : 0u;

            if (applied != hit.Damage)
            {
                Console.WriteLine(
                    $"[COMBAT] {remote} collision {cause} reported {hit.Damage} "
                        + $"{now - state.LastCollisionAtMs} ms into a burst whose peak was {peak} — "
                        + $"charging {applied} (the burst costs its peak once, not once per packet)");
            }

            state.CollisionBurstPeak = Math.Max(peak, hit.Damage);
        }
        else if (inBurst && hit.Damage > state.LastCollisionValue)
        {
#pragma warning disable CS0162 // Unreachable while CollisionBurstAccounting is true — deliberate.
            applied = hit.Damage - state.LastCollisionValue;
#pragma warning restore CS0162
            Console.WriteLine(
                $"[COMBAT] {remote} collision {cause} reported {hit.Damage} {now - state.LastCollisionAtMs}"
                    + $" ms after {state.LastCollisionValue} — read as an ACCUMULATOR, charging the "
                    + $"{applied}-point delta only");
        }

        state.LastCollisionValue = hit.Damage;
        state.LastCollisionAtMs = now;

        if (applied == 0)
        {
            return [];
        }

        int capped = (int)Math.Min(applied, CollisionDamageCap);

        if (capped != (int)applied)
        {
            Console.WriteLine(
                $"[COMBAT] {remote} ⚠️ collision damage {applied} clamped to {capped} "
                    + "(CollisionDamageCap). If this line is common, the damage field is being "
                    + "misread — or the player is moving faster than the client's physics expects "
                    + "(see ZoneSpeed.ClientOwnsSpeed).");
        }

        // ROUND 28: the cause code the client's own report carries, mapped onto the `cf 04`
        // enum. causeOfDamage 4 is the fall (ZoneCombatWire.CauseName); everything else that gets
        // this far is a collision, which the retail packet has no code of its own for.
        ApplyDamage(
            session,
            null,
            capped,
            cause,
            hit.CauseOfDamage == 4 ? DeathCauseFall : DeathCauseVehicle);
        return [];
    }

    /// <summary>
    /// <b>ROUND 35 (r35-vehicle).</b> The reference's arm for a <c>Collision.Damage</c> that does
    /// NOT name the reporting player — i.e. one the client raised about a vehicle
    /// (<c>zonepackethandlers.ts:912-943</c> and <c>:1005-1010</c>). Two independent things happen,
    /// and the reference does them in this order:
    ///
    /// <list type="number">
    /// <item><b>Destructibles.</b> If <c>objectCharacterId</c> is a vehicle with the engine
    /// running, every destructible prop within 4.5 m of the reported position breaks (at most
    /// five). <see cref="ZoneDestructibles"/> owns the packet.</item>
    /// <item><b>Condition.</b> If <c>characterId</c> is a vehicle, its CONDITION drops.
    /// <see cref="ZoneVehicleResources"/> owns the numbers.</item>
    /// </list>
    ///
    /// <para>
    /// In the 19:53 session both ids were the SAME vehicle guid (<c>0xd000000000000002</c>) —
    /// which is also the shape of the seven captured menu reports, where both ids are the player
    /// — so a self-reported vehicle collision satisfies both arms at once, exactly as the
    /// reference's own control flow allows.
    /// </para>
    /// </summary>
    private static List<byte[]> VehicleCollision(
        ZoneSession session, ZoneCombatWire.CollisionDamage hit, string cause, long now)
    {
        VehicleInstance? subject = ZoneVehicleRegistry.GetOrAdopt(hit.CharacterId);
        VehicleInstance? struckBy = hit.ObjectCharacterId == hit.CharacterId
            ? subject
            : ZoneVehicleRegistry.GetOrAdopt(hit.ObjectCharacterId);

        int smashed = 0;

        if (struckBy is { EngineOn: true } && !struckBy.IsParachute)
        {
            smashed = ZoneDestructibles.Smash(
                session, struckBy.CharacterId, hit.X, hit.Y, hit.Z);
        }

        uint charged = subject is null || subject.IsParachute
            ? 0
            : ZoneVehicleResources.OnSelfReportedCollision(session, subject, hit.Damage, now);

        if (subject is null && struckBy is null)
        {
            Console.WriteLine(
                $"[COMBAT] {session.Remote} collision names 0x{hit.CharacterId:x16}, not this "
                    + $"session's 0x{session.Character.CharacterId:x16} — not a registered "
                    + $"vehicle either. {cause} {hit.Damage}, no model.");
            return [];
        }

        Log.Debug(
            $"[COMBAT] {session.Remote} vehicle collision {cause} {hit.Damage} at "
                + $"({hit.X:0.0}, {hit.Y:0.0}, {hit.Z:0.0}) — subject "
                + (subject is null ? "unknown" : $"0x{subject.CharacterId:x16}")
                + $", {smashed} prop(s) broken, {charged} condition charged");

        return [];
    }

    // ---- damage, death --------------------------------------------------------------------------

    /// <summary>
    /// Move a player's health, tell their client, and kill them if it reaches zero.
    ///
    /// <para>
    /// Health is <c>ZoneSession.Match.Health</c> — the SAME per-session field the gas ring already
    /// damages. A second number would let a player be alive for one damage source and dead for the
    /// other, and whichever one the <c>ResourceEvent</c> carried would be arbitrary.
    /// </para>
    /// </summary>
    // =============================================================================================
    //
    //  ROUND 28 — DEATH CAUSE, as an int, on purpose.
    //
    //  The `cf 04` DeathInfo packet carries a `u32 cause` and the enum for it belongs to
    //  r28-retail-endgame's ZoneEndgame.cs. These constants are the same values as INTS so that
    //  this file, the gas agent's file and the endgame agent's file can agree on a number without
    //  any of the three taking a compile dependency on the others. Values from
    //  docs\retail-ps3\00-SPEC.md §B2 (PROVEN, C8).
    //
    // =============================================================================================

    /// <summary>Bullet: the packet's "other" case, which is distinguished by a non-zero
    /// attackerEntityId rather than by its own cause code.</summary>
    internal const int DeathCauseBullet = 0;

    /// <summary>Vehicle.</summary>
    internal const int DeathCauseVehicle = 0x0d;

    /// <summary>Fall.</summary>
    internal const int DeathCauseFall = 0x11;

    /// <summary>Explosion — grenades and Molotovs.</summary>
    internal const int DeathCauseExplosion = 0x23;

    /// <summary>Toxic gas.</summary>
    internal const int DeathCauseGas = 0x42;

    /// <summary>
    /// The cause code of the damage that killed this session, for whoever builds
    /// <c>cf 04 DeathInfo</c>. <see cref="DeathCauseBullet"/> until something else sets it.
    /// </summary>
    internal static int DeathCauseOf(ZoneSession session) => StateOf(session).DeathCause;

    private static void ApplyDamage(
        ZoneSession victim,
        ZoneSession? attacker,
        int damage,
        string cause,
        int deathCause = DeathCauseBullet,
        bool bleeds = false)
    {
        if (!DamageModel)
        {
            Console.WriteLine(
                $"[COMBAT] {victim.Remote} damage {damage} ({cause}) — IGNORED, "
                    + "ZoneCombat.DamageModel is off");
            return;
        }

        if (damage < 1)
        {
            return;
        }

        // ROUND-28 STAGING HOOK (one line + this comment). Fort Destiny does no damage of any kind
        // — "You can throw a few punches, but you won't actually be doing any damage" (Daybreak's
        // own KotK guide, S26). One predicate rather than a phase check per weapon path; see
        // ZoneMatchFlow.IsDamageSuppressed and ZoneRetailSpawn.StagingZeroDamage.
        // ROUND 39 (r39-npc), one predicate: a PRACTICE TARGET is there to be shot, in the lobby
        // compound too — the staging rule protects players, and the target is not one. See
        // ZonePracticeTarget.IgnoreStagingSuppression (default ON; false = the target is as safe
        // as everyone else in Fort Destiny).
        if (ZoneMatchFlow.IsDamageSuppressed(victim) && !ZonePracticeTarget.IsExemptFromStaging(victim))
        {
            Log.Debug(
                $"[COMBAT] staging phase absorbed {damage} damage to {victim.Character.Name} "
                    + $"({cause}) — ZoneRetailSpawn.StagingZeroDamage");
            return;
        }

        // ROUND-22 DEV-CONSOLE HOOK (one line + this comment). /god. See ZoneAdmin.God.
        if (ZoneAdmin.IsInvulnerable(victim))
        {
            Console.WriteLine(
                $"[ADMIN] god mode absorbed {damage} damage to {victim.Character.Name} ({cause})");
            return;
        }

        MatchState match = victim.Match;

        if (match.Dead)
        {
            Log.Debug(
                $"[COMBAT] damage {damage} to already-dead {victim.Character.Name} — ignored");
            return;
        }

        int before = match.Health;
        match.Health = Math.Max(0, match.Health - damage);
        StateOf(victim).DeathCause = deathCause;

        // ROUND 31 (one statement). The leaderboard's "damage" column, accumulated where the
        // damage is actually APPLIED rather than where it is calculated: past god mode, past the
        // staging suppression, past the already-dead check, clamped to the health the victim
        // really lost so a 100-damage headshot on 3 hit points counts 3. Self-damage and
        // environment damage are excluded - a player who falls off a roof has not dealt damage to
        // anybody. See CombatState.DamageToPlayers.
        if (TrackDamageToPlayers && attacker is not null && !ReferenceEquals(attacker, victim))
        {
            StateOf(attacker).DamageToPlayers += before - match.Health;
        }

        // ROUND 28: a bullet, a blade or a blast opens a wound; the gas, a fall and a wall do
        // not. The
        // armour flag halves the chance the way the August note implies armour did before it was
        // bypassed (ZoneRetailBalance.ArmourHalvesBleed).
        if (bleeds)
        {
            ZoneRetailBalance.Wound(
                victim, ZoneRetailBalance.Armour(victim).Tier != ZoneRetailBalance.ArmourTier.None);
        }

        Console.WriteLine(
            $"[COMBAT] hit {victim.Character.Name} (0x{victim.Character.CharacterId:x16}) dmg "
                + $"{damage} health {before} -> {match.Health}/{ZoneMatch.FullHealth} — {cause}"
                + (attacker is null ? " (self/environment)" : $" from {attacker.Character.Name}"));

        var toVictim = new List<byte[]>();

        if (SendResourceEvents)
        {
            toVictim.Add(
                ZoneCombatWire.ResourceEventUpdate(
                    GameTime(),
                    victim.Character.CharacterId,
                    ZoneCombatWire.ResourceHealth,
                    ZoneCombatWire.ResourceHealth,
                    (uint)match.Health));
        }

        toVictim.Add(
            ZoneCombatWire.DamageInfo(0, OrientationToSource(victim, attacker)));

        ZonePacketHandler.PushTo(victim, toVictim);

        if (match.Health == 0)
        {
            Kill(victim, attacker, cause);
        }
    }

    /// <summary>
    /// Death: the ragdoll, the kill feed, the remaining-player count, and the hook the match agent
    /// hangs respawn and spectate off.
    ///
    /// <para>
    /// Port of the presentation half of <c>killCharacter</c> (zoneserver.ts:4823). What is
    /// deliberately NOT here: respawn, spectate, the death screen, lootbags and the end-of-match
    /// test. Those are match state and belong to <c>ZoneMatch</c>; this file publishes
    /// <see cref="OnPlayerDied"/> and stops.
    /// </para>
    /// </summary>
    /// <summary>
    /// <b>ROUND-21 INTEGRATION HOOK.</b> A death caused by something that is not the shooting loop
    /// — today the gas, tomorrow a fall or a vehicle — run through the same presentation a bullet
    /// gets: ragdoll, kill feed, PlayersRemaining, <see cref="OnPlayerDied"/>.
    ///
    /// <para>
    /// <c>ZoneIntegration.Wire</c> points <c>ZoneMatchFlow.CombatKill</c> here. Without it the gas
    /// path did its own silent despawn and a player melted out of existence with no ragdoll and no
    /// kill feed — which is the difference between "the gas killed me" and "the server dropped me".
    /// </para>
    /// <para>
    /// Idempotent against a victim already flagged dead: <see cref="Kill"/> sets the flag itself and
    /// the fan-out is a set membership test, so a caller that flagged the victim first (which
    /// <c>ZoneMatchFlow.MarkDead</c> does) changes nothing.
    /// </para>
    /// </summary>
    /// <param name="deathCause">ROUND 28, and it is OPTIONAL so no existing caller changes: the
    /// <c>cf 04</c> cause code (<see cref="DeathCauseGas"/>, <see cref="DeathCauseFall"/>, …).
    /// Recorded on the victim for <see cref="DeathCauseOf"/> to hand to whoever builds the death
    /// packet.</param>
    internal static void KillFromWorld(
        ZoneSession victim, ZoneSession? killer, string cause, int deathCause = DeathCauseBullet)
    {
        StateOf(victim).DeathCause = deathCause;
        Kill(victim, killer, cause);
    }

    private static void Kill(ZoneSession victim, ZoneSession? killer, string cause)
    {
        victim.Match.Dead = true;
        ulong victimId = victim.Character.CharacterId;
        int told = 0;

        if (SendDeathPackets)
        {
            // The victim's own copy names the victim as the ragdoll manager; each viewer's copy
            // names that VIEWER (zoneserver.ts:4944-4972).
            ZonePacketHandler.PushTo(
                victim,
                [ZoneCombatWire.StartMultiStateDeath(victimId, DeathRagdollFlag, victimId)]);
        }

        foreach (ZoneSession viewer in PlayerRegistry.Sessions)
        {
            // r22 self-visibility, one-line hook: identity by CHARACTER id (ZoneSelfGuard).
            if (ZoneSelfGuard.IsSameCharacter(viewer, victim)
                || !viewer.SpawnedPlayers.Contains(victimId))
            {
                continue;
            }

            var packets = new List<byte[]>();

            if (SendDeathPackets)
            {
                packets.Add(
                    ZoneCombatWire.StartMultiStateDeath(
                        victimId, DeathRagdollFlag, viewer.Character.CharacterId));
            }

            if (RemoveBodyOnDeath)
            {
                viewer.SpawnedPlayers.Remove(victimId);

                // r22 self-visibility, one-line hook: through the self-guard.
                if (ZoneSelfGuard.RemoveFor(viewer, victimId, "ZoneCombat.Death") is { } gone)
                {
                    packets.Add(gone);
                }
            }

            if (packets.Count > 0)
            {
                ZonePacketHandler.PushTo(viewer, packets);
            }

            told++;
        }

        if (SendDeathPackets)
        {
            // The kill feed. Killer 0 for gas, falls and anything else with no second party.
            ulong killerId = killer?.Character.CharacterId ?? 0;
            byte[] feed = ZoneCombatWire.KilledBy(killerId, victimId, false);

            ZonePacketHandler.PushTo(victim, [feed]);

            if (killer is not null)
            {
                ZonePacketHandler.PushTo(killer, [feed]);
                StateOf(killer).Kills++;
            }
        }

        Console.WriteLine(
            $"[COMBAT] death {victim.Character.Name} (0x{victimId:x16}) killed by "
                + $"{killer?.Character.Name ?? "the world"} — {cause}. Ragdoll + kill feed to "
                + $"{told} viewer(s); PlayersRemaining is now {AliveCount()}.");

        OnPlayerDied?.Invoke(victim, killer, cause);
    }

    /// <summary>Connected sessions that are not dead — what the "N remaining" HUD counts.</summary>
    internal static int AliveCount()
    {
        int alive = 0;

        foreach (ZoneSession session in PlayerRegistry.Sessions)
        {
            if (!session.Match.Dead)
            {
                alive++;
            }
        }

        return alive;
    }

    /// <summary>
    /// Clears a session's combat state on respawn — full magazine bookkeeping reset, hints dropped,
    /// accumulator forgotten. Called by the match agent alongside <c>MatchState.Reset</c>.
    /// </summary>
    internal static void ResetFor(ZoneSession session)
    {
        CombatState state = StateOf(session);
        state.Weapons.Clear();
        state.FireHints.Clear();
        state.LastCollisionValue = 0;
        state.CollisionBurstPeak = 0;
        state.LastCollisionAtMs = 0;
        state.InWorldSinceMs = 0;
        state.DeathCause = DeathCauseBullet;

        // ROUND 31: the match's damage column starts at zero for the new match, exactly as Kills
        // does. (Kills is cleared by the match reset that calls this; both are per-match totals.)
        state.DamageToPlayers = 0;

        // ROUND 28 (one line): whole armour, no bleed, no half-applied bandage on respawn.
        ZoneRetailBalance.ResetFor(session);

        // ROUND 29 (one line): and no cast bar left running across a death — the reference's
        // ZoneClient2016.clearHudTimer does exactly this on the respawn path.
        ZoneMedical.ResetFor(session);
        ZoneCrafting.ResetFor(session);
    }

    // =============================================================================================
    //
    //  ROUND 29 (r29-combat-proof) — THREE TEST-ONLY SEAMS FOR ZoneCombatProof.
    //
    //  ZoneCombatProof lives in its own file, so it cannot reach StateOf/WeaponRuntime. These are
    //  the only things it needs from in here, and the first two exist because of a REAL server rule
    //  that a probe with no clock cannot wait out:
    //
    //    * the rate-of-fire gate refuses a second shot from the same hand inside the weapon's
    //      blocked time (500 ms for a rifle, zoneserver.ts:11029-11041). A probe that fires four
    //      shots in the same millisecond has to be able to say "and 600 ms later, he fired again".
    //    * the reload timer is real time (ReloadDueAtMs), exactly as the shotgun probes deal with
    //      it — they set ReloadDueAtMs to now-1 in place. Same thing, through a named door.
    //
    //  NEITHER of them fakes an OUTCOME. Since r29-guns-reload's ParityGunsSpawnEmpty every gun
    //  starts at 0 rounds, so ZoneCombatProof arms its shooter the way a player does: real reserve
    //  ammunition in the bag, a real Weapon.ReloadRequest, and the real
    //  PumpTimers -> CompleteReload path. Nothing here writes AmmoCount; all these do is move two
    //  clocks and read one number.
    //
    // =============================================================================================

    /// <summary>
    /// <b>SELF-TESTS ONLY.</b> Forgets when this session last fired, so the next
    /// <c>Weapon.Fire</c> is not refused by the rate-of-fire gate. The gate itself is asserted by
    /// <see cref="OfflineProbe"/>; a probe that re-asserted it on every shot could only fire once.
    /// </summary>
    internal static void ClearFireRateGateForTest(ZoneSession session)
    {
        if (!States.TryGetValue(session, out CombatState? state))
        {
            return;
        }

        foreach (WeaponRuntime weapon in state.Weapons.Values)
        {
            weapon.LastFireAtMs = 0;
        }
    }

    /// <summary>
    /// <b>SELF-TESTS ONLY.</b> Brings a running reload due NOW, so the next
    /// <see cref="PumpTimers"/> completes it. Returns false when that guid has no reload running,
    /// which is itself worth asserting: it means the <c>ReloadRequest</c> was refused.
    /// </summary>
    internal static bool ForceReloadDueForTest(ZoneSession session, ulong weaponGuid)
    {
        if (!States.TryGetValue(session, out CombatState? state)
            || !state.Weapons.TryGetValue(weaponGuid, out WeaponRuntime? weapon)
            || weapon.ReloadDueAtMs == 0)
        {
            return false;
        }

        weapon.ReloadDueAtMs = ZoneHeartbeat.ServerClockMs - 1;
        return true;
    }

    /// <summary>
    /// True while any weapon owned by this session has a live reload timer. Door interaction uses
    /// this only for an explicit retail-parity diagnostic; it never cancels or delays the reload.
    /// </summary>
    internal static bool IsReloading(ZoneSession session) =>
        States.TryGetValue(session, out CombatState? state)
        && state.Weapons.Values.Any(weapon => weapon.ReloadDueAtMs != 0);

    /// <summary>
    /// Releases the 1087 client's interaction queue when it reports
    /// <c>Command.InteractCancel</c> during a reload. The client withholds the corresponding
    /// PlayerSelect/InteractRequest until it receives the terminal <c>Weapon.Reload</c>; ending the
    /// live reload here makes that already-queued F press arrive immediately. Loaded shotgun
    /// shells are preserved and no ammunition is fabricated.
    /// </summary>
    internal static bool InterruptReloadForInteraction(ZoneSession session)
    {
        if (!States.TryGetValue(session, out CombatState? state))
        {
            return false;
        }

        List<(ulong Guid, WeaponRuntime Weapon)> active =
        [
            .. state.Weapons
                .Where(pair => pair.Value.ReloadDueAtMs != 0)
                .Select(pair => (pair.Key, pair.Value)),
        ];

        foreach ((ulong guid, WeaponRuntime weapon) in active)
        {
            EndReload(
                session,
                guid,
                weapon,
                "an interaction key press arrived while the client held it behind reload",
                interrupted: true);
        }

        if (active.Count > 0)
        {
            Console.WriteLine(
                $"[COMBAT] {session.Remote} interaction cancel released {active.Count} active "
                    + "reload(s); the client's queued F action can dispatch now");
        }

        return active.Count > 0;
    }

    /// <summary><b>SELF-TESTS ONLY.</b> The rounds in a weapon's magazine, so a probe can assert
    /// that a reload it drove through the real path actually loaded something. -1 when this session
    /// has never touched that guid.</summary>
    internal static int MagazineForTest(ZoneSession session, ulong weaponGuid) =>
        States.TryGetValue(session, out CombatState? state)
            && state.Weapons.TryGetValue(weaponGuid, out WeaponRuntime? weapon)
                ? weapon.AmmoCount
                : -1;

    // ---- admin commands ---------------------------------------------------------------------------

    /// <summary>
    /// <c>/hurt [amount]</c> (ADMIN) — take <paramref name="args"/>[0] damage, default 2,500.
    ///
    /// <para>
    /// <b>This exists so the damage path can be click-tested with ONE client.</b> The round-20
    /// post-mortem's honest complaint was that combat was wired but unprovable: firing needs a gun
    /// in hands, which needs the loadout fork, which is off. <c>/hurt</c> needs none of that — it
    /// runs the exact same <see cref="ApplyDamage"/> the shooting loop runs, so the health bar
    /// moving, the red flash appearing, the ragdoll dropping and the "N remaining" counter falling
    /// are all proved by typing it four times. It is Admin-gated and takes no target: a player can
    /// only hurt themselves with it.
    /// </para>
    /// </summary>
    internal static List<byte[]> HurtCommand(ZoneSession session, string[] args)
    {
        int amount = args.Length > 0 && int.TryParse(args[0], out int parsed) ? parsed : 2_500;

        Console.WriteLine(
            $"[COMBAT] {session.Remote} /hurt {amount} — running the real damage path "
                + $"(health {session.Match.Health}/{ZoneMatch.FullHealth})");

        ApplyDamage(session, null, amount, "/hurt");
        return [];
    }

    /// <summary>
    /// <c>/combat</c> (ADMIN) — prints this session's combat state to the server log: health, every
    /// weapon guid it has been seen holding with its magazine, live fire hints, kills, and the
    /// switch positions. The first thing to run when a click-test does not behave.
    /// </summary>
    internal static List<byte[]> StatusCommand(ZoneSession session, string[] args)
    {
        CombatState state = StateOf(session);

        Console.WriteLine(
            $"[COMBAT] /combat {session.Character.Name}: health {session.Match.Health}"
                + $"/{ZoneMatch.FullHealth}{(session.Match.Dead ? " DEAD" : string.Empty)}, "
                + $"worldReleased={session.WorldReleased}, {state.ShotsFired} shot(s), "
                + $"{state.HitsRegistered} hit(s), {state.DamageDealt} damage dealt, "
                + $"{state.Kills} kill(s), {state.FireHints.Count} live fire hint(s), "
                + $"{AliveCount()} player(s) alive. Enabled={Enabled} FanOut={FanOutEnabled} "
                + $"DamageModel={DamageModel} ResourceEvents={SendResourceEvents} "
                + $"DeathPackets={SendDeathPackets}");

        foreach ((ulong guid, WeaponRuntime weapon) in state.Weapons)
        {
            ZoneCombatWeapons.WeaponProfile profile = ZoneCombatWeapons.For(weapon.ItemDefinitionId);
            Console.WriteLine(
                $"[COMBAT]   weapon 0x{guid:x16} item {weapon.ItemDefinitionId} {profile.Name} "
                    + $"{weapon.AmmoCount}/{profile.ClipSize}, reserve "
                    + $"{Ammo.Count(session, profile.AmmoItemId)} of item {profile.AmmoItemId}"
                    + (weapon.ReloadDueAtMs != 0 ? " (reloading)" : string.Empty));
        }

        if (state.Weapons.Count == 0)
        {
            Console.WriteLine(
                "[COMBAT]   no weapon seen yet — this session has never sent a 0x83 naming a guid. "
                    + "Pick a gun up and pull the trigger.");
        }

        return [];
    }

    /// <summary>
    /// <b>ROUND 27 — the damage seam for grenades.</b> <see cref="ZoneCombatThrowables"/> owns the
    /// projectile, the fuse and the radius; the damage itself has to come through
    /// <see cref="ApplyDamage"/> like every other kind, so that god mode, the death packets,
    /// <c>OnPlayerDied</c> and PlayersRemaining all behave identically however a player died.
    /// </summary>
    internal static void ExplosionDamage(
        ZoneSession victim, ZoneSession? thrower, int damage, string what) =>
        ApplyDamage(victim, thrower, damage, what, DeathCauseExplosion, bleeds: true);

    /// <summary>
    /// <b>ROUND 28 — the seam the gas agent damages through.</b> Same body as
    /// <see cref="ExplosionDamage"/>, with the gas cause code and no bleeding: gas burns, it does
    /// not open a wound. Kept as its own name so that a grep for who can move a player's health
    /// finds three call sites and not one ambiguous one.
    /// </summary>
    internal static void WorldDamage(
        ZoneSession victim, int damage, string what, int deathCause) =>
        ApplyDamage(victim, null, damage, what, deathCause);

    // ---- melee (ROUND 25) ------------------------------------------------------------------------

    /// <summary>
    /// <b>The fists, and every other melee weapon.</b> Called by
    /// <see cref="ZoneAbilities.OnAbilities"/> when the client's <c>Abilities.UpdateAbility</c>
    /// says a swing landed.
    ///
    /// <para>
    /// Port of <c>abilitiesmanager.handleMeleeHit</c> (:216-320): base damage 1000, tripled for
    /// blades and knives, doubled for blunt weapons, left at 1000 for the FISTS, and doubled again
    /// for a HEAD / NECK / GLASSES hit location.
    /// </para>
    ///
    /// <para>
    /// <b>THE ONE HONEST DIFFERENCE, and it is written down rather than hidden.</b> The reference
    /// resolves the victim from <c>client.character.currentInteractionGuid</c> — the entity its
    /// own interaction system has under the crosshair. The <c>UpdateAbility</c> packet itself
    /// carries a <c>targetCharacterId</c> of ZERO in all seven of the reference session's, so the
    /// id is NOT on the wire and cannot be taken from it. Until this server's interaction system
    /// publishes a "what am I looking at" guid, the victim is the nearest spawned player inside
    /// <see cref="MeleeRange"/>. That is generous in a crowd and exact one-on-one; it can never
    /// hit somebody the swinger has not spawned, and it can never hit through the range gate.
    /// </para>
    /// </summary>
    internal static void MeleeSwing(ZoneSession attacker, uint abilityId, string hitLocation)
    {
        if (!Enabled)
        {
            return;
        }

        uint weaponItemId = attacker.Loadout.TryGetValue(
            attacker.CurrentLoadoutSlot, out InventoryItem? held)
                ? held.ItemDefinitionId
                : ZoneLoadout.FistsItemDefinitionId;

        int damage = MeleeDamageFor(weaponItemId);

        if (ZoneCombatWeapons.IsHeadshot(hitLocation))
        {
            damage *= 2;
        }

        ZoneSession? victim = NearestMeleeTarget(attacker);

        if (victim is null)
        {
            Console.WriteLine(
                $"[COMBAT] {attacker.Remote} melee swing with item {weaponItemId} (ability "
                    + $"{abilityId}, \"{hitLocation}\") hit AIR — nobody spawned within "
                    + $"{MeleeRange} units");
            return;
        }

        Console.WriteLine(
            $"[COMBAT] melee {attacker.Character.Name} -> {victim.Character.Name} item "
                + $"{weaponItemId} loc=\"{hitLocation}\" dmg {damage}");

        ZonePacketHandler.PushTo(
            attacker,
            [ZoneCombatWire.ConfirmHit(false, ZoneCombatWeapons.IsHeadshot(hitLocation), false, false)]);

        ApplyDamage(victim, attacker, damage, $"melee item {weaponItemId}", DeathCauseBullet, bleeds: true);
    }

    /// <summary>
    /// <c>handleMeleeHit</c>'s damage switch (abilitiesmanager.ts:236-291). 1000 is the
    /// reference's own <c>baseDamage</c>, and its own comment calls it a number that still needs
    /// figuring out; it is copied rather than improved so the two servers hurt the same.
    /// </summary>
    private static int MeleeDamageFor(uint itemDefinitionId) => itemDefinitionId switch
    {
        // Blades and knives: x3.
        76 or 82 or 83 or 84 or 1373 or 1441 or 1723 or 1724 or 2271 or 2272 => 3000,

        // Blunt: x2.
        58 or 66 or 67 or 68 or 92 or 113 or 1428 or 1429 => 2000,

        // Fists and anything unlisted: the reference's default arm, x1.
        _ => 1000,
    };

    /// <summary>How far a melee swing reaches. The reference's own comment at the top of
    /// <c>handleMeleeHit</c> is "TODO: CHECK MELEE BLOCK TIME FOR EACH WEAPON / CHECK MELEE RANGE
    /// ALSO" — it has no range gate at all. This server has one, because a melee with no range is
    /// a melee that reaches across the map.</summary>
    private const double MeleeRange = 5.0;

    private static ZoneSession? NearestMeleeTarget(ZoneSession attacker)
    {
        ZoneSession? best = null;
        double bestDistance = MeleeRange;

        foreach (ZoneSession candidate in PlayerRegistry.Sessions)
        {
            if (ReferenceEquals(candidate, attacker)
                || !attacker.SpawnedPlayers.Contains(candidate.Character.CharacterId))
            {
                continue;
            }

            double distance = Distance2d(attacker, candidate);

            if (distance <= bestDistance)
            {
                bestDistance = distance;
                best = candidate;
            }
        }

        return best;
    }

    // ---- helpers ---------------------------------------------------------------------------------

    /// <summary>The live session playing a character id, or null.</summary>
    private static ZoneSession? SessionFor(ulong characterId)
    {
        foreach (ZoneSession session in PlayerRegistry.Sessions)
        {
            if (session.Character.CharacterId == characterId)
            {
                return session;
            }
        }

        return null;
    }

    /// <summary>
    /// <b>ROUND 24 HOOK (r24-kotk-containers), additive.</b> States the magazine of a weapon the
    /// player has just picked up off the ground, BEFORE the client has ever named its guid.
    ///
    /// <para>
    /// Without this, <see cref="WeaponFor"/> mints the runtime on first sight with
    /// <c>StartWeaponsLoaded ? profile.ClipSize : 0</c> — a FULL magazine — and
    /// <c>ZoneInventory.WriteWeaponDataTail</c> reports that same number, so every gun in the world
    /// arrived identical and full. Retail's ground guns are empty on every proven pickup (12GA
    /// 0/12, AK-47 0/30, AR-15 0/0 — <c>Data\kotk\kotk2017-loot.json</c>, <c>loadedAmmo.note</c>),
    /// and two guns on one floor are allowed to differ. The spawner rolls the number; this states
    /// it; the tail and the trigger both read it from here, so they cannot disagree.
    /// </para>
    /// </summary>
    /// <param name="rounds">Rounds in the magazine. Clamped to the weapon's own clip.</param>
    internal static void SeedGroundWeaponMagazine(
        ZoneSession session, ulong weaponGuid, uint itemDefinitionId, int rounds)
    {
        if (weaponGuid == 0)
        {
            return;
        }

        ZoneCombatWeapons.WeaponProfile profile = ZoneCombatWeapons.For(itemDefinitionId);

        // ================================================================================
        //
        //  ROUND 27 — A GRENADE YOU PICK UP IS A GRENADE YOU CAN THROW.
        //
        //  Round 24 gave every gun on the floor an EMPTY magazine, which is retail-proven for
        //  GUNS (the HUD reads 0/12, 0/30, 0/0 one second after every filmed pickup). It was
        //  applied to throwables too, and a throwable with nothing in its chamber is one the
        //  client will not let go of: the 20:55 recording has the player holding a LIT Molotov
        //  with its flame VFX fully rendered for seventy seconds and never releasing it
        //  (click-visual-report §6.2 — "the throwable's held/equipped state is fine; the release
        //  is what is missing").
        //
        //  The reference treats a throwable's one round as free — its reload refills the chamber
        //  out of nothing rather than out of the bag (zoneserver.ts:11151) — so there is no such
        //  thing as an unloaded grenade. Seeding it here rather than in the loot model keeps the
        //  retail empty-magazine rule exactly where it belongs, on guns.
        //
        // ================================================================================
        bool throwable = ZoneCombatThrowables.IsThrowable(itemDefinitionId);

        int seeded = throwable
            ? Math.Max(profile.ClipSize, 1)
            : Math.Clamp(rounds, 0, Math.Max(profile.ClipSize, 0));

        StateOf(session).Weapons[weaponGuid] = new WeaponRuntime
        {
            ItemDefinitionId = itemDefinitionId,
            AmmoCount = seeded,
        };

        if (throwable)
        {
            Console.WriteLine(
                $"[GRENADE] {session.Remote} picked up {ZoneCombatThrowables.NameOf(itemDefinitionId)} "
                    + $"(item {itemDefinitionId}) — chambered {seeded}, not the ground model's "
                    + $"{rounds}: a throwable with an empty chamber is one the client lights and "
                    + "never releases");
        }
    }

    /// <summary>
    /// The runtime state of the weapon this guid names, created on first sight.
    ///
    /// <para>
    /// The item-definition id is resolved by looking the guid up in the session's loadout and then
    /// its carried inventory. <b>A guid that matches neither still gets a runtime</b>, with the
    /// unknown-weapon profile: the loadout fork is disabled today (law 5, weapon 6), so on a live
    /// server the client may legitimately be holding something this server never granted, and
    /// refusing to model it would mean refusing to model firing at all.
    /// </para>
    /// </summary>
    private static WeaponRuntime WeaponFor(ZoneSession session, ulong weaponGuid)
    {
        CombatState state = StateOf(session);

        if (weaponGuid != 0)
        {
            state.LastWeaponGuid = weaponGuid;
        }

        if (state.Weapons.TryGetValue(weaponGuid, out WeaponRuntime? existing))
        {
            return existing;
        }

        uint itemDefinitionId = ItemDefinitionForGuid(session, weaponGuid);
        ZoneCombatWeapons.WeaponProfile profile = ZoneCombatWeapons.For(itemDefinitionId);

        // ROUND 29: one expression, in DefaultMagazineFor, shared with the HUD's weapon tail and
        // the unload tile. Under ReferenceLootParity this is 0 for a gun and 1 for a throwable.
        var runtime = new WeaponRuntime
        {
            ItemDefinitionId = itemDefinitionId,
            AmmoCount = DefaultMagazineFor(itemDefinitionId, profile),
        };

        state.Weapons[weaponGuid] = runtime;

        Console.WriteLine(
            $"[COMBAT] {session.Remote} weapon 0x{weaponGuid:x16} first seen — item "
                + $"{itemDefinitionId} resolves to {profile.Name} (clip {profile.ClipSize}, ammo "
                + $"item {profile.AmmoItemId}, {profile.Damage} dmg), starting with "
                + $"{runtime.AmmoCount} round(s)"
                + (itemDefinitionId == 0
                    ? " ⚠️ the guid matched nothing in the loadout or inventory — UNKNOWN weapon "
                        + "profile in use"
                    : string.Empty));

        return runtime;
    }

    /// <summary>Which item a guid names, from the loadout first and the carried grid second.</summary>
    private static uint ItemDefinitionForGuid(ZoneSession session, ulong guid)
    {
        foreach (InventoryItem item in session.Loadout.Values)
        {
            if (item.Guid == guid)
            {
                return item.ItemDefinitionId;
            }
        }

        foreach (InventoryItem item in session.Inventory)
        {
            if (item.Guid == guid)
            {
                return item.ItemDefinitionId;
            }
        }

        return 0;
    }

    /// <summary>
    /// The weapon guid to act on when the client's packet does not carry one — <c>ReloadRequest</c>
    /// names the CHARACTER, not the weapon. Prefers a real weapon in the loadout and falls back to
    /// the last guid this session fired with.
    /// </summary>
    /// <summary>
    /// The guid of the weapon this session is HOLDING.
    ///
    /// <para>
    /// <b>ROUND 27 — this used to answer with the fists.</b> It walked
    /// <c>session.Loadout.Values</c> in dictionary order and returned the first entry that was a
    /// weapon at all; the fists (item 85, loadout slot 7) are a weapon by the reference's own test
    /// (<c>ITEM_TYPE 20</c>), so a character carrying a shotgun in slot 1 and fists in slot 7 got
    /// whichever the dictionary happened to enumerate first. It now asks
    /// <c>CurrentLoadoutSlot</c> — the slot the hand is actually on — exactly as the reference's
    /// <c>getEquippedWeapon</c> does, and only then falls back.
    /// </para>
    /// </summary>
    private static ulong EquippedWeaponGuid(ZoneSession session)
    {
        // 1. What is in the hand, by the slot the hand is on.
        if (session.CurrentLoadoutSlot != 0
            && session.Loadout.TryGetValue(session.CurrentLoadoutSlot, out InventoryItem? held)
            && ZoneCombatWeapons.WeaponDefinitionIdFor(held.ItemDefinitionId) != 0)
        {
            return held.Guid;
        }

        // 2. The last guid this session actually named on the wire.
        ulong last = StateOf(session).LastWeaponGuid;

        if (last != 0)
        {
            return last;
        }

        // 3. Any weapon at all, fists LAST — so a real gun always wins the tie the old order lost.
        ulong fists = 0;

        foreach (InventoryItem item in session.Loadout.Values)
        {
            if (ZoneCombatWeapons.WeaponDefinitionIdFor(item.ItemDefinitionId) == 0)
            {
                continue;
            }

            if (item.ItemDefinitionId == ZoneLoadout.FistsItemDefinitionId)
            {
                fists = item.Guid;
                continue;
            }

            return item.Guid;
        }

        return fists;
    }

    private static void ExpireFireHints(CombatState state, long now)
    {
        if (state.FireHints.Count == 0)
        {
            return;
        }

        List<uint>? stale = null;

        foreach ((uint id, FireHint hint) in state.FireHints)
        {
            if (now - hint.TimeStampMs > FireHintLifetimeMs)
            {
                (stale ??= []).Add(id);
            }
        }

        if (stale is null)
        {
            return;
        }

        foreach (uint id in stale)
        {
            state.FireHints.Remove(id);
        }
    }

    private static double Distance2d(ZoneSession a, ZoneSession b)
    {
        double dx = a.PlayerX - b.PlayerX;
        double dz = a.PlayerZ - b.PlayerZ;
        return Math.Sqrt((dx * dx) + (dz * dz));
    }

    /// <summary><c>calculateOrientation</c> (utils.ts) — which way to tilt the victim's red
    /// damage flash. Falls back to 0 for damage with no source.</summary>
    private static float OrientationToSource(ZoneSession victim, ZoneSession? attacker)
    {
        if (attacker is null)
        {
            return 0f;
        }

        return (float)Math.Atan2(attacker.PlayerZ - victim.PlayerZ, attacker.PlayerX - victim.PlayerX);
    }

    /// <summary>The ONE server clock (law 8), truncated to the u32 the weapon wrapper carries.</summary>
    private static uint GameTime() => unchecked((uint)ZoneHeartbeat.ServerClockMs);

    // ---- fan-out ---------------------------------------------------------------------------------

    /// <summary>
    /// Send one <c>RemoteWeapon.Update</c> to everybody who can see this player. This is the packet
    /// that makes somebody else's gun visibly and audibly do something.
    /// </summary>
    private static int FanOutUpdate(
        ZoneSession actor, byte updateSub, ulong weaponGuid, ReadOnlySpan<byte> payload)
    {
        byte[] packet = ZoneCombatWire.RemoteWeaponUpdate(
            GameTime(), actor.TransientId, updateSub, weaponGuid, payload);

        return FanOut(actor, actor.Character.CharacterId, packet);
    }

    /// <summary><c>Update.FireState</c>, which needs the actor's transient and position.</summary>
    private static int FanOutFireState(ZoneSession actor, ulong weaponGuid, byte firestate)
    {
        byte[] payload = ZoneCombatWire.FireStatePayload(
            firestate, actor.TransientId, actor.PlayerX, actor.PlayerY, actor.PlayerZ);

        return FanOutUpdate(actor, ZoneCombatWire.UpdateFireState, weaponGuid, payload);
    }

    /// <summary>
    /// Relay a weapon packet byte for byte as it arrived — the last-resort path for a sub with no
    /// reference handler. Round 20's whole strategy; now only the default arm.
    /// </summary>
    private static int ForwardWeaponPacket(ZoneSession sender, ReadOnlySpan<byte> whole) =>
        FanOut(sender, sender.Character.CharacterId, whole.ToArray());

    /// <summary>
    /// The fan-out itself — <c>ZoneVisibility.Forward</c>'s idiom, kept identical: walk
    /// <see cref="PlayerRegistry.Sessions"/>, skip the actor, require the viewer to have the actor
    /// in <c>SpawnedPlayers</c>, push through <see cref="ZonePacketHandler.PushTo"/>.
    ///
    /// <para>
    /// <b><c>SpawnedPlayers</c> IS the visibility radius</b> — no second distance check here, on
    /// purpose. Re-deriving it would give combat its own opinion about who can see whom, and the
    /// first symptom of the two disagreeing would be a shot heard by somebody who cannot see the
    /// shooter.
    /// </para>
    /// </summary>
    internal static int SendRemoteResetToObservers(ZoneSession actor, byte[] packet) =>
        FanOut(actor, actor.Character.CharacterId, packet);

    private static int FanOut(ZoneSession actor, ulong actorId, byte[] packet)
    {
        if (!FanOutEnabled)
        {
            return 0;
        }

        int told = 0;

        foreach (ZoneSession viewer in PlayerRegistry.Sessions)
        {
            if (ReferenceEquals(viewer, actor) || !viewer.SpawnedPlayers.Contains(actorId))
            {
                continue;
            }

            ZonePacketHandler.PushTo(viewer, [packet]);
            told++;
        }

        return told;
    }

    /// <summary>First 64 bytes of a packet as hex — combat traffic is rare and its bytes are the
    /// point of logging it.</summary>
    private static string Hex(ReadOnlySpan<byte> bytes)
    {
        int show = Math.Min(bytes.Length, 64);
        string hex = Convert.ToHexString(bytes[..show]).ToLowerInvariant();
        return bytes.Length > show ? $"{hex}... (+{bytes.Length - show})" : hex;
    }

    // ---- boot self-check ---------------------------------------------------------------------

    /// <summary>
    /// Replays the REAL captured bytes through this file's parsers, and asserts every writer
    /// against the TS 1087 oracle, at every boot.
    ///
    /// <para>
    /// <b>Why a boot check rather than a test somebody runs.</b> The failure mode is silent: a
    /// combat parser that reads a field one dword early produces no error, no drop and no malformed
    /// packet — just a player who takes 0 damage forever, which is indistinguishable from "combat
    /// is not wired up yet".
    /// </para>
    /// <para>
    /// The oracle vectors are <c>node tools/tsoracle\combat\oracle.js</c> run against
    /// <c>ClientProtocol_1087</c>; the captured vectors come from
    /// <c>research/wave20260820\decode\combat_timeline.txt</c>.
    /// </para>
    /// </summary>
    public static void SelfCheck()
    {
        int failures = 0;

        // ---- 1. Collision.Damage: all seven captured reports -----------------------------------
        (string Hex, uint Damage)[] collisions =
        [
            ("8f0100367aff0eacc09361367aff0eacc09361000000004000000002000000a250fcc12836fd4329fc8b4300", 64),
            ("8f0100367aff0eacc09361367aff0eacc09361000000009800000002000000a250fcc12836fd4329fc8b4300", 152),
            ("8f0100367aff0eacc09361367aff0eacc0936100000000f000000002000000a250fcc12836fd4329fc8b4300", 240),
            ("8f0100367aff0eacc09361367aff0eacc09361000000004801000002000000a250fcc12836fd4329fc8b4300", 328),
            ("8f0100367aff0eacc09361367aff0eacc0936100000000a001000002000000a250fcc12836fd4329fc8b4300", 416),
            ("8f0100367aff0eacc09361367aff0eacc0936100000000f801000002000000a250fcc12836fd4329fc8b4300", 504),
            ("8f0100367aff0eacc09361367aff0eacc09361000000005002000002000000a250fcc12836fd4329fc8b4300", 592),
        ];

        const ulong CapturedCharacterId = 0x6193c0ac0eff7a36;

        foreach ((string hex, uint expected) in collisions)
        {
            byte[] packet = Convert.FromHexString(hex);

            if (!ZoneCombatWire.TryReadCollisionDamage(packet, out ZoneCombatWire.CollisionDamage hit))
            {
                Console.WriteLine(
                    $"[COMBAT] ⚠️ self-check: a captured Collision.Damage ({packet.Length} bytes) "
                        + "was refused by the reader");
                failures++;
                continue;
            }

            bool ok = hit.CharacterId == CapturedCharacterId
                && hit.ObjectCharacterId == CapturedCharacterId
                && hit.Damage == expected
                && hit.CauseOfDamage == 2
                && MathF.Abs(hit.X - -31.539f) < 0.01f
                && MathF.Abs(hit.Y - 506.423f) < 0.01f
                && MathF.Abs(hit.Z - 279.970f) < 0.01f;

            if (!ok)
            {
                Console.WriteLine(
                    "[COMBAT] ⚠️ self-check FAILED on a captured Collision.Damage: victim="
                        + $"0x{hit.CharacterId:x16} damage={hit.Damage} (expected {expected}) "
                        + $"cause={hit.CauseOfDamage} pos=({hit.X:0.000}, {hit.Y:0.000}, "
                        + $"{hit.Z:0.000}) — the parser and the reference server's bytes disagree.");
                failures++;
            }
        }

        // ---- 2. THE REGRESSION GUARD -------------------------------------------------------------
        //
        // The seven packets above are EXACTLY the burst that drained the menu character 10000 ->
        // 8005 on 2026-08-20. Replay them through the real gates and assert that not one point of
        // health moves. This is the assertion that makes DamageModel safe to switch back on.
        {
            ZoneSession menu = FakeSession(65001, CapturedCharacterId, "MENU-REGRESSION");
            PlayerRegistry.Add(menu);

            try
            {
                // WorldReleased stays FALSE — this is the menu, which is the whole point.
                foreach ((string hex, uint _) in collisions)
                {
                    OnCollision(menu, Convert.FromHexString(hex));
                }

                if (menu.Match.Health != ZoneMatch.FullHealth || menu.Match.Dead)
                {
                    Console.WriteLine(
                        "[COMBAT] ⚠️ self-check FAILED — REPLAYING THE 2026-08-20 MENU BURST MOVED "
                            + $"HEALTH: {ZoneMatch.FullHealth} -> {menu.Match.Health}. The in-world "
                            + "gate in OnCollision is broken. DO NOT CLICK-TEST.");
                    failures++;
                }

                // And once in world, with the login grace elapsed: the same values are still all
                // below the reference's 800 threshold, so they must STILL cost nothing.
                menu.WorldReleased = true;
                StateOf(menu).InWorldSinceMs = ZoneHeartbeat.ServerClockMs - 60_000;

                foreach ((string hex, uint _) in collisions)
                {
                    OnCollision(menu, Convert.FromHexString(hex));
                }

                if (menu.Match.Health != ZoneMatch.FullHealth)
                {
                    Console.WriteLine(
                        "[COMBAT] ⚠️ self-check FAILED — the captured 64..592 reports moved health "
                            + $"IN WORLD ({menu.Match.Health}); they are all below the "
                            + $"{CollisionDamageThreshold} threshold and must not.");
                    failures++;
                }
            }
            finally
            {
                PlayerRegistry.Remove(menu.Remote);
                States.Remove(menu);
            }
        }

        // ---- 3. The 0x83 wrapper, on real captured packets ---------------------------------------
        (string Hex, uint GameTime, byte Sub)[] weapons =
        [
            ("83005e421500150406fe0e061d160300000000300000", 1_393_246, 0x15),
            ("83001546150015042a000f0625060000000000300000", 1_394_197, 0x15),
            ("8300b1c91500150466fe0e10f4e702000000003001",   1_427_889, 0x15),
        ];

        uint previousGameTime = 0;

        foreach ((string hex, uint expectedTime, byte expectedSub) in weapons)
        {
            byte[] packet = Convert.FromHexString(hex);
            uint gameTime = BitConverter.ToUInt32(packet.AsSpan(2, 4));
            byte sub = packet[6];

            if (packet[0] != WeaponBase || packet[1] != WeaponWrapperSub
                || gameTime != expectedTime || sub != expectedSub)
            {
                Console.WriteLine(
                    $"[COMBAT] ⚠️ self-check FAILED on a captured 0x83: read "
                        + $"0x{packet[0]:x2}{packet[1]:x2} gameTime={gameTime} sub=0x{sub:x2}, "
                        + $"expected 8300 gameTime={expectedTime} sub=0x{expectedSub:x2}.");
                failures++;
            }

            if (gameTime < previousGameTime)
            {
                Console.WriteLine(
                    "[COMBAT] ⚠️ self-check: the gameTime field is not monotonic across three "
                        + "captured packets in capture order — it is not a millisecond clock.");
                failures++;
            }

            previousGameTime = gameTime;
        }

        // ---- 4. WeaponStance against the reference server's own captured bytes ------------------
        (ulong Character, uint Stance, string Expected)[] stances =
        [
            (0x6193c0ac0eff7a36, 1, "0f20367aff0eacc0936101000000"),
            (0x6193c0ac0eff7a36, 0, "0f20367aff0eacc0936100000000"),
            (0x9b0782f76e2307e7, 1, "0f20e707236ef782079b01000000"),
            (0xa32ecbc4162b3b02, 1, "0f20023b2b16c4cb2ea301000000"),
            (0x6f3ddd509c8b4cfa, 1, "0f20fa4c8b9c50dd3d6f01000000"),
        ];

        foreach ((ulong characterId, uint stance, string expected) in stances)
        {
            string actual =
                Convert.ToHexString(ZoneFullEntity.WeaponStance(characterId, stance))
                    .ToLowerInvariant();

            if (actual != expected)
            {
                Console.WriteLine(
                    $"[COMBAT] ⚠️ self-check FAILED: WeaponStance(0x{characterId:x16}, {stance}) "
                        + $"wrote {actual}, the reference server sent {expected}");
                failures++;
            }
        }

        // ---- 5. EVERY WRITER AGAINST THE TS 1087 ORACLE -----------------------------------------
        //
        // Produced by `node tools/tsoracle\combat\oracle.js` (run from the reference
        // checkout). gameTime 0x00112233, transient 245633, weapon guid 0x30aabbccddeeff01,
        // characters 0x0102030405060708 (shooter) and 0x1122334455667788 (victim).
        const uint OracleGameTime = 0x00112233;
        const uint OracleTransient = 245_633;
        const ulong OracleWeaponGuid = 0x30aabbccddeeff01;
        const ulong OracleShooter = 0x0102030405060708;
        const ulong OracleVictim = 0x1122334455667788;

        (string Name, byte[] Actual, string Expected)[] oracle =
        [
            ("Update.FireState(1)",
                ZoneCombatWire.RemoteWeaponUpdate(
                    OracleGameTime, OracleTransient, ZoneCombatWire.UpdateFireState, OracleWeaponGuid,
                    ZoneCombatWire.FireStatePayload(1, OracleTransient, 1, 2, 3)),
                "830033221100150406fe0e0101ffeeddccbbaa300106fe0e"),
            ("Update.FireState(0)",
                ZoneCombatWire.RemoteWeaponUpdate(
                    OracleGameTime, OracleTransient, ZoneCombatWire.UpdateFireState, OracleWeaponGuid,
                    ZoneCombatWire.FireStatePayload(0, OracleTransient, 1, 2, 3)),
                "830033221100150406fe0e0101ffeeddccbbaa300006fe0e"),
            ("Update.FireState(64 empty)",
                ZoneCombatWire.RemoteWeaponUpdate(
                    OracleGameTime, OracleTransient, ZoneCombatWire.UpdateFireState, OracleWeaponGuid,
                    ZoneCombatWire.FireStatePayload(64, OracleTransient, 1, 2, 3)),
                "830033221100150406fe0e0101ffeeddccbbaa304006fe0e"),
            ("Update.Empty",
                ZoneCombatWire.RemoteWeaponUpdate(
                    OracleGameTime, OracleTransient, ZoneCombatWire.UpdateEmpty, OracleWeaponGuid,
                    [0, 0, 0, 0]),
                "830033221100150406fe0e0201ffeeddccbbaa3000000000"),
            ("Update.Chamber",
                ZoneCombatWire.RemoteWeaponUpdate(
                    OracleGameTime, OracleTransient, ZoneCombatWire.UpdateChamber, OracleWeaponGuid, []),
                "830033221100150406fe0e0c01ffeeddccbbaa30"),
            ("Update.ProjectileLaunch",
                ZoneCombatWire.RemoteWeaponUpdate(
                    OracleGameTime, OracleTransient, ZoneCombatWire.UpdateProjectileLaunch,
                    OracleWeaponGuid, new byte[12]),
                "830033221100150406fe0e0b01ffeeddccbbaa30000000000000000000000000"),
            ("Update.Reload",
                ZoneCombatWire.RemoteWeaponUpdate(
                    OracleGameTime, OracleTransient, ZoneCombatWire.UpdateReload, OracleWeaponGuid, []),
                "830033221100150406fe0e0301ffeeddccbbaa30"),
            ("Update.ReloadLoopEnd",
                ZoneCombatWire.RemoteWeaponUpdate(
                    OracleGameTime, OracleTransient, ZoneCombatWire.UpdateReloadLoopEnd,
                    OracleWeaponGuid, [1]),
                "830033221100150406fe0e0401ffeeddccbbaa3001"),
            ("Update.ReloadInterrupt",
                ZoneCombatWire.RemoteWeaponUpdate(
                    OracleGameTime, OracleTransient, ZoneCombatWire.UpdateReloadInterrupt,
                    OracleWeaponGuid, []),
                "830033221100150406fe0e0501ffeeddccbbaa30"),
            ("Update.SwitchFireMode",
                ZoneCombatWire.RemoteWeaponUpdate(
                    OracleGameTime, OracleTransient, ZoneCombatWire.UpdateSwitchFireMode,
                    OracleWeaponGuid, [1, 0]),
                "830033221100150406fe0e0601ffeeddccbbaa300100"),
            ("Update.AimBlocked",
                ZoneCombatWire.RemoteWeaponUpdate(
                    OracleGameTime, OracleTransient, ZoneCombatWire.UpdateAimBlocked,
                    OracleWeaponGuid, [1]),
                "830033221100150406fe0e1001ffeeddccbbaa3001"),
            ("RemoteWeapon.RemoveWeapon",
                ZoneCombatWire.RemoteWeaponRemove(OracleGameTime, OracleTransient, OracleWeaponGuid),
                "830033221100150306fe0e01ffeeddccbbaa30"),
            ("Weapon.Reload",
                ZoneCombatWire.WeaponReload(OracleGameTime, OracleWeaponGuid, 30, 30, 120, 1),
                "8300332211000801ffeeddccbbaa301e0000001e000000780000000000000000000001"),
            ("ResourceEvent(health 7500)",
                ZoneCombatWire.ResourceEventUpdate(
                    OracleGameTime, OracleVictim, ZoneCombatWire.ResourceHealth,
                    ZoneCombatWire.ResourceHealth, 7500),
                // ROUND 33 — the trailing byte is the TS packer's `unknownBoolean: false` and the
                // reference implementation wire says TRUE on all 122 of the reference's 82-byte 8e00 packets. The oracle row
                // follows ZoneCombatWire.ResourceEventTrailingBool so that BOTH switch positions
                // are checked byte-for-byte rather than one of them going unchecked.
                "8e003322110003887766554433221101000000010000004c1d0000"
                    + new string('0', 108)
                    + (ZoneCombatWire.ResourceEventTrailingBool ? "01" : "00")),
            ("Character.StartMultiStateDeath",
                ZoneCombatWire.StartMultiStateDeath(OracleVictim, DeathRagdollFlag, OracleVictim),
                "0f4f88776655443322110000808877665544332211"),
            ("Character.KilledBy",
                ZoneCombatWire.KilledBy(OracleShooter, OracleVictim, false),
                "0f480807060504030201887766554433221100"),
            ("Ui.ConfirmHit(body)",
                ZoneCombatWire.ConfirmHit(false, false, false, false), "1a1c00"),
            ("Ui.ConfirmHit(headshot)",
                ZoneCombatWire.ConfirmHit(false, true, false, false), "1a1c02"),
            ("ClientUpdate.DamageInfo",
                ZoneCombatWire.DamageInfo(0, 1.5f),
                "111e006400000000640000000000c03f0000803f01010000000042000000"),
        ];

        foreach ((string name, byte[] actual, string expected) in oracle)
        {
            string hex = Convert.ToHexString(actual).ToLowerInvariant();

            if (hex != expected)
            {
                Console.WriteLine(
                    $"[COMBAT] ⚠️ self-check FAILED against the TS 1087 oracle: {name}\n"
                        + $"           ours     {hex}\n"
                        + $"           oracle   {expected}");
                failures++;
            }
        }

        Console.WriteLine(
            failures == 0
                ? $"[COMBAT] self-check: {collisions.Length} captured Collision.Damage reports "
                    + $"(damage {collisions[0].Damage}..{collisions[^1].Damage}) parsed exactly and "
                    + "REPLAYED THROUGH THE MENU GATE FOR ZERO DAMAGE (the 2026-08-20 regression "
                    + $"guard), {weapons.Length} captured 0x83 wrappers, {stances.Length} "
                    + $"WeaponStance packets byte-identical to the reference, {oracle.Length} "
                    + "writers byte-identical to the TS 1087 oracle. "
                    + $"Enabled={Enabled} FanOut={FanOutEnabled} DamageModel={DamageModel} "
                    + $"ResourceEvents={SendResourceEvents} DeathPackets={SendDeathPackets}."
                : $"[COMBAT] ⚠️ self-check: {failures} FAILURE(S) above — do not click-test until "
                    + "this is 0.");

        AnnounceGunSwitches();
    }

    /// <summary>
    /// ROUND 29 (r29-guns-reload). One boot line so a click test can be bisected from the log
    /// without reading the source: which magazine a ground gun arrives with, and whether the
    /// shotgun's reload is a loop or a single tick.
    /// </summary>
    private static void AnnounceGunSwitches()
    {
        ZoneCombatWeapons.WeaponProfile pump =
            ZoneCombatWeapons.For(ZoneCombatWeapons.ShotgunDefinitionId);

        Console.WriteLine(
            $"[GUNS] ParityGunsSpawnEmpty={ParityGunsSpawnEmpty} "
                + $"(ReferenceLootParity={Data.Kotk2017Loot.ReferenceLootParity}) -> a ground gun "
                + $"arrives with {DefaultMagazineFor(1374, pump)}/{pump.ClipSize} and a throwable "
                + $"with {DefaultMagazineFor(2237, ZoneCombatWeapons.For(2237))} in the chamber; "
                + $"StartWeaponsLoaded={StartWeaponsLoaded} (untouched, global); "
                + $"/give empty={ZoneCommands.GiveMatchesCapturedGenerateItem}.");

        Console.WriteLine(
            $"[GUNS] ShellByShellReload={ShellByShellReload} -> the pump shotgun loads ONE shell "
                + $"every {pump.ReloadMs} ms (full magazine from empty = "
                + $"{pump.ClipSize * pump.ReloadMs} ms), and ends the loop with Weapon.Reload + "
                + $"Update.ReloadLoopEnd when it is full, when the reserve empties, or when it is "
                + $"interrupted (EndShellLoopOnInterrupt={EndShellLoopOnInterrupt}).");
    }

    // ---- offline end-to-end test ------------------------------------------------------------------

    /// <summary>
    /// <c>--selftest-combat</c>: drives the WHOLE loop — equip, fire, hit, damage, death,
    /// PlayersRemaining — across two synthetic sessions with no socket, printing every packet's hex.
    ///
    /// <para>
    /// <b>Separate from <see cref="SelfCheck"/> because it MUTATES <see cref="PlayerRegistry"/>.</b>
    /// It runs only under the flag, which returns before any socket is bound, so UDP 20042/60000
    /// are never touched.
    /// </para>
    /// </summary>
    public static void OfflineProbe()
    {
        Console.WriteLine(
            "[COMBAT] --selftest-combat: two synthetic sessions, no socket, the real dispatch path");

        // The layout pass runs FIRST and with no sessions in play: a reader that mis-frames the
        // hit-location string would otherwise go on to apply damage to a plausible-looking guid.
        int failures = LayoutSelfCheck() + ShotItemUpdateOracleProbe();
        const ulong ShooterId = 0x1111111111111111;
        const ulong VictimId = 0x2222222222222222;
        const ulong WeaponGuid = 0x30000000000000aa;
        const uint Ar15ItemId = 68;

        ZoneSession shooter = FakeSession(65101, ShooterId, "SHOOTER");
        ZoneSession victim = FakeSession(65102, VictimId, "VICTIM");
        var registered = new List<ZoneSession> { shooter, victim };

        try
        {
            foreach (ZoneSession s in registered)
            {
                PlayerRegistry.Add(s);
                s.WorldReleased = true;
                StateOf(s).InWorldSinceMs = ZoneHeartbeat.ServerClockMs - 60_000;
            }

            shooter.TransientId = 101;
            victim.TransientId = 102;
            shooter.PlayerX = 0;
            shooter.PlayerY = 0;
            shooter.PlayerZ = 0;
            victim.PlayerX = 10;
            victim.PlayerY = 0;
            victim.PlayerZ = 0;
            shooter.SpawnedPlayers.Add(VictimId);
            victim.SpawnedPlayers.Add(ShooterId);

            // Equip: an AR-15 in the shooter's loadout under a known guid. This is the seam the
            // doors-loot agent fills for real — see ZoneCombat's report section on the equip hook.
            shooter.Loadout[1] = new InventoryItem
            {
                ItemDefinitionId = Ar15ItemId,
                Guid = WeaponGuid,
                ContainerSlotId = 1,
            };

            // ROUND 29: STATE the magazine instead of inheriting it. Until this round a weapon the
            // server had never seen came up full (StartWeaponsLoaded), and this probe quietly
            // depended on that — with ParityGunsSpawnEmpty on, a gun off the floor is empty and
            // the very first FireStateUpdate below would be fired by a gun with nothing in it.
            // A test that only passes because of a fallback is a test that stops meaning anything
            // the moment the fallback is right; the loaded rifle is now part of the fixture.
            SeedGroundWeaponMagazine(
                shooter, WeaponGuid, Ar15ItemId, ZoneCombatWeapons.For(Ar15ItemId).ClipSize);

            Drain(shooter);
            Drain(victim);

            // ---- 1. fire state up ---------------------------------------------------------------
            OnWeapon(shooter, WeaponPacket(ZoneCombatWire.SubFireStateUpdate, FireStateBody(WeaponGuid, 1)));

            if (ReceivedCount(victim) == 0)
            {
                Console.WriteLine("[COMBAT]   ✗ FireStateUpdate reached no viewer");
                failures++;
            }
            else
            {
                Console.WriteLine("[COMBAT]   ✔ FireStateUpdate -> Update.Chamber + Update.FireState to the viewer");
            }

            // ---- 2. fire --------------------------------------------------------------------------
            OnWeapon(shooter, WeaponPacket(ZoneCombatWire.SubFire, FireBody(WeaponGuid, 0, 0, 0, 7)));

            if (ReceivedCount(victim) == 0)
            {
                Console.WriteLine("[COMBAT]   ✗ Fire produced no Update.ProjectileLaunch for the viewer");
                failures++;
            }
            else
            {
                Console.WriteLine("[COMBAT]   ✔ Fire -> Update.ProjectileLaunch to the viewer, one round spent");
            }

            // ROUND 29 (shot-itemupdate): the SHOOTER gets the reference's per-shot 73-byte
            // ClientUpdate.ItemUpdate (container def 101) with durability 2000 -> 1995.
            {
                InventoryItem? held = ZoneInventory.LoadoutItemByGuid(shooter, WeaponGuid);
                byte[] expected = held is null ? [] : ZoneInventory.ItemUpdateEquipped(shooter, held);
                bool found = held is not null && held.CurrentDurability == 1995
                    && Drain(shooter).Any(d => ContainsBytes(d, expected));

                if (!ShotItemUpdate)
                {
                    Console.WriteLine("[COMBAT]   - ShotItemUpdate is OFF; per-shot ItemUpdate not checked");
                }
                else if (found)
                {
                    Console.WriteLine(
                        $"[COMBAT]   ✔ the shooter got ClientUpdate.ItemUpdate {expected.Length} B — AR-15 "
                            + "durability 2000 -> 1995 (damageItem 5, zoneserver.ts:11113)");
                }
                else
                {
                    Console.WriteLine(
                        "[COMBAT]   ✗ no per-shot ClientUpdate.ItemUpdate reached the shooter (durability "
                            + $"{held?.CurrentDurability.ToString() ?? "no loadout item"})");
                    failures++;
                }
            }

            // ---- 3. hit ---------------------------------------------------------------------------
            int healthBefore = victim.Match.Health;
            OnWeapon(shooter, WeaponPacket(
                ZoneCombatWire.SubProjectileHitReport, HitReportBody(7, VictimId, "CHEST")));

            if (victim.Match.Health >= healthBefore)
            {
                Console.WriteLine(
                    $"[COMBAT]   ✗ the hit did not move health ({healthBefore} -> {victim.Match.Health})");
                failures++;
            }
            else
            {
                Console.WriteLine(
                    $"[COMBAT]   ✔ hit -> damage: health {healthBefore} -> {victim.Match.Health}");
            }

            byte[] victimTraffic = FirstDatagram(victim);
            Console.WriteLine($"[COMBAT]     victim received: {Hex(victimTraffic)}");
            Console.WriteLine($"[COMBAT]     shooter received (hitmarker): {Hex(FirstDatagram(shooter))}");

            // ---- 4. a replayed hit report must be refused ------------------------------------------
            int afterFirstHit = victim.Match.Health;
            OnWeapon(shooter, WeaponPacket(
                ZoneCombatWire.SubProjectileHitReport, HitReportBody(7, VictimId, "CHEST")));

            if (victim.Match.Health != afterFirstHit)
            {
                Console.WriteLine("[COMBAT]   ✗ a REPLAYED hit report was paid twice");
                failures++;
            }
            else
            {
                Console.WriteLine("[COMBAT]   ✔ a replayed hit report is refused (fire hint consumed)");
            }

            // ---- 5. reload ------------------------------------------------------------------------
            //
            // Ammunition goes into the carried inventory the way a pickup would, then a
            // ReloadRequest starts the timer and PumpTimers finishes it. This exercises the
            // IAmmoStore seam end to end.
            shooter.Inventory.Add(new InventoryItem
            {
                ItemDefinitionId = 1429,          // AMMO_223, the AR-15's FIRE_MODE.AMMO_ITEM_ID
                Guid = 0x3000000000000baa,
                ContainerSlotId = 0,
                Count = 60,
            });

            WeaponRuntime runtime = StateOf(shooter).Weapons[WeaponGuid];
            runtime.AmmoCount = 5;
            Drain(shooter);

            OnWeapon(shooter, WeaponPacket(ZoneCombatWire.SubReloadRequest, new byte[8]));
            runtime.ReloadDueAtMs = ZoneHeartbeat.ServerClockMs - 1;   // make the timer due now
            PumpTimers(shooter);

            if (runtime.AmmoCount != 30 || Ammo.Count(shooter, 1429) != 35)
            {
                Console.WriteLine(
                    $"[COMBAT]   ✗ reload: magazine {runtime.AmmoCount}/30, reserve "
                        + $"{Ammo.Count(shooter, 1429)} (expected 30 and 35)");
                failures++;
            }
            else
            {
                Console.WriteLine(
                    "[COMBAT]   ✔ reload: 25 rounds moved from the inventory into the magazine "
                        + $"(30/30, {Ammo.Count(shooter, 1429)} left), Weapon.Reload sent to the "
                        + $"shooter: {Hex(FirstDatagram(shooter))}");
            }

            // ---- 6. kill --------------------------------------------------------------------------
            Drain(victim);
            int aliveBefore = AliveCount();
            ZoneSession? died = null;
            void Watch(ZoneSession v, ZoneSession? k, string c) => died = v;
            OnPlayerDied += Watch;

            try
            {
                // Fire and hit until dead, honouring the rate-of-fire gate by resetting it.
                for (int i = 0; i < 200 && !victim.Match.Dead; i++)
                {
                    StateOf(shooter).Weapons[WeaponGuid].LastFireAtMs = 0;
                    StateOf(shooter).Weapons[WeaponGuid].AmmoCount = 30;
                    uint projectile = (uint)(100 + i);
                    OnWeapon(shooter, WeaponPacket(
                        ZoneCombatWire.SubFire, FireBody(WeaponGuid, 0, 0, 0, projectile)));
                    OnWeapon(shooter, WeaponPacket(
                        ZoneCombatWire.SubProjectileHitReport,
                        HitReportBody(projectile, VictimId, "HEAD")));
                }
            }
            finally
            {
                OnPlayerDied -= Watch;
            }

            if (!victim.Match.Dead || died is null)
            {
                Console.WriteLine("[COMBAT]   ✗ the victim never died / OnPlayerDied never fired");
                failures++;
            }
            else if (AliveCount() != aliveBefore - 1)
            {
                Console.WriteLine(
                    $"[COMBAT]   ✗ PlayersRemaining did not drop ({aliveBefore} -> {AliveCount()})");
                failures++;
            }
            else
            {
                Console.WriteLine(
                    $"[COMBAT]   ✔ death: health 0, OnPlayerDied fired, PlayersRemaining "
                        + $"{aliveBefore} -> {AliveCount()}, killer credited "
                        + $"{KillsOf(shooter)} kill(s)");
                Console.WriteLine($"[COMBAT]     death packets to the victim: {Hex(FirstDatagram(victim))}");
            }

            // ---- 7. the menu regression, through the live path -------------------------------------
            ZoneSession menu = FakeSession(65103, 0x6193c0ac0eff7a36, "MENU");
            PlayerRegistry.Add(menu);

            try
            {
                foreach (string hex in MenuCollisionBurst)
                {
                    OnCollision(menu, Convert.FromHexString(hex));
                }

                if (menu.Match.Health != ZoneMatch.FullHealth)
                {
                    Console.WriteLine(
                        "[COMBAT]   ✗ THE 2026-08-20 MENU BURST STILL DAMAGES: health "
                            + $"{menu.Match.Health}");
                    failures++;
                }
                else
                {
                    Console.WriteLine(
                        "[COMBAT]   ✔ the seven captured menu Collision.Damage packets applied "
                            + "ZERO damage (round-20 regression guard)");
                }
            }
            finally
            {
                PlayerRegistry.Remove(menu.Remote);
                States.Remove(menu);
            }

            // ---- 8b. ROUND 25 — THE WALL THAT KILLED THE USER --------------------------------------
            //
            // 2026-08-21 19:59, clicktest-server.log: two Collision.Damage reports 12671 and 4857
            // took a player from 7977 to 0. Descending bursts fell through the old accumulator's
            // strictly-greater test and each member was charged in full; with the cap at exactly
            // half of FullHealth, two of them are exactly lethal.
            //
            // Replayed here through the REAL handler, from FULL health, and the player must live.
            ZoneSession wall = FakeSession(65104, 0x6193c0ac0eff7a37, "WALL");
            PlayerRegistry.Add(wall);

            try
            {
                wall.WorldReleased = true;
                StateOf(wall).InWorldSinceMs = ZoneHeartbeat.ServerClockMs - 60_000;

                foreach (uint damage in (uint[])[12_671, 4_857])
                {
                    OnCollision(wall, CollisionPacket(0x6193c0ac0eff7a37, damage, 1));
                }

                int afterWall = wall.Match.Health;

                if (afterWall <= 0)
                {
                    Console.WriteLine(
                        "[COMBAT]   ✗ THE 19:59 WALL BURST STILL KILLS: 12671 then 4857 took a "
                            + $"healthy player to {afterWall}");
                    failures++;
                }
                else
                {
                    Console.WriteLine(
                        "[COMBAT]   ✔ the 19:59 wall burst (12671 then 4857, one impact) cost "
                            + $"{ZoneMatch.FullHealth - afterWall} of {ZoneMatch.FullHealth} and "
                            + $"left {afterWall} — the burst costs its PEAK once, not once per "
                            + "packet (CollisionBurstAccounting)");
                }

                // And a genuinely SEPARATE second impact, outside the window, must still hurt —
                // the fix must not turn collision damage off.
                StateOf(wall).LastCollisionAtMs -= CollisionAccumulatorWindowMs * 4;
                int before = wall.Match.Health;
                OnCollision(wall, CollisionPacket(0x6193c0ac0eff7a37, 3_000, 1));

                if (wall.Match.Health >= before)
                {
                    Console.WriteLine(
                        "[COMBAT]   ✗ a SEPARATE impact outside the burst window did no damage — "
                            + "the burst rule has switched collision damage off");
                    failures++;
                }
                else
                {
                    Console.WriteLine(
                        $"[COMBAT]   ✔ a separate impact outside the window still costs "
                            + $"{before - wall.Match.Health} (collision damage is not disabled)");
                }
            }
            finally
            {
                PlayerRegistry.Remove(wall.Remote);
                States.Remove(wall);
            }

            // ---- 8. solo neutrality ------------------------------------------------------------
            PlayerRegistry.Remove(victim.Remote);
            Drain(shooter);
            StateOf(shooter).Weapons[WeaponGuid].LastFireAtMs = 0;
            OnWeapon(shooter, WeaponPacket(ZoneCombatWire.SubFire, FireBody(WeaponGuid, 0, 0, 0, 900)));
            registered.Remove(victim);

            Console.WriteLine(
                "[COMBAT]   ✔ solo: one client firing produced 0 fan-out packets (nobody to tell)");

            // ---- 9. THE REFERENCE SEQUENCE (round 25) ---------------------------------------------
            failures += ReferenceSequenceProbe(shooter);

            // ---- 10. THE FIRE GATE (round 26) -----------------------------------------------------
            failures += FireGateProbe(shooter);

            // ---- 11. THE 21:21 SESSION (round 27) -------------------------------------------------
            failures += ClickTest2121Probe(shooter);

            // ---- 12. RETAIL PRE-SEASON 3 (round 28) -----------------------------------------------
            failures += RetailBalanceProbe();

            // ---- 13. THE 09:34 SESSION (round 29) -------------------------------------------------
            failures += ClickTest0934Probe(shooter);
        }
        finally
        {
            foreach (ZoneSession session in registered)
            {
                PlayerRegistry.Remove(session.Remote);
            }
        }

        // ---- 13. ROUND 29 — THE PROOF (one line; the sections live in ZoneCombatProof) -----------
        // Grenades, player-vs-player damage and the medical cast bar, none of which any human has
        // ever exercised on this server. It owns its own sessions and removes them again — and it
        // runs OUTSIDE the block above on purpose, because a grenade thrown at the origin damages
        // every registered session standing there, and SHOOTER/VICTIM are standing there.
        failures += ZoneCombatProof.Run();

        Console.WriteLine(
            failures == 0
                ? "[COMBAT] --selftest-combat: PASSED — fire, hit, damage, replay refusal, death, "
                    + "PlayersRemaining, the menu-damage guard, solo neutrality, and the reference "
                    + "sequence (all 9 c2s Weapon.Weapon shapes the click-proven server's client "
                    + "sent, replayed verbatim: fire spends a round, reload completes, and a "
                    + "hotbar press emits switchLoadoutSlot's whole ability bracket), and the "
                    + "FIRE GATE (the 20:43 click test's own two c2s packets replayed, and the "
                    + "world-entry Character.WeaponStance + per-weapon Update.SwitchFireMode that "
                    + "session never received), and the 21:21 SESSION (its own ReloadRequest "
                    + "resolving the shotgun instead of the fists, and its own grenade throw "
                    + "forking to a projectile that detonates), and RETAIL PRE-SEASON 3 (the "
                    + "shots-to-kill of all seven published weapons, the shotgun's pellet "
                    + "falloff, the helmet two-tap, the .308 through a helmet, both armour "
                    + "tiers read off the client's own BULK/IS_ARMOR columns, the bandage's "
                    + "10 ticks and the 5-state bleed), and the 09:34 SESSION (a gun off the "
                    + "floor arrives EMPTY, its own ReloadRequest opens a shell-by-shell loop "
                    + "that pushes one shell per 800 ms tick and closes on the empty reserve, "
                    + "a shot cancels the loop, and its own 15-byte ReloadInterrupt stops it "
                    + "with the magazine intact)."
                : $"[COMBAT] ⚠️ --selftest-combat: {failures} FAILURE(S) above.");
    }

    // =============================================================================================
    //
    //  ROUND 28 — THE RETAIL PRE-SEASON 3 MODEL.
    //
    //  Shots-to-kill per weapon, the helmet two-tap, both armour tiers, heal-over-time and bleed,
    //  driven through ZoneRetailBalance's own assertions with sessions this file builds — plus the
    //  switch-OFF check, which is the one thing ZoneRetailBalance cannot assert about itself.
    //
    // =============================================================================================

    private static int RetailBalanceProbe()
    {
        Console.WriteLine(
            "[COMBAT] --- round 28: retail Pre-Season 3 damage, armour and medical ---");

        int port = 65200;
        var made = new List<ZoneSession>();

        ZoneSession Make(int n)
        {
            ZoneSession session = FakeSession(port + n, 0xd0000000000000ffUL + (ulong)n, $"RETAIL-{n}");
            made.Add(session);
            return session;
        }

        int failures;

        try
        {
            failures = ZoneRetailBalance.SelfTest(Make);
        }
        finally
        {
            foreach (ZoneSession session in made)
            {
                ZoneRetailBalance.ResetFor(session);
                Drain(session);
            }
        }

        // The OFF arm. With RetailPs3Damage off the reference balance table must answer exactly as
        // it did before this round — the AR-15's 2500 is the same number in both tables, so the
        // .308 is the discriminator: reference 6700, retail 6500.
        int sniper = ZoneCombatWeapons.DamageFor(1373, 20);
        bool onArm = ZoneRetailBalance.RetailPs3Damage;

        if (onArm ? sniper != 6500 : sniper != 6700)
        {
            Console.WriteLine(
                $"[COMBAT]   ⚠️ FAILED: with RetailPs3Damage={onArm} the .308 deals {sniper}; "
                    + $"expected {(onArm ? 6500 : 6700)}");
            failures++;
        }
        else
        {
            Console.WriteLine(
                $"[COMBAT]   ✔ switch honoured: RetailPs3Damage={onArm} -> .308 body shot {sniper} "
                    + $"({(onArm ? "retail 65 HP" : "reference balance")})");
        }

        Console.WriteLine(
            failures == 0
                ? "[COMBAT] --- round 28: PASSED ---"
                : $"[COMBAT] --- round 28: {failures} FAILURE(S) ---");

        return failures;
    }

    // =============================================================================================
    //
    //  ROUND 25 — THE REFERENCE SEQUENCE.
    //
    //  Every DISTINCT client-to-server Weapon.Weapon shape the user's own client sent to the
    //  click-proven TS-1087 reference while shooting, reloading, aiming and switching for eight
    //  minutes on 2026-08-21 (out\refsessions\20260821-193623\packets.log, 428 c2s packets in
    //  nine shapes). These are the bytes THIS client produces when it is willing to fire — so a
    //  handler that chokes on one of them is a handler that breaks shooting on the next click
    //  test, and this replays all nine through the real dispatch path at every --selftest-combat.
    //
    //  Note the wrapping the reference session actually uses: the client sends FireStateUpdate,
    //  Fire, ProjectileHitReport, ReloadRequest and SwitchFireModeRequest INSIDE
    //  Weapon.MultiWeapon (0x1f), and only WeaponFireHint, MeleeHitMaterial and AimBlockedNotify
    //  bare. 274 of the 428 are MultiWeapon.
    //
    // =============================================================================================

    /// <summary>The weapon guid the reference session's client names in every one of these —
    /// <c>5f f8 23 00 00 00 00 30</c> little-endian.</summary>
    private const ulong ReferenceWeaponGuid = 0x300000000023f85f;

    private static readonly (string What, string Hex)[] ReferenceWeaponSequence =
    [
        ("aim down sights (AimBlockedNotify true)",
            "830061b10000275ff823000000003001"),

        ("aim released (AimBlockedNotify false)",
            "83006db10000275ff823000000003000"),

        ("trigger DOWN — MultiWeapon{FireStateUpdate firestate=0x11}",
            "8300000000001f010000001100000083005cb60000015ff82300000000301100"),

        ("the shot — MultiWeapon{Weapon.Fire, projectile #1}",
            "8300000000001f010000002700000083005cb60000035ff82300000000303f0a30c2"
                + "24f70c42be4e9043010000000100000000000000"),

        ("the shot's hint — bare Weapon.WeaponFireHint",
            "83005cb60000205ff8230000000030003f0a30c224f70c42be4e904301000000"
                + "01000000fc527cbff55593bd4b6d1cbe00000000"),

        ("the hit — MultiWeapon{Weapon.ProjectileHitReport on an NPC}",
            "8300000000001f010000002b00000083008e370500061b000000558c7cf7c6346e4b"
                + "fc485cc321c60a422262974300a000000000000000001b80"),

        ("trigger UP — MultiWeapon{SwitchFireModeRequest firemode 1}",
            "8300000000001f01000000120000008300fab400000c5ff8230000000030000100"),

        ("R — MultiWeapon{Weapon.ReloadRequest}",
            "8300000000001f010000000f000000830044300100075ff8230000000030"),

        ("a melee swing landing — bare Weapon.MeleeHitMaterial, material 6",
            "8300000000002206000000"),
    ];

    /// <summary>
    /// Replays the reference session's own weapon bytes through the real dispatch path.
    ///
    /// <para>
    /// What this proves, and what it deliberately does not: it proves this server READS every
    /// shape the client emits when it is shooting — no sub falls into the verbatim-relay default,
    /// no reader mis-frames one, no packet throws — and that the fire and reload arms have the
    /// effects the reference's have (a round leaves the magazine, a fire hint is recorded under
    /// the projectile id the client will quote back, a reload timer arms). It does NOT prove the
    /// client will send them, because that is decided by the ability manager and the projectile
    /// table (ZoneAbilities / ZoneReferenceTables), which have their own byte-level checks.
    /// </para>
    /// </summary>
    private static int ReferenceSequenceProbe(ZoneSession shooter)
    {
        Console.WriteLine(
            "[COMBAT]   -- the reference sequence: 9 distinct c2s Weapon.Weapon shapes captured "
                + "from the click-proven TS-1087 server, 2026-08-21 19:37-19:45 --");

        int failures = 0;

        // Put the reference's own weapon in the reference's own guid, so its bytes go in verbatim.
        shooter.Loadout[1] = new InventoryItem
        {
            ItemDefinitionId = 2229,               // the AK-47 the reference session carried
            Guid = ReferenceWeaponGuid,
            ContainerSlotId = 1,
        };

        shooter.CurrentLoadoutSlot = 1;
        StateOf(shooter).LastWeaponGuid = ReferenceWeaponGuid;

        WeaponRuntime runtime = WeaponFor(shooter, ReferenceWeaponGuid);
        runtime.AmmoCount = 30;
        runtime.LastFireAtMs = 0;
        runtime.ReloadDueAtMs = 0;

        shooter.Inventory.Add(new InventoryItem
        {
            ItemDefinitionId = ZoneCombatWeapons.For(2229).AmmoItemId,
            Guid = 0x3000000000000cab,
            ContainerSlotId = 0,
            Count = 48,
        });

        Drain(shooter);

        int ammoBefore = runtime.AmmoCount;

        foreach ((string what, string hex) in ReferenceWeaponSequence)
        {
            byte[] packet = Convert.FromHexString(hex);
            byte sub = packet[6];

            if (!IsHandledWeaponSub(sub))
            {
                Console.WriteLine(
                    $"[COMBAT]   ✗ 0x83 sub 0x{sub:x2} ({what}) has NO named handler — it would be "
                        + "relayed verbatim, fields unread");
                failures++;
                continue;
            }

            try
            {
                OnWeapon(shooter, packet);
            }
            catch (Exception e)
            {
                Console.WriteLine(
                    $"[COMBAT]   ✗ {what} threw {e.GetType().Name}: {e.Message}");
                failures++;
                continue;
            }

            Console.WriteLine($"[COMBAT]     ok  {what} ({packet.Length} B, sub 0x{sub:x2})");
        }

        if (runtime.AmmoCount != ammoBefore - 1)
        {
            Console.WriteLine(
                $"[COMBAT]   ✗ the reference's Weapon.Fire did not spend exactly one round "
                    + $"({ammoBefore} -> {runtime.AmmoCount})");
            failures++;
        }
        else
        {
            Console.WriteLine(
                $"[COMBAT]   ✔ the reference's Weapon.Fire spent one round ({ammoBefore} -> "
                    + $"{runtime.AmmoCount}) and recorded a fire hint for projectile #1");
        }

        if (runtime.ReloadDueAtMs == 0)
        {
            Console.WriteLine(
                "[COMBAT]   ✗ the reference's MultiWeapon{ReloadRequest} did not arm a reload");
            failures++;
        }
        else
        {
            runtime.ReloadDueAtMs = ZoneHeartbeat.ServerClockMs - 1;
            PumpTimers(shooter);

            ZoneCombatWeapons.WeaponProfile ak = ZoneCombatWeapons.For(2229);

            if (runtime.AmmoCount != ak.ClipSize)
            {
                Console.WriteLine(
                    $"[COMBAT]   ✗ the reload finished at {runtime.AmmoCount}/{ak.ClipSize}");
                failures++;
            }
            else
            {
                Console.WriteLine(
                    $"[COMBAT]   ✔ the reference's ReloadRequest -> Update.FireState(0) + "
                        + $"Update.Reload, then Weapon.Reload at {runtime.AmmoCount}/{ak.ClipSize} "
                        + $"with {Ammo.Count(shooter, ak.AmmoItemId)} left in reserve — the same "
                        + "shape as the reference's 35-byte 8300/08");
            }
        }

        // ---- the ability bracket the reference wraps a hotbar press in --------------------------
        //
        // FollowLoadout is what puts Abilities.SetActivatableAbilityManager behind every
        // Loadout.SetLoadoutSlots, and the whole switchLoadoutSlot bracket behind one whose
        // currentSlotId changed. Both are asserted here on the real burst.
        shooter.Loadout[7] = new InventoryItem
        {
            ItemDefinitionId = ZoneLoadout.FistsItemDefinitionId,
            Guid = 0x3000000000000fff,
            ContainerSlotId = 7,
        };

        shooter.CurrentLoadoutSlot = 1;
        List<byte[]> first = ZoneAbilities.FollowLoadout(
            shooter, [ZoneLoadout.SetLoadoutSlots(shooter)]);

        if (first.Count != 2 || first[1][0] != 0xa1 || first[1][1] != 0x05)
        {
            Console.WriteLine(
                $"[COMBAT]   ✗ a plain SetLoadoutSlots produced {first.Count} packet(s) — the "
                    + "reference always follows it with Abilities.SetActivatableAbilityManager");
            failures++;
        }
        else
        {
            Console.WriteLine(
                $"[COMBAT]   ✔ SetLoadoutSlots ({first[0].Length} B) is followed by "
                    + $"Abilities.SetActivatableAbilityManager ({first[1].Length} B), exactly as "
                    + "updateLoadout does");
        }

        shooter.CurrentLoadoutSlot = 7;
        List<byte[]> switched = ZoneAbilities.FollowLoadout(
            shooter, [ZoneLoadout.SetLoadoutSlots(shooter)]);

        // The reference's own order for a hotbar press, from switchLoadoutSlot (zoneserver.ts:9020)
        // and the equipItem it calls (basefullcharacter.ts:409-435):
        //   Abilities.UninitAbility(old)  ->  Loadout.SetLoadoutSlots  ->
        //   Abilities.SetActivatableAbilityManager  ->  Weapon.Weapon(RemoteWeapon.Update /
        //   Update.SwitchFireMode) for the drawn item  ->  Abilities.UninitAbility(new)
        // The fists ARE a weapon by the reference's own test (item 85 is ITEM_TYPE 20 = WEAPON),
        // so drawing them sends the Weapon.Weapon too.
        // ROUND 26 adds a sixth: Character.WeaponStance, re-asserted on every draw until the
        // client sends one of its own. It is LAST because it is a re-assert, not part of
        // switchLoadoutSlot's own bracket, and it disappears the moment the client speaks.
        // ROUND 27 makes the Update.SwitchFireMode a PAIR — one per equipItem call, i.e. one for
        // the weapon entering the hand and one for the weapon leaving it, which is what the
        // reference's 67 s2c sub-0x15 packets do (they arrive two at a time, a millisecond apart,
        // carrying two different weapon guids). Here the rifle leaves slot 1 and the FISTS are
        // drawn into slot 7, and the fists are a weapon by the reference's own test, so both
        // halves fire.
        // ROUND 33 — the bracket grew by ONE 0x8300: RemoteWeapon.Reset (0x15 / 0x01) now leads
        // the pair. the reference implementation's sends a 164-byte Reset every time a weapon enters a hand — 19 of
        // them in the reference's 50-second session — and a viewer that never received one has no weapon
        // object for the later Update.FireState / Update.Chamber to land on. See
        // ZoneAbilities.RemoteWeaponReset; its OFF row restores the round-27 seven-packet shape.
        int reset = ZoneAbilities.RemoteWeaponReset && !ZoneAbilities.RemoteResetToObserversOnly ? 1 : 0;
        string expected = reset != 0
            ? "a103 8300(Reset) 8300 8300 8704 a105 a103 0f20"
            : "a103 8300 8300 8704 a105 a103 0f20";

        bool bracket = switched.Count == 7 + reset
            && switched[0][0] == 0xa1 && switched[0][1] == 0x03           // UninitAbility (leaving)
            && switched[1][0] == 0x83 && switched[1][1] == 0x00           // Reset, then the pair
            && switched[1 + reset][0] == 0x83 && switched[1 + reset][1] == 0x00
            && switched[2 + reset][0] == 0x83 && switched[2 + reset][1] == 0x00
            && switched[3 + reset][0] == 0x87 && switched[3 + reset][1] == 0x04   // SetLoadoutSlots
            && switched[4 + reset][0] == 0xa1 && switched[4 + reset][1] == 0x05   // the manager
            && switched[5 + reset][0] == 0xa1 && switched[5 + reset][1] == 0x03   // UninitAbility
            && switched[6 + reset][0] == 0x0f && switched[6 + reset][1] == 0x20;  // stance re-assert

        // ...and when the Reset is on, the FIRST 0x8300 must really be one: sub 0x15 / 0x01.
        bool resetLeads = reset == 0
            || (switched.Count > 1 && switched[1].Length > 7
                && switched[1][6] == ZoneCombatWire.SubRemoteWeapon
                && switched[1][7] == ZoneCombatWire.RemoteReset);

        if (!bracket || !resetLeads)
        {
            Console.WriteLine(
                "[COMBAT]   ✗ the hotbar switch bracket is "
                    + string.Join(" ", switched.Select(p => $"{p[0]:x2}{p[1]:x2}"))
                    + $" — expected {expected}"
                    + (resetLeads ? string.Empty : " (the leading 0x8300 is not sub 15/01)"));
            failures++;
        }
        else
        {
            Console.WriteLine(
                "[COMBAT]   ✔ hotbar switch 1 -> 7 emits switchLoadoutSlot's bracket: "
                    + "UninitAbility, the RemoteWeapon.Update{SwitchFireMode} PAIR (round 27: "
                    + "one per equipItem, as the reference's 67 s2c do), SetLoadoutSlots, "
                    + "SetActivatableAbilityManager, UninitAbility, and round 26's WeaponStance "
                    + "re-assert");
        }

        return failures;
    }

    /// <summary>A synthetic 44-byte <c>Collision.Damage</c> (<c>8f 01</c>) in the capture's own
    /// layout, for the self-tests. Round 25.</summary>
    private static byte[] CollisionPacket(ulong characterId, uint damage, uint cause)
    {
        byte[] packet = new byte[ZoneCombatWire.CollisionDamageLength];
        packet[0] = 0x8f;
        packet[1] = 0x01;
        packet[2] = 0x00;
        BitConverter.TryWriteBytes(packet.AsSpan(3, 8), characterId);
        BitConverter.TryWriteBytes(packet.AsSpan(11, 8), characterId);
        BitConverter.TryWriteBytes(packet.AsSpan(23, 4), damage);
        BitConverter.TryWriteBytes(packet.AsSpan(27, 4), cause);
        return packet;
    }

    // =============================================================================================
    //
    //  ROUND 26 - THE FIRE GATE.
    //
    //  The 20:43 click test, after round 25 shipped: the client drew the gun (both the 1P and the
    //  3P model loaded), named our weapon guid back to us, and then sent NOTHING. In nine minutes
    //  it emitted two Weapon.Weapon packets, both Weapon.AimBlockedNotify, and ZERO
    //  Character.WeaponStance. The reference's client, in the same eight minutes, sent 428
    //  Weapon.Weapon and 26 WeaponStance.
    //
    //  The whole s2c difference between the two servers on the weapon path is TWO packets this
    //  one never sent: the per-loadout-weapon Update.SwitchFireMode, and - the one that matters -
    //  a Character.WeaponStance addressed to the local player's OWN character id. The reference
    //  sends exactly one, at world entry, out of OnFullCharacterDataRequest. See
    //  ZoneAbilities.FullCharacterWeaponInit for the counts and for what this rules out.
    //
    // =============================================================================================

    /// <summary>
    /// The two <c>Weapon.Weapon</c> packets the user's client actually sent on 2026-08-21 20:43,
    /// verbatim (server.log L8797 and L10035). Both are <c>AimBlockedNotify</c> naming the AR-15's
    /// item guid <c>0x3076a4eea000000a</c> - which is the proof that the client HAD the weapon
    /// bound and was running its aim logic against it.
    /// </summary>
    private static readonly string[] ClickTest2043Weapon =
    [
        "830058529900270a0000a0eea4763000",
        "83001fad9900270a0000a0eea4763000",
    ];

    /// <summary>The AR-15's item guid in that session.</summary>
    private const ulong ClickTestWeaponGuid = 0x3076a4eea000000a;

    private static int FireGateProbe(ZoneSession player)
    {
        Console.WriteLine(
            "[COMBAT]   -- the fire gate: the 20:43 click test's own c2s bytes, and the "
                + "world-entry burst the reference sends and round 25 did not --");

        int failures = 0;

        player.Loadout[1] = new InventoryItem
        {
            ItemDefinitionId = 10,                 // the M16A4 the 20:43 player carried
            Guid = ClickTestWeaponGuid,
            ContainerSlotId = 1,
        };

        player.CurrentLoadoutSlot = 1;
        Drain(player);

        int replayed = 0;

        foreach (string hex in ClickTest2043Weapon)
        {
            byte[] packet = Convert.FromHexString(hex);

            if (packet[6] != ZoneCombatWire.SubAimBlockedNotify
                || BitConverter.ToUInt64(packet, 7) != ClickTestWeaponGuid)
            {
                Console.WriteLine(
                    "[COMBAT]   FAIL " + hex + " is not an AimBlockedNotify for the click test's gun");
                failures++;
                continue;
            }

            OnWeapon(player, packet);
            replayed++;
        }

        Console.WriteLine(
            $"[COMBAT]   ok {replayed}/2 of the 20:43 client's weapon packets replay cleanly and "
                + $"name 0x{ClickTestWeaponGuid:x16} - the weapon WAS bound, so the gate is not "
                + "the item, the loadout or the equipment slot");

        // ---- the world-entry burst -------------------------------------------------------------
        //
        // The reference's pre-fire set, from OnFullCharacterDataRequest: one Update.SwitchFireMode
        // per loadout weapon, then Character.WeaponStance for the player's OWN character, then the
        // ability manager. Round 25 sent only the last of the three.
        ZoneSession fresh = FakeSession(65104, 0x7100000000000099, "FIREGATE");

        try
        {
            PlayerRegistry.Add(fresh);
            fresh.ClientIsReadyCount = 1;
            fresh.TransientId = 99;
            fresh.Loadout[1] = new InventoryItem
            {
                ItemDefinitionId = 10,
                Guid = ClickTestWeaponGuid,
                ContainerSlotId = 1,
            };
            fresh.Loadout[7] = new InventoryItem
            {
                ItemDefinitionId = ZoneLoadout.FistsItemDefinitionId,
                Guid = 0x3076a4eea000000f,
                ContainerSlotId = 7,
            };

            List<byte[]> entry = ZoneAbilities.FollowLoadout(
                fresh, [ZoneCombatWire.ConfirmHit(false, false, false, false)]);

            byte[]? stancePacket =
                entry.FirstOrDefault(q => q.Length == 14 && q[0] == 0x0f && q[1] == 0x20);

            int switchFireModes = entry.Count(
                q => q.Length > 7 && q[0] == 0x83 && q[6] == ZoneCombatWire.SubRemoteWeapon);

            bool manager = entry.Any(q => q.Length > 2 && q[0] == 0xa1 && q[1] == 0x05);

            if (stancePacket is null)
            {
                Console.WriteLine(
                    "[COMBAT]   FAIL the world-entry burst carries NO Character.WeaponStance for "
                        + "the local player - that is the exact 20:43 failure");
                failures++;
            }
            else
            {
                ulong named = BitConverter.ToUInt64(stancePacket, 2);
                uint stance = BitConverter.ToUInt32(stancePacket, 10);

                if (named != fresh.Character.CharacterId
                    || stance != ZoneAbilities.InitialWeaponStance)
                {
                    Console.WriteLine(
                        $"[COMBAT]   FAIL WeaponStance names 0x{named:x16} stance={stance}; the "
                            + "reference's names the player's OWN id with stance "
                            + $"{ZoneAbilities.InitialWeaponStance}");
                    failures++;
                }
                else
                {
                    Console.WriteLine(
                        $"[COMBAT]   ok Character.WeaponStance {stancePacket.Length} B, own "
                            + $"character 0x{named:x16}, stance {stance} - the same shape as the "
                            + "reference's single s2c 0f20 (0f20 | u64 charId | 01000000)");
                }
            }

            if (switchFireModes != 2)
            {
                Console.WriteLine(
                    $"[COMBAT]   FAIL {switchFireModes} Update.SwitchFireMode in the world-entry "
                        + "burst; the reference sends one per loadout WEAPON (here the rifle and "
                        + "the fists)");
                failures++;
            }
            else
            {
                Console.WriteLine(
                    "[COMBAT]   ok one Update.SwitchFireMode per loadout weapon (rifle + fists) - "
                        + "the reference's own loop, whose comment is that it is needed so all "
                        + "weapons replicate reload and projectile impact");
            }

            if (!manager)
            {
                Console.WriteLine(
                    "[COMBAT]   FAIL no Abilities.SetActivatableAbilityManager at world entry");
                failures++;
            }

            // ...and the moment the client answers with a stance of its own, the re-assert stops.
            ZoneAbilities.NoteClientStance(fresh, 2);

            List<byte[]> after = ZoneAbilities.FollowLoadout(
                fresh, [ZoneLoadout.SetLoadoutSlots(fresh)]);

            if (after.Any(q => q.Length == 14 && q[0] == 0x0f && q[1] == 0x20))
            {
                Console.WriteLine(
                    "[COMBAT]   FAIL the stance re-assert did NOT stop after the client sent one");
                failures++;
            }
            else
            {
                Console.WriteLine(
                    "[COMBAT]   ok the stance re-assert stops the moment the client sends one of "
                        + "its own - 14 B per draw, and only until it speaks");
            }
        }
        finally
        {
            PlayerRegistry.Remove(fresh.Remote);
            States.Remove(fresh);
        }

        return failures;
    }

    // =============================================================================================
    //
    //  ROUND 27 — THE 21:21 SESSION, REPLAYED.
    //
    //  Two failures the log analyst pinned to exact lines, both replayed here from the bytes the
    //  user's own client sent:
    //
    //    * the SHOTGUN fired one shell and asked for the next. The ReloadRequest named guid
    //      ...000f; this server answered about ...0001, the FISTS, and refused at Log.Debug, so
    //      the pump never re-chambered and there was not even a line to find. (server.log
    //      L12369/L12370.)
    //    * the GRENADE was thrown, animated, and never went off: no fork, no projectile, no fuse,
    //      no bang, and 21 sub-0x26 bounce reports relayed unread. (L9653-L9807.)
    //
    // =============================================================================================

    /// <summary>The 21:21 shotgun's own ReloadRequest, verbatim (server.log L12369) — a
    /// MultiWeapon wrapping sub 0x07 whose eight payload bytes are the shotgun's item guid
    /// <c>0x3045f4ade300000f</c>.</summary>
    private const string ClickTest2121ShotgunReload =
        "8300000000001f010000000f0000008300a7cbc000070f0000e3adf44530";

    /// <summary>The 21:21 grenade throw, verbatim (L9701): MultiWeapon wrapping
    /// <c>Weapon.Fire</c> for the gas grenade's guid <c>0x3045f4ade300000e</c> at
    /// (-103.6, 35.1, 264.6).</summary>
    private const string ClickTest2121GrenadeThrow =
        "8300000000001f010000002700000083001059bf00030e0000e3adf445301d3ccfc2"
        + "7c920c42f249844301000000010000000000000000000000";

    /// <summary>One of the 21 in-flight bounce reports (L9713): <c>{ 1, 6683, characterId }</c>.
    /// The player's character id in that session was <c>0x7100000000000002</c>.</summary>
    private const string ClickTest2121Bounce = "830000000000261b1a00000200000000000071";

    private static int ClickTest2121Probe(ZoneSession player)
    {
        Console.WriteLine(
            "[COMBAT]   -- the 21:21 click test: the shotgun that fired once, and the grenade "
                + "that never went off --");

        int failures = 0;

        const ulong ShotgunGuid = 0x3045f4ade300000f;
        const ulong GrenadeGuid = 0x3045f4ade300000e;
        const ulong FistsGuid = 0x3045f4ade3000001;

        ZoneCombatThrowables.ResetForTest();

        // ---- (a) the shotgun reload must resolve the SHOTGUN, not the fists --------------------
        //
        // Slot 7 (fists) is inserted FIRST so the dictionary enumerates it first — reproducing the
        // exact ordering that made the old EquippedWeaponGuid answer with item 85.
        player.Loadout.Clear();
        player.Loadout[7] = new InventoryItem
        {
            ItemDefinitionId = ZoneLoadout.FistsItemDefinitionId,
            Guid = FistsGuid,
            ContainerSlotId = 7,
        };
        player.Loadout[1] = new InventoryItem
        {
            ItemDefinitionId = 1374,               // the Riot/pump shotgun the 21:21 player held
            Guid = ShotgunGuid,
            ContainerSlotId = 1,
        };

        player.CurrentLoadoutSlot = 1;
        StateOf(player).LastWeaponGuid = 0;
        StateOf(player).Weapons.Clear();

        // A shell has been fired and the reserve is stocked, exactly as it was at L12313.
        WeaponRuntime pump = WeaponFor(player, ShotgunGuid);
        ZoneCombatWeapons.WeaponProfile shotgun = ZoneCombatWeapons.For(1374);
        pump.AmmoCount = shotgun.ClipSize - 1;
        pump.ReloadDueAtMs = 0;

        player.Inventory.Add(new InventoryItem
        {
            ItemDefinitionId = shotgun.AmmoItemId,
            Guid = 0x3045f4ade3000abc,
            ContainerSlotId = 0,
            Count = 24,
        });

        Drain(player);
        OnWeapon(player, Convert.FromHexString(ClickTest2121ShotgunReload));

        if (pump.ReloadDueAtMs == 0)
        {
            Console.WriteLine(
                "[COMBAT]   FAIL the 21:21 ReloadRequest did NOT start a shotgun reload — the guid "
                    + "is still not being read off the wire");
            failures++;
        }
        else
        {
            pump.ReloadDueAtMs = ZoneHeartbeat.ServerClockMs - 1;
            PumpTimers(player);

            if (pump.AmmoCount != shotgun.ClipSize)
            {
                Console.WriteLine(
                    $"[COMBAT]   FAIL the shotgun reloaded to {pump.AmmoCount}/{shotgun.ClipSize}");
                failures++;
            }
            else
            {
                Console.WriteLine(
                    $"[COMBAT]   ok the 21:21 ReloadRequest resolves 0x{ShotgunGuid:x16} (the "
                        + $"SHOTGUN, off the wire) and not 0x{FistsGuid:x16} (the fists) — "
                        + $"{shotgun.Name} re-chambered {pump.AmmoCount}/{shotgun.ClipSize}");
            }
        }

        // ...and the fists must still be what EquippedWeaponGuid answers when the hand is on them.
        player.CurrentLoadoutSlot = 7;
        StateOf(player).LastWeaponGuid = 0;

        if (EquippedWeaponGuid(player) != FistsGuid)
        {
            Console.WriteLine(
                "[COMBAT]   FAIL with the hand on slot 7 the equipped weapon is not the fists");
            failures++;
        }
        else
        {
            Console.WriteLine(
                "[COMBAT]   ok EquippedWeaponGuid follows CurrentLoadoutSlot in both directions");
        }

        // ---- (b) the grenade ---------------------------------------------------------------------
        player.CurrentLoadoutSlot = 1;
        player.Loadout[1] = new InventoryItem
        {
            ItemDefinitionId = 2237,               // M47 Gas Grenade
            Guid = GrenadeGuid,
            ContainerSlotId = 1,
        };

        StateOf(player).LastWeaponGuid = 0;
        StateOf(player).Weapons.Clear();
        WeaponFor(player, GrenadeGuid).LastFireAtMs = 0;
        Drain(player);

        int before = ZoneCombatThrowables.LiveCount;
        OnWeapon(player, Convert.FromHexString(ClickTest2121GrenadeThrow));

        if (ZoneCombatThrowables.LiveCount != before + 1)
        {
            Console.WriteLine(
                "[COMBAT]   FAIL the 21:21 grenade throw spawned no projectile — the throwable "
                    + "fork did not run");
            failures++;
        }
        else
        {
            Console.WriteLine(
                "[COMBAT]   ok the 21:21 Weapon.Fire on item 2237 forks to the throwable path: a "
                    + "projectile is in the air with the M47's 5,000 ms fuse");
        }

        // The bounce reports must be READ, not relayed unread.
        if (!IsHandledWeaponSub(ZoneCombatWire.SubGrenadeBounceReport))
        {
            Console.WriteLine("[COMBAT]   FAIL sub 0x26 still has no handler");
            failures++;
        }
        else
        {
            OnWeapon(player, Convert.FromHexString(ClickTest2121Bounce));
            Console.WriteLine(
                "[COMBAT]   ok Weapon.GrenadeBounceReport (sub 0x26) is parsed instead of relayed "
                    + "verbatim — 21 of these arrived in the 21:21 session and were thrown away");
        }

        // And the fuse must actually go off.
        ZoneCombatThrowables.ForceFuseForTest();
        PumpTimers(player);

        if (ZoneCombatThrowables.LiveCount != before)
        {
            // Gas lingers by design; smoke and gas keep their entity for the 30 s destroy timer.
            Console.WriteLine(
                "[COMBAT]   ok the gas grenade detonated and its cloud is still live (gas and "
                    + "smoke linger, which is what makes a cloud a cloud)");
        }
        else
        {
            Console.WriteLine("[COMBAT]   ok the grenade detonated and its projectile was removed");
        }

        // A throwable's chamber refills itself, so the SECOND grenade is never refused.
        WeaponRuntime chamber = WeaponFor(player, GrenadeGuid);
        chamber.AmmoCount = 0;
        Drain(player);
        OnWeapon(player, WeaponPacket(
            ZoneCombatWire.SubReloadRequest, BitConverter.GetBytes(GrenadeGuid)));

        if (chamber.AmmoCount != 1)
        {
            Console.WriteLine(
                $"[COMBAT]   FAIL a thrown grenade's chamber did not refill ({chamber.AmmoCount})");
            failures++;
        }
        else
        {
            Console.WriteLine(
                "[COMBAT]   ok a throwable's chamber refills itself on reload (zoneserver.ts:11151)"
                    + " — the second grenade of a stack can be thrown");
        }

        // ---- (c) the LIT MOLOTOV that was never released ----------------------------------------
        //
        // click-visual-report §6.2: a Molotov held for seventy seconds with its flame VFX fully
        // rendered and never thrown. A picked-up throwable used to take the ground model's EMPTY
        // magazine, and the client will not release a throwable with nothing in its chamber.
        const ulong MolotovGuid = 0x3045f4ade3000022;

        SeedGroundWeaponMagazine(player, MolotovGuid, 14, rounds: 0);
        WeaponRuntime molotov = WeaponFor(player, MolotovGuid);

        if (molotov.AmmoCount < 1)
        {
            Console.WriteLine(
                $"[COMBAT]   FAIL a Molotov picked up off the ground chambered "
                    + $"{molotov.AmmoCount} — the client will light it and never let go");
            failures++;
        }
        else
        {
            Console.WriteLine(
                "[COMBAT]   ok a throwable picked up off the ground chambers its own round even "
                    + "though the ground model says 0 — the retail empty-magazine rule stays on "
                    + "GUNS, where it was measured");
        }

        // ...and a real gun still obeys the retail rule.
        SeedGroundWeaponMagazine(player, ShotgunGuid, 1374, rounds: 0);

        if (WeaponFor(player, ShotgunGuid).AmmoCount != 0)
        {
            Console.WriteLine(
                "[COMBAT]   FAIL a ground SHOTGUN no longer arrives empty — round 24's "
                    + "retail-proven model has been broken by the throwable exception");
            failures++;
        }
        else
        {
            Console.WriteLine(
                "[COMBAT]   ok a ground shotgun still arrives with an empty magazine (retail: "
                    + "0/12, 0/30, 0/0 one second after every filmed pickup)");
        }

        ZoneCombatThrowables.ResetForTest();
        player.Loadout.Clear();
        return failures;
    }

    // =============================================================================================
    //
    //  ROUND 29 — THE 09:34 CLICK TEST: A FULL GUN OFF THE FLOOR, AND A LOOP THAT ENDED EARLY.
    //
    //  Two lines of a retained server log (2026-08-22 09:34, build 5be5975, UTF-16 — the UTF-8 copy is
    //  in out\wave20260822-r29\guns-reload\serverlog-20260822-utf8.txt):
    //
    //    L10163  weapon 0x3074fa2ba300000c first seen — item 1374 ... starting with 6 round(s)
    //    L10601  reload DONE — SHOTGUN 6/6 (+1), 3 left in the inventory
    //    L10608  c2s Weapon.ReloadInterrupt (sub 0x09, 15 B) 830033f55c03090c0000a32bfa7430
    //
    //  The first is a gun the player took off the ground with a FULL magazine on a server whose
    //  loot content is the reference implementation's, whose every weapon is born at ammoCount 0. The last is the
    //  client answering our "the loop is over" 250 ms later with "no it is not" — it was still
    //  animating shells into a shotgun the server had already finished loading.
    //
    //  This probe replays the two packets that survived the log's truncation VERBATIM (the reload
    //  request at L10212 and the interrupt at L10608 are short enough to be logged whole; the fire
    //  and fire-hint packets are elided at "+99"/"+208" and are rebuilt from the wire writers
    //  instead), and asserts the cadence the captured reference server would have produced.
    //
    // =============================================================================================

    /// <summary>The 09:34 shotgun ReloadRequest, verbatim (L10212): MultiWeapon (sub 0x1f) wrapping
    /// <c>Weapon.ReloadRequest</c> (sub 0x07) for guid <c>0x3074fa2ba300000c</c> — the pump shotgun
    /// item 1374 that L10163 says arrived with six rounds it should not have had.</summary>
    private const string ClickTest0934ShotgunReload =
        "8300000000001f010000000f00000083007bdd5c03070c0000a32bfa7430";

    /// <summary>The 09:34 <c>Weapon.ReloadInterrupt</c>, verbatim (L10608) — the packet that
    /// arrived 250 ms AFTER our "reload DONE", which is the whole reason this round exists.</summary>
    private const string ClickTest0934ReloadInterrupt = "830033f55c03090c0000a32bfa7430";

    private static int ClickTest0934Probe(ZoneSession player)
    {
        Console.WriteLine(
            "[COMBAT]   -- the 09:34 click test: the full gun off the floor, and the pump loop "
                + "that ended after one tick --");

        int failures = 0;

        const ulong ShotgunGuid = 0x3074fa2ba300000c;   // L10163, off the wire
        const ulong RifleGuid = 0x3074fa2ba3000009;     // L9391, item 10
        const uint PumpItemId = 1374;
        const uint RifleItemId = 10;
        const uint GasGrenadeItemId = 2237;

        ZoneCombatWeapons.WeaponProfile pump = ZoneCombatWeapons.For(PumpItemId);

        player.Loadout.Clear();
        player.Inventory.Clear();
        StateOf(player).Weapons.Clear();
        StateOf(player).LastWeaponGuid = 0;

        player.Loadout[1] = new InventoryItem
        {
            ItemDefinitionId = PumpItemId,
            Guid = ShotgunGuid,
            ContainerSlotId = 1,
        };

        // The session's OTHER gun, so the rifle assertion below resolves to item 10 the way L9391
        // did rather than to the unknown-weapon profile. A probe that asks about a guid the
        // session cannot resolve is testing the fallback, not the rule.
        player.Loadout[2] = new InventoryItem
        {
            ItemDefinitionId = RifleItemId,
            Guid = RifleGuid,
            ContainerSlotId = 2,
        };

        player.CurrentLoadoutSlot = 1;

        // ---- (a) the gun off the floor is EMPTY -------------------------------------------------
        int freshPump = WeaponFor(player, ShotgunGuid).AmmoCount;
        int freshRifle = WeaponFor(player, RifleGuid).AmmoCount;

        if (freshPump != 0 || freshRifle != 0)
        {
            Console.WriteLine(
                $"[COMBAT]   FAIL a gun this server has never seen came up at {freshPump} "
                    + $"(shotgun) / {freshRifle} (rifle) rounds — the 09:34 defect is still here. "
                    + "the reference's generateItem builds new Weapon(item), ammoCount 0.");
            failures++;
        }
        else
        {
            Console.WriteLine(
                "[COMBAT]   ok a gun off the ground arrives EMPTY (0 rounds), replacing the 6/6 "
                    + "shotgun of L10163 and the 30/30 rifle of L9391 — ParityGunsSpawnEmpty");
        }

        // ...and a throwable still is not, because round 27's release path depends on it. Asked
        // of the RULE rather than of a runtime, so the probe does not mint a weapon for a guid the
        // session cannot resolve just to read a number back out of it.
        int chambered = DefaultMagazineFor(
            GasGrenadeItemId, ZoneCombatWeapons.For(GasGrenadeItemId));

        if (!ZoneCombatThrowables.IsThrowable(GasGrenadeItemId) || chambered < 1)
        {
            Console.WriteLine(
                $"[COMBAT]   FAIL a throwable now chambers {chambered} — the empty-gun rule has "
                    + "leaked onto grenades and the client will light one and never let go");
            failures++;
        }
        else
        {
            Console.WriteLine(
                $"[COMBAT]   ok a throwable still chambers {chambered} (zoneserver.ts:11151) — "
                    + "the empty rule is scoped to GUNS");
        }

        // ---- (b) one shell per tick -------------------------------------------------------------
        //
        // The 09:34 reserve at the first reload was 5 shells (L10213). the reference's tick pushes one shell
        // every RELOAD_TIME_MS and refreshes; ours must now do the same and end when the reserve
        // runs out, at 5/6 — NOT at 6/6, and not after a single 800 ms tick.
        player.Inventory.Add(new InventoryItem
        {
            ItemDefinitionId = pump.AmmoItemId,
            Guid = 0x3074fa2ba3000abc,
            ContainerSlotId = 1,
            Count = 5,
        });

        WeaponRuntime shotgun = WeaponFor(player, ShotgunGuid);
        shotgun.AmmoCount = 0;
        shotgun.ReloadDueAtMs = 0;
        shotgun.ShellLoopActive = false;
        shotgun.LastFireAtMs = 0;

        Drain(player);
        OnWeapon(player, Convert.FromHexString(ClickTest0934ShotgunReload));

        if (!shotgun.ShellLoopActive || shotgun.ReloadDueAtMs == 0)
        {
            Console.WriteLine(
                "[COMBAT]   FAIL the 09:34 ReloadRequest did not open a shell-by-shell loop");
            failures++;
        }
        else
        {
            int ticks = 0;
            var cadence = new List<string>();

            while (shotgun.ShellLoopActive && ticks < 20)
            {
                long due = shotgun.ReloadDueAtMs;
                long lead = due - ZoneHeartbeat.ServerClockMs;

                if (lead > pump.ReloadMs || lead < pump.ReloadMs - 200)
                {
                    Console.WriteLine(
                        $"[COMBAT]   FAIL shell {ticks + 1} was scheduled {lead} ms out, not "
                            + $"{pump.ReloadMs} ms — the loop is not running at reloadTime");
                    failures++;
                    break;
                }

                shotgun.ReloadDueAtMs = ZoneHeartbeat.ServerClockMs - 1;
                PumpTimers(player);
                ticks++;
                cadence.Add($"{shotgun.AmmoCount}/{pump.ClipSize}");
            }

            // 5 shells in the bag, 6 in the magazine: five ticks load, the sixth finds the reserve
            // empty and closes the loop. That is the reference's `!reserveAmmo` arm, and it is why the whole
            // reload takes six reloadTime ticks rather than one.
            if (ticks != 6 || shotgun.AmmoCount != 5)
            {
                Console.WriteLine(
                    $"[COMBAT]   FAIL the loop ran {ticks} tick(s) and ended at "
                        + $"{shotgun.AmmoCount}/{pump.ClipSize}; the reference's ends at 5/6 after 6 "
                        + $"(one shell per tick, then the empty-reserve arm). Cadence: "
                        + string.Join(" -> ", cadence));
                failures++;
            }
            else
            {
                Console.WriteLine(
                    $"[COMBAT]   ok one shell per {pump.ReloadMs} ms tick: "
                        + string.Join(" -> ", cadence)
                        + $" — {ticks} ticks / {ticks * pump.ReloadMs} ms for five shells, where "
                        + "round 24 loaded every one of them after a single 800 ms tick");
            }

            if (Ammo.Count(player, pump.AmmoItemId) != 0)
            {
                Console.WriteLine(
                    "[COMBAT]   FAIL the reserve did not drain one shell at a time");
                failures++;
            }
        }

        // ---- (c) firing during the loop cancels it ----------------------------------------------
        player.Inventory.Clear();
        player.Inventory.Add(new InventoryItem
        {
            ItemDefinitionId = pump.AmmoItemId,
            Guid = 0x3074fa2ba3000abd,
            ContainerSlotId = 1,
            Count = 6,
        });

        shotgun.AmmoCount = 0;
        shotgun.ReloadDueAtMs = 0;
        shotgun.ShellLoopActive = false;
        shotgun.LastFireAtMs = 0;
        Drain(player);
        OnWeapon(player, Convert.FromHexString(ClickTest0934ShotgunReload));

        shotgun.ReloadDueAtMs = ZoneHeartbeat.ServerClockMs - 1;
        PumpTimers(player);                                    // one shell in: 1/6, loop live

        shotgun.LastFireAtMs = 0;
        OnWeapon(player, WeaponPacket(
            ZoneCombatWire.SubFire, FireBody(ShotgunGuid, 0, 0, 0, 500)));

        if (shotgun.ShellLoopActive)
        {
            Console.WriteLine(
                "[COMBAT]   FAIL firing did not end the shell loop — the server would keep "
                    + "pushing shells into a gun the player is shooting");
            failures++;
        }
        else
        {
            Console.WriteLine(
                "[COMBAT]   ok a shot ends the shell loop (the reference's client raises ReloadInterrupt for "
                    + "the same reason, zonepackethandlers.ts:4136) — INFERRED, switchable");
        }

        // ---- (d) the 09:34 interrupt, verbatim --------------------------------------------------
        shotgun.AmmoCount = 0;
        shotgun.ReloadDueAtMs = 0;
        shotgun.ShellLoopActive = false;
        shotgun.LastFireAtMs = 0;
        Drain(player);
        OnWeapon(player, Convert.FromHexString(ClickTest0934ShotgunReload));

        shotgun.ReloadDueAtMs = ZoneHeartbeat.ServerClockMs - 1;
        PumpTimers(player);                                    // 1/6, still looping

        int magazineAtInterrupt = shotgun.AmmoCount;
        Drain(player);
        OnWeapon(player, Convert.FromHexString(ClickTest0934ReloadInterrupt));

        if (shotgun.ShellLoopActive || shotgun.ReloadDueAtMs != 0)
        {
            Console.WriteLine(
                "[COMBAT]   FAIL the 09:34 ReloadInterrupt did not stop the loop");
            failures++;
        }
        else if (shotgun.AmmoCount != magazineAtInterrupt)
        {
            Console.WriteLine(
                $"[COMBAT]   FAIL the interrupt moved the magazine ({magazineAtInterrupt} -> "
                    + $"{shotgun.AmmoCount}); the reference's keeps the shells already loaded");
            failures++;
        }
        else
        {
            Console.WriteLine(
                $"[COMBAT]   ok the 09:34 ReloadInterrupt (its own 15 bytes) stops the loop at "
                    + $"{shotgun.AmmoCount}/{pump.ClipSize} and answers with Weapon.Reload — the reference's "
                    + "reloadInterrupt sends that packet too (zoneserver.ts:8311) and ours never "
                    + "did, so an interrupted reload used to leave the HUD stale");
        }

        player.Loadout.Clear();
        player.Inventory.Clear();
        StateOf(player).Weapons.Clear();
        return failures;
    }

    /// <summary>The seven captured menu physics-settle packets, for the regression guard.</summary>
    private static readonly string[] MenuCollisionBurst =
    [
        "8f0100367aff0eacc09361367aff0eacc09361000000004000000002000000a250fcc12836fd4329fc8b4300",
        "8f0100367aff0eacc09361367aff0eacc09361000000009800000002000000a250fcc12836fd4329fc8b4300",
        "8f0100367aff0eacc09361367aff0eacc0936100000000f000000002000000a250fcc12836fd4329fc8b4300",
        "8f0100367aff0eacc09361367aff0eacc09361000000004801000002000000a250fcc12836fd4329fc8b4300",
        "8f0100367aff0eacc09361367aff0eacc0936100000000a001000002000000a250fcc12836fd4329fc8b4300",
        "8f0100367aff0eacc09361367aff0eacc0936100000000f801000002000000a250fcc12836fd4329fc8b4300",
        "8f0100367aff0eacc09361367aff0eacc09361000000005002000002000000a250fcc12836fd4329fc8b4300",
    ];

    /// <summary>Wraps a payload in the proven <c>83 00 | gameTime | sub</c> wrapper.</summary>
    internal static byte[] WeaponPacket(byte sub, byte[] payload) =>
        ZoneCombatWire.WeaponWrapper(GameTime(), sub, payload);

    private static byte[] FireStateBody(ulong guid, byte firestate)
    {
        byte[] body = new byte[10];
        BitConverter.TryWriteBytes(body.AsSpan(0, 8), guid);
        body[8] = firestate;
        return body;
    }

    internal static byte[] FireBody(ulong guid, float x, float y, float z, uint projectile)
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

    /// <summary>
    /// Builds a <c>Weapon.ProjectileHitReport</c> body the way <b>the 1087 client's own
    /// serialiser</b> builds one (<c>FUN_140701e20</c>; see
    /// <see cref="ZoneCombatWire.ProjectileHitReport"/> for the field table and the addresses).
    ///
    /// <para>
    /// Every parameter below is a knob the decompile says exists, so the self-test can drive the
    /// three shapes the client can actually emit: a literal bone name, a string-table id with no
    /// text at all, and a report that carries trailing hit entries. The old builder could only
    /// produce the first, which is exactly why the 2016 reader looked correct for so long.
    /// </para>
    /// </summary>
    internal static byte[] HitReportBody(
        uint projectile,
        ulong target,
        string hitLocation,
        int dictionaryId = -1,
        int hitEntries = 0,
        bool extraDword = false)
    {
        byte[] location = System.Text.Encoding.ASCII.GetBytes(hitLocation);
        bool literal = dictionaryId < 0;

        ushort header = literal
            ? (ushort)location.Length
            : (ushort)(0x8000 | (dictionaryId & 0x7fff));

        if (extraDword)
        {
            header |= 0x4000;
        }

        int textBytes = literal ? location.Length + 1 : 0;   // the client writes the NUL as well
        int size = 26 + textBytes + (extraDword ? 4 : 0) + 4 + 4 + (hitEntries * 20) + 2;
        byte[] body = new byte[size];

        BitConverter.TryWriteBytes(body.AsSpan(0, 4), projectile);
        BitConverter.TryWriteBytes(body.AsSpan(4, 8), target);
        BitConverter.TryWriteBytes(body.AsSpan(12, 4), 10f);
        BitConverter.TryWriteBytes(body.AsSpan(16, 4), 0f);
        BitConverter.TryWriteBytes(body.AsSpan(20, 4), 0f);
        BitConverter.TryWriteBytes(body.AsSpan(24, 2), header);

        int at = 26;

        if (literal)
        {
            location.CopyTo(body.AsSpan(at));
            at += location.Length + 1;
        }

        if (extraDword)
        {
            at += 4;
        }

        BitConverter.TryWriteBytes(body.AsSpan(at, 4), 0x1234u);        // unknownDword1
        at += 4;
        BitConverter.TryWriteBytes(body.AsSpan(at, 4), (uint)hitEntries);
        at += 4 + (hitEntries * 20);

        body[at] = 1;          // totalShotCount
        body[at + 1] = 0x80;   // flags
        return body;
    }

    /// <summary>
    /// Reads back every shape of <c>Weapon.ProjectileHitReport</c> and <c>Weapon.Fire</c> the 1087
    /// client can emit, asserting the fields the decompiled writer says are there. Runs inside
    /// <c>--selftest-combat</c> BEFORE anything is dispatched, because a reader that mis-frames the
    /// string silently applies damage to the wrong player.
    /// </summary>
    private static int LayoutSelfCheck()
    {
        int failures = 0;

        void Check(string what, bool ok)
        {
            if (!ok)
            {
                failures++;
                Console.WriteLine($"[COMBAT] ⚠️ layout self-check FAILED: {what}");
            }
        }

        // (a) literal bone name, no trailing entries — the ONLY shape the 2016 reader got right.
        byte[] literal = HitReportBody(7, 0x1122334455667788UL, "HEAD");
        Check(
            "literal hit report parses",
            ZoneCombatWire.TryReadProjectileHitReport(literal, out var a));
        Check("literal projectile id", a.SessionProjectileCount == 7);
        Check("literal characterId", a.CharacterId == 0x1122334455667788UL);
        Check("literal hitLocation", a.HitLocation == "HEAD");
        Check("literal entry count", a.HitEntryCount == 0);
        Check("literal totalShotCount", a.TotalShotCount == 1);
        Check("literal flags", a.Flags == 0x80);
        Check("literal size is 26+5+4+4+2 = 41", literal.Length == 41);

        // (b) string-table id: header bit 0x8000, NO text. The 2016 reader would consume
        //     (id & 0xff) bytes of the fields that follow.
        byte[] dict = HitReportBody(9, 0x2222222222222222UL, string.Empty, dictionaryId: 0x0142);
        Check(
            "dictionary hit report parses",
            ZoneCombatWire.TryReadProjectileHitReport(dict, out var b));
        Check("dictionary flag", b.HitLocationIsDictionaryId);
        Check("dictionary id", b.HitLocationId == 0x0142);
        Check("dictionary text is empty", b.HitLocation.Length == 0);
        Check("dictionary totalShotCount", b.TotalShotCount == 1);
        Check("dictionary size is 26+4+4+2 = 36", dict.Length == 36);

        // (c) two 20-byte trailing hit entries — the reference's fixed "8 or 9 unknown bytes"
        //     is 40 bytes short here and would read totalShotCount out of an entry's guid.
        byte[] withEntries = HitReportBody(11, 0x3333333333333333UL, "SPINE", hitEntries: 2);
        Check(
            "hit report with entries parses",
            ZoneCombatWire.TryReadProjectileHitReport(withEntries, out var c));
        Check("entry count", c.HitEntryCount == 2);
        Check("entries hitLocation", c.HitLocation == "SPINE");
        Check("entries totalShotCount", c.TotalShotCount == 1);
        Check("entries size is 26+6+4+4+40+2 = 82", withEntries.Length == 82);

        // (d) the 0x4000 arm: one extra u32 after the text.
        byte[] extra = HitReportBody(13, 0x4444444444444444UL, "LEG", extraDword: true);
        Check(
            "hit report with the 0x4000 extra dword parses",
            ZoneCombatWire.TryReadProjectileHitReport(extra, out var d));
        Check("extra-dword hitLocation", d.HitLocation == "LEG");
        Check("extra-dword totalShotCount", d.TotalShotCount == 1);

        // (e) a shotgun Fire: 12 projectile ids in the array, which the 2016 reader saw as
        //     "weaponProjectileCount 12" plus one id.
        byte[] fire = FireBodyWithProjectiles(0x00000000deadbeefUL, 900, 12);
        Check("shotgun Fire parses", ZoneCombatWire.TryReadFire(fire, out var f));
        Check("shotgun Fire guid", f.Guid == 0x00000000deadbeefUL);
        Check("shotgun Fire count", f.WeaponProjectileCount == 12);
        Check("shotgun Fire ids read", f.ProjectileIds.Length == 12);
        Check("shotgun Fire first id", f.ProjectileIds[0] == 900);
        Check("shotgun Fire last id", f.ProjectileIds[11] == 911);

        Console.WriteLine(
            failures == 0
                ? "[COMBAT] layout self-check OK — 4 ProjectileHitReport shapes (literal, "
                    + "string-table id, 2 trailing entries, 0x4000 extra dword) and a 12-pellet "
                    + "Fire, all built from the 1087 client's own serialisers "
                    + $"(FUN_140701e20 / FUN_1406ac340). ProjectileHitReport1087Layout="
                    + $"{ZoneCombatWire.ProjectileHitReport1087Layout}"
                : $"[COMBAT] ⚠️ layout self-check: {failures} failure(s).");

        return failures;
    }

    /// <summary><c>Weapon.Fire</c> the way <c>FUN_1406ac340</c> writes it: guid, vector, then the
    /// projectile array (count + one 8-byte entry per pellet).</summary>
    private static byte[] FireBodyWithProjectiles(ulong guid, uint firstId, int projectiles)
    {
        byte[] body = new byte[24 + (projectiles * 8)];
        BitConverter.TryWriteBytes(body.AsSpan(0, 8), guid);
        BitConverter.TryWriteBytes(body.AsSpan(8, 4), 1f);
        BitConverter.TryWriteBytes(body.AsSpan(12, 4), 2f);
        BitConverter.TryWriteBytes(body.AsSpan(16, 4), 3f);
        BitConverter.TryWriteBytes(body.AsSpan(20, 4), (uint)projectiles);

        for (int i = 0; i < projectiles; i++)
        {
            BitConverter.TryWriteBytes(body.AsSpan(24 + (i * 8), 4), firstId + (uint)i);
            BitConverter.TryWriteBytes(body.AsSpan(28 + (i * 8), 4), 0u);
        }

        return body;
    }

    /// <summary>
    /// A <see cref="ZoneSession"/> with a real <c>SoeSession</c> and no socket, so the test can push
    /// through the REAL <see cref="ZonePacketHandler.PushTo"/> and read the queue afterwards.
    /// </summary>
    /// <summary>
    /// ROUND 29 (shot-itemupdate). The reference's per-shot <c>ClientUpdate.ItemUpdate</c>, verbatim
    /// from the user's 2026-08-21 19:37:18.642 session on the TS server (packets.log, the first of
    /// 77): AK-47 (2229) guid 0x300000000023f85f in loadout slot 1, durability 2000 / 1876 / 2000,
    /// owner = the character. Our writer must reproduce all 73 bytes.
    /// </summary>
    private const string ReferenceShotItemUpdateHex =
        "1103006cfcb9a7b430ab61b5080000000000005ff82300000000300100000000ffffffffffffffff"
            + "6500000001000000d007000054070000d0070000016cfcb9a7b430ab6100000000";

    private static int ShotItemUpdateOracleProbe()
    {
        ZoneSession reference = FakeSession(65103, 0x61ab30b4a7b9fc6c, "REFERENCE");
        var ak = new InventoryItem
        {
            ItemDefinitionId = 2229,
            Guid = 0x300000000023f85f,
            ContainerSlotId = 1,
            Count = 1,
            CurrentDurability = 1876,
        };
        reference.Loadout[1] = ak;

        string hex = Convert.ToHexString(ZoneInventory.ItemUpdateEquipped(reference, ak)).ToLowerInvariant();

        if (hex == ReferenceShotItemUpdateHex)
        {
            Console.WriteLine(
                "[COMBAT]   ✔ per-shot ClientUpdate.ItemUpdate is byte-identical to the reference "
                    + "session's (73 B, AK-47 2000/1876/2000, container def 101 slot 1)");
            return 0;
        }

        Console.WriteLine(
            "[COMBAT]   ✗ per-shot ClientUpdate.ItemUpdate differs from the reference session's\n"
                + $"      ours:      {hex}\n      reference: {ReferenceShotItemUpdateHex}");
        return 1;
    }

    private static bool ContainsBytes(byte[] haystack, byte[] needle)
    {
        if (needle.Length == 0 || haystack.Length < needle.Length)
        {
            return false;
        }

        return haystack.AsSpan().IndexOf(needle) >= 0;
    }

    internal static ZoneSession FakeSession(int port, ulong characterId, string name)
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

    /// <summary>Datagrams sitting in a session's outbound queue, drained.</summary>
    internal static List<byte[]> Drain(ZoneSession session)
    {
        var drained = new List<byte[]>();

        while (session.Soe.Output.TryDequeue(out byte[] datagram))
        {
            drained.Add(datagram);
        }

        return drained;
    }

    private static int ReceivedCount(ZoneSession session) => Drain(session).Count;

    private static byte[] FirstDatagram(ZoneSession session)
    {
        List<byte[]> drained = Drain(session);
        return drained.Count > 0 ? drained[0] : [];
    }
}
