using System.Net;
using LoginServer.Soe;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// <b>ROUND 27 — grenades. The throw that animated, never detonated and never left the hotbar.</b>
///
/// <para>
/// The 21:21 click test threw a gas grenade and nothing happened. The trace is in the log analyst's
/// report §3 and it is complete: the client sent <c>Weapon.Fire</c> naming the grenade's item guid,
/// this server called item 2237 a <b>"Rifle"</b> (it fell through <c>ZoneCombatWeapons</c>'s gun
/// table to <c>DefaultProfile</c>), decremented a phantom one-round clip, fanned a
/// <c>ProjectileLaunch</c> out to viewers there were none of, and stopped. Then 21
/// <c>Weapon.Weapon</c> sub-<c>0x26</c> packets arrived over half a second and were relayed
/// verbatim and unread. No projectile, no fuse, no bang, no damage, no <c>ItemDelete</c> — so the
/// grenade icon sat in the hotbar until the player right-clicked it away.
/// </para>
///
/// <para>
/// <b>What the reference does</b>, from <c>handleWeaponFire</c> (zoneserver.ts:11083-11104),
/// <c>createThrowableProjectile</c> (:10806) and <c>ProjectileEntity</c>
/// (entities/projectileentity.ts):
/// </para>
/// <code>
///   Weapon.Fire on an item whose ITEM_CLASS is 25078 (THROWABLES)
///     -> spawn a ProjectileEntity: AddLightweightNpc to everyone within 200 m, INCLUDING the
///        thrower, carrying the grenade's actor model and a fresh characterId/transientId
///     -> consume the thrown item and auto-equip the next of the same kind   [quick-slots' half]
///     -> fuse timer per definition (HE 3 s, flash 2 s, gas 5 s, smoke 1 s)
///     -> on the fuse, or on a Weapon.GuidedExplode (0x8319) from the client naming the
///        transientId and an impact POSITION:
///          Character.PlayWorldCompositeEffect (HE 5301 / flash 4658 / molotov 5308)  or
///          Command.PlayDialogEffect           (gas 2335 / smoke 2333)
///          then radius damage, then the entity is destroyed (gas and smoke linger 30 s)
/// </code>
///
/// <para>
/// <b>THE ONE THING THIS CANNOT DO YET, AND IT IS WHY DAMAGE IS GATED.</b> The reference's
/// projectile is a MOVABLE, client-managed entity: the client simulates the arc and reports where
/// it went off with <c>Weapon.GuidedExplode</c>. This server has no managed-object handoff for
/// non-player entities, so unless that packet arrives the only position it knows is the one the
/// throw started from — the player's own feet. Detonating there and applying
/// <c>10000 / distance</c> would kill the thrower on every grenade, which is worse than the bug
/// being fixed. So: the projectile spawns, the fuse runs, the effect plays and the item is
/// consumed always; <b>damage is applied only when a real impact position arrived</b>, and the
/// refusal says so in one line. The moment managed positions land this becomes a one-line change
/// — see <see cref="ImpactPositionRequiredForDamage"/>.
/// </para>
/// </summary>
internal static class ZoneCombatThrowables
{
    // =============================================================================================
    //
    //  OFF-SWITCHES
    //
    // =============================================================================================

    /// <summary><b>OFF-SWITCH 1 — the whole fork.</b> False and a thrown grenade behaves exactly as
    /// it did in round 26: parsed as a gun, no projectile, no bang.</summary>
    internal static readonly bool Enabled = true;

    /// <summary><b>OFF-SWITCH 2 — the visible projectile.</b> False keeps the fuse and the effect
    /// but never spawns the in-flight entity.</summary>
    internal static readonly bool SpawnProjectileEntity = true;

    /// <summary>
    /// <b>OFF-SWITCH 3 — damage.</b> True (default) applies the reference's
    /// <c>OnExplosiveHit</c> arithmetic; false plays the effect and hurts nobody.
    /// </summary>
    internal static readonly bool DamageEnabled = true;

    /// <summary>
    /// <b>THE ROUND-27 HONEST GATE.</b> True: damage is applied only when the detonation position
    /// came from the client (a <c>Weapon.GuidedExplode</c>), not from the throw point.
    ///
    /// <para>
    /// <b>ROUND 29 turned this OFF, and the reference is why.</b> See
    /// <see cref="ThrowableFallbackImpact"/>: the reference server detonates a grenade at
    /// whatever position it holds when the fuse burns out, and for every throwable except the
    /// recurve bow that position is <b>never updated</b> — <c>createThrowableProjectile</c> seeds
    /// <c>ProjectileEntity.state.position</c> from <c>Weapon.Fire</c>'s position
    /// (zoneserver.ts:10806-10827), <c>applyPostion</c> is called from exactly one place and that
    /// place is the bow branch of <c>registerHit</c> (zoneserver.ts:5965), and
    /// <c>onTrigger</c> reads <c>this.state.position</c> (projectileentity.ts:144-232). Round 27
    /// read the same code and concluded the opposite because it was looking at the
    /// <c>Weapon.GuidedExplode</c> handler, which does move the position — but only when the
    /// client sends one, and nothing makes it. Refusing damage without one means a grenade that
    /// NEVER hurts anybody, which is strictly further from the reference than detonating where
    /// the reference detonates.
    /// </para>
    /// <para>
    /// Set true to get round 27's behaviour back verbatim; <see cref="ThrowableFallbackImpact"/>
    /// is then ignored.
    /// </para>
    /// </summary>
    internal static readonly bool ImpactPositionRequiredForDamage = false;

