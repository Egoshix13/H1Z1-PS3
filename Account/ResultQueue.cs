using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LoginServer.Account;

/// <summary>
/// <b>The outbox.</b> Every fact this game server owes the website — match results and presence —
/// is written to <c>H1Z1_SAVE_DIR\outbox\</c> as one JSON file per POST, retried on a background
/// timer with exponential backoff, and deleted only on a 2xx.
///
/// <para>
/// <b>Why a file and not a queue in memory.</b> A match ends, the web server is being redeployed,
/// and the result is gone — that is the failure this exists to make impossible. The unit of loss
/// is now "the machine lost power between the enqueue and the 50 ms writer tick", not "the website
/// was down for ten minutes". The plan's own words: "Disk-queued with retry so a web outage never
/// loses a match."
/// </para>
///
/// <para>
/// <b>Idempotency.</b> The contract makes <c>POST /api/internal/match-results</c> idempotent on
/// <c>matchId</c>, which is what makes a retry safe: a POST that timed out AFTER the web wrote the
/// rows is indistinguishable, from here, from one that never arrived, so it WILL be sent again and
/// the web must absorb it. This side adds a second guard —
/// <see cref="EnqueueMatchResults"/> refuses a matchId it has already queued this run — so a bug
/// in the caller cannot spam the same result.
/// </para>
///
/// <para>
/// <b>Off-gate, like <c>AccountStore.OffGateAccountSave</c>.</b> <see cref="Enqueue"/> takes a lock
/// just long enough to append to a list; the file write and the HTTP call both happen on the
/// background loop. Nothing in the UDP receive path ever touches a disk or a socket because of
/// this class. The cost is <see cref="WriteWindowMs"/> of exposure between an enqueue and the file
/// existing, documented and switchable (<see cref="OffGateQueueWrite"/>).
/// </para>
/// </summary>
internal static class ResultQueue
{
    /// <summary>
    /// <b>OFF-SWITCH.</b> False writes the queue file on the CALLING thread — durable the instant
    /// the enqueue returns, at the cost of a synchronous file write on the UDP receive thread at
    /// match end (150 players = 1 file, so this is far less bad than it sounds; it is false-able
    /// precisely because the trade is arguable).
    /// </summary>
    internal const bool OffGateQueueWrite = true;

    /// <summary><see cref="OffGateQueueWrite"/> as a runtime value; see <c>AccountTicket.On</c>.</summary>
    private static readonly bool OffGateWrite = OffGateQueueWrite;

    /// <summary>How long after an enqueue the background loop is guaranteed to have written the
    /// file. Also the loop's idle period.</summary>
    internal const int WriteWindowMs = 250;

    /// <summary>First retry delay. Doubles per attempt up to <see cref="MaxBackoffSeconds"/>.</summary>
    internal const int BaseBackoffSeconds = 5;

    internal const int MaxBackoffSeconds = 300;

    /// <summary>
    /// Multiplies every backoff. 1.0 in production; the self-test sets it to 0.002 so a two-outage
    /// retry sequence takes 30 ms instead of 15 seconds. Nothing else may touch it - a scaled
    /// backoff on a live server would hammer a struggling website.
    /// </summary>
    internal static double RetryScaleForTest { get; set; } = 1.0;

    /// <summary>
    /// After this many failed attempts an item is moved to <c>outbox\rejected\</c> rather than
    /// retried forever. It is MOVED, never deleted — project law 9 applies to anything that is
    /// evidence, and an undeliverable match result is evidence.
    /// </summary>
    internal const int MaxAttempts = 24;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private static readonly Lock Gate = new();

    /// <summary>Items not yet written to disk (off-gate) plus items read back at boot.</summary>
    private static readonly List<QueueItem> Pending = [];

    private static readonly HashSet<string> QueuedMatchIds = new(StringComparer.OrdinalIgnoreCase);

    private static string _root = string.Empty;

    private static Task? _loop;

    private static CancellationTokenSource? _stop;

    private static long _enqueued;

    private static long _delivered;

    private static long _rejected;

    internal static long Enqueued => Interlocked.Read(ref _enqueued);

    internal static long Delivered => Interlocked.Read(ref _delivered);

    internal static long Rejected => Interlocked.Read(ref _rejected);

    internal static string Root => _root;

    /// <summary>How many POSTs are still owed. The number a shutdown or a health check cares about.</summary>
    internal static int Depth
    {
        get { lock (Gate) { return Pending.Count; } }
    }

