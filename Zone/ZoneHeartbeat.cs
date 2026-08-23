using System.Buffers.Binary;
using System.Diagnostics;
using LoginServer.Soe;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// The two packets the client sends continuously and expects echoed. Neither produces anything
/// visible, which is exactly why they are easy to miss: the client sent KeepAlive 32 times and
/// Synchronization 7 times in a single session before either was answered.
///
/// <para>
/// <b>Synchronization is not a keep-alive.</b> It is the only thing that tells the client what
/// time it is, and every animated remote player in the world depends on the answer. See
/// <see cref="ServerClockMs"/> for the whole chain and <see cref="SelfCheck"/> for the arithmetic
/// run at every boot.
/// </para>
/// </summary>
internal static class ZoneHeartbeat
{
    /// <summary>
    /// <b>THE SERVER CLOCK — the one time domain every position update in this server, and every
    /// position update every client sends, is stamped in.</b> Milliseconds since this MACHINE
    /// booted (<see cref="Environment.TickCount64"/>).
    ///
    /// <para>
    /// <b>What the client does with it</b> (client build 1087, decompiled 2026-08-16;
    /// artifacts <c>out/sync_0x8d_handler_20260816.c</c> and <c>out/sync_0x8d_bias_20260816.c</c>).
    /// The 0x8d reply lands in <c>FUN_14040cdc0</c> → <c>FUN_14049aae0</c>, which does:
    /// </para>
    /// <code>
    ///   ping  = 0.5f * (qpcMsNow - reply.field1)        // DAT_1425b4740 = 0.5f — RTT IS halved
    ///   ping  = trimmed mean of the last <![CDATA[<=]]> 10 samples about their median
    ///   gameObject[0x3b9dc] = (int)ping - (int)qpcMsNow + (int)reply.serverTime   // THE BIAS
    /// </code>
    /// <para>
    /// where <c>qpcMs</c> is <c>QueryPerformanceCounter</c> scaled to milliseconds since the
    /// CLIENT's boot (<c>FUN_140333070</c>), and <c>reply.serverTime</c> is the FOURTH field of
    /// this packet — the first one this server fills in. The client's clock is then
    /// </para>
    /// <code>
    ///   clientClock() = qpcMs + gameObject[0x3b9dc]     // FUN_1403f8fc0
    ///                 ≈ serverTime + ping + elapsed     // i.e. an estimate of OUR clock
    /// </code>
    /// <para>
    /// <b>So the epoch this server picks becomes the client's epoch.</b> Any monotonic
    /// millisecond clock is a legal answer — the bias absorbs the offset — but every party that
    /// stamps a <c>sequenceTime</c> has to agree on WHICH one, because the client turns those
    /// stamps into a latency:
    /// </para>
    /// <code>
    ///   entity[0xa44] = clientClock() - packet.sequenceTime      // FUN_140419810
    ///   interpDelay   = clamp(entity[0xa44] * 0.001, ~0.15, 1.0) // FUN_14053dbc0
    ///   renderStamp   = clientClock() - interpDelay * 1000       // fed to the motion-history
    ///                                                           // sampler, vtable+0x178; the
    ///                                                           // DRAW call at vtable+0x180
    ///                                                           // only happens if it hits
    /// </code>
    /// <para>
    /// <b>The defect this constant fixes (round 5).</b> This reply used to answer with
    /// <see cref="Uptime"/> — milliseconds since the SERVER PROCESS started, ~60,000 on a fresh
    /// boot — while <c>ZoneVisibility</c>'s spawn snapshot, <c>ZoneMannequin</c> and the load bots
    /// all stamped <c>sequenceTime</c> with <see cref="Environment.TickCount64"/>, ~240,000,000 on
    /// a machine up three days. Two clocks, ~240 million milliseconds apart, in one server. The
    /// client dutifully biased itself to the first one and then measured every arriving position
    /// update against the second, so <c>entity[0xa44]</c> came out around <c>-240,708,600</c> and
    /// the render timestamp landed 240 million ms away from any stored motion sample. The
    /// entities were alive, dressed and placed — the client just never asked to draw them at a
    /// time they existed at. <see cref="SelfCheck"/> replays exactly that.
    /// </para>
    /// <para>
    /// <b>Why not echo the client's own clock back.</b> It would give the same unity for one
    /// client and break the moment there are two, which is the entire point of the feature: each
    /// machine would be biased into its OWN boot domain, and a <c>sequenceTime</c> stamped by
    /// player A would mean nothing to player B's clock. The domain has to be a SINGLE
    /// server-side clock. That is also what the reference does — h1emu answers with
    /// <c>Date.now() - startTime</c> and stamps its own NPC <c>sequenceTime</c> from the same
    /// call, so its two ends agree; ours did not.
    /// </para>
    /// <para>
    /// <b>Known limit.</b> The load bots (<c>the development load-test client</c>) stamp
    /// <c>Environment.TickCount64</c> directly instead of biasing themselves off this reply the
    /// way a real client does, so they only share this domain while they run on the SERVER's
    /// host. That is true of every bot run to date. A bot on another machine needs the client's
    /// bias formula above, not a change here.
    /// </para>
    /// </summary>
    public static long ServerClockMs => Environment.TickCount64;

