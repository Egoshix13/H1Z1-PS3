namespace LoginServer.Zone;

/// <summary>
/// <b>ROUND 35 (r35-vehicle, item 2) — the fuel gauge that moves and the durability that drops.</b>
///
/// <para>
/// The user's 19:53 verdict: <i>"durability and fuel do not go down"</i>, and the 19:53 server log
/// says exactly why. FUEL and CONDITION existed as two numbers on
/// <see cref="VehicleInstance"/>, were written into the <c>0xdc</c> and the mount <c>8e00</c>
/// (round 33), and were then <b>never touched again by anything</b>: no consumer, no timer, no
/// damage sink. Round 34's own report says it in as many words — <i>"the vehicle's 8e00 went out
/// once at mount (207 B, FUEL 10,000 + CONDITION) and never again"</i>.
/// </para>
///
/// <para><b>What the reference does, and where each number comes from.</b></para>
/// <list type="number">
/// <item><b>Fuel.</b> <c>entities/vehicle.ts:1120-1157</c> <c>startResourceUpdater</c>: a
///   <b>3,000 ms</b> timer that runs only while the engine is on. Each tick
///   <c>fuelLoss = engineRPM * 0.003 * (getTurboState() ? 4 : 1)</c>, clamped at 0; at zero the
///   engine is stopped and the driver is told; and every tick — burning or not — broadcasts a
///   type-3 <c>ResourceEvent</c> for FUEL to everyone who has the vehicle spawned.</item>
/// <item><b>engineRPM</b> is not the server's invention: it rides in the driving client's own
///   position update, flag <c>0x800</c> (<see cref="ZonePositionUpdate"/>), which this server has
///   parsed and discarded since the parser was written. That is the missing input that made the
///   reference's formula unportable before this round.</item>
/// <item><b>Condition.</b> <c>entities/vehicle.ts:593-694</c> <c>damage()</c>: subtract, then a
///   four-stage damage-effect ladder at 50,000 / 35,000 / 20,000 / 10,000 (one
///   <c>Command.PlayDialogEffect</c> per stage CHANGE, never per hit), then a type-3
///   <c>ResourceEvent</c> for CONDITION. At or below zero the car is destroyed.</item>
/// <item><b>What damages it.</b> Two client reports, and this client sends both:
///   <list type="bullet">
///   <item><c>0xaa VehicleCollision</c> — <c>{transientId, f32 damage}</c>. The reference ignores
///     <c>damage &lt;= 100</c> and otherwise applies <c>damage * 4</c>
///     (<c>zonepackethandlers.ts:1012-1030</c>). <b>PROVEN present in the 19:53 session</b>:
///     <c>server.log.utf8.txt</c> L2769 (transient 100000001, 14.92 — the parachute, under the
///     threshold) and L16671 (transient 100000002 = the Offroader, <b>146.28</b>, and the "(x10
///     now)" counter says ten of them). Every one was decoded, logged and thrown away, because
///     <c>ZoneClientTelemetry.ApplyVehicleCollisionDamage</c> was false with the comment "vehicles
///     agent owns it". This round is the vehicles agent.</item>
///   <item><c>0x8f01 Collision.Damage</c> naming the VEHICLE — <c>zonepackethandlers.ts:1005-1010</c>.
///     Twelve of these reached <see cref="ZoneCombat"/> in the same session, every one logged
///     <c>"collision names 0xd000000000000002 … a vehicle or world object … no model"</c> and
///     dropped (L15375-L20741).</item>
///   </list></item>
/// </list>
///
/// <para>
/// <b>⚠ The reference's collision window does not fit this client, and the switch says so.</b>
/// <c>zonepackethandlers.ts:1006</c> applies <c>damage / 50</c> only when
/// <c>damage &gt; 5000 &amp;&amp; damage &lt; 5500</c>. Of the twelve vehicle-named reports in the
/// 19:53 session (80,943 · 1,006 · 127,880 · 576 · 360,156 · 5,416 · 48,753 · 784 · 33,064 ·
/// 8,327 · 40,981 · 4,649 · …) exactly ONE lands in that band, so a faithful port drops 108 points
/// off 100,000 in a whole session — which is the user's complaint again, with a citation. The
/// reference's DIVISOR is kept (<c>damage / 50</c>) and the band is replaced by a floor
/// (<see cref="CollisionDamageFloor"/>) plus the same burst rule <see cref="ZoneCombat"/> already
/// uses for players, so one impact costs its peak once. Over the 19:53 drive that is ~26,000
/// points — a car that visibly wears out over a match and does not die in one bump. Both
/// behaviours ship: <see cref="ReferenceCollisionWindowOnly"/> is the one flip back to the
/// reference's literal band. THE NUMBERS ARE CALIBRATION, NOT A CAPTURE — no capture of anyone's
/// server contains a vehicle CONDITION update at all (r33's open question 8).
/// </para>
/// </summary>
internal static class ZoneVehicleResources
{
    /// <summary>
    /// <b>OFF-SWITCH (round 35), DEFAULT TRUE — fuel burns and condition drops.</b> False is
    /// rounds 1-34 exactly: no resource timer, no damage sink, no <c>8e00</c> after the mount
    /// burst, and the two numbers stay at their spawn values forever.
    /// </summary>
    internal static readonly bool VehicleFuelAndCondition = true;

