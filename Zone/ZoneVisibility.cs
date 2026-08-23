using LoginServer.Data;
using LoginServer.Soe;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// <b>Interest management: which players can see which.</b> The first thing in this server that
/// makes a second client mean anything.
///
/// <para>
/// Until now every session was a private universe. Two clients could stand on the same rock and
/// neither would be told the other existed, because nothing ever addressed a packet built from one
/// session's state to a different session's socket. This class is that path, and it is the whole
/// of it: spawn, forward, despawn.
/// </para>
///
/// <para>
/// <b>PORTED FROM</b> — the reference's replication is spread over three places and this file
/// mirrors all three:
/// </para>
/// <list type="bullet">
/// <item><b>Spawn</b> — <c>ZoneServer2016.spawnCharacters</c> (zoneserver.ts:6447-6485), the
/// per-client scan that sends <c>AddLightweightPc</c> for every character in range that the client
/// does not already have, and its push twin <c>spawnCharacterToOtherClients</c>
/// (zoneserver.ts:6487-6512).</item>
/// <item><b>Forward</b> — <c>onZoneDataEvent</c>'s position branch (zoneserver.ts:1464-1491), which
/// re-fans the client's RAW movement bytes through
/// <c>sendRawToAllOthersWithSpawnedCharacter</c> (zoneserver.ts:7483-7498).</item>
/// <item><b>Despawn</b> — <c>removeOutOfDistanceEntities</c> (zoneserver.ts:6208-6227), which sends
/// <c>Character.RemovePlayer</c> and drops the entity from the client's spawned set.</item>
/// </list>
///
/// <para>
/// <b>⚠️ THE NEUTRALITY GATE IS STRUCTURAL, NOT INCIDENTAL.</b> <see cref="OnPositionUpdate"/>
/// returns on its first line when the registry holds one session. That is not an optimisation —
/// it is the guarantee that a solo click test produces byte-identical traffic to the server before
/// this file existed. Every other path in here is reached only from below that line, or from a
/// session teardown that cannot happen with one player. If a future change moves work above that
/// gate, solo neutrality is gone and nothing will report it.
/// </para>
///
/// <para>
/// <b>THREADING.</b> Everything here runs under the zone <c>SoeServer</c>'s <c>_gate</c> — either
/// on the datagram path or from the 250 ms sweep, both of which hold it for their whole duration.
/// That is what makes it safe to walk <see cref="PlayerRegistry.Sessions"/> and enqueue into
/// another session's output stream without a lock. See PlayerRegistry's threading remarks; if a
/// second thread is ever given a way in, this file is one of the two that breaks silently.
/// </para>
/// </summary>
internal static class ZoneVisibility
{
    // =============================================================================================
    // Constants. Sourced from the reference where it has an answer; marked where it does not.
    // =============================================================================================

    /// <summary>
    /// How close another player must come before they are spawned, in world units.
    ///
    /// <para>
    /// <b>310, from the reference</b> — <c>Character2016.npcRenderDistance = 310</c>
    /// (entities/character.ts:355-356). That per-entity override is what actually gates a PC
    /// spawn: <c>spawnCharacters</c> tests
    /// <c>isPosInRadius(characterObj.npcRenderDistance || renderDist, ...)</c>
    /// (zoneserver.ts:6455-6459), so the config-level <c>charactersRenderDistance: 350</c>
    /// (config.yaml:7) is only the fallback for entities that set none — and a Character always
    /// sets one.
    /// </para>
    /// <para>
    /// This is deliberately the SAME number as <c>ZoneWorldStream.MaximumRenderDistance</c>, which
    /// took 310 from the reference's vehicle class for the same reason. Two independent reads of
    /// the reference landing on one value is a small piece of evidence that it is the right one.
    /// </para>
    /// <para>
    /// ⚠️ The brief for this wave proposed 200/240 as placeholders and said to prefer the
    /// reference's values if it had any. It has both, so these are the reference's.
    /// </para>
    /// </summary>
    internal const float SpawnRadius = 310f;

    /// <summary>
    /// How far a spawned player must drift before they are removed. <b>372 = 310 × 1.2</b>, from
    /// the reference's <c>DESPAWN_DISTANCE_MARGIN = 1.2</c> (zoneserver.ts:12446-12462).
    ///
    /// <para>
    /// The margin exists for a failure this server would otherwise have inherited verbatim, and
    /// the reference's own comment on it is worth carrying: with spawn and despawn at the IDENTICAL
    /// radius, an entity sitting on the boundary flaps in and out on every pass — a burst of
    /// spawn/despawn churn for a player who is standing still. A 20% band means a player must move
    /// well out of spawn range before anything is removed.
    /// </para>
    /// </summary>
    internal const float DespawnRadius = SpawnRadius * 1.2f;

    /// <summary>
    /// One <c>[VIS] forward</c> log line per this many forwarded movement packets, per mover.
    ///
    /// <para>
    /// NOT source-derived — a logging choice, and the lesson behind it is paid for. A per-packet
    /// line here is 10-20 lines a second PER PLAYER PAIR: at 20 players that is ~4,000 synchronous
    /// console writes a second, from inside the lock that serialises the entire receive path. The
    /// console would become the server's throughput limit. See <c>Soe.Log</c>, which exists because
    /// exactly that had already happened once on the transport's per-datagram lines.
    /// </para>
    /// </summary>
    private const int ForwardLogEvery = 200;

    /// <summary>
    /// PlayerUpdatePosition. A BASE opcode with no sub-id, from the client's own registration table
    /// (<c>out/registrations.json</c>: <c>cPacketIdPlayerUpdatePosition</c>, baseOpcode 121,
    /// subOpcode 0). The reference writes the same byte for its 2016 broadcast
    /// (<c>h1z1protocol.ts:110</c>, <c>buff[0] = 0x79</c>) — and note that its 2015 server writes
    /// 120/0x78 instead, which is a DIFFERENT protocol's number and must never be copied across.
    /// </summary>
    private const byte PlayerUpdatePosition = 0x79;

    /// <summary>
    /// <b>Restamp a forwarded movement packet whose rotation is missing or is a zero quaternion,
    /// instead of relaying the defect.</b> The round-4 durable fix, and the one thing in this file
    /// that protects a viewer from a MISBEHAVING SENDER rather than from a server bug.
    ///
    /// <para>
    /// <b>The defect it catches.</b> The client's movement decoder re-seeds its packet struct
    /// before every parse (<c>FUN_140373bb0</c>:20-44) and the applier copies that struct wholesale
    /// onto the entity (<c>FUN_140419810</c>:182 → <c>FUN_1417066b0</c>), so a field whose flag is
    /// CLEAR is written back as the decoder's seed — it is not "left alone". The rotation seed is
    /// <c>DAT_142af41f0</c>, a literal <c>(0,0,0,0)</c> installed by <c>XORPS XMM0,XMM0</c> at
    /// <c>0x14008aea0</c>. A zero quaternion has norm 0 and cannot be normalised. An explicit
    /// <c>(0,0,0,0)</c> in a PRESENT block is the same value by a different route, so both are
    /// caught here.
    /// </para>
    /// <para>
    /// <b>Why the server and not just the sender.</b> This server forwards a mover's payload
    /// verbatim (see <see cref="Forward"/>), which is correct and is what the reference does — but
    /// it also means one client's malformed rotation reaches every viewer that has it spawned. The
    /// senders this server can fix are the ones in this repository; the ones it cannot are every
    /// other client that will ever connect. A viewer's ability to draw its neighbours should not
    /// depend on those neighbours being well behaved, so the guard belongs on the relay.
    /// </para>
    /// <para>
    /// <b>What it costs when nothing is wrong: nothing.</b> A packet whose rotation block is
    /// present and non-zero takes the verbatim path unchanged — same array, no copy, no allocation
    /// beyond what <see cref="Broadcast"/> already did. The splice only happens for a packet that
    /// was already going to be wrong on the wire.
    /// </para>
    /// <para>
    /// <b>The off switch.</b> False restores byte-for-byte verbatim forwarding, so a click test can
    /// isolate this change to one variable. Flip it if remote players render but their facing is
    /// visibly stale.
    /// </para>
    /// </summary>
    private const bool SanitizeForwardedRotation = true;

    /// <summary>
    /// <b>Whether the sanitiser may INSERT a block the sender left out</b>, as opposed to repairing
    /// one it sent badly. <c>false</c>, and the change from <c>true</c> is the round-19 glide fix.
    ///
    /// <para>
    /// <b>The rationale it was built on has been refuted.</b> Round 3 justified insertion with "the
    /// decoder re-seeds its struct before every parse and the applier copies it wholesale, so a
    /// field whose flag is CLEAR is written back as the seed, not left alone". A closer read of
    /// <c>FUN_1417066b0</c> shows it is not a wholesale copy: it does <c>dest.flags |= src.flags</c>
    /// and then guards <b>every single field</b> behind <c>if (src.flags &amp; bit)</c>. And
    /// <c>FUN_140419810</c> bases the record it merges into on the ENTITY'S OWN current state
    /// (vtable +0x1b0, then extrapolated) for every non-<c>0x1fff</c> packet. <b>A cleared flag is
    /// therefore sticky, not reset.</b> The round-3 reasoning is true only of the <c>0x1fff</c>
    /// snapshot, where every flag is set anyway and the question cannot arise.
    /// </para>
    /// <para>
    /// <b>And the insertion actively caused the reported symptom.</b> An absent stance block was
    /// given <c>stance = 1</c> — the bare valid bit. Bit 10 is <c>State_OnGround</c>, and clearing
    /// it runs <c>FUN_140518de0</c> → <c>FUN_140535230(character, 0)</c>, which clears
    /// <c>character+0x8d1</c> bit 3 and drives the named locomotion float to 0. Bits 4 and 5 go
    /// with it, so the character is not on the ground, not falling and not jumping — a limbo state
    /// with no locomotion cycle, while its position keeps being written. That is precisely
    /// "translates but does not animate". Leaving the block out instead is correct: the client
    /// rebuilds the base record from the character's own live bytes
    /// (<c>FUN_140525770</c> reads <c>0x8d1 &gt;&gt; 3 &amp; 1</c> back), so the real posture survives.
    /// </para>
    /// <para>
    /// Repairs to blocks that ARE present — a stance sent without bit 0, an explicit
    /// <c>(0,0,0,0)</c> quaternion — are unaffected and stay on. Those are cases where the sender
    /// stated a value and the value is unusable, which is a different thing from the sender
    /// declining to state one. Set this back to <c>true</c> to restore the round-4 behaviour
    /// exactly.
    /// </para>
    /// </summary>
    private const bool RepairAbsentBlocks = false;

    /// <summary>
    /// The rotation a restamp falls back to before the sender has ever supplied a good one:
    /// <c>(0, 0, 0, 100)</c> in the wire's 1/100 fixed point, which decodes to the identity
    /// quaternion <c>(0, 0, 0, 1)</c>. The same rotation <see cref="ZonePlayers"/> writes into this
    /// player's AddLightweightPc, so a restamped packet agrees with the spawn burst rather than
    /// contradicting it. Kept beside <see cref="ZoneSession.LastGoodRotation"/>'s seed on purpose —
    /// they are the same constant and must not drift apart.
    /// </summary>
    private static readonly (int X, int Y, int Z, int W) IdentityRotation = (0, 0, 0, 100);

    /// <summary>
    /// <b>End the spawn burst with a PlayerUpdatePosition (0x79) for the spawned player.</b> THE
    /// round-2 fix for "remote players are invisible" — see <see cref="EnsureSpawned"/> for the
    /// evidence chain, and <see cref="PositionSnapshot"/> for the packet.
    ///
    /// <para>
    /// <b>This is the one-variable switch for the next click test.</b> False restores the exact
    /// burst 3ae6d0c sent (lightweight, promotion, equipment) and nothing else in this file
    /// changes, so the two runs differ by one packet. Flip it if remote players render but do
    /// something WRONG — jitter, snap, or stand in the wrong place — rather than if they stay
    /// invisible, because invisible with it on means the position snapshot was not the answer and
    /// the next lever down the list is the one to reach for.
    /// </para>
    /// <para>
    /// Solo is untouched either way: nothing in this file runs at all while the registry holds one
    /// session (the neutrality gate on the first line of <see cref="OnPositionUpdate"/>).
    /// </para>
    /// </summary>
    internal const bool SpawnPositionSnapshot = true;

    /// <summary>
    /// <b>OFF-SWITCH (round 33, r33-vehicles), DEFAULT TRUE — every spawn burst says whether
    /// that player is IN A VEHICLE.</b> False restores round 32 exactly: a viewer is told a
    /// player exists and never told they are sitting in a car, so a remote driver is drawn
    /// standing on the road while the reference's Offroader drives away underneath him.
    ///
    /// <para>
    /// <b>This is the two-player fact the project has never had a capture of, and the admin
    /// session has it 10 times out of 10.</b> Every single <c>d6 AddLightweightPc</c> in
    /// <c>packets_1119_53544.log</c> is followed, in the same burst, by exactly one mount-state
    /// packet:
    /// </para>
    /// <code>
    ///   on foot   d6 → 0f56 → da00 → 8300 x2 → 0f20 → eb00 → 7104   (lines 2673-2682,
    ///                                                             and 8 more)
    ///   seated    d6 → 0f56 → 7102 → eb00 → 0f20 → 8300 x2 → da00   (lines 2699-2708,
    ///                                                             Zovix, seat 0, isDriver 1)
    /// </code>
    /// <para>
    /// Nine of the ten are the <c>7104</c> "not mounted" clear — 24 bytes, guid then twelve
    /// zeros — and they are not dismounts: nobody dismounted. They are the state of a
    /// freshly created entity being stated. The tenth is a <c>7102</c> for the one player who was
    /// driving, and it goes out BEFORE the reference's <c>da00</c> promotion. Both shapes are already written
    /// byte-identically by <see cref="ZoneMount.MountResponse"/> /
    /// <see cref="ZoneMount.DismountResponse"/>; this server simply never called them for a
    /// VIEWER (<c>ZoneMount</c>'s own remarks have carried the rule as "not yet followed" since
    /// round 23).
    /// </para>
    /// <para>
    /// The <c>7104</c> is appended after the position snapshot rather than before the equipment,
    /// because law 3 wants at most one SetCharacterEquipment and wants it last among the DRESS
    /// packets; a mount-state clear is not a dress packet and the capture puts it at the end of
    /// the burst.
    /// </para>
    /// </summary>
    internal const bool SpawnMountState = true;

