using LoginServer.Soe;

namespace LoginServer.Zone;

/// <summary>
/// <c>0xe1 RequestObject</c> — the client asking the server to materialise an object it has been
/// told about but has no data for. Until round 33 this server had no case for <c>0xe1</c> at all
/// and every one of them fell to the packet handler's default and returned nothing.
///
/// <para>
/// <b>The wire, from the reference implementation's capture</b> (<c>out\ingest-admin-20260822-part1\
/// packets_1119_53544.log</c>, 17 c2s packets, every one 11 bytes, e.g. L1755
/// <c>e1 00 00 00 00 00 00 00 00 9d ca</c>):
/// </para>
/// <code>
///   e1 | u64 = 0 (always, on all 17) | packed transientId (2 bytes here)
/// </code>
/// <para>
/// The trailing pair is the same <c>packUnsignedIntWith2bitLengthValue</c> encoding every
/// <c>0x79</c> position update uses — <c>0xca9d</c> read little-endian and shifted right two bits
/// is 12,967, which is a transient id this session had been sent. The 1087 schema declares
/// <c>["RequestObject", 0xe1, {}]</c>, i.e. no fields at all, so the layout above is read off the
/// bytes and nothing else.
/// </para>
///
/// <para>
/// <b>⚠️ WHAT the reference implementation's ACTUALLY DOES WITH THEM: NOTHING.</b> All 17 arrive in three bursts
/// (+9,339 / +10,728 / +13,333 ms) and every one of them names a PLAYER or the parked Offroader —
/// transients <c>9dca 8dca b1ca a9ca 85ca 95ca b5ca</c>, which are the ten characters of the
/// match. Between L1755 and L1800 the reference server sends no s2c reply of any kind; the objects arrive
/// four seconds later in the ordinary <c>d6</c>/<c>d8</c> spawn burst at +13,382, and the client
/// stops asking. So an <c>0xe1</c> for a player is a "hurry up", not a question, and answering it
/// early would put a second copy of a character on the wire.
/// </para>
/// <para>
/// <b>So this handler answers only the case the reference capture never contains.</b> A GROUND-LOOT object
/// the client has already been sent as a lightweight and is now asking about gets its
/// <c>db00 LightweightToFullNpc</c> promotion — the same promotion <c>0f45</c> earns for a
/// player. That is the "one-action pickups" hypothesis stated as code: a loot entity the client
/// has no full form for cannot be interacted with in one press. Everything else — players,
/// vehicles, unknown transients — is silence, which is the reference's behaviour byte for byte.
/// </para>
/// </summary>
internal static class ZoneRequestObject
{
    /// <summary>
    /// <b>OFF-SWITCH (default ON).</b> True: an <c>0xe1</c> naming a ground-loot entity this
    /// client has already been sent is answered with <c>db00 LightweightToFullNpc</c>. False:
    /// nothing is answered and the packet is only counted, i.e. rounds 20-32 minus the
    /// <c>UNHANDLED</c> noise.
    /// </summary>
    internal const bool AnswerRequestObject = true;

    /// <summary>
    /// <b>OFF-SWITCH (default OFF = the reference implementation's behaviour, and it must stay off without new
    /// evidence).</b> True: an <c>0xe1</c> naming a PLAYER is answered with the same promotion
    /// <c>0f45</c> would earn. False: silence, which is what the reference server does on all 17.
    /// </summary>
    internal const bool AnswerRequestObjectForPlayers = false;

    /// <summary>How many <c>0xe1</c> packets have arrived this run.</summary>
    internal static int Requests;

    /// <summary>How many of them were answered with a promotion.</summary>
    internal static int Promoted;

    /// <summary>The transient id the last request named — for the self-test and the console.</summary>
    internal static uint LastTransientId;

    /// <summary>
    /// Reads the packed transient id out of an <c>0xe1</c> body.
    ///
    /// <para>
    /// The encoding is the protocol's own <c>packUnsignedIntWith2bitLengthValue</c>: the low two
    /// bits of the FIRST byte carry <c>length - 1</c>, and the value is the little-endian
    /// integer of those bytes shifted right by two. Every captured request used the two-byte
    /// form, but all four widths are read here because the encoder picks the width from the
    /// value, not from the packet.
    /// </para>
    /// </summary>
    internal static uint? ParseTransientId(ReadOnlySpan<byte> inner)
    {
        // 0xe1 + the u64 that is zero on all 17 captured packets + at least one transient byte.
        const int HeaderBytes = 1 + sizeof(ulong);

        if (inner.Length <= HeaderBytes)
        {
            return null;
        }

        int width = (inner[HeaderBytes] & 0x03) + 1;

        if (inner.Length < HeaderBytes + width)
        {
            return null;
        }

        uint packed = 0;

        for (int i = 0; i < width; i++)
        {
            packed |= (uint)inner[HeaderBytes + i] << (8 * i);
        }

        return packed >> 2;
    }

    /// <summary>
    /// Answers one <c>0xe1</c>. Empty for everything the reference implementation's answers with silence.
    /// </summary>
    internal static List<byte[]> Handle(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        Requests++;

        if (ParseTransientId(inner) is not { } transientId)
        {
            Console.WriteLine(
                $"[OBJ] {session.Remote}    RequestObject 0xe1 too short — {inner.Length} bytes, "
                    + "need at least 10");
            return [];
        }

        LastTransientId = transientId;

#pragma warning disable CS0162 // unreachable in the OFF position of a const switch, by design
        if (!AnswerRequestObject)
        {
            Console.WriteLine(
                $"[OBJ] {session.Remote}    RequestObject 0xe1 transientId={transientId} — "
                    + "AnswerRequestObject is off, ignored (the reference's behaviour for players)");
            return [];
        }
#pragma warning restore CS0162

        // The viewer's OWN spawned set is the only index searched, for the same neutrality reason
        // ZoneVisibility.OnFullCharacterDataRequest gives: the only ids this method can ever
        // answer are ids this server told THIS client about.
        foreach (ulong entityId in session.SpawnedEntities)
        {
            if (!ZoneWorldObjects.TryGet(entityId, out WorldEntity entity)
                || entity.TransientId != transientId)
            {
                continue;
            }

            if (entity.Kind != WorldEntityKind.Loot)
            {
                // Doors and vehicles have their own promotion paths (0f45 -> dc for a vehicle);
                // answering here would send a second, contradictory full form.
                Console.WriteLine(
                    $"[OBJ] {session.Remote}    RequestObject 0xe1 transientId={transientId} names "
                        + $"a {entity.Kind} (0x{entityId:x16}) — not promoted here, that kind has "
                        + "its own 0f45 path");
                return [];
            }

            Promoted++;

            Console.WriteLine(
                $"[OBJ] {session.Remote}    RequestObject 0xe1 transientId={transientId} -> "
                    + $"LightweightToFullNpc for loot 0x{entityId:x16} item "
                    + $"{entity.ItemDefinitionId} x{entity.StackCount} — promoted "
                    + $"({Promoted}/{Requests} answered)");

            return [ZoneFullEntity.FullNpc(entity.TransientId, entity.CharacterId)];
        }

        // A player, the parked car, or a transient this client was never sent. All three are
        // silence on the reference server; the line is debug so a solo click test's console is unchanged.
        Log.Debug(
            $"[OBJ] {session.Remote}    RequestObject 0xe1 transientId={transientId} — no ground-"
                + "loot entity of that transient in this client's spawned set; ignored, which is "
                + "what the captured reference server does on all 17 of the reference's");

        return [];
    }
}