    /// <summary>
    /// <b>OFF-SWITCH, DEFAULT FALSE — apply the reference's literal collision band.</b> True
    /// restores <c>damage &gt; 5000 &amp;&amp; damage &lt; 5500</c> from
    /// <c>zonepackethandlers.ts:1006</c>; see this class's remarks for why the default is the
    /// floor instead, and what it costs on the click-tested session.
    /// </summary>
    internal static readonly bool ReferenceCollisionWindowOnly = false;

    /// <summary>3,000 ms — <c>startResourceUpdater</c>'s timer, exactly
    /// (<c>entities/vehicle.ts:1156</c>).</summary>
    internal const long ResourceTickMs = 3_000;

    /// <summary>0.003 — the reference's fuel coefficient per RPM per tick
    /// (<c>entities/vehicle.ts:1129-1131</c>).</summary>
    internal const float FuelPerRpm = 0.003f;

    /// <summary>×4 while the boost is held — the reference's turbo multiplier, same line.</summary>
    internal const float TurboFuelMultiplier = 4f;

    /// <summary>
    /// The reference's divisor for a self-reported vehicle collision:
    /// <c>vehicle.damage({damage: damage / 50})</c> (<c>zonepackethandlers.ts:1008</c>).
    /// </summary>
    internal const uint CollisionDamageDivisor = 50;

    /// <summary>
    /// ×4 — the reference's multiplier for a <c>0xaa VehicleCollision</c> report
    /// (<c>zonepackethandlers.ts:1029</c>).
    /// </summary>
    internal const float VehicleCollisionMultiplier = 4f;

    /// <summary>100 — the reference's floor for a <c>0xaa</c> report, unchanged
    /// (<c>zonepackethandlers.ts:1028</c>).</summary>
    internal const float VehicleCollisionFloor = 100f;

    /// <summary>
    /// The floor that replaces the reference's 5000-5500 band for <c>0x8f01</c> reports naming a
    /// vehicle. 1,000 raw = 20 condition — below it are the client's idle physics-settle reports
    /// (the 19:53 session's 576 / 784 / 12 / 6 / 124 / 273 / 134), above it are the ones that
    /// coincide with the user actually hitting something.
    /// </summary>
    internal const uint CollisionDamageFloor = 1_000;

    /// <summary>
    /// One impact must cost its peak once, not once per packet — the same correction round 25
    /// made for the player (see <c>ZoneCombat.CollisionBurstAccounting</c>), applied to the car.
    /// </summary>
    internal const long CollisionBurstWindowMs = 500;

    /// <summary>The reference's four damage-effect thresholds
    /// (<c>entities/vehicle.ts:625-665</c>).</summary>
    private const uint Stage1Below = 50_000;
    private const uint Stage2Below = 35_000;
    private const uint Stage3Below = 20_000;
    private const uint Stage4Below = 10_000;

    /// <summary><c>ResourceIds.FUEL</c> / <c>ResourceTypes.FUEL</c> — the ids the reference implementation's
    /// <c>dc</c> and <c>8e00</c> carry (396 / 50), already constants in
    /// <see cref="ZoneVehicles"/>; repeated here because the type-3 writer takes them
    /// individually.</summary>
    internal const uint ResourceIdFuel = 396;

    internal const uint ResourceTypeFuel = 50;

    internal const uint ResourceIdCondition = 561;

    internal const uint ResourceTypeCondition = 1;

