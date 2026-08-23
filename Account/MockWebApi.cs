using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace LoginServer.Account;

/// <summary>
/// <b>A stand-in for <c>H1Z1.Web</c>'s four internal endpoints, in this process, on TCP 31280.</b>
///
/// <para>
/// It exists so <c>--selftest-accounts</c> can prove the claim / 409 / retry / idempotency
/// behaviour without agent r31-web's server existing yet, and so a click-test of the login path
/// can be run against a web API that is guaranteed to be up. It is <b>not</b> a web server: no
/// routing table, no TLS, no keep-alive, one thread per connection, <c>Connection: close</c> on
/// every reply.
/// </para>
///
/// <para>
/// <b>Why a raw <see cref="TcpListener"/> and not <see cref="HttpListener"/>.</b> HttpListener goes
/// through http.sys, which on Windows needs a URL ACL reservation (<c>netsh http add urlacl</c>)
/// for anything but an elevated process — a self-test that has to be run as administrator is a
/// self-test nobody runs. A socket needs nothing.
/// </para>
///
/// <para>
/// It binds <c>127.0.0.1</c> only, never <c>IPAddress.Any</c>: this thing has a shared-secret
/// header and no other authentication, and it must never be reachable from another machine.
/// </para>
/// </summary>
internal sealed class MockWebApi : IDisposable
{
    private readonly TcpListener _listener;

    private readonly string _serverKey;

    private readonly CancellationTokenSource _stop = new();

    private readonly Lock _gate = new();

    private readonly Dictionary<string, string> _namesByAccount = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, string> _accountsByName = new(StringComparer.OrdinalIgnoreCase);

    private readonly HashSet<string> _matchIds = new(StringComparer.OrdinalIgnoreCase);

    private readonly List<string> _presence = [];

    private int _failNext;

    private int _requests;

    private int _matchPosts;

    private Task? _loop;

    internal MockWebApi(int port, string serverKey)
    {
        _serverKey = serverKey;
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _loop = Task.Run(() => AcceptAsync(_stop.Token));
    }

    internal int Port { get; }

    internal string BaseUrl => $"http://127.0.0.1:{Port}";

    /// <summary>Total requests served, including the ones deliberately failed.</summary>
    internal int Requests { get { lock (_gate) { return _requests; } } }

    /// <summary>How many <c>match-results</c> POSTs were ACCEPTED (a duplicate matchId is answered
    /// 200 but does not count — that is the idempotency the contract promises).</summary>
    internal int MatchesRecorded { get { lock (_gate) { return _matchPosts; } } }

    internal int MatchPostsSeen { get; private set; }

    internal IReadOnlyList<string> Presence { get { lock (_gate) { return [.. _presence]; } } }

    /// <summary>Make the next <paramref name="count"/> requests answer 503, to prove the retry
    /// path. Set before the POST that must fail.</summary>
    internal void FailNext(int count)
    {
        lock (_gate)
        {
            _failNext = count;
        }
    }

    /// <summary>Pre-claim a name for somebody else, so the next claim gets a real 409.</summary>
    internal void Preclaim(string accountId, string name)
    {
        lock (_gate)
        {
            _namesByAccount[accountId] = name;
            _accountsByName[name] = accountId;
        }
    }

    internal string? NameOf(string accountId)
    {
        lock (_gate)
        {
            return _namesByAccount.GetValueOrDefault(accountId);
        }
    }

    internal bool HasMatch(string matchId)
    {
        lock (_gate)
        {
            return _matchIds.Contains(matchId);
        }
    }

    public void Dispose()
    {
        try
        {
            _stop.Cancel();
            _listener.Stop();
            _loop?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception)
        {
            // Tearing down a test stub is never worth an exception in the log.
        }
        finally
        {
            _loop = null;
            _stop.Dispose();
        }
    }

    private async Task AcceptAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;

            try
            {
                client = await _listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return;
            }

            _ = Task.Run(() => ServeAsync(client), CancellationToken.None);
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                using NetworkStream stream = client.GetStream();
                (string method, string path, string body, string key) =
                    await ReadRequestAsync(stream).ConfigureAwait(false);

                lock (_gate)
                {
                    _requests++;
                }