    /// <summary>
    /// <b>Send that snapshot as a FULL-STATE packet — <c>flags == 0x1fff</c>, every one of the 13
    /// blocks present.</b> THE round-3 fix. False restores d767f0d's <c>0x8e3</c> body byte for
    /// byte, so the two runs differ by one flags word and the fields it brings.
    ///
    /// <para>
    /// <b>WHY, decompiled 2026-08-16 — <c>FUN_140419810</c> line 143 is the whole argument:</b>
    /// </para>
    /// <code>
    ///   if ((short)param_3[0x22] != 0x1fff) {          // param_3+0x110 == flags
    ///       cVar6 = (**(code **)(*param_2 + 0x1b0))(param_2,local_368);   // fetch entity state
    ///       ...                                                          // movementVersion gate
    ///       if ((cVar6 == '\0') || (versionMismatch &amp;&amp; !FUN_1404debe0())) return 0;   // DISCARD
    ///       ... interpolate over (packet.sequenceTime - entity.sequenceTime) ...
    ///   }
    ///   *(char *)(plVar9 + 0xb6) = (char)param_3[0x29];   // apply, unconditionally
    /// </code>
    /// <para>
    /// A <c>0x1fff</c> packet SKIPS that entire block. It cannot be discarded by the state fetch
    /// failing, it cannot be discarded by a movementVersion mismatch, it is not interpolated over a
    /// clock delta this server does not own — and on the way out it RE-STAMPS
    /// <c>entity+0x5B0</c> from its own <c>unknown3_int8</c>, so it is also the resynchroniser for
    /// that gate. It is the only never-discarded shape the client has.
    /// </para>
    /// <para>
    /// <b>The client itself agrees, twice.</b> Its AddLightweightPc handler seeds the entity's
    /// movement state with the literal <c>0x1fff</c>
    /// (<c>FUN_1403fda80:201</c>, <c>FUN_1417061e0(..., 0x1fff, ..., movementVersion)</c>) — the
    /// spawn IS a full-state snapshot to the client. And the real 1087 client's own first movement
    /// packet in the click-3 capture is <c>flags=0x1fff sequence=238730010 56 bytes</c>
    /// (<c>out/server.log:634</c>). 0x1fff is not an exotic shape; it is what the thing on the
    /// other end of the wire sends.
    /// </para>
    /// <para>
    /// <b>And it stops the snapshot ERASING state.</b> The decoder re-seeds its struct before every
    /// packet (<c>FUN_140373bb0:20-44</c>) and the applier then copies that struct wholesale over
    /// the entity (<c>FUN_1417066b0</c>). A field whose flag is CLEAR is therefore not "left alone"
    /// — it is written back as the decoder's default. d767f0d's <c>0x8e3</c> omitted rotation
    /// (0x200), unkVector (0x100) and the 0x1000 block, so every snapshot reset the remote player's
    /// rotation quaternion and velocity to the decoder's seed. Sending all 13 blocks means the
    /// packet states every field it overwrites.
    /// </para>
    /// <para>
    /// Solo is untouched: nothing in this file runs while the registry holds one session.
    /// </para>
    /// </summary>
    internal const bool SpawnSnapshotFullState = true;

    // =============================================================================================
    // The one entry point on the hot path.
    // =============================================================================================

    /// <summary>
    /// Evaluates a moving player against every other live session, and forwards their movement.
    ///
    /// <para>
    /// Called from <c>ZonePacketHandler.HandlePositionUpdate</c> AFTER the mover's own world-stream
    /// pass, so a player is never told about people before they are told about the ground.
    /// </para>
    ///
    /// <para>
    /// <b>Returns</b> the packets destined for the MOVER (spawns and despawns of other people from
    /// the mover's point of view), which the caller appends to its reply list so they keep their
    /// place in that client's stream. Packets destined for OTHER clients are pushed straight into
    /// their output queues by <see cref="ZonePacketHandler.PushTo"/> — there is no reply list to
    /// ride, since those clients did not send anything.
    /// </para>
    ///
    /// <para>
    /// <b>O(N) per position update</b>, N = live sessions. At the reference's own scale that is
    /// ~150 players × ~15 updates/s = ~34,000 distance tests a second, which is arithmetic on two
    /// floats and is not worth indexing away yet. The reference DOES index it — a spatial hash with
    /// 300-unit cells, <c>_charSpatialMap</c> (zoneserver.ts:515) — and that is the upgrade path
    /// if this ever shows up in a profile. It is deliberately not built now: a spatial hash that is
    /// subtly wrong loses players silently, and there is no evidence yet that the flat walk costs
    /// anything.
    /// </para>
    /// </summary>
    /// <param name="mover">The session whose position update just arrived.</param>
    /// <param name="raw">
    /// The RAW channel-2 payload, exactly as the client sent it. Forwarded byte-for-byte — see
    /// <see cref="Forward"/>.
    /// </param>
    /// <param name="flags">The decoded flags field, for the reference's zero-flags gate.</param>
    public static List<byte[]> OnPositionUpdate(
        ZoneSession mover, ReadOnlySpan<byte> raw, ushort flags)
    {
        // ⚠️ THE NEUTRALITY GATE. See the class remarks. One player in the zone means there is
        // nobody to see and nobody to be seen by, and this must cost nothing and send nothing.
        if (PlayerRegistry.Count == 1)
        {
            return [];
        }

        // A player who has not reached the world cannot see and cannot be seen. The reference
        // enforces the same thing by filtering its spatial map rebuild on
        // `!c.character.isReady || c.isLoading` (zoneserver.ts:11975) — a loading player is
        // invisible in BOTH directions until ready. Ours is the world-release gate (law 5): before
        // it, entity sends are discarded by the client AND marked spawned, so a spawn burst sent
        // here would be lost forever with nothing to report it.
        if (!mover.WorldReleased)
        {
            return [];
        }

        var toMover = new List<byte[]>();

        // ⚠️ THE GRID IS UPDATED HERE, BEFORE ANYTHING READS IT. The mover's coordinates were
        // written by ZonePositionUpdate a moment ago; the index has to learn the new bucket before
        // it is asked who is nearby, or the mover would be measured against a query centred on
        // where they now are while sitting in the cell where they used to be.
        if (ZoneSpatialGrid.Enabled)
        {
            SyncGrid();
            ZoneSpatialGrid.Players.Track(mover);
        }

        // Snapshot, because a spawn or despawn below can retire a session and the registry must
        // not be mutated underneath the walk. Cheap: this is a few hundred references at worst.
        // With the grid on this is the NEARBY set plus everyone in an existing visibility
        // relationship with the mover — see CandidatesFor for why that is exactly the set the full
        // registry walk did non-trivial work for.
        IReadOnlyList<ZoneSession> others = ZoneSpatialGrid.Enabled
            ? CandidatesFor(mover)
            : (ZoneSession[])[.. PlayerRegistry.Sessions];

        for (int index = 0; index < others.Count; index++)
        {
            ZoneSession other = others[index];

            // Round 22: identity is the PLAYER, not the object. Two sessions on one character
            // id are the same person — see ZoneSelfGuard.IdentityByCharacterId.
            if (ZoneSelfGuard.IsSameCharacter(other, mover) || !other.WorldReleased)
            {
                continue;
            }

            // ROUND 25 (r25-console-oracle) — THE ONE DECLARED HOOK for /vanish. A hidden GM is
            // despawned from everybody and never re-spawned until they unhide; the mirror clause
            // covers the case where the MOVER is the hidden one. Both calls are the file's own
            // idempotent EnsureDespawned, so a pair already in the despawned state costs nothing.
            // ZoneAdminCommands.IsHidden is false for everybody unless somebody typed /vanish, and
            // constant-false when AllowVanish is off.
            bool otherHidden = ZoneAdminCommands.IsHidden(other);
            bool moverHidden = ZoneAdminCommands.IsHidden(mover);

            if (otherHidden || moverHidden)
            {
                if (otherHidden)
                {
                    toMover.AddRange(EnsureDespawned(viewer: mover, subject: other));
                }

                if (moverHidden)
                {
                    PushTo(other, EnsureDespawned(viewer: other, subject: mover));
                }

                continue;
            }

            float dx = mover.PlayerX - other.PlayerX;
            float dz = mover.PlayerZ - other.PlayerZ;
            float distanceSquared = (dx * dx) + (dz * dz);

            // 2D, on X and Z. The reference's isPosInRadius (utils.ts:707-717) ignores Y entirely
            // and compares squared distances; both are mirrored here. Ignoring Y is what stops a
            // player on a rooftop being culled from the person directly below them.
            if (distanceSquared <= SpawnRadius * SpawnRadius)
            {
                // Symmetric on purpose. Only ONE of the two is moving, so if this ran one-way a
                // stationary player would never be told about someone walking up to them — they
                // would have to twitch to see the world change. The reference gets the same
                // symmetry from a different shape: its spawnCharacters runs for EVERY client on
                // every 200 ms world tick (runClientTick, zoneserver.ts:11950), so a stationary
                // client is rescanned regardless. This server has no world tick on the entity
                // path, so the mover does both halves.
                toMover.AddRange(EnsureSpawned(viewer: mover, subject: other));
                PushTo(other, EnsureSpawned(viewer: other, subject: mover));
            }
            else if (distanceSquared > DespawnRadius * DespawnRadius)
            {
                toMover.AddRange(EnsureDespawned(viewer: mover, subject: other));
                PushTo(other, EnsureDespawned(viewer: other, subject: mover));
            }

            // Between the two radii: the hysteresis band. Deliberately nothing happens — whatever
            // state the pair is in, it is kept.
        }

        // With the grid on, the forward fan-out is driven by the REVERSE index — the exact set of
        // viewers that hold this mover in their spawned set — instead of re-walking the registry
        // and testing every session's HashSet. Same viewers, same order, no O(N) filter.
        Forward(mover, ZoneSpatialGrid.Enabled ? ViewersOf(mover) : others, raw, flags);

        return toMover;
    }

    // =============================================================================================
    // Spawn.
    // =============================================================================================

    /// <summary>
    /// Sends <paramref name="viewer"/> the spawn burst for <paramref name="subject"/>, if it has
    /// not had one. Idempotent — the spawned set is the guard.
    ///
    /// <para>
    /// <b>THE BURST, AND WHY IT IS TWO PACKETS.</b> The reference's canonical order for putting a
    /// character on another client's screen is stated in its own words at
    /// <c>managers/kotkmenumannequin.ts:826-833</c> — "AddLightweightPc -&gt;
    /// Equipment.SetCharacterEquipment -&gt; LightweightToFullPc" — and implemented that way for
    /// the <c>/decoy</c> ghost at <c>handlers/commands/commands.ts:2770-2802</c>.
    /// </para>
    /// <para>
    /// <b>UPDATED 2026-08-16 — it is THREE packets now, and the third is in the middle.</b> Wave 3
    /// sent the first two only, on the grounds that the reference pushes
    /// <c>LightweightToFullPc</c> for a normal remote PC only in reply to
    /// <c>Character.FullCharacterDataRequest</c>, which this server did not implement. It does
    /// now (<see cref="OnFullCharacterDataRequest"/>), and the promotion also rides the burst,
    /// belt-and-braces, because the click test showed the client asking for only TWO of the FIVE
    /// remote players it had been sent (out/server.log:13793,13795 against five [VIS] spawn lines
    /// at 13315-13820). A promotion that arrives only for the players who happen to be asked
    /// about is not a rendering fix.
    /// </para>
    /// <para>
    /// <b>ORDER: lightweight, promotion, THEN equipment.</b> The reference's stated order is
    /// "AddLightweightPc -&gt; Equipment.SetCharacterEquipment -&gt; LightweightToFullPc"
    /// (kotkmenumannequin.ts:826-833), i.e. the promotion LAST — and this server deliberately
    /// puts it second instead, because law 2 outranks a reference ordering. LightweightToFullPc
    /// carries <c>attachmentData</c>, so it is a visual writer, and the round-11 lesson is that the
    /// last visual writer wins. Both blocks are built from the SAME
    /// <see cref="ZoneCharacterEquipment.WriteAttachmentArray"/> over the SAME
    /// <c>session.Outfit</c>, so they cannot disagree — but if the client ever re-derives from the
    /// full packet, equipment speaking last is the safe side to be wrong on.
    /// </para>
    /// <para>
    /// <b>EQUIPMENT LAST — LAW 2.</b> The order is not cosmetic. The dress must be the last word,
    /// because anything that drives the client to re-derive a character's look after the equipment
    /// lands will hand the fallback body the final say. That is the round-11 lesson recorded at
    /// <c>ZonePacketHandler</c>'s wardrobe-close handler, and it is why this burst does not append
    /// the mannequin's 0x79 facing re-assert: that packet would speak AFTER the equipment.
    /// </para>
    /// <para>
    /// <b>UPDATED 2026-08-16 (round 2 of the invisibility hunt) — the burst now ENDS with a
    /// PlayerUpdatePosition, and the paragraph that used to sit here explaining why it did not was
    /// the bug.</b> It argued that the ghost needs one only because it never moves, while a live
    /// player emits 10-20 a second whose first is forwarded within milliseconds. That reasoning is
    /// what the click tests refuted:
    /// </para>
    /// <list type="number">
    /// <item><b>The oracle diff came back clean.</b> <c>--dump-remoteplayer</c> walks the
    ///   mannequin's AddLightweightPc against this one with the client's own deserializer
    ///   (<c>FUN_140368520</c>) as the authority: handed the same character, position and
    ///   nameplate the two writers produce 128 bytes each, 32 fields each, and differ in NOTHING
    ///   but the rotation quaternion. The three mount fields — round 2's prime suspect — are
    ///   0/0/0 in both. So the packet is not the delta, and the burst is.</item>
    /// <item><b>The client's own logs prove the entity was built.</b> The 2026-08-16 run left
    ///   <c>client/GameMessages.log</c> carrying <c>SetPendingMountInfo, rider Survivor2..6</c>
    ///   by name and a full <c>ProxiedCharacterAttachmentProcessor::ProcessNewAttachment</c> set
    ///   per bot — hat, shirt, trousers, backpack, M16A4, eyes, head, hair. Five proxied
    ///   characters existed, dressed, at the right place, and were never seen. Delivery, parsing
    ///   and dressing are all exonerated; what was missing was a reason to DRAW.</item>
    /// <item><b>The reference names the symptom in its own words.</b> The comment on why
    ///   <c>LightweightToFullPc</c> bothers to carry a position at all is
    ///   <c>// trying to fix invisible characters/vehicles until they move</c>
    ///   (entities/character.ts:2073). "Invisible until they move" IS the report.</item>
    /// <item><b>The ONE thing the render-proven path does that this one did not</b> is
    ///   <see cref="ZoneMannequin"/>'s <c>Reassert</c>: a 0x79 immediately after the spawn. That
    ///   is now the whole of this change.</item>
    /// </list>
    /// <para>
    /// <b>LAW 2 IS NOT BROKEN BY THIS, and the oracle is why.</b> The letter of law 2 says the
    /// dress speaks last, and this packet speaks after it. But 0x79 carries no attachment data —
    /// its fields are flags, sequenceTime, stance, position, orientation and tilts
    /// (<c>FUN_140373bb0</c>, decompiled) — so there is nothing in it for the client to re-derive
    /// a look from. And the mannequin has been sending exactly this ordering
    /// (AddLightweightPc, dress, 0x79) since round 17 and renders DRESSED. An ordering the oracle
    /// has been proving every session is not a risk worth inventing a fourth packet to avoid.
    /// </para>
    /// <para>
    /// <b>Why a server-sent snapshot rather than waiting for the forwarded stream.</b> The
    /// forwarded packets are the SUBJECT's own bytes and only exist once the subject moves — a
    /// player standing still emits nothing this server would relay. More importantly the forwarded
    /// stream is applied down the client's INTERPOLATION path
    /// (<c>FUN_140419810</c>: when the incoming flags are not <c>0x1fff</c> it interpolates over
    /// <c>packet.sequenceTime - entity.lastSequenceTime</c>), which is a path that has to start
    /// from somewhere. This packet is that somewhere, and it is built from state the server
    /// already has.
    /// </para>
    /// <para>
    /// ⚠️ <b>The initial FACING is still not this server's to know.</b> Bearing 0 is written for
    /// the same reason <see cref="ZonePlayers.RemotePlayer"/> writes an identity quaternion: the
    /// real orientation arrives on the very next forwarded packet. This is a POSITION snapshot,
    /// not a pose.
    /// </para>
    /// </summary>
    /// <summary>
    /// ROUND 39 (r39-npc). The spawn burst for <paramref name="subject"/> in <paramref name="viewer"/>'s
    /// world, RIGHT NOW, through the one builder every remote player goes through — so a practice
    /// target's stream-in is byte-for-byte the shape of a real player's (d6, 0f56, da00, 9501, 79).
    /// Without this the target would appear on the viewer's next PlayerUpdatePosition, which is
    /// ~22 ms on a real client and NEVER on a bot that has finished its move loop. Idempotent: a
    /// subject already in the viewer's SpawnedPlayers yields nothing. See ZonePracticeTarget.
    /// </summary>
    internal static List<byte[]> SpawnNow(ZoneSession viewer, ZoneSession subject) =>
        EnsureSpawned(viewer, subject);

