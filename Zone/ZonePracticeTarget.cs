using System.Buffers.Binary;
using System.Net;
using LoginServer.Data;
using LoginServer.Login;
using LoginServer.Soe;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// <b>ROUND 39 (r39-npc) — the practice target.</b> "We need to be able to spawn an NPC and shoot it
/// to practice killing other players."
///
/// <para>
/// <b>It is not an NPC. It is a second player.</b> The target is a real <see cref="ZoneSession"/>
/// with a real <see cref="PlayerCharacter"/>, registered in <see cref="PlayerRegistry"/> like every
/// connected client, except that its <see cref="SoeSession"/> has no socket behind it (an
/// <c>0.0.0.0:&lt;port&gt;</c> endpoint the transport never flushes, because it is not in
/// <c>SoeServer._sessions</c>). Everything else is the player path, untouched:
/// </para>
/// <list type="bullet">
/// <item><b>Stream-in</b>: <c>ZoneVisibility.EnsureSpawned</c> — <c>d6 AddLightweightPc</c>,
/// <c>0f 56 MovementVersion</c>, <c>da 00 LightweightToFullPc</c>, <c>95 01 SetCharacterEquipment</c>,
/// <c>79 PlayerUpdatePosition</c> — the same five packets, from the same builders, that a remote
/// player gets. <see cref="ZoneVisibility.SpawnNow"/> pushes them to the spawner immediately; other
/// viewers get them on their next position update, exactly as for a player who walked into range.</item>
/// <item><b>Hit</b>: the client's <c>Weapon.ProjectileHitReport</c> names the target's characterId;
/// <c>ZoneCombat.SessionFor</c> finds it in the registry; <c>validateHit</c>, the 350-unit range gate,
/// the fire hint, the retail hit rule, the hitmarker (<c>ConfirmHit</c>) — all the player code.</item>
/// <item><b>Damage and death</b>: <c>ZoneCombat.ApplyDamage</c> → <c>Kill</c> — the health ledger,
/// the wound, <c>StartMultiStateDeath</c> (ragdoll) to every viewer, <c>KilledBy</c> (kill feed) to
/// the killer, <c>Kills++</c> on the shooter. The corpse stays (<c>RemoveBodyOnDeath = false</c>)
/// until <see cref="DespawnAfterDeathMs"/>, then it is removed with the same <c>RemovePlayer</c>
/// a disconnecting player gets.</item>
/// </list>
///
/// <para>
/// <b>Where it deliberately differs from a player — four predicates, each one line in the file it
/// touches:</b> (1) <c>ZoneCombat.ApplyDamage</c>: the Fort Destiny staging rule does not protect it
/// (<see cref="IgnoreStagingSuppression"/>); (2) <c>ZoneMatchFlow.Participants</c> /
/// <c>AliveParticipants</c>: it is not a participant, so it cannot be "the last player standing", show
/// on N REMAIN or end a match; (3) <c>ZoneMatchFlow.TickEliminations</c> / <c>EndMatch</c>: its death
/// writes no ledger row and gets no placement; (4) <c>ZoneMatchFlow.RunReset</c> removes it. The
/// shooter's Kills and DamageToPlayers DO count — it is practice, and the captured reference server counts a
/// bot the same way.
/// </para>
///
/// <para>
/// <b>Placement and facing.</b> The target stands <see cref="SpawnDistance"/> units straight ahead of
/// the spawner, on the spawner's own y, and is turned to face them. "Ahead" is the client's last
/// <c>orientation</c> (<see cref="ZoneSession.LastOrientation"/>) in the repository's bearing
/// convention <c>atan2(dx, dz)</c>: forward = (sin θ, cos θ). Three independent sources agree on it
/// — the bot's move loop (<c>BotSession.MoveAsync</c>, "atan2(dx, dz) is this repository's bearing
/// convention"), <c>ZoneMannequin.Heading</c>, and the reference's own fairplay ray
/// (<c>fairplaymanager.ts:652</c>: <c>movePoint(pos, -orientation + π/2, d)</c> = pos + (sin θ, cos θ)·d).
/// The facing goes out as one extra <c>79</c> carrying bearing θ+π and the matching yaw quaternion
/// (0, sin(h/2), 0, cos(h/2)) — the same construction the mannequin and the bot use — to every viewer
/// that has the target spawned, once. If the click-test shows the target looking AWAY from the player,
/// the convention is mirrored and <see cref="FaceAwayFromSpawner"/> is the one-flip fix.
/// </para>
/// </summary>
internal static class ZonePracticeTarget
{
    /// <summary>Master switch. False = <c>/target</c> answers "off" and nothing here runs; every
    /// hook in ZoneCombat / ZoneMatchFlow / ZoneMatch becomes a cheap false.</summary>
    internal const bool PracticeTarget = true;

