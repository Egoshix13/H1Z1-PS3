using System.Text.Json;
using LoginServer.Data;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// <b>ROUND 35 (r35-vehicle, item 1) — the fences a car drives through.</b>
///
/// <para>
/// The user's 19:53 verdict: <i>"cars work and can boost but they cannot go through destructible
/// objects such as fences"</i>. This server had no idea a destructible object existed: a grep of
/// the whole tree for <c>fence</c> / <c>destructible</c> / <c>destroyable</c> before this round
/// returned documentation comments and nothing else. Z2's fences are drawn by the CLIENT out of
/// its own zone geometry, so to the server they were as invisible as they were solid.
/// </para>
///
/// <para><b>How the reference does it</b> (<c>ZoneServer2016</c>):</para>
/// <list type="number">
/// <item><c>worldobjectmanager.ts:1220-1241</c> builds a <c>Destroyable</c> entity per instance of
///   <c>Z1_destroyables.json</c> and pushes its terrain-object id onto
///   <c>_destroyableDTOlist</c>;</item>
/// <item><c>zonepackethandlers.ts:912-943</c> — <c>CollisionDamage</c>: when the client reports a
///   collision whose <c>objectCharacterId</c> is a VEHICLE with the engine running, every
///   destroyable within <b>4.5 m</b> of the reported position (at most <b>5</b> per report) takes
///   <c>1000000</c> damage, which is unconditionally lethal;</item>
/// <item><c>destroyable.ts:214-247</c> — <c>destroy()</c> removes the entity from every client and
///   plays that model family's own <c>PFX_Damage_*</c> composite effect.</item>
/// </list>
///
/// <para>
/// <b>Two things had to change to bring that to Z2, and both are evidence, not preference.</b>
/// </para>
/// <list type="number">
/// <item><b>The reference's destructible LIST is the wrong map.</b> Its 22 model families
///   (<c>Common_Props_ChainLinkFence1x1</c>, <c>Common_Props_Fences_WoodPlanksGrey*</c>,
///   <c>Common_Props_Fence_Ranch*</c>, <c>Common_Props_Signs_StopSign01</c> …) have
///   <b>ZERO instances on Z2</b> — counted over all 614,296 placed actors of
///   <c>out\z2_zone\Z2.objects.json</c>. Only its two window families survive the crossing. Z2's
///   fences are <c>Residential_Props_Fence_Tall01_Side01</c> (17,595),
///   <c>Farm_Props_Fences_Fence01</c> (10,021), <c>Industrial_Props_ChainLinkFence_Straight</c>
///   (6,458) and their posts and gates. Porting <c>Z1_destroyables.json</c> verbatim would have
///   shipped a destructible set that matches nothing the player can see.</item>
/// <item><b>The client's own effect table says which families are destructible.</b> The
///   reference's <c>getDestroyedEffectId</c> switch is a hand-written model → <c>PFX_Damage_*</c>
///   map, and every one of those names is a row in the client's
///   <c>ActorCompositeEffectDefinitions.xml</c>. Z2's fence families have rows of their own —
///   <c>PFX_Damage_Fence_ResidTall01</c> = 5296, <c>PFX_Damage_Fence_Farm01</c> = 5294,
///   <c>PFX_Damage_Fence_ChainLink_Industrial_Straight</c> = 5664 — and the names line up with the
///   Z2 model names one for one. A prop family with a <c>PFX_Damage_</c> effect is a prop family
///   the client was built to break. That join is the shipped
///   <c>Data\kotk\z2-destructibles.json</c> (35 families, 65,362 instances, generator
///   <c>out\wave20260822-r35\vehicle\gen-destructibles.py</c>).</item>
/// </list>
///
/// <para>
/// <b>The packet.</b> The reference spawns a server ENTITY per destroyable and removes it with
/// <c>Character.RemovePlayer</c>, which only works because it also hides the static prop with a
/// <c>DtoObjectInitialData</c> list at load — and its own source disables that whole path for
/// 1087 with the comment that the client floods
/// <c>DestructibleTerrainObjectProcessor::OverrideRuntimeModel - Could not find runtime object for
/// terrain object id</c>. This server does the same job with the ONE packet the client already
/// has for it: <c>DtoStateChange</c> (<c>0xbb 0x02 0x00</c>), which replaces a terrain object's
/// model by id — the same packet the reference uses to turn a felled tree into a stump
/// (<c>speedtreemanager.ts:185-192</c>). No entity, no stream-in, no DTO flood: one 40-odd byte
/// packet per broken fence.
/// </para>
/// <para>
/// <b>0xbb is live on THIS client</b>, decompiled: <c>out\packet_dispatcher.c</c> line 1867 is
/// <c>case 0xbb: FUN_140ac2ff0(...)</c>, in the same code page as <c>FUN_140ac44a0</c>, the
/// <c>OverrideRuntimeModel</c> function the Ghidra KB already names
/// (<c>docs\ghidra-knowledge\02-decompiled-functions-by-subsystem.md</c>). It is one of the bases
/// with no row in the client's registration table, which the KB's own section 2.1 lists alongside
/// <c>0x58</c> NpcCollision and <c>0xc9</c> Container — both live, both proven. UNPROVEN on the
/// wire is the field ORDER inside the sub-packet: it is the reference's, and if the fences do not
/// break, this is the first thing to re-derive from <c>FUN_140ac2ff0</c>.
/// </para>
/// </summary>
internal static class ZoneDestructibles
{
    /// <summary>
    /// <b>OFF-SWITCH (round 35), DEFAULT TRUE — a car breaks the fence it hits.</b> False is
    /// rounds 1-34 exactly: the index is not even loaded, no <c>0xbb</c> ever leaves this server,
    /// and every fence on Z2 is a wall.
    /// </summary>
    internal static readonly bool VehicleDestructibles = true;