    /// <summary>One queued POST. Serialized verbatim; <see cref="Body"/> is stored as real JSON
    /// (not an escaped string) so a human reading the outbox can see what is owed.</summary>
    internal sealed class QueueItem
    {
        public string Id { get; set; } = string.Empty;

        /// <summary>"match-results" | "presence" | "name-claim". Log/diagnostics only.</summary>
        public string Kind { get; set; } = string.Empty;

        public string Path { get; set; } = string.Empty;

        public DateTime CreatedUtc { get; set; }

        public int Attempts { get; set; }

        public DateTime NextAttemptUtc { get; set; }

        public JsonElement Body { get; set; }

        /// <summary>Not serialized: the file this item lives in, once it has one.</summary>
        [JsonIgnore]
        public string File { get; set; } = string.Empty;

        /// <summary>
        /// Not serialized. 1 while a POST for this item is in the air.
        ///
        /// <para>
        /// <b>Without this the loop duplicates every slow POST.</b> The pump runs every
        /// <see cref="WriteWindowMs"/> (250 ms) and the HTTP timeout is 30 s, so a website that
        /// answers slowly - or not at all - would have the same match result fired at it 120 times
        /// concurrently, each one bumping <see cref="Attempts"/>, and the item would hit
        /// <see cref="MaxAttempts"/> and be given up on within seconds of its FIRST attempt. Found
        /// by the self-test, which pumps by hand alongside the background loop and printed a
        /// "delivered" and a "failed" line for one item.
        /// </para>
        /// </summary>
        [JsonIgnore]
        public int InFlight;
    }

    /// <summary>
    /// Reads back anything a previous run left owing and starts the retry loop. Called from
    /// <c>Program.cs</c> after <c>AccountStore.Load</c>, and by the self-test against a sandbox.
    /// </summary>
    internal static void Start(string? rootOverride = null)
    {
        Stop();

        string root = rootOverride
            ?? System.IO.Path.Combine(
                Environment.GetEnvironmentVariable("H1Z1_SAVE_DIR")
                    ?? System.IO.Path.Combine(AppContext.BaseDirectory, "accounts"),
                "outbox");

        lock (Gate)
        {
            Pending.Clear();
            QueuedMatchIds.Clear();
            _root = System.IO.Path.GetFullPath(root);

            try
            {
                Directory.CreateDirectory(_root);
            }
            catch (Exception e)
            {
                Console.WriteLine(
                    $"[ACCOUNT] ⚠ cannot create outbox \"{_root}\": {e.Message}. Match results "
                        + "will be queued IN MEMORY ONLY this run and lost on restart.");
                _root = string.Empty;
            }

            if (_root.Length > 0)
            {
                LoadLocked();
            }
        }

        _stop = new CancellationTokenSource();
        _loop = Task.Run(() => LoopAsync(_stop.Token));

        Console.WriteLine(
            $"[ACCOUNT] outbox {(_root.Length == 0 ? "(memory only)" : _root)} — "
                + $"{Depth} POST(s) owed from a previous run"
                + (AccountTicket.WebConfigured
                    ? $", retrying against {AccountTicket.WebApi}"
                    : ", NOT retrying (no web API configured — they will sit there until one is)"));
    }

    /// <summary>Stops the retry loop. Does not flush: unsent items stay on disk, which is the point.</summary>
    internal static void Stop()
    {
        try
        {
            _stop?.Cancel();
            _loop?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception)
        {
            // A cancelled loop throws on Wait; nothing here is worth reporting.
        }
        finally
        {
            _stop?.Dispose();
            _stop = null;
            _loop = null;
        }
    }

    private static void LoadLocked()
    {
        string[] files;

        try
        {
            files = Directory.GetFiles(_root, "*.json");
        }
        catch (Exception e)
        {
            Console.WriteLine($"[ACCOUNT] ⚠ outbox unreadable: {e.Message}");
            return;
        }

        Array.Sort(files, StringComparer.Ordinal);

        foreach (string file in files)
        {
            try
            {
                QueueItem? item =
                    JsonSerializer.Deserialize<QueueItem>(File.ReadAllText(file), Json);

                if (item is null || item.Path.Length == 0)
                {
                    continue;
                }

                item.File = file;
                Pending.Add(item);

                if (MatchIdOf(item) is { Length: > 0 } matchId)
                {
                    QueuedMatchIds.Add(matchId);
                }
            }
            catch (Exception e)
            {
                // Never delete it. A queue file that does not parse is a bug worth keeping.
                Console.WriteLine(
                    $"[ACCOUNT] ⚠ outbox item {System.IO.Path.GetFileName(file)} did not parse "
                        + $"({e.Message}) — left on disk, not retried.");
            }
        }
    }

