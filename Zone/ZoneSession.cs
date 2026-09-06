using System.Net;
using LoginServer.Login;
using LoginServer.Soe;

namespace LoginServer.Zone;

/// <summary>
/// Everything the zone knows about ONE connected client.
///
/// <para>
/// Until 2026-08-15 this state lived as instance fields on <see cref="ZonePacketHandler"/>, and
/// <c>Program.cs</c> built exactly one handler for the whole server — so a second client would
/// have shared one player position, one ClientIsReady counter, one speed meter and one
/// "speed fix already sent" flag with the first. Every one of those failures is silent: the
/// second player simply walks at the raw ~0.40 u/s, or gets no interaction prompts because the
/// range check is measuring against somebody else's position.
/// </para>
/// <para>
/// One of these is created per SOE session, keyed by remote endpoint. Nothing here is shared
/// between clients — <see cref="Character"/> included, as of 2026-08-16. It used to be the one
/// exception: the login side minted a single character for the whole process and every session
/// pointed at it, so two clients were one guid.
/// </para>
/// </summary>
internal sealed class ZoneSession(SoeSession soe, PlayerCharacter character)
{
    /// <summary>The SOE session this zone session rides on. Held so the gateway LoginRequest can
    /// turn RC4 on mid-stream, and so a reconnect from the same endpoint is detectable.</summary>
    public SoeSession Soe { get; } = soe;

    public IPEndPoint Remote => Soe.Remote;

    /// <summary>
    /// The character this client is playing — its own, shared with the login endpoint that
    /// advertised it and with nobody else.
    ///
    /// <para>
    /// It is provisional until the gateway <c>LoginRequest</c> arrives, because that packet is
    /// where the client NAMES itself: its first field is the u64 the login endpoint advertised
    /// and the client echoed back through CharacterLoginRequest. Until then a session carries the
    /// legacy placeholder, which is exactly what every session carried before identities were
    /// split — so a packet that somehow beat the LoginRequest is no worse off than it used to be.
    /// See <see cref="Adopt"/>.
    /// </para>
    /// </summary>
    public PlayerCharacter Character { get; private set; } = character;

    /// <summary>
    /// Binds this session to the character the client just claimed at the gateway LoginRequest.
    ///
    /// <para>
    /// A separate step rather than a constructor argument because the session exists first: it is
    /// created by the endpoint lookup at the top of packet dispatch, and the id is not known
    /// until that packet has been parsed. Called once per zone session; calling it again with the
    /// same character is harmless, which matters because a gateway LoginRequest can legitimately
    /// arrive twice on one live SOE session.
    /// </para>
    /// </summary>
    public void Adopt(PlayerCharacter claimed) => Character = claimed;

    /// <summary>
    /// The short per-zone handle OTHER clients use for this player, minted by
    /// <see cref="PlayerRegistry.Add"/> and stable for the life of the session.
    ///
    /// <para>
    /// ⚠️ The client is never told this number for ITSELF — <c>ZoneSendSelf</c> sends a hardcoded
    /// 1. See <see cref="PlayerRegistry"/> for the id partition and <see cref="ZoneVisibility"/>
    /// for why the self/remote split is safe.
    /// </para>
    /// <para>
    /// 0 means "not yet registered", which is the only state in which it must not be sent.
    /// </para>
    /// </summary>
    public uint TransientId { get; internal set; }

    /// <summary>
    /// Admin/GM command permission level. Solo play grants <see cref="PermissionLevel.Dev"/>
    /// unconditionally, matching the reference's solo-mode grant (zoneserver.ts:929
    /// <c>isAdmin=true; permissionLevel=3</c>). The permission gate in <see cref="ZoneCommands"/>
    /// runs a command only when its required level is &lt;= this.
    /// </summary>
    public PermissionLevel PermissionLevel { get; set; } = PermissionLevel.Dev;

    /// <summary>
    /// Which OTHER PLAYERS this client has been sent a spawn burst for, by their character id.
    ///
    /// <para>
    /// Deliberately separate from <see cref="SpawnedEntities"/>, which is the WORLD stream's set.
    /// The two are keyed the same way and could have shared one set, but they have different
    /// lifetimes and different despawn rules — a world entity leaves on the world stream's
    /// per-kind render distance, a player on <see cref="ZoneVisibility"/>'s hysteresis pair — and
    /// merging them would mean one pass could silently despawn the other's entities.
    /// </para>
    /// </summary>
    public HashSet<ulong> SpawnedPlayers { get; } = [];