    /// <summary>
    /// 4.5 m — the reference's own radius, twice: <c>_gridRange(pos, 4.5, …)</c> picks the buckets
    /// and <c>isPosInRadius(4.5, …)</c> filters them (<c>zonepackethandlers.ts:917-931</c>).
    /// </summary>
    internal const float CollisionRadiusMetres = 4.5f;

    /// <summary>5 — <c>if (destroyableCount &gt;= 5) break outer</c>
    /// (<c>zonepackethandlers.ts:927</c>). One impact never costs more than five props.</summary>
    internal const int MaxPerReport = 5;

    /// <summary>Bucket edge for the static lookup grid, metres. The reference keeps its own
    /// (<c>ZoneServer2016._DESTROYABLE_GRID_SIZE</c>); the number is a performance choice and not
    /// a wire fact.</summary>
    internal const int GridSizeMetres = 16;

    /// <summary>
    /// The model a broken prop is replaced with. <c>Weapon_Empty.adr</c> is the reference's own
    /// "this terrain object is now nothing" model — every entry of its <c>staticDTOs</c> list uses
    /// it (<c>zoneserver.ts:6124-6160</c>) — and it is model 9084 in this client's own 2017
    /// <c>Models.txt</c>, so the swap cannot fail to resolve. An empty model has no mesh and no
    /// collision, which is exactly "the car goes through the fence".
    /// </summary>
    internal const string EmptyModel = "Weapon_Empty.adr";

    private const byte DtoBase = 0xBB;

    /// <summary><c>DtoStateChange</c> = <c>0xbb0200</c> (<c>ClientProtocol_1087/dto.ts:23</c>).
    /// <c>0xbb</c> subs are u16 LE (law 2), so the header on the wire is <c>bb 02 00</c>.</summary>
    private const ushort DtoStateChangeSub = 0x0002;

    internal readonly record struct Prop(
        uint ObjectId, float X, float Y, float Z, uint EffectId, string Model);

    private static Prop[]? props;
    private static Dictionary<(int Cx, int Cz), List<int>>? grid;
    private static string note = "not loaded";

    private static readonly HashSet<uint> Destroyed = [];
    private static readonly List<byte[]> DestroyedPackets = [];
    private static readonly Lock Gate = new();

    /// <summary>Every destructible prop on Z2. Empty (loudly) when the shipped index is missing —
    /// a server that cannot find its data must still boot.</summary>
    internal static IReadOnlyList<Prop> Props
    {
        get
        {
            EnsureLoaded();
            return props!;
        }
    }

    internal static string Note
    {
        get
        {
            EnsureLoaded();
            return note;
        }
    }

    /// <summary>How many props have been broken this run.</summary>
    internal static int DestroyedCount
    {
        get { lock (Gate) { return Destroyed.Count; } }
    }

    private static void EnsureLoaded()
    {
        if (props is not null) { return; }

        if (!VehicleDestructibles)
        {
            props = [];
            grid = [];
            note = "DISABLED (ZoneDestructibles.VehicleDestructibles=false)";
            return;
        }

        try
        {
            using FileStream stream = File.OpenRead(DataConfig.Destructibles);
            DestructibleFile file =
                JsonSerializer.Deserialize<DestructibleFile>(stream, GameData.SerializerOptions)
                ?? throw new InvalidDataException("z2-destructibles.json deserialised to null");

            var kept = new List<Prop>(70_000);

            foreach (DestructibleType type in file.Types)
            {
                foreach (float[] row in type.Instances)
                {
                    if (row.Length < 4) { continue; }

                    kept.Add(new Prop(
                        (uint)row[0], row[1], row[2], row[3], type.EffectId, type.Model));
                }
            }

            props = [.. kept];
            note = $"{props.Length:N0} prop(s) in {file.Types.Count} family(ies) from {file.Source}";
        }
        catch (Exception error)
        {
            props = [];
            note = $"UNAVAILABLE ({error.GetType().Name}: {error.Message})";
        }

        var built = new Dictionary<(int, int), List<int>>((props.Length / 4) + 1);

        for (int i = 0; i < props.Length; i++)
        {
            (int, int) key = Cell(props[i].X, props[i].Z);

            if (!built.TryGetValue(key, out List<int>? bucket))
            {
                bucket = [];
                built[key] = bucket;
            }

            bucket.Add(i);
        }

        grid = built;
    }