    private static string MatchIdOf(QueueItem item) =>
        item.Body.ValueKind == JsonValueKind.Object
        && item.Body.TryGetProperty("matchId", out JsonElement id)
        && id.ValueKind == JsonValueKind.String
            ? id.GetString() ?? string.Empty
            : string.Empty;

    // =============================================================================================
    //  ENQUEUE
    // =============================================================================================

    /// <summary>
    /// The match-result POST. <paramref name="body"/> must already be the contract shape:
    /// <c>{matchId, mode, serverId, startedAt, endedAt, results:[…]}</c>.
    /// </summary>
    /// <returns>False when this matchId has already been queued this run.</returns>
    internal static bool EnqueueMatchResults(string matchId, object body)
    {
        lock (Gate)
        {
            if (!QueuedMatchIds.Add(matchId))
            {
                Console.WriteLine(
                    $"[ACCOUNT] match {matchId} is already in the outbox — not queued twice.");
                return false;
            }
        }

        Enqueue("match-results", "/api/internal/match-results", body);
        return true;
    }

    /// <summary>
    /// A presence ping. Cheap, frequent, and the least important thing in the queue — but it goes
    /// through the same durable path because two queues with two failure modes is one more than
    /// anybody will remember to check.
    /// </summary>
    internal static void EnqueuePresence(string accountId, string state)
    {
        if (accountId.Length == 0)
        {
            return;
        }

        Enqueue(
            "presence",
            "/api/internal/presence",
            new { accountId, state, serverId = AccountTicket.ServerId });
    }

    /// <summary>
    /// A name claim that could not be made synchronously because the web was unreachable. The
    /// character already exists locally with this name; this is the queue catching the web up.
    /// See <see cref="AccountTicket.NameClaimOfflinePolicy"/>.
    /// </summary>
    internal static void EnqueueNameClaim(string accountId, string name)
    {
        if (accountId.Length == 0)
        {
            return;
        }

        Console.WriteLine(
            $"[ACCOUNT] name claim deferred — \"{name}\" for {accountId} is queued for retry; the "
                + "character exists locally and the website will learn the name when it is back.");

        Enqueue("name-claim", "/api/internal/names/claim", new { accountId, name });
    }

    private static void Enqueue(string kind, string path, object body)
    {
        if (!AccountTicket.On)
        {
            return;
        }

        DateTime now = DateTime.UtcNow;

        var item = new QueueItem
        {
            Id = Guid.NewGuid().ToString("N"),
            Kind = kind,
            Path = path,
            CreatedUtc = now,
            Attempts = 0,
            NextAttemptUtc = now,
            Body = JsonSerializer.SerializeToElement(body, WebBodyJson),
        };

        lock (Gate)
        {
            Pending.Add(item);
        }

        Interlocked.Increment(ref _enqueued);

        if (!OffGateWrite)
        {
            WriteItem(item);
        }
    }

    /// <summary>camelCase, because that is what the contract's JSON is.</summary>
    private static readonly JsonSerializerOptions WebBodyJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    // =============================================================================================
    //  THE LOOP
    // =============================================================================================

