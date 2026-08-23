using LoginServer.Login;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>Zone (ClientProtocol_1087) opcodes used on the login path.</summary>
internal enum ZoneOpcode : byte
{
    SendSelfToClient = 0x03,

    /// <summary>Client -> server. What it is waiting on the reply to while the loading screen sits.</summary>
    ClientIsReady = 0x04,

    /// <summary>
    /// Client -> server, and the entry point for interaction. Sub-opcode is a u16 little-endian:
    /// <c>InteractRequest</c> 0x0007, <c>InteractionSelect</c> 0x000b,
    /// <c>InteractionString</c> 0x002d.
    /// </summary>
    CommandBase = 0x09,

    /// <summary>
    /// Both directions, <c>cPacketIdCharacterBase</c> — and a ONE-BYTE sub-opcode family, unlike
    /// its 0x09/0x11 neighbours (docs/ghidra-knowledge/01-protocol-opcode-authority.md:202-218;
    /// the 3-byte form made the client read the guid one byte early and drop every RemovePlayer
    /// this server ever sent).
    ///
    /// <para>
    /// The server already WRITES this family — <c>Character.RemovePlayer</c> <c>0f 01</c> in
    /// <see cref="ZoneInteraction"/>. Sub <c>0x45</c> <c>cCharacterPacketFullCharacterDataRequest</c>
    /// is the only one this server reads; see <see cref="ZonePacketHandler"/>'s case.
    /// </para>
    /// </summary>
    CharacterBase = 0x0F,

    SendZoneDetails = 0x16,

    /// <summary>Both directions: the client re-requests this periodically.</summary>
    GameTimeSync = 0x1D,

    /// <summary>Both directions, echoed. Sent continuously once the client is in a world.</summary>
    KeepAlive = 0x3C,

    /// <summary>Both directions: the client's latency probe. Echo its fields, fill in ours.</summary>
    Synchronization = 0x8D,

    /// <summary>Client -> server. The Solo transfer out of the menu backdrop into Z2.</summary>
    PlayerWorldTransferRequest = 0xED,

    /// <summary>
    /// ROUND 33. Client -> server, <c>cPacketIdRequestObject</c>: "I know an object with this
    /// transient id exists and I have no data for it". 17 of them in the reference implementation's match session,
    /// all 11 bytes, all naming players or the parked car — and he answers none of them. See
    /// <see cref="ZoneRequestObject"/> for the layout and for which single case this server does
    /// answer.
    /// </summary>
    RequestObject = 0xE1,

    /// <summary>
    /// Client -> server, a u8 sub-opcode family. Mostly telemetry — but sub 0x05
    /// <c>WallOfData.UIEvent</c> is the channel the client reports every UI window's open and
    /// close on, and it is the ONLY notification the server gets that the wardrobe has opened.
    /// The stock appearance UI sends no 0xad packet at all while browsing.
    /// </summary>
    WallOfDataBase = 0x9B,

    /// <summary>
    /// Both directions. A u8 sub-opcode family — the wardrobe rides it: 0xad10 account items,
    /// 0xad22 the skin manager, 0xad23 a single skin, 0xad27 the current collection, and
    /// 0xad30-0xad35 the client's own tile clicks. See <see cref="ZoneWardrobe"/>.
    /// </summary>
    /// <summary>
    /// Both directions, the Container family. Inbound it carries <c>Container.MoveItem</c>
    /// (<c>c9 01 00</c>) — every drag in the inventory window. See <see cref="ZoneContainers"/>.
    /// </summary>
    ContainerBase = 0xC9,

    /// <summary>
    /// ROUND 22. Both directions, the Loadout family (u8 sub — <c>87 04</c> outbound, no trailing
    /// 0x00). Inbound it carries <c>Loadout.SelectSlot</c> (<c>0x8706</c>, 14 B) — pressing 1/2/3
    /// to draw a weapon — and <c>Loadout.SelectLoadout</c> / <c>CreateCustomLoadout</c>, which
    /// this server logs rather than serves. Until round 22 there was NO inbound case for 0x87 at
    /// all and every hotbar key fell through to the menu-replies default and was dropped in
    /// silence. See <see cref="ZoneInventoryActions.TrySelectSlot"/>.
    /// </summary>
    LoadoutBase = 0x87,

    ItemsBase = 0xAD,

