namespace LoginServer.Zone;

/// <summary>
/// A vehicle the server is tracking: its seats, its engine, its resources and where it is.
///
/// <para>
/// This is the C# shape of the reference's <c>Vehicle2016</c> entity
/// (<c>entities/vehicle.ts</c>) reduced to the fields the mount/drive/dismount loop actually
/// reads. Everything here is server state, not wire layout — no field of this class is written
/// to a packet as-is; <see cref="ZoneMount"/> and <see cref="ZoneVehicles"/> own that.
/// </para>
/// </summary>
internal sealed class VehicleInstance
{
    public required ulong CharacterId { get; init; }

    public required uint TransientId { get; init; }

    public required uint ModelId { get; init; }

    /// <summary>The client's vehicle-DEFINITION id (<c>VehicleIds</c>), NOT the model id. A
    /// vehicle sent with 0 here is a car-shaped prop: no physics, no seats, nothing to enter.</summary>
    public required uint VehicleId { get; init; }

    public required string Name { get; init; }

    public float X { get; set; }

    public float Y { get; set; }

    public float Z { get; set; }

    public (float X, float Y, float Z, float W) Rotation { get; set; } = (0f, 0f, 0f, 1f);

    /// <summary>
    /// One slot per seat, holding the occupant's characterId or 0 for empty. Seat 0 is the
    /// driver — the reference keys drive access off the seat INDEX, not off a separate flag
    /// (<c>zoneserver.ts mountVehicle</c>: <c>isDriver: seatId == 0 ? 1 : 0</c>).
    /// </summary>
    public required ulong[] Seats { get; init; }

    public bool EngineOn { get; set; }

    /// <summary>
    /// The reference's <c>effectTags</c> list (<c>BaseLightweightCharacter</c>). Turbo, headlights,
    /// siren and horn are all "is this effect tag on the entity?" flags rather than packets with
    /// state — <c>getTurboState()</c> is literally
    /// <c>effectTags.indexOf(getTurboEffect(vehicleId)) &gt; -1</c> (entities/vehicle.ts:798-801).
    /// Round 23 uses it for turbo only; the other three have no send site we can source.
    /// </summary>
    public List<uint> EffectTags { get; } = [];

    /// <summary><c>getTurboState()</c> — is the boost currently on?</summary>
    public bool TurboOn => EffectTags.Contains(ZoneVehicles.TurboEffectFor(VehicleId));

    /// <summary>
    /// <c>ResourceIds.FUEL</c>. The reference spawns cars at 7,500 and parachutes at 10,000
    /// (<c>vehicle.ts:252-260</c>) — and the parachute value is not cosmetic trivia: the 2026-08-15
    /// click test showed a chute at the default 7,500 rendering a 75% bar and a "missing one of its
    /// parts or has run out of fuel" banner on the vehicle HUD.
    /// </summary>
    public uint Fuel { get; set; }

    /// <summary><c>ResourceIds.CONDITION</c> — vehicle health, 100,000 at spawn
    /// (<c>vehicle.ts:253</c>).</summary>
    public uint Condition { get; set; }

    /// <summary>
    /// <b>ROUND 35.</b> The driving client's own <c>engineRPM</c>, straight out of its position
    /// update (flag <c>0x800</c>, <see cref="ZonePositionUpdate"/>). The reference's fuel formula
    /// reads it every 3 s (<c>entities/vehicle.ts:1128-1131</c>); this server parsed the field and
    /// discarded it for eleven rounds, which is why there was no fuel burn to port.
    /// </summary>
    public float EngineRpm { get; set; }

    /// <summary><b>ROUND 35.</b> When this vehicle's next 3 s resource tick is due, on the ONE
    /// server clock (law 8). 0 = not running, which is what a stopped engine leaves behind —
    /// the reference's <c>delete this.resourcesUpdater</c>.</summary>
    public long NextResourceTickMs { get; set; }

    /// <summary><b>ROUND 35.</b> The peak raw damage of the collision burst in flight, and when
    /// its last member arrived. One impact costs its peak once — the same correction round 25 made
    /// for the player (<c>ZoneCombat.CollisionBurstAccounting</c>).</summary>
    public uint CollisionBurstPeak { get; set; }

    public long LastCollisionAtMs { get; set; }

    /// <summary><b>ROUND 35.</b> Which of the reference's four damage stages this car is showing,
    /// so the <c>PlayDialogEffect</c> fires once per stage CHANGE and not once per hit
    /// (<c>entities/vehicle.ts:625-680</c>, its <c>destroyedState</c>).</summary>
    public int DamageStage { get; set; }