    /// <summary>
    /// <c>sendNoFuelAlert</c> (<c>entities/vehicle.ts:808-813</c>), verbatim including its double
    /// space — the reference's string is the client-facing text and is not ours to tidy.
    /// </summary>
    internal const string NoFuelAlert =
        "This vehicle will not run without fuel.  It can be created from animal fat or from corn "
            + "based ethanol.";

    private static long _ticks;
    private static long _fuelPacketsSent;
    private static long _conditionPacketsSent;
    private static long _enginesStoppedDry;

    // ---- the 3 s fuel timer --------------------------------------------------------------------

    /// <summary>
    /// The reference's <c>startResourceUpdater</c>, run off the zone's own 250 ms sweep rather
    /// than a per-vehicle <c>setTimeout</c>: ONE clock (law 8), and a vehicle whose engine stops
    /// simply stops being due.
    /// </summary>
    public static void OnSweep()
    {
        if (!VehicleFuelAndCondition) { return; }

        long now = ZoneHeartbeat.ServerClockMs;

        foreach (VehicleInstance vehicle in ZoneVehicleRegistry.All())
        {
            if (!vehicle.EngineOn || vehicle.IsParachute)
            {
                // `if (!this.engineOn) { delete this.resourcesUpdater; return; }` — the timer does
                // not run for a stopped engine, and a parachute never has one.
                vehicle.NextResourceTickMs = 0;
                continue;
            }

            if (vehicle.NextResourceTickMs == 0)
            {
                vehicle.NextResourceTickMs = now + ResourceTickMs;
                continue;
            }

            if (now < vehicle.NextResourceTickMs) { continue; }

            vehicle.NextResourceTickMs = now + ResourceTickMs;
            Tick(vehicle);
        }
    }

    /// <summary>One 3-second fuel tick for one vehicle. Public for the self-test, which cannot
    /// wait three seconds per assertion.</summary>
    internal static void Tick(VehicleInstance vehicle)
    {
        _ticks++;

        uint before = vehicle.Fuel;

        if (vehicle.EngineRpm > 0f)
        {
            float loss = vehicle.EngineRpm * FuelPerRpm
                * (vehicle.TurboOn ? TurboFuelMultiplier : 1f);

            vehicle.Fuel = loss >= vehicle.Fuel ? 0u : vehicle.Fuel - (uint)MathF.Round(loss);
        }

        if (vehicle.Fuel == 0 && vehicle.EngineOn)
        {
            _enginesStoppedDry++;
            StopEngineDry(vehicle);
        }

        // The reference broadcasts the FUEL row on EVERY tick, whether it moved or not
        // (entities/vehicle.ts:1143-1149) — the client's gauge is a push, not a poll.
        BroadcastResource(vehicle, ResourceIdFuel, ResourceTypeFuel, vehicle.Fuel);
        _fuelPacketsSent++;

        if (before != vehicle.Fuel && (before / 500) != (vehicle.Fuel / 500))
        {
            Console.WriteLine(
                $"[VEHFUEL] 0x{vehicle.CharacterId:x16} ({vehicle.Name}) fuel {before} -> "
                    + $"{vehicle.Fuel} (rpm {vehicle.EngineRpm:0}"
                    + (vehicle.TurboOn ? ", BOOST x4" : string.Empty)
                    + $", {ResourceTickMs} ms tick)");
        }
    }

    private static void StopEngineDry(VehicleInstance vehicle)
    {
        vehicle.EngineOn = false;
        vehicle.NextResourceTickMs = 0;

        Console.WriteLine(
            $"[VEHFUEL] 0x{vehicle.CharacterId:x16} ({vehicle.Name}) is OUT OF FUEL — engine "
                + "stopped (entities/vehicle.ts:1135-1141)");

        byte[] engineOff = ZoneMount.Engine(vehicle.CharacterId, on: false);
        byte[] alert = ZoneAccounts.TextAlert(NoFuelAlert);

        foreach (ZoneSession viewer in PlayerRegistry.Sessions)
        {
            bool aboard = vehicle.SeatOf(viewer.Character.CharacterId) >= 0;

            if (!aboard && !viewer.SpawnedEntities.Contains(vehicle.CharacterId)) { continue; }

            ZonePacketHandler.PushTo(
                viewer, aboard ? [engineOff, alert] : [engineOff]);
        }
    }

    // ---- condition ------------------------------------------------------------------------------