    /// <summary>
    /// ROUND 26. Both directions, the AccessedCharacter family (u16-LE sub). Outbound it carries
    /// <c>BeginCharacterAccess</c> (<c>f1 01 00</c>, 32 B) — the packet that sets the client's
    /// mutable-access bool and therefore gates every equip, move and context-menu row. Inbound it
    /// carries <c>EndCharacterAccess</c> (<c>f1 02 00</c>, 11 B), the client closing the inventory
    /// window; before round 26 it was logged UNHANDLED. See
    /// <see cref="ZoneContainers.HandleAccessedCharacter"/>.
    /// </summary>
    AccessedCharacterBase = 0xF1,

    /// <summary>
    /// Both directions, <c>cPacketIdWeaponBase</c>. The wrapper for the whole 39-sub weapon family,
    /// and it really is a wrapper: every one of the 38 captured packets is literally <c>83 00</c>
    /// followed by a u32 millisecond gameTime and only THEN the interesting sub-opcode. See
    /// <see cref="ZoneCombat.OnWeapon"/> and
    /// <c>research/wave20260820\combat_layouts.md</c> §2.
    /// </summary>
    WeaponBase = 0x83,

    /// <summary>
    /// Client -> server, <c>cPacketIdCollisionBase</c>. Sub <c>0x01</c> <c>Collision.Damage</c> is
    /// the ONLY inbound combat packet in the whole capture (7 of them) and therefore the only thing
    /// this server's damage model is allowed to hang off. See <see cref="ZoneCombat.OnCollision"/>.
    /// </summary>
    CollisionBase = 0x8F,

    /// <summary>
    /// Both directions, and a TWO-BYTE opcode: 0xea 0x01 is the client's StaticViewRequest, and
    /// the reply is 0xea 0x02 0x00. This enum entry is the shared first byte — the sub-id is read
    /// separately. See <see cref="ZoneStaticView"/>.
    /// </summary>
    StaticViewBase = 0xEA,

    /// <summary>
    /// Both directions, <c>cPacketIdMountBase</c>, and a ONE-byte sub-opcode family. Inbound:
    /// <c>0x03</c> DismountRequest and <c>0x0a</c> SeatChangeRequest. The capture proves the
    /// width directly — <c>71 04</c> DismountResponse arrives as 24 bytes with no filler byte
    /// (<c>out/wave20260820/entities_layouts.md §1.3</c>, 11/11 packets). See
    /// <see cref="ZoneMount.OnMount"/>.
    /// </summary>
    MountBase = 0x71,

    /// <summary>
    /// Both directions, <c>cPacketIdVehicleBase</c>, a ONE-byte sub-opcode family. <b>ZERO packets
    /// in the entire reference implementation-server capture</b> — every layout in this family comes from the TS
    /// 1087 packers run as an oracle, not from the wire. See <see cref="ZoneMount.OnVehicle"/>.
    /// </summary>
    VehicleBase = 0x89,

    /// <summary>
    /// Client -> server, <c>cPacketIdPlayerUpdateManagedPosition</c>: the driving client's
    /// authoritative vehicle physics. Relayed to other viewers by swapping the opcode byte to
    /// <c>0x79</c> and forwarding the rest verbatim — see <see cref="ZoneMount.OnManagedPosition"/>.
    /// </summary>
    PlayerUpdateManagedPosition = 0x91,

    /// <summary>
    /// Both directions, <c>cPacketIdAbilitiesBase</c>, a ONE-byte sub-opcode family (capture:
    /// <c>a1 05</c> x97, <c>a1 03</c> x13). Inbound it is the VEHICLE BOOST key; outbound
    /// <c>a1 06</c> is what registers that key in the first place. See
    /// <see cref="ZoneMount.OnAbilities"/>.
    /// </summary>
    AbilitiesBase = 0xA1,

    /// <summary>
    /// Both directions, <c>cPacketIdEffectsBase</c> (<c>registrations.json</c> baseOpcode 159), a
    /// ONE-byte sub-opcode family. <b>ROUND 34: this — not <see cref="AbilitiesBase"/> — is the
    /// opcode this client's VEHICLE BOOST rides on.</b> <c>9f 01 Effect.AddEffect</c> on the key
    /// down, <c>9f 03 Effect.RemoveEffect</c> on the key up, and the server's echo of that
    /// <c>9f 03</c> is what lets the boost fire a second time. See
    /// <see cref="ZoneVehicleEffects"/>.
    /// </summary>
    EffectsBase = 0x9F,