    private static (int Cx, int Cz) Cell(float x, float z) =>
        ((int)MathF.Floor(x / GridSizeMetres), (int)MathF.Floor(z / GridSizeMetres));

    /// <summary>
    /// The reference's destructible arm of <c>CollisionDamage</c>, whole
    /// (<c>zonepackethandlers.ts:912-943</c>): break up to <see cref="MaxPerReport"/> props within
    /// <see cref="CollisionRadiusMetres"/> of the point the client reported, and tell everybody.
    /// Returns how many broke.
    /// </summary>
    /// <param name="actor">The session whose client reported the collision. Gets the packets too —
    /// it is the one that has to see the fence go.</param>
    public static int Smash(ZoneSession? actor, ulong vehicleGuid, float x, float y, float z)
    {
        if (!VehicleDestructibles) { return 0; }

        EnsureLoaded();

        if (props!.Length == 0) { return 0; }

        List<byte[]> burst = [];
        List<string> broken = [];

        lock (Gate)
        {
            (int cx, int cz) = Cell(x, z);
            int reach = (int)MathF.Ceiling(CollisionRadiusMetres / GridSizeMetres);

            for (int gx = cx - reach; gx <= cx + reach && burst.Count < MaxPerReport; gx++)
            {
                for (int gz = cz - reach; gz <= cz + reach && burst.Count < MaxPerReport; gz++)
                {
                    if (!grid!.TryGetValue((gx, gz), out List<int>? bucket)) { continue; }

                    foreach (int index in bucket)
                    {
                        if (burst.Count >= MaxPerReport) { break; }

                        Prop prop = props[index];

                        if (Destroyed.Contains(prop.ObjectId)) { continue; }
                        if (!WithinRadius(prop, x, y, z)) { continue; }

                        Destroyed.Add(prop.ObjectId);
                        byte[] packet = StateChange(prop.ObjectId, EmptyModel, prop.EffectId);
                        DestroyedPackets.Add(packet);
                        burst.Add(packet);
                        broken.Add($"{prop.Model} #{prop.ObjectId} fx {prop.EffectId}");
                    }
                }
            }
        }

        if (burst.Count == 0) { return 0; }

        int told = 0;

        lock (Gate)
        {
            foreach (ZoneSession viewer in PlayerRegistry.Sessions)
            {
                // A client that is not in the world yet gets nothing now and everything on its
                // first catch-up pass — law 6's spirit, and it keeps the two paths from sending
                // the same DtoStateChange twice.
                if (!viewer.WorldReleased) { continue; }

                ZonePacketHandler.PushTo(viewer, burst);
                viewer.DestructiblesReplayed = DestroyedPackets.Count;
                told++;
            }
        }

        Console.WriteLine(
            $"[DESTRUCT] vehicle 0x{vehicleGuid:x16} broke {burst.Count} prop(s) at "
                + $"({x:0.0}, {y:0.0}, {z:0.0}) — {string.Join(", ", broken)} — "
                + $"DtoStateChange (bb 02 00) -> {EmptyModel} to {told} client(s)");

        return burst.Count;
    }

    private static bool WithinRadius(Prop prop, float x, float y, float z)
    {
        float dx = prop.X - x;
        float dy = prop.Y - y;
        float dz = prop.Z - z;

        return (dx * dx) + (dy * dy) + (dz * dz)
            <= CollisionRadiusMetres * CollisionRadiusMetres;
    }

    /// <summary>
    /// Everything already broken, for a client that has just arrived. The reference does the same
    /// job with <c>customizeStaticDTOs</c>'s cached <c>DtoObjectInitialData</c>; replaying the
    /// state changes needs no second writer and no boot-time flood, and the list is empty until
    /// somebody actually breaks something.
    /// </summary>
    public static List<byte[]> ReplayFor(ZoneSession session)
    {
        if (!VehicleDestructibles) { return []; }

        lock (Gate)
        {
            if (session.DestructiblesReplayed >= DestroyedPackets.Count) { return []; }

            List<byte[]> catchUp = DestroyedPackets[session.DestructiblesReplayed..];
            session.DestructiblesReplayed = DestroyedPackets.Count;
            return catchUp;
        }
    }

