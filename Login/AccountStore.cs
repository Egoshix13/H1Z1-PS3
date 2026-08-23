using System.Diagnostics;
using LoginServer.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LoginServer.Login;

/// <summary>
/// The one durable thing this server owns: who the 150 people are, what their characters are
/// called, and what they are wearing. Everything else in the process is rebuilt from the data
/// files at boot; this is rebuilt from disk.
///
/// <para>
/// <b>Why one file per account.</b> A single roster file has to be rewritten in full on every
/// skin click by every one of 150 players — 150x write amplification and one point of corruption
/// for the whole server. One file per account makes a save cost one account, makes a torn write
/// cost at most one player, and makes the boot census a directory listing. Measured at boot and
/// printed; see <see cref="Load"/>.
/// </para>
///
/// <para>
/// <b>Atomicity.</b> Every save writes <c>&lt;file&gt;.tmp</c>, flushes it to the disk (not merely
/// to the OS cache — <c>Flush(flushToDisk: true)</c>), then <see cref="File.Move(string, string,
/// bool)"/>s it over the real name. On NTFS that is MoveFileEx with MOVEFILE_REPLACE_EXISTING,
/// atomic within a volume: the next boot sees the whole old file or the whole new one, never a
/// half-written one. A crash mid-save costs the last change, never the account. A <c>.tmp</c>
/// found at boot means a crash between write and rename; it is renamed aside with a timestamp,
/// never deleted (project law 9).
/// </para>
///
/// <para>
/// <b>Threading.</b> Same situation as <see cref="CharacterRoster"/> — the login SoeServer and the
/// zone SoeServer are separate tasks with separate gates and both touch this, so it locks. Taken a
/// few times per login and once per skin click; never per datagram.
/// </para>
/// </summary>
internal static class AccountStore
{
    /// <summary>
    /// OFF-SWITCH for this whole wave's identity change. False restores round-18 behaviour
    /// exactly: identity minted per endpoint by <see cref="CharacterRoster"/>, one auto-named
    /// "Survivor{n}" per IP:port, no create, no delete, nothing on disk. Flip it if persistence
    /// itself is ever suspected in a click-test.
    /// </summary>
    internal static readonly bool Enabled = true;

    /// <summary>
    /// Ordinal 0 keeps the legacy character id <c>0xf3021b3a10d46e8c</c> that every dump and every
    /// round-18-and-earlier click-test used. This is NOT what makes the dumps neutral (those build
    /// <c>new PlayerCharacter()</c> straight from Program.cs and never come through here) — it is
    /// so the FIRST character on a fresh store is the exact guid the client has been shown for
    /// five rounds, including anything the client cached against it. False gives every character a
    /// <c>0x71..</c> id.
    /// </summary>
    internal static readonly bool LegacyOrdinalZeroId = true;

    /// <summary>
    /// When an account has no characters, do we invent one (round-18 behaviour: the player never
    /// sees a create screen) or send an empty roster so the client offers character creation?
    /// Default false — the point of this wave is that the player types their own name. Set
    /// <c>H1Z1_AUTO_CHARACTER=1</c> at boot to force the old behaviour if create ever regresses
    /// and the priority is simply getting people in-world.
    /// </summary>
    internal static bool AutoMintFirstCharacter { get; private set; }

    private const ulong PlayerGuidBase = 0x7100000000000000UL;

    private static readonly Lock Gate = new();

    private static readonly Dictionary<string, AccountRecord> ByKey = new(StringComparer.Ordinal);

    private static readonly Dictionary<ulong, (AccountRecord Account, CharacterRecord Character)>
        ByCharacterId = [];

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static string _root = string.Empty;

    private static ulong _nextOrdinal;

    private static long _saves;

    public static string Root => _root;

    public static long Saves => Interlocked.Read(ref _saves);

    public static int AccountCount
    {
        get { lock (Gate) { return ByKey.Count; } }
    }

    public static int CharacterCount
    {
        get { lock (Gate) { return ByCharacterId.Count; } }
    }