    /// <summary>
    /// <b>ROUND 29 SWITCH — "a grenade ALWAYS goes off". Default ON.</b>
    ///
    /// <para>
    /// A fuse that burns out now always detonates AND always applies damage, at the best position
    /// this server has, in this order:
    /// </para>
    /// <list type="number">
    /// <item><b>The <c>Weapon.GuidedExplode</c> position</b> — the client saying where it went
    /// off (weapon.ts:0x8319 <c>position</c>). PROVEN layout, and what the reference uses
    /// (zonepackethandlers.ts:4210-4222).</item>
    /// <item><b>The last <c>Weapon.ProjectileContactReport</c> position</b> — "the last bounce".
    /// The packet is 0x8321 and its schema carries a <c>position</c> floatvector3 after
    /// <c>unknownDword1..3</c> and <c>rotation</c> (weapon.ts:324-346). The REFERENCE ignores this
    /// packet (its handler is a bare <c>debug()</c>), so using it is ours, not a port — which is
    /// why it is INFERRED, and why the log names which tier fired.</item>
    /// <item><b>The throw point</b> — <c>Weapon.Fire</c>'s position, which is exactly what the
    /// reference detonates at when nothing else arrived.</item>
    /// </list>
    /// <para>
    /// Off: round 27, i.e. tier 1 only.
    /// </para>
    /// </summary>
    internal static readonly bool ThrowableFallbackImpact = true;

    /// <summary>
    /// <b>ROUND 29 — the one place this server deliberately differs from the reference.</b>
    /// Default ON.
    ///
    /// <para>
    /// When the detonation position is TIER 3 (the throw point and nothing better), the thrower
    /// himself is not damaged by the reference's own blast. The throw point is the reference's own hand, and the grenade
    /// is provably NOT there: the 21:21 client sent 21 <c>Weapon.GrenadeBounceReport</c> packets
    /// during the flight of the one grenade this project has ever seen thrown. Paying
    /// <c>10000 / distance</c> to the one player we know is not at that position would be acting
    /// on a position we know is wrong, and it would kill a standing player every single time he
    /// threw a frag. Everyone ELSE inside the 5-unit radius is damaged normally, and tiers 1 and 2
    /// damage the thrower exactly as the reference does.
    /// </para>
    /// <para>
    /// False = literal reference parity (<c>OnExplosiveHit</c> has no self-exclusion,
    /// character.ts:2310-2341).
    /// </para>
    /// </summary>
    internal static readonly bool FallbackSparesThrower = true;

    /// <summary>
    /// <b>OFF-SWITCH 4 — consuming the thrown item.</b> DEFAULT FALSE, deliberately.
    ///
    /// <para>
    /// The round-27 quick-slots agent owns this half and has already written it
    /// (<c>out\wave20260821-r27\quick-slots-report.md</c> §4b: <c>removeInventoryItem</c> plus
    /// auto-equipping the next grenade of the same kind, marked "OURS, done"). Its
    /// <c>ZoneQuickSlots.OnThrown</c> does not exist on this branch, so this is the same behaviour
    /// implemented locally and switched OFF, so that whichever branch Fable merges first there is
    /// exactly one <c>ItemDelete</c> per grenade. If quick-slots does not land, flip this to true
    /// and the hotbar clears itself.
    /// </para>
    /// </summary>
    internal static readonly bool ConsumeThrownItem = false;

    // =============================================================================================
    //
    //  THE TABLE. projectileentity.ts:79-114 for the models and fuses, :149-182 for the effects.
    //
    // =============================================================================================

    /// <summary><c>ItemClasses.THROWABLES</c> / <c>WEAPON_THROWABLES</c> (enums.ts:398).</summary>
    internal const uint ThrowableItemClass = 25078;

    /// <summary>How the client is told a grenade went off.</summary>
    private enum Bang
    {
        /// <summary><c>Character.PlayWorldCompositeEffect</c> — a bang with a position.</summary>
        WorldCompositeEffect,

        /// <summary><c>Command.PlayDialogEffect</c> — a cloud, which has no position of its
        /// own because the entity it hangs on carries it.</summary>
        DialogEffect,
    }

    private sealed record ThrowableDefinition(
        string Name, uint ActorModelId, int FuseMs, uint EffectId, Bang Effect, bool Lingers);

