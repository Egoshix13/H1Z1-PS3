using LoginServer.Data;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>Which way a screen wants the ghost turned. Named rather than boolean because there
/// are three, and a fourth is plausible.</summary>
internal enum MannequinFacing
{
    Front,
    Back,
    Weapons,
}

/// <summary>Everything the server is allowed to remember about ONE client's ghost.</summary>
internal sealed class MannequinState
{
    public bool Spawned { get; set; }

    public ulong CharacterId { get; set; }

    /// <summary>Kept mostly for logging: after the spawn the client owns the rendered entity and
    /// the server addresses it by characterId — except for the facing re-assert, which is
    /// transientId-keyed.</summary>
    public uint TransientId { get; set; }

    /// <summary>The world bearing the FRONT of the model points along. The one authority; the
    /// AddLightweightPc quaternion is derived from it.</summary>
    public float Bearing { get; set; }

    public MannequinFacing Facing { get; set; } = MannequinFacing.Front;

    /// <summary>What is in the ghost's hand, or 0 for empty. Never touches the real character.</summary>
    public uint HeldWeapon { get; set; }

    /// <summary>
    /// When the settle re-dress is due, or null when none is pending. See
    /// <see cref="ZoneMannequin.DrainDeferred"/> for why this is a deadline rather than a timer.
    /// </summary>
    public DateTime? SettleDueAt { get; set; }

    public void Reset()
    {
        Spawned = false;
        CharacterId = 0;
        TransientId = 0;
        Bearing = 0f;
        Facing = MannequinFacing.Front;
        HeldWeapon = 0;
        SettleDueAt = null;
    }
}

/// <summary>
/// The per-client MENU MANNEQUIN: a packets-only ghost clone of the character, standing at the
/// maintenance-yard mark, that the appearance cameras look at.
///
/// <para>
/// Retail shows the character "far away" at the truck yard changing clothes while the wardrobe
/// cameras watch. That can NEVER be recreated by teleporting the real menu character — any
/// menu-time <c>ClientUpdate.UpdateLocation</c> permanently breaks StaticView reply application
/// (see <see cref="ZoneStaticView"/>'s <c>PinSubjectToMark</c>, and law 4), so the real character
/// stays pinned at the lobby forever. Instead the appearance cameras are aimed at this ghost, and
/// the ghost wears whatever the real character wears.
/// </para>
/// <para>
/// <b>The ghost is pure packet smoke.</b> It has no server-side entity, appears in no entity
/// table, and no other server system may learn about it. Every packet goes to the OWNING CLIENT
/// ONLY — this project has a history of wrong-target <c>Character.RemovePlayer</c> bugs, one of
/// which killed a client mid-session, so the explicit guid is logged on every spawn, dress,
/// re-assert and despawn to keep it greppable.
/// </para>
///
/// <para>
/// <b>⚠️ DELIBERATELY NOT SENT: LightweightToFullPc (0xda).</b> The reference's spawn is a trio —
/// AddLightweightPc, SetCharacterEquipment, LightweightToFullPc. This server sends the first two
/// and stops, and that is a decision rather than an omission:
/// <list type="bullet">
/// <item>A lightweight entity RENDERS. Everything the full form adds — collision, interaction,
///   resources, stats, remote weapons — is meaningless for a decoration that is looked at and
///   nothing else.</item>
/// <item>The full-PC payload's <c>remoteWeapons</c> array is actively HARMFUL here, and the
///   reference had to add <c>MANNEQUIN_SUPPRESS_REMOTE_WEAPONS</c> to send it empty: it is built
///   from the real character's loadout, always contains Fists, and the client's remote-weapon
///   system re-attaches Fists' model (<c>Weapon_Empty.adr</c>) into slot 7 OVER the wardrobe's
///   held-weapon attachment. Not sending the packet at all achieves the same thing more
///   directly, and cannot be got wrong.</item>
/// <item>It is ~85 fields with four length-prefixed blocks and several custom packers, and the
///   failure mode for one misaligned field on this protocol is a silent drop. Writing it blind,
///   with no ability to run the server, is the highest-risk thing available.</item>
/// </list>
/// <b>THE RISK THIS TAKES, named so it is the first thing checked:</b> in the reference, the full
/// payload carries the attachment list a SECOND time, and session 142001 showed the client
/// dropping equipment aimed at an actor whose base mesh had not finished streaming. If the ghost
/// renders but stays in its underwear, that is this — and the answer is more DRESSES, not the
/// full packet: <see cref="DressSettleMs"/> already schedules one, and every mannequin screen
/// sends another.
/// </para>
/// </summary>
internal static class ZoneMannequin
{
    /// <summary>
    /// Master switch. False = no ghost is ever spawned and the appearance screens frame empty
    /// ground at the yard, so it wants flipping together with
    /// <see cref="ZoneStaticView.UseYardMannequin"/>.
    ///
    /// <para>
    /// <b>ROUND 21: FALSE.</b> The reference server sends <b>zero</b> <c>0xd6</c>
    /// AddLightweightPc in the entire menu zone across four captured sessions
    /// (<c>menu_visual_parity.md</c> §4). Its only <c>d7</c> AddLightweightNpc on the menu
    /// gateway is a 193-byte all-zero placeholder at t 17.223 (guid 0, position 0,0,0, scale 1).
    /// the reference implementation's menu character is the real <c>SendSelfToClient</c> player, moved between
    /// screens by <c>11 0a 00</c> UpdateLocation — which is why the reference's menu s2c <c>0x79</c>
    /// PlayerUpdatePosition traffic (21 packets short session, 62 in the 96 s browse) exists at
    /// all: that is the real character being nudged, not a ghost.
    /// </para>
    ///
    /// <para>
    /// Turning it off also removes a whole class of risk this file has been carrying: the ghost
    /// only worked at all after the 2026-08-15 <c>0x0f</c> sub-width fix, and it is the thing
    /// that made every appearance screen frame a SECOND character 60 m from the one the player
    /// actually owns. The real player is still dressed and tinted at the menu — the equipment
    /// path never went through here (<c>ZoneOnLogin</c> sends SetCharacterEquipment for the self
    /// id, LAST, and the wardrobe announce runs at ClientIsReady) — so nothing about skins
    /// depends on this switch.
    /// </para>
    ///
    /// <para>True restores the yard ghost exactly as round 20 shipped it.</para>
    /// </summary>
    internal const bool Enabled = false;

