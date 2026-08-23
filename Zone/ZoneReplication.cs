using PacketWriter = LoginServer.Login.LoginWriter;

using LoginServer.Data;

namespace LoginServer.Zone;

/// <summary>
/// <b>Replication.CreateComponent (<c>0xeb 0x04</c>) — the packet that makes an entity
/// INTERACTABLE, and the single largest thing this server has never sent.</b>
///
/// <para>
/// ROUND 25, from the oracle. The user's 2026-08-21 19:36 reference session
/// (<c>out/refsessions/20260821-193623/packets.log</c>, the click-proven TS-1087 server with
/// THIS client, on which "fists / interact work") contains <b>2,696</b> of these — the
/// second-most-common s2c packet in the whole capture after position updates, and more than the
/// 1,350 <c>AddLightweightNpc</c> it is paired with. We sent <b>zero</b> in the 19:24 session of
/// the same evening. That is the whole diff for interaction prompts.
/// </para>
///
/// <para><b>What it is.</b> Every entity spawned through <c>addLightweightNpc</c> is immediately
/// followed by <c>sendReplicationData</c> (<c>zoneserver.ts:6387</c>), which attaches two named
/// components to the entity the client just built:
/// </para>
/// <list type="bullet">
/// <item><c>ClientNpcComponent</c> — 124 bytes on the wire, propertyHash
/// <c>ISWORLDITEM = 0xf68bb709</c>. Carries the entity's <c>nameId</c>.</item>
/// <item><b><c>ClientInteractComponent</c></b> — 62 bytes, propertyHash
/// <c>UNKNOWN1 = 0x50d51c9d</c>. Its 11-byte payload is one float: the <b>interaction
/// distance</b>, plus a "disable interaction glow" flag. <b>This is the component that puts the
/// entity into the client's interaction system</b> — the highlight/glow when you look at it, the
/// <c>[F]</c> prompt, and the <c>Command.InteractionString</c> poll that asks what the prompt
/// should say.</item>
/// </list>
///
/// <para>
/// <b>The symptom it explains.</b> In our 19:24 session the client sent <b>zero</b>
/// <c>Command.InteractionString</c> for any door, all evening, while still sending
/// <c>InteractRequest</c> when F was pressed — because the raw key press reaches the door through
/// the door-animation component that <c>useCollision</c> builds, but the PROMPT belongs to the
/// interact component, which never existed. The reference's client sent 31 of them because the
/// reference's entities had one. "Doors had no [F] prompt" (r23 visual report) was never about
/// collision or about the door at all: it is this packet.
/// </para>
///
/// <para>
/// <b>Wire format — read off the capture, 1,348 identical instances.</b> No guessing was needed:
/// every field below is confirmed by <c>ClientProtocol_1087/replication.ts</c> AND by the bytes,
/// and <see cref="SelfCheck"/> rebuilds two captured packets to the byte.
/// </para>
/// <code>
///   u8   0xeb                      base
///   u8   0x04                      sub  (u8 — the wire is 'eb 04', not 'eb 04 00')
///   ...  transientId               packUnsignedIntWith2bitLengthValue
///   u16  nameLength                LITTLE endian, NOT the usual u32 string length
///   ...  componentName             ASCII, no terminator in the count
///   u8   0x00                      an explicit NUL the packer appends (packComponentNameString)
///   u32  0                         unknownArray1 — an empty array of strings
///   u32  1                         unknownDword1 — 1 in 2,696 of 2,696
///   u32  sequenceNumber            client.sentInteractionCounter++, starts at 1
///   u32  propertyHash              ISWORLDITEM / UNKNOWN1, per component
///   u8   0                         unknownByte1
///   u32  payloadLength             'byteswithlength'
///   ...  payload
/// </code>
/// </summary>
internal static class ZoneReplication
{
    /// <summary>
    /// <b>MASTER OFF-SWITCH — ROUND 25.</b> True (default): every streamed world entity is
    /// followed by its two <c>Replication.CreateComponent</c> packets, as the reference does.
    /// False: this file is inert and round 24's behaviour is restored exactly (no components at
    /// all), at the cost of the interaction prompt.
    ///
    /// <para>
    /// Turn it off first if entity streaming starts stalling: it adds 186 bytes per entity to a
    /// budget <see cref="ZoneWorldStream"/> already meters, and a streaming regression and an
    /// interaction regression look identical from the player's chair.
    /// </para>
    /// </summary>
    internal static readonly bool Enabled = true;