    private static List<byte[]> EnsureSpawned(ZoneSession viewer, ZoneSession subject)
    {
        ulong subjectId = subject.Character.CharacterId;

        // ⚠️ ROUND 22 — a client is never told about ITSELF as a remote player. Every caller
        // already filters on ZoneSelfGuard.IsSameCharacter; this is the invariant stated where it
        // belongs, because a spawn of self is what makes a REMOVE of self reachable: the id has to
        // be in the viewer's SpawnedPlayers set before Forget or EnsureDespawned can act on it.
        if (ZoneSelfGuard.Enabled && viewer.Character.CharacterId == subjectId)
        {
            Console.WriteLine(
                $"[VIS] self-guard REFUSED to spawn {viewer.Remote}'s OWN character "
                    + $"0x{subjectId:x16} into its own world as a remote player - call site: "
                    + "ZoneVisibility.EnsureSpawned. Two sessions are holding one character id "
                    + "(a reconnect that was not retired). See ZoneSelfGuard.");

            ZoneSelfGuard.Refusals++;
            return [];
        }

        if (!viewer.SpawnedPlayers.Add(subjectId))
        {
            return [];
        }

        // Guard rather than assume: an unregistered session has transient id 0, which is the
        // reserved "no entity" value, and sending it would alias every such player onto one entity
        // in the viewer's table. Cannot happen from the call path above (registration precedes
        // dispatch) — which is exactly why it is worth saying so out loud if it ever does.
        if (subject.TransientId == 0)
        {
            Console.WriteLine(
                $"[VIS] ⚠️ refusing to spawn 0x{subjectId:x16} for {viewer.Remote} — transient id "
                    + "is 0, meaning the session never reached PlayerRegistry.Add. This is a bug "
                    + "in the registration path, not in visibility.");

            viewer.SpawnedPlayers.Remove(subjectId);
            return [];
        }

        byte[] lightweight = ZonePlayers.RemotePlayer(
            subjectId,
            subject.TransientId,
            subject.Character.Name,
            subject.PlayerX,
            subject.PlayerY,
            subject.PlayerZ,
            // ⚠️ NOT a flat 0. This is the byte the viewer's client will demand every forwarded
            // 0x79 for this player agrees with, and the subject's own client stamps whatever its
            // last ModifyMovementSpeed told it to. See ZoneSession.MovementVersion.
            subject.MovementVersion,
            // ROUND 22 — the subject's OWN gender's actor model, not the male constant for
            // everybody. Male stays 9469, the exact id this packet has always carried; only a
            // FEMALE subject changes. See GenderModels.LightweightActorModelFor.
            GenderModels.LightweightActorModelFor(subject.Character.ModelGender));

        // ⚠️ THE PACKET CLICK 7 WAS MISSING, and the reference sends it here — immediately after
        // the d6, before anything else. `0f 56 | u64 characterId LE | 07`, 11 bytes. See
        // ZoneMovement.MovementVersion for the five-sample byte evidence and
        // ZoneMovement.UseReferenceMovementVersion for the off-switch.
        //
        // It carries subject.MovementVersion, not a literal 7, so it can never contradict the
        // AddLightweightPc built one statement above it out of the same field.
        byte[]? announce = ZoneMovement.UseReferenceMovementVersion
            ? ZoneMovement.MovementVersion(subjectId, subject.MovementVersion)
            : null;

        // The promotion. Same subject, same outfit, same transient id — see FullPc for why the
        // client needs it and why it sits between the other two.
        byte[] full = FullPcFor(subject);

        // The subject's REAL outfit, addressed to the subject's own character id — the same
        // session-aware builder the local player's dress goes through, so a wardrobe change and a
        // remote view can never disagree about what someone is wearing.
        byte[] equipment = ZoneCharacterEquipment.Build(subject);

        // The position snapshot that ends the burst — see the remarks above, and
        // SpawnPositionSnapshot for the off-switch.
        byte[]? snapshot = SpawnPositionSnapshot ? PositionSnapshot(subject) : null;

        Console.WriteLine(
            $"[VIS] spawn {subject.Character.Name} (0x{subjectId:x16}, transientId="
                + $"{subject.TransientId}) for {viewer.Remote} — {lightweight.Length}B "
                + "AddLightweightPc"
                + (announce is null
                    ? " (no movement-version announce)"
                    : $" + {announce.Length}B MovementVersion(v{subject.MovementVersion})")
                + $" + {full.Length}B LightweightToFullPc + "
                + $"{equipment.Length}B SetCharacterEquipment"
                + (snapshot is null ? " (no position snapshot)" : $" + {snapshot.Length}B "
                    + "PlayerUpdatePosition")
                + $", {Distance(viewer, subject):0} units away");

        // The reverse index this server's fan-out is driven by. Added HERE, after every guard
        // that can still refuse the spawn, so "is in the viewer's spawned set" and "is in the
        // reverse index" are one fact rather than two things to keep in step.
        Link(viewer, subject);

        // The reference's order: d6, then 0f56, then the promotion, the dress and the snapshot.
        var burst = new List<byte[]>(6) { lightweight };

        if (announce is not null) { burst.Add(announce); }

        // ROUND 33 — the SEATED form goes in HERE, before the promotion, which is where the
        // captured reference server puts it (lines 2703 → 2708: 7102 then da00). See SpawnMountState.
        if (SpawnMountState && MountStateFor(subject) is { Seated: true } seated)
        {
            burst.Add(ZoneMount.MountResponse(
                subjectId, seated.VehicleGuid, (uint)seated.Seat, seated.Seat == 0));
        }

        burst.Add(full);
        burst.Add(equipment);

        if (snapshot is not null) { burst.Add(snapshot); }

        // ...and the ON-FOOT form at the END, which is where he puts THAT (line 2682, after the
        // eb00 that closes each PC's group).
        if (SpawnMountState && MountStateFor(subject) is { Seated: false })
        {
            burst.Add(ZoneMount.DismountResponse(subjectId));
        }

        return burst;
    }

    /// <summary>
    /// Is this player in a seat, and which one — the one fact <see cref="SpawnMountState"/>
    /// needs. <c>Seated</c> false is not "unknown": it is the reference implementation's <c>7104</c> case, which he
    /// sends for every PC that is not aboard something.
    /// </summary>
    private static (bool Seated, ulong VehicleGuid, int Seat) MountStateFor(ZoneSession subject)
    {
        ulong vehicleGuid = subject.MountedVehicle;

        if (vehicleGuid == 0) { return (false, 0, -1); }

        int seat = subject.MountedSeat;

        if (seat < 0
            && ZoneVehicleRegistry.TryGet(vehicleGuid, out VehicleInstance vehicle))
        {
            seat = vehicle.SeatOf(subject.Character.CharacterId);
        }

        // A session that believes it is mounted but holds no seat is a bookkeeping bug, not a
        // reason to lie to the viewer: say "on foot", which is the state the viewer's client can
        // recover from.
        return seat < 0 ? (false, 0, -1) : (true, vehicleGuid, seat);
    }

    /// <summary>
    /// <c>PlayerUpdatePosition</c> (0x79) placing a freshly spawned remote player where the server
    /// last saw them — the last packet of the spawn burst.
    ///
    /// <para>
    /// Same opcode, same transient-id varint and the same body writer as
    /// <see cref="ZoneMannequin"/>'s facing re-assert, deliberately: that writer's flag order,
    /// varint form and centimetre scale are asserted at EVERY BOOT against this server's own
    /// inbound parser (<see cref="ZoneMannequin.SelfCheck"/>), which is the reader that decodes
    /// the real client's movement stream ~20 times a second. Writing a second position packer
    /// here would be a second thing to get silently wrong.
    /// </para>
    /// <para>
    /// <b>⚠️ THE ONE FIELD THAT MUST AGREE WITH THE SPAWN, decompiled 2026-08-16.</b> The client
    /// applies a position update in <c>FUN_140419810</c>, and before it applies anything it
    /// compares the packet's third field — the <c>unknown3_int8</c> that
    /// <see cref="ZoneMannequin.WritePositionUpdate"/> writes right after <c>sequenceTime</c> —
    /// against a byte it stored on the entity at spawn time. That stored byte is
    /// AddLightweightPc's <c>movementVersion</c>: <c>FUN_1403fda80</c> does
    /// <c>entity[0xb6] = packet+0x178</c>, and <c>FUN_140419810</c> bails out returning 0 when
    /// <c>entity[0xb6] != positionUpdate+0x148</c>. Both are 0 today —
    /// <see cref="ZonePlayers"/> writes <c>movementVersion</c> 0 and the position writer writes
    /// <c>unknown3_int8</c> 0 — so they agree. If either is ever given a non-zero value on its
    /// own, EVERY movement packet for that entity is discarded in silence and the player freezes
    /// where they spawned. Change them together or not at all.
    /// </para>
    /// </summary>
    private static byte[] PositionSnapshot(ZoneSession subject)
    {
        var w = new PacketWriter(64);

        w.WriteUInt8(PlayerUpdatePosition);
        w.WriteUInt2b(subject.TransientId);

#pragma warning disable CS0162 // The 0x8e3 branch is unreachable while SpawnSnapshotFullState is
                               // true — deliberate; it is the one-flip restore of d767f0d.
        if (SpawnSnapshotFullState)
        {
            WriteFullState(
                w, subject.PlayerX, subject.PlayerY, subject.PlayerZ, bearing: 0f,
                stance: StanceOf(subject), movementVersion: subject.MovementVersion);
        }
        else
        {
            ZoneMannequin.WritePositionUpdate(
                w, subject.PlayerX, subject.PlayerY, subject.PlayerZ, bearing: 0f,
                stance: StanceOf(subject));
        }
#pragma warning restore CS0162

        return w.ToArray();
    }

    /// <summary>
    /// The <c>flags == 0x1fff</c> body: all thirteen blocks, in the CLIENT'S OWN field order.
    /// See <see cref="SpawnSnapshotFullState"/> for why this shape and not <c>0x8e3</c>.
    ///
    /// <para>
    /// <b>Deliberately NOT <see cref="ZoneMannequin.WritePositionUpdate"/>.</b> That writer's bytes
    /// are click-proven for the wardrobe ghost and are asserted at every boot; widening it to 13
    /// blocks would change the mannequin's wire bytes to fix a bug the mannequin does not have.
    /// This is a second writer on purpose, and <see cref="SelfCheck"/> round-trips it through the
    /// same inbound parser so it is held to the same standard.
    /// </para>
    /// <para>
    /// <b>⚠️ EVERY FIELD HERE IS LOAD-BEARING, because a cleared flag is not "unchanged".</b> The
    /// decoder re-seeds its struct before each packet (<c>FUN_140373bb0:20-44</c>) and the applier
    /// copies the whole struct onto the entity, so an omitted field is written back as the
    /// decoder's SEED, not left as it was. The seeds are not all harmless:
    /// </para>
    /// <list type="bullet">
    /// <item><b>rotation (0x200) seeds to <c>(0,0,0,0)</c></b> — <c>XORPS XMM0,XMM0</c> at
    ///   <c>0x14008aea0</c> installing <c>DAT_142af41f0</c>. A zero quaternion has norm 0 and
    ///   cannot be normalised. THIS IS THE ROUND-3 BUG: a remote player drawn by the spawn burst
    ///   vanished the instant the first update without 0x200 reached them. Identity is written
    ///   here as <c>(0,0,0,100)</c> — the block's scale is 1/100, so that decodes to
    ///   <c>(0,0,0,1)</c>, matching the identity quaternion
    ///   <c>ZonePlayers.RemotePlayer</c> already puts in AddLightweightPc.</item>
    /// <item><b>position (0x002) seeds to <c>(0,0,0,1)</c></b> — <c>DAT_142af41a0</c>, the
    ///   <c>XMVectorSet(0,0,0,1)</c> homogeneous-point constant. An update without a position bit
    ///   does not hold a remote player still, it teleports them to the world origin.</item>
    /// <item><b>velocity (0x020 derived), unknown12 (0x100) and the 0x1000 block all seed to
    ///   zero</b> — harmless values, but stated rather than inherited so this packet has no
    ///   dependence on what the entity was doing before it.</item>
    /// </list>
    /// <para>
    /// <b>The field ORDER is the decoder's, which is not flag-bit order</b>
    /// (<c>FUN_140373bb0</c>: 0x1, 0x2, 0x20, 0x40, 0x80, 0x4, 0x8, 0x10, 0x100, 0x200, 0x400,
    /// 0x800, 0x1000). Deriving it from the bit values instead desynchronises the tail silently.
    /// </para>
    /// </summary>
    /// <param name="rotation">
    /// The <c>0x200</c> quaternion in the wire's 1/100 fixed point. Defaults to the identity
    /// <c>(0,0,0,100)</c> — every production caller takes the default, so the bytes this writer
    /// produces on the wire are unchanged by the parameter's existence. It is here so
    /// <see cref="SelfCheck"/> can build the MALFORMED packet it needs to prove the forward
    /// sanitiser catches one, using this writer rather than a second hand-rolled one that could
    /// drift from it.
    /// </param>
    /// <param name="movementVersion">
    /// The <c>unknown3_int8</c> at +0x148. A <c>0x1fff</c> packet is the ONE shape that re-stamps
    /// <c>entity+0x5B0</c> from this byte without first passing the gate that reads it, which is
    /// what makes this writer the resynchroniser for a version change as well as the spawn
    /// snapshot. Defaulted to 0 so <see cref="SelfCheck"/>'s bytes are unchanged.
    /// </param>
    internal static void WriteFullState(
        PacketWriter w, float x, float y, float z, float bearing, uint stance,
        (int X, int Y, int Z, int W)? rotation = null, byte movementVersion = 0)
    {
        // All thirteen blocks present. This constant IS the fix — see SpawnSnapshotFullState.
        const ushort AllBlocks = 0x1fff;

        (int X, int Y, int Z, int W) quaternion = rotation ?? IdentityRotation;

        w.WriteUInt16(AllBlocks);                       // flags        — +0x110
        w.WriteUInt32(unchecked((uint)ZoneHeartbeat.ServerClockMs));  // sequenceTime — +0x114.
                                                        // THE SAME CLOCK the 0x8d Synchronization
                                                        // reply advertises, and it has to be: the
                                                        // client subtracts this from the clock it
                                                        // biased off that reply and refuses to
                                                        // draw the player if the answer is not a
                                                        // plausible latency. Value is unchanged
                                                        // (Environment.TickCount64); the name is
                                                        // the point. See ZoneHeartbeat.ServerClockMs.
        w.WriteUInt8(movementVersion);                  // unknown3_int8 / movementVersion — +0x148.
                                                        // Must match the movementVersion
                                                        // ZonePlayers writes in AddLightweightPc;
                                                        // a 0x1fff packet re-stamps entity+0x5B0
                                                        // from this byte, so the two must agree.
                                                        // It was a hardcoded 0 in BOTH places while
                                                        // ModifyMovementSpeed installed 1 — see
                                                        // ZoneSession.MovementVersion.

        w.WriteUInt2b(stance);                          // 0x001 stance
        WriteInt2b(w, x * 100f);                        // 0x002 position, hundredths
        WriteInt2b(w, y * 100f);
        WriteInt2b(w, z * 100f);
        w.WriteSingle(bearing);                         // 0x020 orientation — raw f32, not a varint
        WriteInt2b(w, 0f);                              // 0x040 frontTilt  — a spawned player is level
        WriteInt2b(w, 0f);                              // 0x080 sideTilt
        WriteInt2b(w, 0f);                              // 0x004 angleChange
        WriteInt2b(w, 0f);                              // 0x008 verticalSpeed
        WriteInt2b(w, 0f);                              // 0x010 horizontalSpeed — TENTHS, and 0 is
                                                        // 0 at any scale. Stated because this field
                                                        // is one of the three the decoder does NOT
                                                        // re-seed, so omitting it would leave
                                                        // whatever the entity was last running at.

        for (int i = 0; i < 3; i++) { WriteInt2b(w, 0f); }   // 0x100 unkVector

        // 0x200 rotation — the quaternion whose zero seed is the bug. Identity, not zero.
        WriteInt2b(w, quaternion.X);
        WriteInt2b(w, quaternion.Y);
        WriteInt2b(w, quaternion.Z);
        WriteInt2b(w, quaternion.W);

        WriteInt2b(w, 0f);                              // 0x400 direction
        WriteInt2b(w, 0f);                              // 0x800 engineRpm

        // 0x1000 — EIGHT signed varints and no trailing byte (FUN_140373bb0:160-179). The
        // reference's ninth byte is a phantom; see ZonePositionUpdate's FlagPosAndRot.
        for (int i = 0; i < 8; i++) { WriteInt2b(w, 0f); }
    }