    /// <summary>
    /// Spawn on the FIRST StaticView request of the session (kotkdefault, at login) rather than
    /// waiting for the first appearance screen.
    ///
    /// <para>
    /// THE NAKED-MANNEQUIN FLASH, and why prewarming is the fix rather than a reorder. Session
    /// 142001 caught the ghost standing in its underwear for ~0.5 s on appearance-screen ENTRY.
    /// The spawn was not missing its dress — the dress went out with it. What the user SAW take
    /// effect was a third, redundant copy arriving ~0.4 s later. That is the signature of the
    /// client dropping equipment aimed at an actor whose base mesh has not finished streaming,
    /// and you cannot fix it by reordering packets inside one tick because they all land inside
    /// the same streaming window. Moving the whole spawn out of that window does fix it: the
    /// ghost is created tens of seconds before the user can reach an appearance screen, and the
    /// mark is ~55 m from the lobby on the far side of the semi truck, where no earlier camera
    /// looks. Flip this FIRST if a ghost ever appears in a root or PLAY frame.
    /// </para>
    /// </summary>
    internal const bool PrewarmAtLogin = true;

    /// <summary>
    /// One scheduled repeat of the dress after a spawn, in milliseconds, for the case where the
    /// client dropped the spawn's own equipment because the actor was not drawable yet. 250 ms is
    /// comfortably inside the ~0.5 s bare window session 142001 measured. 0 disables the repeat.
    /// </summary>
    internal const int DressSettleMs = 250;

    /// <summary>
    /// Re-state the ghost's facing on EVERY mannequin screen via PlayerUpdatePosition.
    ///
    /// <para>
    /// THE ROUND-17 FIX, and it is a packet-count bug rather than a maths one. The reference's
    /// <c>ensureSpawned</c> dedupes: a screen asking for a facing the ghost already has returns
    /// immediately, because respawning on every camera hop would flicker the model. The weapons
    /// screens ask for a DIFFERENT facing, so they always respawn and always get a fresh facing
    /// packet; the gear screens and roots never do. So on the gear screens the last word on the
    /// ghost's orientation was spoken once, at login — INSIDE the loading-discard window, where
    /// the client silently drops entity traffic. Eleven "dressed" lines and not one "spawned"
    /// between the login spawn and the first weapons screen is what the log showed.
    /// </para>
    /// <para>
    /// PlayerUpdatePosition (0x79) re-states an EXISTING entity's orientation without a respawn —
    /// it is the same transientId-keyed packet the reference uses to aim NPCs — so the gear
    /// screens get the weapons path's fresh facing without the weapons path's despawn/respawn
    /// flicker. One small packet per camera hop.
    /// </para>
    /// </summary>
    internal const bool ReassertFacing = true;

    /// <summary>
    /// Drop the slung/holstered weapon records from the ghost's copy while it is on a WEAPONS
    /// screen. Retail's weapons screen shows the held gun and nothing else, while session 142001
    /// rendered the mannequin with rifles slung across its back — those records are copied
    /// verbatim from the real character, and they are not wrong for the world, they are wrong for
    /// a screen whose whole subject is the weapon in the hands.
    ///
    /// <para>
    /// Currently a no-op filter on this server, and kept anyway: the fixed outfit occupies only
    /// slot 7 (RHand), and no PASSIVE weapon slot is ever dressed. It will start doing work the
    /// moment a real loadout does. The passive set is enumerated from the reference's own sweep
    /// of every ITEM_TYPE 20 row's PASSIVE_EQUIP_SLOT_ID.
    /// </para>
    /// </summary>
    internal const bool HideStowedWeapons = true;

    /// <summary>Every PASSIVE (stowed) weapon slot: 76 primary-on-back, 77 secondary back, 78
    /// holstered pistol, 82 bow/quiver, 107. Weapons all share ACTIVE slot 7, the held one.</summary>
    private static readonly HashSet<uint> StowedWeaponSlots = [76, 77, 78, 82, 107];

    /// <summary>
    /// The standing stance value, which the reference hardcodes for every server-driven NPC. It
    /// is the FALLBACK: the ghost mirrors the real character's stance when one has been seen, and
    /// posture is the one thing about the player it SHOULD copy. The fallback matters at prewarm
    /// time, before any movement packet has arrived — the reference's earlier version inherited
    /// <c>undefined</c> there and packed it as a flagged NaN.
    /// </summary>
    internal const uint StandingStance = 66565;

    /// <summary>
    /// How far the ghost turns on the WEAPONS screens, in radians.
    ///
    /// <para>
    /// Retail is a three-quarter pose, not square-on: the head yaws clearly toward SCREEN-RIGHT
    /// (the screen-right eye is foreshortened hard against the cheek edge while the screen-left
    /// eye is fully open), and the rifle runs diagonally down-screen-right AND recedes, which
    /// only happens if the body is turned the same way. The hands pin it as a MODEST turn: the
    /// trigger hand is still on screen-left, so the subject is at most a quarter turn off square.
    /// </para>
    /// <para>
    /// SIGN, DERIVED. facing = (sin o, cos o); the client is a left-handed Y-up world, so with
    /// camera forward -X and up +Y, screen-right = cross(up, forward) = +Z. Front is
    /// o = MannequinHeading, whose facing (0.999, 0.040) is +X as required, and
    /// d(facing)/d(o) = (cos o, -sin o) ≈ -Z... which is why this needed a second check rather
    /// than a derivative: the truck (heading -0.631, forward (-0.590, +0.807)) shows its NOSE at
    /// screen-right in the same frames, and its forward's lateral component is +Z. Larger bearing
    /// = further screen-right, so a POSITIVE turn is retail's direction.
    /// </para>
    /// <para>
    /// 50/50 RESIDUAL: a single fixed observation of the front pose cannot distinguish o(h) from
    /// o(-h), because the only other calibrated value is the back and pi is its own negative. If
    /// a weapons frame shows the face turned toward screen-LEFT, flip
    /// <see cref="WeaponsTurnSign"/> to -1 — one line. Judge it ONLY from a weapons screen.
    /// </para>
    /// </summary>
    private const float WeaponsTurn = 0.45f;