    /// <summary>
    /// True for a vehicle this class created (<c>/spawncar</c>, <see cref="ZoneMount.DeployParachute"/>)
    /// rather than one <see cref="ZoneWorldObjects"/> placed. Dynamic vehicles are streamed by
    /// whoever spawned them, not by the world streaming pass, so they need their own spawn burst.
    /// </summary>
    public bool Dynamic { get; init; }

    /// <summary>Who the client-side managed object currently belongs to, or 0. The reference
    /// keeps this per-client in <c>client.managedObjects</c>; one owner per vehicle is the same
    /// invariant seen from the vehicle's side.</summary>
    public ulong ManagedBy { get; set; }

    /// <summary>
    /// <c>vehicle.isInvulnerable</c> — true for the parachute and the spectate camera
    /// (<c>vehicle.ts:273-275</c>). Also the flag that says "this thing does not run an engine",
    /// which is why <see cref="ZoneMount"/> never sends Vehicle.Engine for a chute.
    /// </summary>
    public bool IsParachute => VehicleId == ZoneVehicleRegistry.VehicleIdParachute;

    public int SeatCount => Seats.Length;

    /// <summary>The seat a character holds, or -1. The reference's
    /// <c>getCharacterSeat</c> (<c>vehicle.ts:403-410</c>).</summary>
    public int SeatOf(ulong characterId)
    {
        for (int i = 0; i < Seats.Length; i++)
        {
            if (Seats[i] == characterId) { return i; }
        }

        return -1;
    }

    /// <summary>
    /// The next free seat, or -1 when full. Port of <c>getNextSeatId</c> (<c>vehicle.ts:386-402</c>)
    /// minus the dead-passenger eviction, which needs a liveness model this server does not have
    /// yet: seats above 4 are never handed out, and seats 2/3 are skipped when the paired rear
    /// seats 5/6 are taken (the pickup's bed).
    /// </summary>
    public int NextFreeSeat()
    {
        for (int i = 0; i < Seats.Length; i++)
        {
            if (Seats[i] != 0) { continue; }
            if (i > 4) { return -1; }
            if (i == 2 && Seats.Length > 5 && Seats[5] != 0) { continue; }
            if (i == 3 && Seats.Length > 6 && Seats[6] != 0) { continue; }
            return i;
        }

        return -1;
    }

    public int OccupiedSeats()
    {
        int n = 0;
        foreach (ulong seat in Seats)
        {
            if (seat != 0) { n++; }
        }

        return n;
    }
}

/// <summary>
/// Every vehicle the server can seat somebody in, and the only place vehicle STATE lives.
///
/// <para>
/// <b>Two populations, one lookup.</b> <see cref="ZoneWorldObjects"/> places 37 cars from
/// <c>Z2_vehicleLocations.json</c> and streams them as scenery; this class turns one of those
/// into a stateful <see cref="VehicleInstance"/> the first time anybody interacts with it
/// (<see cref="GetOrAdopt"/>), so no world-building code has to change and a world vehicle costs
/// nothing until it is used. Vehicles created at runtime — <c>/spawncar</c> and the match
/// parachute — are registered outright and carry <see cref="VehicleInstance.Dynamic"/>.
/// </para>
/// <para>
/// <b>Id spaces.</b> Guid high nibbles are the entity kind across this server: 0x4 items,
/// 0x5 NPCs, 0x6 the two hardcoded <see cref="ZoneVehicles"/> cars, 0xa world loot, 0xb doors,
/// 0xc world vehicles, 0x7 players. Runtime vehicles take <b>0xd</b>, which was free. TransientIds
/// are a single per-zone space (<see cref="ZoneWorldObjects"/> 1,000+, players 200,000,000+), so
/// runtime vehicles start at 100,000,000 — a collision would silently make two entities the same
/// entity to every position and interaction packet.
/// </para>
/// </summary>
internal static class ZoneVehicleRegistry
{
    // --- reference VehicleIds (models/enums.ts:409-416) -----------------------------------------
    public const uint VehicleIdOffroader = 1;
    public const uint VehicleIdPickup = 2;
    public const uint VehicleIdPoliceCar = 3;
    public const uint VehicleIdAtv = 5;
    public const uint VehicleIdParachute = 13;

    /// <summary><c>ModelIds.PARACHUTE</c> (<c>models/enums.ts:188</c>) — the model the match drop
    /// hands the player, and the model both captured "vehicles" in
    /// <c>out/wave20260820/entities_layouts.md</c> carry.</summary>
    public const uint ModelParachute = 9374;

