using System.Text;

namespace LoginServer.Zone;

/// <summary>
/// <b>THE STAGING-COMPOUND LOOT CENSUS</b> — round 33, item 8 — and the answer it produces is a
/// negative, which is why it is worth a file of its own rather than a paragraph in a report.
///
/// <para>
/// <b>What the reference server sends in the compound.</b> Every <c>d7 AddLightweightNpc</c> and
/// <c>db00 LightweightToFullNpc</c> in the reference implementation's ADMIN capture's 50-second match session
/// (<c>out\ingest-admin-20260822-part1\packets_1119_53544.log</c>) decoded field-by-field against
/// <c>lightWeightNpcSchema</c>. Ten <c>d7</c> and two <c>db00</c>, and that is the complete set:
/// </para>
/// <code>
///  L  |  +ms   | guid              | model | scale | position                  | put isl f2 | what
/// -----+--------+-------------------+-------+-------+---------------------------+------------+------
///  2022|   9788 | 0x1               |     2 | 0.001 | (0, 0, 0)                 |  0   0   0 | paperdoll
///  2306|  11430 | 0x1               |     2 | 0.001 | (0, 0, 0)                 |  0   0   0 | paperdoll (again)
///  2663|  13365 | 0x4c0065c5a6a52091|  9884 | 1     | (-280.9, 506.2, -4880.1)  |  1   1  16 | DOOR
///  2666|  13365 | 0xba1b55ed60c66427|  9884 | 1     | (-249.9, 506.4, -4948.7)  |  1   1  16 | DOOR
///  2667|  13373 | 0xdd4138f433533eb4|  9581 | 1     | (-268.5, 506.1, -4870.7)  |  0   0   0 | prop (0f45'd)
///  2668|  13373 | 0xf738ac7731c4b943|  9884 | 1     | (-280.9, 506.2, -4852.5)  |  1   1  16 | DOOR
///  2669|  13373 | 0x3d93eca3f5ea5379|  9884 | 1     | (-290.8, 506.2, -4850.8)  |  1   1  16 | DOOR
///  2670|  13382 | 0xf955b12d07bc9e71|  9884 | 1     | (-285.5, 506.3, -4848.4)  |  1   1  16 | DOOR
///  5285|  23977 | 0x5a4ac9db6a0f39a9|  9736 | 1     | (-225.3, 506.5, -4887.1)  |  0   1   0 | the player's 1st DROP
///  5555|  25021 | 0x03b5ad3bb8a40ff0|  9249 | 1     | (-225.3, 506.5, -4887.1)  |  0   1   0 | the player's 2nd DROP
///  2389|  11847 | db00 promotion of guid 0x1 (the paperdoll), 229 B
/// </code>
/// <para>
/// <b>So the reference implementation's staging compound contains NO GROUND LOOT AT ALL.</b> Five doors
/// (<c>positionUpdateType 1</c> + <c>flags2 16</c> = this project's own door signature), one
/// static prop, and the two objects the player created by dropping guns. Nothing was spawned for
/// him to pick up, and the client agrees: he opened the inventory panel four times (+22,995,
/// +26,092, +28,379, +30,463 ms) and the PROXIMITY list is empty in every frame, and there is not
/// one <c>f9</c> ProximateItems packet in the whole session.
/// </para>
/// <para>
/// ⚠️ <b>SCOPE, stated out loud: this is COMPOUND loot only.</b> Part 1 never leaves the staging
/// compound — no plane, no drop, no house. It says nothing about what the reference server spawns in Z2's
/// towns, and the round-26 <c>ReferenceLootParity</c> census (booted from the reference's own TS loot builder,
/// 19.6-19.8 k items) remains the authority for that. This file only removes loot from the ONE
/// place the reference wire proves has none.
/// </para>
///
/// <para>
/// <b>The position match is not a coincidence.</b> the reference's doors sit between x -290.8 and -249.9 and
/// z -4948.7 and -4848.4; <see cref="ZoneStagingCompound.CentreX"/> / <c>CentreZ</c> are
/// (-234.79, -4872.87) and its spawn ring is 85 m. Both servers are describing the same building
/// at the same Z2 coordinates, which is what makes the diff meaningful.
/// </para>
/// </summary>
internal static class ZoneCompoundLoot
{
    /// <summary>
    /// <b>OFF-SWITCH — ROUND 33 (default ON = the reference implementation's behaviour).</b> True: no ground loot is
    /// spawned inside <see cref="ParityRadius"/> of the staging compound, which is what the reference wire
    /// shows across a 50-second walk with four inventory opens and an empty PROXIMITY every time.
    /// False: the compound gets whatever the Z2 loot tables put there, i.e. rounds 22-32.
    ///
    /// <para>
    /// This is deliberately a SUPPRESSION and not a re-tuning. Nothing in part 1 licenses a
    /// different density, a different item mix or different positions anywhere else in the world,
    /// so nothing else is touched — see this class's scope note.
    /// </para>
    /// </summary>
    internal const bool CompoundLootParity = true;