    /// <summary>+1 turns the face toward screen-right (derived, see above).</summary>
    private const int WeaponsTurnSign = 1;

    /// <summary>
    /// Offset between the positionUpdate <c>orientation</c> and the AddLightweightPc rotation
    /// quaternion. IT IS ZERO, and that is a measurement.
    ///
    /// <para>
    /// The reference carried a quarter turn here for three rounds. It was fitted, twice, to
    /// renders that a later round proved were the REAL PLAYER'S MOUSE YAW leaking into the ghost
    /// (its spawn spread the player's live movement packet into the ghost's positionUpdate, so
    /// the ghost faced wherever the mouse pointed at the instant of the spawn). Session 153101
    /// then measured the convention cleanly, because the two signals disagreed and each screen
    /// family happened to land on a different one: under quaternion heading 3.1017 the subject
    /// stood in LEFT PROFILE, and with screen-right = +Z that is exactly front_bearing + pi/2 —
    /// i.e. the quaternion is read in the SAME atan2(dx, dz) bearing convention as the
    /// positionUpdate orientation, and the quarter turn was pure error.
    /// </para>
    /// <para>
    /// Front therefore logs as 1.5309, back 4.6725, weapons 1.9809. The 3.1017 / 6.2433 in every
    /// pre-round-17 log line and frame note are these values plus the retired quarter turn.
    /// </para>
    /// </summary>
    private const float QuaternionTurn = 0f;

    // ---------------------------------------------------------------------------------------
    // Identity. Distinct high nibble per entity class, continuing this server's own scheme:
    // items 0x4, NPCs 0x5, vehicles 0x6, players 0x7 — the ghost is 0x8 so a stray guid in a log
    // is attributable at a glance.
    // ---------------------------------------------------------------------------------------

    private const ulong GuidBase = 0x8000000000000000UL;

    /// <summary>
    /// Transient ids are a per-zone space shared by EVERY entity type, so this base has to clear
    /// every other allocator in the server. The full layout as it stands:
    ///
    /// <code>
    ///            1  local player            (ZoneSendSelf.TransientId)
    ///         1..5  fallback NPCs           (ZoneNpcs, no-data-tree path)
    ///      100..101 fallback vehicles       (ZoneVehicles)
    ///      200..    fallback decoy players  (ZonePlayers)
    ///     1000..    world ground loot       (ZoneWorldObjects, ~20,757 today)
    ///  1,001,000..  world doors             (ZoneWorldObjects, ~1,007,571 today)
    ///  2,001,000..  world vehicles          (ZoneWorldObjects, capped at +40)
    /// 100,000,000.. THE GHOST               (here)
    /// </code>
    ///
    /// <para>
    /// This was 300 until now, which was correct when it was written — it cleared the NPC,
    /// vehicle and player blocks, and those were all that existed. Wave 2c then opened the world
    /// blocks starting at 1000, and since <see cref="_nextGhost"/> is a process-lifetime counter
    /// that never resets, the ghost's id walked toward the ground-loot range: roughly 700 spawns
    /// and it would have landed inside it. A collision here is the worst kind — two entities
    /// become THE SAME entity as far as position and interaction traffic are concerned, and
    /// nothing reports it.
    /// </para>
    /// <para>
    /// 100,000,000 rather than something just past the vehicles: ZoneWorldObjects allocates its
    /// blocks as <c>TransientIdBase + k * 1,000,000</c>, so anything in the low millions sits in
    /// the path of the NEXT world block somebody adds. This leaves room for ~98 more of them.
    /// </para>
    /// <para>
    /// The ceiling that matters is NOT <c>uint.MaxValue</c>. transientIds go out through
    /// <see cref="Login.LoginWriter.WriteUInt2b"/> (aliased <c>PacketWriter</c> throughout the
    /// zone), a 2-bit-length varint that encodes
    /// <c>value &lt;&lt; 2</c> — so the largest representable id is <c>0x3FFFFFFF</c>
    /// (1,073,741,823), and the shift is <c>unchecked</c>, meaning anything above it wraps
    /// SILENTLY into a small id. From this base that still leaves ~973 million spawns, which is
    /// unreachable, but the number to check against if this base ever moves again is
    /// 0x3FFFFFFF.
    /// </para>
    /// <para>
    /// Widening the base costs two bytes per entity packet that carries it (300 encoded in 2
    /// varint bytes; 100,000,000 takes the full 4) — the mannequin's position self-check moves
    /// 28 -> 30 bytes for exactly this reason, which is expected and not a regression.
    /// </para>
    /// <para>
    /// The ghost gets its OWN id rather than reusing the character's: the reference warns that
    /// reusing it risks the client reconciling the ghost against the local player entity.
    /// </para>
    /// </summary>
    private const uint TransientIdBase = 100_000_000;

    /// <summary>
    /// Deliberately static and process-lifetime, NOT per-session, and it must stay that way.
    /// Resetting it when a session begins would hand a new ghost the transient id of one that a
    /// still-connected session's client may believe is alive — reintroducing exactly the
    /// cross-session id reuse this counter exists to prevent. Monotonic is the whole point; the
    /// range above is what makes monotonic safe.
    /// </summary>
    private static uint _nextGhost;

    /// <summary>
    /// The world bearing the ghost's FRONT points along for a screen family. This is the one
    /// authority — LAW 3 in a function: derived from the mark and the camera axis, with no free
    /// parameter and nothing copied off a live positionUpdate.
    ///
    /// <para>
    /// "Face the camera" is <c>orientation == MannequinHeading</c> BY CONSTRUCTION:
    /// <see cref="ZoneStaticView"/> places the eye further out along exactly that bearing, and
    /// facing direction = (sin o, cos o). There is nothing to calibrate.
    /// </para>
    /// </summary>
    private static float BearingFor(MannequinFacing facing) => facing switch
    {
        MannequinFacing.Back => ZoneStaticView.MannequinHeadingBack,
        MannequinFacing.Weapons =>
            ZoneStaticView.MannequinHeading + (WeaponsTurnSign * WeaponsTurn),
        _ => ZoneStaticView.MannequinHeading,
    };