    /// <summary>
    /// <b>OFF-SWITCH.</b> True (default): send <c>ClientNpcComponent</c> (124 B). It carries only
    /// the nameId and a block of constants; the reference sends it for every non-construction
    /// entity. False: only the interact component is sent, which is the half that matters for the
    /// prompt — useful for isolating whether the 124-byte half costs anything.
    /// </summary>
    internal static readonly bool SendNpcComponent = true;

    /// <summary>
    /// <b>OFF-SWITCH.</b> True (default): send <c>ClientInteractComponent</c> (62 B) — the
    /// prompt/glow component. False turns the [F] prompt back off; it exists so that a bisect can
    /// name this packet rather than "the round-25 merge".
    /// </summary>
    internal static readonly bool SendInteractComponent = true;

    /// <summary>
    /// <b>3.0 — the reference's own <c>interactionDistance</c></b>
    /// (<c>reference/h1z1-server/config.yaml:6</c>), and the float in all 1,348 captured
    /// <c>ClientInteractComponent</c> payloads without a single exception.
    ///
    /// <para>
    /// This is the CLIENT's radius: how near the player must be before the client will highlight
    /// the entity and offer the prompt. It is deliberately tighter than this server's own
    /// <see cref="ZoneProximity.InteractReach"/> of 4, which gates the ANSWER to
    /// <c>Command.InteractionString</c>. Keeping the server's gate the wider of the two means the
    /// server can never refuse a prompt the client has already decided to ask about — the failure
    /// mode of the reverse (a client that asks and is refused) is a prompt that flickers.
    /// </para>
    /// </summary>
    internal static readonly float InteractionDistance = 3f;

    private const byte ReplicationBase = 0xeb;
    private const byte CreateComponentSub = 0x04;

    /// <summary><c>ReplicationPropertyHash.ISWORLDITEM</c> (enums.ts:2646).</summary>
    private const uint IsWorldItemHash = 0xf68bb709;

    /// <summary><c>ReplicationPropertyHash.UNKNOWN1</c> (enums.ts:2645) — the interact
    /// component's hash. Every one of the 1,348 captured interact components carries it.</summary>
    private const uint Unknown1Hash = 0x50d51c9d;

    private const string NpcComponentName = "ClientNpcComponent";
    private const string InteractComponentName = "ClientInteractComponent";

    /// <summary>
    /// Everything except the packed transientId: 2 header + 2 nameLength + 18 name + 1 NUL +
    /// 4 array + 4 dword1 + 4 sequence + 4 hash + 1 byte1 + 4 payloadLength + 78 payload = 122.
    /// The transientId is 1-4 bytes depending on its value (the captured 5162 takes 2, giving the
    /// 124 on the wire), so the size check adds its measured width rather than assuming one.
    /// </summary>
    private const int NpcComponentBytesWithoutTransient = 122;

    /// <summary>The same, with a 23-byte name and an 11-byte payload: 60.</summary>
    private const int InteractComponentBytesWithoutTransient = 60;

    /// <summary>
    /// The two packets that follow one <c>AddLightweightNpc</c>, in the reference's order:
    /// <c>ClientNpcComponent</c> first, <c>ClientInteractComponent</c> second, consecutive
    /// sequence numbers from the session's counter.
    ///
    /// <para>
    /// <b>Doors and ground loot only.</b> The reference calls <c>sendReplicationData</c> from
    /// <c>addLightweightNpc</c> and <c>addSimpleNpc</c> and from nowhere else — a VEHICLE is
    /// spawned down a different path and gets no components (which is why the capture holds
    /// <b>zero</b> <c>Replication.CreateRepData</c> despite two vehicles being spawned). Sending
    /// them for cars would be inventing traffic, and cars are vehicle-oracle's subject this round.
    /// </para>
    /// </summary>
    public static IEnumerable<byte[]> ComponentsFor(ZoneSession session, WorldEntity entity) =>
        ComponentsFor(entity, session.NextReplicationSequence, session.NextReplicationSequence);