    /// <summary>
    /// <c>0x8f01 Collision.Damage</c> naming a vehicle — the arm <see cref="ZoneCombat"/> used to
    /// log and drop. Returns the condition points actually charged.
    /// </summary>
    public static uint OnSelfReportedCollision(
        ZoneSession? actor, VehicleInstance vehicle, uint rawDamage, long nowMs)
    {
        if (!VehicleFuelAndCondition) { return 0; }

        if (ReferenceCollisionWindowOnly)
        {
            if (rawDamage is <= 5_000 or >= 5_500) { return 0; }

            return Damage(actor, vehicle, rawDamage / CollisionDamageDivisor, "Collision.Damage");
        }

        if (rawDamage < CollisionDamageFloor) { return 0; }

        // The burst rule: within the window an impact costs its PEAK, once. Identical in shape to
        // ZoneCombat's player-side accounting and for the same reason — the client reports one
        // wall as a ramp of packets, and charging each of them killed a player in round 25.
        uint charged = rawDamage;

        if (nowMs - vehicle.LastCollisionAtMs < CollisionBurstWindowMs)
        {
            charged = rawDamage > vehicle.CollisionBurstPeak
                ? rawDamage - vehicle.CollisionBurstPeak
                : 0u;
        }
        else
        {
            vehicle.CollisionBurstPeak = 0;
        }

        vehicle.CollisionBurstPeak = Math.Max(vehicle.CollisionBurstPeak, rawDamage);
        vehicle.LastCollisionAtMs = nowMs;

        return charged == 0
            ? 0
            : Damage(actor, vehicle, charged / CollisionDamageDivisor, "Collision.Damage");
    }

    /// <summary>
    /// <c>0xaa VehicleCollision</c> — <c>zonepackethandlers.ts:1012-1030</c>, unchanged: under 100
    /// is ignored, everything else is <c>damage * 4</c>.
    /// </summary>
    public static uint OnVehicleCollisionReport(
        ZoneSession? actor, VehicleInstance vehicle, float reported)
    {
        if (!VehicleFuelAndCondition || reported <= VehicleCollisionFloor) { return 0; }

        return Damage(
            actor,
            vehicle,
            (uint)MathF.Round(reported * VehicleCollisionMultiplier),
            "VehicleCollision");
    }

    /// <summary>
    /// <c>Vehicle2016.damage</c> (<c>entities/vehicle.ts:593-694</c>): subtract, walk the
    /// four-stage effect ladder, broadcast the CONDITION row. The reference's destroy-on-zero is
    /// NOT ported — this server has no vehicle explosion, no wreck entity and no
    /// <c>deleteEntity</c> for a car, and a car that silently vanishes under its driver is worse
    /// than a car at 0 condition that still rolls. The floor is 1 and the report says so.
    /// </summary>
    private static uint Damage(
        ZoneSession? actor, VehicleInstance vehicle, uint points, string cause)
    {
        if (points == 0 || vehicle.IsParachute) { return 0; }

        uint before = vehicle.Condition;
        vehicle.Condition = points >= vehicle.Condition ? 1u : vehicle.Condition - points;

        int stage = StageFor(vehicle.Condition);
        byte[]? effect = null;

        if (stage != vehicle.DamageStage)
        {
            vehicle.DamageStage = stage;
            uint effectId = DamageEffectFor(vehicle.VehicleId, stage);

            if (effectId != 0)
            {
                effect = ZoneCombatThrowables.PlayDialogEffect(vehicle.CharacterId, effectId);
            }
        }

        BroadcastResource(
            vehicle, ResourceIdCondition, ResourceTypeCondition, vehicle.Condition, effect);
        _conditionPacketsSent++;

        Console.WriteLine(
            $"[VEHCOND] 0x{vehicle.CharacterId:x16} ({vehicle.Name}) {cause} -{points} — "
                + $"condition {before} -> {vehicle.Condition}"
                + (effect is null ? string.Empty : $", damage stage {stage} effect")
                + $" [reported by {(actor is null ? "server" : actor.Remote.ToString())}]");

        return points;
    }

    private static int StageFor(uint condition) => condition switch
    {
        <= Stage4Below => 4,
        <= Stage3Below => 3,
        <= Stage2Below => 2,
        <= Stage1Below => 1,
        _ => 0,
    };

