using System.Text;

namespace LoginServer.Zone;

/// <summary>
/// <b>The oracle diff: the menu mannequin's AddLightweightPc against a live remote player's,
/// field by field.</b>
///
/// <para>
/// This exists because of the 2026-08-16 round-18 click tests, in which five bots were spawned to
/// a real 1087 client, every spawn burst was delivered and acked, and the user saw nobody. The
/// mannequin ghost is the ONLY AddLightweightPc this project has ever proven renders on this
/// client, so it is the oracle: anything the live path writes differently is a suspect, and
/// anything it writes identically is exonerated. Round 2's prime suspect — the three mount fields —
/// was refuted here in one line, because the mannequin writes exactly the same zeros
/// (<see cref="ZoneMannequin"/>, the mount block of its AddLightweightPc).
/// </para>
///
/// <para>
/// <b>The walk is not a guess.</b> The field order and widths below are the client's own 0xd6
/// deserializer <c>FUN_140368520</c>, decompiled 2026-08-16 to
/// <c>research/addlwpc_0xd6_deser_20260816.c</c> (identity sub-reader
/// <c>FUN_1403762c0</c> in <c>addlwpc_identity_mount_20260816.c</c>). Reproduced here because it
/// is the thing every field in <see cref="ZonePlayers"/> is checked against:
/// </para>
/// <code>
///   u8   opcode                 -> packet+0x008   (the 0xd6 byte is CONSUMED by the parser)
///   u64  characterId            -> packet+0x010
///   var  transientId            -> packet+0x018   (uint2b)
///   u32  identity.unknownDword1 -> packet+0x128
///   u32  identity.unknownDword2 -> packet+0x12c
///   u32  identity.unknownDword3 -> packet+0x130
///   str  identity.firstName     -> packet+0x020
///   str  identity.lastName      -> packet+0x050
///   str  identity.steamId       -> packet+0x0c0
///   str  identity.characterName -> packet+0x0f0
///   u64  identity.unknownQword1 -> packet+0x120
///   s8   unknownByte1           -> packet+0x138   (sign-extended into an int)
///   u32  actorModelId           -> packet+0x13c
///   u32  unknownDword1          -> packet+0x140
///   3xf32 position              -> packet+0x144
///   4xf32 rotation              -> packet+0x150
///   f32  unknownFloat1          -> packet+0x160
///   u64  mountGuid              -> packet+0x168
///   u32  mountSeatId            -> packet+0x170
///   u32  mountRelatedDword1     -> packet+0x174
///   u8   movementVersion        -> packet+0x178
///   u32  effectId               -> packet+0x17c
///   u32  unknownDword4          -> packet+0x180
///   u64  unknownQword1          -> packet+0x188
///   u32  shaderGroupId          -> packet+0x190
///   u8   flags1                 -> packet+0x194   (LAST field)
/// </code>
/// <para>
/// <b>And the parse is all-or-nothing.</b> The 0xd6 dispatcher case
/// (<c>packet_dispatcher.c</c>, <c>case 0xd6</c>) calls the handler <c>FUN_1403fda80</c> only when
/// the deserializer's fail flag is clear AND the cursor reached the end of the payload
/// (<c>end - cursor &lt; 1</c>). One trailing or missing byte and the spawn is dropped in total
/// silence — which is why this dump prints byte counts next to the field walk.
/// </para>
/// </summary>
internal static class ZoneRemotePlayerDiff
{
    /// <summary>
    /// Writes both packets and prints the field walk. Called from <c>--dump-remoteplayer</c>.
    ///
    /// <para>
    /// Three packets are emitted, not two, and the third is what makes the diff readable: the
    /// remote-player writer is called ONCE with the live path's own arguments and ONCE with the
    /// mannequin's position and an empty name, so the structural comparison is not buried under
    /// "they stand in different places and one has a nameplate".
    /// </para>
    /// </summary>
    public static void Dump(string directory)
    {
        Directory.CreateDirectory(directory);

        // The ghost's own numbers, so the mannequin packet below is byte-for-byte the one a real
        // session sends on its first StaticView request.
        const ulong GhostId = 0x8000000000000001UL;
        const uint GhostTransientId = 100_000_001;

        // A live remote player's numbers, from out/server.log's [VIS] spawn lines: the second
        // minted identity and the first remote transient id.
        const ulong RemoteId = 0x7100000000000001UL;
        const uint RemoteTransientId = 200_000_002;
        const string RemoteName = "Survivor2";

        // The Z2 transfer spawn (ZoneWorldTransfer), where the click test's bots actually stood.
        const float SpawnX = -32.26f;
        const float SpawnY = 33.4f;
        const float SpawnZ = 290.21f;

        byte[] mannequin = ZoneMannequin.LightweightForDiff(GhostId, GhostTransientId);

        byte[] remote = ZonePlayers.RemotePlayer(
            RemoteId, RemoteTransientId, RemoteName, SpawnX, SpawnY, SpawnZ);

        // The controlled comparison: the live writer, standing exactly where the ghost stands,
        // with the ghost's nameplate (i.e. none). Every byte that still differs after this is a
        // STRUCTURAL difference between the two writers.
        byte[] controlled = ZonePlayers.RemotePlayer(
            GhostId,
            GhostTransientId,
            string.Empty,
            ZoneStaticView.MannequinX,
            ZoneStaticView.MannequinY,
            ZoneStaticView.MannequinZ);

        Write(directory, "mannequin_0xd6.bin", mannequin);
        Write(directory, "remoteplayer_0xd6.bin", remote);
        Write(directory, "remoteplayer_controlled_0xd6.bin", controlled);

        Console.WriteLine();
        Console.WriteLine(
            "[diff] AddLightweightPc (0xd6): the render-proven MANNEQUIN against the invisible "
                + "REMOTE PLAYER.");
        Console.WriteLine(
            "[diff] Field order and widths are the client's own deserializer FUN_140368520 — see "
                + "this file's remarks.");
        Console.WriteLine();

        List<Field> a = Walk(mannequin);
        List<Field> b = Walk(remote);
        List<Field> c = Walk(controlled);

        Console.WriteLine(
            $"[diff] mannequin {mannequin.Length} B / remote {remote.Length} B / "
                + $"controlled {controlled.Length} B "
                + $"({a.Count}, {b.Count}, {c.Count} fields — the counts MUST match, a differing "
                + "count means one writer lost or gained a field and the client would drop it "
                + "whole)");
        Console.WriteLine();
        Console.WriteLine(
            "  field                      mannequin (oracle)        remote player             same?");
        Console.WriteLine(
            "  -------------------------- ------------------------- ------------------------ -----");

        int structural = 0;

        for (int i = 0; i < Math.Min(a.Count, b.Count); i++)
        {
            bool sameAsOracle = a[i].Value == b[i].Value;

            // The controlled build is the honest test of whether a difference is STRUCTURAL or
            // just this player standing somewhere else under a different name.
            bool structuralDifference = i < c.Count && a[i].Value != c[i].Value;

            if (structuralDifference)
            {
                structural++;
            }

            string verdict = sameAsOracle ? "=" : structuralDifference ? "STRUCT" : "arg";

            Console.WriteLine(
                $"  {a[i].Name,-26} {Clip(a[i].Value),-25} {Clip(b[i].Value),-24} {verdict}");
        }

        Console.WriteLine();
        Console.WriteLine(
            $"[diff] {structural} STRUCTURAL difference(s) — fields the two writers disagree on "
                + "even when handed the same character, position and nameplate. Anything marked "
                + "\"arg\" differs only because a live player is not standing on the ghost's mark.");
        Console.WriteLine(
            "[diff] MOUNT VERDICT: mountGuid/mountSeatId/mountRelatedDword1 are 0/0/0 in BOTH. The "
                + "client consumes them in FUN_140535570 = SetPendingMountInfo, which only stores "
                + "them at rider+0x38b0/+0x38d0/+0x38d4 and logs \"SetPendingMountInfo, rider %s "
                + "(%llu) mount %llu\" to ClientMountLog.txt. It hides nothing and parents nothing. "
                + "Those lines are in the click test's own client log for Survivor2..Survivor6.");
    }