    // ------------------------------------------------------------------ boot

    /// <summary>
    /// Reads every account file under <c>H1Z1_SAVE_DIR</c> (default
    /// <c>&lt;server&gt;\accounts</c>) and prints the boot census. Safe to call twice — the second
    /// call is a full reload from disk, which is exactly what <c>--selftest-accounts</c> uses to
    /// prove a restart brings the same people back.
    /// </summary>
    public static void Load(string? rootOverride = null)
    {
        // ROUND 29 (r29-scale): a reload must see everything that has been ASKED to be saved, not
        // just what the background writer happens to have got to. See OffGateAccountSave.
        FlushPending();

        AutoMintFirstCharacter =
            Environment.GetEnvironmentVariable("H1Z1_AUTO_CHARACTER") is "1" or "true" or "TRUE";

        string root = rootOverride
            ?? Environment.GetEnvironmentVariable("H1Z1_SAVE_DIR")
            ?? Path.Combine(AppContext.BaseDirectory, "accounts");

        var clock = Stopwatch.StartNew();
        int recovered = 0;
        int broken = 0;

        lock (Gate)
        {
            _root = Path.GetFullPath(root);
            ByKey.Clear();
            ByCharacterId.Clear();
            _nextOrdinal = 0;

            try
            {
                Directory.CreateDirectory(_root);
            }
            catch (Exception e)
            {
                Console.WriteLine(
                    $"[ACCOUNTS] ⚠ cannot create save dir \"{_root}\": {e.Message}. Running "
                        + "in-memory only — NOTHING WILL PERSIST this run.");
                _root = string.Empty;
                return;
            }

            // A .tmp left behind means a crash between write and rename. The real file is intact
            // by construction (the rename never started), so the .tmp is scrap — but a diagnostic
            // is never deleted, it is renamed aside.
            foreach (string orphan in SafeEnumerate(_root, "*.tmp"))
            {
                try
                {
                    File.Move(orphan, $"{orphan}.orphan-{DateTime.UtcNow:yyyyMMddHHmmss}");
                    recovered++;
                }
                catch (Exception e)
                {
                    Console.WriteLine($"[ACCOUNTS] ⚠ orphan temp {orphan}: {e.Message}");
                }
            }

            foreach (string path in SafeEnumerate(_root, "acct_*.json"))
            {
                AccountRecord? account;
                try
                {
                    account = JsonSerializer.Deserialize<AccountRecord>(File.ReadAllText(path), Json);
                }
                catch (Exception e)
                {
                    broken++;
                    Console.WriteLine(
                        $"[ACCOUNTS] ⚠ {Path.GetFileName(path)} did not parse ({e.Message}) — left "
                            + "on disk untouched; that account starts empty this run.");
                    continue;
                }

                if (account is null || account.Key.Length == 0)
                {
                    broken++;
                    continue;
                }

                Index(account);
            }
        }

        clock.Stop();

        Console.WriteLine(
            $"[ACCOUNTS] {AccountCount} accounts, {CharacterCount} characters loaded from {_root} "
                + $"in {clock.Elapsed.TotalMilliseconds:F0} ms"
                + (recovered > 0 ? $" ({recovered} orphaned temp file(s) set aside)" : string.Empty)
                + (broken > 0 ? $" ⚠ {broken} unreadable file(s)" : string.Empty));

        if (!Enabled)
        {
            Console.WriteLine(
                "[ACCOUNTS] ⚠ AccountStore.Enabled == false — the store is loaded but unused; "
                    + "identity falls back to per-endpoint minting and nothing new is saved.");
        }
    }

    private static IEnumerable<string> SafeEnumerate(string root, string pattern)
    {
        try
        {
            return Directory.EnumerateFiles(root, pattern, SearchOption.TopDirectoryOnly).ToArray();
        }
        catch (Exception e)
        {
            Console.WriteLine($"[ACCOUNTS] ⚠ cannot list {root}: {e.Message}");
            return [];
        }
    }