    /// <summary>The screens whose ghost holds a weapon. A viewpoint absent from here means EMPTY
    /// HANDS, which is also the state the ghost is returned to on leaving.</summary>
    private static MannequinFacing FacingFor(string viewpoint) =>
        viewpoint == "kotkappearancegearback" ? MannequinFacing.Back
        : IsWeaponScreen(viewpoint) ? MannequinFacing.Weapons
        : MannequinFacing.Front;

    private static bool IsWeaponScreen(string viewpoint) =>
        viewpoint is "kotkappearanceweapons"
            or "kotkappearanceweaponsguns"
            or "kotkappearanceweaponsmelee";

    /// <summary>
    /// What the ghost holds on a weapons screen, as an item definition id, or 0 for empty hands.
    ///
    /// <para>
    /// The WEAPONS ROOT maps to the GUNS slot: retail enters that screen with SLOT: Gun already
    /// selected, and its still is captioned "CATEGORY: AR-15". Item 10 is the AR-15 and 83 the
    /// Machete — the reference's own defaults, and the second of the two is unverified because no
    /// retail melee still exists.
    /// </para>
    /// <para>
    /// Wave 2b stage 5 replaces the constants with the SELECTED SKIN of the SELECTED CATEGORY;
    /// with nothing selected it resolves back to exactly these two.
    /// </para>
    /// </summary>
    private static uint HeldWeaponFor(ZoneSession session, string viewpoint)
    {
        if (!IsWeaponScreen(viewpoint))
        {
            return 0;
        }

        const uint GunsSlot = 11;
        const uint MeleeSlot = 12;
        const uint Ar15 = 10;
        const uint Machete = 83;

        bool melee = viewpoint == "kotkappearanceweaponsmelee";
        uint slotId = melee ? MeleeSlot : GunsSlot;
        uint defaultCategory = melee ? Machete : Ar15;

        // The CATEGORY the player is browsing, mirrored from the last click on this slot. With no
        // click yet it is the retail still's default, so a fresh session already holds an AR-15 on
        // the guns screens exactly as "CATEGORY: AR-15" shows.
        uint category = session.WeaponCategoryBySlot.GetValueOrDefault(slotId, defaultCategory);

        // ...and the SKIN within it, which with nothing picked resolves back to the category's own
        // prototype — i.e. the base weapon.
        return ZoneWardrobe.SelectedWeaponSkin(session, category);
    }

    // ---------------------------------------------------------------------------------------
    // Entry points. Every one returns packets rather than sending them, because this server has
    // no push channel: the SOE output queue is only drained after an inbound packet is handled.
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// Everything the ghost needs before the camera cut for <paramref name="resolved"/> arrives.
    /// The subject has to EXIST before the shot that frames it, which is why this runs first and
    /// the reply is appended after.
    /// </summary>
    public static List<byte[]> OnStaticView(ZoneSession session, ZoneStaticView.Resolved resolved)
    {
        if (!Enabled || session.WorldTransferSent || resolved.Viewpoint.Length == 0)
        {
            return [];
        }

        if (!resolved.IsMannequin)
        {
            // Every NON-mannequin screen pre-warms instead of ignoring the ghost — see
            // PrewarmAtLogin. Cheap: a no-op once spawned.
            return Prewarm(session);
        }

        MannequinFacing facing = FacingFor(resolved.Viewpoint);
        uint held = HeldWeaponFor(session, resolved.Viewpoint);

        var packets = new List<byte[]>();

        // The held weapon is decided BEFORE the spawn so a first visit is already armed: the
        // dress reads the current value, and a spawn that had to be re-dressed afterwards would
        // show empty hands for a frame.
        session.Mannequin.HeldWeapon = held;

        if (!session.Mannequin.Spawned)
        {
            packets.AddRange(Spawn(session, facing));
            return packets;
        }

        if (session.Mannequin.Facing != facing)
        {
            // A facing CHANGE respawns: there is no proven menu-time rotate for a remote
            // lightweight PC other than the position packet below, and a respawn is what the
            // reference does here.
            packets.AddRange(Despawn(session));
            packets.AddRange(Spawn(session, facing));
            return packets;
        }

        // Same facing already on screen. NOT a no-op — re-state it (see ReassertFacing) and
        // re-dress, because the held weapon may have changed without the facing changing.
        packets.AddRange(Reassert(session));
        packets.Add(Dress(session));

        return packets;
    }

    /// <summary>Spawns the ghost if it does not exist yet, so the actor is streamed and dressed
    /// long before a camera looks at the yard.</summary>
    public static List<byte[]> Prewarm(ZoneSession session)
    {
        if (!Enabled || !PrewarmAtLogin || session.WorldTransferSent
            || session.Mannequin.Spawned)
        {
            return [];
        }

        return Spawn(session, MannequinFacing.Front);
    }

    /// <summary>
    /// Re-dresses an existing ghost from the character's CURRENT outfit — the live mid-window
    /// re-dress a wardrobe click needs.
    ///
    /// <para>
    /// It matters because remote PCs are immune to the DynamicAppearance preview fallback that
    /// masks equipment changes on the LOCAL player while the customisation window is open. So a
    /// click becomes visible on the ghost immediately, even though the real character's rendered
    /// look only updates when the window closes.
    /// </para>
    /// </summary>
    public static List<byte[]> Redress(ZoneSession session) =>
        !Enabled || session.WorldTransferSent || !session.Mannequin.Spawned
            ? []
            : [Dress(session)];