    /// <summary>How many of this player's movement packets have been relayed to other clients,
    /// for the rate line in <see cref="ZoneVisibility"/>. Diagnostic only — nothing reads it to
    /// make a decision.</summary>
    public long ForwardedUpdates { get; set; }

    /// <summary>The next <see cref="ForwardedUpdates"/> value that earns a log line.</summary>
    public long NextForwardLogAt { get; set; }

    public float PlayerX { get; set; }

    public float PlayerY { get; set; }

    public float PlayerZ { get; set; }

    public bool HasPlayerPosition { get; set; }

    /// <summary>
    /// ROUND 39 (r39-npc). The client's last <c>orientation</c> field (flag 0x020 on the channel-2
    /// PlayerUpdatePosition): the yaw the player is FACING, in the repository's bearing convention
    /// <c>atan2(dx, dz)</c> (the bot's move loop and ZoneMannequin.Heading both write it that way,
    /// and the reference's fairplay ray uses <c>movePoint(pos, -o + pi/2, d)</c> = pos + (sin o,
    /// cos o) * d, which is the same convention). Carried forward like the position — the client
    /// omits the field when nothing turned. Null until the first packet that carries it. Read by
    /// ZonePracticeTarget to put the target IN FRONT of the player and to turn it to face them.
    /// </summary>
    public float? LastOrientation { get; set; }

    /// <summary>
    /// <b>ROUND 33 (r33-vehicles)</b> — how many position updates this player's OWN client has
    /// sent since it last sat down in a vehicle, and 0 whenever they are on foot.
    ///
    /// <para>
    /// It exists because the premise it replaces was false. Round 21 wrote "their own client sends
    /// no position while seated" in <c>ZoneMount.OnManagedPosition</c> and overwrote every
    /// occupant's position with the car's hull on every managed-position relay. the reference implementation's admin
    /// capture shows a seated player streaming their own character at 45 Hz the whole time they
    /// are aboard (flags <c>0x1201</c>, position in the PosAndRot block — see
    /// <see cref="ZonePositionUpdate.ReadPosAndRotPosition"/>), so this counts those packets and
    /// <see cref="ZoneMount.SeatedRidersOwnPosition"/> stands the ride-along down once the client
    /// has proved it is talking.
    /// </para>
    /// </summary>
    public int SeatedPositionUpdates { get; set; }

    /// <summary>ROUND 27 (vehicle-exit), one field: the last vehicle this session relayed a
    /// managed position for, so <c>ZoneMount.OnManagedPosition</c> can print its first relay per
    /// VEHICLE instead of per session. Diagnostic only — nothing reads it but that log line.</summary>
    public ulong LastRelayedVehicle { get; set; }

    public MovementSpeedMeter SpeedMeter { get; } = new();

    /// <summary>Everything the posture/ratio speed sender needs to know about this client — the
    /// accumulated modifier product, the last posture, the /speed override and the 2-second
    /// ground-speed oracle. One field so <see cref="ZoneSpeed"/> can grow without touching this
    /// file again. See <see cref="ZoneSpeedState"/>.</summary>
    public ZoneSpeedState Speed { get; } = new();

