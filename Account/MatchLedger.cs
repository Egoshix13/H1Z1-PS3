namespace LoginServer.Account;

/// <summary>
/// <b>The elimination order, and the two numbers round 21 could not fill in.</b>
///
/// <para>
/// Until round 31 <c>ZoneIntegration.RecordMatchResults</c> wrote <c>placement = 1</c> for the
/// winner and <c>0</c> for everybody else, and <c>damage = 0</c> for everybody, and said so in its
/// own doc comment: "the flow does not rank the fallen, and the elimination order is not recorded
/// anywhere". This class is that record. It is deliberately free of any zone type — it takes a
/// character id, a name, a kill count and a damage total — so the whole of it can be exercised by
/// the self-test with no sockets, no sessions and no world.
/// </para>
///
/// <para>
/// <b>Placement is the same number the death screen already draws, and that is not a coincidence.</b>
/// <c>ZoneEndgame.SendDeathInfoOnce</c> sends <c>rank0 = AliveParticipants()</c> — the count of
/// players still standing AFTER this death — and the client draws <c>rank0 + 1</c>
/// (<c>FUN_140496980</c>: <c>DAT_142b09588 = rank + 1</c>). So the placement the leaderboard
/// stores is <c>aliveAfterThisDeath + 1</c>: the last player to die with one other standing gets 2,
/// the winner gets 1. A player who saw "#7" on their death screen and "#8" on the website would be
/// a bug report every single time, so the two are computed from the same quantity by construction.
/// </para>
///
/// <para>
/// <b>A leaver is an elimination.</b> Alt-F4 with six players left is 7th place, not "no result".
/// The alternative — dropping the row — is how a leaderboard learns that quitting is free.
/// </para>
/// </summary>
internal static class MatchLedger
{
    /// <summary>
    /// <b>OFF-SWITCH.</b> False restores round 21 exactly: placement 1 for the winner and 0 for
    /// everybody else, damage 0. Kept because placement is the one number a leaderboard cannot be
    /// corrected for after the fact, and a wrong one is worse than an absent one.
    /// </summary>
    internal const bool RealPlacementAndDamage = true;

    /// <summary><see cref="RealPlacementAndDamage"/> as a runtime value; see
    /// <c>AccountTicket.On</c> for why the mirror exists.</summary>
    internal static bool RealResults { get; } = RealPlacementAndDamage;

    /// <summary>The only mode this server runs today. The contract's field is
    /// <c>"solo"|"duo"|"fives"</c>; duos and fives need the Group opcodes, which are phase 2.</summary>
    internal const string SoloMode = "solo";

    internal sealed record Row(
        ulong CharacterId,
        string CharacterName,
        string AccountKey,
        int Kills,
        int Damage,
        int Placement,
        int SurvivedSeconds,
        bool Won,
        string Fate);

    private sealed class Entry
    {
        public ulong CharacterId;

        public string CharacterName = string.Empty;

        public string AccountKey = string.Empty;

        public int Kills;

        public int Damage;

        /// <summary>0 until this player's fate is known.</summary>
        public int Placement;

        public int SurvivedSeconds;

        public string Fate = "alive";
    }

    private static readonly Lock Gate = new();

    private static readonly Dictionary<ulong, Entry> Entries = [];

    private static string _matchId = string.Empty;

    private static DateTime _startedAt = DateTime.UtcNow;

    private static int _matchNumber;

    /// <summary>The guid the contract's <c>matchId</c> carries, and the idempotency key the web
    /// deduplicates on. Minted once per match, at the drop.</summary>
    internal static string MatchId
    {
        get { lock (Gate) { return _matchId; } }
    }

    internal static DateTime StartedAt
    {
        get { lock (Gate) { return _startedAt; } }
    }

    internal static int Tracked
    {
        get { lock (Gate) { return Entries.Count; } }
    }

    /// <summary>
    /// Called once, at the drop, from <c>ZoneMatchFlow.BeginDrop</c>. A new match id here is what
    /// makes the web's idempotency work: two matches on one server run must never share one.
    /// </summary>
    internal static void BeginMatch(int matchNumber, DateTime startedAtUtc)
    {
        lock (Gate)
        {
            Entries.Clear();
            _matchId = Guid.NewGuid().ToString("D");
            _startedAt = startedAtUtc;
            _matchNumber = matchNumber;
        }

        Console.WriteLine(
            $"[ACCOUNT] match #{matchNumber} ledger opened — matchId {MatchId}, mode {SoloMode}, "
                + $"started {startedAtUtc:HH:mm:ss}Z");
    }

    /// <summary>
    /// Records one player's exit from the match, in order.
    ///
    /// <para>
    /// <paramref name="aliveAfter"/> is the number of participants still standing once this player
    /// is out — exactly what <c>ZoneEndgame</c> puts on the wire as <c>rank0</c> — so the placement
    /// stored is <c>aliveAfter + 1</c>. Idempotent: the first call for a character wins, because
    /// the elimination sweep and the disconnect path can both reach a player who has just died and
    /// the SECOND of them would compute a smaller alive count and a better placement.
    /// </para>
    /// </summary>
    internal static void NoteExit(
        ulong characterId,
        string characterName,
        string accountKey,
        int kills,
        int damage,
        int aliveAfter,
        string fate)
    {
        lock (Gate)
        {
            Entry entry = EntryLocked(characterId, characterName, accountKey);

            if (entry.Placement > 0)
            {
                return;
            }

            entry.Kills = kills;
            entry.Damage = damage;
            entry.Placement = Math.Max(1, aliveAfter + 1);
            entry.SurvivedSeconds = SecondsSinceStartLocked();
            entry.Fate = fate;

            Console.WriteLine(
                $"[ACCOUNT] ledger: \"{characterName}\" {fate} — placement #{entry.Placement} "
                    + $"({aliveAfter} still alive), {kills} kill(s), {damage} damage, "
                    + $"{entry.SurvivedSeconds}s survived");
        }
    }