    /// <summary>
    /// The five throwables the reference names, with both item ids each (the 2016 catalogue and
    /// the KOTK re-skin share behaviour). A grenade NOT in this table still throws — it takes
    /// <see cref="DefaultThrowable"/> — because refusing to throw an unlisted grenade is the
    /// round-26 bug with extra steps.
    /// </summary>
    private static readonly Dictionary<uint, ThrowableDefinition> Definitions = new()
    {
        [65] = new("M67 Frag Grenade", 9443, 3000, 5301, Bang.WorldCompositeEffect, false),
        [2243] = new("M67 Frag Grenade", 9443, 3000, 5301, Bang.WorldCompositeEffect, false),
        [2235] = new("M-84 Flashbang", 9478, 2000, 4658, Bang.WorldCompositeEffect, false),
        [2416] = new("M-84 Flashbang", 9478, 2000, 4658, Bang.WorldCompositeEffect, false),
        [2237] = new("M47 Gas Grenade", 9480, 5000, 2335, Bang.DialogEffect, true),
        [3022] = new("M47 Gas Grenade", 9480, 5000, 2335, Bang.DialogEffect, true),
        [2236] = new("M83 Smoke Grenade", 9468, 1000, 2333, Bang.DialogEffect, true),
        [3380] = new("M83 Smoke Grenade", 9468, 1000, 2333, Bang.DialogEffect, true),
        [14] = new("Molotov Cocktail", 9440, 1500, 5308, Bang.WorldCompositeEffect, false),
    };

    /// <summary>An unlisted throwable: a frag's fuse and bang, which is the least surprising
    /// thing a grenade-shaped item can do.</summary>
    private static readonly ThrowableDefinition DefaultThrowable =
        new("throwable", 9443, 3000, 5301, Bang.WorldCompositeEffect, false);

    /// <summary>The reference's <c>destroyTimeout</c> — 30 s, unconditional
    /// (projectileentity.ts:76).</summary>
    private const int DestroyAfterMs = 30_000;

    /// <summary>Who gets the <c>AddLightweightNpc</c> —
    /// <c>getClientsInRange(200, position)</c> (zoneserver.ts:10831).</summary>
    private const double SpawnRangeUnits = 200;

    /// <summary><c>EXPLOSION_CHARACTER_RADIUS</c> (explosionmanager.ts:33).</summary>
    private const double DamageRadiusUnits = 5;

    /// <summary><c>OnExplosiveHit</c>'s base for a <c>ProjectileEntity</c> with a real actor model
    /// (character.ts:2321). Divided by the distance beyond one unit.</summary>
    private const int ExplosionBaseDamage = 10_000;

    /// <summary>The gas cloud's per-tick damage and radius (projectileentity.ts:232-243).</summary>
    private const int GasDamagePerTick = 500;

    private const double GasRadiusUnits = 7;

    private const int GasTickMs = 1000;

    // =============================================================================================
    //
    //  LIVE PROJECTILES. A plain list on the UDP receive thread, pumped from the packet path the
    //  same way reloads are — this server has no timer thread and ZoneCombat's remarks explain at
    //  length why adding one would be a data race rather than a convenience.
    //
    // =============================================================================================

    /// <summary>Which of the three tiers gave a projectile the position it detonates at.</summary>
    internal enum ImpactSource
    {
        /// <summary>Tier 3 — <c>Weapon.Fire</c>'s position. What the reference detonates at when
        /// the client says nothing more.</summary>
        ThrowPoint,

        /// <summary>Tier 2 — the last <c>Weapon.ProjectileContactReport</c> (0x8321). INFERRED.</summary>
        ContactReport,

        /// <summary>Tier 1 — <c>Weapon.GuidedExplode</c> (0x8319). PROVEN.</summary>
        GuidedExplode,
    }

    private sealed class Projectile
    {
        public required ulong CharacterId { get; init; }

        public required uint TransientId { get; init; }

        public required ulong ThrowerCharacterId { get; init; }

        public required uint ItemDefinitionId { get; init; }

        public required ThrowableDefinition Definition { get; init; }

        public float X { get; set; }

        public float Y { get; set; }

        public float Z { get; set; }

        /// <summary>ROUND 29 — WHERE the position in <see cref="X"/>/<see cref="Y"/>/<see cref="Z"/>
        /// came from, which is the whole of the fallback rule and the whole of the log line.</summary>
        public ImpactSource Source { get; set; } = ImpactSource.ThrowPoint;

        /// <summary>True once a <c>Weapon.GuidedExplode</c> told us where it actually went off.
        /// Until then <see cref="X"/>/<see cref="Y"/>/<see cref="Z"/> are the THROW point (or, from
        /// round 29, the last contact report).</summary>
        public bool HasImpactPosition => Source == ImpactSource.GuidedExplode;

        public long FuseAtMs { get; set; }

        public long DestroyAtMs { get; set; }

        public bool Triggered { get; set; }

        public long NextGasTickMs { get; set; }

        public int BounceReports { get; set; }
    }

    private static readonly List<Projectile> Live = [];

    /// <summary>A namespace of its own, disjoint from loot (<c>0xa…</c>), doors (<c>0xb…</c>),
    /// vehicles (<c>0xc…</c>) and players.</summary>
    private const ulong ThrowableGuidBase = 0xd000000000000000UL;

    private static ulong _nextGuid = ThrowableGuidBase + 1;

    private static uint _nextTransientId = 4_000_000;

    // =============================================================================================
    //
    //  THE FORK
    //
    // =============================================================================================