    /// <summary>
    /// Removes the ghost and forgets it. Called at PlayerWorldTransferRequest: menu-phase only,
    /// and the ghost must never follow the character into the world.
    ///
    /// <para>
    /// The RemovePlayer goes to the OWNING CLIENT ONLY — never a broadcast. A broadcast here has
    /// historically erased the wrong player from other clients' screens, and on 2026-08-14 a
    /// deleteEntity aimed at a rider's own characterId killed the client outright.
    /// </para>
    /// </summary>
    public static List<byte[]> Despawn(ZoneSession session)
    {
        MannequinState state = session.Mannequin;
        if (!state.Spawned)
        {
            return [];
        }

        Console.WriteLine(
            $"[MANNEQUIN] despawned characterId=0x{state.CharacterId:x16} "
                + $"transientId={state.TransientId} facing={state.Facing} "
                + $"bearing={state.Bearing:0.0000}");

        byte[] remove = ZoneInteraction.Remove(state.CharacterId);

        // A settle re-dress must never outlive the ghost it was scheduled for — it would send
        // SetCharacterEquipment for a characterId the client has already removed.
        state.Reset();

        return [remove];
    }

    /// <summary>
    /// Fires anything whose deadline has passed — today just the settle re-dress.
    ///
    /// <para>
    /// <b>Why a deadline and not a timer.</b> This server has no way to push: the SOE output
    /// queue is drained only after an inbound packet has been handled, so a <c>Timer</c> callback
    /// could queue a packet that then sat there until the client happened to say something. It
    /// would work — the client sends KeepAlive and position updates continuously — but it would
    /// work by accident and be untestable offline. Draining on the next inbound packet after the
    /// deadline is the same behaviour, stated honestly, and it inherits the client's own traffic
    /// as its clock. The cost is jitter: the re-dress lands at the first packet after 250 ms, not
    /// at 250 ms. For a redundant repeat whose only job is to be later than the actor's streaming
    /// window, later is the safe direction.
    /// </para>
    /// </summary>
    public static List<byte[]> DrainDeferred(ZoneSession session)
    {
        MannequinState state = session.Mannequin;

        if (state.SettleDueAt is not { } due || DateTime.UtcNow < due)
        {
            return [];
        }

        state.SettleDueAt = null;

        if (!Enabled || session.WorldTransferSent || !state.Spawned)
        {
            return [];
        }

        Console.WriteLine(
            $"[MANNEQUIN] settle re-dress characterId=0x{state.CharacterId:x16} "
                + $"({DressSettleMs} ms after the spawn, drained on the next inbound packet)");

        return [Dress(session)];
    }

    // ---------------------------------------------------------------------------------------
    // The packets.
    // ---------------------------------------------------------------------------------------

    private static List<byte[]> Spawn(ZoneSession session, MannequinFacing facing)
    {
        MannequinState state = session.Mannequin;

        _nextGhost++;
        state.Spawned = true;
        state.CharacterId = GuidBase + _nextGhost;
        state.TransientId = TransientIdBase + _nextGhost;
        state.Facing = facing;
        state.Bearing = BearingFor(facing);
        state.SettleDueAt = DressSettleMs > 0
            ? DateTime.UtcNow.AddMilliseconds(DressSettleMs)
            : null;

        Console.WriteLine(
            $"[MANNEQUIN] spawned characterId=0x{state.CharacterId:x16} "
                + $"transientId={state.TransientId} facing={facing} "
                + $"bearing={state.Bearing:0.0000} "
                + $"heading={Heading(state.Bearing):0.0000} "
                + $"at ({ZoneStaticView.MannequinX:0.000}, {ZoneStaticView.MannequinY:0.000}, "
                + $"{ZoneStaticView.MannequinZ:0.000})");

        return
        [
            AddLightweightPc(state),
            Dress(session),

            // The facing goes out as its own packet even on a fresh spawn. The quaternion in the
            // packet above says the same thing (they agree by construction — see
            // QuaternionTurn), but this is the field the reference measured the client honouring,
            // and a spawn made during the login loading window is exactly the case ReassertFacing
            // exists for.
            .. Reassert(session),
        ];
    }

    /// <summary>
    /// AddLightweightPc (0xd6) for the ghost.
    ///
    /// <para>
    /// Shape follows <see cref="ZonePlayers"/>, which is this server's byte authority for the
    /// packet — read its comments for where each default came from. Written out separately rather
    /// than shared because three fields genuinely differ for a decoration, and one of them
    /// CONTRADICTS that file.
    /// </para>
    /// <para>
    /// <b>The contradiction, stated rather than hidden.</b> <see cref="ZonePlayers"/> writes
    /// <c>0xffffffff</c> into mountSeatId/mountRelatedDword1 with the note that "0xffffffff is
    /// 'no mount', NOT 0". The reference writes 0/0/0 for its ghost and investigated the question
    /// directly: that is byte-for-byte what a NORMAL unmounted remote PC sends, because its
    /// lightweight builder emits an unresolvable mount guid and an undefined seat, both of which
    /// serialise to zeros. Its conclusion was that omitting the fields so the schema writes its
    /// 0xffffffff defaults "would put the mannequin into a wire state no working PC has ever been
    /// sent in". Its ghost demonstrably renders; this server's <c>Wanderer</c> spawn has never
    /// been seen at all, because nothing has populated a world to see it in. So the ghost follows
    /// the side with evidence. If it fails to render, these three fields are a named lever.
    /// </para>
    /// <para>
    /// Also different: an EMPTY nameplate (no floating name over a wardrobe double), the ghost's
    /// own transientId, and the mark instead of a spawn point.
    /// </para>
    /// </summary>
    /// <summary>
    /// The ghost's AddLightweightPc, for the offline oracle diff and NOTHING else — see
    /// <see cref="ZoneRemotePlayerDiff"/>.
    ///
    /// <para>
    /// It builds a throwaway <see cref="MannequinState"/> rather than taking one, so no live
    /// session can be reached from here and the ghost's own bytes cannot change as a side effect
    /// of dumping them. The facing is the FRONT bearing, which is what a real session's first
    /// spawn uses (<see cref="Prewarm"/> passes <see cref="MannequinFacing.Front"/>).
    /// </para>
    /// </summary>
    internal static byte[] LightweightForDiff(ulong characterId, uint transientId)
    {
        var state = new MannequinState
        {
            Spawned = true,
            CharacterId = characterId,
            TransientId = transientId,
            Facing = MannequinFacing.Front,
            Bearing = BearingFor(MannequinFacing.Front),
        };

        return AddLightweightPc(state);
    }