    private const ulong RuntimeGuidBase = 0xd000000000000000UL;

    private const uint RuntimeTransientIdBase = 100_000_000;

    private static readonly Dictionary<ulong, VehicleInstance> ById = [];

    private static readonly Dictionary<uint, VehicleInstance> ByTransientId = [];

    private static ulong _nextRuntimeId;

    private static readonly Lock Gate = new();

    /// <summary>Every vehicle currently tracked. A snapshot — safe to enumerate.</summary>
    public static List<VehicleInstance> All()
    {
        lock (Gate) { return [.. ById.Values]; }
    }

    public static bool TryGet(ulong characterId, out VehicleInstance vehicle)
    {
        lock (Gate) { return ById.TryGetValue(characterId, out vehicle!); }
    }

    public static bool TryGetByTransientId(uint transientId, out VehicleInstance vehicle)
    {
        lock (Gate) { return ByTransientId.TryGetValue(transientId, out vehicle!); }
    }

    /// <summary>
    /// The vehicle for a guid, creating it from the placed world entity if this is the first
    /// time anybody has touched it. Returns null when the guid is not a vehicle at all.
    ///
    /// <para>
    /// This is the bridge that makes the 37 streamed cars driveable without
    /// <see cref="ZoneWorldObjects"/> knowing anything about seats: the world owns WHERE a car is,
    /// this class owns WHO IS IN IT.
    /// </para>
    /// </summary>
    public static VehicleInstance? GetOrAdopt(ulong characterId)
    {
        lock (Gate)
        {
            if (ById.TryGetValue(characterId, out VehicleInstance? existing)) { return existing; }
        }

        if (ZoneWorldObjects.TryGet(characterId, out WorldEntity entity)
            && entity.Kind == WorldEntityKind.Vehicle)
        {
            return Register(new VehicleInstance
            {
                CharacterId = entity.CharacterId,
                TransientId = entity.TransientId,
                ModelId = entity.ModelId,
                VehicleId = entity.VehicleId,
                Name = entity.Name,
                X = entity.X,
                Y = entity.Y,
                Z = entity.Z,
                Rotation = entity.Rotation,
                Seats = new ulong[SeatCountFor(entity.VehicleId)],
                Fuel = FuelFor(entity.VehicleId),
                Condition = 100_000,
                Dynamic = false,
            });
        }

        // The two hardcoded ZoneVehicles cars, kept working so the pre-world-data smoke path
        // (a checkout with no Z2 json) still has something to mount.
        if (ZoneVehicles.IsVehicle(characterId))
        {
            uint vehicleId = ZoneVehicles.VehicleIdOf(characterId);
            ZoneVehicles.TryGetPosition(characterId, out float x, out float y, out float z);

            return Register(new VehicleInstance
            {
                CharacterId = characterId,
                TransientId = ZoneVehicles.TransientIdOf(characterId),
                ModelId = ModelFor(vehicleId),
                VehicleId = vehicleId,
                Name = NameFor(vehicleId),
                X = x,
                Y = y,
                Z = z,
                Seats = new ulong[SeatCountFor(vehicleId)],
                Fuel = FuelFor(vehicleId),
                Condition = 100_000,
                Dynamic = false,
            });
        }

        return null;
    }

    /// <summary>
    /// Creates a vehicle at runtime — <c>/spawncar</c> and <see cref="ZoneMount.DeployParachute"/>.
    /// The caller is responsible for putting it on the wire; this only makes it exist.
    /// </summary>
    public static VehicleInstance Spawn(
        uint vehicleId, float x, float y, float z,
        (float X, float Y, float Z, float W)? rotation = null)
    {
        ulong id;
        uint transientId;

        lock (Gate)
        {
            _nextRuntimeId++;
            id = RuntimeGuidBase + _nextRuntimeId;
            transientId = RuntimeTransientIdBase + (uint)_nextRuntimeId;
        }

        return Register(new VehicleInstance
        {
            CharacterId = id,
            TransientId = transientId,
            ModelId = ModelFor(vehicleId),
            VehicleId = vehicleId,
            Name = NameFor(vehicleId),
            X = x,
            Y = y,
            Z = z,
            Rotation = rotation ?? (0f, 0f, 0f, 1f),
            Seats = new ulong[SeatCountFor(vehicleId)],
            Fuel = FuelFor(vehicleId),
            Condition = 100_000,
            Dynamic = true,
        });
    }