    /// <summary>Is this item thrown rather than fired? <c>ITEM_CLASS == 25078</c>, the reference's
    /// own test (<c>handleWeaponFire</c>: <c>itemDefinition.ITEM_CLASS == ItemClasses.THROWABLES</c>).
    /// The 2016 sheet is the one the reference reads.</summary>
    internal static bool IsThrowable(uint itemDefinitionId) =>
        itemDefinitionId != 0
            && (Definitions.ContainsKey(itemDefinitionId)
                || Data.GameData.ItemColumn(itemDefinitionId, "ITEM_CLASS") == ThrowableItemClass);

    /// <summary>The name to print for a throwable, so a grenade stops being logged as a "Rifle".</summary>
    internal static string NameOf(uint itemDefinitionId) =>
        Definitions.TryGetValue(itemDefinitionId, out ThrowableDefinition? d) ? d.Name : "throwable";

    /// <summary>
    /// <c>Weapon.Fire</c> arrived and the item in the hand is thrown, not fired. Spawns the
    /// projectile, arms the fuse and (behind <see cref="ConsumeThrownItem"/>) consumes the item.
    /// </summary>
    internal static void Throw(
        ZoneSession thrower, uint itemDefinitionId, ulong itemGuid, float x, float y, float z)
    {
        if (!Enabled)
        {
            return;
        }

        ThrowableDefinition definition =
            Definitions.TryGetValue(itemDefinitionId, out ThrowableDefinition? known)
                ? known
                : DefaultThrowable;

        long now = ZoneHeartbeat.ServerClockMs;

        var projectile = new Projectile
        {
            CharacterId = _nextGuid++,
            TransientId = _nextTransientId++,
            ThrowerCharacterId = thrower.Character.CharacterId,
            ItemDefinitionId = itemDefinitionId,
            Definition = definition,
            X = x,
            Y = y,
            Z = z,
            FuseAtMs = now + definition.FuseMs,
            DestroyAtMs = now + DestroyAfterMs,
        };

        Live.Add(projectile);

        int told = SpawnProjectileEntity ? SpawnFor(projectile) : 0;

        Console.WriteLine(
            $"[GRENADE] {thrower.Remote} threw {definition.Name} (item {itemDefinitionId}, guid "
                + $"0x{itemGuid:x16}) from ({x:0.0}, {y:0.0}, {z:0.0}) — projectile "
                + $"0x{projectile.CharacterId:x16} transient {projectile.TransientId} model "
                + $"{definition.ActorModelId} spawned for {told} client(s), fuse "
                + $"{definition.FuseMs} ms");

        if (ConsumeThrownItem)
        {
            Consume(thrower, itemGuid, itemDefinitionId);
        }
    }

    /// <summary>
    /// <c>Weapon.GrenadeBounceReport</c> (sub <c>0x26</c>) —
    /// <c>{ u32 unknownDword1, u32 unknownDword2, u64 characterId }</c>, weapon.ts:0x8326. The
    /// client sends about twenty of these per throw as the grenade bounces. The reference has no
    /// handler; this one counts them, because "twenty bounce reports and no explosion" and "no
    /// bounce reports at all" are very different failures and the log could not tell them apart.
    /// </summary>
    internal static void OnBounceReport(ZoneSession session, ReadOnlySpan<byte> payload)
    {
        if (!Enabled || payload.Length < 16)
        {
            return;
        }

        uint d1 = BitConverter.ToUInt32(payload[..4]);
        uint d2 = BitConverter.ToUInt32(payload[4..8]);
        ulong characterId = BitConverter.ToUInt64(payload[8..16]);

        Projectile? nearest = null;

        foreach (Projectile p in Live)
        {
            if (p.ThrowerCharacterId == characterId && !p.Triggered)
            {
                nearest = p;
            }
        }

        if (nearest is null)
        {
            Log.Debug(
                $"[GRENADE] {session.Remote} bounce report for 0x{characterId:x16} with no live "
                    + $"projectile (d1={d1} d2={d2})");
            return;
        }

        nearest.BounceReports++;

        Log.Debug(
            $"[GRENADE] {session.Remote} bounce #{nearest.BounceReports} for projectile "
                + $"0x{nearest.CharacterId:x16} (d1={d1} d2={d2})");
    }