    /// <summary>
    /// Packs a full-state snapshot AT BOOT and parses it straight back through
    /// <see cref="ZonePositionUpdate.ParseExact"/>, printing the round trip — law 10 applied to the
    /// one packet in this file that a click test would otherwise be the first thing to check it.
    ///
    /// <para>
    /// The same discipline, and the same reasoning, as <see cref="ZoneMannequin.SelfCheck"/>: the
    /// reader it is checked against is this server's INBOUND parser, the one that decodes the real
    /// client's movement stream. <b>ParseExact, not Parse</b>, because the failure this guards
    /// against leaves bytes OVER, not short — and the client drops a 0x79 whose cursor is not
    /// exactly at the end (<c>FUN_14038b610</c>'s <c>end - cursor &lt; 1</c> gate), so a writer that
    /// over- or under-fills the 0x1000 tail would be discarded in total silence on the wire.
    /// </para>
    /// </summary>
    public static void SelfCheck()
    {
        var w = new PacketWriter(64);
        w.WriteUInt8(PlayerUpdatePosition);
        w.WriteUInt2b(200000001u);
        WriteFullState(w, -32.26f, 506.40f, 280.21f, bearing: 0f, stance: 1u);

        byte[] packet = w.ToArray();

        // Skip the opcode, then the transientId varint — its length is 1 + (low two bits).
        int offset = 1;
        offset += 1 + (packet[offset] & 0x3);

        ZonePositionUpdate.Update? parsed = ZonePositionUpdate.ParseExact(packet.AsSpan(offset));

        if (parsed is not { } update)
        {
            Console.WriteLine(
                "[VIS] ⚠️ full-state snapshot self-check FAILED — the writer and this server's own "
                    + "inbound parser disagree about flag order, varint form or the 0x1000 tail. "
                    + $"{packet.Length - offset} body bytes: {Convert.ToHexString(packet)}");
            return;
        }

        Console.WriteLine(
            $"[VIS] full-state snapshot self-check: flags=0x{update.Flags:x4} "
                + $"stance={update.Stance} pos=({update.X:0.00}, {update.Y:0.00}, {update.Z:0.00}) "
                + $"orientation={update.Orientation:0.0000} — {packet.Length} bytes, "
                + "consumed exactly");

        SanitizerSelfCheck();
        MovementVersionSelfCheck();
        ZoneSpatialGrid.SelfCheck();
    }

    /// <summary>
    /// Proves at every boot that the FIVE writers of a player's movementVersion agree —
    /// <c>ModifyMovementSpeed</c>, which installs it on the client;
    /// <see cref="ZonePlayers.RemotePlayer"/>, which declares it to every viewer;
    /// <see cref="WriteFullState"/>, which re-asserts it;
    /// <see cref="ZoneMovement.MovementVersion"/>, the <c>0f 56</c> that announces it outright;
    /// and <see cref="StampMovementVersion"/>, which writes it onto every forwarded <c>0x79</c>.
    ///
    /// <para>
    /// <b>Why a boot check and not a click test: the bot rig cannot reach this path at all.</b>
    /// <c>MovementSpeedFix</c> is gated on <c>WorldTransferSent</c>, and a bot never performs a
    /// world transfer — the N=5 run above produces zero <c>[SPEEDFIX]</c> lines, so every bot stays
    /// on version 0 and the disagreement this guards against can only ever appear in front of a
    /// real client. A regression here would therefore pass the whole automated suite in silence,
    /// which is precisely the situation law 10 exists for.
    /// </para>
    /// <para>
    /// The check reads the byte back out of the REAL packets rather than comparing constants, so it
    /// also catches a layout change that moves the field.
    /// </para>
    /// </summary>
    private static void MovementVersionSelfCheck()
    {
        const ulong CharacterId = 0xf3021b3a10d46e8cUL;
        const uint TransientId = 200000001u;

        // ModifyMovementSpeed: [0x11][0x20][0x00][f32 speed][u8 movementVersion].
        byte[] speedFix = ZoneMovement.ModifyMovementSpeed(ZoneMovement.SpeedMultiplier);
        byte installed = speedFix[^1];

        var problems = new List<string>();

        if (installed != ZoneMovement.SpeedFixMovementVersion)
        {
            problems.Add(
                $"ModifyMovementSpeed's last byte is {installed}, not "
                    + $"{ZoneMovement.SpeedFixMovementVersion} — the packet layout moved");
        }

        // A session must START on the same value, or the version changes mid-session and every
        // viewer spawned before the change holds a stale one.
        if (ZoneMovement.InitialMovementVersion != installed)
        {
            problems.Add(
                $"a fresh session starts on {ZoneMovement.InitialMovementVersion} but the speed "
                    + $"fix moves it to {installed} — viewers spawned in between hold the old one");
        }

        // AddLightweightPc. Located by DIFFERENCE rather than by searching for the value: build the
        // same packet twice with two versions and the movementVersion field is the one index that
        // moved. That catches the field being dropped (no differing index), written twice
        // (several), or relocated by a layout change (still found, still checked) — none of which a
        // scan for a byte that also occurs in model ids and guids would notice.
        byte other = (byte)(installed ^ 0xff);
        byte[] lightweight = ZonePlayers.RemotePlayer(
            CharacterId, TransientId, "Survivor", -32.26f, 506.40f, 280.21f, installed);
        byte[] control = ZonePlayers.RemotePlayer(
            CharacterId, TransientId, "Survivor", -32.26f, 506.40f, 280.21f, other);

        var differing = new List<int>();

        if (lightweight.Length != control.Length)
        {
            problems.Add(
                $"AddLightweightPc changes LENGTH with the version ({lightweight.Length} vs "
                    + $"{control.Length}) — movementVersion is not a fixed-width field any more");
        }
        else
        {
            for (int i = 0; i < lightweight.Length; i++)
            {
                if (lightweight[i] != control[i]) { differing.Add(i); }
            }

            if (differing.Count != 1)
            {
                problems.Add(
                    $"AddLightweightPc has {differing.Count} version-dependent byte(s), expected "
                        + "exactly 1");
            }
            else if (lightweight[differing[0]] != installed)
            {
                problems.Add(
                    $"AddLightweightPc's version byte reads {lightweight[differing[0]]}, not "
                        + $"{installed}");
            }
        }

        // The full-state snapshot's body: u16 flags, u32 sequenceTime, then the byte.
        var w = new PacketWriter(64);
        WriteFullState(
            w, -32.26f, 506.40f, 280.21f, bearing: 0f, stance: 1u, rotation: null,
            movementVersion: installed);
        byte announced = w.ToArray()[6];

        if (announced != installed)
        {
            problems.Add($"the full-state snapshot announces {announced}, not {installed}");
        }

        // The 0f56 announce: 11 bytes, `0f 56 | u64 characterId LE | u8 version`. Checked field by
        // field against the capture's shape, because this packet has never been on a wire from
        // this server and a click test is a slow way to discover a transposed guid.
        byte[] zeroFiveSix = ZoneMovement.MovementVersion(CharacterId, installed);

        if (zeroFiveSix.Length != 11 || zeroFiveSix[0] != 0x0f || zeroFiveSix[1] != 0x56
            || BitConverter.ToUInt64(zeroFiveSix.AsSpan(2, sizeof(ulong))) != CharacterId
            || zeroFiveSix[^1] != installed)
        {
            problems.Add(
                $"the 0f56 announce is wrong: {Convert.ToHexString(zeroFiveSix).ToLowerInvariant()}"
                    + " — expected 0f56 + the characterId little-endian + the version, 11 bytes");
        }

        // The forward re-stamp. THE writer that click 7 was missing: run a body carrying the 1087
        // client's own 0x05 through it and prove the byte a viewer receives is the announced one.
        var bodyWriter = new PacketWriter(64);
        WriteFullState(
            bodyWriter, -32.26f, 506.40f, 280.21f, bearing: 0f, stance: 1u, rotation: null,
            movementVersion: ClientStampedMovementVersion);

        byte[] body = bodyWriter.ToArray();
        byte[]? stamped = StampMovementVersion(body, installed);
        string forwarded;

#pragma warning disable CS0162 // Unreachable while the off-switch is up — deliberate.
        if (!ZoneMovement.UseReferenceMovementVersion)
        {
            forwarded = $"OFF — forwards keep the sender's v{ClientStampedMovementVersion}";
        }
        else if (stamped is null)
#pragma warning restore CS0162
        {
            problems.Add(
                $"a forwarded body stamped v{ClientStampedMovementVersion} by the sender was NOT "
                    + $"re-stamped to v{installed} — this is exactly the click-7 failure");
            forwarded = "not re-stamped";
        }
        else if (stamped.Length != body.Length || stamped[MovementVersionOffset] != installed)
        {
            problems.Add(
                $"the forward re-stamp produced {stamped.Length} bytes with v"
                    + $"{stamped[MovementVersionOffset]} at +{MovementVersionOffset}, expected "
                    + $"{body.Length} bytes with v{installed}");
            forwarded = "wrong";
        }
        else
        {
            forwarded = $"sender's v{ClientStampedMovementVersion} -> v{installed}, length "
                + "unchanged";
        }

        Console.WriteLine(
            (problems.Count == 0
                ? "[VIS] movement-version self-check: "
                : "[VIS] ⚠️ movement-version self-check FAILED: ")
                + $"ModifyMovementSpeed installs {installed}, a fresh session starts on "
                + $"{ZoneMovement.InitialMovementVersion}, AddLightweightPc declares it at "
                + $"+{(differing.Count == 1 ? differing[0] : -1)}, the full-state snapshot "
                + $"announces {announced}, 0f56 is "
                + $"{Convert.ToHexString(zeroFiveSix).ToLowerInvariant()}, forwards {forwarded} — "
                + "these must agree or every forwarded movement packet for that player is "
                + "discarded by FUN_140419810's gate, in silence."
                + (problems.Count == 0 ? string.Empty : "  PROBLEMS: " + string.Join("; ", problems)));
    }

    /// <summary>
    /// <b>What the 1087 client itself writes into <c>unknown3_int8</c>: 5.</b> Every channel-2
    /// sample in the reference capture's client-to-server stream
    /// (<c>out/zonedecode_clean/position_1119_c2s.txt</c>), at every flags shape. Used by
    /// <see cref="MovementVersionSelfCheck"/> to exercise the re-stamp with the byte a real
    /// client will actually send, rather than with a value chosen to make the test pass.
    /// </summary>
    private const byte ClientStampedMovementVersion = 5;

