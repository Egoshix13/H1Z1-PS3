namespace LoginServer.Login;

/// <summary>
/// Every character this process has minted, and the one place a character id is invented.
///
/// <para>
/// <b>Why this exists.</b> Until 2026-08-16 <c>Program.cs</c> built exactly ONE
/// <see cref="PlayerCharacter"/> and handed the same object to the login handler and to every
/// zone session. Two clients therefore WERE one character: the second one's
/// <c>CharacterLoginRequest</c> overwrote <see cref="PlayerCharacter.CharacterId"/> for the
/// first, and from then on both clients were dressed, mounted and moved as the same guid. The
/// failure is silent — nothing in the protocol objects to two connections claiming one id.
/// </para>
///
/// <para>
/// <b>The login-to-zone linkage is the client's, not ours.</b> The login endpoint advertises a
/// character in <c>CharacterSelectInfoReply</c>; the client echoes that id back in
/// <c>CharacterLoginRequest</c>; the login endpoint repeats it in <c>CharacterLoginReply</c>
/// alongside the zone address and ticket; and the client then presents <b>that same u64</b> as
/// the first field of the zone's gateway <c>LoginRequest</c>. So the zone does not have to guess
/// which login it belongs to — it is told, on the wire, by the client. <see cref="Resolve"/> is
/// the zone's half of that handshake; see <c>ZonePacketHandler</c>'s LoginRequest case for the
/// field layout and the capture it was read off.
/// </para>
///
/// <para>
/// <b>THREADING.</b> This is the one table in the server that is genuinely shared between the
/// TWO <c>SoeServer</c> instances — login on 20042 and zone on 60000 — and they hold SEPARATE
/// <c>_gate</c> semaphores and run on separate tasks. So unlike <see cref="Zone.PlayerRegistry"/>
/// (zone only, single-gated, no locks) this one really does need a lock, and it takes one. It is
/// touched a handful of times per login, never per datagram, so the cost is nil.
/// </para>
/// </summary>
internal static class CharacterRoster
{
    /// <summary>
    /// The id the whole project's saved captures, dumps and logs were produced against — the one
    /// <see cref="PlayerCharacter"/> carried as a hardcoded placeholder before this class existed.
    ///
    /// <para>
    /// The FIRST character minted by a process still gets it, deliberately. Every
    /// <c>--dump-*</c> byte-walk, every archived server log and every frame note in
    /// <c>docs/</c> names this guid, and a single-client run is by far the common case; changing
    /// what it is called would invalidate all of that for no gain. Distinct identities start at
    /// the SECOND character, which is the case that was actually broken.
    /// </para>
    /// </summary>
    public const ulong LegacyCharacterId = 0xf3021b3a10d46e8cUL;

    /// <summary>
    /// Where minted player guids live: the <b>0x71</b> sub-range of the player namespace.
    ///
    /// <para>
    /// This server partitions the guid space by high nibble and the partition is already full in
    /// places: items <c>0x4</c> (ZoneAccountItems, ZoneCharacterEquipment), hardcoded NPCs
    /// <c>0x5</c>, hardcoded vehicles <c>0x6</c>, <b>players <c>0x7</c></b>, menu mannequin ghosts
    /// <c>0x8</c> (ZoneMannequin), world loot <c>0xa</c>, doors <c>0xb</c>, world vehicles
    /// <c>0xc</c> (ZoneWorldObjects, whose comment records that "0x7 is TAKEN"). <c>0x9</c> is
    /// free and reserved for a family the reference has that this server has not built.
    /// </para>
    /// <para>
    /// Real players belong in <c>0x7</c> — that IS the player namespace — but <c>0x7</c> is
    /// already occupied at its bottom by <see cref="Zone.ZonePlayers"/>'s decoy survivors, which
    /// number themselves <c>0x7000000000000001</c> upward from a bare
    /// <c>0x7000000000000000</c> base. Minting from the same base would collide with a decoy the
    /// moment a real second player connected, and a collision here is not an error — it is two
    /// entities the client believes are one, which is the same silent class of bug this file
    /// exists to remove. So minted players take the <c>0x71</c> sub-range, one nibble deeper: it
    /// is unambiguously inside the player namespace, it is clear of the decoy block, of the
    /// mannequin's <c>0x8</c> ghosts and of every world family, and a guid in a log still reads
    /// as "a player" at a glance.
    /// </para>
    /// <para>
    /// The ordinal is added directly, so the second character of a process is
    /// <c>0x7100000000000001</c>, the third <c>0x7100000000000002</c>, and the range does not run
    /// out before the process does.
    /// </para>
    /// </summary>
    private const ulong PlayerGuidBase = 0x7100000000000000UL;

    /// <summary>Guards <see cref="ById"/> and <see cref="_minted"/> — see the class remarks on
    /// why this table, alone, needs a lock.</summary>
    private static readonly Lock Gate = new();

    /// <summary>Every character minted so far, by the id the client will name it with.</summary>
    private static readonly Dictionary<ulong, PlayerCharacter> ById = [];