    private static async Task LoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await PumpAsync(token).ConfigureAwait(false);
                await Task.Delay(WriteWindowMs, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                // A loop that dies takes every later result with it, silently. Never.
                Console.WriteLine($"[ACCOUNT] ⚠ outbox loop threw, still running: {e.Message}");

                try
                {
                    await Task.Delay(1000, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    /// <summary>
    /// One pass: write anything that has no file yet, then POST anything that is due. Exposed so
    /// the self-test can drive the queue deterministically instead of waiting on a timer.
    /// </summary>
    internal static async Task PumpAsync(CancellationToken token)
    {
        QueueItem[] snapshot;

        lock (Gate)
        {
            snapshot = [.. Pending];
        }

        foreach (QueueItem item in snapshot)
        {
            if (token.IsCancellationRequested)
            {
                return;
            }

            if (item.File.Length == 0)
            {
                WriteItem(item);
            }
        }

        if (!AccountTicket.WebConfigured)
        {
            return;
        }

        DateTime now = DateTime.UtcNow;

        foreach (QueueItem item in snapshot)
        {
            if (token.IsCancellationRequested)
            {
                return;
            }

            if (item.NextAttemptUtc > now)
            {
                continue;
            }

            // One POST per item at a time. See QueueItem.InFlight.
            if (Interlocked.CompareExchange(ref item.InFlight, 1, 0) != 0)
            {
                continue;
            }

            try
            {
                await AttemptAsync(item, token).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Exchange(ref item.InFlight, 0);
            }
        }
    }

    private static async Task AttemptAsync(QueueItem item, CancellationToken token)
    {
        item.Attempts++;

        (bool delivered, bool permanent, string detail) =
            await WebApi.PostAsync(item.Path, item.Body.GetRawText(), token).ConfigureAwait(false);

        if (delivered)
        {
            Complete(item, deleteFile: true);
            Interlocked.Increment(ref _delivered);

            Console.WriteLine(
                $"[ACCOUNT] outbox {item.Kind} {item.Id[..8]} delivered ({detail}) on attempt "
                    + $"{item.Attempts}; {Depth} still owed");

            return;
        }

        if (permanent || item.Attempts >= MaxAttempts)
        {
            Complete(item, deleteFile: false);
            Interlocked.Increment(ref _rejected);

            Console.WriteLine(
                $"[ACCOUNT] ⚠ outbox {item.Kind} {item.Id[..8]} gave up after {item.Attempts} "
                    + $"attempt(s) — {detail}. Moved to \\rejected, NOT deleted.");

            return;
        }

        int seconds = Math.Min(
            MaxBackoffSeconds, BaseBackoffSeconds * (int)Math.Pow(2, Math.Min(item.Attempts - 1, 10)));

        item.NextAttemptUtc = DateTime.UtcNow.AddSeconds(seconds * RetryScaleForTest);
        WriteItem(item);

        Console.WriteLine(
            $"[ACCOUNT] outbox {item.Kind} {item.Id[..8]} attempt {item.Attempts} failed "
                + $"({detail}); retrying in {seconds}s");
    }

    private static void Complete(QueueItem item, bool deleteFile)
    {
        lock (Gate)
        {
            Pending.Remove(item);

            if (MatchIdOf(item) is { Length: > 0 } matchId && !deleteFile)
            {
                // A rejected match result must be re-queueable by a human, so release the guard.
                QueuedMatchIds.Remove(matchId);
            }
        }

        if (item.File.Length == 0)
        {
            return;
        }

        try
        {
            if (deleteFile)
            {
                // A delivered queue item is not a diagnostic — it is a receipt for something the
                // web now holds. It is the one thing in this project that IS deleted, and only
                // after a 2xx.
                File.Delete(item.File);
                return;
            }

            string dead = System.IO.Path.Combine(_root, "rejected");
            Directory.CreateDirectory(dead);
            File.Move(
                item.File,
                System.IO.Path.Combine(dead, System.IO.Path.GetFileName(item.File)),
                overwrite: true);
        }
        catch (Exception e)
        {
            Console.WriteLine($"[ACCOUNT] ⚠ outbox tidy-up for {item.Id[..8]}: {e.Message}");
        }
    }

    private static void WriteItem(QueueItem item)
    {
        if (_root.Length == 0)
        {
            return;
        }

        string file = item.File.Length > 0
            ? item.File
            : System.IO.Path.Combine(
                _root,
                $"{item.CreatedUtc.ToString("yyyyMMdd'T'HHmmssfff", CultureInfo.InvariantCulture)}"
                    + $"_{item.Kind}_{item.Id[..8]}.json");

        string temp = file + ".tmp";

        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(item, Json));
            File.Move(temp, file, overwrite: true);
            item.File = file;
        }
        catch (Exception e)
        {
            Console.WriteLine(
                $"[ACCOUNT] ⚠ outbox write for {item.Kind} {item.Id[..8]} failed: {e.Message}. It "
                    + "is still queued in memory and will be retried, but a restart loses it.");
        }
    }

    /// <summary>The boot/shutdown line. Says what is owed and to whom.</summary>
    internal static string Census() =>
        $"[ACCOUNT] outbox: {Depth} owed, {Delivered} delivered, {Rejected} rejected, "
            + $"{Enqueued} enqueued this run"
            + (_root.Length == 0 ? " (memory only)" : $" — {_root}");
}
