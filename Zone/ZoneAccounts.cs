using System.Net;
using LoginServer.Login;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// The zone's half of the account system: restore what came off disk onto a live session, write
/// back what the player changes, and the two admin commands that make it visible.
///
/// <para>
/// <b>How the zone knows who this is, without a single new byte on the wire.</b> The gateway
/// LoginRequest already carries the u64 characterId the client picked at character select
/// (<c>ZonePacketHandler.AdoptClaimedCharacter</c>), and <see cref="AccountStore"/> indexes every
/// stored character by that id. So <c>CharacterRoster.Resolve</c> hands this session a
/// <see cref="PlayerCharacter"/> already carrying the stored name, head type and scrap, and all
/// this file has to do is put the stored skins back on the session and keep them saved. The zone
/// ticket stayed the const it always was.
/// </para>
/// </summary>
internal static class ZoneAccounts
{
    /// <summary>
    /// OFF-SWITCH for the zone half only. False: characters still persist and still come back
    /// named, but skins are not restored and nothing is written back from the zone. Useful for
    /// isolating a wardrobe regression from a persistence regression, which is exactly the
    /// confusion round 20 ended in.
    /// </summary>
    internal static readonly bool Enabled = true;

    /// <summary>
    /// ClientUpdate.TextAlert = <c>0x11 0x31 0x00</c> on 1087 (sub-opcodes above 0x31 shifted down
    /// one from 2016 — wave law 2). Body is a single length-prefixed string. Source: reference
    /// packer <c>ClientProtocol_1087\clientUpdate.ts:289</c>, <c>"ClientUpdate.TextAlert", 0x113100,
    /// fields: [{ name: "message", type: "string" }]</c>.
    /// </summary>
    public static byte[] TextAlert(string message)
    {
        var w = new PacketWriter(32 + message.Length);
        w.WriteUInt8(0x11);
        w.WriteUInt8(0x31);
        w.WriteUInt8(0x00);
        w.WriteString(message);
        return w.ToArray();
    }

    // ------------------------------------------------------------------ login

    /// <summary>
    /// Called once per zone login, immediately after <c>ResetMovementState()</c> (which clears the
    /// skin maps) and before <c>ZoneOnLogin.Build</c> reads them. Order matters both ways: earlier
    /// and the reset wipes it, later and the login burst has already dressed the character in the
    /// default outfit.
    /// </summary>
    public static void RestoreOnLogin(ZoneSession session)
    {
        if (!Enabled || !AccountStore.Enabled)
        {
            return;
        }

        ulong characterId = session.Character.CharacterId;
        CharacterRecord? record = AccountStore.FindCharacter(characterId);

        if (record is null)
        {
            Console.WriteLine(
                $"[ACCOUNTS] {session.Remote} 0x{characterId:x16} has no stored character — "
                    + "nothing to restore. Expected for a bot, or for a client that did not come "
                    + "through this login endpoint.");
            return;
        }

        Dictionary<uint, uint> apparel = record.ApparelSkinMap();
        Dictionary<uint, uint> weapons = record.WeaponSkinMap();
        Dictionary<uint, uint> categories = record.ApparelCategoryMap();

        int applied = ZoneWardrobe.RestorePicks(session, apparel, weapons, categories);

        session.Character.Scrap = record.Scrap;

        // ROUND 31 (one call). Presence: this account is in game. Queued, not posted inline -
        // ZoneAccounts runs on the zone's receive thread and a website hiccup must never be
        // something a player can feel. See Account.ResultQueue.
        Account.MatchAccounting.NotePresence(characterId, "ingame");

        Console.WriteLine(
            $"[LOGIN] account {AccountStore.AccountOf(characterId)?.Key ?? "?"}  character "
                + $"\"{record.Name}\" 0x{characterId:x16} restored: {applied}/{apparel.Count} "
                + $"apparel pick(s) ({categories.Count} with a saved strip), "
                + $"{weapons.Count} weapon skin(s), {record.Scrap} scrap, "
                + $"{record.Stats.Kills} kills / {record.Stats.Wins} wins over "
                + $"{record.Stats.Matches} match(es)");
    }

    /// <summary>
    /// Called when a zone session retires. Everything meaningful is already saved at the moment it
    /// changed — this is the belt to that braces, and it stamps last-login so the account files
    /// show who played when.
    /// </summary>
    public static void OnSessionRetired(IPEndPoint remote)
    {
        if (!Enabled || !AccountStore.Enabled)
        {
            return;
        }

        if (!PlayerRegistry.TryGet(remote, out ZoneSession? session) || session is null)
        {
            return;
        }

        ulong characterId = session.Character.CharacterId;

        if (AccountStore.FindCharacter(characterId) is null)
        {
            return;
        }

        SaveSkins(session);
        AccountStore.Touch(characterId);

        // ROUND 31 (two calls). A player who alt-F4s out of a live match has still finished in a
        // position, and a leaderboard that drops their row is a leaderboard that teaches people to
        // quit. NoteLeave records the same placement an elimination would have; NotePresence tells
        // the website they are gone. Both are no-ops outside a match / without a web account.
        Account.MatchAccounting.NoteLeave(session);
        Account.MatchAccounting.NotePresence(characterId, "offline");

        Console.WriteLine(
            $"[ACCOUNTS] session retired for \"{session.Character.Name}\" 0x{characterId:x16} — "
                + "flushed");
    }