    /// <summary>
    /// Catch-up pass on the zone's 250 ms sweep: a client that joined after somebody drove
    /// through a fence is told about it. No-op — and no allocation — until the first prop breaks.
    /// </summary>
    public static void OnSweep()
    {
        if (!VehicleDestructibles) { return; }

        lock (Gate)
        {
            if (DestroyedPackets.Count == 0) { return; }
        }

        foreach (ZoneSession session in PlayerRegistry.Sessions)
        {
            if (!session.WorldReleased) { continue; }

            List<byte[]> catchUp = ReplayFor(session);

            if (catchUp.Count > 0)
            {
                ZonePacketHandler.PushTo(session, catchUp);
                Console.WriteLine(
                    $"[DESTRUCT] {session.Remote} caught up on {catchUp.Count} prop(s) broken "
                        + "before it arrived");
            }
        }
    }

    /// <summary>
    /// <c>DtoStateChange</c> — <c>bb 02 00 | u32 objectId | string modelName | u32 effectId |
    /// f32 unk3 | bool unk4 | u32 unkDword1 | bool unk5 | bool unk6 | bool unk7 | bool unk8</c>
    /// (<c>ClientProtocol_1087/dto.ts:23-40</c>). The reference's own call sites pass
    /// <c>effectId 0, unk3 0, unk4 true</c> and let the last four default to <c>true</c>
    /// (<c>speedtreemanager.ts:185-192</c>, <c>ZoneServer2015/zoneserver.ts:1041-1047</c>); the
    /// effect id is the one field this server fills in, because a fence that vanishes silently
    /// is not a fence that breaks.
    /// </summary>
    internal static byte[] StateChange(uint objectId, string modelName, uint effectId)
    {
        var w = new PacketWriter(64);
        w.WriteUInt8(DtoBase);
        w.WriteUInt16(DtoStateChangeSub);
        w.WriteUInt32(objectId);
        w.WriteString(modelName);
        w.WriteUInt32(effectId);
        w.WriteSingle(0f);          // unk3
        w.WriteBool(true);          // unk4 — "changing this boolean change how the packet is processed"
        w.WriteUInt32(0);           // unkDword1
        w.WriteBool(true);          // unk5
        w.WriteBool(true);          // unk6
        w.WriteBool(true);          // unk7
        w.WriteBool(true);          // unk8
        return w.ToArray();
    }

    /// <summary>Test hook: forget every break. The live server never resets a zone.</summary>
    internal static void Reset()
    {
        lock (Gate)
        {
            Destroyed.Clear();
            DestroyedPackets.Clear();
        }
    }

    /// <summary>The nearest destructible prop to a point, or null. Used by the self-test and by
    /// the smoke rig, which have to aim a car at something real.</summary>
    internal static (Prop Prop, float Distance)? Nearest(float x, float y, float z)
    {
        EnsureLoaded();

        (Prop Prop, float Distance)? best = null;

        foreach (Prop prop in props!)
        {
            float dx = prop.X - x;
            float dy = prop.Y - y;
            float dz = prop.Z - z;
            float distance = MathF.Sqrt((dx * dx) + (dy * dy) + (dz * dz));

            if (best is null || distance < best.Value.Distance)
            {
                best = (prop, distance);
            }
        }

        return best;
    }

    public static void SelfCheck()
    {
        EnsureLoaded();

        Console.WriteLine(
            $"[DESTRUCT] Z2 destructibles: {Note}. VehicleDestructibles={VehicleDestructibles} "
                + $"radius {CollisionRadiusMetres} m, at most {MaxPerReport} per collision report, "
                + $"grid {GridSizeMetres} m -> {grid!.Count:N0} occupied bucket(s). A vehicle "
                + "collision replaces each broken prop's terrain object with " + EmptyModel
                + " by DtoStateChange (bb 02 00) and plays its own PFX_Damage_* effect.");

        if (props!.Length == 0)
        {
            Console.WriteLine(
                "[DESTRUCT] ⚠ NO destructible index — fences stay solid. Expected "
                    + DataConfig.Destructibles);
        }
    }

    private sealed class DestructibleFile
    {
        public string Source { get; set; } = "?";

        public List<DestructibleType> Types { get; set; } = [];
    }

    private sealed class DestructibleType
    {
        public string Model { get; set; } = string.Empty;

        public uint ModelId { get; set; }

        public string Effect { get; set; } = string.Empty;

        public uint EffectId { get; set; }

        public List<float[]> Instances { get; set; } = [];
    }
}