    ClientGameSettings = 0x61,
    InitializationParameters = 0x6F,
    UpdateWeatherData = 0xCB,
}

/// <summary>
/// The server-push sequence the client waits for after the gateway login. The client does not
/// request any of this — it sits idle until we send it.
/// </summary>
internal static class ZoneOnLogin
{
    /// <summary>
    /// Builds the login push, in order. Ordering is load-bearing further down this sequence:
    /// item definitions must precede SendSelfToClient (it references weapon ids and crashes
    /// with none loaded), and equipment must follow it (the character must exist to be dressed).
    /// </summary>
    /// <summary>
    /// ON, and verified in isolation 2026-08-05 — the client accepts these UNCOMPRESSED, which
    /// settles the C server's longest-standing open question. See <see cref="ZoneItemDefinitions"/>.
    ///
    /// Kept as a switch anyway: it is the largest packet on the login path by an order of
    /// magnitude (14.5 KB, ~30 datagrams), so it is the first thing to take off the wire when
    /// attributing a regression.
    /// </summary>
    private const bool SendItemDefinitions = true;

    /// <summary>
    /// ON and verified 2026-08-05 — but the OUTFIT is load-bearing, not just the packet.
    ///
    /// A first attempt regressed the whole login path: the client logged "failed attachment
    /// group" to ProxiedCharacterErrors.log, never sent ClientIsReady, and shut down with
    /// WaitForWorldReadyFailed1. The packet was byte-clean against the schema both times, so the
    /// rejection was semantic. What fixed it was matching the C server's slot set exactly —
    /// see the outfit table in <see cref="ZoneCharacterEquipment"/> for what was wrong with the
    /// first one and the two rules that follow from it.
    /// </summary>
    private const bool SendCharacterEquipment = true;

    /// <summary>
    /// NEW 2026-08-11, and unproven. A switch for the same reason the item-definitions one is:
    /// it is the newest thing on the login path, so it is the first thing to turn off when
    /// attributing a regression.
    ///
    /// Set to <c>false</c> to return to the last known-good login sequence.
    /// </summary>
    private const bool SendWeaponDefinitions = true;

    /// <summary>
    /// <b>ROUND 25 (combat-oracle) — the three reference tables this server never sent.</b>
    /// <c>ReferenceData.ItemClassDefinitions</c> (3,786 B), <c>ProfileDefinitions</c> (6 B, empty)
    /// and <c>ProjectileDefinitions</c> (5,876 B). Built and proven byte-identical to the
    /// click-proven reference's own 2026-08-21 19:36 session bytes in
    /// <c>ZoneReferenceTables.cs</c>; asserted by <c>--selftest-weapondefs</c>.
    ///
    /// <para>
    /// Set to <c>false</c> to return to the round-24 login sequence. This is the bisect lever for
    /// "shooting broke something at login" — it adds ~9.7 KB across three packets and nothing
    /// else.
    /// </para>
    /// </summary>
    private const bool SendReferenceTables = true;

    /// <summary>
    /// ON since 2026-08-15 evening. The skin tables (0x17 0x06) — the COLOUR path.
    ///
    /// <para>
    /// The note this replaces, kept because it records the discipline that was applied: <i>"OFF —
    /// built 2026-08-11, never sent. Deliberately off: there is an unproven weapon-item change
    /// queued ahead of it, and two untested packets in one run makes a failure unattributable.
    /// Turn on only once the weapon run has been read, and then as the ONLY change in its own
    /// run."</i> The weapon definitions have since shipped and the 5-field bug that made this
    /// packet actively dangerous was fixed in commit 2c6b5b8.
    /// </para>
    /// <para>
    /// <b>THIS CONSTANT IS THE FIRST BISECT LEVER</b>, the direct analogue of the TS server's
    /// <c>DYNAMIC_APPEARANCE_1087_ENABLED</c> (zoneserver.ts:45). If the login or the world load
    /// hangs — the historical signature is <c>WaitForWorldReady ... ActorReadyToDraw=0</c> —
    /// set this to <c>false</c> and rebuild: that returns the login push to the exact sequence
    /// that shipped before the skin work. The SECOND lever, a strictly smaller change to try
    /// first if the failure looks cosmetic rather than fatal, is
    /// <see cref="ZoneDynamicAppearance.EquipmentShaderGroupsEnabled"/>. Two steps, in that
    /// order, one rebuild each.
    /// </para>
    /// <para>
    /// It is also by far the largest packet on the wire (~1.18 MB, ~2,350 SOE fragments), so it
    /// is the first thing to take off when attributing ANY regression on the login path, not
    /// only a colour one.
    /// </para>
    /// </summary>
    private const bool SendDynamicAppearance = true;