    /// <summary>
    /// <b>The movementVersion this client stamps on its own outbound position updates — and
    /// therefore the byte every viewer must have been told to expect from it.</b>
    ///
    /// <para>
    /// <b>THE ROUND-18 FREEZE, and it is proven three independent ways.</b>
    /// </para>
    /// <list type="number">
    /// <item><b>The client's gate.</b> <c>FUN_1403fda80</c> stores AddLightweightPc's
    ///   <c>movementVersion</c> on the entity (<c>entity[0xb6]</c>), and <c>FUN_140419810</c>
    ///   returns 0 — discarding the packet whole, in silence — when a position update's
    ///   <c>unknown3_int8</c> differs from it. The leniency escape beside that test,
    ///   <c>FUN_1404debe0</c>, is a three-byte stub that returns 0 unconditionally, so the gate is
    ///   absolute. The re-stamp that would resynchronise the entity sits AFTER the discard, so a
    ///   mismatch does not heal itself from ordinary traffic.</item>
    /// <item><b>Our own two writers disagreed.</b> <c>ZoneMovement.ModifyMovementSpeed</c> sends
    ///   <c>movementVersion 1</c> to every client (the reference's value), while
    ///   <c>ZonePlayers.RemotePlayer</c> declared <c>0</c> for that same player to everybody
    ///   watching them. So the instant a player received their speed fix, their own client began
    ///   stamping 1 while every viewer had been told 0.</item>
    /// <item><b>The client says so, by name, 33 times.</b> In the two-client capture both clients
    ///   send <c>0f 57</c> + the OTHER player's characterId —
    ///   <c>cCharacterPacketIdRequestMovementVersion</c> in the client's own registration table,
    ///   whose reply <c>0f 56</c> is <c>cCharacterPacketIdMovementVersion</c>. The timing is the
    ///   proof: 52399's <c>[SPEEDFIX]</c> is at log line 4902 and 52397's first request about
    ///   52399 is at line <b>4915</b>. Thirteen lines. The mirror case is the same shape.</item>
    /// </list>
    /// <para>
    /// <b>Why the remotes moved at all.</b> A <c>0x1fff</c> full-state packet skips the gate
    /// entirely and re-stamps <c>entity[0xb6]</c> from its own byte. The real client emits one
    /// periodically, so a frozen remote would unstick, run until the next desync, and freeze again
    /// — which is "they saw each other but they weren't updating in real time", exactly.
    /// </para>
    /// <para>
    /// <b>2026-08-20: it is <see cref="ZoneMovement.ReferenceMovementVersion"/> (7) from the
    /// moment the session exists and it never changes</b>, because that is what the reference
    /// announces for every character in the capture — see
    /// <see cref="ZoneMovement.InitialMovementVersion"/>. Before this wave it was 0 until the
    /// <c>ModifyMovementSpeed</c> send and 1 after, which is the version CHANGE that
    /// <see cref="ZoneVisibility.OnMovementVersionChanged"/> exists to paper over; with a constant
    /// there is nothing for it to do.
    /// </para>
    /// <para>
    /// Read by <see cref="ZoneVisibility"/> when it spawns this player for somebody, when it
    /// writes their position snapshot, when it announces <c>0f 56</c>, and — the one that
    /// actually matters — when it re-stamps this player's forwarded <c>0x79</c> stream.
    /// </para>
    /// </summary>
    public byte MovementVersion { get; set; } = ZoneMovement.InitialMovementVersion;

    public int? LastStance { get; set; }

    /// <summary>
    /// The last <b>valid</b> <c>0x200</c> rotation quaternion this session sent, in the wire's
    /// 1/100 fixed point — the restamp source for <see cref="ZoneVisibility"/>'s forward
    /// sanitiser, and the reason that sanitiser does not have to invent a facing.
    ///
    /// <para>
    /// Seeded to <c>(0, 0, 0, 100)</c> = the identity quaternion <c>(0, 0, 0, 1)</c>, which is the
    /// same rotation <see cref="ZonePlayers"/> already puts in this player's AddLightweightPc. So
    /// a client that sends nothing but zero quaternions for its entire session is relayed as
    /// facing exactly the way it was spawned, rather than as an unnormalisable zero — and a client
    /// that sends one good rotation and then goes bad keeps the last facing it meant.
    /// </para>
    /// <para>
    /// Deliberately NOT reset by <see cref="ResetMovementState"/>'s siblings' logic of "null means
    /// unknown": there is no unknown state here, because identity is always a safe answer.
    /// </para>
    /// </summary>
    public (int X, int Y, int Z, int W) LastGoodRotation { get; set; } = (0, 0, 0, 100);

    /// <summary>
    /// How many of this session's forwarded movement packets had to have their rotation restamped.
    /// A COUNT, not an event log: a misbehaving client produces one of these ~15 times a second,
    /// so the only useful form is a total. Non-zero is the finding.
    /// </summary>
    public long RotationRestamps { get; set; }

    /// <summary>
    /// How many of this session's forwarded movement packets had their <c>movementVersion</c> byte
    /// overwritten with the one this server announced for them — see
    /// <c>ZoneVisibility.StampMovementVersion</c>.
    ///
    /// <para>
    /// <b>A HIGH number is the healthy one, and that is not a typo.</b> The 1087 client stamps 5
    /// on its own position updates while this server announces 7, so on a real client this should
    /// be ~100% of forwards. Zero from a real client means the stamp is not running and every one
    /// of those packets is being discarded by the viewer in silence. Bots are the opposite case:
    /// they build their own bodies, so a bot that already writes 7 is correctly left alone.
    /// </para>
    /// </summary>
    public long MovementVersionStamps { get; set; }