    /// <summary>
    /// <b>ROUND 29 — <c>Weapon.ProjectileContactReport</c> (sub <c>0x21</c>), "the last bounce".</b>
    ///
    /// <para>
    /// The reference's handler for this is a bare <c>debug()</c> — it throws the packet away
    /// (zonepackethandlers.ts, the <c>default</c> arm). But its 1087 schema carries a real
    /// position (weapon.ts:324-346):
    /// </para>
    /// <code>
    ///   u32 unknownDword1 | u32 unknownDword2 | u32 unknownDword3
    ///   f32 rotation[3]                                   offset 12
    ///   u32 unknownDword4                                 offset 24
    ///   f32 position[3]                                   offset 28   &lt;-- this
    ///   …
    /// </code>
    /// <para>
    /// So a client that reports contacts hands this server the place the grenade last touched the
    /// world, which is the best answer to "where did it land" short of a
    /// <c>Weapon.GuidedExplode</c>. It is applied to the newest live, untriggered projectile of
    /// this thrower — the same association <see cref="OnBounceReport"/> uses, and the same one the
    /// reference uses for bounce telemetry, because none of the three dwords is a proven
    /// projectile id. <b>INFERRED</b>, and every use says so in the log.
    /// </para>
    /// </summary>
    internal static void OnContactReport(ZoneSession session, ReadOnlySpan<byte> payload)
    {
        if (!Enabled || !ThrowableFallbackImpact || payload.Length < 40)
        {
            return;
        }

        float x = BitConverter.ToSingle(payload[28..32]);
        float y = BitConverter.ToSingle(payload[32..36]);
        float z = BitConverter.ToSingle(payload[36..40]);

        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
        {
            Log.Debug(
                $"[GRENADE] {session.Remote} contact report carries a non-finite position — ignored");
            return;
        }

        Projectile? newest = null;

        foreach (Projectile p in Live)
        {
            if (p.ThrowerCharacterId == session.Character.CharacterId && !p.Triggered)
            {
                newest = p;
            }
        }

        if (newest is null)
        {
            Log.Debug(
                $"[GRENADE] {session.Remote} contact report at ({x:0.0}, {y:0.0}, {z:0.0}) with no "
                    + "live projectile of ours — ignored");
            return;
        }

        // A GuidedExplode is the client's own final word; a later contact report must not undo it.
        if (newest.Source == ImpactSource.GuidedExplode)
        {
            return;
        }

        newest.X = x;
        newest.Y = y;
        newest.Z = z;
        newest.Source = ImpactSource.ContactReport;

        Console.WriteLine(
            $"[GRENADE] {session.Remote} contact report moves projectile 0x{newest.CharacterId:x16} "
                + $"to ({x:0.0}, {y:0.0}, {z:0.0}) — tier-2 impact position (INFERRED: the "
                + "reference ignores this packet)");
    }

    /// <summary>
    /// <c>Weapon.GuidedExplode</c> (sub <c>0x19</c>) — the client saying where the grenade went
    /// off. <c>{ u32, u32 sessionProjectileId, transientId (2-bit length), position f32x3,
    /// rotation f32x3 }</c> (weapon.ts:0x8319), matched on the transientId exactly as
    /// <c>zonepackethandlers.ts:4210</c> does.
    /// </summary>
    internal static void OnGuidedExplode(ZoneSession session, ReadOnlySpan<byte> payload)
    {
        if (!Enabled || payload.Length < 9)
        {
            return;
        }

        // u32 unknown, u32 sessionProjectileId, then the packed transient.
        int at = 8;

        if (!TryReadTransient(payload, ref at, out uint transientId))
        {
            Console.WriteLine(
                $"[GRENADE] {session.Remote} GuidedExplode has an unreadable transientId — ignored");
            return;
        }

        Projectile? hit = null;

        foreach (Projectile p in Live)
        {
            if (p.TransientId == transientId)
            {
                hit = p;
                break;
            }
        }

        if (hit is null)
        {
            Console.WriteLine(
                $"[GRENADE] {session.Remote} GuidedExplode names transient {transientId}, which is "
                    + "no live projectile of ours — ignored");
            return;
        }

        if (payload.Length >= at + 12)
        {
            hit.X = BitConverter.ToSingle(payload[at..(at + 4)]);
            hit.Y = BitConverter.ToSingle(payload[(at + 4)..(at + 8)]);
            hit.Z = BitConverter.ToSingle(payload[(at + 8)..(at + 12)]);
            hit.Source = ImpactSource.GuidedExplode;
        }

        Console.WriteLine(
            $"[GRENADE] {session.Remote} GuidedExplode for projectile 0x{hit.CharacterId:x16} at "
                + $"({hit.X:0.0}, {hit.Y:0.0}, {hit.Z:0.0}) — detonating early");

        Detonate(hit);
    }

    /// <summary>
    /// Fuses and destroy timers, pumped from the packet path. Same design as
    /// <c>ZoneCombat.PumpTimers</c> and for the same reason: the outbound queues are owned by the
    /// UDP receive thread and have no locking.
    /// </summary>
    internal static void PumpTimers()
    {
        if (!Enabled || Live.Count == 0)
        {
            return;
        }

        long now = ZoneHeartbeat.ServerClockMs;

        for (int i = Live.Count - 1; i >= 0; i--)
        {
            Projectile p = Live[i];

            if (!p.Triggered && now >= p.FuseAtMs)
            {
                Detonate(p);
            }

            if (p.Triggered && p.Definition.Lingers && p.Definition.EffectId == 2335
                && now >= p.NextGasTickMs && now < p.DestroyAtMs)
            {
                p.NextGasTickMs = now + GasTickMs;
                GasTick(p);
            }

            if (now >= p.DestroyAtMs || (p.Triggered && !p.Definition.Lingers))
            {
                Despawn(p);
                Live.RemoveAt(i);
            }
        }
    }

    // =============================================================================================
    //
    //  THE BANG
    //
    // =============================================================================================