                (int status, string payload) = Route(method, path, body, key);
                await WriteAsync(stream, status, payload).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // A malformed request from a test is a test bug, not a server crash.
            }
        }
    }

    private (int Status, string Body) Route(string method, string path, string body, string key)
    {
        if (!string.Equals(key, _serverKey, StringComparison.Ordinal))
        {
            return (401, "{\"ok\":false,\"reason\":\"bad server key\"}");
        }

        lock (_gate)
        {
            if (_failNext > 0)
            {
                _failNext--;
                return (503, "{\"ok\":false,\"reason\":\"pretend outage\"}");
            }
        }

        if (method == "POST" && path == "/api/internal/names/claim")
        {
            return ClaimName(body);
        }

        if (method == "POST" && path == "/api/internal/match-results")
        {
            return MatchResults(body);
        }

        if (method == "POST" && path == "/api/internal/presence")
        {
            return PresencePing(body);
        }

        if (method == "GET" && path.StartsWith("/api/internal/accounts/", StringComparison.Ordinal))
        {
            string accountId = path["/api/internal/accounts/".Length..];
            string? name;

            lock (_gate)
            {
                name = _namesByAccount.GetValueOrDefault(accountId);
            }

            return (200, JsonSerializer.Serialize(new
            {
                accountId,
                characterName = name,
                banned = false,
                createdAt = DateTime.UtcNow.ToString("o"),
            }));
        }

        return (404, "{\"ok\":false,\"reason\":\"no such endpoint\"}");
    }

    /// <summary>
    /// The contract's rules, implemented literally: 3-16 chars <c>[A-Za-z0-9_]</c>,
    /// case-insensitively unique, a small reserved list, one name per account, and a re-claim of
    /// the SAME name by the SAME account is a 200.
    /// </summary>
    private (int, string) ClaimName(string body)
    {
        string accountId = Field(body, "accountId");
        string name = Field(body, "name");

        if (name.Length is < 3 or > 16 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
        {
            return (409, "{\"ok\":false,\"reason\":\"invalid\"}");
        }

        if (name.Equals("admin", StringComparison.OrdinalIgnoreCase)
            || name.Equals("daybreak", StringComparison.OrdinalIgnoreCase))
        {
            return (409, "{\"ok\":false,\"reason\":\"reserved\"}");
        }

        lock (_gate)
        {
            if (_accountsByName.TryGetValue(name, out string? owner))
            {
                return string.Equals(owner, accountId, StringComparison.OrdinalIgnoreCase)
                    ? (200, JsonSerializer.Serialize(new { ok = true, name }))
                    : (409, "{\"ok\":false,\"reason\":\"taken\"}");
            }

            if (_namesByAccount.ContainsKey(accountId))
            {
                return (409, "{\"ok\":false,\"reason\":\"account already has a name\"}");
            }

            _namesByAccount[accountId] = name;
            _accountsByName[name] = accountId;
        }

        return (200, JsonSerializer.Serialize(new { ok = true, name }));
    }

    private (int, string) MatchResults(string body)
    {
        string matchId = Field(body, "matchId");
        MatchPostsSeen++;

        lock (_gate)
        {
            if (matchId.Length > 0 && _matchIds.Add(matchId))
            {
                _matchPosts++;
            }
        }

        return (200, "{\"ok\":true}");
    }

    private (int, string) PresencePing(string body)
    {
        lock (_gate)
        {
            _presence.Add($"{Field(body, "accountId")}={Field(body, "state")}");
        }

        return (200, "{\"ok\":true}");
    }

    /// <summary>Pulls one top-level string property out of a JSON body. The stub only ever needs
    /// strings, and a full model per endpoint would be more code than the server it stands in for.</summary>
    private static string Field(string json, string name)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);

            return document.RootElement.TryGetProperty(name, out JsonElement value)
                && value.ValueKind == JsonValueKind.String
                    ? value.GetString() ?? string.Empty
                    : string.Empty;
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }

    // ------------------------------------------------------------------ the wire

    private static async Task<(string Method, string Path, string Body, string ServerKey)>
        ReadRequestAsync(NetworkStream stream)
    {
        // Headers first, byte at a time until the blank line. Slow and completely adequate: the
        // whole point is to be obviously correct rather than fast.
        var head = new StringBuilder(512);
        int consecutiveNewlines = 0;
        var one = new byte[1];

        while (consecutiveNewlines < 2)
        {
            int read = await stream.ReadAsync(one.AsMemory(0, 1)).ConfigureAwait(false);

            if (read == 0)
            {
                break;
            }

            char c = (char)one[0];
            head.Append(c);

            if (c == '\n')
            {
                consecutiveNewlines++;
            }
            else if (c != '\r')
            {
                consecutiveNewlines = 0;
            }
        }

        string[] lines = head.ToString().Split('\n');
        string[] request = lines.Length > 0
            ? lines[0].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)
            : [];

        string method = request.Length > 0 ? request[0] : string.Empty;
        string path = request.Length > 1 ? request[1] : string.Empty;
        int length = 0;
        string serverKey = string.Empty;

        foreach (string line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');

            if (colon < 0)
            {
                continue;
            }

            string header = line[..colon].Trim();
            string value = line[(colon + 1)..].Trim();

            if (header.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                _ = int.TryParse(value, out length);
            }
            else if (header.Equals("X-H1Z1-Server-Key", StringComparison.OrdinalIgnoreCase))
            {
                serverKey = value;
            }
        }

        string body = string.Empty;

        if (length > 0)
        {
            var buffer = new byte[length];
            int got = 0;

            while (got < length)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(got, length - got))
                    .ConfigureAwait(false);

                if (read == 0)
                {
                    break;
                }

                got += read;
            }

            body = Encoding.UTF8.GetString(buffer, 0, got);
        }

        return (method, path, body, serverKey);
    }

    private static async Task WriteAsync(NetworkStream stream, int status, string body)
    {
        byte[] payload = Encoding.UTF8.GetBytes(body);
        string head =
            $"HTTP/1.1 {status} {Reason(status)}\r\n"
                + "Content-Type: application/json\r\n"
                + $"Content-Length: {payload.Length}\r\n"
                + "Connection: close\r\n\r\n";

        await stream.WriteAsync(Encoding.ASCII.GetBytes(head)).ConfigureAwait(false);
        await stream.WriteAsync(payload).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);
    }

    private static string Reason(int status) => status switch
    {
        200 => "OK",
        401 => "Unauthorized",
        404 => "Not Found",
        409 => "Conflict",
        503 => "Service Unavailable",
        _ => "Status",
    };
}