    public int PositionSamples { get; set; }

    public int InWorldPositionSamples { get; set; }

    public int ClientIsReadyCount { get; set; }

    public bool SpeedFixSent { get; set; }

    /// <summary>
    /// ROUND 22 (click-evidence). How many times this session has sent a c2s packet this server
    /// has no handler for, keyed by "<c>family sub</c>". The FIRST one prints a full line with the
    /// hex; after that the counter climbs in silence and only powers of ten print again. Before
    /// this, one polling client produced 57 identical <c>Command sub=0x004c</c> lines in a
    /// fourteen-minute session and the real signal — WHICH opcodes we cannot answer — was buried.
    /// See <c>ZonePacketHandler.LogUnhandledOnce</c>.
    /// </summary>
    public Dictionary<string, int> UnhandledC2s { get; } = [];

    // ---- world streaming (see ZoneWorldStream) --------------------------------------------------

    /// <summary>
    /// Which world entities this client has been TOLD ABOUT. Per session, never shared: the whole
    /// point of the streaming gate is that two clients standing in different places have been
    /// sent different halves of the world.
    ///
    /// <para>
    /// ⚠️ "Has been told about" is not "can see". Entities sent while the client is on a loading
    /// screen are silently discarded AND end up in a set exactly like this one, which is how a
    /// server convinces itself it has populated a world that is empty. That is why nothing is
    /// added here until <see cref="WorldReleased"/> — see ZoneWorldStream for the whole argument.
    /// </para>
    /// </summary>
    public HashSet<ulong> SpawnedEntities { get; } = [];

    /// <summary>
    /// World-entity guids currently in this client's PROXIMITY panel. Kept so
    /// <see cref="ZoneProximity"/> can stay silent while the set is unchanged — a player standing
    /// on a pile of loot produces a position update every 30 ms and the panel does not move.
    /// </summary>
    public HashSet<ulong> ProximateItems { get; } = [];

    /// <summary>
    /// ROUND-25 INTERACTION FIELD (one field + this method). The reference's
    /// <c>client.sentInteractionCounter</c> (<c>zoneclient.ts:98</c>) — a per-client sequence
    /// number stamped on every <c>Replication.CreateComponent</c>, <b>starting at 1</b>, shared by
    /// both components so an entity's pair is consecutive. See <see cref="ZoneReplication"/>.
    /// </summary>
    private uint _replicationSequence = 1;

    /// <summary>Post-increment, exactly as the reference's <c>counter++</c>.</summary>
    public uint NextReplicationSequence() => _replicationSequence++;

    /// <summary>
    /// ROUND-25 INTERACTION FIELD (one field + this comment). (entity, stringId) pairs this
    /// session has already been logged about, so <see cref="ZoneInteraction.OnInteractionString"/>
    /// says each answer once instead of once per poll — the client asks constantly.
    /// </summary>
    public HashSet<(ulong Guid, uint StringId)> InteractionStringsSeen { get; } = [];

    /// <summary>
    /// ROUND-27 INTERACTION FIELD (one field + this comment). Entities whose <c>[F]</c> caption
    /// has already been PUSHED to this client while it was within
    /// <see cref="ZoneInteraction.PromptRadius"/>. Entries are dropped the moment the entity
    /// leaves that radius, so approaching it again pushes the caption again — see
    /// <see cref="ZoneInteraction.PromptSweep"/>.
    /// </summary>
    public HashSet<ulong> PromptedEntities { get; } = [];

    /// <summary>
    /// ROUND-22 LOOT-SYSTEM FIELD (one field + this comment). How far into
    /// <c>ZoneLootSpawner</c>'s append-only removal log this session has been told about. A
    /// session that connects after an item expired must not be sent a
    /// <c>Character.RemovePlayer</c> for it — it never had it — and it is not:
    /// <c>ZoneLootSpawner.Drain</c> emits a packet only for guids that are still in
    /// <see cref="SpawnedEntities"/>, so a fresh session's first drain walks the backlog and sends
    /// nothing.
    /// </summary>
    public int LootRemovalCursor { get; set; }