    /// <summary>
    /// Proves at every boot that the forward sanitiser (a) leaves a clean packet alone, (b) repairs
    /// an explicit zero quaternion, and (c) repairs an ABSENT rotation block by inserting one and
    /// setting the flag — and that in both repair cases the result still parses <b>exactly</b>.
    ///
    /// <para>
    /// <b>ParseExact is the whole point of (c).</b> Inserting a block moves every byte after it and
    /// changes the flags word; get either wrong and the packet is one the client discards in total
    /// silence (<c>FUN_14038b610</c>'s <c>end - cursor &lt; 1</c> gate), which on the wire is
    /// indistinguishable from the bug this code exists to fix. A splice is exactly the kind of
    /// change that looks obviously right and is off by one, so it is checked rather than reasoned
    /// about.
    /// </para>
    /// </summary>
    private static void SanitizerSelfCheck()
    {
        const uint TransientId = 200000001u;
        var results = new List<string>();
        bool ok = true;

        // (a) A clean packet — identity rotation, which is non-zero in w — must be forwarded
        // verbatim, and must be REMEMBERED as this sender's last good rotation.
        (int X, int Y, int Z, int W) lastGood = (0, 0, 0, 100);
        byte[] clean = FullStatePacket(TransientId, IdentityRotation);

        if (Restamp(Body(clean), ref lastGood) is not null)
        {
            ok = false;
            results.Add("⚠️ a CLEAN packet was rewritten (it must take the verbatim path)");
        }
        else
        {
            results.Add($"clean → verbatim, remembered ({lastGood.X},{lastGood.Y},{lastGood.Z},{lastGood.W})");
        }

        // A distinctive non-identity rotation, so the restamps below prove they used the REMEMBERED
        // value rather than falling back to identity and coincidentally looking right.
        (int X, int Y, int Z, int W) facing = (0, 71, 0, 71);
        Restamp(Body(FullStatePacket(TransientId, facing)), ref lastGood);

        // (b) An explicit (0,0,0,0) must be repaired, in place, to the remembered facing.
        ok &= CheckRepair("zero quaternion", FullStatePacket(TransientId, (0, 0, 0, 0)), facing,
            ref lastGood, results);

        // (c) An ABSENT rotation block must now be LEFT ALONE. Round 4 inserted one here on the
        // strength of a re-seed that a closer read of FUN_1417066b0 shows does not happen — the
        // merge is flag-gated, so an omitted field keeps its previous value. See RepairAbsentBlocks.
        ok &= CheckLeftAlone("absent 0x200 block", MinimalPacket(TransientId), ref lastGood, results);

        // (d) THE GATE. A stance without bit 0x01 makes the client's MotionRecord::IsValid return
        // 0, and FUN_1404e25b0 then applies nothing whatsoever — the packet is not merged, it is
        // dropped. This case is the reason the sanitiser exists in the shape it does.
        byte[] noValidBit = FullStatePacket(TransientId, facing, stance: 0x400u); // OnGround, no bit 0
        byte[]? gated = Restamp(Body(noValidBit), ref lastGood);

        if (gated is null || ZonePositionUpdate.ParseExact(gated) is null)
        {
            ok = false;
            results.Add("⚠️ stance without bit 0x01 → NOT repaired (the client would discard it)");
        }
        else if (!ZonePositionUpdate.TryLocateStance(gated, out _, out _, out _, out uint repaired)
            || (repaired & 1) == 0)
        {
            ok = false;
            results.Add($"⚠️ stance without bit 0x01 → repaired to {repaired}, still invalid");
        }
        else
        {
            results.Add($"stance 0x400 → {repaired} (0x{repaired:x}), {gated.Length}B, parses exactly");
        }

        // (e) THE GLIDE CASE, and the reason this check was rewritten. A packet with NO stance block
        // must be forwarded verbatim. Inserting `stance = 1` here is what cleared State_OnGround
        // (bit 10) on every remote player and left them translating with no locomotion cycle — see
        // RepairAbsentBlocks for the chain from that bit to the animation float.
        ok &= CheckLeftAlone(
            "absent stance block", MinimalPacket(TransientId, withStance: false), ref lastGood,
            results);

        Console.WriteLine(
            (ok ? "[VIS] forward-sanitiser self-check: " : "[VIS] ⚠️ forward-sanitiser self-check FAILED: ")
                + string.Join("; ", results));
    }

    /// <summary>
    /// One <see cref="SanitizerSelfCheck"/> case that must be forwarded UNTOUCHED — the sender left
    /// a block out, and leaving it out is the correct relay. Asserts the sanitiser returns null (the
    /// verbatim path) rather than a rewritten packet.
    /// </summary>
    private static bool CheckLeftAlone(
        string name,
        byte[] packet,
        ref (int X, int Y, int Z, int W) lastGood,
        List<string> results)
    {
        if (Restamp(Body(packet), ref lastGood) is byte[] rewritten)
        {
            results.Add(
                $"⚠️ {name} → REWRITTEN to {rewritten.Length}B; an omitted block is sticky on the "
                    + "client and must be relayed as sent");
            return false;
        }

        results.Add($"{name} → verbatim (not invented)");
        return true;
    }

    /// <summary>One <see cref="SanitizerSelfCheck"/> repair case: restamp, then re-read.</summary>
    private static bool CheckRepair(
        string name,
        byte[] packet,
        (int X, int Y, int Z, int W) expected,
        ref (int X, int Y, int Z, int W) lastGood,
        List<string> results)
    {
        byte[]? fixedUp = Restamp(Body(packet), ref lastGood);

        if (fixedUp is null)
        {
            results.Add($"⚠️ {name} → NOT repaired");
            return false;
        }

        if (ZonePositionUpdate.ParseExact(fixedUp) is null)
        {
            results.Add($"⚠️ {name} → repaired into a packet the parser rejects "
                + $"({fixedUp.Length}B: {Convert.ToHexString(fixedUp)})");
            return false;
        }

        if (!ZonePositionUpdate.TryLocateRotation(
                fixedUp, out bool present, out _, out _,
                out int qx, out int qy, out int qz, out int qw)
            || !present
            || (qx, qy, qz, qw) != expected)
        {
            results.Add($"⚠️ {name} → repaired to ({qx},{qy},{qz},{qw}), expected "
                + $"({expected.X},{expected.Y},{expected.Z},{expected.W})");
            return false;
        }

        results.Add($"{name} → ({qx},{qy},{qz},{qw}), {fixedUp.Length}B, parses exactly");
        return true;
    }

    /// <summary>A whole 0x79 with the given rotation, for the self-checks.</summary>
    private static byte[] FullStatePacket(
        uint transientId, (int X, int Y, int Z, int W) rotation, uint stance = 1u)
    {
        var w = new PacketWriter(64);
        w.WriteUInt8(PlayerUpdatePosition);
        w.WriteUInt2b(transientId);
        WriteFullState(w, -32.26f, 506.40f, 280.21f, bearing: 0f, stance: stance, rotation);
        return w.ToArray();
    }

    /// <summary>
    /// A 0x79 carrying stance + position + orientation + horizontalSpeed and NOTHING ELSE —
    /// <c>flags = 0x033</c>, the shape whose missing 0x200 the round-3 decompile proved is applied
    /// as a zero quaternion. The sanitiser's absent-block case, built by hand because no writer in
    /// this server emits this shape any more, which is precisely why it is the case worth testing.
    /// </summary>
    /// <param name="withStance">
    /// False drops the <c>0x001</c> block entirely, giving <c>flags = 0x032</c>. That is the
    /// sanitiser's hardest case: the stance is both ABSENT and the field the client gates on, so
    /// the repair has to insert a varint at the very front of the optional-field region — offset 7,
    /// where every following byte moves — as well as set the flag bit.
    /// </param>
    private static byte[] MinimalPacket(uint transientId, bool withStance = true)
    {
        var w = new PacketWriter(32);
        w.WriteUInt8(PlayerUpdatePosition);
        w.WriteUInt2b(transientId);

        w.WriteUInt16((ushort)(withStance ? 0x033 : 0x032));     // stance|position|hSpeed|orientation
        w.WriteUInt32(unchecked((uint)Environment.TickCount64));
        w.WriteUInt8(0);

        if (withStance)
        {
            w.WriteUInt2b(1u);                                   // 0x001 stance
        }

        WriteInt2b(w, -32.26f * 100f);                           // 0x002 position
        WriteInt2b(w, 506.40f * 100f);
        WriteInt2b(w, 280.21f * 100f);
        w.WriteSingle(0f);                                       // 0x020 orientation
        WriteInt2b(w, 0f);                                       // 0x010 horizontalSpeed

        return w.ToArray();
    }

    /// <summary>
    /// Strips the opcode and the transient-id varint, leaving the channel-2 payload the sanitiser
    /// and the parser both take. The varint's length is 1 + its low two bits.
    /// </summary>
    private static ReadOnlySpan<byte> Body(byte[] packet)
    {
        int offset = 1;
        offset += 1 + (packet[offset] & 0x3);
        return packet.AsSpan(offset);
    }

    /// <summary>
    /// int2b: bit 0 is the SIGN, bits 1-2 are the extra-byte count, the magnitude is everything
    /// above. The inverse of <see cref="ZonePositionUpdate"/>'s reader, and a copy of
    /// <see cref="ZoneMannequin"/>'s private writer rather than a widening of it — see
    /// <see cref="WriteFullState"/> for why that file's bytes are not this file's to change.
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

    // =============================================================================================
    // Promotion — Character.FullCharacterDataRequest and its reply.
    // =============================================================================================

    /// <summary>
    /// Answers the client's <c>Character.FullCharacterDataRequest</c> (<c>0f 45</c>) for a remote
    /// player, with <c>LightweightToFullPc</c> and <c>Character.WeaponStance</c>.
    ///
    /// <para>
    /// <b>PORTED FROM</b> <c>ZoneServer2016.CharacterFullCharacterDataRequest</c>
    /// (zonepackethandlers.ts:2462-2500), which looks the id up in the entity table and delegates
    /// to <c>Character2016.OnFullCharacterDataRequest</c> (entities/character.ts:2058-2119). The
    /// two packets below are that handler's first and third sends, in its order. Its second — a
    /// <c>Update.SwitchFireMode</c> per loadout weapon — iterates a remote-weapon list this server
    /// does not build and correctly emits nothing; its fourth and fifth are a character-state
    /// update and a 7.5 s footwear-audio timer, neither of which this server has.
    /// </para>
    ///
    /// <para>
    /// <b>LAW 2, and why no equipment packet is appended here.</b> This reply speaks AFTER the
    /// burst's SetCharacterEquipment, and LightweightToFullPc carries <c>attachmentData</c>, so on
    /// a strict reading the dress no longer has the last word. It is left that way deliberately:
    /// both blocks come from <see cref="ZoneCharacterEquipment.WriteAttachmentArray"/> over the
    /// same live <c>session.Outfit</c>, so the only thing this can re-derive to is what is already
    /// on screen — and if the outfit changed in between, the fresher answer is the one that should
    /// win. The reference does not re-dress here either (entities/character.ts:2058-2119).
    /// Re-sending 656 B of equipment per request to satisfy the letter of the law would cost more
    /// than it protects. If a promoted player is ever seen reverting to a stale outfit, appending
    /// <c>ZoneCharacterEquipment.Build(subject)</c> to this list is the one-line answer.
    /// </para>
    /// <para>
    /// <b>⚠️ THE SPAWNED-SET CHECK IS THE NEUTRALITY GATE, and it is not defensive coding.</b>
    /// The lookup deliberately runs over <paramref name="viewer"/>'s OWN spawned set rather than
    /// the registry, so the ONLY ids this method will ever answer are ids this server told this
    /// client about. Two consequences, both wanted:
    /// </para>
    /// <list type="bullet">
    /// <item><b>Solo is byte-identical.</b> A single client with no remote players has an empty
    /// spawned set, so every inbound request falls through to the debug line and nothing is sent.
    /// That matters concretely, not theoretically: a solo client ALREADY sends this packet — for
    /// the menu mannequin, <c>0f 45 01 00 00 00 00 00 00 80</c> at out/server.log:1399. That
    /// request went unanswered before this commit and still does.</item>
    /// <item><b>The mannequin path is untouched.</b> The ghost is packet smoke with no session and
    /// no registry entry (ZoneMannequin's class remarks), it is never in anyone's spawned set, and
    /// it renders without a promotion — which is the evidence that the promotion is not what makes
    /// a character DRAW. It is what gives it the full form the client asked for. Answering the
    /// ghost's request would put a second, contradictory pose and outfit on a decoration three
    /// rounds of facing calibration were spent on.</item>
    /// </list>
    /// </summary>
    /// <param name="viewer">The session that sent the request.</param>
    /// <param name="characterId">The u64 the request carried.</param>
    public static List<byte[]> OnFullCharacterDataRequest(ZoneSession viewer, ulong characterId)
    {
        if (!viewer.SpawnedPlayers.Contains(characterId))
        {
            // Debug level on purpose: the mannequin makes this fire on every solo login, and a
            // normal-level line here would change what a solo click test prints.
            Log.Debug(
                $"[VIS] {viewer.Remote} asked for full character data on 0x{characterId:x16}, "
                    + "which is not a remote player it has been spawned — ignored");
            return [];
        }

        ZoneSession? subject = PlayerRegistry.PlayingCharacter(characterId, except: viewer);

        if (subject is null)
        {
            // In the spawned set but gone from the registry: the subject disconnected between the
            // spawn and the request. Nothing to promote, and the despawn is already on its way.
            Log.Debug(
                $"[VIS] {viewer.Remote} asked for full character data on 0x{characterId:x16}, "
                    + "which has left the zone — ignored");
            return [];
        }

        Console.WriteLine(
            $"[VIS] full-data request from {viewer.Remote} for {subject.Character.Name} "
                + $"(0x{characterId:x16}, transientId={subject.TransientId}) — promoting");

        return [FullPcFor(subject), ZoneFullEntity.WeaponStance(characterId, StanceOf(subject))];
    }

    /// <summary>
    /// <c>LightweightToFullPc</c> for a live session — the one place the packet is built, so the
    /// burst and the request reply can never describe the same player differently.
    /// </summary>
    private static byte[] FullPcFor(ZoneSession subject) =>
        ZoneFullEntity.FullPc(
            subject.TransientId,
            subject.Character.HeadActor,
            subject.Character.HairModel,
            subject.Outfit,
            subject.PlayerX,
            subject.PlayerY,
            subject.PlayerZ,
            StanceOf(subject),
            subject.Character.ModelGender);

    /// <summary>
    /// The subject's last reported posture, or standing if none has arrived yet. Same fallback and
    /// same reason as <see cref="ZoneMannequin"/>'s: the reference's earlier version inherited
    /// <c>undefined</c> here and packed it as a flagged NaN.
    /// </summary>
    private static uint StanceOf(ZoneSession subject) =>
        subject.LastStance is { } stance ? (uint)stance : ZoneMannequin.StandingStance;

    // =============================================================================================
    // Despawn.
    // =============================================================================================

    /// <summary>
    /// Removes <paramref name="subject"/> from <paramref name="viewer"/>'s world, if it was there.
    ///
    /// <para>
    /// <c>Character.RemovePlayer</c> via <see cref="ZoneInteraction.Remove"/> — the SAME writer the
    /// world stream despawns entities with, and it is reused rather than rewritten because its two
    /// header bytes were paid for. That packet carried a third byte until 2026-08-15, which made
    /// the client read the guid one byte early, fail the lookup and drop it in silence: nothing
    /// this server had ever asked to be removed was removed. Read
    /// <see cref="ZoneInteraction.Remove"/>'s remarks before touching the layout.
    /// </para>
    /// </summary>
    private static List<byte[]> EnsureDespawned(ZoneSession viewer, ZoneSession subject)
    {
        ulong subjectId = subject.Character.CharacterId;

        if (!viewer.SpawnedPlayers.Remove(subjectId))
        {
            return [];
        }

        Unlink(viewer, subject);

        Console.WriteLine(
            $"[VIS] despawn {subject.Character.Name} (0x{subjectId:x16}) for {viewer.Remote} — "
                + $"{Distance(viewer, subject):0} units away, past {DespawnRadius:0}");

        // Round 22: through the guard. A viewer can never be sent a remove for its own
        // character, whatever computed the pair.
        return ZoneSelfGuard.RemoveFor(viewer, subjectId, "ZoneVisibility.EnsureDespawned") is
            { } remove ? [remove] : [];
    }