    /// <summary>The target can be hurt in the Lobby / Ended / Reset phases, where players cannot
    /// (<c>ZoneRetailSpawn.StagingZeroDamage</c>). False = it is as safe as everyone else there.</summary>
    internal const bool IgnoreStagingSuppression = true;

    /// <summary>Send the facing <c>79</c> (bearing θ+π toward the spawner). False = the target keeps
    /// the spawn snapshot's bearing 0 / identity rotation, like any freshly streamed player.</summary>
    internal const bool SendFacing = true;

    /// <summary>One-flip mirror for the facing: true = bearing θ instead of θ+π. Only for the case
    /// where the click-test shows the target's back.</summary>
    internal const bool FaceAwayFromSpawner = false;

    /// <summary>Units straight ahead of the spawner. Three is what /spawncar uses for a vehicle;
    /// four keeps a standing body clear of the player's own capsule and is a comfortable pistol
    /// range.</summary>
    internal const float SpawnDistance = 4f;

    /// <summary>How long the corpse lies there before the target is removed — long enough to see
    /// the ragdoll and read the kill feed. 0 = never (it stays until /target or /target remove).</summary>
    internal const int DespawnAfterDeathMs = 10_000;

    /// <summary>The nameplate over the target's head.</summary>
    private const string TargetName = "Target";

    /// <summary>0x9... — nothing else in this server mints guids there (players 0x00b07..., the
    /// ZonePlayers wanderer 0x70..., mannequin 0x80..., loot 0xa0..., doors 0xb0..., vehicles
    /// 0xc0/0xd0...).</summary>
    private const ulong GuidBase = 0x9000000000000000UL;

    /// <summary>The fake endpoint's port. 0.0.0.0 is never a client, and the transport only flushes
    /// sessions it accepted itself, so nothing queued for this endpoint can reach a socket.</summary>
    private const int EndpointPortBase = 0x7a00;

    private static uint _minted;

    private sealed class Target
    {
        public required ZoneSession Session { get; init; }
        public required ulong OwnerId { get; init; }
        public required float Facing { get; init; }
        public required (int X, int Y, int Z, int W) Rotation { get; init; }
        public DateTime SpawnedAt { get; init; } = DateTime.UtcNow;
        public DateTime? DiedAt { get; set; }
        public HashSet<ulong> FacingTold { get; } = [];
    }

    private static readonly List<Target> Targets = [];

    /// <summary>Character ids of live targets — the hot-path predicate for the match-flow hooks.</summary>
    private static readonly HashSet<ulong> TargetIds = [];

    internal static int Count => Targets.Count;

    // -----------------------------------------------------------------------------------------
    // Predicates the other files ask
    // -----------------------------------------------------------------------------------------

    internal static bool IsTarget(ZoneSession session) =>
        TargetIds.Count > 0 && TargetIds.Contains(session.Character.CharacterId);

    internal static bool IsTargetId(ulong characterId) =>
        TargetIds.Count > 0 && TargetIds.Contains(characterId);

    internal static bool IsExemptFromStaging(ZoneSession victim) =>
        PracticeTarget && IgnoreStagingSuppression && IsTarget(victim);

    // -----------------------------------------------------------------------------------------
    // /target
    // -----------------------------------------------------------------------------------------