    /// <summary>
    /// How far from the compound centre the suppression reaches. 100 m: the reference's furthest compound
    /// entity is the door at (-249.9, -4948.7), 77.6 m from
    /// (<see cref="ZoneStagingCompound.CentreX"/>, <c>CentreZ</c>), and the compound's own spawn
    /// ring is 85 m (<see cref="ZoneStagingCompound.SpreadRadius"/>). 100 covers both with a
    /// margin and stops well short of the nearest Z2 town.
    /// </summary>
    internal const float ParityRadius = 100f;

    /// <summary>How many ground-loot spawns this switch has suppressed since boot.</summary>
    internal static int Suppressed;

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 33 (default ON = the reference implementation's byte).</b> True: a door inside the
    /// compound whose actor resolves to <see cref="IndustrialDoorModel"/> is sent as
    /// <see cref="CapturedCompoundDoorModelId"/> instead. False: the reference's map, i.e. rounds
    /// 22-32.
    ///
    /// <para>
    /// <b>The diff, and it is exact.</b> Our five compound doors and the reference's five compound doors sit
    /// at the same five positions to a tenth of a metre — (-280.9, -4880.1), (-280.9, -4852.5),
    /// (-285.5, -4848.4), (-290.8, -4850.8), (-249.9, -4948.7). Our
    /// <c>out\z2_zone\Z2_doors.json</c> calls all five
    /// <c>Common_DPO_DoorProxy_Industrial.adr</c>, and the reference's own
    /// <c>DOOR_PROXY_MODEL_ID</c> (<c>worldobjectmanager.ts:57</c>) maps that to <b>9903</b>
    /// (Doors_Industrial_01). the reference's live server sends <b>9884</b> (Doors_Commercial_01) at all
    /// five. So either the reference's zone extraction names a different actor there or the reference build's map
    /// differs from the checked-in source — and law 1 puts the reference wire above the reference's source either way.
    /// </para>
    /// <para>
    /// <b>Scoped to the compound on purpose.</b> The evidence is five instances in one building.
    /// Remapping every Industrial proxy in Z2 off five samples would be an extrapolation, and the
    /// compound is the one place the player is guaranteed to stand in every match.
    /// </para>
    /// <para>
    /// <b>NOT changed, and named so the next reader does not have to re-derive it:</b> the reference's five
    /// doors carry <c>useCollision = 0</c> where ours carry the Doors.txt definition id (12 for
    /// industrial, 2 for the rest). Round 23 proved from the client's own
    /// <c>FUN_140515c80</c> that this slot gates the door ANIMATION COMPONENT and that a zero
    /// there makes <c>Character.DoorState</c> a silent no-op — and this server's doors are
    /// click-proven to swing since round 27. Copying the reference's 0 would trade a proven swing for wire
    /// parity on a field whose behaviour we understand. Recorded, not adopted.
    /// </para>
    /// </summary>
    internal const bool CapturedCompoundDoorModel = true;

    /// <summary><c>Doors_Industrial_01</c> — what our map resolves the compound's five door
    /// proxies to.</summary>
    internal const uint IndustrialDoorModel = 9903;

    /// <summary><c>Doors_Commercial_01</c> — what the reference wire carries at the same five positions
    /// (L2663, L2666, L2668, L2669, L2670).</summary>
    internal const uint CapturedCompoundDoorModelId = 9884;

    /// <summary>How many compound doors were remapped at world build.</summary>
    internal static int DoorsRemapped;

    /// <summary>
    /// The model id a door at this position should carry. Identity for everything outside the
    /// compound and for every model but the industrial one.
    /// </summary>
    internal static uint DoorModelAt(uint modelId, float x, float z)
    {
#pragma warning disable CS0162 // unreachable in the OFF position of a const switch, by design
        if (!CapturedCompoundDoorModel
            || modelId != IndustrialDoorModel
            || !InsideCompound(x, z))
        {
            return modelId;
        }
#pragma warning restore CS0162

        DoorsRemapped++;
        return CapturedCompoundDoorModelId;
    }

    /// <summary>True when the given XZ is inside the compound's loot-free radius.</summary>
    internal static bool InsideCompound(float x, float z)
    {
        float dx = x - ZoneStagingCompound.CentreX;
        float dz = z - ZoneStagingCompound.CentreZ;

        return (dx * dx) + (dz * dz) <= ParityRadius * ParityRadius;
    }

    /// <summary>
    /// The gate <see cref="ZoneWorldObjects"/> asks before it places a ground-loot item. False
    /// means "do not place this one".
    /// </summary>
    internal static bool AllowsLootAt(float x, float z)
    {
#pragma warning disable CS0162 // unreachable in the OFF position of a const switch, by design
        if (!CompoundLootParity || !InsideCompound(x, z))
        {
            return true;
        }
#pragma warning restore CS0162

        Suppressed++;
        return false;
    }

    /// <summary>
    /// Writes the census the report's table is built from: every entity this server places inside
    /// <see cref="ParityRadius"/> of the compound, with kind, item definition, model and position,
    /// next to the reference's ten. Called by <c>--dump-compound-loot</c>.
    /// </summary>
    internal static void Dump(string path)
    {
        if (!ZoneWorldObjects.Populated)
        {
            ZoneWorldObjects.Build();
        }

        var sb = new StringBuilder();

        sb.AppendLine("# Staging-compound entity census");
        sb.AppendLine();
        sb.AppendLine(
            $"centre ({ZoneStagingCompound.CentreX:0.00}, {ZoneStagingCompound.CentreZ:0.00}) "
                + $"radius {ParityRadius:0} m; loot seed {ZoneWorldObjects.LootSeed}; "
                + $"CompoundLootParity={CompoundLootParity}");
        sb.AppendLine();
        sb.AppendLine("| kind | itemDef | model | x | y | z | guid |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|---|");

        int loot = 0, doors = 0, vehicles = 0;

        foreach (WorldEntity entity in ZoneWorldObjects.Near(
                     ZoneStagingCompound.CentreX, ZoneStagingCompound.CentreZ, ParityRadius))
        {
            if (!InsideCompound(entity.X, entity.Z))
            {
                continue;
            }

            switch (entity.Kind)
            {
                case WorldEntityKind.Loot: loot++; break;
                case WorldEntityKind.Door: doors++; break;
                default: vehicles++; break;
            }

            sb.AppendLine(
                $"| {entity.Kind} | {entity.ItemDefinitionId} | {entity.ModelId} | "
                    + $"{entity.X:0.0} | {entity.Y:0.0} | {entity.Z:0.0} | 0x{entity.CharacterId:x16} |");
        }

        sb.AppendLine();
        sb.AppendLine(
            $"OURS: {loot} ground-loot, {doors} door(s), {vehicles} vehicle(s) inside the radius.");
        sb.AppendLine(
            "the reference's (packets_1119_53544.log, all ten d7): 0 ground-loot, 5 doors, 1 prop, "
                + "2 player-dropped items. See this class's remarks for the decoded table.");
        sb.AppendLine($"suppressed by CompoundLootParity at build time: {Suppressed}");

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, sb.ToString());

        Console.WriteLine(
            $"[COMPOUND] census -> {path}: {loot} ground-loot, {doors} door(s), "
                + $"{vehicles} vehicle(s) within {ParityRadius:0} m of the staging compound; "
                + $"{Suppressed} loot spawn(s) suppressed by CompoundLootParity. the reference wire: 0 "
                + "ground-loot, 5 doors, 1 prop.");
    }

    /// <summary>Boot line — printed once so a click-test log states the rule.</summary>
    internal static void Announce()
    {
        Console.WriteLine(
            $"[COMPOUND] CompoundLootParity={CompoundLootParity} radius {ParityRadius:0} m around "
                + $"({ZoneStagingCompound.CentreX:0.0}, {ZoneStagingCompound.CentreZ:0.0}) — "
                + $"{Suppressed} ground-loot spawn(s) suppressed (the reference's compound has none: 10 d7 = "
                + "5 doors + 1 prop + 2 player drops + 2 paperdolls); "
                + $"CapturedCompoundDoorModel={CapturedCompoundDoorModel} remapped {DoorsRemapped} "
                + $"door(s) {IndustrialDoorModel} -> {CapturedCompoundDoorModelId}");
    }
}