    /// <summary>
    /// The reference's per-model damage effects (<c>entities/vehicle.ts:320-377</c>), each id
    /// re-verified against the CLIENT's own <c>ActorCompositeEffectDefinitions.xml</c>:
    /// Offroader 182/181/180/5227, Pickup 325/324/323/5228, Police 285/284/283/5229,
    /// ATV 360/359/358/5226.
    /// </summary>
    internal static uint DamageEffectFor(uint vehicleId, int stage) => (vehicleId, stage) switch
    {
        (ZoneVehicleRegistry.VehicleIdOffroader, 1) => 182,
        (ZoneVehicleRegistry.VehicleIdOffroader, 2) => 181,
        (ZoneVehicleRegistry.VehicleIdOffroader, 3) => 180,
        (ZoneVehicleRegistry.VehicleIdOffroader, 4) => 5227,
        (ZoneVehicleRegistry.VehicleIdPickup, 1) => 325,
        (ZoneVehicleRegistry.VehicleIdPickup, 2) => 324,
        (ZoneVehicleRegistry.VehicleIdPickup, 3) => 323,
        (ZoneVehicleRegistry.VehicleIdPickup, 4) => 5228,
        (ZoneVehicleRegistry.VehicleIdPoliceCar, 1) => 285,
        (ZoneVehicleRegistry.VehicleIdPoliceCar, 2) => 284,
        (ZoneVehicleRegistry.VehicleIdPoliceCar, 3) => 283,
        (ZoneVehicleRegistry.VehicleIdPoliceCar, 4) => 5229,
        (ZoneVehicleRegistry.VehicleIdAtv, 1) => 360,
        (ZoneVehicleRegistry.VehicleIdAtv, 2) => 359,
        (ZoneVehicleRegistry.VehicleIdAtv, 3) => 358,
        (ZoneVehicleRegistry.VehicleIdAtv, 4) => 5226,
        _ => 0,
    };

    // ---- fan-out ---------------------------------------------------------------------------------

    /// <summary>
    /// <c>updateResourceToAllWithSpawnedEntity</c> (<c>zoneserver.ts:5396-5419</c>): one type-3
    /// <c>ResourceEvent</c> to everybody who has this vehicle spawned. The occupants get it too
    /// even if the vehicle is not in their own spawned set — the driver is INSIDE it, and their
    /// gauge is the whole point.
    /// </summary>
    internal static int BroadcastResource(
        VehicleInstance vehicle, uint resourceId, uint resourceType, uint value,
        byte[]? extra = null)
    {
        byte[] packet = ZoneCombatWire.ResourceEventUpdate(
            0, vehicle.CharacterId, resourceId, resourceType, value);

        int told = 0;

        foreach (ZoneSession viewer in PlayerRegistry.Sessions)
        {
            if (vehicle.SeatOf(viewer.Character.CharacterId) < 0
                && !viewer.SpawnedEntities.Contains(vehicle.CharacterId))
            {
                continue;
            }

            ZonePacketHandler.PushTo(
                viewer, extra is null ? [packet] : [packet, extra]);
            told++;
        }

        return told;
    }

    /// <summary>Test hook: the census counters, so a self-test can prove packets were built.</summary>
    internal static (long Ticks, long Fuel, long Condition, long Dry) Census() =>
        (_ticks, _fuelPacketsSent, _conditionPacketsSent, _enginesStoppedDry);

    internal static void ResetCensus()
    {
        _ticks = 0;
        _fuelPacketsSent = 0;
        _conditionPacketsSent = 0;
        _enginesStoppedDry = 0;
    }

    public static void SelfCheck()
    {
        Console.WriteLine(
            $"[VEHFUEL] fuel + condition: VehicleFuelAndCondition={VehicleFuelAndCondition}, "
                + $"tick {ResourceTickMs} ms, loss = engineRPM x {FuelPerRpm} x "
                + $"{TurboFuelMultiplier} when boosting (entities/vehicle.ts:1129), engine stops "
                + "at 0 with the reference's no-fuel alert. CONDITION: 0xaa VehicleCollision "
                + $"> {VehicleCollisionFloor:0} applies x{VehicleCollisionMultiplier:0}; "
                + "0x8f01 naming the vehicle applies raw/"
                + $"{CollisionDamageDivisor} "
                + (ReferenceCollisionWindowOnly
                    ? "inside the reference's 5000-5500 band (ReferenceCollisionWindowOnly=true)"
                    : $"above a {CollisionDamageFloor} floor, one peak per {CollisionBurstWindowMs}"
                        + " ms burst (the reference's 5000-5500 band caught 1 of the 12 reports in "
                        + "the 19:53 click session — see ZoneVehicleResources' remarks)")
                + $". Damage stages at {Stage1Below}/{Stage2Below}/{Stage3Below}/{Stage4Below}.");
    }
}