    /// <summary>
    /// Takes a departing session out of everybody else's world. Called when a session is retired —
    /// disconnect, idle reap, or a reconnect claiming the same character.
    ///
    /// <para>
    /// Wired into <c>ZonePacketHandler.Forget</c>, which is the zone's end of
    /// <c>SoeServer.SessionRetired</c>. That hook already existed for the leak it was written to
    /// fix (a crashed client's ZoneSession living for the life of the process); this makes it
    /// also the point at which other people stop seeing a ghost standing where the player logged
    /// off.
    /// </para>
    /// <para>
    /// It clears the departing session's OWN spawned set too. That set is about to be discarded
    /// with the session in the normal case, but not in the reconnect case — see
    /// <see cref="RetireDuplicate"/> — and a stale entry there is the silent failure described on
    /// <c>ZoneSession.SpawnedPlayers</c>.
    /// </para>
    /// </summary>
    public static void Forget(ZoneSession gone)
    {
        ulong goneId = gone.Character.CharacterId;
        int told = 0;

        foreach (ZoneSession viewer in PlayerRegistry.Sessions)
        {
            // ⚠️ ROUND 22 — IsSameCharacter, NOT ReferenceEquals. A reconnect retires the OLD
            // session while the NEW one holds the same character id; with reference equality
            // the new session is "another viewer" and this line would send it a
            // Character.RemovePlayer naming its OWN character. See ZoneSelfGuard.
            if (ZoneSelfGuard.IsSameCharacter(viewer, gone)
                || !viewer.SpawnedPlayers.Remove(goneId))
            {
                continue;
            }

            Unlink(viewer, gone);

            if (ZoneSelfGuard.RemoveFor(viewer, goneId, "ZoneVisibility.Forget") is not { } remove)
            {
                continue;
            }

            PushTo(viewer, [remove]);
            told++;
        }

        gone.SpawnedPlayers.Clear();
        Unregister(gone);

        if (told > 0)
        {
            Console.WriteLine(
                $"[VIS] despawn {gone.Character.Name} (0x{goneId:x16}) from {told} viewer(s) — "
                    + "session gone");
        }
    }

    /// <summary>
    /// <b>Same character id on two sockets: treat the newcomer as a reconnect and retire the old
    /// session.</b>
    ///
    /// <para>
    /// This case is reachable and was previously silent. <c>PlayerRegistry</c> is keyed by
    /// ENDPOINT, and <c>CharacterRoster</c> mints identity per LOGIN ENDPOINT — so a client that
    /// reconnects from a new source port, or two clients that manage to claim the same id, produce
    /// two live sessions pointing at one <c>PlayerCharacter</c>. With nobody able to see anybody
    /// that was merely untidy. Now it is not: both sessions would be spawned into other people's
    /// worlds under the SAME character id, and the viewer's spawned set is keyed on exactly that —
    /// so the two players become one entity, and whichever moved last wins. Nothing would report
    /// it.
    /// </para>
    /// <para>
    /// <b>Policy: the NEW session wins.</b> A player whose client crashed and relaunched must be
    /// able to get back in; refusing the new session would lock them out until the 120 s idle
    /// reaper noticed, and the reaper is exactly what cannot be relied on here (the old socket may
    /// still be receiving). The reference does the same thing from the other end — its login path
    /// treats a second claim on a live character as a takeover.
    /// </para>
    /// <para>
    /// Called from the gateway LoginRequest, right after the session adopts its claimed character,
    /// which is the first and only moment the server knows who a socket is.
    /// </para>
    /// </summary>
    public static void RetireDuplicate(ZoneSession claiming)
    {
        ulong id = claiming.Character.CharacterId;

        if (PlayerRegistry.PlayingCharacter(id, except: claiming) is not { } stale)
        {
            return;
        }

        // ONE line, at normal level. This is a real event about identity and it must be greppable
        // after the fact, but it is also once per reconnect — not a rate to worry about.
        Console.WriteLine(
            $"[VIS] reconnect: character 0x{id:x16} \"{stale.Character.Name}\" claimed by "
                + $"{claiming.Remote} while {stale.Remote} still held it — retiring the old "
                + "session (new session wins; see ZoneVisibility.RetireDuplicate)");

        Forget(stale);
        PlayerRegistry.Remove(stale.Remote);
    }

    // =============================================================================================
    // Movement version.
    // =============================================================================================

    /// <summary>
    /// <b>OFF-SWITCH 3 of 3 for this wave.</b> False restores the pre-wave behaviour exactly: a flat
    /// <c>movementVersion 0</c> in every AddLightweightPc and every position snapshot, no re-assert
    /// when a player's version changes, and remote players that freeze the moment their own client
    /// receives its speed fix. Flip it to prove that this — and not the eager flush — is what made
    /// remote players update.
    /// </summary>
    internal const bool PublishMovementVersion = true;

    /// <summary>
    /// <b>A player's movementVersion just changed; re-synchronise every viewer's copy of them.</b>
    ///
    /// <para>
    /// Called from the one place that changes it — the <c>ModifyMovementSpeed</c> send. Viewers who
    /// already have this player spawned were told the OLD version in their AddLightweightPc, and
    /// the client's gate (<c>FUN_140419810</c>) will discard every subsequent position update for
    /// them in silence. This packet is what fixes that without a despawn/respawn cycle.
    /// </para>
    /// <para>
    /// <b>Why a <c>0x1fff</c> snapshot is the right instrument, and the only one.</b> That shape
    /// skips the gate entirely — <c>FUN_140419810</c> line 143 tests <c>flags != 0x1fff</c> before
    /// it fetches entity state or compares versions at all — and then re-stamps
    /// <c>entity+0x5B0</c> from its own <c>unknown3_int8</c> on the way out. So it is the one
    /// packet that can carry the NEW version past a gate still holding the OLD one. A fresh
    /// AddLightweightPc could not: the client already has the entity, and re-spawning a player
    /// somebody is looking at would be visible.
    /// </para>
    /// <para>
    /// Costs one 48-byte packet per viewer, once per player per session. Neutrality-gated like
    /// everything else here.
    /// </para>
    /// </summary>
    public static void OnMovementVersionChanged(ZoneSession subject)
    {
#pragma warning disable CS0162 // Unreachable while the off-switch is true — deliberate.
        if (!PublishMovementVersion)
        {
            return;
        }
#pragma warning restore CS0162

        if (PlayerRegistry.Count == 1)
        {
            return;
        }

        ulong subjectId = subject.Character.CharacterId;
        byte[]? snapshot = null;
        int told = 0;

        foreach (ZoneSession viewer in PlayerRegistry.Sessions)
        {
            if (ZoneSelfGuard.IsSameCharacter(viewer, subject)
                || !viewer.SpawnedPlayers.Contains(subjectId))
            {
                continue;
            }

            snapshot ??= PositionSnapshot(subject);

            // The evidenced packet leads and the 0x1fff snapshot backs it up. They say the same
            // thing by two different mechanisms — 0f56 tells the client the version outright,
            // the snapshot re-stamps entity+0x5B0 past a gate that may still hold the old one —
            // so if either alone is enough, this is still correct.
            byte[]? announce = ZoneMovement.UseReferenceMovementVersion
                ? ZoneMovement.MovementVersion(subjectId, subject.MovementVersion)
                : null;

            PushTo(viewer, announce is null ? [snapshot] : [announce, snapshot]);
            told++;
        }

        if (told > 0)
        {
            Console.WriteLine(
                $"[VIS] movement version {subject.Character.Name} (0x{subjectId:x16}) -> "
                    + $"{subject.MovementVersion}, re-asserted to {told} viewer(s) with a "
                    + $"{snapshot!.Length}B full-state snapshot — without this their clients "
                    + "discard every further movement packet from this player.");
        }
    }

    /// <summary>
    /// <b>Answers the client's <c>0f 57 RequestMovementVersion</c> about another player.</b>
    ///
    /// <para>
    /// Round 6 logged this question loudly and refused to answer it, on the grounds that the reply
    /// layout was unevidenced and a guess would be an analogy — the correct call at the time. The
    /// capture supplies the layout (<see cref="ZoneMovement.MovementVersion"/>), so the refusal is
    /// over.
    /// </para>
    /// <para>
    /// <b>An unknown character is still answered, with the reference's constant.</b> The asking
    /// client has an entity it is desynchronised about; a silence leaves it desynchronised, and
    /// <see cref="ZoneMovement.ReferenceMovementVersion"/> is what the reference says about every
    /// character in the capture whether this server has a session for it or not. The fallback is
    /// logged, because a request about a character the registry does not hold is worth knowing.
    /// </para>
    /// </summary>
    public static List<byte[]> OnRequestMovementVersion(ZoneSession asker, ulong about)
    {
#pragma warning disable CS0162 // Unreachable while the off-switch is up — deliberate.
        if (!ZoneMovement.UseReferenceMovementVersion)
        {
            return [];
        }
#pragma warning restore CS0162

        byte version = ZoneMovement.ReferenceMovementVersion;
        string subject = "not in the registry — answering with the reference constant";

        foreach (ZoneSession session in PlayerRegistry.Sessions)
        {
            if (session.Character.CharacterId == about)
            {
                version = session.MovementVersion;
                subject = $"\"{session.Character.Name}\"";
                break;
            }
        }

        byte[] answer = ZoneMovement.MovementVersion(about, version);

#pragma warning disable CS0162 // Unreachable while the off-switch is up - deliberate.
        if (!MovementVersionBroadcast)
        {
            Console.WriteLine(
                $"[VIS] RequestMovementVersion from {asker.Remote} about 0x{about:x16} "
                    + $"({subject}) — answered v{version}, {answer.Length}B 0f56.");

            return [answer];
        }
#pragma warning restore CS0162

        // ROUND 33 — he answers with the WHOLE ROSTER, the asker included. See
        // MovementVersionBroadcast.
        List<byte[]> answers = [];
        HashSet<ulong> said = [];

        void Say(ulong characterId, byte v)
        {
            if (said.Add(characterId)) { answers.Add(ZoneMovement.MovementVersion(characterId, v)); }
        }

        // The asked-about guid first, so a request about somebody this server has no session for
        // is still answered the way round 32 answered it.
        Say(about, version);

        foreach (ZoneSession session in PlayerRegistry.Sessions)
        {
            if (asker.SpawnedEntities.Contains(session.Character.CharacterId)
                || ReferenceEquals(session, asker))
            {
                Say(session.Character.CharacterId, session.MovementVersion);
            }
        }

        Console.WriteLine(
            $"[VIS] RequestMovementVersion from {asker.Remote} about 0x{about:x16} ({subject}) "
                + $"— answered v{version} AND re-announced every spawned player incl. the "
                + $"asker's own guid: {answers.Count} x 0f56.");

        return answers;
    }

    /// <summary>
    /// <b>OFF-SWITCH (round 33, r33-vehicles), DEFAULT TRUE — a <c>0f57</c> is answered with a
    /// <c>0f56</c> for EVERY spawned player including the asker's own character.</b> False
    /// restores round 32: one <c>0f56</c>, for the guid that was asked about.
    ///
    /// <para>
    /// <b>16 requests, 16 identical answers, and the self-row is the interesting one.</b> All
    /// sixteen <c>0f57</c> in <c>movementversion_1119_53544_c2s.txt</c> name ONE player
    /// (SilverGlade, whose relayed <c>0x79</c>s carry version 05 in 632/632 packets while the
    /// server had announced 07 for him). Each is answered ~32 ms later by nine — later ten
    /// — <c>0f56 &lt;guid&gt; 07</c>, and one of them is
    /// <c>0f56 4c0d4b23321b488f 07</c>: the ASKER'S OWN characterId
    /// (<c>packets_1119_53544.log:3813-3822</c>, and the same shape 15 more times).
    /// </para>
    /// <para>
    /// <b>And the client acts on the self-row, visibly.</b> The local player's own channel-2
    /// stream carries version 05 until +13.955, <b>00</b> from +14.0, and <b>07</b> from line 3826
    /// at +18.447 — <b>17 ms after line 3818 told it 07 about itself</b>. Nothing else about
    /// that player changed in between. That is the mechanism the captured reference server uses INSTEAD of
    /// re-stamping the version byte on forwarded packets, which he never does (SilverGlade's 05
    /// is relayed verbatim, 632 times).
    /// </para>
    /// <para>
    /// This server does both from now on: the broadcast here, and
    /// <see cref="StampMovementVersion"/> as before. They cannot contradict each other — both
    /// speak <c>ZoneSession.MovementVersion</c> — and dropping the restamp is a separate
    /// change with its own risk, recorded in the report as an open question rather than smuggled
    /// in here.
    /// </para>
    /// </summary>
    internal const bool MovementVersionBroadcast = true;

    // =============================================================================================
    // Re-dress.
    // =============================================================================================

    /// <summary>
    /// <b>OFF-SWITCH 2 of 3 for this wave.</b> False restores the pre-wave behaviour: a viewer keeps
    /// whatever outfit the subject was wearing at SPAWN time, for as long as they can see them.
    /// </summary>
    internal const bool RedressViewersOnOutfitChange = true;

    /// <summary>
    /// <b>Tells everybody who can see this player that they changed clothes.</b>
    ///
    /// <para>
    /// <b>The gap this closes.</b> A viewer is dressed exactly once, in
    /// <see cref="EnsureSpawned"/>'s burst, from <c>session.Outfit</c> as it stood at that instant.
    /// Every later re-dress in this server — the wardrobe-close resync, its 750 ms heal, the world
    /// transfer — built <c>ZoneCharacterEquipment.Build(session)</c> and sent it to the SESSION and
    /// nobody else. So a wardrobe change was, to every other player in the zone, invisible forever:
    /// they went on seeing the outfit from the moment they first laid eyes on you.
    /// </para>
    /// <para>
    /// <b>Cheap, because it is rare and it is not on the movement path.</b> This fires on a wardrobe
    /// close, not on a position update — a handful of times per session against ~15 movement packets
    /// a second. One 656-byte packet per viewer who has the subject spawned, and viewers who cannot
    /// see them are skipped by the same spawned-set test the forward path uses. With one player in
    /// the zone the loop has nobody to visit and nothing is sent.
    /// </para>
    /// <para>
    /// <b>LAW 2 holds by construction.</b> This sends exactly one packet, SetCharacterEquipment, and
    /// it is therefore trivially the last visual writer for the viewers that receive it. It is built
    /// from the same <see cref="ZoneCharacterEquipment.Build(ZoneSession)"/> over the same live
    /// <c>session.Outfit</c> as the subject's own copy, so the two can never disagree about what
    /// somebody is wearing.
    /// </para>
    /// </summary>
    /// <param name="subject">The player whose outfit just changed.</param>
    /// <param name="reason">What changed it, for the log line.</param>
    public static void Redress(ZoneSession subject, string reason)
    {
#pragma warning disable CS0162 // Unreachable while the off-switch is true — deliberate, see above.
        if (!RedressViewersOnOutfitChange)
        {
            return;
        }
#pragma warning restore CS0162

        // The neutrality gate, the same one and for the same reason as OnPositionUpdate's: with one
        // session in the registry there is nobody to tell, and a solo click test must not gain a
        // single byte or a single log line from this file existing.
        if (PlayerRegistry.Count == 1)
        {
            return;
        }

        ulong subjectId = subject.Character.CharacterId;
        byte[]? equipment = null;
        int told = 0;

        foreach (ZoneSession viewer in PlayerRegistry.Sessions)
        {
            if (ZoneSelfGuard.IsSameCharacter(viewer, subject)
                || !viewer.SpawnedPlayers.Contains(subjectId))
            {
                continue;
            }

            // Built once for all viewers, and only if there is at least one — the packet is
            // addressed to the SUBJECT's character id, not the viewer's, so one array serves
            // everybody. Same reasoning as Forward's shared broadcast.
            equipment ??= ZoneCharacterEquipment.Build(subject);
            PushTo(viewer, [equipment]);
            told++;
        }

        if (told > 0)
        {
            Console.WriteLine(
                $"[VIS] re-dress {subject.Character.Name} (0x{subjectId:x16}) for {told} viewer(s) "
                    + $"— {equipment!.Length}B SetCharacterEquipment, because {reason}");
        }
    }