    /// <summary>Puts a loaded or created account into both indices and advances the id counter.</summary>
    private static void Index(AccountRecord account)
    {
        ByKey[account.Key] = account;

        foreach (CharacterRecord character in account.Characters)
        {
            ByCharacterId[character.CharacterId] = (account, character);

            // The next free ordinal is derived from the ids on disk rather than from a counter
            // file: a counter file can go stale against the accounts (crash between the two
            // writes) and hand out an id that is already in use, which silently makes two people
            // one character — the exact failure CharacterRoster was written to end.
            ulong ordinal = character.CharacterId == CharacterRoster.LegacyCharacterId
                ? 0
                : character.CharacterId - PlayerGuidBase;

            if (character.CharacterId == CharacterRoster.LegacyCharacterId
                || character.CharacterId > PlayerGuidBase)
            {
                _nextOrdinal = Math.Max(_nextOrdinal, ordinal + 1);
            }
        }
    }

    // ---------------------------------------------------------------- lookup

    /// <summary>Finds or creates the account for a derived key. Never returns null.</summary>
    public static AccountRecord Open(string accountKey, string evidence)
    {
        lock (Gate)
        {
            if (ByKey.TryGetValue(accountKey, out AccountRecord? existing))
            {
                existing.LastSeenUtc = DateTime.UtcNow;
                existing.Evidence = evidence;
                return existing;
            }

            var created = new AccountRecord
            {
                Key = accountKey,
                Evidence = evidence,
                CreatedUtc = DateTime.UtcNow,
                LastSeenUtc = DateTime.UtcNow,
            };

            ByKey[accountKey] = created;
            Console.WriteLine($"[ACCOUNTS] new account \"{accountKey}\" ({evidence})");
            SaveLocked(created);
            return created;
        }
    }

    public static AccountRecord? TryOpen(string accountKey)
    {
        lock (Gate) { return ByKey.GetValueOrDefault(accountKey); }
    }

    public static CharacterRecord? FindCharacter(ulong characterId)
    {
        lock (Gate)
        {
            return ByCharacterId.TryGetValue(characterId, out var hit) ? hit.Character : null;
        }
    }

    public static AccountRecord? AccountOf(ulong characterId)
    {
        lock (Gate)
        {
            return ByCharacterId.TryGetValue(characterId, out var hit) ? hit.Account : null;
        }
    }

    // ---------------------------------------------------------------- mutate

    /// <summary>
    /// Creates a character on an account and saves before returning — a create that is not on disk
    /// before the reply goes out is a name the player types once and loses to a crash. Returns null
    /// with <paramref name="error"/> set when the name is unusable or taken.
    /// </summary>
    public static CharacterRecord? CreateCharacter(
        AccountRecord account, string requestedName, uint headType, uint gender, out string error)
    {
        string name = SanitiseName(requestedName);

        if (name.Length == 0)
        {
            error = "name is empty or too short after sanitising";
            return null;
        }

        lock (Gate)
        {
            if (account.Characters.Count >= AccountRecord.MaxCharacters)
            {
                error = $"account already holds {account.Characters.Count} characters";
                return null;
            }

            if (NameTakenLocked(name, exempt: 0))
            {
                error = $"the name \"{name}\" is already taken";
                return null;
            }

            ulong ordinal = _nextOrdinal++;
            ulong characterId = ordinal == 0 && LegacyOrdinalZeroId
                ? CharacterRoster.LegacyCharacterId
                : PlayerGuidBase + ordinal;

            var character = new CharacterRecord
            {
                CharacterId = characterId,
                Name = name,
                HeadType = headType == 0 ? 1 : headType,

                // ROUND 22. This line used to read `gender == 0 ? 1 : gender`, which turned every
                // create that sent gender 0 into a MALE character on disk. The client's female
                // create is exactly that shape in our own login oracle
                // (tools/tsoracle/login/oracle.js, `createRequest.Ada.female` = headType 4,
                // gender 0), and the reference reads any non-1 gender as female
                // (`gender == 1 ? "Male" : "Female"`). So the coercion inverted the player's
                // choice at the one moment it was recorded.
                //
                // The HEAD TYPE is the authority — it is what CharacterAppearance already uses to
                // pick actor model 9474 vs 9240, i.e. what the client draws the body from — so a
                // 0 (or absent) gender is filled in from the head rather than assumed male. A
                // gender the client did send is stored verbatim; nothing on the wire reads this
                // field directly any more (see GenderModels).
                Gender = gender != 0
                    ? gender
                    : GenderModels.GenderOf(CharacterAppearance.ForHeadType(headType).ActorModelId),
                CreatedUtc = DateTime.UtcNow,
                LastLoginUtc = DateTime.UtcNow,
            };

            account.Characters.Add(character);
            ByCharacterId[characterId] = (account, character);
            SaveLocked(account);

            Console.WriteLine(
                $"[ACCOUNTS] created character \"{name}\" id=0x{characterId:x16} headType="
                    + $"{character.HeadType} gender={character.Gender} on account \"{account.Key}\" "
                    + $"({account.Characters.Count} character(s) on it)");

            error = string.Empty;
            return character;
        }
    }