    /// <summary>
    /// The same two packets with the sequence numbers supplied by the caller — for
    /// <c>--dump-world</c> and the self-tests, which have no live session and want stable,
    /// diffable bytes. The reference's very first entity gets 1 and 2, so those are the defaults.
    /// </summary>
    public static IEnumerable<byte[]> ComponentsForDump(
        WorldEntity entity, uint firstSequence = 1) =>
        ComponentsFor(entity, () => firstSequence, () => firstSequence + 1);

    private static IEnumerable<byte[]> ComponentsFor(
        WorldEntity entity, Func<uint> npcSequence, Func<uint> interactSequence)
    {
        if (!Enabled || entity.Kind == WorldEntityKind.Vehicle)
        {
            yield break;
        }

        if (SendNpcComponent)
        {
            yield return NpcComponent(entity.TransientId, npcSequence(), NameIdFor(entity));
        }

        if (SendInteractComponent)
        {
            yield return InteractComponent(
                entity.TransientId, interactSequence(),
                InteractionDistance, disableInteractionGlow: false);
        }
    }

    /// <summary>
    /// <c>nameId</c> for the npc component. Doors carry 0. Ground items carry the target client's
    /// own item <c>NAME_ID</c>, even though their preceding <c>AddLightweightNpc</c> keeps its
    /// separate <c>nameId</c> field at 0.
    ///
    /// <para><b>Captured proof, not a schema guess.</b> In reference session
    /// <c>20260821-193623</c>, tactical helmet item 2172 is spawned at line 1334 with lightweight
    /// <c>nameId = 0</c>; its immediately following <c>ClientNpcComponent</c> at line 1335 carries
    /// 9943, exactly item 2172's <c>NAME_ID</c> in this client's 1087 catalogue. The same join is
    /// visible for 9mm item 1998: component value 11023. Hard-coding zero here was the remaining
    /// ground-item identity delta and correlated with the client's retained
    /// <c>ErrorBadItem</c> diagnostics.</para>
    /// </summary>
    private static uint NameIdFor(WorldEntity entity) =>
        entity.Kind == WorldEntityKind.Loot
            ? GameData.NameIdOf(entity.ItemDefinitionId)
            : 0;

    /// <summary>
    /// <c>ClientNpcComponent</c> — 124 bytes.
    /// </summary>
    public static byte[] NpcComponent(uint transientId, uint sequenceNumber, uint nameId)
    {
        var w = new PacketWriter(160);

        WriteHeader(w, transientId, NpcComponentName, sequenceNumber, IsWorldItemHash);
        WriteWithLength(w, NpcComponentPayload(nameId));

        return CheckSize(w.ToArray(), NpcComponentBytesWithoutTransient, transientId, NpcComponentName);
    }

    /// <summary>
    /// <c>ClientInteractComponent</c> — 62 bytes. <b>The prompt.</b>
    /// </summary>
    public static byte[] InteractComponent(
        uint transientId, uint sequenceNumber, float distance, bool disableInteractionGlow)
    {
        var w = new PacketWriter(96);

        WriteHeader(w, transientId, InteractComponentName, sequenceNumber, Unknown1Hash);
        WriteWithLength(w, InteractComponentPayload(distance, disableInteractionGlow));

        return CheckSize(w.ToArray(), InteractComponentBytesWithoutTransient, transientId, InteractComponentName);
    }

    private static void WriteHeader(
        PacketWriter w, uint transientId, string componentName,
        uint sequenceNumber, uint propertyHash)
    {
        w.WriteUInt8(ReplicationBase);
        w.WriteUInt8(CreateComponentSub);   // u8 sub — the wire is 'eb 04', 2 header bytes

        w.WriteUInt2b(transientId);         // transientId — the SAME packed encoding
                                            // AddLightweightNpc uses, so the client can match the
                                            // component to the entity it just built

        // packComponentNameString: a u16 LE length, the ASCII name, and a NUL that is NOT counted
        // in the length. Not the u32-length string the rest of this protocol uses.
        byte[] name = System.Text.Encoding.ASCII.GetBytes(componentName);
        w.WriteUInt16((ushort)name.Length);
        w.WriteBytes(name);
        w.WriteUInt8(0x00);

        w.WriteUInt32(0);                   // unknownArray1 — empty array of strings
        w.WriteUInt32(1);                   // unknownDword1 — 1 in 2,696 of 2,696
        w.WriteUInt32(sequenceNumber);      // sequenceNumber — the per-client counter
        w.WriteUInt32(propertyHash);        // propertyHash
        w.WriteUInt8(0);                    // unknownByte1
    }