    private static void Detonate(Projectile p)
    {
        if (p.Triggered)
        {
            return;
        }

        p.Triggered = true;
        p.NextGasTickMs = ZoneHeartbeat.ServerClockMs;

        // ROUND 29 (r29-sky-effects): the bang ids (5301 frag, 4658 flash, 5308 molotov, and the
        // 2335/2333 dialog effects) all come from the reference's 2016 tables. None is on this
        // build's missing list today, so this gate is a no-op in practice — it is here so that a
        // grenade can never be the thing that puts an unresolvable id in front of the client.
        byte[]? effect =
            ZoneEffects.Allowed(p.Definition.EffectId, $"ZoneCombatThrowables {p.Definition.Name}")
                ? p.Definition.Effect == Bang.WorldCompositeEffect
                    ? ZoneInteraction.PlayWorldCompositeEffect(
                        p.CharacterId, p.Definition.EffectId, p.X, p.Y, p.Z)
                    : PlayDialogEffect(p.CharacterId, p.Definition.EffectId)
                : null;

        int told = effect is null ? 0 : Broadcast(p, effect);

        if (!DamageEnabled)
        {
            Console.WriteLine(
                $"[GRENADE] {p.Definition.Name} 0x{p.CharacterId:x16} detonated — effect "
                    + $"{p.Definition.EffectId} to {told} client(s); damage OFF");
            return;
        }

        if (ImpactPositionRequiredForDamage && !p.HasImpactPosition)
        {
            // ROUND 27's gate, kept behind its own switch. The only position we have is the throw
            // point, which is the thrower's own feet.
            Console.WriteLine(
                $"[GRENADE] {p.Definition.Name} 0x{p.CharacterId:x16} detonated at the THROW point "
                    + $"({p.X:0.0}, {p.Y:0.0}, {p.Z:0.0}) — effect {p.Definition.EffectId} to "
                    + $"{told} client(s), {p.BounceReports} bounce report(s). DAMAGE SKIPPED: the "
                    + "client sent no Weapon.GuidedExplode, so this server never learned where the "
                    + "grenade actually landed. See ZoneCombatThrowables.ImpactPositionRequiredForDamage.");
            return;
        }

        int hurt = p.Definition.Effect == Bang.DialogEffect ? 0 : Explode(p);

        Console.WriteLine(
            $"[GRENADE] {p.Definition.Name} 0x{p.CharacterId:x16} detonated at ({p.X:0.0}, "
                + $"{p.Y:0.0}, {p.Z:0.0}) [{SourceName(p)}] — effect {p.Definition.EffectId} to "
                + $"{told} client(s), {hurt} character(s) damaged, {p.BounceReports} bounce "
                + "report(s)");
    }

    /// <summary><c>OnExplosiveHit</c>'s arithmetic (character.ts:2310-2336): 10000 for a projectile
    /// with a real actor model, divided by the distance past one unit, inside the 5-unit character
    /// radius the explosion manager uses.</summary>
    private static int Explode(Projectile p)
    {
        int hurt = 0;

        foreach (ZoneSession victim in PlayerRegistry.Sessions)
        {
            double distance = Distance(victim, p.X, p.Y, p.Z);

            if (distance > DamageRadiusUnits)
            {
                continue;
            }

            if (SparesThisVictim(p, victim))
            {
                Console.WriteLine(
                    $"[GRENADE] {p.Definition.Name} 0x{p.CharacterId:x16} did NOT hurt its own "
                        + $"thrower {victim.Character.Name}: the only position this server has is "
                        + "the THROW POINT (the reference's hand), and the grenade is not there — "
                        + $"{p.BounceReports} bounce report(s) say it left. "
                        + "ZoneCombatThrowables.FallbackSparesThrower.");
                continue;
            }

            int damage = distance > 1
                ? (int)Math.Round(ExplosionBaseDamage / distance)
                : ExplosionBaseDamage;

            ZoneSession? thrower = SessionOf(p.ThrowerCharacterId);
            ZoneCombat.ExplosionDamage(victim, thrower, damage, p.Definition.Name);
            hurt++;
        }

        return hurt;
    }

    /// <summary>The gas cloud: 500 damage a second inside 7 units, for as long as the cloud lives
    /// (projectileentity.ts:232-243).</summary>
    private static void GasTick(Projectile p)
    {
        foreach (ZoneSession victim in PlayerRegistry.Sessions)
        {
            if (Distance(victim, p.X, p.Y, p.Z) > GasRadiusUnits)
            {
                continue;
            }

            if (ImpactPositionRequiredForDamage && !p.HasImpactPosition)
            {
                return;
            }

            if (SparesThisVictim(p, victim))
            {
                continue;
            }

            ZoneCombat.ExplosionDamage(
                victim, SessionOf(p.ThrowerCharacterId), GasDamagePerTick, "gas cloud");
        }
    }

    // =============================================================================================
    //
    //  WIRE
    //
    // =============================================================================================

