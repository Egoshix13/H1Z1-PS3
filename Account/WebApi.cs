using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace LoginServer.Account;

/// <summary>
/// The game server's half of the <b>internal</b> web API (round 31, shared contract v1). Four
/// endpoints, all authenticated by the single header <c>X-H1Z1-Server-Key</c>:
///
/// <list type="bullet">
/// <item><description><c>POST /api/internal/names/claim</c> <c>{accountId, name}</c> →
/// 200 <c>{ok:true, name}</c> | 409 <c>{ok:false, reason}</c>.</description></item>
/// <item><description><c>GET /api/internal/accounts/{accountId}</c> →
/// <c>{accountId, characterName|null, banned, createdAt}</c>.</description></item>
/// <item><description><c>POST /api/internal/match-results</c> — idempotent on
/// <c>matchId</c>.</description></item>
/// <item><description><c>POST /api/internal/presence</c> <c>{accountId, state, serverId}</c>.</description></item>
/// </list>
///
/// <para>
/// <b>Only the name claim is ever called synchronously</b>, and only from CharacterCreate, because
/// that reply cannot be invented later — the client is waiting on it to decide whether the
/// character exists. Everything else goes through <see cref="ResultQueue"/>, off the receive
/// thread and durable across a restart, because a match result is worth keeping and nobody is
/// watching a progress bar for it.
/// </para>
///
/// <para>
/// <b>Timeouts are the contract, not an accident.</b> The synchronous path is capped at
/// <see cref="AccountTicket.WebTimeoutMs"/> and a breach is an OUTAGE, handled by
/// <see cref="AccountTicket.NameClaimOfflinePolicy"/> — never an exception that reaches the packet
/// dispatcher, and never a stall long enough for the other 149 players to notice.
/// </para>
/// </summary>
internal static class WebApi
{
    internal enum ClaimOutcome
    {
        /// <summary>200 — the name is this account's, globally.</summary>
        Ok = 0,

        /// <summary>409 — somebody else has it, or it is reserved/profane/invalid.</summary>
        Conflict,

        /// <summary>Unreachable, timed out, 5xx, or an answer we could not parse.</summary>
        Offline,

        /// <summary>No <c>H1Z1_WEB_API</c> / <c>H1Z1_SERVER_KEY</c>, or no web account id. Not a
        /// failure: this server simply has no global name authority to ask.</summary>
        NotConfigured,
    }

    internal readonly record struct ClaimResult(ClaimOutcome Outcome, string Reason, string Detail)
    {
        internal bool Denied => Outcome == ClaimOutcome.Conflict;
    }