    /// <summary><c>/target</c> — spawn (replacing your previous one); <c>/target remove</c>;
    /// <c>/target status</c>.</summary>
    internal static List<byte[]> Command(ZoneSession session, string[] args)
    {
#pragma warning disable CS0162 // Unreachable while PracticeTarget is true — deliberate, the one-flip off-switch.
        if (!PracticeTarget)
        {
            return ZoneAdmin.Say("practice targets are off (ZonePracticeTarget.PracticeTarget)");
        }
#pragma warning restore CS0162

        string verb = args.Length > 0 ? args[0].ToLowerInvariant() : string.Empty;

        switch (verb)
        {
            case "remove":
            case "clear":
            case "off":
            {
                int removed = RemoveOwnedBy(session, "/target remove");
                return ZoneAdmin.Say(
                    removed == 0
                        ? "no practice target to remove"
                        : $"removed {removed} practice target(s)");
            }

            case "status":
            case "list":
                return Status(session);

            case "":
            case "spawn":
            case "new":
                return Spawn(session);

            default:
                return ZoneAdmin.Say(
                    "usage: /target  (spawn one in front of you)  |  /target remove  |  /target status");
        }
    }

    private static List<byte[]> Status(ZoneSession session)
    {
        if (Targets.Count == 0)
        {
            return ZoneAdmin.Say("no practice targets — /target spawns one in front of you");
        }

        var lines = new List<string>(Targets.Count);

        foreach (Target t in Targets)
        {
            ZoneSession s = t.Session;
            float dx = s.PlayerX - session.PlayerX;
            float dz = s.PlayerZ - session.PlayerZ;

            lines.Add(
                $"{s.Character.Name} 0x{s.Character.CharacterId:x16} transient {s.TransientId}: "
                    + $"health {s.Match.Health}/{ZoneMatch.FullHealth}"
                    + (s.Match.Dead ? " DEAD" : string.Empty)
                    + $", {MathF.Sqrt((dx * dx) + (dz * dz)):0.0} units from you"
                    + (session.SpawnedPlayers.Contains(s.Character.CharacterId)
                        ? ", spawned in your world"
                        : ", NOT in your world yet"));
        }

        return ZoneAdmin.Say($"{Targets.Count} practice target(s)", lines);
    }

    private static List<byte[]> Spawn(ZoneSession owner)
    {
        if (!owner.HasPlayerPosition)
        {
            return ZoneAdmin.Say(
                "no position for you yet — step once so the server knows where you stand, then "
                    + "/target again");
        }

        // One per player: /target again is "give me a fresh one", and the old body goes.
        RemoveOwnedBy(owner, "/target (replaced)");

        float bearing = owner.LastOrientation is { } o && float.IsFinite(o) ? o : 0f;
        float x = owner.PlayerX + (MathF.Sin(bearing) * SpawnDistance);
        float y = owner.PlayerY;
        float z = owner.PlayerZ + (MathF.Cos(bearing) * SpawnDistance);
        float facing = WrapTo2Pi(FaceAwayFromSpawner ? bearing : bearing + MathF.PI);

        Target target = Mint(owner, x, y, z, facing);

        Console.WriteLine(
            $"[TARGET] {owner.Remote}    /target by {owner.Character.Name}: spawned "
                + $"{target.Session.Character.Name} 0x{target.Session.Character.CharacterId:x16} "
                + $"transient {target.Session.TransientId} at ({x:0.00}, {y:0.00}, {z:0.00}) — "
                + $"{SpawnDistance} units ahead along bearing {bearing:0.000}, facing {facing:0.000}; "
                + $"health {target.Session.Match.Health}/{ZoneMatch.FullHealth}. Now {Targets.Count} "
                + "target(s). It is a registered player: shoot it and ZoneCombat does the rest.");

        // The stream-in, NOW, through the one remote-player builder — plus the facing.
        List<byte[]> packets = ZoneVisibility.SpawnNow(owner, target.Session);

        if (packets.Count == 0)
        {
            Console.WriteLine(
                "[TARGET] ⚠️ SpawnNow produced nothing for the owner — the self-guard or a zero "
                    + "transient id refused it; see the [VIS] line above");
        }

        packets.AddRange(FacingFor(owner, target));

        packets.AddRange(
            ZoneAdmin.Say(
                $"practice target spawned {SpawnDistance:0} units in front of you — shoot it. "
                    + "/target again for a fresh one, /target remove to clear it"));

        return packets;
    }