    private static byte[] AddLightweightPc(MannequinState state)
    {
        var w = new PacketWriter(256);
        w.WriteUInt8(0xd6);

        w.WriteUInt64(state.CharacterId);     // characterId
        w.WriteUInt2b(state.TransientId);     // transientId

        w.WriteUInt32(0);                     // identity.unknownDword1
        w.WriteUInt32(0);                     // identity.unknownDword2
        w.WriteUInt32(0);                     // identity.unknownDword3
        w.WriteString(string.Empty);          // identity.characterFirstName
        w.WriteString(string.Empty);          // identity.characterLastName
        w.WriteString(string.Empty);          // identity.steamId
        w.WriteString(string.Empty);          // identity.characterName — no nameplate
        w.WriteUInt64(0);                     // identity.unknownQword1

        w.WriteUInt8(2);                      // unknownByte1 — reference default, not 0
        w.WriteUInt32(SurvivorMaleHead01);    // actorModelId
        w.WriteUInt32(270);                   // unknownDword1 — reference default, not 0

        w.WriteVector3(
            ZoneStaticView.MannequinX,
            ZoneStaticView.MannequinY,
            ZoneStaticView.MannequinZ);       // position

        // The rotation quaternion, about Y, built from the SAME bearing the positionUpdate
        // carries (QuaternionTurn is 0, so they are the same number). Belt and braces: whichever
        // of the two signals a given client path honours, it gets the same answer.
        float half = Heading(state.Bearing) * 0.5f;
        w.WriteVector4(0f, MathF.Sin(half), 0f, MathF.Cos(half));   // rotation

        w.WriteSingle(4.7f);                  // unknownFloat1 — reference default, not 0

        w.WriteUInt64(0);                     // mountGuid — see the class remarks
        w.WriteUInt32(0);                     // mountSeatId — 0, NOT 0xffffffff
        w.WriteUInt32(0);                     // mountRelatedDword1
        w.WriteUInt8(0);                      // movementVersion
        w.WriteUInt32(0);                     // effectId
        w.WriteUInt32(0);                     // unknownDword4
        w.WriteUInt64(CharacterState);        // unknownQword1
        w.WriteUInt32(0);                     // shaderGroupId
        w.WriteUInt8(0);                      // flags1 — bitfield; every flag clear

        return w.ToArray();
    }

    /// <summary>Reference <c>ModelIds.SURVIVOR_MALE_HEAD_01</c> — the same model the player
    /// character uses, so the ghost reads as another survivor rather than an NPC.</summary>
    private const uint SurvivorMaleHead01 = 9469;

    /// <summary><c>unknownQword1</c>, described in the reference as possibly the character state.
    /// Left at its documented default rather than zeroed.</summary>
    private const ulong CharacterState = 0x0100000000100000UL;

    private static float Heading(float bearing) => WrapTo2Pi(bearing + QuaternionTurn);

    private static float WrapTo2Pi(float angle)
    {
        float t = (angle % (2f * MathF.PI)) + (2f * MathF.PI);
        return t % (2f * MathF.PI);
    }

    /// <summary>
    /// Equipment.SetCharacterEquipment RE-TARGETED at the ghost: the character's own attachments,
    /// with the ghost's characterId in the header.
    ///
    /// <para>
    /// That re-targeting is the whole trick, and it is why the two can never disagree about what
    /// they are wearing: there is one outfit list and the ghost is dressed from it.
    /// </para>
    /// </summary>
    private static byte[] Dress(ZoneSession session)
    {
        MannequinState state = session.Mannequin;
        List<EquipmentAttachment> attachments = [.. session.Outfit];

        uint held = state.HeldWeapon;
        if (held != 0)
        {
            // Filter BEFORE the splice, so the splice always lands on a list with exactly one
            // weapon in it.
            if (HideStowedWeapons)
            {
                attachments.RemoveAll(a => StowedWeaponSlots.Contains(a.Slot));
            }

            if (BuildHeldWeapon(held) is { } weapon)
            {
                int at = attachments.FindIndex(
                    a => a.Slot == ZoneCharacterEquipment.SlotRHand);

                if (at >= 0)
                {
                    attachments[at] = weapon;
                }
                else
                {
                    attachments.Add(weapon);
                }
            }
        }

        Console.WriteLine(
            $"[MANNEQUIN] dressed characterId=0x{state.CharacterId:x16} "
                + $"transientId={state.TransientId} facing={state.Facing} "
                + $"bearing={state.Bearing:0.0000} "
                + $"held={(held == 0 ? "none" : $"{held} {GameData.ModelNameOf(held)}")}");

        // ZoneCharacterEquipment logs its own per-slot [SKIN] line with the resolved shader
        // groups, which is the tint audit for the ghost as well as for the player.
        // ROUND 22 — the ghost wears the PLAYER's gender, because it is the player's own outfit
        // list re-targeted at the ghost's id. A male ghost in a female player's clothes would be
        // the mismatch this whole change exists to make unrepresentable.
        return ZoneCharacterEquipment.Build(
            state.CharacterId, attachments, session.Character.ModelGender);
    }

    /// <summary>
    /// The slot-7 attachment for whatever the ghost is holding, or null for empty hands.
    ///
    /// <para>
    /// EQUIPMENT LAYER ONLY, and that is load-bearing. It never touches a loadout, a container or
    /// an equip path: the equip path replaces the character's containers as a side effect, which
    /// is the documented trap that has corrupted menu characters before (law 1). Nothing here is
    /// persisted, nothing is broadcast, and the real character's own outfit is not modified — the
    /// weapon exists solely as an override applied while building the ghost's payload.
    /// </para>
    /// <para>
    /// The character always has something in slot 7 already, so this REPLACES a pair rather than
    /// adding one, and the visible half of the swap is the model name. Its guid is synthesised
    /// the same way every other attachment's is; nothing resolves guids server-side.
    /// </para>
    /// <para>
    /// SHADER_PARAMETER_GROUP comes from the same guarded resolver everything else uses, so a
    /// weapon skin's tint rides here — 60 of the 66 weapon-class conversion rewards carry an
    /// appearance row, and since every AR-15 skin shares <c>Weapon_M16A4_3P.adr</c>, the shader
    /// group is the ONLY thing that tells them apart. Base weapons with no row (10 AR-15, 83
    /// Machete) simply get an empty group, exactly as before.
    /// </para>
    /// </summary>
    private static EquipmentAttachment? BuildHeldWeapon(uint itemDefinitionId)
    {
        string model = GameData.ModelNameOf(itemDefinitionId);

        if (model.Length == 0)
        {
            Console.WriteLine(
                $"[MANNEQUIN] no MODEL_NAME for held weapon {itemDefinitionId} "
                    + $"({GameData.NameOf(itemDefinitionId)}) — leaving the hands empty");
            return null;
        }

        // ROUND 22 — the "<gender>" -> "Male" substitution that used to be here has moved to
        // GenderModels.Resolve, called from ZoneCharacterEquipment.WriteAttachment with the
        // character's own gender. The templated string is deliberately left INTACT: resolving it
        // here at a guessed gender and again there at the real one is how "this server's character
        // is gender 1" became a fact about every character. None of the KOTK base weapons carry
        // the token anyway.
        return new EquipmentAttachment(
            ZoneCharacterEquipment.SlotRHand, itemDefinitionId, itemDefinitionId, model);
    }