    /// <summary>
    /// Keeps a live participant's kills/damage current without deciding their fate. Called for
    /// everybody at match end, so a survivor's numbers are the ones they finished with.
    /// </summary>
    internal static void NoteAlive(
        ulong characterId, string characterName, string accountKey, int kills, int damage)
    {
        lock (Gate)
        {
            Entry entry = EntryLocked(characterId, characterName, accountKey);

            if (entry.Placement > 0)
            {
                return;
            }

            entry.Kills = kills;
            entry.Damage = damage;
            entry.CharacterName = characterName;
        }
    }

    /// <summary>
    /// Closes the match and hands back every row, best placement first.
    ///
    /// <para>
    /// Anyone still without a placement is a survivor. The winner (matched by name, which is what
    /// <c>SharedMatch.WinnerName</c> holds) takes 1; any other survivor — a two-player draw, a
    /// match ended by an admin, the whole lobby still standing when the server was reset — is
    /// packed in behind them from 2. That case is a diagnostic, not a normal end, and it is logged
    /// as one.
    /// </para>
    /// </summary>
    internal static List<Row> Finish(string? winnerName)
    {
        lock (Gate)
        {
            List<Entry> survivors = [.. Entries.Values.Where(e => e.Placement == 0)];

            Entry? winner = winnerName is null
                ? null
                : survivors.FirstOrDefault(
                    e => string.Equals(e.CharacterName, winnerName, StringComparison.Ordinal));

            if (winner is not null)
            {
                winner.Placement = 1;
                winner.SurvivedSeconds = SecondsSinceStartLocked();
                winner.Fate = "won";
                survivors.Remove(winner);
            }

            if (survivors.Count > 0)
            {
                Console.WriteLine(
                    $"[ACCOUNT] ⚠ match ended with {survivors.Count} un-eliminated player(s) and "
                        + $"winner \"{winnerName ?? "(nobody)"}\" — they are placed from "
                        + $"#{(winner is null ? 1 : 2)} in roster order. A normal solo match ends "
                        + "with exactly one survivor.");
            }

            int next = winner is null ? 1 : 2;

            foreach (Entry survivor in survivors)
            {
                survivor.Placement = next++;
                survivor.SurvivedSeconds = SecondsSinceStartLocked();
                survivor.Fate = "survived";
            }

            List<Row> rows =
            [
                .. Entries.Values
                    .OrderBy(e => e.Placement)
                    .Select(e => new Row(
                        e.CharacterId,
                        e.CharacterName,
                        e.AccountKey,
                        e.Kills,
                        e.Damage,
                        e.Placement,
                        e.SurvivedSeconds,
                        e.Placement == 1 && winner is not null && ReferenceEquals(e, winner),
                        e.Fate)),
            ];

            return rows;
        }
    }

    /// <summary>Drops everything. Called after <see cref="Finish"/> has been consumed.</summary>
    internal static void Clear()
    {
        lock (Gate)
        {
            Entries.Clear();
        }
    }

    /// <summary>The contract body for <c>POST /api/internal/match-results</c>, or null when no row
    /// in this match belongs to a web account.</summary>
    internal static object? ContractBody(IReadOnlyList<Row> rows, DateTime endedAtUtc)
    {
        var results = new List<object>(rows.Count);

        foreach (Row row in rows)
        {
            string accountId = TicketCodec.AccountIdFromKey(row.AccountKey);

            if (accountId.Length == 0)
            {
                // A sid:/hw:/ip: account has no website identity. Reporting it under an invented
                // id would put a stranger's kills on somebody's profile.
                continue;
            }

            results.Add(new
            {
                accountId,
                characterName = row.CharacterName,
                placement = row.Placement,
                kills = row.Kills,
                damage = row.Damage,
                survivedSeconds = row.SurvivedSeconds,
            });
        }

        if (results.Count == 0)
        {
            return null;
        }

        return new
        {
            matchId = MatchId,
            mode = SoloMode,
            serverId = AccountTicket.ServerId,
            startedAt = StartedAt.ToString("o"),
            endedAt = endedAtUtc.ToString("o"),
            results,
        };
    }

    private static Entry EntryLocked(ulong characterId, string characterName, string accountKey)
    {
        if (!Entries.TryGetValue(characterId, out Entry? entry))
        {
            entry = new Entry
            {
                CharacterId = characterId,
                CharacterName = characterName,
                AccountKey = accountKey,
            };

            Entries[characterId] = entry;
        }

        if (entry.AccountKey.Length == 0 && accountKey.Length > 0)
        {
            entry.AccountKey = accountKey;
        }

        return entry;
    }

    private static int SecondsSinceStartLocked() =>
        Math.Max(0, (int)Math.Round((DateTime.UtcNow - _startedAt).TotalSeconds));

    /// <summary>Test seam: the self-test drives a whole match through this class with no zone.</summary>
    internal static void ResetForTest(DateTime startedAtUtc)
    {
        lock (Gate)
        {
            Entries.Clear();
            _matchId = Guid.NewGuid().ToString("D");
            _startedAt = startedAtUtc;
            _matchNumber = 0;
        }
    }

    internal static string Census() =>
        $"[ACCOUNT] ledger: match #{_matchNumber} {MatchId}, {Tracked} player(s) tracked, "
            + $"placement/damage {(RealPlacementAndDamage ? "REAL" : "round-21 winner-only")}";
}