    /// <summary>
    /// Loadout slots this session has already auto-equipped into. First-pickup auto-equip of a
    /// helmet / backpack / armour is retail behaviour and it is FIRST pickup only: picking up a
    /// second helmet must go to the bag, not swap the one being worn.
    /// </summary>
    public HashSet<uint> AutoEquipped { get; } = [];

    /// <summary>Whether the inventory window is currently open, per WallOfData.UIEvent.</summary>
    public bool InventoryWindowOpen { get; set; }

    private int _inventoryMovementFrozen;

    /// <summary>
    /// Whether this session has sent the captured <c>1e-6</c> inventory movement lock without
    /// yet sending its matching <c>1e6</c> release. This is deliberately separate from
    /// <see cref="InventoryWindowOpen"/>: this client reports both TabNavigationWindow and
    /// InventoryWindow for one overlay, and either close may be the matching edge.
    /// </summary>
    public bool InventoryMovementFrozen =>
        System.Threading.Volatile.Read(ref _inventoryMovementFrozen) != 0;

    /// <summary>Atomically changes the freeze ledger and reports whether an edge really occurred.
    /// Repeated opens/closes therefore cannot add another movement multiplier node.</summary>
    internal bool TryTransitionInventoryMovementFreeze(bool freeze)
    {
        int desired = freeze ? 1 : 0;
        return System.Threading.Interlocked.Exchange(ref _inventoryMovementFrozen, desired)
            != desired;
    }

    /// <summary>Session teardown/reset only: forget client-process state without sending wire.</summary>
    internal void ResetInventoryMovementFreezeState() =>
        System.Threading.Interlocked.Exchange(ref _inventoryMovementFrozen, 0);

    /// <summary>
    /// ROUND 35 (r35-parachute). Whether this client is holding a character access this server
    /// granted with <c>f1 01 BeginCharacterAccess</c> and has not been made to give back. The
    /// grant sets a UI VARIABLE in the client (<c>FUN_140602960</c>'s self branch pushes the bool
    /// through <c>FUN_140badf30</c>), a HUD teardown does not clear it, and the drop's forced
    /// loading card makes the client rebuild every window from those variables — which is the
    /// inventory panel that opened itself under the canopy on 2026-08-22 19:55. See
    /// <see cref="ZoneDropAccess"/>.
    /// </summary>
    public bool CharacterAccessGranted { get; set; }

    /// <summary>
    /// False until this client is provably in the playable world and entity sends are allowed.
    /// Set once, by ZoneWorldStream, off an in-world position update after the post-zone
    /// ClientIsReady.
    /// </summary>
    public bool WorldReleased { get; set; }

    /// <summary><b>ROUND 35 (r35-vehicle).</b> How many of the run's broken destructibles this
    /// client has already been sent. A client that joins after somebody drove through a fence has
    /// to be told the fence is gone; the reference does the same job with its cached
    /// <c>DtoObjectInitialData</c> (<c>zoneserver.ts:6120-6169</c>). See
    /// <see cref="ZoneDestructibles.ReplayFor"/>.</summary>
    public int DestructiblesReplayed { get; set; }

    /// <summary>Terrain-object ids whose static copy this client has replaced with an
    /// <c>AddSimpleNpc</c> projectile proxy. Per-client because proximity streaming sends each
    /// player a different subset; cleared with every zone session.</summary>
    public HashSet<uint> SpawnedDestructibles { get; } = [];

    public float LastDestructibleStreamX { get; set; }

    public float LastDestructibleStreamZ { get; set; }

    public bool HasStreamedDestructibles { get; set; }

    public bool DestructibleStreamPending { get; set; }

    /// <summary>In-world position updates counted by the streaming gate. Deliberately NOT
    /// <see cref="InWorldPositionSamples"/>: that one stops being incremented the moment the
    /// movement-speed fix fires, so it cannot pace anything afterwards.</summary>
    public int WorldSamples { get; set; }

    /// <summary>Where the player stood at the last streaming pass, so a pass can be skipped while
    /// they have barely moved.</summary>
    public float LastStreamX { get; set; }

    public float LastStreamZ { get; set; }

    public bool HasStreamed { get; set; }

    /// <summary>True when the last pass hit its send budget and left entities in range unsent, so
    /// the next update must run another pass even if the player has not moved.</summary>
    public bool StreamPending { get; set; }

