using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
namespace LoginServer.Soe;

/// <summary>
/// Handles one decrypted application packet and returns the packets to send back. The session is
/// passed rather than just the endpoint because the zone handler has to change the session's own
/// state mid-stream — it turns RC4 on when the gateway login lands.
/// </summary>
internal delegate List<byte[]> ApplicationDispatch(SoeSession session, ReadOnlySpan<byte> packet);

/// <summary>
/// UDP receive loop and session table for the SOE core protocol. One instance per endpoint —
/// the login server and the zone server differ only in port, label, dispatch, and whether the
/// reliable channel is encrypted.
/// </summary>
internal sealed class SoeServer(
    int port, string label, ApplicationDispatch dispatch, Func<string, bool> useEncryption)
{
    /// <summary>Trailing space included: every call site interpolates it as "{Tag}message".</summary>
    private string Tag => $"[{label}] ";

    /// <summary>
    /// Deliberately larger than the negotiated 512-byte MTU: an oversized datagram should be
    /// visible and logged, not silently truncated (or, on Windows, thrown as MessageSize).
    /// </summary>
    private const int ReceiveBufferLength = 2048;

    /// <summary>How often <see cref="SweepResendsAsync"/> runs. The reference gives each stream
    /// its own <c>setInterval</c>; one sweep over every session is behaviourally the same thing at
    /// this granularity and does not put a timer per client on the thread pool.</summary>
    private const int ResendSweepIntervalMs = 250;

    /// <summary>How often the sweep prints the process-wide transport totals. See the call site.
    /// </summary>
    private const int TransportTotalsIntervalMs = 10_000;

    private long _lastTotalsAt;

    /// <summary>
    /// How long a session may go without a single inbound datagram before it is retired.
    ///
    /// <para>
    /// ⚠️ Until this existed the ONLY way a session left <see cref="_sessions"/> was the explicit
    /// Disconnect opcode — which is precisely the thing a client that crashes, is killed, or drops
    /// off a NAT never sends. Its <see cref="SoeSession"/>, its whole un-acked send cache and its
    /// zone state stayed resident for the life of the process AND were walked by every 250 ms
    /// sweep. Over a long session that is a leak whose size is set by how many people have played,
    /// not by how many are playing.
    /// </para>
    /// <para>
    /// Two minutes is deliberately far beyond anything a live client can go quiet for: the retail
    /// client pings on a seconds-long timer and this server acks every reliable datagram it
    /// receives, so a real connection touches its session many times a minute even when nobody is
    /// moving.
    /// </para>
    /// <para>
    /// ⚠️ This is now the ONLY thing that decides a peer is gone, and that is the point. The output
    /// stream used to make its own competing ruling — it abandoned any sequence unacknowledged for
    /// <c>MaxResendTries × ResendTimeoutMs</c>, about six seconds — and being ~20× shorter than
    /// this one it always fired first, on sessions that were alive and acking throughout
    /// (out/bot-multiclient-20260816 at N=20). The output stream now retransmits for as long as the
    /// session exists and expresses doubt only by slowing down; see
    /// <c>ReliableOutputStream.MaxResendTries</c>. So a dead peer IS still being retransmitted to
    /// when the reap happens, by design, and the reap is what stops it.
    /// </para>
    /// </summary>
    private const int IdleTimeoutMs = 120_000;

    /// <summary>
    /// Called with the endpoint of a session that has just been retired, whether by the Disconnect
    /// opcode or by the idle reaper.
    ///
    /// <para>
    /// This exists for exactly one reason: <c>ZonePacketHandler</c> keeps its own
    /// <c>Dictionary&lt;IPEndPoint, ZoneSession&gt;</c>, and it only ever REPLACES an entry — when
    /// the same endpoint comes back with a different <see cref="SoeSession"/>. An endpoint that
    /// never returns therefore leaves its ZoneSession behind forever, and a ZoneSession is not
    /// small: it carries the client's SpawnedEntities set, which holds an id for every world
    /// entity streamed to it. Removing the SoeSession alone is NOT sufficient, which is worth
    /// stating because the reference-identity check in <c>SessionFor</c> makes it look as though it
    /// might be.
    /// </para>
    /// </summary>
    public Action<IPEndPoint>? SessionRetired { get; set; }

    /// <summary>
    /// Called once per resend sweep, under <see cref="_gate"/>, BEFORE the per-session walk.
    ///
    /// <para>
    /// <b>This is the server's only real clock.</b> Everything else this process does is a reply
    /// to an inbound datagram, which means anything that has to happen on a wall clock —
    /// a match phase advancing, gas ticking — could previously only happen while somebody was
    /// still sending packets. See <c>ZoneMatch.OnSweep</c>, which is what this exists for.
    /// </para>
    /// <para>
    /// A hook rather than a timer of its own, deliberately: a <c>Timer</c> callback would run on a
    /// thread pool thread with no claim on <see cref="_gate"/>, and every piece of zone state it
    /// touched — the player registry, the session table, the output streams — is documented as
    /// single-threaded ON THE STRENGTH OF THAT GATE. Running here costs nothing and keeps that
    /// invariant true.
    /// </para>
    /// <para>
    /// It runs before the walk so that anything it queues is flushed by the SAME sweep rather than
    /// waiting 250 ms for the next one.
    /// </para>
    /// </summary>
    public Action? OnSweep { get; set; }

    private readonly Dictionary<IPEndPoint, SoeSession> _sessions = [];

    /// <summary>
    /// Scratch snapshot for <see cref="SweepResendsAsync"/>, reused rather than reallocated. The
    /// sweep runs four times a second forever, and <c>_sessions.Values.ToArray()</c> handed the
    /// collector a fresh array on every one of them — with 50 sessions that is 200 arrays a second
    /// whose only purpose is to be walked once. Only ever touched under <see cref="_gate"/>.
    /// </summary>
    private readonly List<SoeSession> _sweepBuffer = [];

    /// <summary>
    /// Sessions that had packets queued for them while handling SOMEBODY ELSE'S datagram, and that
    /// must therefore be drained before this datagram's handling ends. See
    /// <see cref="RequestFlush"/> — this list is the whole of the eager-flush fix.
    ///
    /// <para>
    /// Only ever touched under <see cref="_gate"/>, like everything else here: the only writer is
    /// <see cref="RequestFlush"/>, which is called from the zone's fan-out, which runs on the
    /// receive path inside the gate.
    /// </para>
    /// </summary>
    private readonly List<SoeSession> _eagerFlush = [];

    /// <summary>
    /// <b>Drain this session at the end of the datagram currently being handled, even though the
    /// datagram did not come from it.</b>
    ///
    /// <para>
    /// <b>The latency this exists to remove.</b> <c>Output.Send</c> only enqueues — it has no socket
    /// and cannot transmit (<c>SoeSession</c> holds no socket reference). Before this hook, the only
    /// four things that ever called <see cref="FlushAsync"/> were an inbound Data/DataFragment, a
    /// standalone Ack/OutOfOrder, an Ack/OutOfOrder sub-packet, and the 250 ms sweep — and the first
    /// three all flush <b>the session the datagram came from</b>. A movement packet fanned out to a
    /// viewer therefore sat in that viewer's queue until the viewer itself happened to speak, or up
    /// to a full sweep period. For a viewer standing still and watching someone else move, that is
    /// <b>0-250 ms of pure server-side hold, ~125 ms on average</b>, and it arrives in 250 ms clumps
    /// rather than as a stream — which is both the lag and the burstiness a remote player shows.
    /// </para>
    /// <para>
    /// <b>The reference does not wait, and this is the shape of its not-waiting.</b>
    /// <c>soeoutputstream.ts:112-119</c> ends <c>writeReliable</c> with
    /// <c>queueMicrotask(() =&gt; this.emit(SOEOutputChannels.Reliable))</c>, and
    /// <c>soeserver.ts:295-298</c> turns that emit into <c>sendingProcess(client)</c> <b>for the
    /// target client</b> — i.e. an enqueue for anybody schedules that body's drain at the end of the
    /// current synchronous stack. This list plus the drain in <see cref="HandleDatagramAsync"/> is
    /// that microtask, spelled in C#: deferred to the end of the datagram rather than run inline, so
    /// a burst of four spawn packets to one viewer still costs exactly one flush.
    /// </para>
    /// <para>
    /// <b>Solo is untouched.</b> The zone's fan-out cannot run with one session in the registry
    /// (ZoneVisibility's neutrality gate), so nothing ever calls this and the list stays empty —
    /// the single-client wire is byte-for-byte what it was.
    /// </para>
    /// <para>
    /// The 250 ms sweep flush is deliberately KEPT as the safety net. It is what covers anything
    /// queued outside a datagram's handling — <see cref="OnSweep"/>'s match tick, above all — and
    /// removing it would trade this bug for a slower version of the same one.
    /// </para>
    /// </summary>
    public void RequestFlush(SoeSession session)
    {
        // Linear, and that is the right structure here: the list holds the viewers touched by ONE
        // datagram, which is a handful even at 150 players, and it is cleared at the end of every
        // one. A HashSet would allocate more than it saved.
        if (!_eagerFlush.Contains(session))
        {
            _eagerFlush.Add(session);
        }
    }

    /// <summary>
    /// Serialises the receive path against the resend sweep. Until the sweep existed this class
    /// was single threaded and <see cref="_sessions"/> and the per-session streams needed no
    /// protection; the sweep is the first thing to touch them concurrently. Held for the whole of
    /// a datagram's handling so a session cannot be mutated halfway through one.
    /// </summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        DisableConnectionReset(socket);

        // See SendBufferBytes / ReceiveBufferBytes. Set before the bind so they are in force for
        // the first datagram. Under the SAME switch as the synchronous send: the two are one
        // change — "stop the gate parking on I/O, and give the kernel room to hold what arrives
        // while it is held" — and flipping the switch has to restore round 18 completely.
        if (ScaleTransport)
        {
            socket.SendBufferSize = SendBufferBytes;
            socket.ReceiveBufferSize = ReceiveBufferBytes;
        }

        socket.Bind(new IPEndPoint(IPAddress.Any, port));

        Console.WriteLine($"{Tag}listening on UDP {port}");

        byte[] buffer = new byte[ReceiveBufferLength];
        var anyRemote = new IPEndPoint(IPAddress.Any, 0);

        // Retransmission by wall clock, alongside the receive loop. Without this the only thing
        // that can trigger a resend is an inbound packet naming a hole — which a client cannot do
        // for a loss at the END of a burst, because it never received anything past it to report.
        Task sweep = SweepResendsAsync(socket, cancellationToken);

        while (!cancellationToken.IsCancellationRequested)
        {
            SocketReceiveFromResult received;
            try
            {
                received = await socket.ReceiveFromAsync(
                    buffer, SocketFlags.None, anyRemote, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException ex)
            {
                Console.WriteLine($"{Tag}receive failed: {ex.SocketErrorCode}");
                continue;
            }

            var remote = (IPEndPoint)received.RemoteEndPoint;

            await _gate.WaitAsync(CancellationToken.None);
            try
            {
                await HandleDatagramAsync(
                    socket, remote, buffer.AsMemory(0, received.ReceivedBytes), cancellationToken);
            }
            catch (SoeFormatException ex)
            {
                Console.WriteLine($"{Tag}{remote} -> malformed: {ex.Message}");
            }
            finally
            {
                _gate.Release();
            }
        }

        await sweep;

        Console.WriteLine("{Tag}stopped");
    }

    /// <summary>
    /// Every <see cref="ResendSweepIntervalMs"/>, asks each session's output stream for anything
    /// that has gone unacknowledged too long and flushes the result. Mirrors the reference's
    /// <c>getResends</c> loop; see <c>ReliableOutputStream.CollectTimedOutResends</c> for why a
    /// gap-report-driven resend cannot stand in for it.
    /// </summary>
    private async Task SweepResendsAsync(Socket socket, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(ResendSweepIntervalMs, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            await _gate.WaitAsync(CancellationToken.None);
            try
            {
                // The application's wall-clock tick, before the walk so that whatever it queues
                // goes out on THIS sweep. See OnSweep.
                OnSweep?.Invoke();

                // Snapshot: flushing can retire a session, and the dictionary must not be mutated
                // underneath the walk — the reaper below mutates it too. Into a reused list rather
                // than a fresh array; see _sweepBuffer.
                _sweepBuffer.Clear();
                _sweepBuffer.AddRange(_sessions.Values);

                long now = Environment.TickCount64;

                foreach (SoeSession session in _sweepBuffer)
                {
                    long idle = now - session.LastInboundAt;
                    if (idle > IdleTimeoutMs)
                    {
                        // Reaped BEFORE the resend check, so a dead session's backlog is never
                        // swept again — and never flushed at an endpoint that is gone.
                        Retire(session.Remote, $"idle {idle / 1000}s");
                        continue;
                    }

                    // Collect first, then flush UNCONDITIONALLY. The flush used to be gated on
                    // there being resends, which was right when the output queue could only be
                    // filled by the handler replying to that same client. It cannot be any more:
                    // the match tick above and the visibility path both enqueue packets for
                    // clients that said nothing, and gating the flush would leave those sitting in
                    // the queue until the target happened to speak. An empty queue makes this a
                    // single failed TryDequeue and no datagrams — which is exactly what a solo
                    // session sees, so nothing about the single-client wire changes.
                    _ = session.Output.CollectTimedOutResends();

                    // Delivery health, at most once a second and only while there is a backlog.
                    // See ReliableOutputStream.TryFormatThroughput — this is the line a click-test
                    // log is read for when the loading screen does not drop.
                    if (session.Output.TryFormatThroughput(now, out string throughput))
                    {
                        Console.WriteLine(throughput);
                    }

                    await FlushAsync(socket, session, CancellationToken.None);
                }

                _sweepBuffer.Clear();

                // ROUND 29 (r29-scale): the two numbers a load run is judged by, once every ten
                // seconds, at EVERY log level — the per-retransmit line is rate-limited now, so
                // counting lines is no longer counting retransmits. One line per ten seconds is
                // free; a load harness reads the last one.
                if (now - _lastTotalsAt >= TransportTotalsIntervalMs)
                {
                    _lastTotalsAt = now;
                    Console.WriteLine(
                        $"{Tag}[SCALE] transport totals: "
                            + $"{ReliableOutputStream.TimerRetransmitsAllSessions} timer retransmit(s), "
                            + $"{ReliableOutputStream.DatagramsReleasedAllSessions} datagram(s) released, "
                            + $"{_sessions.Count} live session(s)");
                }
            }
            catch (SocketException ex)
            {
                Console.WriteLine($"{Tag}resend sweep failed: {ex.SocketErrorCode}");
            }
            catch (Exception ex)
            {
                // ROUND 28: an application-tick exception (OnSweep runs the match/gas clock) used
                // to escape this loop and silently END the sweep for the whole process — no match
                // tick, no gas, no flush to idle clients (retail-endgame report §7). The server
                // clock must survive any single bad tick; log it loudly and keep sweeping.
                Console.WriteLine($"{Tag}⚠ SWEEP TICK THREW — the sweep keeps running, but fix this: {ex}");
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    private async Task HandleDatagramAsync(
        Socket socket,
        IPEndPoint remote,
        ReadOnlyMemory<byte> datagram,
        CancellationToken cancellationToken)
    {
        if (datagram.Length < sizeof(ushort))
        {
            throw new SoeFormatException($"Datagram of {datagram.Length} byte(s) has no opcode.");
        }

        var opcode = (SoeOpcode)BinaryPrimitives.ReadUInt16BigEndian(datagram.Span);

        // Liveness, for every opcode including Ping — see SoeSession.LastInboundAt and
        // IdleTimeoutMs. One dictionary probe per datagram; the handlers below do their own
        // lookups because most of them need the session for other reasons anyway.
        if (_sessions.TryGetValue(remote, out SoeSession? inbound))
        {
            inbound.Touch();
        }

        switch (opcode)
        {
            case SoeOpcode.SessionRequest:
                await HandleSessionRequestAsync(socket, remote, datagram, cancellationToken);
                break;

            case SoeOpcode.Data:
            case SoeOpcode.DataFragment:
                await HandleReliableDataAsync(
                    socket, remote, datagram, opcode == SoeOpcode.DataFragment, false, cancellationToken);
                break;

            case SoeOpcode.MultiPacket:
                await HandleMultiPacketAsync(socket, remote, datagram, cancellationToken);
                break;

            case SoeOpcode.Ack:
            case SoeOpcode.OutOfOrder:
            {
                // An OutOfOrder here means the client has spotted a hole in OUR sequence
                // numbering; an Ack both evicts from the send cache and opens the send window.
                // (An older comment here said outbound reliability was not built yet. It is, and
                // three loading-screen hangs came out of the parts of it that were wrong.)
                var header = ReliableDataPacket.Parse(datagram.Span, ParametersFor(remote), false);

                // Per ack, and the client acks constantly — see Log.
                if (Log.IsDebug)
                {
                    Console.WriteLine($"{Tag}{remote} -> {opcode} sequence={header.Sequence}");
                }

                if (_sessions.TryGetValue(remote, out SoeSession? acked))
                {
                    if (opcode == SoeOpcode.Ack)
                    {
                        acked.Output.OnAck(header.Sequence);
                        LoginServer.Zone.ZoneSwapTrace.TransportProgress(acked);
                    }
                    else
                    {
                        acked.Output.OnOutOfOrder(header.Sequence);
                    }

                    // ⚠️ Both branches, and an Ack especially. Sending is now windowed and
                    // ack-clocked (ReliableOutputStream.MaxOutstanding): an ack is what OPENS the
                    // window, so it is the event that most needs to be followed by a drain. While
                    // this only flushed on OutOfOrder a big burst would release its first 300
                    // datagrams and then sit there forever, because nothing else was going to ask
                    // the stream for more.
                    await FlushAsync(socket, acked, cancellationToken);
                }

                break;
            }

            case SoeOpcode.Ping:
                Console.WriteLine($"{Tag}{remote} -> Ping");
                break;

            case SoeOpcode.Disconnect:
                Console.WriteLine($"{Tag}{remote} -> Disconnect, dropping session");
                _sessions.Remove(remote);

                // The zone's own per-endpoint state has to go with it — see SessionRetired. Logged
                // by the line above rather than by Retire, so this message stays exactly what it
                // has always been.
                SessionRetired?.Invoke(remote);
                break;

            default:
                Console.WriteLine(
                    $"{Tag}{remote} -> unhandled {opcode} (0x{(ushort)opcode:x4}), "
                        + $"{datagram.Length} bytes");
                break;
        }

        // THE EAGER FLUSH. Anything the handling above queued for a client OTHER than the sender
        // goes out now, on this datagram, instead of waiting for that client to speak or for the
        // 250 ms sweep. See RequestFlush for the latency this removes and for the reference's
        // queueMicrotask that it mirrors.
        //
        // At the very end, so a fan-out that touched a viewer several times (a four-packet spawn
        // burst, or a spawn AND a movement forward in the same datagram) costs ONE flush.
        if (_eagerFlush.Count > 0)
        {
            try
            {
                foreach (SoeSession session in _eagerFlush)
                {
                    // A session can be retired part-way through handling — a reconnect claiming the
                    // same character does exactly that. Flushing at an endpoint that is gone would
                    // put datagrams on the wire for a session the client has already abandoned.
                    if (_sessions.TryGetValue(session.Remote, out SoeSession? live)
                        && ReferenceEquals(live, session))
                    {
                        await FlushAsync(socket, session, cancellationToken);
                    }
                }
            }
            finally
            {
                // In a finally because the list is per-datagram state: leaving a stale entry in it
                // would flush the wrong session on the next datagram, forever.
                _eagerFlush.Clear();
            }
        }
    }

    /// <summary>Drops a session and everything hanging off it. One line at normal level — a
    /// session ending is exactly the kind of event worth one line.</summary>
    private void Retire(IPEndPoint remote, string reason)
    {
        _sessions.Remove(remote);
        SessionRetired?.Invoke(remote);

        Console.WriteLine(
            $"{Tag}{remote} {reason} with no inbound packet, session reaped "
                + $"({_sessions.Count} live)");
    }

    private SessionParameters ParametersFor(IPEndPoint remote) =>
        _sessions.TryGetValue(remote, out SoeSession? session)
            ? session.Parameters
            : SessionParameters.Default;

    /// <summary>A MultiPacket carries length-prefixed core sub-packets, each handled as if it
    /// had arrived on its own — minus the compression byte and CRC trailer.</summary>
    private async Task HandleMultiPacketAsync(
        Socket socket,
        IPEndPoint remote,
        ReadOnlyMemory<byte> datagram,
        CancellationToken cancellationToken)
    {
        SessionParameters parameters = ParametersFor(remote);

        int offset = sizeof(ushort);
        if (parameters.Compression != 0)
        {
            offset++;
        }

        int end = datagram.Length - parameters.CrcLength;

        while (offset < end)
        {
            int chunkLength = SoeVariableLength.Read(datagram.Span[..end], ref offset);

            if (chunkLength < 0 || chunkLength > end - offset)
            {
                throw new SoeFormatException(
                    $"MultiPacket chunk length {chunkLength} at offset {offset} exceeds "
                        + $"the {end - offset} byte(s) remaining.");
            }

            ReadOnlyMemory<byte> chunk = datagram.Slice(offset, chunkLength);
            offset += chunkLength;

            if (chunk.Length < sizeof(ushort))
            {
                throw new SoeFormatException("MultiPacket chunk has no opcode.");
            }

            var chunkOpcode = (SoeOpcode)BinaryPrimitives.ReadUInt16BigEndian(chunk.Span);
            if (chunkOpcode is SoeOpcode.Data or SoeOpcode.DataFragment)
            {
                await HandleReliableDataAsync(
                    socket, remote, chunk, chunkOpcode == SoeOpcode.DataFragment, true, cancellationToken);
            }
            else if (chunkOpcode is SoeOpcode.Ack or SoeOpcode.OutOfOrder
                && _sessions.TryGetValue(remote, out SoeSession? session))
            {
                // The client sends most of its acks bundled inside a MultiPacket, not as
                // standalone datagrams. Dropping them here leaves the send cache never
                // evicting and previousAck pinned at -1, so any OutOfOrder recovery would
                // replay the whole session from sequence 0.
                var header = ReliableDataPacket.Parse(chunk.Span, session.Parameters, true);

                // Per ack, and this is where MOST of them arrive — see Log.
                if (Log.IsDebug)
                {
                    Console.WriteLine($"{Tag}{remote} ->   sub-packet {chunkOpcode} sequence={header.Sequence}");
                }

                if (chunkOpcode == SoeOpcode.Ack)
                {
                    session.Output.OnAck(header.Sequence);
                }
                else
                {
                    session.Output.OnOutOfOrder(header.Sequence);
                }

                // Both branches — see the matching note on the standalone Ack/OutOfOrder case.
                // The client bundles most of its acks in here, so this is in practice the MAIN
                // clock driving a windowed burst forward.
                await FlushAsync(socket, session, cancellationToken);
            }
            else
            {
                Console.WriteLine($"{Tag}{remote} ->   sub-packet {chunkOpcode} ignored");
            }
        }
    }

    private async Task HandleReliableDataAsync(
        Socket socket,
        IPEndPoint remote,
        ReadOnlyMemory<byte> datagram,
        bool isFragment,
        bool isSubPacket,
        CancellationToken cancellationToken)
    {
        if (!_sessions.TryGetValue(remote, out SoeSession? session))
        {
            Console.WriteLine($"{Tag}{remote} -> reliable data with no session, ignored");
            return;
        }

        int? ack;
        {
            var header = ReliableDataPacket.Parse(datagram.Span, session.Parameters, isSubPacket);
            ReadOnlySpan<byte> payload = ReliableDataPacket.PayloadOf(
                datagram.Span, header.PayloadOffset, session.Parameters, isSubPacket);

            // Per inbound datagram — see Log.
            if (Log.IsDebug)
            {
                Console.WriteLine(
                    $"{Tag}{remote} -> {(isFragment ? "DataFragment" : "Data")} "
                        + $"sequence={header.Sequence} payload={payload.Length}");
            }

            ack = session.Input.Receive(payload, header.Sequence, isFragment);
        }

        if (ack is not { } sequence)
        {
            return;
        }

        byte[] outgoing = new byte[AckPacket.Length];
        int length = new AckPacket((ushort)sequence).WriteTo(outgoing);

        await SendAsync(socket, outgoing.AsMemory(0, length), remote, cancellationToken);

        // One per inbound reliable datagram — see Log.
        if (Log.IsDebug)
        {
            Console.WriteLine($"{Tag}{remote} <- Ack sequence={sequence}");
        }

        await FlushAsync(socket, session, cancellationToken);
    }

    /// <summary>
    /// ⚠️ <b>OFF-SWITCH (law 10) — THE 150-PLAYER TRANSPORT CLIFF.</b> Covers BOTH halves of one
    /// change: the send policy below and the socket buffer sizes
    /// (<see cref="SendBufferBytes"/>, <see cref="ReceiveBufferBytes"/>). True sends every outbound datagram
    /// with the SYNCHRONOUS <c>Socket.SendTo</c> and falls back to the awaited
    /// <c>SendToAsync</c> only if the kernel says it would block. False restores round 18's
    /// unconditional <c>await socket.SendToAsync(...)</c>.
    ///
    /// <para>
    /// <b>This is byte-neutral by construction</b> and that is the whole reason it is allowed to
    /// touch <c>Soe\</c>: same socket, same datagrams, same bytes, same order, same endpoint. The
    /// only thing that changes is whether the calling thread parks on an I/O completion between
    /// one datagram and the next.
    /// </para>
    /// <para>
    /// <b>What it fixes, measured.</b> Every inbound datagram is handled under
    /// <see cref="_gate"/>, and the handling includes flushing the whole reply — for a joining
    /// client that is the ~1.5 MB login/world burst, about 2,960 datagrams. With an awaited send
    /// per datagram, each one is an IOCP round trip of roughly a millisecond and <b>the gate is
    /// held for all of them</b>, so joins serialise across the entire server: N=50 bots took
    /// <b>245 s</b> for the last one to reach ClientIsReady while the server process burned
    /// <b>1.4 CPU-seconds</b> — a server that was 99.4% idle and still could not let people in.
    /// UDP has no send-side flow control worth waiting for; a <c>SendTo</c> is a copy into the
    /// kernel's socket buffer and returns.
    /// </para>
    /// <para>
    /// <b>The fallback is not decoration.</b> A UDP socket CAN refuse a send when its buffer is
    /// full — a 150-player fan-out is exactly the workload that fills one — and
    /// <c>SocketError.WouldBlock</c> is how it says so. Falling through to the awaited path there
    /// keeps the datagram (dropping it would be an invented packet loss the reliable layer would
    /// then have to repair). <see cref="SendBufferBytes"/> makes that path rare.
    /// </para>
    /// </summary>
    internal const bool ScaleTransport = true;

    /// <summary>
    /// ⚠️ <b>Socket RECEIVE buffer, and the second half of the 150-player cliff.</b>
    ///
    /// <para>
    /// The default is ~64 KB, about a thousand datagrams. At 50 mutually-visible players the
    /// server receives roughly <b>25,000 acks a second</b> (each of 50 clients acknowledges each
    /// of ~490 forwarded movement datagrams a second), so 64 KB is <b>forty milliseconds</b> of
    /// inbound. The receive loop cannot drain during a datagram's handling — it is one loop, and
    /// the handling holds <see cref="_gate"/> — so any 40 ms of work anywhere (a joining player's
    /// 1.5 MB burst, a resend sweep, a GC pause) silently drops every ack behind it.
    /// </para>
    /// <para>
    /// <b>And dropped acks are not a small loss, they are a feedback loop.</b> An ack that never
    /// arrives makes the resend timer fire; the resend enlarges the next sweep; the longer sweep
    /// blocks the receive loop for longer; more acks are dropped. The N=50 run that exposed this
    /// sent <b>179,944 timer retransmits — 42.7% of every datagram on the wire — while the server
    /// process used 0.23 CPU-seconds</b>. Nothing was overloaded except a buffer.
    /// </para>
    /// <para>
    /// 8 MB is ~5 seconds of that inbound rate at 150 players and costs nothing when unused (the
    /// kernel commits on demand). No byte on the wire changes: this only decides whether the
    /// kernel keeps a datagram that already arrived.
    /// </para>
    /// </summary>
    private const int ReceiveBufferBytes = 8 * 1024 * 1024;

    /// <summary>
    /// Socket send buffer. The default is ~64 KB, which at 150 players is about 1,300 forwarded
    /// movement datagrams — under a tenth of a second of fan-out — and every overflow past it is a
    /// <c>WouldBlock</c> that parks the gate on an I/O completion. 8 MB matches what the bot
    /// client already asks for on its receive side.
    /// </summary>
    private const int SendBufferBytes = 8 * 1024 * 1024;

    /// <summary>
    /// One outbound datagram. See <see cref="ScaleTransport"/> — this is the ONE place the send
    /// policy lives, so the ack path, the flush path and the session-reply path cannot drift.
    /// </summary>
    private static async ValueTask SendAsync(
        Socket socket,
        ReadOnlyMemory<byte> datagram,
        IPEndPoint remote,
        CancellationToken cancellationToken)
    {
        if (ScaleTransport)
        {
            try
            {
                socket.SendTo(datagram.Span, SocketFlags.None, remote);
                return;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.WouldBlock)
            {
                // Buffer full. Fall through and wait for room rather than lose the datagram.
            }
        }

        await socket.SendToAsync(datagram, SocketFlags.None, remote, cancellationToken);
    }

    /// <summary>Drains whatever the application queued while handling the inbound packet.</summary>
    private async Task FlushAsync(
        Socket socket, SoeSession session, CancellationToken cancellationToken)
    {
        int sent = 0;

        // Opens this flush's release budget — see ReliableOutputStream.PacedRelease.
        session.Output.BeginFlush();

        while (session.Output.TryDequeue(out byte[] datagram))
        {
            await SendAsync(socket, datagram, session.Remote, cancellationToken);
            sent++;
        }

        LoginServer.Zone.ZoneSwapTrace.TransportProgress(session);

        // Deliberately NOT debug-only, even though it is on the flush path: "<- 300 reliable
        // datagram(s)" is one of the strings a click test is judged by, and it is per FLUSH — one
        // line for up to three hundred datagrams — not per datagram. Guarded rather than passed to
        // Log.Normal so that at `quiet` the interpolation is never even built.
        //
        // ROUND 29 (r29-scale): rate-limited, not demoted. At one player this prints exactly what
        // it always printed — a single client produces ~20 flushes a second, far under the budget
        // below — so every click-test grep is unaffected. At 150 players it is 150× that, every
        // line a synchronous console write under _gate, and the budget caps it. See
        // ReliableOutputStream.QuietTransportLogs for the switch and the measured cost.
        if (sent > 0 && Log.IsNormal && AllowFlushLogLine())
        {
            Console.WriteLine($"{Tag}{session.Remote} <- {sent} reliable datagram(s)");
        }
    }

    /// <summary>Lines per second the per-flush traffic line may spend. A single client uses ~20.
    /// </summary>
    private const int FlushLogLinesPerSecond = 64;

    private long _flushLogSecond;

    private int _flushLogSpent;

    private long _flushLogSuppressed;

    /// <summary>The <see cref="FlushLogLinesPerSecond"/> budget. Returns false once the second's
    /// allowance is gone, and prints one summary line at the top of the next second so the log
    /// still says how much it did not print.</summary>
    private bool AllowFlushLogLine()
    {
        if (!ReliableOutputStream.QuietTransportLogs || Log.IsDebug)
        {
            return true;
        }

        long second = Environment.TickCount64 / 1000;

        if (second != _flushLogSecond)
        {
            _flushLogSecond = second;
            _flushLogSpent = 0;

            if (_flushLogSuppressed > 0)
            {
                Console.WriteLine(
                    $"{Tag}(+{_flushLogSuppressed} more reliable-datagram flush line(s) not printed "
                        + $"— over {FlushLogLinesPerSecond}/s; H1Z1_LOG=debug for all of them)");
                _flushLogSuppressed = 0;
            }
        }

        if (_flushLogSpent < FlushLogLinesPerSecond)
        {
            _flushLogSpent++;
            return true;
        }

        _flushLogSuppressed++;
        return false;
    }

    private async Task HandleSessionRequestAsync(
        Socket socket,
        IPEndPoint remote,
        ReadOnlyMemory<byte> datagram,
        CancellationToken cancellationToken)
    {
        // Parsing is synchronous and scoped: SoeReader is a ref struct and cannot cross an await.
        SessionRequest request;
        {
            var reader = new SoeReader(datagram.Span);
            _ = reader.ReadUInt16();
            request = SessionRequest.Parse(ref reader);
        }

        Console.WriteLine(
            $"{Tag}{remote} -> SessionRequest sessionId=0x{request.SessionId:x8} "
                + $"crcLength={request.CrcLength} udpLength={request.UdpLength} "
                + $"protocol=\"{request.ProtocolName}\"");

        // A retransmitted request from a live session must not reset it — that would throw away
        // stream state mid-handshake. A *different* session id from the same endpoint is a
        // genuinely new connection (client restart reusing the source port), so replace it.
        if (_sessions.TryGetValue(remote, out SoeSession? existing)
            && existing.SessionId == request.SessionId)
        {
            Console.WriteLine($"{Tag}{remote}    retransmit, session kept");
        }
        else
        {
            var session = new SoeSession(
                remote,
                request.SessionId,
                request.ProtocolName,
                SessionParameters.Default,
                useEncryption(request.ProtocolName))
            {
                Handler = (s, packet) =>
                {
                    int before = s.Output.DiagnosticLastQueued;
                    foreach (byte[] reply in dispatch(s, packet))
                    {
                        s.Output.Send(reply);
                    }
                    LoginServer.Zone.ZoneSwapTrace.Queued(s, before);
                },
            };

            // Names this stream in [soe] log lines. See ReliableOutputStream.Label — the G9
            // forensic could not tell a login session's leftover retransmits from a zone session
            // in trouble, and the two want opposite reactions.
            session.Output.Label = $"{label} {remote}";

            _sessions[remote] = session;

            Console.WriteLine(
                $"{Tag}{remote}    session opened (encryption={_sessions[remote].UseEncryption})");
        }

        SessionParameters parameters = _sessions[remote].Parameters;

        byte[] outgoing = new byte[SessionReply.Length];
        int length = new SessionReply(request.SessionId, parameters).WriteTo(outgoing);

        await SendAsync(socket, outgoing.AsMemory(0, length), remote, cancellationToken);

        Console.WriteLine(
            $"{Tag}{remote} <- SessionReply sessionId=0x{request.SessionId:x8} "
                + $"crcSeed={parameters.CrcSeed} crcLength={parameters.CrcLength} "
                + $"compression={parameters.Compression} udpLength={parameters.UdpLength} "
                + $"protocolVersion={parameters.ProtocolVersion}");
    }

    /// <summary>
    /// Stops Windows turning an ICMP port-unreachable from a previous peer into a
    /// ConnectionReset on the *next* receive, which would otherwise kill the loop.
    /// </summary>
    private static void DisableConnectionReset(Socket socket)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        const int SioUdpConnReset = -1744830452; // 0x9800000C
        socket.IOControl(SioUdpConnReset, [0, 0, 0, 0], null);
    }
}