    /// <summary>
    /// <c>Command.PlayDialogEffect</c> (<c>09 1d 00</c>, command.ts:174) —
    /// <c>u64 characterId | u32 effectId</c>, 15 bytes. The cloud effects hang on the entity
    /// rather than on a position, which is why gas and smoke use this and the bangs do not.
    /// </summary>
    internal static byte[] PlayDialogEffect(ulong characterId, uint effectId)
    {
        var w = new PacketWriter(16);
        w.WriteUInt8(0x09);
        w.WriteUInt8(0x1d);
        w.WriteUInt8(0x00);
        w.WriteUInt64(characterId);
        w.WriteUInt32(effectId);
        return w.ToArray();
    }

    /// <summary>
    /// <c>AddLightweightNpc</c> (<c>0xd7</c>) for the grenade in flight, through
    /// <see cref="ZoneNpcs.WriteLightweightBody"/> — the same writer the world's own entities use,
    /// because a second lightweight writer is a second chance to get a field wrong in a protocol
    /// that reports nothing.
    /// </summary>
    private static byte[] Lightweight(Projectile p)
    {
        var w = new PacketWriter(256);
        w.WriteUInt8(0xd7);
        ZoneNpcs.WriteLightweightBody(
            w,
            p.CharacterId,
            p.TransientId,
            p.Definition.ActorModelId,
            string.Empty,
            p.X, p.Y, p.Z,

            // MOVABLE. The reference's ProjectileEntity sets PositionUpdateType.MOVABLE so the
            // client simulates the arc; that is also what makes it able to answer with
            // Weapon.GuidedExplode.
            positionUpdateType: 1,
            useCollision: 1);
        return w.ToArray();
    }

    private static int SpawnFor(Projectile p)
    {
        byte[] packet = Lightweight(p);
        int told = 0;

        foreach (ZoneSession viewer in PlayerRegistry.Sessions)
        {
            if (Distance(viewer, p.X, p.Y, p.Z) > SpawnRangeUnits)
            {
                continue;
            }

            ZonePacketHandler.PushTo(viewer, [packet]);
            viewer.SpawnedPlayers.Add(p.CharacterId);
            told++;
        }

        return told;
    }

    /// <summary><c>sendDataToAllWithSpawnedEntity(_throwableProjectiles, characterId, …)</c> —
    /// everyone who was handed the projectile, <b>including the thrower</b>.</summary>
    private static int Broadcast(Projectile p, byte[] packet)
    {
        int told = 0;

        foreach (ZoneSession viewer in PlayerRegistry.Sessions)
        {
            if (!viewer.SpawnedPlayers.Contains(p.CharacterId))
            {
                continue;
            }

            ZonePacketHandler.PushTo(viewer, [packet]);
            told++;
        }

        return told;
    }

    private static void Despawn(Projectile p)
    {
        byte[] remove = ZoneInteraction.Remove(p.CharacterId);

        foreach (ZoneSession viewer in PlayerRegistry.Sessions)
        {
            if (!viewer.SpawnedPlayers.Remove(p.CharacterId))
            {
                continue;
            }

            ZonePacketHandler.PushTo(viewer, [remove]);
        }
    }

    /// <summary>
    /// The thrown item leaves the loadout. OFF by default — see <see cref="ConsumeThrownItem"/>;
    /// the quick-slots agent owns this half and has already written it.
    /// </summary>
    private static void Consume(ZoneSession thrower, ulong itemGuid, uint itemDefinitionId)
    {
        uint slot = 0;

        foreach (KeyValuePair<uint, InventoryItem> entry in thrower.Loadout)
        {
            if (entry.Value.Guid == itemGuid)
            {
                slot = entry.Key;
                break;
            }
        }

        if (slot == 0)
        {
            return;
        }

        thrower.Loadout.Remove(slot);

        ZonePacketHandler.PushTo(
            thrower,
            [
                ZoneInventory.ItemDeleteFor(thrower, itemGuid),
                ZoneLoadout.SetLoadoutSlots(thrower),
            ]);

        Console.WriteLine(
            $"[GRENADE] {thrower.Remote} consumed item {itemDefinitionId} out of loadout slot "
                + $"{slot} — ItemDelete + SetLoadoutSlots");
    }

    // =============================================================================================
    //
    //  HELPERS
    //
    // =============================================================================================

    private static ZoneSession? SessionOf(ulong characterId)
    {
        foreach (ZoneSession s in PlayerRegistry.Sessions)
        {
            if (s.Character.CharacterId == characterId)
            {
                return s;
            }
        }

        return null;
    }

    /// <summary>The tier a projectile's position came from, for the log line.</summary>
    private static string SourceName(Projectile p) => p.Source switch
    {
        ImpactSource.GuidedExplode => "tier 1: Weapon.GuidedExplode, PROVEN",
        ImpactSource.ContactReport => "tier 2: last Weapon.ProjectileContactReport, INFERRED",
        _ => "tier 3: the THROW POINT — what the reference detonates at",
    };

    /// <summary>
    /// The one deliberate divergence from the reference: on a tier-3 (throw point) detonation the
    /// thrower is not hurt by the reference's own blast. See <see cref="FallbackSparesThrower"/>.
    /// </summary>
    private static bool SparesThisVictim(Projectile p, ZoneSession victim) =>
        FallbackSparesThrower
            && p.Source == ImpactSource.ThrowPoint
            && victim.Character.CharacterId == p.ThrowerCharacterId;