    private static void Write(string directory, string name, byte[] packet)
    {
        string path = Path.Combine(directory, name);
        File.WriteAllBytes(path, packet);
        Console.WriteLine($"[dump] {path} ({packet.Length} bytes)");
    }

    private static string Clip(string value) =>
        value.Length <= 24 ? value : value[..21] + "...";

    private readonly record struct Field(string Name, string Value);

    /// <summary>
    /// Walks one packet in the client's read order. Deliberately a SECOND implementation of the
    /// layout, read off the deserializer rather than off <see cref="ZonePlayers"/> — a walker
    /// written from the writer would agree with the writer by construction and prove nothing.
    /// </summary>
    private static List<Field> Walk(byte[] packet)
    {
        var fields = new List<Field>(26);
        int at = 0;

        fields.Add(new("opcode", $"0x{packet[at++]:x2}"));
        fields.Add(new("characterId", $"0x{ReadUInt64(packet, ref at):x16}"));
        fields.Add(new("transientId", ReadUInt2b(packet, ref at).ToString()));

        fields.Add(new("identity.unknownDword1", ReadUInt32(packet, ref at).ToString()));
        fields.Add(new("identity.unknownDword2", ReadUInt32(packet, ref at).ToString()));
        fields.Add(new("identity.unknownDword3", ReadUInt32(packet, ref at).ToString()));
        fields.Add(new("identity.firstName", Quote(ReadString(packet, ref at))));
        fields.Add(new("identity.lastName", Quote(ReadString(packet, ref at))));
        fields.Add(new("identity.steamId", Quote(ReadString(packet, ref at))));
        fields.Add(new("identity.characterName", Quote(ReadString(packet, ref at))));
        fields.Add(new("identity.unknownQword1", ReadUInt64(packet, ref at).ToString()));

        fields.Add(new("unknownByte1", packet[at++].ToString()));
        fields.Add(new("actorModelId", ReadUInt32(packet, ref at).ToString()));
        fields.Add(new("unknownDword1", ReadUInt32(packet, ref at).ToString()));

        fields.Add(new("position.x", F(packet, ref at)));
        fields.Add(new("position.y", F(packet, ref at)));
        fields.Add(new("position.z", F(packet, ref at)));

        fields.Add(new("rotation.x", F(packet, ref at)));
        fields.Add(new("rotation.y", F(packet, ref at)));
        fields.Add(new("rotation.z", F(packet, ref at)));
        fields.Add(new("rotation.w", F(packet, ref at)));

        fields.Add(new("unknownFloat1", F(packet, ref at)));

        fields.Add(new("mountGuid", ReadUInt64(packet, ref at).ToString()));
        fields.Add(new("mountSeatId", ReadUInt32(packet, ref at).ToString()));
        fields.Add(new("mountRelatedDword1", ReadUInt32(packet, ref at).ToString()));

        fields.Add(new("movementVersion", packet[at++].ToString()));
        fields.Add(new("effectId", ReadUInt32(packet, ref at).ToString()));
        fields.Add(new("unknownDword4", ReadUInt32(packet, ref at).ToString()));
        fields.Add(new("unknownQword1", $"0x{ReadUInt64(packet, ref at):x16}"));
        fields.Add(new("shaderGroupId", ReadUInt32(packet, ref at).ToString()));
        fields.Add(new("flags1", $"0x{packet[at++]:x2}"));

        // The client's own exact-consume gate, mirrored: anything left over here is a packet the
        // client would parse and then throw away without calling the spawn handler at all.
        fields.Add(new(
            "TRAILING BYTES",
            at == packet.Length ? "none (parse ends exactly)" : $"{packet.Length - at} — DROPPED"));

        return fields;
    }

    private static string Quote(string value) => $"\"{value}\"";

    private static string F(byte[] packet, ref int at)
    {
        float value = BitConverter.ToSingle(packet, at);
        at += sizeof(float);
        return value.ToString("0.0000");
    }

    private static uint ReadUInt32(byte[] packet, ref int at)
    {
        uint value = BitConverter.ToUInt32(packet, at);
        at += sizeof(uint);
        return value;
    }

    private static ulong ReadUInt64(byte[] packet, ref int at)
    {
        ulong value = BitConverter.ToUInt64(packet, at);
        at += sizeof(ulong);
        return value;
    }

    private static uint ReadUInt2b(byte[] packet, ref int at)
    {
        int extra = packet[at] & 0x3;
        uint raw = 0;

        for (int i = 0; i <= extra; i++)
        {
            raw |= (uint)packet[at + i] << (i * 8);
        }

        at += extra + 1;
        return raw >> 2;
    }

    private static string ReadString(byte[] packet, ref int at)
    {
        int length = (int)ReadUInt32(packet, ref at);
        string value = Encoding.UTF8.GetString(packet, at, length);
        at += length;
        return value;
    }
}