    private static Target Mint(ZoneSession owner, float x, float y, float z, float facing)
    {
        uint n = ++_minted;

        var soe = new SoeSession(
            new IPEndPoint(IPAddress.Any, EndpointPortBase + (int)(n % 1000)),
            sessionId: 0x7a000000u + n,
            protocolName: "ExternalGatewayApi_3",
            SessionParameters.Default,
            useEncryption: false);

        // The spawner's own head and gender, so the body/hair/head models resolve the way the
        // spawner's do (PlayerCharacter.HeadActor / HairModel switch on the actor model id).
        var character = new PlayerCharacter
        {
            CharacterId = GuidBase + n,
            Name = Targets.Count == 0 ? TargetName : $"{TargetName} {n}",
            HeadType = owner.Character.HeadType,
            Gender = owner.Character.Gender,
        };

        var session = new ZoneSession(soe, character);
        session.Match.Reset();
        session.PlayerX = x;
        session.PlayerY = y;
        session.PlayerZ = z;
        session.HasPlayerPosition = true;
        session.LastOrientation = facing;
        session.LastStance = (int)ZoneMannequin.StandingStance;
        session.WorldReleased = true;      // the visibility gate every remote player passes

        float half = facing * 0.5f;
        (int X, int Y, int Z, int W) rotation = (
            0,
            (int)MathF.Round(MathF.Sin(half) * 100f),
            0,
            (int)MathF.Round(MathF.Cos(half) * 100f));

        if (rotation is (0, 0, 0, 0))
        {
            rotation = (0, 0, 0, 100);
        }

        session.LastGoodRotation = rotation;

        // Into the registry the way a client is — this is what gives it a transient id, puts it in
        // the spatial grid, in front of ZoneCombat.SessionFor, and under the gas.
        PlayerRegistry.Add(session);

        var target = new Target
        {
            Session = session,
            OwnerId = owner.Character.CharacterId,
            Facing = facing,
            Rotation = rotation,
        };

        Targets.Add(target);
        TargetIds.Add(character.CharacterId);
        return target;
    }

    /// <summary>
    /// The one packet that is not a copy of a player's: a <c>79</c> for the target with the
    /// facing bearing and its quaternion, full-state form (all thirteen blocks, the same writer the
    /// spawn snapshot uses) so the client re-seeds every field rather than keeping a stale one.
    /// Sent once per viewer; recorded in <see cref="Target.FacingTold"/>.
    /// </summary>
    private static List<byte[]> FacingFor(ZoneSession viewer, Target target)
    {
        if (!SendFacing || target.Session.Match.Dead
            || !viewer.SpawnedPlayers.Contains(target.Session.Character.CharacterId)
            || !target.FacingTold.Add(viewer.Character.CharacterId))
        {
            return [];
        }

        return [FacingPacket(target)];
    }

    private static byte[] FacingPacket(Target target)
    {
        ZoneSession s = target.Session;
        var w = new PacketWriter(64);
        w.WriteUInt8(0x79);
        w.WriteUInt2b(s.TransientId);
        ZoneVisibility.WriteFullState(
            w, s.PlayerX, s.PlayerY, s.PlayerZ, bearing: target.Facing,
            stance: ZoneMannequin.StandingStance, rotation: target.Rotation,
            movementVersion: s.MovementVersion);
        return w.ToArray();
    }

    // -----------------------------------------------------------------------------------------
    // Removal
    // -----------------------------------------------------------------------------------------

    private static int RemoveOwnedBy(ZoneSession owner, string why)
    {
        int removed = 0;

        for (int i = Targets.Count - 1; i >= 0; i--)
        {
            if (Targets[i].OwnerId == owner.Character.CharacterId)
            {
                Remove(Targets[i], why);
                removed++;
            }
        }

        return removed;
    }

    internal static int RemoveAll(string why)
    {
        int removed = Targets.Count;

        for (int i = Targets.Count - 1; i >= 0; i--)
        {
            Remove(Targets[i], why);
        }

        return removed;
    }