    /// <summary>
    /// PlayerUpdatePosition (0x79) restating the ghost's orientation — see
    /// <see cref="ReassertFacing"/>.
    ///
    /// <para>
    /// Opcode from the client's own registration table
    /// (<c>out/registrations.json</c>: <c>cPacketIdPlayerUpdatePosition</c>, baseOpcode 121,
    /// subOpcode 0). It is a BASE opcode with no sub-id — the reference's 1080 table lists it at
    /// 0x2f, which is a different protocol's number and must not be copied across.
    /// </para>
    /// </summary>
    private static List<byte[]> Reassert(ZoneSession session)
    {
        MannequinState state = session.Mannequin;

        if (!ReassertFacing || !state.Spawned || session.WorldTransferSent)
        {
            return [];
        }

        var w = new PacketWriter(64);
        w.WriteUInt8(0x79);
        w.WriteUInt2b(state.TransientId);       // transientId — 2-bit-length varint, not a u32

        WritePositionUpdate(
            w,
            ZoneStaticView.MannequinX,
            ZoneStaticView.MannequinY,
            ZoneStaticView.MannequinZ,
            state.Bearing,
            session.LastStance is { } stance ? (uint)stance : StandingStance);

        Console.WriteLine(
            $"[MANNEQUIN] re-asserted facing characterId=0x{state.CharacterId:x16} "
                + $"transientId={state.TransientId} facing={state.Facing} "
                + $"orientation={state.Bearing:0.0000}");

        return [w.ToArray()];
    }

    /// <summary>
    /// The ghost's OWN positionUpdate, built from nothing but the mark and the facing.
    ///
    /// <para>
    /// <b>LAW 3 IS THIS FUNCTION.</b> The reference's ghost used to be announced by spreading the
    /// real player's <c>positionUpdate</c> object — which is not a template, it is the LIVE last
    /// movement packet, re-assigned on every inbound update. Its <c>orientation</c>, tilts and
    /// speeds were being announced as the ghost's, so the mannequin faced wherever the user's
    /// mouse happened to point at the instant of the spawn, and a running player's speeds were
    /// announced as a wardrobe double's. Three rounds of "facing calibration" were fitting that
    /// noise. Nothing about a decorative entity may ever be copied from a live movement packet.
    /// </para>
    /// <para>
    /// Field by field, against the reference's <c>packPositionUpdateData</c> (which this server's
    /// own <see cref="ZonePositionUpdate"/> reader mirrors exactly, so the writer below can be
    /// checked against a reader already proven against the real client's stream):
    /// <list type="bullet">
    /// <item>The 16-bit FLAGS field sits at offset 0 but is computed LAST, because it records
    ///   which optional fields were written. Optional fields then follow in the packer's SOURCE
    ///   order, which is NOT flag-bit order — stance, position, orientation, frontTilt, sideTilt,
    ///   angleChange, verticalSpeed, horizontalSpeed, ... Getting that order from the bit values
    ///   instead would desynchronise silently.</item>
    /// <item><c>orientation</c> (flag 0x20) is a plain float yaw in the atan2(dx, dz) bearing
    ///   convention. This is the whole point of the function.</item>
    /// <item><c>frontTilt</c> / <c>sideTilt</c> (0x40 / 0x80) are zeroed: a wardrobe double
    ///   stands level. They used to carry whatever slope the real player was standing on.</item>
    /// <item><c>verticalSpeed</c> / <c>horizontalSpeed</c> / <c>angleChange</c> are OMITTED, not
    ///   zeroed — omitting them clears their flags entirely, which is the honest wire state for
    ///   something that never moves.</item>
    /// <item><c>unknown3_int8</c> is written unconditionally by the packer, so it must be
    ///   present.</item>
    /// </list>
    /// </para>
    /// </summary>
    /// <param name="x">World X. <b>Parameterised 2026-08-16</b>, together with Y and Z, so that
    /// <see cref="ZoneFullEntity.FullPc"/> can pack its <c>positionUpdate</c> through THIS writer
    /// instead of spelling the flag order and varint scale a second time. The ghost's own calls
    /// pass <see cref="ZoneStaticView"/>'s mark constants, so its bytes are unchanged — the
    /// <see cref="SelfCheck"/> round trip below still proves the layout at boot.</param>
    internal static void WritePositionUpdate(
        PacketWriter w, float x, float y, float z, float bearing, uint stance)
    {
        const ushort FlagStance = 0x001;
        const ushort FlagPosition = 0x002;
        const ushort FlagOrientation = 0x020;
        const ushort FlagFrontTilt = 0x040;
        const ushort FlagSideTilt = 0x080;

        // engineRPM on a person is nonsense, and it is here anyway: the reference's ghost sends
        // it (zeroed) and its ghost is the one that has been seen to render. Byte-parity with a
        // click-proven implementation beats tidiness on a field the client reads and discards.
        const ushort FlagEngineRpm = 0x800;

        const ushort Flags =
            FlagStance | FlagPosition | FlagOrientation | FlagFrontTilt | FlagSideTilt
                | FlagEngineRpm;

        w.WriteUInt16(Flags);                   // flags — offset 0, written first here because
                                                // the field set is fixed and known up front
        w.WriteUInt32(SequenceTime());          // sequenceTime
        w.WriteUInt8(0);                        // unknown3_int8

        w.WriteUInt2b(stance);                  // stance

        // Position is three SIGNED 2-bit-length varints of centimetres. The x100 is the packer's,
        // not a unit choice here: this stream carries hundredths of a world unit.
        WriteInt2b(w, x * 100f);
        WriteInt2b(w, y * 100f);
        WriteInt2b(w, z * 100f);

        w.WriteSingle(bearing);                 // orientation — a plain float, not a varint

        WriteInt2b(w, 0f);                      // frontTilt
        WriteInt2b(w, 0f);                      // sideTilt

        // LAST in the packer's source order, after the three speed fields this deliberately omits.
        WriteInt2b(w, 0f);                      // engineRPM
    }