    // =============================================================================================
    // Forward.
    // =============================================================================================

    /// <summary>
    /// Re-fans one movement packet to everybody who has this player spawned.
    ///
    /// <para>
    /// <b>THE PAYLOAD IS THE CLIENT'S OWN BYTES, UNTOUCHED.</b> The reference builds the broadcast
    /// in <c>H1z1Protocol.createPositionBroadcast2016</c> (h1z1protocol.ts:104-116) and it does
    /// exactly three things:
    /// </para>
    /// <code>
    ///   buff[0] = 0x79;                       // opcode
    ///   transientIdPacked.copy(buff, 1);      // the SENDER's server-side transient id
    ///   rawData.copy(buff, 1 + tid.length);   // the client's payload, verbatim
    /// </code>
    /// <para>
    /// There is no re-encode and no server position authority on this path: flags, sequenceTime,
    /// stance, position, orientation, tilts, speeds and rotation all pass through as sent. This
    /// server does the same, which also means a field this server's parser does not understand is
    /// still relayed correctly — the forwarding is not limited by the decoder.
    /// </para>
    ///
    /// <para>
    /// <b>NO THROTTLING, because the reference has none.</b> Its position branch re-fans every
    /// qualifying inbound packet immediately, on the reliable channel
    /// (zoneserver.ts:1464-1491 → sendRawToAllOthersWithSpawnedCharacter, zoneserver.ts:7483-7498).
    /// Its only ingress rate limit is a 100/s cap on a set of HEAVY packets
    /// (zoneserver.ts:1404-1445) from which position updates are explicitly excluded.
    /// </para>
    /// <para>
    /// <b>The rate this produces.</b> The 1087 client sends ~10-20 position updates a second. Each
    /// is forwarded once per viewer, so a player with V viewers costs ~10-20×V outbound packets a
    /// second, and a crowd of N mutually-visible players is O(N²): at N=20 that is ~20 × 19 × 15 ≈
    /// 5,700 packets a second across the whole server, each ~40-60 bytes. That is the number to
    /// watch, and it is the reason the log line below counts rather than narrates.
    /// </para>
    /// </summary>
    private static void Forward(
        ZoneSession mover,
        IReadOnlyList<ZoneSession> others,
        ReadOnlySpan<byte> raw,
        ushort flags)
    {
        // The reference's own gate: `if (!packet.data.flags) return;` (zoneserver.ts:1465) — and
        // note that its return exits the whole event, so a zero-flags packet reaches neither the
        // broadcast NOR the position handler. A packet with no flags set carries no fields at all;
        // relaying it would be pure overhead.
        if (flags == 0)
        {
            return;
        }

        ulong moverId = mover.Character.CharacterId;

        // Census the SHAPE of what arrived, before anything is repaired — the point is what the
        // CLIENT sent, not what this server decided to relay. See MovementShapeCensus for the two
        // questions it answers: whether a real client's missing rotations are absent blocks or
        // explicit zeros, and whether a walking client tells anybody its speed.
        {
            bool present = ZonePositionUpdate.TryLocateRotation(
                raw, out bool rotationPresent, out _, out _,
                out int rx, out int ry, out int rz, out int rw);

            mover.MovementShapes.Add(
                flags,
                present && rotationPresent,
                present && rotationPresent && (rx | ry | rz | rw) == 0);
        }

        // The one place a forwarded payload is allowed to differ from what arrived, and it differs
        // only when relaying it unchanged would put an unnormalisable rotation on every viewer's
        // copy of this player. Returns null — the overwhelmingly common case — when the packet is
        // already clean, and then `raw` is used exactly as before.
        byte[]? restamped = SanitizedRotation(mover, raw);
        ReadOnlySpan<byte> payload = restamped is null ? raw : restamped;

        // ⚠️ THE SECOND place a forwarded payload differs from what arrived, added 2026-08-20, and
        // the one that makes the announced version mean anything at all. See
        // StampMovementVersion — the mover's client stamps 5, every viewer was told 7, and the
        // gate compares exactly those two bytes.
        byte[]? versioned = StampMovementVersion(payload, mover.MovementVersion);

        if (versioned is not null)
        {
            payload = versioned;
            mover.MovementVersionStamps++;
        }

        // Built ONCE for all viewers. The payload is identical for everybody — the transient id in
        // it is the MOVER's, not the viewer's — so building per viewer would be N copies of one
        // array. (The SOE layer copies on enqueue, so sharing the reference is safe.)
        byte[]? broadcast = null;
        int sent = 0;

        for (int index = 0; index < others.Count; index++)
        {
            ZoneSession viewer = others[index];

            if (ZoneSelfGuard.IsSameCharacter(viewer, mover)
                || !viewer.SpawnedPlayers.Contains(moverId))
            {
                continue;
            }

            broadcast ??= Broadcast(mover.TransientId, payload);
            PushTo(viewer, [broadcast]);
            sent++;
        }

        if (sent == 0)
        {
            return;
        }

        mover.ForwardedUpdates += sent;

        // One line per ForwardLogEvery forwards, per mover — see that constant for why this is not
        // per packet. It is a COUNT line, not an event line: it exists to answer "is movement
        // actually reaching other people, and at what rate", which is the one question a click
        // test with two clients needs and cannot get from the spawn lines alone.
        if (mover.ForwardedUpdates >= mover.NextForwardLogAt)
        {
            mover.NextForwardLogAt = mover.ForwardedUpdates + ForwardLogEvery;

            Console.WriteLine(
                $"[VIS] forward-count {mover.Character.Name} ({mover.Remote}): "
                    + $"{mover.ForwardedUpdates} movement packet(s) relayed, {sent} viewer(s) on "
                    + "the last one"
                    + (mover.RotationRestamps == 0
                        ? ", rotation clean"
                        : $", ⚠️ {mover.RotationRestamps} rotation restamp(s) — this sender is "
                            + "shipping zero quaternions")
                    // NOT a warning either way, and the reading is inverted from the line above
                    // it: a real client stamps 5 and is corrected to 7 on every packet, a bot
                    // already writes 7 and is left alone. See ZoneSession.MovementVersionStamps.
                    + $", movementVersion v{mover.MovementVersion} "
                    + (mover.MovementVersionStamps == 0
                        ? "as sent"
                        : $"stamped on {mover.MovementVersionStamps}"));

            // The shape census on its own line: it is the evidence for WHY the count above is what
            // it is, and it is too long to hang off the end of that sentence.
            Console.WriteLine(
                $"[VIS] movement shapes {mover.Character.Name} ({mover.Remote}): "
                    + mover.MovementShapes.Summary());
        }
    }

    /// <summary>
    /// <b>The byte offset of <c>unknown3_int8</c> / <c>movementVersion</c> in a channel-2 position
    /// body.</b> <c>u16 flags</c>, <c>u32 sequenceTime</c>, then this — none of the three is
    /// flag-gated, so the offset is fixed at 6 whatever the packet's shape.
    ///
    /// <para>
    /// Read off both sides of the capture rather than assumed: every c2s sample in
    /// <c>position_1119_c2s.txt</c> has <c>05</c> at index 6 at flags 0x1fff, 0x01ff, 0x01fe,
    /// 0x0200 and 0x0001 alike, and the s2c forward in <c>channeldata_1119_s2c.txt</c> has
    /// <c>07</c> there. It is also exactly where <c>ZonePositionUpdate.Parse</c>'s third
    /// <c>TryRead</c> lands and where <see cref="WriteFullState"/>'s third write goes.
    /// </para>
    /// </summary>
    private const int MovementVersionOffset = 2 + 4;

    /// <summary>
    /// Returns a copy of <paramref name="payload"/> with the mover's ANNOUNCED movementVersion
    /// written over whatever the mover's client stamped, or <b>null</b> when the two already agree
    /// and the packet should be forwarded verbatim.
    ///
    /// <para>
    /// <b>⚠️ THIS IS THE ROUND-18 FREEZE, and click 7 is the proof that nothing else was.</b> The
    /// client's gate (<c>FUN_140419810</c>) compares a forwarded 0x79's <c>unknown3_int8</c>
    /// against the byte it stored from that entity's AddLightweightPc, and discards the whole
    /// packet, in silence, when they differ. Round 6 made this server's three WRITERS agree on 1
    /// and click 7 still froze — because the bytes actually reaching a viewer were never written
    /// by this server at all. <see cref="Forward"/> relays the mover's own payload, and the 1087
    /// client stamps <c>05</c> on it. Announced 1, delivered 5: every packet discarded, 33
    /// <c>0f 57</c> complaints, exactly as before.
    /// </para>
    /// <para>
    /// <b>The reference overwrites it, byte-proven.</b> In one capture, from one client build,
    /// the client's own outbound stream carries <c>05</c> and the server's forwards of another
    /// player's movement carry <c>07</c> — the value it announced in <c>0f 56</c>. The mover's
    /// byte is not relayed; it is replaced. See <see cref="ZoneMovement.ReferenceMovementVersion"/>
    /// for the hex on both sides.
    /// </para>
    /// <para>
    /// <b>A one-byte overwrite, not a splice.</b> The field is fixed-width at a fixed offset
    /// (<see cref="MovementVersionOffset"/>), so nothing moves, the length is unchanged and the
    /// packet needs no re-parse — unlike the rotation repair above, which inserts. A payload too
    /// short to hold the field is forwarded untouched: this server does not understand it, and
    /// writing into a packet whose layout is unknown is guessing. <see cref="Forward"/>'s promise
    /// that the payload is the mover's own bytes now has exactly two exceptions, and both are
    /// stated here and in the sanitiser.
    /// </para>
    /// </summary>
    /// <param name="version">
    /// The mover's announced version. Taken as a parameter rather than read off a session for the
    /// same reason <see cref="Restamp"/> takes its <c>lastGood</c> tuple: it lets
    /// <see cref="SelfCheck"/> exercise the real wire code at boot without a socket, so the rule
    /// being tested is the rule that runs.
    /// </param>
    private static byte[]? StampMovementVersion(ReadOnlySpan<byte> payload, byte version)
    {
#pragma warning disable CS0162 // Unreachable while the off-switch is up — deliberate, and the same
                               // one-flip shape as SpawnSnapshotFullState.
        if (!ZoneMovement.UseReferenceMovementVersion)
        {
            return null;
        }
#pragma warning restore CS0162

        if (payload.Length <= MovementVersionOffset
            || payload[MovementVersionOffset] == version)
        {
            return null;
        }

        byte[] copy = payload.ToArray();
        copy[MovementVersionOffset] = version;

        return copy;
    }

    /// <summary>
    /// Returns a copy of <paramref name="raw"/> with a valid rotation quaternion spliced in, or
    /// <b>null</b> when the packet is already fine and should be forwarded verbatim.
    /// See <see cref="SanitizeForwardedRotation"/> for why this exists and what it costs.
    ///
    /// <para>
    /// <b>A SPLICE, not a re-encode.</b> Everything before the rotation block and everything after
    /// it is copied byte for byte, including fields this server's parser reads into <c>out _</c>
    /// and fields it does not model at all. Only the four rotation varints are rewritten. That
    /// keeps <see cref="Forward"/>'s central promise — the payload is the mover's own bytes —
    /// true of every field except the one that was going to break the viewer.
    /// </para>
    /// <para>
    /// <b>The absent case inserts a block AND sets the flag bit.</b> A cleared <c>0x200</c> is not
    /// "no opinion about rotation"; the decoder's seed makes it an assertion of <c>(0,0,0,0)</c>.
    /// So the fix is the same fix, plus two bytes at offset 0 gaining <c>0x200</c> — and the
    /// insertion point is the offset the block would have occupied, which
    /// <see cref="ZonePositionUpdate.TryLocateRotation"/> reports for exactly this reason.
    /// </para>
    /// <para>
    /// <b>A packet this server cannot parse is forwarded untouched.</b> Not silently ignored as a
    /// judgement about its contents — the opposite: an unparseable payload is one whose layout this
    /// server does not understand, and rewriting bytes inside it would be guessing. Verbatim is the
    /// honest answer, and it is also what this method did before it existed.
    /// </para>
    /// </summary>
    private static byte[]? SanitizedRotation(ZoneSession mover, ReadOnlySpan<byte> raw)
    {
#pragma warning disable CS0162 // Unreachable while SanitizeForwardedRotation is true — deliberate,
                               // and the same one-flip off-switch shape as SpawnSnapshotFullState.
        if (!SanitizeForwardedRotation)
        {
            return null;
        }
#pragma warning restore CS0162

        (int X, int Y, int Z, int W) good = mover.LastGoodRotation;
        byte[]? result = Restamp(raw, ref good);

        mover.LastGoodRotation = good;

        if (result is not null)
        {
            mover.RotationRestamps++;
        }

        return result;
    }

    /// <summary>
    /// The whole of <see cref="SanitizedRotation"/>'s decision, with the session reduced to one
    /// in/out tuple — so <see cref="SelfCheck"/> can exercise it at boot without a live session,
    /// and so the rule being tested is the same code the wire runs rather than a copy of it.
    ///
    /// <para>
    /// <paramref name="lastGood"/> is updated to whatever this packet said when the packet was
    /// clean, and left alone when it was not. Returns null for "forward verbatim".
    /// </para>
    /// </summary>
    private static byte[]? Restamp(ReadOnlySpan<byte> raw, ref (int X, int Y, int Z, int W) lastGood)
    {
        // Stance first, because it is the gate: a packet that fails MotionRecord::IsValid is
        // discarded whole, so repairing its rotation would be repairing a packet the client is
        // about to throw away. Each repair is a splice over the result of the last — allocating
        // twice on a doubly-broken packet, which is a packet that was going to be worthless.
        byte[]? repaired = RestampStance(raw);
        ReadOnlySpan<byte> next = repaired is null ? raw : repaired;

        return RestampRotation(next, ref lastGood) ?? repaired;
    }