    // ---- menu state (wave 2b) ------------------------------------------------------------------
    //
    // All of it is per-client and none of it outlives the session. That is not laziness about
    // persistence: the wardrobe's save-file layer is a later wave (the reference keeps its
    // selections in %APPDATA%\h1emu\*.json, shapes in its src\types\savedata.ts), and writing a
    // half-shaped file now would be worse than writing none. What this DOES have to be is
    // per-session rather than static, for the reason the whole ZoneSession refactor exists: two
    // clients sharing one mannequin guid means one player's camera framing the other's ghost.

    /// <summary>
    /// True once the client has asked to leave the menu. The mannequin must never follow the
    /// character into the world, and every mannequin operation checks this first.
    ///
    /// <para>
    /// It is ALSO the reference's anchor for the movement-speed settle counter
    /// (<c>zonepackethandlers.ts:2075</c>) — see <c>ZonePacketHandler.MovementSpeedFix</c>.
    /// </para>
    /// </summary>
    public bool WorldTransferSent { get; set; }

    /// <summary>When the transfer burst went out, so the delay before the movement-speed fix
    /// lands can be logged as seconds rather than inferred from log line numbers.</summary>
    public DateTime? WorldTransferAt { get; set; }

    /// <summary>Measured ground speed grouped by posture. Instrumentation only — nothing reads
    /// it to make a decision. See <see cref="PostureSpeedCensus"/> for why it exists.</summary>
    public PostureSpeedCensus Postures { get; } = new();

    /// <summary>
    /// What shape of 0x79 this client actually sends — see <see cref="MovementShapeCensus"/> for the
    /// two questions it exists to answer. Diagnostic only; reported on the
    /// <c>[VIS] forward-count</c> line.
    /// </summary>
    public MovementShapeCensus MovementShapes { get; } = new();

    // ---- carried inventory (see ZoneInventory) --------------------------------------------------

    /// <summary>
    /// What this client is carrying, in pickup order. Per session and never shared: an item guid
    /// means nothing to another client, and the container it lives in is this character's.
    ///
    /// <para>
    /// It is also the server's ONLY record of the inventory — there is no persistence yet, so a
    /// relog empties it and the world respawns the loot it came from. That is a knowingly
    /// temporary state and it is honest: nothing here pretends to be saved.
    /// </para>
    /// </summary>
    public List<InventoryItem> Inventory { get; } = [];

    /// <summary>True once the carrying container has been announced to the client. The container
    /// packets are silently discarded before the client's pc-data exists, so this is set at world
    /// release rather than at login — see <see cref="ZoneInventory.InitializeContainers"/>.</summary>
    public bool ContainersInitialized { get; set; }

    /// <summary>
    /// ROUND 33. True once this session has been sent its one <c>Loadout.SelectLoadout</c>
    /// (<c>87 02</c>). the reference implementation's sends exactly one per session; see
    /// <see cref="ZoneLoadout.CapturedSelectLoadout"/>.
    /// </summary>
    public bool SelectLoadoutSent { get; set; }

    /// <summary>
    /// What the character has EQUIPPED, keyed by loadout slot id — the other half of the inventory,
    /// and a different thing from <see cref="Inventory"/>.
    ///
    /// <para>
    /// An item in here is in a LOADOUT slot: its <c>ItemAdd</c> named container definition 101
    /// (<c>LOADOUT_CONTAINER_ID</c>) and container guid <c>0xffffffffffffffff</c> rather than the
    /// belt pouch, which is how the client marks it equipped and keeps it out of the carrying grid.
    /// The belt pouch itself is NOT in here — it is furniture, written unconditionally by
    /// <see cref="ZoneLoadout.SetLoadoutSlots"/>.
    /// </para>
    /// <para>
    /// <see cref="InventoryItem.ContainerSlotId"/> holds the LOADOUT slot id for these, matching
    /// what goes on the wire.
    /// </para>
    /// </summary>
    public Dictionary<uint, InventoryItem> Loadout { get; } = [];

    /// <summary>
    /// Which loadout slot is IN THE HANDS — the reference's <c>currentLoadoutSlot</c>. It decides
    /// whether an equipped weapon renders in its ACTIVE equipment slot (RHand 7) or is slung in a
    /// passive one (basefullcharacter.ts:329-337).
    ///
    /// <para>
    /// ⚠️ <b>0, not 7, until something is equipped.</b> The reference starts a character at
    /// <c>LoadoutSlots.FISTS</c> = 7; this server's login burst has always sent 0 and the login
    /// burst is frozen. It is only ever written by an in-world equip, so no login byte moves. If a
    /// future wave wants the reference's 7, that is a login-burst change with its own dump diff.
    /// </para>
    /// </summary>
    public uint CurrentLoadoutSlot { get; set; }