    /// <summary>The schema's <c>byteswithlength</c>: a u32 count, then that many bytes.</summary>
    private static void WriteWithLength(PacketWriter w, byte[] payload)
    {
        w.WriteUInt32((uint)payload.Length);
        w.WriteBytes(payload);
    }

    /// <summary>
    /// <c>npcComponent</c> (replication.ts:26-43) — 78 bytes.
    ///
    /// <para>
    /// ⚠️ <b>The two float vectors are NaN on the wire, and that is intentional here.</b> The
    /// schema declares <c>floatvector3</c> with <c>defaultValue: 0</c> — a NUMBER where the packer
    /// wants an ARRAY — so h1z1-dataschema indexes a number, gets <c>undefined</c>, and writes
    /// <c>NaN</c> (<c>0x7fc00000</c>) six times. It is a bug in the reference. It is also what
    /// 2,696 of 2,696 click-proven packets contain, and byte authority beats tidiness: writing
    /// zeros here would be the first field in this packet that has never been observed.
    /// </para>
    /// </summary>
    public static byte[] NpcComponentPayload(uint nameId)
    {
        var w = new PacketWriter(96);

        w.WriteUInt32(634);         // unknownDword1 — the schema default, 2,696/2,696
        w.WriteUInt32(0);           // unknownDword2
        w.WriteUInt32(0);           // unknownDword3
        w.WriteUInt32(nameId);      // nameId — the only field that varies in the capture
        w.WriteUInt32(0);           // unknownDword5
        w.WriteUInt32(0);           // unknownDword6
        w.WriteUInt32(0);           // unknownDword7

        for (int i = 0; i < 6; i++)
        {
            w.WriteUInt32(0x7fc00000);  // unknownFloatVector1/2 — NaN, see the remarks
        }

        w.WriteUInt32(0);           // unknownDword8
        w.WriteUInt32(0);           // unknownDword9
        w.WriteUInt64(0);           // unknownQword1
        w.WriteUInt32(0);           // unknownDword10
        w.WriteUInt32(0);           // unknownDword11
        w.WriteUInt8(0);            // unknownByte1
        w.WriteUInt8(1);            // unknownBoolean1 — true, the schema default

        return w.ToArray();
    }

    /// <summary>
    /// <c>packClientInteractComponent</c> (replication.ts:45-57) — <b>11 bytes, hand-packed in the
    /// reference rather than schema-driven</b>: a zeroed buffer with the distance float at offset
    /// 0, the glow flag at offset 9, and a 1 at offset 10.
    /// </summary>
    public static byte[] InteractComponentPayload(float distance, bool disableInteractionGlow)
    {
        byte[] raw = new byte[11];

        BitConverter.TryWriteBytes(raw.AsSpan(0, 4), distance);
        raw[9] = disableInteractionGlow ? (byte)1 : (byte)0;
        raw[10] = 1;

        return raw;
    }

    /// <summary>
    /// <c>packUnsignedIntWith2bitLengthValue</c> spends 1-4 bytes on the transientId depending on
    /// its magnitude, so the packet's correct length is a function of the id. Getting this wrong
    /// is how a "fixed size" assertion turns into a warning on every entity past transient 16,383.
    /// </summary>
    private static int TransientWidth(uint transientId) => (transientId << 2) switch
    {
        > 0xffffff => 4,
        > 0xffff => 3,
        > 0xff => 2,
        _ => 1,
    };

    private static byte[] CheckSize(byte[] packet, int expected, uint transientId, string what)
    {
        expected += TransientWidth(transientId);

        if (packet.Length != expected)
        {
            Console.WriteLine(
                $"[INTERACT] ⚠️ {what} is {packet.Length} bytes, expected {expected} — a wrong "
                    + "length here is SILENT: the client drops the packet and the entity simply "
                    + "has no interaction prompt, exactly as if we had never sent it");
        }

        return packet;
    }