    /// <summary>
    /// A truncated-to-u32 server clock, which is all the field is: the client uses it to order
    /// updates, and a decoration's updates never need ordering against anything.
    ///
    /// <para>
    /// It is nonetheless taken from <see cref="ZoneHeartbeat.ServerClockMs"/> rather than read off
    /// <see cref="Environment.TickCount64"/> here (same value, named source). For a world player
    /// this field is not decoration at all — the client differences it against the clock it biased
    /// off the 0x8d Synchronization reply and stops drawing the player if the two disagree — and a
    /// stamp that comes from a named clock does not quietly drift out of that domain.
    /// </para>
    /// </summary>
    private static uint SequenceTime() => unchecked((uint)ZoneHeartbeat.ServerClockMs);

    /// <summary>
    /// Packs a facing re-assert AT BOOT and parses it straight back through
    /// <see cref="ZonePositionUpdate.Parse"/>, printing the round trip.
    ///
    /// <para>
    /// This is law 10 applied to a packet that cannot otherwise be checked offline. The reader it
    /// is checked against is not a second implementation of my own reasoning — it is this
    /// server's INBOUND parser, which decodes the real client's movement stream ~20 times a
    /// second and has been read against a 61,893-sample corpus. If the writer and that reader
    /// disagree about flag order, varint form or the position scale, this line says so at launch
    /// instead of the ghost silently facing the wrong way in a click-test.
    /// </para>
    /// <para>
    /// It is the same discipline as the reference's own startup facing assertion, which exists
    /// because three rounds were spent calibrating a facing that turned out to be mouse noise.
    /// </para>
    /// </summary>
    public static void SelfCheck()
    {
        float bearing = BearingFor(MannequinFacing.Front);

        var w = new PacketWriter(64);
        w.WriteUInt8(0x79);
        w.WriteUInt2b(TransientIdBase);
        WritePositionUpdate(
            w,
            ZoneStaticView.MannequinX,
            ZoneStaticView.MannequinY,
            ZoneStaticView.MannequinZ,
            bearing,
            StandingStance);

        byte[] packet = w.ToArray();

        // Skip the opcode, then the transientId varint — its length is 1 + (low two bits).
        int offset = 1;
        offset += 1 + (packet[offset] & 0x3);

        ZonePositionUpdate.Update? parsed = ZonePositionUpdate.Parse(packet.AsSpan(offset));

        if (parsed is not { } update)
        {
            Console.WriteLine(
                "[MANNEQUIN] SELF-CHECK FAILED: the facing packet this server writes does not "
                    + "parse with the reader it uses on the client's own movement stream. The "
                    + "ghost will face the wrong way and nothing will report it. Do not run.");
            return;
        }

        bool ok = update.Orientation is { } o && MathF.Abs(o - bearing) < 1e-6f
            && update.X is { } x && MathF.Abs(x - ZoneStaticView.MannequinX) < 0.01f
            && update.Z is { } z && MathF.Abs(z - ZoneStaticView.MannequinZ) < 0.01f
            && update.Stance == StandingStance;

        Console.WriteLine(
            $"[MANNEQUIN] self-check: PlayerUpdatePosition 0x79, {packet.Length} bytes, "
                + $"flags=0x{update.Flags:x3} -> pos=({update.X:0.00}, {update.Y:0.00}, "
                + $"{update.Z:0.00}) orientation={update.Orientation:0.0000} "
                + $"stance={update.Stance} — {(ok ? "round trip OK" : "ROUND TRIP MISMATCH")}");

        Console.WriteLine(
            $"[MANNEQUIN] facings: front bearing {BearingFor(MannequinFacing.Front):0.0000} / "
                + $"back {BearingFor(MannequinFacing.Back):0.0000} / "
                + $"weapons {BearingFor(MannequinFacing.Weapons):0.0000}; "
                + $"quaternion heading front {Heading(BearingFor(MannequinFacing.Front)):0.0000} "
                + "(pre-round-17 logs and frame notes write these as front 3.1017 / back 6.2433, "
                + "which is these values plus the retired quarter turn)");
    }

    /// <summary>
    /// <c>packSignedIntWith2bitLengthValue</c>: round, take the magnitude, shift left 3, put the
    /// extra-byte count in bits 1-2 and the sign in bit 0, then write the low n+1 bytes
    /// little-endian.
    ///
    /// <para>
    /// It is a DIFFERENT encoding from the unsigned form (<c>WriteUInt2b</c>, shift 2 with the
    /// count in bits 0-1) and from the SOE core's length prefix. Confusing any two of the three
    /// produces a packet that parses for a while and then desynchronises.
    /// </para>
    /// </summary>
    private static void WriteInt2b(PacketWriter w, float value)
    {
        int rounded = (int)MathF.Round(value);
        uint sign = rounded < 0 ? 1u : 0u;
        uint magnitude = (uint)Math.Abs(rounded);

        uint shifted = magnitude << 3;
        uint extraBytes = shifted switch
        {
            > 0xffffff => 3,
            > 0xffff => 2,
            > 0xff => 1,
            _ => 0,
        };

        shifted |= extraBytes << 1;
        shifted |= sign;

        for (int i = 0; i <= extraBytes; i++)
        {
            w.WriteUInt8((byte)(shifted >> (i * 8)));
        }
    }
}