    /// <summary>
    /// Milliseconds since this PROCESS started. <b>Not</b> the clock on the wire — see
    /// <see cref="ServerClockMs"/> for why that distinction cost a click test. Kept because it is
    /// the counter-example <see cref="SelfCheck"/> prints: it is the number this reply used to
    /// carry, and printing the bias it would produce today is the cheapest possible guard against
    /// somebody restoring it.
    /// </summary>
    private static readonly Stopwatch Uptime = Stopwatch.StartNew();

    /// <summary>
    /// Synchronization (0x8d). The client sends its three timestamps and we fill in the three
    /// server ones, echoing the client's back untouched — the first of them is the send stamp the
    /// client subtracts from its own clock to get the round trip (<c>reply.field1</c> in
    /// <see cref="ServerClockMs"/>'s formula), so rewriting it would corrupt the ping estimate
    /// this reply exists to feed.
    /// </summary>
    public static byte[] Synchronization(ReadOnlySpan<byte> inbound)
    {
        byte[] reply = Build(inbound);

        if (reply.Length != 0)
        {
            Report(inbound, BinaryPrimitives.ReadUInt64LittleEndian(reply.AsSpan(ServerTimeOffset)));
        }

        return reply;
    }

    /// <summary>Byte offset of <c>serverTime</c> — the opcode plus the three echoed client
    /// fields.</summary>
    private const int ServerTimeOffset = 1 + (3 * sizeof(ulong));

    /// <summary>The reply itself, with no logging, so <see cref="SelfCheck"/> can exercise the
    /// real writer at boot without its synthetic request looking like a real client's.</summary>
    private static byte[] Build(ReadOnlySpan<byte> inbound)
    {
        const int ClientFieldBytes = 3 * sizeof(ulong);   // client_hours_ms, _ms2, client_time

        // A short packet means the schema and the client disagree about this layout; echoing a
        // truncated one back would be worse than not answering.
        if (inbound.Length < 1 + ClientFieldBytes)
        {
            return [];
        }

        var w = new PacketWriter(64);
        w.WriteUInt8((byte)ZoneOpcode.Synchronization);

        foreach (byte b in inbound.Slice(1, ClientFieldBytes))
        {
            w.WriteUInt8(b);                             // client_hours_ms, _ms2, client_time
        }

        // Six u64s on the wire, unchanged — 1080 and 1087 declare the identical schema and this
        // round changed VALUES only. serverTime is the field the bias is built from; serverTime2
        // and time3 feed two secondary offsets at gameObject+0x3b9b0+0x30/+0x38, and the
        // reference sends the same full/full/truncated trio.
        ulong now = (ulong)ServerClockMs;
        w.WriteUInt64(now);                              // server_time
        w.WriteUInt64(now);                              // server_time_2
        w.WriteUInt64(now & 0xffffffffUL);               // unk_time

        return w.ToArray();
    }

    /// <summary>How many exchanges still print at <see cref="Log.IsNormal"/>. The client sends
    /// 0x8d every few seconds for the whole session and there is nothing to learn from the
    /// hundredth one; the interesting ones are the first, which is where the client's clock is
    /// SET.</summary>
    private static int _reportsLeft = 3;