    /// <summary>The disconnect path, minus the account flush a dummy never had: every viewer gets
    /// <c>RemovePlayer</c> (ZoneVisibility.Forget), the registry and grid forget it, the combat state
    /// is cleared.</summary>
    private static void Remove(Target target, string why)
    {
        ZoneSession s = target.Session;
        ZoneVisibility.Forget(s);
        PlayerRegistry.Remove(s.Remote);
        ZoneCombat.ResetFor(s);
        Targets.Remove(target);
        TargetIds.Remove(s.Character.CharacterId);
        DiscardOutput(s);

        Console.WriteLine(
            $"[TARGET] removed {s.Character.Name} 0x{s.Character.CharacterId:x16} "
                + $"(health {s.Match.Health}{(s.Match.Dead ? ", dead" : string.Empty)}) — {why}. "
                + $"{Targets.Count} target(s) left.");
    }

    // -----------------------------------------------------------------------------------------
    // The 250 ms sweep
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// Housekeeping from <c>ZoneMatch.OnSweep</c>: (1) discard what the world queued for a dummy with
    /// no socket — forwarded <c>79</c>s, loot proximity, the gas, its own DamageInfo — by acking its
    /// own reliable stream; (2) hand the facing to viewers that streamed it in since last time;
    /// (3) notice a death and, <see cref="DespawnAfterDeathMs"/> later, clear the body.
    /// </summary>
    internal static void OnSweep(DateTime now)
    {
        if (!PracticeTarget || Targets.Count == 0)
        {
            return;
        }

        for (int i = Targets.Count - 1; i >= 0; i--)
        {
            Target target = Targets[i];
            ZoneSession s = target.Session;

            DiscardOutput(s);

            if (!s.Match.Dead)
            {
                if (SendFacing)
                {
                    foreach (ZoneSession viewer in PlayerRegistry.Sessions)
                    {
                        if (IsTarget(viewer))
                        {
                            continue;
                        }

                        List<byte[]> facing = FacingFor(viewer, target);

                        if (facing.Count > 0)
                        {
                            ZonePacketHandler.PushTo(viewer, facing);
                        }
                    }
                }

                continue;
            }

            if (target.DiedAt is null)
            {
                target.DiedAt = now;
                Console.WriteLine(
                    $"[TARGET] {s.Character.Name} 0x{s.Character.CharacterId:x16} is DOWN — the "
                        + "ragdoll and kill feed went out from ZoneCombat.Kill; body clears in "
                        + $"{DespawnAfterDeathMs} ms (ZonePracticeTarget.DespawnAfterDeathMs)");
                continue;
            }

            if (DespawnAfterDeathMs > 0
                && (now - target.DiedAt.Value).TotalMilliseconds >= DespawnAfterDeathMs)
            {
                ulong ownerId = target.OwnerId;
                Remove(target, "dead, ragdoll shown");

                foreach (ZoneSession viewer in PlayerRegistry.Sessions)
                {
                    if (viewer.Character.CharacterId == ownerId)
                    {
                        ZonePacketHandler.PushTo(
                            viewer, ZoneAdmin.Say("practice target cleared — /target for another"));
                    }
                }
            }
        }
    }

    /// <summary>
    /// Ack-and-drop everything queued for the dummy. The reliable stream only releases
    /// <c>MaxOutstanding</c> datagrams until they are acked and a per-flush byte budget per
    /// <c>BeginFlush</c>, so this dequeues in flush-sized bites and acks each data datagram's
    /// sequence (u16 BE at offset 2 of a <c>00 09</c> / <c>00 0d</c> frame) as if the client had.
    /// </summary>
    private static void DiscardOutput(ZoneSession s)
    {
        ReliableOutputStream output = s.Soe.Output;

        for (int bite = 0; bite < 64; bite++)
        {
            output.BeginFlush();
            int released = 0;

            while (output.TryDequeue(out byte[] datagram))
            {
                released++;

                if (datagram.Length >= 4)
                {
                    ushort opcode = BinaryPrimitives.ReadUInt16BigEndian(datagram);

                    if (opcode is (ushort)SoeOpcode.Data or (ushort)SoeOpcode.DataFragment)
                    {
                        output.OnAck(BinaryPrimitives.ReadUInt16BigEndian(datagram.AsSpan(2)));
                    }
                }
            }

            if (released == 0)
            {
                return;
            }
        }
    }