    public static bool DeleteCharacter(AccountRecord account, ulong characterId)
    {
        lock (Gate)
        {
            CharacterRecord? victim =
                account.Characters.FirstOrDefault(c => c.CharacterId == characterId);

            if (victim is null)
            {
                Console.WriteLine(
                    $"[ACCOUNTS] delete refused: 0x{characterId:x16} is not on account "
                        + $"\"{account.Key}\" — a client may only delete its own characters");
                return false;
            }

            account.Characters.Remove(victim);
            ByCharacterId.Remove(characterId);
            SaveLocked(account);

            Console.WriteLine(
                $"[ACCOUNTS] deleted character \"{victim.Name}\" 0x{characterId:x16} from "
                    + $"\"{account.Key}\"");
            return true;
        }
    }

    public static bool RenameCharacter(ulong characterId, string requestedName, out string error)
    {
        string name = SanitiseName(requestedName);

        if (name.Length == 0)
        {
            error = "name is empty or too short after sanitising";
            return false;
        }

        lock (Gate)
        {
            if (!ByCharacterId.TryGetValue(characterId, out var hit))
            {
                error = "no such character in the store";
                return false;
            }

            if (NameTakenLocked(name, exempt: characterId))
            {
                error = $"the name \"{name}\" is already taken";
                return false;
            }

            Console.WriteLine(
                $"[ACCOUNTS] renamed 0x{characterId:x16} \"{hit.Character.Name}\" -> \"{name}\"");
            hit.Character.Name = name;
            SaveLocked(hit.Account);
            error = string.Empty;
            return true;
        }
    }