    // The wardrobe's own switch lives with the wardrobe now — see ZoneWardrobe.Enabled. It is no
    // longer part of the login push at all; the announce is driven from ClientIsReady and from
    // the window-open event, so the SendAccountItems / SendWardrobe consts that used to gate it
    // here are gone rather than left as dead switches that gate nothing.

    /// <summary>
    /// The login push for a session. The session-less overload exists only for
    /// <c>--dump-onlogin</c>, which has no client to have a session for.
    /// </summary>
    public static List<byte[]> Build(ZoneSession session) =>
        Build(session.Character, session);

    public static List<byte[]> Build(PlayerCharacter character) => Build(character, null);

    // ---- ROUND 27 - THE FIRST-DRESS FLASH -------------------------------------------------------

    /// <summary>
    /// <b>OFF-SWITCH - ROUND 27.</b> <c>true</c> (default): <c>SendSelfToClient</c> and the full
    /// <c>Equipment.SetCharacterEquipment</c> (<c>0x9501</c>) are ALSO sent BEFORE the
    /// 6,625,396-byte <c>ReferenceData.DynamicAppearance</c> table, so the character is dressed
    /// within about fifty kilobytes of the connection instead of six and a half megabytes.
    /// <c>false</c> restores rounds 21-26 exactly: one <c>SendSelf</c> and one <c>0x9501</c>, both
    /// behind the table.
    ///
    /// <para>
    /// <b>THE MEASUREMENT.</b> Client session 2026-08-21 22:59
    /// (<c>client/Logs_stale_20260821-231104</c>) against server
    /// <c>server_stale_20260821-230935.log</c>. The client's own millisecond counter and this
    /// server's <c>[READY]</c> clock are the same tick source, so the two logs align directly:
    /// </para>
    /// <code>
    ///   t=18077889  client: "Connected to the server ... and received our character"
    ///   t=18077929  client: SetTintAndDecalAlias            - the base actor is created
    ///   t=18078476  client: ProcessNewAttachment "SurvivorFemale_Chest_Bra.adr"        slot 3
    ///   t=18078478  client: ProcessNewAttachment "SurvivorFemale_Legs_Pants_Underwear" slot 4
    ///   t=18079546  SERVER: [READY] ClientIsReady #1, 141 packet(s) / 84,420 B queued BEHIND
    ///                       the 6.6 MB that has not finished sending
    ///   t=18079734  client: "WaitForWorldReady: waiting complete"
    ///   t=18079762  client: cClientRunStateRunning
    ///   t=18082826  client: GameState LOADINGSCREEN -> PREGAME   *** THE PLAYER CAN NOW SEE ***
    ///   t=18083361  client: ProcessNewAttachment "Weapon_Empty.adr" ... then the nine real
    ///                       garments - OUR LOGIN 0x9501, 535 ms TOO LATE
    /// </code>
    /// <para>
    /// So the nude frame the visual analyst timed at <b>t = 21.4, ~0.4 s</b>
    /// (<c>click-visual-report.md</c>, "first world render - character is in white underwear, no
    /// outfit") is neither a strip nor a click re-dress. It is the client rendering its OWN base
    /// actor - literally <c>Chest_Bra.adr</c> + <c>Legs_Pants_Underwear.adr</c> - because our
    /// dress is the LAST packet of a 6,723,000-byte login push and the client stops waiting long
    /// before that push drains. 535 ms measured here; 0.4 s measured on video.
    /// </para>
    /// <para>
    /// <b>Why a SECOND copy rather than a pure move.</b> The dress names
    /// <c>SHADER_PARAMETER_GROUP</c> ids that only <c>DynamicAppearance</c> defines (law 7), so a
    /// dress sent before the table would draw the right meshes with unresolved groups. Both
    /// oracles answer this the same way - by sending the packet repeatedly. the reference implementation's capture
    /// sends <b>4 to 6</b> full <c>0x9501</c> in every one of its seven zone sessions, three of
    /// them inside 550 ms (<c>out\zonedecode_entities\timeline_index.txt</c>: 16.675 / 17.078 /
    /// 17.198 / 20.788 / 20.860 for session 1118:64205, and the same +0.40 / +0.12 / +1.5-4.7 s
    /// shape for all seven), and it sends <c>SendSelfToClient</c> TWICE in the same login
    /// (10.148 and 16.628, both 3,542 B). The TS-1087 reference sends five, at
    /// +0.00 / +1.68 / +3.58 / +3.84 / +9.41 s. So: the early copy dresses the meshes before the
    /// player can see anything, and the late copy - unmoved, unchanged, still the last packet of
    /// the burst - re-applies them once the table has defined every group.
    /// </para>
    /// <para>
    /// <b>Both copies are the SAME byte array.</b> The packet is built once and the reference is
    /// placed twice, so they cannot drift; <c>--selftest-render</c> asserts it.
    /// </para>
    /// </summary>
    internal const bool DressBeforeAppearanceTable = false; // CLICK 08-22 11:48: the pre-table dress draws the outfit with unresolved SHADER_PARAMETER_GROUPs = PURPLE skins in the menu until the first wardrobe click; the capture never dresses before the table (the reference's #1 dress 16.675 is AFTER the reference's table 16.627, first-dress-report §1a)