    private static VehicleInstance Register(VehicleInstance vehicle)
    {
        lock (Gate)
        {
            ById[vehicle.CharacterId] = vehicle;
            ByTransientId[vehicle.TransientId] = vehicle;
        }

        return vehicle;
    }

    public static void Remove(ulong characterId)
    {
        lock (Gate)
        {
            if (ById.Remove(characterId, out VehicleInstance? vehicle))
            {
                ByTransientId.Remove(vehicle.TransientId);
            }
        }
    }

    /// <summary>Empties the registry. Test hook only — the live server never resets a zone.</summary>
    internal static void Reset()
    {
        lock (Gate)
        {
            ById.Clear();
            ByTransientId.Clear();
            _nextRuntimeId = 0;
        }
    }

    /// <summary>
    /// Seat counts, from the reference's constructor switch (<c>vehicle.ts:277-310</c>). The pickup
    /// has SEVEN — 0-4 plus the two bed seats 5 and 6 that <c>getNextSeatId</c> pairs with 2 and 3
    /// — and everything unrecognised, the parachute included, has exactly one.
    /// </summary>
    public static int SeatCountFor(uint vehicleId) => vehicleId switch
    {
        VehicleIdPickup => 7,
        VehicleIdOffroader or VehicleIdPoliceCar => 5,
        VehicleIdAtv => 2,
        _ => 1,
    };

    /// <summary>vehicle-definition id -> model id, from <c>getActorModelId</c>
    /// (<c>vehicle.ts:50-67</c>).</summary>
    public static uint ModelFor(uint vehicleId) => vehicleId switch
    {
        VehicleIdOffroader => 10060,
        VehicleIdPickup => 9258,
        VehicleIdPoliceCar => 9301,
        VehicleIdAtv => 9588,
        VehicleIdParachute => ModelParachute,
        _ => 10060,
    };

    public static string NameFor(uint vehicleId) => vehicleId switch
    {
        VehicleIdOffroader => "Offroader",
        VehicleIdPickup => "Pickup",
        VehicleIdPoliceCar => "Police Car",
        VehicleIdAtv => "ATV",
        VehicleIdParachute => "Parachute",
        _ => "Vehicle",
    };

    /// <summary>
    /// <c>/spawncar</c>'s type word -> vehicle id. The reference's own console registry names
    /// these (<c>console-command.txt</c> <c>spawnvehicle</c>); the words are the ones a player
    /// would type.
    /// </summary>
    public static uint VehicleIdForName(string name) => name.ToLowerInvariant() switch
    {
        "offroader" or "off" or "1" => VehicleIdOffroader,
        "pickup" or "truck" or "2" => VehicleIdPickup,
        "policecar" or "police" or "3" => VehicleIdPoliceCar,
        "atv" or "quad" or "5" => VehicleIdAtv,
        "parachute" or "chute" or "13" => VehicleIdParachute,
        _ => 0,
    };

    /// <summary>
    /// <b>OFF-SWITCH (round 33, r33-vehicles), DEFAULT TRUE — a car spawns with FUEL 10,000,
    /// not 7,500.</b> False restores <c>vehicle.ts:252-260</c>'s 7,500, which is what every
    /// non-parachute vehicle this server has ever built carried.
    ///
    /// <para>
    /// Both vehicles in the reference implementation's admin capture report FUEL <b>10,000</b> — the BR
    /// Offroader in its <c>0xdc</c> and its <c>8e00</c>
    /// (<c>packets_1119_53544.log:2836, 2845</c>) and the lobby Offroader in its own
    /// (<c>packets_1118_62892.log:1728, 1735</c>). 10,000 is also what the reference gives a
    /// PARACHUTE, so on the reference build it is simply the full tank for everything.
    /// </para>
    /// <para>
    /// Worth stating because it is half of the out-of-fuel candidate pair: a client handed 7,500
    /// out of an unknown maximum, or handed nothing at all
    /// (<see cref="ZoneVehicles.FullVehicleResources"/>), has no way to read "full".
    /// </para>
    /// </summary>
    internal static readonly bool CaptureFullTank = true;

    /// <summary>10,000 — FUEL in both captured vehicles and in the reference's parachute.</summary>
    internal const uint CaptureFuel = 10_000;

    /// <summary><c>ResourceIds.FUEL</c> at spawn (<c>vehicle.ts:252-260</c>), with round 33's
    /// captured full tank. See <see cref="CaptureFullTank"/>.</summary>
    private static uint FuelFor(uint vehicleId) =>
        vehicleId == VehicleIdParachute || CaptureFullTank ? CaptureFuel : 7_500u;
}