    /// <summary>
    /// Sets stance bit <c>0x01</c> on a forwarded packet that cleared it, or returns null when the
    /// packet is already valid. <b>This is the guard that matters</b> — see
    /// <see cref="ZonePositionUpdate.TryLocateStance"/> for the decompiled gate it protects, and
    /// note that the client discards such a packet ENTIRELY rather than partially: position,
    /// rotation, speed and posture all go with it.
    ///
    /// <para>
    /// The repair is the smallest one that can work: bit 0 is a validity flag, not a posture
    /// (it is set on ~98.5% of real samples), so ORing it in changes no posture the sender meant
    /// to express. An ABSENT stance block is given the bare valid bit and nothing else, because
    /// inventing a posture for a client that stated none would be a guess — and a guess that is
    /// wrong is still infinitely better than a packet the viewer drops on the floor.
    /// </para>
    /// </summary>
    private static byte[]? RestampStance(ReadOnlySpan<byte> raw)
    {
        const uint ValidBit = 0x1;

        if (!ZonePositionUpdate.TryLocateStance(
                raw, out bool present, out int start, out int length, out uint stance))
        {
            return null;
        }

        if (present && (stance & ValidBit) != 0)
        {
            return null;
        }

        // An ABSENT stance is the sender declining to restate its posture, and inserting one is how
        // this server was clearing State_OnGround on every remote player. See RepairAbsentBlocks.
        if (!present && !RepairAbsentBlocks)
        {
            return null;
        }

        var w = new PacketWriter(raw.Length + 8);

        if (present)
        {
            w.WriteBytes(raw[..start]);
        }
        else
        {
            ushort flags = (ushort)(raw[0] | (raw[1] << 8) | ZonePositionUpdate.StanceFlag);
            w.WriteUInt16(flags);
            w.WriteBytes(raw[2..start]);
        }

        w.WriteUInt2b(stance | ValidBit);
        w.WriteBytes(raw[(start + length)..]);

        return w.ToArray();
    }

    /// <inheritdoc cref="Restamp"/>
    private static byte[]? RestampRotation(
        ReadOnlySpan<byte> raw, ref (int X, int Y, int Z, int W) lastGood)
    {
        if (!ZonePositionUpdate.TryLocateRotation(
                raw, out bool present, out int start, out int length,
                out int qx, out int qy, out int qz, out int qw))
        {
            return null;
        }

        if (present && (qx != 0 || qy != 0 || qz != 0 || qw != 0))
        {
            // The sender is behaving. Remember what it said, so that if it ever stops behaving the
            // restamp below has this player's real facing to fall back on rather than identity.
            lastGood = (qx, qy, qz, qw);
            return null;
        }

        // Same argument as the stance above: an absent 0x200 block is sticky on the client, not
        // reset, so inserting one overwrites a rotation the sender was content to leave standing.
        // See RepairAbsentBlocks.
        if (!present && !RepairAbsentBlocks)
        {
            return null;
        }

        (int X, int Y, int Z, int W) good = lastGood;

        // Defence in depth: lastGood is seeded to identity and only ever assigned a non-zero
        // quaternion above, so this cannot fire today. It is here because "the fallback is itself
        // invalid" is the one way this method could hand a viewer the very value it exists to
        // prevent, and that failure would look exactly like the bug being fixed.
        if (good is { X: 0, Y: 0, Z: 0, W: 0 })
        {
            good = IdentityRotation;
        }

        var w = new PacketWriter(raw.Length + 8);

        if (present)
        {
            w.WriteBytes(raw[..start]);
        }
        else
        {
            // The flags field is the first two bytes; give it the 0x200 the sender omitted, then
            // copy the rest of the prefix unchanged.
            ushort flags = (ushort)(raw[0] | (raw[1] << 8) | ZonePositionUpdate.RotationFlag);
            w.WriteUInt16(flags);
            w.WriteBytes(raw[2..start]);
        }

        WriteInt2b(w, good.X);
        WriteInt2b(w, good.Y);
        WriteInt2b(w, good.Z);
        WriteInt2b(w, good.W);

        w.WriteBytes(raw[(start + length)..]);

        return w.ToArray();
    }

    /// <summary>
    /// <c>[0x79][transientId as a 2-bit-length varint][the client's raw payload]</c>.
    /// Byte-for-byte the reference's <c>createPositionBroadcast2016</c> — see
    /// <see cref="Forward"/> for the citation and for what is deliberately NOT rewritten.
    /// </summary>
    private static byte[] Broadcast(uint transientId, ReadOnlySpan<byte> raw)
    {
        // Sized for the worst case: opcode + a 4-byte varint + the payload. The writer grows on
        // demand anyway; this just avoids the growth.
        var w = new PacketWriter(raw.Length + 8);

        w.WriteUInt8(PlayerUpdatePosition);
        w.WriteUInt2b(transientId);
        w.WriteBytes(raw);

        return w.ToArray();
    }

    // =============================================================================================
    // The visibility graph and the spatial index. (Round 21 — the O(N)-scan replacement.)
    // =============================================================================================

    /// <summary>
    /// viewer → the sessions that viewer currently has spawned. A live mirror of every
    /// <c>ZoneSession.SpawnedPlayers</c>, holding SESSION references rather than character ids so
    /// that the despawn sweep does not need a character-id → session lookup on the hot path.
    /// </summary>
    private static readonly Dictionary<ZoneSession, HashSet<ZoneSession>> Seen = [];

    /// <summary>
    /// subject → the viewers that currently have that subject spawned. <b>This is the movement
    /// fan-out set</b>: the exact answer to "who must be told that this player moved", which
    /// round 18 recomputed by walking every session in the zone and probing its
    /// <c>SpawnedPlayers</c> HashSet — O(N) per position update, ~2,250 times a second at 150
    /// players, to produce a set that changes only on spawn and despawn.
    /// </summary>
    private static readonly Dictionary<ZoneSession, HashSet<ZoneSession>> SeenBy = [];

    /// <summary>Reused across calls. Never handed to anything that outlives one
    /// <see cref="OnPositionUpdate"/> — see the ordering remarks on
    /// <see cref="CandidatesFor"/>.</summary>
    private static readonly List<ZoneSession> Candidates = [];

    /// <summary>Dedupe for <see cref="CandidatesFor"/>; reused.</summary>
    private static readonly HashSet<ZoneSession> CandidateSet = [];

    /// <summary>Reused snapshot of <see cref="SeenBy"/> for one forward fan-out.</summary>
    private static readonly List<ZoneSession> Viewers = [];

    /// <summary>Empty, shared, and never mutated — the answer for a session nobody sees.</summary>
    private static readonly HashSet<ZoneSession> NoSessions = [];

    /// <summary>
    /// How many position updates may pass between wholesale reconciliations of the grid against
    /// the registry.
    ///
    /// <para>
    /// The grid is normally kept exact by two events — <see cref="OnPositionUpdate"/> re-tracks
    /// the mover, and a population change forces a rebuild — and neither can miss a player who
    /// arrives, leaves, or walks. What they CAN miss is a position written by something that is
    /// not a position update: a teleport, an admin move, a match-flow drop that repositions
    /// everybody at once. A stale bucket cannot corrupt a distance (positions are read live) but
    /// it can hide a player from a query, so this is the belt to that pair of braces. At 150
    /// players it costs 150 dictionary writes every ~1,024 updates — under a tenth of one
    /// update's worth of work, amortised.
    /// </para>
    /// </summary>
    private const int GridResyncEvery = 1024;

    private static int _gridUpdates;

    /// <summary>
    /// Keeps the index's population in step with the registry's, and rebuilds it outright on a
    /// schedule. Cheap on the common path: one integer compare and one increment.
    /// </summary>
    private static void SyncGrid()
    {
        bool population = ZoneSpatialGrid.Players.Count != PlayerRegistry.Count;

        if (!population && ++_gridUpdates < GridResyncEvery)
        {
            return;
        }

        _gridUpdates = 0;
        ZoneSpatialGrid.Players.Clear();

        foreach (ZoneSession session in PlayerRegistry.Sessions)
        {
            ZoneSpatialGrid.Players.Track(session);
        }
    }

    /// <summary>Records that <paramref name="viewer"/> now has <paramref name="subject"/>
    /// spawned.</summary>
    private static void Link(ZoneSession viewer, ZoneSession subject)
    {
        if (!Seen.TryGetValue(viewer, out HashSet<ZoneSession>? subjects))
        {
            subjects = [];
            Seen[viewer] = subjects;
        }

        subjects.Add(subject);

        if (!SeenBy.TryGetValue(subject, out HashSet<ZoneSession>? viewers))
        {
            viewers = [];
            SeenBy[subject] = viewers;
        }

        viewers.Add(viewer);
    }

    /// <summary>The inverse of <see cref="Link"/>.</summary>
    private static void Unlink(ZoneSession viewer, ZoneSession subject)
    {
        if (Seen.TryGetValue(viewer, out HashSet<ZoneSession>? subjects))
        {
            subjects.Remove(subject);
        }

        if (SeenBy.TryGetValue(subject, out HashSet<ZoneSession>? viewers))
        {
            viewers.Remove(viewer);
        }
    }

    /// <summary>
    /// Takes a departed session out of the graph and the index entirely. Called from
    /// <see cref="Forget"/>, which is the ONE place a session leaves the zone — so this cannot
    /// drift the way a second removal path would.
    /// </summary>
    private static void Unregister(ZoneSession gone)
    {
        if (Seen.Remove(gone, out HashSet<ZoneSession>? subjects))
        {
            foreach (ZoneSession subject in subjects)
            {
                if (SeenBy.TryGetValue(subject, out HashSet<ZoneSession>? viewers))
                {
                    viewers.Remove(gone);
                }
            }
        }

        if (SeenBy.Remove(gone, out HashSet<ZoneSession>? watchers))
        {
            foreach (ZoneSession viewer in watchers)
            {
                if (Seen.TryGetValue(viewer, out HashSet<ZoneSession>? held))
                {
                    held.Remove(gone);
                }
            }
        }

        ZoneSpatialGrid.Players.Remove(gone);
    }

    /// <summary>
    /// The set <see cref="OnPositionUpdate"/> walks when the grid is on, and the reason the swap
    /// is <b>byte-neutral</b>.
    ///
    /// <para>
    /// <b>What the old walk did with each session, and why skipping most of them changes
    /// nothing.</b> Round 18 looped over EVERY session in the registry and put each in one of
    /// three buckets: inside the spawn radius (spawn, both ways), outside the despawn radius
    /// (despawn, both ways), or in between (do nothing). A despawn is a no-op unless the pair is
    /// already spawned — <see cref="EnsureDespawned"/>'s first statement is a <c>Remove</c> that
    /// returns an empty list when there was nothing to remove. So the only sessions the old walk
    /// did any WORK for are: those within the despawn radius (the grid query), and those already
    /// in a visibility relationship with the mover in either direction (<see cref="Seen"/> and
    /// <see cref="SeenBy"/>). Everything else was a distance test whose entire outcome was a
    /// function call that returned an empty list. This returns exactly the union of those three.
    /// </para>
    /// <para>
    /// <b>ORDER, which is the part that actually decides byte-neutrality.</b> A single position
    /// update can spawn several players into the mover's world at once, and those bursts are
    /// concatenated into ONE reply in walk order — so a different walk order would be a different
    /// byte stream on that client's socket, and the N=2/N=5 [VIS] fingerprints would move. The
    /// old order was <c>Dictionary&lt;IPEndPoint, ZoneSession&gt;.Values</c> enumeration order,
    /// which for a table that has only ever been added to IS insertion order. This sorts by
    /// <c>TransientId</c>, and transient ids are minted <c>++_nextTransientId</c> inside
    /// <c>PlayerRegistry.Add</c> — the same order, from the same event, monotonic and never
    /// recycled. The two can only diverge once a session has been REMOVED and the dictionary's
    /// free list has reordered its buckets, and at that point what differs is the order of two
    /// independent spawn bursts inside one datagram flush: no packet's contents change, and no
    /// dump covers it. (The solo dumps never reach this code at all — the neutrality gate at the
    /// top of <see cref="OnPositionUpdate"/> returns before it.)
    /// </para>
    /// <para>
    /// ⚠️ Returns a REUSED list. Valid until the next call. The one caller consumes it before
    /// returning; anything else must copy.
    /// </para>
    /// </summary>
    private static List<ZoneSession> CandidatesFor(ZoneSession mover)
    {
        Candidates.Clear();
        CandidateSet.Clear();

        // Nearby, by the wider of the two radii: everything the spawn test could want plus
        // everything in the hysteresis band. Anything the grid does NOT return is beyond the
        // despawn radius, and for those the only meaningful outcome is a despawn — which the two
        // link sets below enumerate exactly.
        ZoneSpatialGrid.Players.Query(mover.PlayerX, mover.PlayerZ, DespawnRadius, Candidates);

        foreach (ZoneSession nearby in Candidates)
        {
            CandidateSet.Add(nearby);
        }

        AddLinked(Seen, mover);
        AddLinked(SeenBy, mover);

        // See the ordering paragraph above. Comparison by transient id, which is the registry's
        // own insertion counter.
        Candidates.Sort(static (a, b) => a.TransientId.CompareTo(b.TransientId));

        return Candidates;

        static void AddLinked(
            Dictionary<ZoneSession, HashSet<ZoneSession>> index, ZoneSession of)
        {
            if (!index.TryGetValue(of, out HashSet<ZoneSession>? linked))
            {
                return;
            }

            foreach (ZoneSession session in linked)
            {
                if (CandidateSet.Add(session))
                {
                    Candidates.Add(session);
                }
            }
        }
    }

    /// <summary>
    /// Everyone who currently has <paramref name="mover"/> spawned, in transient-id order — the
    /// movement fan-out list. Same ordering argument as <see cref="CandidatesFor"/>, and here it
    /// matters even less: each viewer receives exactly one broadcast on its own socket, so the
    /// order between viewers is not observable on any wire.
    ///
    /// <para>⚠️ Reused list, like <see cref="CandidatesFor"/>'s.</para>
    /// </summary>
    private static IReadOnlyList<ZoneSession> ViewersOf(ZoneSession mover)
    {
        Viewers.Clear();

        HashSet<ZoneSession> viewers =
            SeenBy.TryGetValue(mover, out HashSet<ZoneSession>? set) ? set : NoSessions;

        foreach (ZoneSession viewer in viewers)
        {
            Viewers.Add(viewer);
        }

        Viewers.Sort(static (a, b) => a.TransientId.CompareTo(b.TransientId));

        return Viewers;
    }

    // =============================================================================================
    // Helpers.
    // =============================================================================================

    /// <summary>Enqueues packets into ANOTHER session's output stream. See
    /// <c>ZonePacketHandler.PushTo</c> — the tunnel framing lives there, with the framing the
    /// reply path uses, so the two can never drift apart.</summary>
    private static void PushTo(ZoneSession target, List<byte[]> zonePackets)
    {
        if (zonePackets.Count > 0)
        {
            ZonePacketHandler.PushTo(target, zonePackets);
        }
    }

    /// <summary>2D separation on X and Z, for log lines only. See
    /// <see cref="OnPositionUpdate"/> for why the hot path compares squares instead.</summary>
    private static float Distance(ZoneSession a, ZoneSession b)
    {
        float dx = a.PlayerX - b.PlayerX;
        float dz = a.PlayerZ - b.PlayerZ;
        return MathF.Sqrt((dx * dx) + (dz * dz));
    }
}