    /// <summary>
    /// A character for <c>--selftest-render</c>'s round-27 ordering checks - the same one
    /// <c>--dump-onlogin</c> uses, so the assertion and the byte-frozen dump are about the same
    /// burst. Session-less, exactly like the dump path.
    /// </summary>
    public static PlayerCharacter SelfTestCharacter() => new();

    private static List<byte[]> Build(PlayerCharacter character, ZoneSession? session)
    {
        // Built ONCE. BuildAndRecord logs and records "what this client was last sent", so calling
        // it twice would double the [SKIN] accounting and claim two dresses where there is one
        // outfit. Placing the same reference twice is what makes the two copies byte-identical.
        byte[]? dress = SendCharacterEquipment
            ? session is not null
                // ROUND 24 equipment-resend hook (one line). BuildAndRecord, not Build:
                // Build() is pure again (its LastSent write is what suppressed every re-dress
                // in the 18:05 session), so the paths that send the packet DIRECTLY have to say
                // so, or the next BuildIfChanged cannot tell a no-op from a real change.
                ? ZoneCharacterEquipment.BuildAndRecord(session, "login")
                : ZoneCharacterEquipment.Build(character)
            : null;

        // ROUND 24 sendself-profile hook (one line): the session carries the loadout occupants
        // that SendSelf's `loadoutSlots` field must agree with. Null at the dumps, as before.
        byte[] sendSelf = ZoneSendSelf.Build(character, session);

        byte[][] dressOnly = dress is null ? [] : [dress];

#pragma warning disable CS0162 // const off-switch
        byte[][] early = DressBeforeAppearanceTable ? [sendSelf, .. dressOnly] : [];
        byte[][] late = DressBeforeAppearanceTable ? dressOnly : [sendSelf, .. dressOnly];
#pragma warning restore CS0162

        return Build(character, session, early, late);
    }

