using LoginServer.Login;
using LoginServer.Zone;

namespace LoginServer.Account;

/// <summary>
/// The four one-line hooks the zone calls, and the only file in <c>Account\</c> that knows what a
/// <see cref="ZoneSession"/> is.
///
/// <para>
/// <see cref="MatchLedger"/> is deliberately free of zone types so the whole placement algorithm
/// can be self-tested with no world, no sockets and no sessions. This adapter is the seam: it pulls
/// the four numbers a result row needs (character id, name, kills, damage) off a live session and
/// hands them over. Everything in here is a no-op when the session is not a match participant, or
/// when the character has no account.
/// </para>
/// </summary>
internal static class MatchAccounting
{
    /// <summary>
    /// A player has just died. <paramref name="aliveAfter"/> is the participant count AFTER the
    /// death — the same number <c>ZoneEndgame.SendDeathInfoOnce</c> sends as <c>rank0</c>.
    /// </summary>
    internal static void NoteElimination(ZoneSession session, int aliveAfter, string fate)
    {
        if (!AccountTicket.On || !MatchLedger.RealResults)
        {
            return;
        }

        MatchLedger.NoteExit(
            session.Character.CharacterId,
            session.Character.Name,
            AccountKeyOf(session),
            ZoneCombat.KillsOf(session),
            ZoneCombat.DamageToPlayersBy(session),
            aliveAfter,
            fate);
    }

    /// <summary>
    /// A session retired (disconnect, timeout, admin kick) while it was still alive in a live
    /// match. Treated as an elimination at the CURRENT alive count minus this player: they are out,
    /// so everyone still standing beats them.
    ///
    /// <para>
    /// Careful about the arithmetic. <c>ZoneMatchFlow.AliveParticipants()</c> still counts this
    /// session at the moment the retire hook runs (the registry entry has not gone yet and
    /// <c>Match.Dead</c> was never set), so the number of players who beat this one is
    /// <c>alive - 1</c>, and the placement is therefore <c>alive</c>. Passing <c>alive</c>
    /// straight through would place a leaver one worse than the man who shot him a second earlier.
    /// </para>
    /// </summary>
    internal static void NoteLeave(ZoneSession session)
    {
        if (!AccountTicket.On || !MatchLedger.RealResults)
        {
            return;
        }

        if (!session.WorldReleased || !session.Match.InMatch || session.Match.Dead
            || session.Match.Spectating)
        {
            return;
        }

        int aliveAfter = Math.Max(0, ZoneMatchFlow.AliveParticipants() - 1);

        MatchLedger.NoteExit(
            session.Character.CharacterId,
            session.Character.Name,
            AccountKeyOf(session),
            ZoneCombat.KillsOf(session),
            ZoneCombat.DamageToPlayersBy(session),
            aliveAfter,
            "left the match");
    }

    /// <summary>
    /// <c>POST /api/internal/presence</c>, through the queue. <paramref name="state"/> is
    /// <c>ingame</c> or <c>offline</c> — the contract has no third value, and "in launcher" is the
    /// website's own knowledge, not this server's.
    /// </summary>
    internal static void NotePresence(ulong characterId, string state)
    {
        if (!AccountTicket.WebConfigured)
        {
            return;
        }

        string accountId = TicketCodec.AccountIdFromKey(AccountStore.AccountOf(characterId)?.Key);

        if (accountId.Length == 0)
        {
            return;
        }

        ResultQueue.EnqueuePresence(accountId, state);
    }

    /// <summary>
    /// Keeps a live participant's kills and damage current in the ledger. Called for everybody at
    /// match end so a survivor's row is the row they finished with rather than the row they had
    /// when the ledger last heard about them (which, for somebody who never died, is never).
    /// </summary>
    internal static void NoteAlive(ZoneSession session)
    {
        if (!AccountTicket.On || !MatchLedger.RealResults)
        {
            return;
        }

        MatchLedger.NoteAlive(
            session.Character.CharacterId,
            session.Character.Name,
            AccountKeyOf(session),
            ZoneCombat.KillsOf(session),
            ZoneCombat.DamageToPlayersBy(session));
    }

    /// <summary>
    /// The account key this character belongs to, or the empty string for a bot / an unstored
    /// character. Never invented: a row with no account key is still written to the ledger (so the
    /// placements of the OTHER players stay correct) but is skipped by
    /// <see cref="MatchLedger.ContractBody"/>.
    /// </summary>
    private static string AccountKeyOf(ZoneSession session) =>
        AccountStore.AccountOf(session.Character.CharacterId)?.Key ?? string.Empty;
}