    /// <summary>How many characters have been minted. The ordinal, not a live count — a character
    /// keeps its identity after its session ends, and reusing an ordinal would hand a new player
    /// the id a still-connected client may hold entities against.</summary>
    private static int _minted;

    /// <summary>
    /// A brand new character with an identity nobody else in this process has.
    ///
    /// <para>
    /// DETERMINISTIC by ordinal, not random: ordinal 0 is <see cref="LegacyCharacterId"/> /
    /// "Survivor" so a single-client run is byte-for-byte the run this project has always
    /// produced; ordinal 1 onward are <see cref="PlayerGuidBase"/> + ordinal, named "Survivor2",
    /// "Survivor3" and so on. Two runs of the same test therefore mint the same identities in the
    /// same order, which is the property that makes a wire capture comparable to the last one.
    /// </para>
    /// </summary>
    public static PlayerCharacter Mint()
    {
        lock (Gate)
        {
            return MintLocked();
        }
    }

    /// <summary>The mint itself. Callers hold <see cref="Gate"/>.</summary>
    private static PlayerCharacter MintLocked()
    {
        int ordinal = _minted++;

        var character = ordinal == 0
            ? new PlayerCharacter()
            : new PlayerCharacter
            {
                CharacterId = PlayerGuidBase + (ulong)ordinal,
                Name = $"Survivor{ordinal + 1}",
            };

        ById[character.CharacterId] = character;

        Console.WriteLine(
            $"[roster] minted character #{ordinal} \"{character.Name}\" "
                + $"id=0x{character.CharacterId:x16} ({ById.Count} known to this process)");

        return character;
    }

    /// <summary>
    /// The character a client is claiming, by the id it presented.
    ///
    /// <para>
    /// The zone calls this with the u64 out of the gateway <c>LoginRequest</c>. Normally the id
    /// is one this process minted at the login endpoint minutes earlier and the SAME object comes
    /// back, so the zone dresses and moves exactly the character the select screen advertised.
    /// </para>
    /// <para>
    /// An UNKNOWN id is not treated as an error. A client can reach the zone without this
    /// process's login endpoint having minted anything for it — a bot, a reconnect after a
    /// server restart, a client pointed straight at 60000 — and refusing it would turn a
    /// perfectly playable case into a silent hang. It gets a freshly minted identity instead,
    /// re-keyed to the id it actually presented so that everything the client already believes
    /// about its own guid stays true.
    /// </para>
    /// </summary>
    public static PlayerCharacter Resolve(ulong characterId)
    {
        // ROUND 21. The store is consulted FIRST and unconditionally, before the process-local
        // table, because a character that survived a restart is not in the process-local table at
        // all — that table only holds what THIS process minted. Without this the zone would greet a
        // returning player with a freshly minted "Survivor{n}" wearing nothing, which is precisely
        // the "nothing persists" the wave exists to end. The store also carries the name, head type
        // and scrap that came off disk, so the identity is complete before ZoneOnLogin builds a
        // single packet against it.
        if (AccountStore.Enabled && AccountStore.FindCharacter(characterId) is { } stored)
        {
            PlayerCharacter restored = PlayerCharacter.From(
                stored, AccountStore.AccountOf(characterId)?.Key ?? string.Empty);

            lock (Gate)
            {
                ById[characterId] = restored;
            }

            Console.WriteLine(
                $"[roster] 0x{characterId:x16} resolved from the account store — \"{restored.Name}\" "
                    + $"on account \"{restored.AccountKey}\", scrap {restored.Scrap}");

            return restored;
        }

        lock (Gate)
        {
            if (ById.TryGetValue(characterId, out PlayerCharacter? known))
            {
                return known;
            }

            PlayerCharacter minted = MintLocked();
            ById.Remove(minted.CharacterId);
            minted.CharacterId = characterId;
            ById[characterId] = minted;

            Console.WriteLine(
                $"[roster] id 0x{characterId:x16} was never minted here — \"{minted.Name}\" "
                    + "re-keyed to it. Expected for a client that did not come through this "
                    + "login endpoint.");

            return minted;
        }
    }

    /// <summary>
    /// Moves a character to the id the client actually asked for.
    ///
    /// <para>
    /// The login endpoint calls this from <c>CharacterLoginRequest</c>. The client is echoing
    /// what <c>CharacterSelectInfoReply</c> advertised, so this is a no-op every time the client
    /// behaves — but it is what makes the login side RECORD the request rather than assume it,
    /// which is the invariant the old <c>character.CharacterId = characterId</c> line was
    /// protecting before it became a cross-client overwrite.
    /// </para>
    /// </summary>
    public static void Rekey(PlayerCharacter character, ulong characterId)
    {
        if (character.CharacterId == characterId)
        {
            return;
        }

        lock (Gate)
        {
            ById.Remove(character.CharacterId);

            Console.WriteLine(
                $"[roster] \"{character.Name}\" re-keyed 0x{character.CharacterId:x16} -> "
                    + $"0x{characterId:x16} — the client asked for an id this process did not "
                    + "advertise to it");

            character.CharacterId = characterId;
            ById[characterId] = character;
        }
    }
}