    /// <summary>
    /// The next index to mint an item guid from — see <see cref="ZoneInventory.ContainerGuidFor"/>.
    ///
    /// <para>
    /// It is a counter rather than <c>Inventory.Count + 1</c> because items now live in two places
    /// (the pouch and the loadout) and a count over one of them would hand the same guid to two
    /// different items. It starts at 1 for exactly the same reason the old expression did: index 0
    /// is the container's own guid.
    /// </para>
    /// </summary>
    public uint NextItemIndex { get; set; } = 1;

    /// <summary>ROUND 22. True once <see cref="ZoneInventory.EnsureStarterLoadout"/> has filled the
    /// loadout with what a KOTK 2017 character starts with. Reset with the rest of the session.
    /// </summary>
    public bool StarterLoadoutSeeded { get; set; }

    /// <summary>
    /// What the character is currently wearing — seeded from the fixed login outfit and mutated
    /// by wardrobe clicks. The mannequin is dressed from THIS, so the two can never diverge.
    /// </summary>
    public List<EquipmentAttachment> Outfit { get; } =
        [.. ZoneCharacterEquipment.DefaultOutfit];

    public MannequinState Mannequin { get; } = new();

    /// <summary>
    /// When a DRESS HEAL is due — one more <c>SetCharacterEquipment</c>, sent a beat after some
    /// event that is known to make the CLIENT re-derive the local character's look on its own
    /// schedule. Null when none is pending.
    ///
    /// <para>
    /// The reference carries the same mechanism for the same reason
    /// (<c>LOGIN_DRESS_HEAL_MS</c>): reordering packets within one burst cannot beat a
    /// client-side apply that happens after the burst is over, so the only answer is to speak
    /// last. Ours is armed at the wardrobe-window close — see the UIEvent handler.
    /// </para>
    /// </summary>
    public DateTime? DressHealDueAt { get; set; }

    /// <summary>
    /// WAVE match. The in-world BR match / gas clock for this client: phase, ring radius, centre,
    /// health. Per session because this server has no lobby and therefore no server-wide match —
    /// see <see cref="MatchState"/> and <see cref="ZoneMatch"/>.
    /// </summary>
    public MatchState Match { get; } = new();

    /// <summary>WAVE r21-match-flow. This client's position in the retail menu queue — the
    /// <c>0xa7</c> "Joining match in 10 seconds / Accept" flow that now sits between the PLAY click
    /// and the world transfer. See <see cref="ZoneMatchQueue"/>.</summary>
    public MatchQueueState Queue { get; } = new();

    /// <summary>Wardrobe SLOT_ID -> the apparel item picked for it. Absent = the slot's first
    /// curated prototype, which is what the client is told is worn until a click says otherwise.</summary>
    public Dictionary<uint, uint> ApparelSkins { get; } = [];

    /// <summary>Weapon CATEGORY prototype id -> the skin picked within it. Absent = the category's
    /// own prototype, which is the base weapon and the category's "no skin" state.</summary>
    public Dictionary<uint, uint> WeaponSkins { get; } = [];

    /// <summary>
    /// Weapon SLOT_ID (11 guns / 12 melee) -> the CATEGORY the player is browsing.
    ///
    /// <para>
    /// This is UI state the CLIENT owns, and there is no query for it: it only ever mentions the
    /// selected category inside a tile click. So the server mirrors the last category it saw a
    /// click for, and defaults to the retail still's own (AR-15 for guns, machete for melee).
    /// Without the mirror the mannequin would hold the default weapon no matter what the player
    /// was looking at.
    /// </para>
    /// </summary>
    public Dictionary<uint, uint> WeaponCategoryBySlot { get; } = [];

    /// <summary>ROUND 22 (wardrobe-menu): the same mirror for APPAREL — the category prototype the
    /// player last browsed in each apparel slot, taken from field 4 of every 0xad31.</summary>
    public Dictionary<uint, uint> ApparelCategoryBySlot { get; } = [];

    // ---- WAVE r21 vehicles. See Zone/ZoneMount.cs; all of it is per-session mount state. -------

    /// <summary>The vehicle this player is seated in, or 0. The reference's
    /// <c>client.vehicle.mountedVehicle</c>.</summary>
    public ulong MountedVehicle { get; set; }