    /// <summary>
    /// The server half of the click-test fingerprint for this round: what the client said the time
    /// was, what we answered, and the bias the client will therefore install.
    ///
    /// <para>
    /// The client has a matching report of its own — <c>FUN_14049aae0</c> writes "Full Server
    /// Time", "Sync Packet Estimated Ping" and "Old Server Time Offset ... New Server Time Offset"
    /// to a <c>Synchronization.log</c> — but the lines are behind a flag that is off in a normal
    /// session, so this is the side that can actually be read after a click test.
    /// </para>
    /// </summary>
    private static void Report(ReadOnlySpan<byte> inbound, ulong serverTime)
    {
        bool first = _reportsLeft > 0;

        if (!first && !Log.IsDebug)
        {
            return;
        }

        if (!Log.IsNormal)
        {
            return;
        }

        ulong clientStamp = BinaryPrimitives.ReadUInt64LittleEndian(inbound.Slice(1));

        // The bias the client is about to install, ignoring the half-RTT it adds on top — which is
        // the whole point: what matters is that this number cancels, leaving clientClock() reading
        // the same clock our sequenceTime stamps come from.
        long bias = unchecked((int)serverTime - (int)clientStamp);

        _reportsLeft--;

        Console.WriteLine(
            $"[SYNC] client clock {clientStamp} -> server clock {serverTime} (machine uptime); "
                + $"the client will install a bias of {bias:+#;-#;0} ms and stamp its position "
                + "updates in OUR domain from here"
                + (first && _reportsLeft == 0 ? " — further exchanges log at H1Z1_LOG=debug." : "."));
    }

    /// <summary>
    /// <b>ROUND 33, default ON — do not answer KeepAlive at all.</b>
    ///
    /// <para>
    /// the captured reference server answers <b>zero</b> of them. the reference's match session carries 38 c2s
    /// <c>3c</c> at ~1 Hz (1,018 ms apart) and 38 c2s <c>11 44 00</c> MonitorTimeDrift paired 1:1
    /// with them, and there is not one s2c <c>3c</c> or <c>11 44</c> in the whole 50 s
    /// (<c>out/ingest-admin-20260822-part1/packets_1119_53544.log</c>, census). The client keeps
    /// sending them regardless and the session never lapses — the only heartbeat the reference server
    /// actually answers is <c>8d</c> Synchronization every 5 s, which we already match.
    /// </para>
    /// <para>
    /// Our echo was never wrong, it was unnecessary: it is one datagram per client per second of
    /// pure round-trip that the reference's client demonstrably does not need. MonitorTimeDrift was already a
    /// no-op here (<c>ZoneClientTelemetry</c> records it and replies with nothing), so this switch
    /// is the whole of the "never answered" row.
    /// </para>
    /// <para>OFF restores the byte-for-byte echo.</para>
    /// </summary>
    internal const bool NoKeepAliveReply = true;

    /// <summary>
    /// KeepAlive (0x3c) — echoed back byte for byte when <see cref="NoKeepAliveReply"/> is off. Its
    /// single u32 is the client's own game_time and it wants its value returned, not ours.
    /// </summary>
    public static List<byte[]> KeepAlive(ReadOnlySpan<byte> inbound) =>
        NoKeepAliveReply ? [] : [inbound.ToArray()];