    private static List<byte[]> Build(
        PlayerCharacter character,
        ZoneSession? session,
        byte[][] earlyCharacter,
        byte[][] lateCharacter) =>
    [
        InitializationParameters("LIVE_KOTK"),
        SendZoneDetails(ZoneSettings.LoginZoneName),
        ClientGameSettings(),
        UpdateWeatherData(),

        // ROUND 33 (r33-console, items 2+4), ONE LINE. Two packets the reference's login burst has and ours
        // never did: Command.PlayDialogEffect(self, effectId 0) (packets_1118_62892.log:14) and
        // the Chat.ChatText "Sun axis set to X: 45, Y: 0, Z: 0" (:24, and eleven more copies in
        // capture part 2). the reference order is cb00 -> chat -> 6100; ours emits 0x61 before 0xcb, so the
        // chat goes immediately after UpdateWeatherData, which keeps it adjacent to the weather
        // block. Off-switches: ZoneConsoleParity.SunAxisChat / .PlayDialogEffectSelf.
        .. ZoneConsoleParity.LoginBurst(character),

        // Definitions BEFORE the character, and before anything else that names an item id.
        // r22 skins-tint hook: ZoneItemDefinitions.SendUpfrontItemDefinitions is capture-proven
        // OFF (the reference server sends no 0x0047 at all); flip it there, not here.
        .. SendItemDefinitions && ZoneItemDefinitions.SendUpfrontItemDefinitions
            ? (byte[][])[ZoneItemDefinitions.Build()] : [],

        // Weapon definitions, also before the character and for the same reason one step deeper:
        // an ITEM definition can name a WEAPON definition (item 68 carries `param1: 6`), and the
        // client cannot construct the item without it. See ZoneWeaponDefinitions — this is what
        // `CreateItem - weapon definition not found for weapon ID 6` was asking for.
        //
        // Harmless while `items1_count` is 0: nothing references weapon 6 yet, so this run tests
        // ONLY whether the packet itself is accepted.
        .. SendWeaponDefinitions ? (byte[][])[ZoneWeaponDefinitions.Build()] : [],

        // ROUND 25 combat-oracle hook (one line). ItemClassDefinitions (0x17 0x01) and
        // ProjectileDefinitions (0x17 0x05) — two of the three reference tables the click-proven
        // server sends and this one never did (the third, ProfileDefinitions, rides the
        // ClientIsReady reply from ZoneLoadout). The projectile table is the one a fired round
        // resolves through, and an empty one is why the client never armed the trigger. Same
        // placement rule as the two above: reference data before the character. See
        // ZoneReferenceTables.cs.
        .. SendReferenceTables ? ZoneWeaponDefinitions.ReferenceTables() : [],

        // ROUND 27 — THE EARLY CHARACTER. SendSelfToClient and the full 0x9501, ~50 KB into the
        // push instead of ~6.63 MB, so the character is dressed before the client's loading
        // screen lifts. Empty when DressBeforeAppearanceTable is false, in which case this whole
        // list is byte-for-byte round 26's. the reference implementation's capture sends SendSelf twice in one
        // login (10.148 and 16.628, both 3,542 B) and the dress four to six times.
        .. earlyCharacter,

        // Skin tables. Same placement rule: reference data before the character.
        .. SendDynamicAppearance ? (byte[][])[ZoneDynamicAppearance.Build()] : [],

        // AFTER SendSelfToClient — the character has to exist before it can be dressed.
        //
        // From the SESSION where there is one, so this path can never be the odd one out again.
        // At login the session outfit is a copy of the fixed table, so the bytes are identical to
        // what this line has always produced; it is the RECONNECT and the re-login-after-picks
        // cases that would otherwise dress from the wrong list.
        //
        // ROUND 27: with DressBeforeAppearanceTable ON this is the SECOND placement of the SAME
        // byte array — the one that lands after DynamicAppearance has defined every shader group
        // the attachments name (law 7). With it OFF this is SendSelf + the dress, exactly as
        // rounds 21-26 sent them, and this whole list is byte-for-byte unchanged.
        .. lateCharacter,

        // LAST, after the definitions that carry the name, icon and slot the appearance UI needs
        // to resolve the item ids this one carries.
        //
        // NOTE ON LAW 2 (at most one SetCharacterEquipment per burst, and it must be LAST): this
        // list is compliant BY CONSTRUCTION and must stay that way. Nothing here sends
        // Loadout.SetLoadoutSlots — the packet whose client-side self-apply re-derives every
        // loadout-backed wearable slot from the client's OWN item definitions and so STRIPS the
        // ones with an empty MODEL_NAME — and the two packets that follow the equipment below are
        // ownership/wardrobe lists, not visual writers. Do not add a loadout send after the
        // equipment; that ordering is exactly what produced the reference's "vest and cap but
        // white boxers" login for a round.
        // ⚠️ THE WARDROBE IS NOT SENT HERE ANY MORE (2026-08-15, after the first click-test).
        //
        // The whole announce — 0xad10 ownership, 0xad22 grids, 0xad27 selected collection — used
        // to sit at the end of this list. It went out byte-clean and every tile still rendered
        // LOCKED. It now goes from ClientIsReady and again when the wardrobe window OPENS, which
        // is where the reference sends it and why: see ZoneWardrobe.Announce. Sending ~50 KB of
        // manager state immediately behind a 1.18 MB reference table, before the client had
        // processed SendSelfToClient or said ClientIsReady, was never a state it could be relied
        // on to retain — and the reference had already written down that exact suspicion.
    ];