    private static float WrapTo2Pi(float angle)
    {
        float t = (angle % (2f * MathF.PI)) + (2f * MathF.PI);
        return t % (2f * MathF.PI);
    }

    // -----------------------------------------------------------------------------------------
    // Selftest (--selftest-combat)
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// Two synthetic sessions, no socket, the real dispatch path: a shooter types <c>/target</c>,
    /// the burst it gets is the remote-player burst with the target's own d6 byte-for-byte, the
    /// target stands <see cref="SpawnDistance"/> ahead along the shooter's bearing, four AR-15 body
    /// hits through <c>ZoneCombat.OnWeapon</c> kill it, the shooter gets the ragdoll and the kill
    /// feed, and the sweep clears the body with RemovePlayer. Returns the failure count.
    /// </summary>
    internal static int SelfTest()
    {
        Console.WriteLine(
            "[TARGET] --selftest-combat: /target from a synthetic shooter, shot through the real "
                + "Weapon dispatch");

        int failures = 0;

        void Check(string what, bool ok, string detail)
        {
            Console.WriteLine($"[TARGET]   {(ok ? "✔" : "✗")} {what}{(ok ? string.Empty : " — " + detail)}");

            if (!ok)
            {
                failures++;
            }
        }

        const ulong ShooterId = 0x3333333333333333;
        const ulong WeaponGuid = 0x30000000000000bb;
        const uint Ar15ItemId = 68;

        ZoneSession shooter = ZoneCombat.FakeSession(65103, ShooterId, "SHOOTER");
        int before = PlayerRegistry.Count;

        try
        {
            PlayerRegistry.Add(shooter);
            shooter.WorldReleased = true;
            ZoneCombat.StateOf(shooter).InWorldSinceMs = ZoneHeartbeat.ServerClockMs - 60_000;
            shooter.PlayerX = 100f;
            shooter.PlayerY = 20f;
            shooter.PlayerZ = -300f;
            shooter.HasPlayerPosition = true;
            shooter.LastOrientation = MathF.PI / 2f;   // facing +x: forward = (sin, cos) = (1, 0)

            // 1. No position → refused politely, nothing minted.
            ZoneSession blind = ZoneCombat.FakeSession(65104, 0x4444444444444444, "BLIND");
            List<byte[]> refused = Command(blind, []);
            Check("/target with no position is refused and mints nothing",
                refused.Count > 0 && Targets.Count == 0, $"{refused.Count} packet(s), {Targets.Count} target(s)");

            // 2. /target: one registered target, SpawnDistance ahead along +x, same y.
            List<byte[]> burst = Command(shooter, []);
            Check("/target registers exactly one target",
                Targets.Count == 1 && PlayerRegistry.Count == before + 2,
                $"{Targets.Count} target(s), registry {PlayerRegistry.Count} (was {before})");

            if (Targets.Count != 1)
            {
                return failures;
            }

            Target t = Targets[0];
            ZoneSession victim = t.Session;

            Check($"it stands {SpawnDistance} units straight ahead (bearing π/2 = +x), on the shooter's y",
                MathF.Abs(victim.PlayerX - (100f + SpawnDistance)) < 0.01f
                    && MathF.Abs(victim.PlayerZ - (-300f)) < 0.01f
                    && victim.PlayerY == 20f,
                $"at ({victim.PlayerX:0.00}, {victim.PlayerY:0.00}, {victim.PlayerZ:0.00})");

            Check("it faces the shooter (bearing θ+π) and its quaternion is the yaw about Y",
                MathF.Abs(t.Facing - (3f * MathF.PI / 2f)) < 1e-4f
                    && t.Rotation.X == 0 && t.Rotation.Z == 0
                    && t.Rotation.Y == (int)MathF.Round(MathF.Sin(t.Facing / 2f) * 100f)
                    && t.Rotation.W == (int)MathF.Round(MathF.Cos(t.Facing / 2f) * 100f),
                $"facing {t.Facing:0.0000} rotation {t.Rotation}");

            Check("it is a registered player with a transient id, released, standing, full health",
                victim.TransientId != 0 && victim.WorldReleased
                    && victim.LastStance == (int)ZoneMannequin.StandingStance
                    && victim.Match.Health == ZoneMatch.FullHealth && !victim.Match.Dead,
                $"transient {victim.TransientId} released={victim.WorldReleased} health {victim.Match.Health}");

            Check("IsTarget / IsExemptFromStaging answer for it and not for the shooter",
                IsTarget(victim) && !IsTarget(shooter)
                    && IsExemptFromStaging(victim) == IgnoreStagingSuppression
                    && !IsExemptFromStaging(shooter),
                string.Empty);

            // 3. The burst: the remote-player stream-in, with the d6 byte-for-byte ZonePlayers'.
            byte[] expectedD6 = ZonePlayers.RemotePlayer(
                victim.Character.CharacterId, victim.TransientId, victim.Character.Name,
                victim.PlayerX, victim.PlayerY, victim.PlayerZ, victim.MovementVersion,
                GenderModels.LightweightActorModelFor(victim.Character.ModelGender));

            int d6 = burst.Count(p => p.Length > 0 && p[0] == 0xd6);
            int mv = burst.Count(p => p.Length == 11 && p[0] == 0x0f && p[1] == 0x56);
            int da = burst.Count(p => p.Length > 1 && p[0] == 0xda && p[1] == 0x00);
            int eq = burst.Count(p => p.Length > 1 && p[0] == 0x95 && p[1] == 0x01);
            int pos = burst.Count(p => p.Length > 0 && p[0] == 0x79);

            Check("the shooter's burst is the remote-player stream-in: d6, 0f56, da00, 9501, 79 (snapshot) + 79 (facing)",
                d6 == 1 && mv == 1 && da == 1 && eq == 1 && pos == 2,
                $"d6 x{d6}, 0f56 x{mv}, da00 x{da}, 9501 x{eq}, 79 x{pos} in {burst.Count} packet(s)");

            Check("the d6 AddLightweightPc is byte-for-byte ZonePlayers.RemotePlayer for this character",
                burst.Any(p => p.AsSpan().SequenceEqual(expectedD6)),
                $"expected {expectedD6.Length} B");

            List<byte[]> seventyNines = burst.Where(p => p.Length > 0 && p[0] == 0x79).ToList();
            Check("the burst starts with the d6, and the facing 79 differs from the spawn snapshot 79",
                burst.Count > 1 && burst[0][0] == 0xd6 && seventyNines.Count == 2
                    && !seventyNines[0].AsSpan().SequenceEqual(seventyNines[1]),
                $"first opcode 0x{(burst.Count > 0 ? burst[0][0] : 0):x2}, {seventyNines.Count} x 79");

            Check("the shooter has it in SpawnedPlayers (validateHit's gate)",
                shooter.SpawnedPlayers.Contains(victim.Character.CharacterId), string.Empty);

            // 4. Four AR-15 body hits through the real Weapon dispatch. 25 HP each (retail AR-15
            // body, docs/retail-ps3/00-SPEC.md) on 100 HP.
            shooter.Loadout[1] = new InventoryItem
            {
                ItemDefinitionId = Ar15ItemId,
                Guid = WeaponGuid,
                ContainerSlotId = 1,
            };
            ZoneCombat.SeedGroundWeaponMagazine(
                shooter, WeaponGuid, Ar15ItemId, ZoneCombatWeapons.For(Ar15ItemId).ClipSize);
            ZoneCombat.Drain(shooter);

            int healthBefore = victim.Match.Health;
            int shots = 0;

            for (uint projectile = 9001; projectile <= 9010 && !victim.Match.Dead; projectile++)
            {
                ZoneCombat.ClearFireRateGateForTest(shooter);
                ZoneCombat.OnWeapon(
                    shooter,
                    ZoneCombat.WeaponPacket(
                        ZoneCombatWire.SubFire,
                        ZoneCombat.FireBody(WeaponGuid, shooter.PlayerX, shooter.PlayerY, shooter.PlayerZ, projectile)));
                ZoneCombat.OnWeapon(
                    shooter,
                    ZoneCombat.WeaponPacket(
                        ZoneCombatWire.SubProjectileHitReport,
                        ZoneCombat.HitReportBody(projectile, victim.Character.CharacterId, "SpineMiddle")));
                shots++;

                if (shots == 1)
                {
                    Check("the first body hit took health off the target through ZoneCombat.ApplyDamage",
                        victim.Match.Health < healthBefore,
                        $"health {healthBefore} -> {victim.Match.Health}");
                }
            }

            Check("the target DIED through ZoneCombat.Kill (the player path), in four AR-15 body hits",
                victim.Match.Dead && shots == 4,
                $"dead={victim.Match.Dead} after {shots} shot(s), health {victim.Match.Health}");

            Check("the shooter was credited the kill",
                ZoneCombat.KillsOf(shooter) >= 1, $"kills {ZoneCombat.KillsOf(shooter)}");

            List<byte[]> toShooter = ZoneCombat.Drain(shooter);
            byte[] feed = ZoneCombatWire.KilledBy(ShooterId, victim.Character.CharacterId, false);

            Check("the shooter got StartMultiStateDeath (0f 4f, the ragdoll) naming the target",
                toShooter.Any(d => Contains(d, [0x0f, 0x4f]) && ContainsGuid(d, victim.Character.CharacterId)),
                $"{toShooter.Count} datagram(s)");
            Check("the shooter got KilledBy (0f 48, the kill feed) shooter -> target",
                toShooter.Any(d => Contains(d, feed)),
                $"expected {feed.Length} B in {toShooter.Count} datagram(s)");
            Check("the shooter got a hitmarker (ConfirmHit) for the hits",
                toShooter.Any(d => Contains(d, ZoneCombatWire.ConfirmHit(false, false, false, false))),
                string.Empty);

            // 5. The sweep: the death is noticed, then the body clears with RemovePlayer.
            OnSweep(DateTime.UtcNow);
            Check("the sweep noticed the death and kept the body",
                Targets.Count == 1 && t.DiedAt is not null, $"{Targets.Count} target(s)");

            ZoneCombat.Drain(shooter);
            OnSweep(DateTime.UtcNow.AddMilliseconds(DespawnAfterDeathMs + 1));
            List<byte[]> afterClear = ZoneCombat.Drain(shooter);

            Check($"{DespawnAfterDeathMs} ms later the target is gone from the registry and the shooter's world",
                Targets.Count == 0 && PlayerRegistry.Count == before + 1
                    && !shooter.SpawnedPlayers.Contains(victim.Character.CharacterId),
                $"{Targets.Count} target(s), registry {PlayerRegistry.Count}");
            Check("…with the same RemovePlayer a disconnecting player gets",
                afterClear.Any(d => Contains(d, ZoneInteraction.Remove(victim.Character.CharacterId))),
                $"{afterClear.Count} datagram(s)");

            // 6. /target twice = one target (the old one replaced); /target remove clears it.
            Command(shooter, []);
            Command(shooter, []);
            Check("/target twice leaves exactly one target (the first is replaced)",
                Targets.Count == 1, $"{Targets.Count}");
            Command(shooter, ["remove"]);
            Check("/target remove clears it", Targets.Count == 0, $"{Targets.Count}");
        }
        finally
        {
            RemoveAll("selftest teardown");
            PlayerRegistry.Remove(shooter.Remote);
            ZoneVisibility.Forget(shooter);
        }

        Console.WriteLine(
            failures == 0
                ? "[TARGET] practice-target selftest: all checks passed"
                : $"[TARGET] practice-target selftest: {failures} FAILURE(S)");

        return failures;
    }

    private static bool Contains(byte[] haystack, ReadOnlySpan<byte> needle) =>
        haystack.AsSpan().IndexOf(needle) >= 0;

    private static bool ContainsGuid(byte[] haystack, ulong guid)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, guid);
        return haystack.AsSpan().IndexOf(bytes) >= 0;
    }
}