    /// <summary>
    /// Runs the client's own bias arithmetic over this server's own reply, at boot, and reports
    /// the latency a remote player's position update would come out as.
    ///
    /// <para>
    /// This is the only check available on a defect whose entire signature is silence: nothing is
    /// dropped, nothing errors, no packet is malformed — the client simply asks its motion
    /// history for a timestamp that is not in it and skips the draw call. The failing value was
    /// about <c>-240,708,600 ms</c> and the passing value is a few tens of milliseconds, so the
    /// two are never in danger of being confused.
    /// </para>
    /// </summary>
    public static void SelfCheck()
    {
        // A realistic client: up 240,768,580 ms (2 days 18 h), 40 ms round trip.
        const long ClientSendQpcMs = 240_768_580;
        const long RoundTripMs = 40;

        long clientRecvQpcMs = ClientSendQpcMs + RoundTripMs;

        // The reply this server builds now, parsed straight back out of its own bytes so the check
        // fails if the field ORDER moves and not only if the value does.
        byte[] reply = Build(Request(ClientSendQpcMs));

        if (reply.Length != 1 + (6 * sizeof(ulong)))
        {
            Console.WriteLine(
                $"[SYNC] ⚠️ Synchronization reply is {reply.Length} bytes, expected 49 — the 0x8d "
                    + "schema is six u64s and the client reads serverTime at a fixed offset.");
            return;
        }

        ulong serverTime = BinaryPrimitives.ReadUInt64LittleEndian(reply.AsSpan(ServerTimeOffset));

        // The stamp the other half of this server puts on a position update: ZoneVisibility's
        // spawn snapshot and ZoneMannequin both take it from ServerClockMs. Read a few ms later
        // than the reply, as it would be in a real session.
        uint sequenceTime = unchecked((uint)(ServerClockMs + 5));

        int biasNow = Bias(serverTime, clientRecvQpcMs, RoundTripMs);
        int biasWasProcessUptime = Bias((ulong)Uptime.ElapsedMilliseconds, clientRecvQpcMs, RoundTripMs);

        // The client applies the snapshot a few ms after the reply lands, so its clock has moved.
        long clientApplyQpcMs = clientRecvQpcMs + 5;

        int latencyNow = Latency(clientApplyQpcMs, biasNow, sequenceTime);
        int latencyBefore = Latency(clientApplyQpcMs, biasWasProcessUptime, sequenceTime);

        // A genuine one-way latency. Generous upper bound on purpose: this check is here to catch
        // a domain that is millions of milliseconds out, not to police jitter.
        bool healthy = latencyNow is >= -1_000 and <= 60_000;

        Console.WriteLine(
            healthy
                ? $"[SYNC] clock domain self-check: serverTime={serverTime} (machine uptime), "
                    + $"bias={biasNow:+#;-#;0} → entity[0xa44] = {latencyNow} ms for a "
                    + "sequenceTime stamped 5 ms ago — a real latency, so the client's "
                    + "interpolator can find the sample and draw the player."
                : $"[SYNC] ⚠️ clock domain self-check FAILED: entity[0xa44] = {latencyNow} ms. The "
                    + "0x8d reply and this server's sequenceTime stamps are in DIFFERENT time "
                    + "domains; remote players will be built, dressed, placed and never drawn.");

        Console.WriteLine(
            $"[SYNC] for contrast, answering with process uptime ({Uptime.ElapsedMilliseconds} ms) "
                + $"would give bias={biasWasProcessUptime:+#;-#;0} and entity[0xa44] = "
                + $"{latencyBefore} ms — the round-1..4 \"remote players are invisible\" bug.");
    }

    /// <summary>A synthetic inbound 0x8d whose first field is the client's send stamp, which is
    /// the field <c>FUN_14049aae0</c> subtracts from its own clock to get the round trip.</summary>
    private static byte[] Request(long clientSendQpcMs)
    {
        var w = new PacketWriter(32);
        w.WriteUInt8((byte)ZoneOpcode.Synchronization);
        w.WriteUInt64((ulong)clientSendQpcMs);           // client_hours_ms — the send stamp
        w.WriteUInt64((ulong)clientSendQpcMs);           // client_hours_ms2
        w.WriteUInt64((ulong)clientSendQpcMs);           // client_time
        return w.ToArray();
    }

    /// <summary>
    /// <c>FUN_14049aae0</c>: <c>bias = (int)ping - (int)qpcMsNow + (int)serverTime</c>, with
    /// <c>ping</c> the HALVED round trip (DAT_1425b4740 = 0.5f). All of it is 32-bit on the
    /// client, and deliberately so here — the domain wraps every 49.7 days and the differences
    /// stay correct across the wrap only if every term wraps with it.
    /// </summary>
    private static int Bias(ulong serverTime, long clientRecvQpcMs, long roundTripMs) =>
        unchecked((int)(roundTripMs / 2) - (int)clientRecvQpcMs + (int)serverTime);

    /// <summary><c>FUN_140419810</c>: <c>entity[0xa44] = clientClock() - packet.sequenceTime</c>,
    /// where <c>clientClock()</c> is <c>FUN_1403f8fc0</c> = <c>qpcMs + bias</c>.</summary>
    private static int Latency(long clientQpcMs, int bias, uint sequenceTime) =>
        unchecked(((int)clientQpcMs + bias) - (int)sequenceTime);
}