    /// <summary>InitializationParameters (0x6f).</summary>
    private static byte[] InitializationParameters(string environment)
    {
        // ROUND 21, FROZEN ROW, default OFF: the reference's 80 bytes are structurally different.
        if (ZoneMenuReplies.UseReferenceInitParameters)
        {
            return ZoneMenuReplies.InitializationParameters();
        }

        var w = new PacketWriter(64);
        w.WriteUInt8((byte)ZoneOpcode.InitializationParameters);
        w.WriteString(environment);
        w.WriteString(string.Empty);            // unk_string_1
        w.WriteUInt32(0);                       // ruleset_definitions_count
        return w.ToArray();
    }

    /// <summary>SendZoneDetails (0x16) — what actually drives world init.</summary>
    private static byte[] SendZoneDetails(string zoneName)
    {
        var w = new PacketWriter(256);
        w.WriteUInt8((byte)ZoneOpcode.SendZoneDetails);

        w.WriteString(zoneName);
        w.WriteUInt32(4);                       // zone_type
        w.WriteBool(false);                     // unk_bool

        WriteWeather(w);

        w.WriteUInt32(5);                       // zone_id
        w.WriteUInt32(5);                       // zone_id_2
        // ROUND 21, FROZEN ROW, default OFF: the reference's value is 14464.
        w.WriteUInt32(
            ZoneMenuReplies.UseReferenceNameId
                ? ZoneMenuReplies.ReferenceNameId
                : 7699u);                       // name_id
        w.WriteBool(true);                      // unk_bool2
        w.WriteString(ZoneSettings.LightingFile);
        w.WriteBool(false);                     // unk_bool3
        w.WriteBool(false);                     // unk_bool4

        return w.ToArray();
    }

    /// <summary>ClientGameSettings (0x61).</summary>
    private static byte[] ClientGameSettings()
    {
        var w = new PacketWriter(48);
        w.WriteUInt8((byte)ZoneOpcode.ClientGameSettings);

        w.WriteUInt32(0);                       // unk_u32
        w.WriteUInt32(16);                      // interact_glow_and_dist
        w.WriteBool(true);                      // unk_bool
        w.WriteSingle(1.0f);                    // timescale
        w.WriteUInt32(1);                       // enable_weapons
        w.WriteUInt32(1);                       // unk_u32_2
        w.WriteSingle(0.0f);                    // unk_float1
        w.WriteSingle(15.0f);                   // unk_float2
        w.WriteSingle(11.0f);                   // damage_multiplier

        return w.ToArray();
    }

    /// <summary>
    /// UpdateWeatherData (0xcb) — the same weather block, standalone.
    ///
    /// Internal rather than private because the Solo transfer has to re-send it: ClientBeginZoning
    /// RESETS the client's WeatherDataSynced flag and WaitForWorldReady then blocks until a fresh
    /// 0xcb arrives. See <see cref="ZoneWorldTransfer"/> for the wire evidence.
    /// </summary>
    internal static byte[] UpdateWeatherData()
    {
        var w = new PacketWriter(160);
        w.WriteUInt8((byte)ZoneOpcode.UpdateWeatherData);
        WriteWeather(w);
        return w.ToArray();
    }

    /// <summary>
    /// The weather block is byte-identical in SendZoneDetails, UpdateWeatherData and
    /// ClientBeginZoning, so it is written once. Three copies would be three places to drift,
    /// and the client cross-checks them: the sky filename comes solely from here — H1Z1.exe
    /// contains no sky_*.xml strings at all, so there is no client-side default to fall back on.
    ///
    /// Internal rather than private because the Solo transfer's ClientBeginZoning needs it too.
    /// </summary>
    internal static void WriteWeather(PacketWriter w)
    {
        // ROUND 29 (r29-sky-effects): the 33 floats and the one string now live in ZoneSky, which
        // holds BOTH rows — the reference implementation's captured block (`ZoneSky.CaptureSkyBytes`, the OFF row)
        // and the King of the Kill fixed 2 pm sky (`ZoneSky.Kotk2017FixedSky`, default ON, the
        // user's 2026-08-22 ruling: no weather, no fog, no clouds). The wire ORDER is unchanged
        // and still frozen; the cloud-file string is still written exactly once, between
        // rainRampUpTimeSeconds and stratusCloudTiling.
        //
        // ROUND 21, FROZEN ROW, kept: one property so SendZoneDetails (0x16), UpdateWeatherData
        // (0xcb) and ClientBeginZoning cannot disagree — the reference's own three copies are
        // byte-identical too. ZoneAdminCommands.WeatherPacket reads the SAME table, and
        // --selftest-console asserts the two are byte-identical with no override set.
        ZoneSky.Write(w);
    }
}