    /// <summary>Which seat, or -1. Seat 0 is the driver.</summary>
    public int MountedSeat { get; set; } = -1;

    /// <summary>The match parachute deployed for this player, or 0. Set by
    /// <see cref="ZoneMount.DeployParachute"/> and read by the match manager to tell a landing
    /// from an ordinary dismount.</summary>
    public ulong ParachuteGuid { get; set; }

    /// <summary>How many <c>Vehicle.CurrentMoveMode</c> reports have arrived. A fast-climbing
    /// count is the starved-rider fingerprint — see <see cref="ZoneMount.OnVehicle"/>.</summary>
    public long MoveModeReports { get; set; }

    /// <summary>How many times the client has rebuilt a vehicle lightweight-&gt;full and been
    /// re-fed the possession burst.</summary>
    public int VehicleReadyFeeds { get; set; }

    /// <summary>How many <c>PlayerUpdateManagedPosition</c> updates this client has driven.</summary>
    public long VehiclePositionRelays { get; set; }

    /// <summary>Clears everything that is per-zone-session. Called from the gateway LoginRequest,
    /// which is where a zone session begins.</summary>
    public void ResetMovementState()
    {
        SpeedMeter.Reset();
        Speed.Reset();
        MovementShapes.Reset();

        // Back to the SEED with the speed fix itself: SpeedFixSent below is reset in the same
        // breath, so the pair cannot drift apart and a reconnecting client is described to viewers
        // exactly as its fresh client will behave. The seed is the reference's constant 7, not 0 —
        // see ZoneMovement.InitialMovementVersion.
        MovementVersion = ZoneMovement.InitialMovementVersion;
        LastStance = null;
        LastGoodRotation = (0, 0, 0, 100);
        RotationRestamps = 0;
        MovementVersionStamps = 0;
        PositionSamples = 0;
        InWorldPositionSamples = 0;
        ClientIsReadyCount = 0;
        SpeedFixSent = false;
        InventoryWindowOpen = false;
        CharacterAccessGranted = false;
        ResetInventoryMovementFreezeState();

        // The world the client had is gone with the session. Keeping the spawned set would make
        // the next run believe it had already sent entities it never sent — the silent
        // second-run failure this whole class exists to prevent.
        SpawnedEntities.Clear();

        // Same argument as SpawnedEntities, and the failure is worse: a stale entry here means
        // this client is never sent the spawn burst for a player it can see, and there is nothing
        // in the log to say so. The remote players themselves are untouched — their sessions are
        // separately told to forget THIS one, by ZoneVisibility.Forget.
        SpawnedPlayers.Clear();
        ForwardedUpdates = 0;
        NextForwardLogAt = 0;

        WorldReleased = false;
        WorldSamples = 0;
        DestructiblesReplayed = 0;
        SpawnedDestructibles.Clear();
        LastDestructibleStreamX = 0;
        LastDestructibleStreamZ = 0;
        HasStreamedDestructibles = false;
        DestructibleStreamPending = false;
        HasStreamed = false;
        StreamPending = false;

        WorldTransferSent = false;
        WorldTransferAt = null;
        DressHealDueAt = null;
        Postures.Reset();

        // The carried inventory belongs to the zone session that picked it up. Keeping it would
        // hand the next run items whose container the client has never been told about.
        Inventory.Clear();
        Loadout.Clear();
        CurrentLoadoutSlot = 0;
        NextItemIndex = 1;
        ContainersInitialized = false;
        StarterLoadoutSeeded = false;
        Mannequin.Reset();

        // WAVE match. The gas phase clock starts at THIS session's world entry, so a new zone
        // session must start a new match rather than inherit a ring that has already shrunk.
        Match.Reset();

        ApparelSkins.Clear();
        WeaponSkins.Clear();
        WeaponCategoryBySlot.Clear();
        ApparelCategoryBySlot.Clear();

        Outfit.Clear();
        Outfit.AddRange(ZoneCharacterEquipment.DefaultOutfit);

        // WAVE r21 vehicles: a re-used session is a new character, and a new character is in
        // nothing. Leaving MountedVehicle set would make the next dismount clear a seat that
        // belongs to somebody else.
        MountedVehicle = 0;
        MountedSeat = -1;
        ParachuteGuid = 0;
        VehicleReadyFeeds = 0;
    }
}