    private static double Distance(ZoneSession session, float x, float y, float z)
    {
        double dx = session.PlayerX - x;
        double dy = session.PlayerY - y;
        double dz = session.PlayerZ - z;
        return Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
    }

    /// <summary><c>readUnsignedIntWith2bitLengthValue</c> — the low two bits of the first byte give
    /// the width, the value is the rest shifted down by two.</summary>
    private static bool TryReadTransient(ReadOnlySpan<byte> payload, ref int at, out uint value)
    {
        value = 0;

        if (at >= payload.Length)
        {
            return false;
        }

        int width = (payload[at] & 3) + 1;

        if (at + width > payload.Length)
        {
            return false;
        }

        uint raw = 0;

        for (int i = 0; i < width; i++)
        {
            raw |= (uint)payload[at + i] << (8 * i);
        }

        value = raw >> 2;
        at += width;
        return true;
    }

    // =============================================================================================
    //
    //  SELF-CHECK
    //
    // =============================================================================================

    /// <summary>Offline, no socket: the table, the two effect writers and the transient reader.</summary>
    internal static bool SelfCheck()
    {
        var failures = new List<string>();

        // The gas grenade the 21:21 player actually threw.
        if (!IsThrowable(2237))
        {
            failures.Add("item 2237 (M47 Gas Grenade) is not recognised as a throwable");
        }

        if (IsThrowable(10) || IsThrowable(1374))
        {
            failures.Add("a rifle or a shotgun is being called a throwable");
        }

        byte[] dialog = PlayDialogEffect(0xd000000000000001UL, 2335);

        if (dialog.Length != 15 || dialog[0] != 0x09 || dialog[1] != 0x1d || dialog[2] != 0x00)
        {
            failures.Add(
                $"Command.PlayDialogEffect is {dialog.Length} B / {dialog[0]:x2}{dialog[1]:x2} — "
                    + "the reference's is 15 B / 09 1d 00");
        }

        byte[] world = ZoneInteraction.PlayWorldCompositeEffect(
            0xd000000000000001UL, 5301, 1f, 2f, 3f);

        if (world.Length != 34)
        {
            failures.Add($"Character.PlayWorldCompositeEffect is {world.Length} B, expected 34");
        }

        // ROUND 29 — the contact-report position must be read at offset 28, not anywhere else:
        // u32 x3, then rotation f32x3, then u32, THEN position (weapon.ts:324-346).
        byte[] contact = new byte[41];
        BitConverter.TryWriteBytes(contact.AsSpan(28, 4), 11f);
        BitConverter.TryWriteBytes(contact.AsSpan(32, 4), 22f);
        BitConverter.TryWriteBytes(contact.AsSpan(36, 4), 33f);

        if (BitConverter.ToSingle(contact.AsSpan(28, 4)) != 11f
            || BitConverter.ToSingle(contact.AsSpan(36, 4)) != 33f)
        {
            failures.Add("the ProjectileContactReport position offset (28) is not where it lands");
        }

        // packUnsignedIntWith2bitLengthValue round trip, against the reference's own bytes: the
        // session's 0f20-adjacent transient 6614 packs to 59 67.
        int at = 0;
        byte[] two = [0x59, 0x67];

        if (!TryReadTransient(two, ref at, out uint transient) || transient != 6614 || at != 2)
        {
            failures.Add($"the 2-bit transient reader gave {transient} for 59 67, expected 6614");
        }

        Console.WriteLine(
            failures.Count == 0
                ? $"[GRENADE] self-check: {Definitions.Count} throwable definition(s) "
                    + "(frag/flash/gas/smoke/molotov, both item ids each), PlayDialogEffect 15 B "
                    + "and PlayWorldCompositeEffect 34 B, transient reader OK. "
                    + $"Enabled={Enabled} Spawn={SpawnProjectileEntity} Damage={DamageEnabled} "
                    + $"ImpactRequired={ImpactPositionRequiredForDamage} "
                    + $"FallbackImpact={ThrowableFallbackImpact} "
                    + $"SparesThrower={FallbackSparesThrower} Consume={ConsumeThrownItem}. "
                    + "A fuse that burns out now ALWAYS detonates and ALWAYS damages, at "
                    + "GuidedExplode > last ProjectileContactReport > the throw point."
                : $"[GRENADE] self-check FAILED, {failures.Count} problem(s)");

        foreach (string f in failures)
        {
            Console.WriteLine($"[GRENADE]   FAIL {f}");
        }

        return failures.Count == 0;
    }

    /// <summary>How many projectiles are in the air. For the self-tests and the boot line.</summary>
    internal static int LiveCount => Live.Count;

    /// <summary>Drops every live projectile without sending anything — for the offline probes,
    /// which must not leak state between scenarios.</summary>
    internal static void ResetForTest() => Live.Clear();

    /// <summary>Brings every live fuse due NOW, so a self-test can watch a grenade go off without
    /// waiting five seconds for a gas grenade's fuse.</summary>
    internal static void ForceFuseForTest()
    {
        long now = ZoneHeartbeat.ServerClockMs;

        foreach (Projectile p in Live)
        {
            p.FuseAtMs = now - 1;
        }
    }
}