    /// <summary>
    /// <b>Boot check against the reference's own bytes.</b> The generic component pair at lines
    /// 51574/51575 and a real ground-item <c>ClientNpcComponent</c> at line 1335 of
    /// <c>out/refsessions/20260821-193623/packets.log</c> are rebuilt from scratch. The latter
    /// drives the full entity-kind + item-id + target-catalogue join, not merely the raw writer.
    /// If any differs by one byte the client can reject or incompletely register the entity
    /// without a useful protocol error, so this is where the difference must stay visible.
    /// </summary>
    public static void SelfCheck()
    {
        const string RefNpc =
            "eb04a9501200436c69656e744e7063436f6d706f6e656e74000000000001000000010000"
            + "0009b78bf6004e0000007a02000000000000000000000000000000000000000000000000"
            + "00000000c07f0000c07f0000c07f0000c07f0000c07f0000c07f00000000000000000000"
            + "00000000000000000000000000000001";

        const string RefInteract =
            "eb04a9501700436c69656e74496e746572616374436f6d706f6e656e7400000000000100"
            + "0000020000009d1cd550000b0000000000404000000000000001";

        // Line 1335: tactical helmet item 2172, transient 19348, sequence 577, NAME_ID 9943.
        const string RefLootNpc =
            "eb04522e011200436c69656e744e7063436f6d706f6e656e740000000000010000004102"
            + "000009b78bf6004e0000007a0200000000000000000000d726000000000000000000000000"
            + "00000000c07f0000c07f0000c07f0000c07f0000c07f0000c07f00000000000000000000"
            + "00000000000000000000000000000001";

        byte[] npc = NpcComponent(transientId: 5162, sequenceNumber: 1, nameId: 0);
        byte[] interact = InteractComponent(
            transientId: 5162, sequenceNumber: 2, distance: 3f, disableInteractionGlow: false);

        var capturedLoot = new WorldEntity
        {
            CharacterId = 0xec10645be929d62cUL,
            TransientId = 19348,
            ModelId = 9619,
            Kind = WorldEntityKind.Loot,
            Name = string.Empty,
            X = 0f,
            Y = 0f,
            Z = 0f,
            Rotation = (0f, 0f, 0f, 1f),
            ItemDefinitionId = 2172,
            StackCount = 1,
            RenderDistance = 150f,
        };
        byte[] lootNpc = ComponentsForDump(capturedLoot, firstSequence: 577).First();

        string ourNpc = Convert.ToHexString(npc).ToLowerInvariant();
        string ourInteract = Convert.ToHexString(interact).ToLowerInvariant();
        string ourLootNpc = Convert.ToHexString(lootNpc).ToLowerInvariant();

        bool npcOk = ourNpc == RefNpc;
        bool interactOk = ourInteract == RefInteract;
        bool lootNpcOk = ourLootNpc == RefLootNpc;

        Console.WriteLine(
            $"[INTERACT] Replication.CreateComponent self-check "
                + $"{(npcOk && interactOk && lootNpcOk ? "OK" : "MISMATCH")} — "
                + $"ClientNpcComponent {npc.Length} B {(npcOk ? "byte-identical" : "DIFFERS")}, "
                + $"ClientInteractComponent {interact.Length} B {(interactOk ? "byte-identical" : "DIFFERS")}, "
                + $"ground-item ClientNpcComponent {lootNpc.Length} B "
                + $"{(lootNpcOk ? "byte-identical" : "DIFFERS")} to the 19:36 reference session; "
                + $"item 2172 NAME_ID={GameData.NameIdOf(2172)}, dropped trousers 3875 "
                + $"NAME_ID={GameData.NameIdOf(3875)}; Enabled={Enabled}, "
                + $"SendNpcComponent={SendNpcComponent}, SendInteractComponent={SendInteractComponent}, "
                + $"InteractionDistance={InteractionDistance:0.0}");

        if (!npcOk)
        {
            Console.WriteLine($"[INTERACT]   ref  npc: {RefNpc}");
            Console.WriteLine($"[INTERACT]   ours npc: {ourNpc}");
        }

        if (!interactOk)
        {
            Console.WriteLine($"[INTERACT]   ref  int: {RefInteract}");
            Console.WriteLine($"[INTERACT]   ours int: {ourInteract}");
        }

        if (!lootNpcOk)
        {
            Console.WriteLine($"[INTERACT]   ref loot: {RefLootNpc}");
            Console.WriteLine($"[INTERACT]   our loot: {ourLootNpc}");
        }
    }
}