    /// <summary>Case-insensitive uniqueness across the whole server. Caller holds the gate.</summary>
    private static bool NameTakenLocked(string name, ulong exempt)
    {
        foreach (AccountRecord account in ByKey.Values)
        {
            foreach (CharacterRecord character in account.Characters)
            {
                if (character.CharacterId != exempt
                    && string.Equals(character.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static bool NameAvailable(string requestedName) =>
        SanitiseName(requestedName).Length > 0
        && !NameTakenAcrossServer(SanitiseName(requestedName));

    private static bool NameTakenAcrossServer(string name)
    {
        lock (Gate) { return NameTakenLocked(name, exempt: 0); }
    }

    /// <summary>
    /// The match agent's entry point: call once per finished match, per player. Persists
    /// immediately — a match result held in memory until shutdown is a match result lost to the
    /// first crash, and match end is exactly when a server is most likely to be restarted.
    /// </summary>
    public static void RecordMatchResult(
        ulong characterId, int kills, bool won, int placement = 0, int deaths = 0, int damage = 0)
    {
        lock (Gate)
        {
            if (!ByCharacterId.TryGetValue(characterId, out var hit))
            {
                return;
            }

            CharacterStats stats = hit.Character.Stats;
            stats.Matches++;
            stats.Kills += kills;
            stats.Deaths += deaths;
            stats.Damage += damage;

            if (won)
            {
                stats.Wins++;
            }

            if (placement > 0 && (stats.BestPlacement == 0 || placement < stats.BestPlacement))
            {
                stats.BestPlacement = placement;
            }

            SaveLocked(hit.Account);

            Console.WriteLine(
                $"[ACCOUNTS] match result for \"{hit.Character.Name}\": +{kills} kills, "
                    + $"{(won ? "WIN" : $"place {placement}")} — totals {stats.Kills}k/{stats.Wins}w "
                    + $"over {stats.Matches} match(es)");
        }
    }

    /// <summary>Adds (or subtracts) scrap and saves. Returns the new balance.</summary>
    public static uint AddScrap(ulong characterId, int delta)
    {
        lock (Gate)
        {
            if (!ByCharacterId.TryGetValue(characterId, out var hit))
            {
                return 0;
            }

            long balance = hit.Character.Scrap + (long)delta;
            hit.Character.Scrap = (uint)Math.Clamp(balance, 0L, uint.MaxValue);
            SaveLocked(hit.Account);
            return hit.Character.Scrap;
        }
    }

    /// <summary>
    /// The wardrobe hook. Called with the WHOLE picked map rather than one pick, so a slot that a
    /// later click cleared cannot leave a stale row behind on disk.
    /// </summary>
    public static void SaveSkins(
        ulong characterId,
        IReadOnlyDictionary<uint, uint> apparel,
        IReadOnlyDictionary<uint, uint> weapons,
        IReadOnlyDictionary<uint, uint>? categories = null)
    {
        lock (Gate)
        {
            if (!ByCharacterId.TryGetValue(characterId, out var hit))
            {
                return;
            }

            var newApparel = new Dictionary<string, uint>(apparel.Count);
            foreach ((uint slot, uint item) in apparel)
            {
                newApparel[slot.ToString()] = item;
            }

            var newWeapons = new Dictionary<string, uint>(weapons.Count);
            foreach ((uint category, uint item) in weapons)
            {
                newWeapons[category.ToString()] = item;
            }

            hit.Character.ApparelSkins = newApparel;
            hit.Character.WeaponSkins = newWeapons;

            // ROUND 29. Written only when the caller has categories to write, so a save from an
            // older code path cannot silently erase the strip a pick was browsed in.
            if (categories is not null)
            {
                var newCategories = new Dictionary<string, uint>(categories.Count);
                foreach ((uint slot, uint prototype) in categories)
                {
                    newCategories[slot.ToString()] = prototype;
                }

                hit.Character.ApparelCategories = newCategories;
            }

            SaveLocked(hit.Account);
        }
    }

    /// <summary>Stamps last-login and flushes — used on zone session retire.</summary>
    public static void Touch(ulong characterId)
    {
        lock (Gate)
        {
            if (ByCharacterId.TryGetValue(characterId, out var hit))
            {
                hit.Character.LastLoginUtc = DateTime.UtcNow;
                SaveLocked(hit.Account);
            }
        }
    }

    public static void Save(AccountRecord account)
    {
        lock (Gate) { SaveLocked(account); }
    }

    // ------------------------------------------------------------------ disk

    /// <summary>
    /// ROUND 29 (r29-scale) OFF-SWITCH. <c>true</c> coalesces account saves and performs the
    /// fsync on a background writer; <c>false</c> is the round-28 behaviour — serialize, write,
    /// <c>flushToDisk: true</c>, rename and print, all inline.
    ///
    /// <para>
    /// <b>Why it matters at 150.</b> Every one of these calls arrives on the ZONE GATE:
    /// <c>ZoneAccounts.OnSessionRetired</c> runs inside the transport’s session reap, and the
    /// match-reset path saves every roster member in one pass. <c>Flush(flushToDisk: true)</c> is
    /// a real disk barrier — single-digit milliseconds on an SSD, tens on anything else — and for
    /// the whole of it no other client’s datagram can be handled, because the gate is the whole
    /// server. A 150-player match reset is 150 barriers back to back.
    /// </para>
    /// <para>
    /// <b>What is preserved.</b> The record is still serialized under <see cref="Gate"/>, so the
    /// snapshot is consistent; the write is still temp-file + fsync + atomic rename, so a crash
    /// mid-write cannot produce a torn account file; and <see cref="FlushPending"/> runs before
    /// every <see cref="Load"/> and at shutdown, so nothing that has been asked for can be read
    /// back stale. What changes is that N saves of the SAME account inside <see cref="CoalesceMs"/>
    /// become one write — the match-reset pattern exactly — and that the barrier happens on a
    /// thread that owns no lock anyone is waiting on.
    /// </para>
    /// <para>
    /// ⚠️ The window this opens: a save asked for and a hard power cut inside
    /// <see cref="CoalesceMs"/> loses that one change. The previous file on disk is intact — the
    /// rename is still atomic — so the failure mode is "the last 200 ms of progress", never a
    /// corrupt account. Set the switch false if that is not acceptable.
    /// </para>
    /// </summary>
    internal const bool OffGateAccountSave = true;

    /// <summary><see cref="OffGateAccountSave"/> as a runtime value; a const read in an if is
    /// folded away and CS0162 follows, and this project builds warning-clean.</summary>
    private static readonly bool OffGate = OffGateAccountSave;

    /// <summary>How long the writer waits after the first dirty mark before draining, so a burst
    /// of saves for one account becomes one write.</summary>
    private const int CoalesceMs = 200;

    /// <summary>Accounts asked to be saved and not yet written. Keyed by account key, which is
    /// what makes the coalescing happen. Only touched under <see cref="Gate"/>.</summary>
    private static readonly Dictionary<string, AccountRecord> Dirty = [];

    private static readonly SemaphoreSlim DirtySignal = new(0, 1);

    private static Task? _writer;

    private static long _coalesced;

    /// <summary>Saves merged away by coalescing — writes that did not happen.</summary>
    public static long Coalesced => Interlocked.Read(ref _coalesced);

    private static void SaveLocked(AccountRecord account)
    {
        if (_root.Length == 0)
        {
            return;
        }

        if (!OffGate)
        {
            WriteNow(account, Path.Combine(_root, FileNameFor(account.Key)));
            return;
        }

        if (Dirty.ContainsKey(account.Key))
        {
            Interlocked.Increment(ref _coalesced);
        }

        Dirty[account.Key] = account;

        _writer ??= Task.Run(WriterLoopAsync);

        try
        {
            DirtySignal.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already signalled and not yet drained. Nothing to do.
        }
    }

    /// <summary>The background writer. Waits for a dirty mark, gives the burst
    /// <see cref="CoalesceMs"/> to finish arriving, then drains.</summary>
    private static async Task WriterLoopAsync()
    {
        while (true)
        {
            try
            {
                await DirtySignal.WaitAsync().ConfigureAwait(false);
                await Task.Delay(CoalesceMs).ConfigureAwait(false);
                DrainOnce();
            }
            catch (Exception e)
            {
                // A writer that dies takes every later save with it, silently. Never let that
                // happen: report and keep looping.
                Console.WriteLine($"[ACCOUNTS] ⚠ background writer threw, still running: {e.Message}");
            }
        }
    }

    /// <summary>
    /// Serializes every dirty account under <see cref="Gate"/> — fast, and consistent with every
    /// other reader — then writes them with the lock RELEASED, which is the whole point.
    /// </summary>
    private static void DrainOnce()
    {
        List<(AccountRecord Account, string File, byte[] Payload)> batch = [];

        lock (Gate)
        {
            if (Dirty.Count == 0 || _root.Length == 0)
            {
                Dirty.Clear();
                return;
            }

            foreach (AccountRecord account in Dirty.Values)
            {
                batch.Add((
                    account,
                    Path.Combine(_root, FileNameFor(account.Key)),
                    JsonSerializer.SerializeToUtf8Bytes(account, Json)));
            }

            Dirty.Clear();
        }

        foreach ((AccountRecord account, string file, byte[] payload) in batch)
        {
            WriteFile(account, file, payload);
        }
    }

    /// <summary>
    /// Writes everything outstanding, on the CALLING thread, before returning. Called at the top
    /// of <see cref="Load"/> — a reload must see what has been asked for — and at shutdown.
    /// </summary>
    public static void FlushPending()
    {
        if (!OffGate)
        {
            return;
        }

        DrainOnce();
    }

    private static void WriteNow(AccountRecord account, string file)
    {
        byte[] payload;

        try
        {
            payload = JsonSerializer.SerializeToUtf8Bytes(account, Json);
        }
        catch (Exception e)
        {
            Console.WriteLine(
                $"[ACCOUNTS] ⚠ SAVE FAILED for \"{account.Key}\": {e.Message}. The previous file on "
                    + "disk is intact; this change lives only in memory.");
            return;
        }

        WriteFile(account, file, payload);
    }

    private static void WriteFile(AccountRecord account, string file, byte[] payload)
    {
        string temp = file + ".tmp";

        try
        {
            using (var stream = new FileStream(
                temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.None))
            {
                stream.Write(payload);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, file, overwrite: true);
            long n = Interlocked.Increment(ref _saves);

            Console.WriteLine(
                $"[ACCOUNTS] saved {Path.GetFileName(file)} — \"{account.Key}\", "
                    + $"{account.Characters.Count} character(s), {payload.Length} bytes (save #{n})");
        }
        catch (Exception e)
        {
            Console.WriteLine(
                $"[ACCOUNTS] ⚠ SAVE FAILED for \"{account.Key}\": {e.Message}. The previous file on "
                    + "disk is intact; this change lives only in memory.");
        }
    }

    /// <summary>
    /// Account keys are wire-supplied strings (a launcher ticket, a hardware-fingerprint digest, an
    /// IP) so they can contain anything at all, including path separators. The file name is
    /// therefore a hash — deterministic across restarts, always filesystem-safe, never a path
    /// traversal — with a readable prefix kept purely so the directory can be eyeballed. The full
    /// key lives INSIDE the file, which is where <see cref="Load"/> reads it from.
    /// </summary>
    internal static string FileNameFor(string accountKey)
    {
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(accountKey));
        string hash = Convert.ToHexString(digest.AsSpan(0, 8)).ToLowerInvariant();

        var readable = new StringBuilder(20);
        foreach (char c in accountKey)
        {
            if (readable.Length == 20)
            {
                break;
            }

            readable.Append(char.IsAsciiLetterOrDigit(c) ? c : '-');
        }

        return $"acct_{readable}_{hash}.json";
    }

    /// <summary>
    /// Character names go on the wire, onto other people's screens and into a file name's readable
    /// prefix. The reference's <c>isValidCharacterName</c> rejects anything matching
    /// <c>[^\w\s]</c> plus regex metacharacters, and rejects leading/trailing spaces; this is the
    /// same rule expressed as a whitelist (letters, digits, space, underscore, hyphen), clamped to
    /// 3..20 characters. Returns the empty string when the name is unusable.
    /// </summary>
    internal static string SanitiseName(string requested)
    {
        if (string.IsNullOrWhiteSpace(requested))
        {
            return string.Empty;
        }

        var clean = new StringBuilder(20);
        foreach (char c in requested.Trim())
        {
            if (clean.Length == 20)
            {
                break;
            }

            if (char.IsLetterOrDigit(c) || c is ' ' or '_' or '-')
            {
                clean.Append(c);
            }
        }

        string name = clean.ToString().Trim();
        return name.Length < 3 ? string.Empty : name;
    }
}

internal sealed class AccountRecord
{
    /// <summary>
    /// KOTK is a one-character game, but the roster reply is an array and the client's create
    /// screen offers "create" whenever the roster is short of the cap. Four is generous and keeps
    /// the reply well under a fragment.
    /// </summary>
    internal const int MaxCharacters = 4;

    public string Key { get; set; } = string.Empty;

    public DateTime CreatedUtc { get; set; }

    public DateTime LastSeenUtc { get; set; }

    /// <summary>How this key was derived, e.g. "sessionId ticket". Diagnostics only.</summary>
    public string Evidence { get; set; } = string.Empty;

    /// <summary>
    /// ROUND-22 DEV-CONSOLE HOOK — the only field this wave adds to the accounts work, declared in
    /// <c>out\wave20260820-r22\dev-console-report.md</c>. The account's admin/GM level, mirroring
    /// <c>PermissionLevel</c> (0 = ordinary player, 1 = moderator, 2 = admin, 3 = dev).
    ///
    /// <para>
    /// Default 0, and JSON omits it, so <b>every one of the 194 existing account files keeps
    /// working unchanged</b> and nothing is silently promoted. <see cref="ZoneAdmin.Resolve"/>
    /// reads it; nothing in this file acts on it.
    /// </para>
    /// </summary>
    public byte AdminLevel { get; set; }

    public List<CharacterRecord> Characters { get; set; } = [];
}

internal sealed class CharacterRecord
{
    public ulong CharacterId { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>1..6 per the reference's <c>Characters</c> enum; drives model/head/hair.</summary>
    public uint HeadType { get; set; } = 1;

    public uint Gender { get; set; } = 1;

    public DateTime CreatedUtc { get; set; }

    public DateTime LastLoginUtc { get; set; }

    public uint Scrap { get; set; }

    /// <summary>slotId -&gt; itemDefinitionId. JSON object keys are strings, hence the string key.</summary>
    public Dictionary<string, uint> ApparelSkins { get; set; } = [];

    /// <summary>weapon category prototype item id -&gt; itemDefinitionId.</summary>
    public Dictionary<string, uint> WeaponSkins { get; set; } = [];

    /// <summary>
    /// ROUND 29. apparel slotId -&gt; the SkinItemSlotItem PROTOTYPE_ITEM_ID of the strip the pick
    /// was browsed in. <c>ApparelSkins</c> alone cannot answer the SELECT_PREVIEW_ONLY question:
    /// 3440 (Black Unicorn Full Helmet, helmet strip 2827) and 2484 (Toxic Boonie Hat, hat strip
    /// 2158) are both ITEM_CLASS 25000, PARAM1 0, ITEM_TYPE 36 and both save as <c>"1": id</c>.
    /// Absent for every character saved before round 29, which is why the gate also re-derives
    /// from <c>IS_ARMOR</c>.
    /// </summary>
    public Dictionary<string, uint> ApparelCategories { get; set; } = [];

    public CharacterStats Stats { get; set; } = new();

    public Dictionary<uint, uint> ApparelSkinMap() => Numeric(ApparelSkins);

    public Dictionary<uint, uint> WeaponSkinMap() => Numeric(WeaponSkins);

    public Dictionary<uint, uint> ApparelCategoryMap() => Numeric(ApparelCategories);

    private static Dictionary<uint, uint> Numeric(Dictionary<string, uint> source)
    {
        var map = new Dictionary<uint, uint>(source.Count);
        foreach ((string key, uint value) in source)
        {
            if (uint.TryParse(key, out uint numeric))
            {
                map[numeric] = value;
            }
        }

        return map;
    }
}

internal sealed class CharacterStats
{
    public int Matches { get; set; }

    public int Kills { get; set; }

    public int Deaths { get; set; }

    public int Wins { get; set; }

    public int Damage { get; set; }

    public int BestPlacement { get; set; }
}