    // ------------------------------------------------------------------ write-back

    /// <summary>
    /// The wardrobe hook. Called after every apparel or weapon skin pick with the session's WHOLE
    /// map, so a slot cleared by a later click cannot leave a stale row on disk. A no-op for a bot
    /// or an unstored character.
    /// </summary>
    public static void SaveSkins(ZoneSession session)
    {
        if (!Enabled || !AccountStore.Enabled)
        {
            return;
        }

        AccountStore.SaveSkins(
            session.Character.CharacterId,
            session.ApparelSkins,
            session.WeaponSkins,
            session.ApparelCategoryBySlot);   // ROUND 29 - the browsed strip, for the wear gate
    }

    /// <summary>Scrap write-through, for whoever wires the scrapyard up.</summary>
    public static uint AddScrap(ZoneSession session, int delta)
    {
        if (!Enabled || !AccountStore.Enabled)
        {
            return session.Character.Scrap;
        }

        uint balance = AccountStore.AddScrap(session.Character.CharacterId, delta);
        session.Character.Scrap = balance;
        return balance;
    }

    // ------------------------------------------------------------------ commands

    /// <summary>
    /// <c>/whoami</c> — the fingerprint a click-test reads to prove persistence worked. Prints to
    /// the server log AND raises a TextAlert on the player's screen, because a click-test that can
    /// only be verified by reading a log is a click-test the user has to do twice.
    /// </summary>
    public static List<byte[]> WhoAmI(ZoneSession session, string[] args)
    {
        _ = args;

        ulong characterId = session.Character.CharacterId;
        CharacterRecord? record = AccountStore.FindCharacter(characterId);
        AccountRecord? account = AccountStore.AccountOf(characterId);

        string line = record is null
            ? $"{session.Character.Name} (0x{characterId:x16}) — NOT in the account store, nothing "
                + "about this character will persist"
            : $"{record.Name} (0x{characterId:x16}) on account {account?.Key ?? "?"} — "
                + $"{record.ApparelSkins.Count} apparel + {record.WeaponSkins.Count} weapon skins, "
                + $"{record.Scrap} scrap, {record.Stats.Kills}k/{record.Stats.Wins}w over "
                + $"{record.Stats.Matches} match(es), created {record.CreatedUtc:u}";

        Console.WriteLine($"[ACCOUNTS] /whoami {session.Remote}: {line}");
        Console.WriteLine(
            $"[ACCOUNTS] store: {AccountStore.AccountCount} accounts, "
                + $"{AccountStore.CharacterCount} characters, {AccountStore.Saves} saves this run, "
                + $"dir {AccountStore.Root}");

        return [TextAlert(line)];
    }

    /// <summary>
    /// <c>/rename &lt;name&gt;</c> — renames the character in the store. The 1087 client caches the
    /// name it was handed at character select, so the new name is only fully visible after a
    /// relog; that is stated in the alert rather than left as a surprise.
    /// </summary>
    public static List<byte[]> Rename(ZoneSession session, string[] args)
    {
        if (args.Length == 0)
        {
            return [TextAlert("usage: /rename <name>  (3-20 letters, digits, space, _ or -)")];
        }

        // ZoneCommands lower-cases the whole argument string before splitting, so the name arrives
        // in lower case whatever the player typed. Title-casing each word is the least surprising
        // reconstruction; the store's uniqueness check is case-insensitive either way.
        string requested = string.Join(' ', args.Select(Capitalise));

        if (!AccountStore.Enabled)
        {
            return [TextAlert("/rename needs the account store, which is switched off")];
        }

        if (!AccountStore.RenameCharacter(session.Character.CharacterId, requested, out string error))
        {
            Console.WriteLine($"[ACCOUNTS] /rename refused for {session.Remote}: {error}");
            return [TextAlert($"rename refused: {error}")];
        }

        string applied =
            AccountStore.FindCharacter(session.Character.CharacterId)?.Name ?? requested;
        session.Character.Name = applied;

        return [TextAlert($"renamed to {applied} — relog to see it on the character screen")];
    }

    private static string Capitalise(string word) =>
        word.Length == 0 ? word : char.ToUpperInvariant(word[0]) + word[1..];
}