    /// <summary>
    /// One client for the process. <see cref="HttpClient.Timeout"/> is deliberately generous — the
    /// real deadline is the per-request <see cref="CancellationTokenSource"/>, because the queue's
    /// retries can afford to wait and the login path cannot, and one client with two callers must
    /// not impose the stricter of the two on both.
    /// </summary>
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(5),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        Timeout = TimeSpan.FromSeconds(30),
    };

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private static long _requests;

    private static long _failures;

    internal static long Requests => Interlocked.Read(ref _requests);

    internal static long Failures => Interlocked.Read(ref _failures);

    /// <summary>
    /// <b>Blocking, and it is on the UDP receive thread.</b> Capped at
    /// <see cref="AccountTicket.WebTimeoutMs"/>. Called at most once per character ever created, so
    /// the worst case is one 2-second stall the first time a given player types a name — which is
    /// the price of a globally unique name, paid once. Any longer path (retries, backoff) belongs
    /// in the queue, not here.
    /// </summary>
    internal static ClaimResult ClaimName(string accountId, string name)
    {
        if (!AccountTicket.WebConfigured || accountId.Length == 0)
        {
            return new ClaimResult(ClaimOutcome.NotConfigured, string.Empty, string.Empty);
        }

        var clock = Stopwatch.StartNew();

        try
        {
            using var cts = new CancellationTokenSource(AccountTicket.WebTimeoutMs);
            ClaimResult result = ClaimNameAsync(accountId, name, cts.Token)
                .ConfigureAwait(false)
                .GetAwaiter()
                .GetResult();

            Console.WriteLine(
                $"[ACCOUNT] names/claim \"{name}\" for {accountId} -> {result.Outcome}"
                    + (result.Reason.Length == 0 ? string.Empty : $" ({result.Reason})")
                    + $" in {clock.ElapsedMilliseconds} ms");

            return result;
        }
        catch (Exception e)
        {
            Interlocked.Increment(ref _failures);
            Console.WriteLine(
                $"[ACCOUNT] ⚠ names/claim \"{name}\" for {accountId} FAILED after "
                    + $"{clock.ElapsedMilliseconds} ms: {e.Message}");

            return new ClaimResult(ClaimOutcome.Offline, "unreachable", e.Message);
        }
    }

    private static async Task<ClaimResult> ClaimNameAsync(
        string accountId, string name, CancellationToken token)
    {
        using HttpRequestMessage request = Build(
            HttpMethod.Post,
            "/api/internal/names/claim",
            JsonSerializer.Serialize(new { accountId, name }, Json));

        using HttpResponseMessage response =
            await Http.SendAsync(request, token).ConfigureAwait(false);

        string body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.OK)
        {
            return new ClaimResult(ClaimOutcome.Ok, string.Empty, body);
        }

        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            return new ClaimResult(ClaimOutcome.Conflict, ReasonOf(body), body);
        }

        // 401/403 is a misconfiguration, not a name problem, and must NOT be reported to the
        // player as "that name is taken". 5xx is an outage. Both land on Offline so the offline
        // policy decides — and both are loud in the log.
        Interlocked.Increment(ref _failures);
        Console.WriteLine(
            $"[ACCOUNT] ⚠ names/claim answered {(int)response.StatusCode} "
                + $"{response.StatusCode} — treated as an OUTAGE, not as a refusal. Body: "
                + Trim(body, 200));

        return new ClaimResult(ClaimOutcome.Offline, $"http {(int)response.StatusCode}", body);
    }

    /// <summary>
    /// Extracts <c>reason</c> from a 409 body. Anything unparseable becomes <c>taken</c>: the
    /// conservative reading of "the web said no" is that the name belongs to somebody else, which
    /// is the message that tells the player to pick a different one.
    /// </summary>
    private static string ReasonOf(string body)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);

            if (document.RootElement.TryGetProperty("reason", out JsonElement reason)
                && reason.ValueKind == JsonValueKind.String)
            {
                return (reason.GetString() ?? "taken").Trim().ToLowerInvariant();
            }
        }
        catch (JsonException)
        {
            // Fall through.
        }

        return "taken";
    }

    /// <summary>
    /// The queue's POST. Returns true only for a 2xx (delivered, delete the item) and for a
    /// permanent 4xx that is not worth retrying (delivered as far as this server is concerned —
    /// the caller moves it aside instead of deleting it, see <see cref="ResultQueue"/>).
    /// </summary>
    internal static async Task<(bool Delivered, bool Permanent, string Detail)> PostAsync(
        string path, string jsonBody, CancellationToken token)
    {
        if (!AccountTicket.WebConfigured)
        {
            return (false, false, "no web API configured");
        }

        Interlocked.Increment(ref _requests);

        try
        {
            using HttpRequestMessage request = Build(HttpMethod.Post, path, jsonBody);
            using HttpResponseMessage response =
                await Http.SendAsync(request, token).ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                return (true, false, $"{(int)response.StatusCode}");
            }

            string body =
                await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);

            // 408 and 429 are "come back later"; every other 4xx means this body will never be
            // accepted and retrying it forever would keep the queue permanently non-empty, hiding
            // the next real failure behind it.
            bool permanent =
                (int)response.StatusCode is >= 400 and < 500
                && response.StatusCode is not (HttpStatusCode.RequestTimeout
                    or HttpStatusCode.TooManyRequests);

            Interlocked.Increment(ref _failures);
            return (false, permanent, $"{(int)response.StatusCode} {Trim(body, 200)}");
        }
        catch (Exception e)
        {
            Interlocked.Increment(ref _failures);
            return (false, false, e.Message);
        }
    }

    private static HttpRequestMessage Build(HttpMethod method, string path, string? jsonBody)
    {
        var request = new HttpRequestMessage(method, $"{AccountTicket.WebApi}{path}");
        request.Headers.TryAddWithoutValidation("X-H1Z1-Server-Key", AccountTicket.ServerKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (jsonBody is not null)
        {
            request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        return request;
    }

    private static string Trim(string value, int max) =>
        value.Length <= max ? value : $"{value[..max]}... (+{value.Length - max})";
}
