using System.Buffers.Binary;

namespace LoginServer.Soe;

/// <summary>
/// Outbound reliable channel: encrypts, splits into fragments, frames, numbers, and caches
/// for resend. Produces ready-to-send datagrams on demand; the server owns the socket.
///
/// <para>
/// Sending is FLOW CONTROLLED and ack-clocked. <see cref="Send"/> builds and caches but puts
/// nothing on the wire; <see cref="TryDequeue"/> releases at most <see cref="MaxOutstanding"/>
/// datagrams beyond the last ack. Both halves matter and both were learned the hard way — see
/// <see cref="MaxOutstanding"/> and <see cref="_sendCache"/>.
/// </para>
/// </summary>
internal sealed class ReliableOutputStream
{
    private const int MaxDatagramLength = 512;
    private const int DataHeaderLength = 4;   // opcode(2) + sequence(2); compression=0, crcLength=0
    private const int MaxPayloadLength = MaxDatagramLength - DataHeaderLength;   // 508

    /// <summary>
    /// Size at which an un-acked backlog stops looking like a big table and starts looking like a
    /// client that has stopped acking altogether. Purely a diagnostic threshold — nothing is ever
    /// evicted because of it (see <see cref="OnAck"/> for why eviction must be ack-driven).
    /// </summary>
    private const int BacklogNoticeThreshold = 8192;

    /// <summary>
    /// How many datagrams may be in flight un-acked before this stream stops releasing new ones.
    ///
    /// <para>
    /// ⚠️ This is THE fix for the 18:28 loading-screen death, and its absence is what made every
    /// earlier repair here look like it had failed. The login burst is ~2,481 datagrams and the
    /// flush loop pushed all of them into the socket back-to-back
    /// (<c>&lt;- 2481 reliable datagram(s)</c> in a retained server log). On loopback that overruns the
    /// client's receive buffer and, worse, its out-of-order window — so the client sat with a hole
    /// at 137, and the retransmission of 137 was discarded on arrival for the same reason the
    /// original was. The server resent it ~300 times and the client stayed <c>acked through 136</c>
    /// to its death. No amount of cache correctness or resend cleverness can fix a receiver that
    /// has been buried; the sender has to stop burying it.
    /// </para>
    /// <para>
    /// 300 is the reference server's number, and the mechanism there is the same one: its output
    /// stream caches everything but releases only what the window allows. <c>soeoutputstream.ts</c>
    /// declares <c>maxSequenceAvailable: number = 300</c>, <c>isFlooded()</c> is
    /// <c>lastAvailableReliableSequence - lastAck >= maxSequenceAvailable</c>, and
    /// <c>getAvailableReliableData()</c> walks at most that many sequences forward from the last
    /// released one, stopping at the first gap. <c>writeReliable</c> only ever fills the cache —
    /// it never touches the socket.
    /// </para>
    /// <para>
    /// An earlier note in this project recorded that the reference has no flow control. That was
    /// wrong and this comment supersedes it: the search had been for a send window in
    /// <c>soeserver.ts</c>, where <c>packetsSentThisSec</c> really is only a statistic. The window
    /// is one layer down, in the output stream.
    /// </para>
    /// </summary>
    /// <summary>
    /// ⚠️ <b>OFF-SWITCH (law 10) — THE LOADING-SCREEN CLIFF (Game Error G9, 2026-08-21).</b> True
    /// caps how many BYTES one flush may release onto the wire; false restores the previous
    /// behaviour, which was "release the whole window as fast as the socket will take it".
    ///
    /// <para>
    /// <b>The failure this exists for.</b> The user's click test on the merged build hit
    /// <c>Game Error G9</c> after ~32 s on the loading screen — the client's own words,
    /// <c>"Disconnect from gateway waiting for preload characters. Loading screen will never
    /// drop."</c>, with <c>InitialZoneDataComplete=0</c>. The zone login burst (1.32 MB, ~2,349
    /// fragments, most of it the 1.18 MB DynamicAppearance table) was draining at <b>73 datagrams
    /// a second</b>, and the server log shows why: the cumulative ack marched
    /// 427 → 855 → 1283 → 1711 → 2139 — <b>a stride of exactly 428</b> — with a gap resend after
    /// every single step (428..590, 856..902, 1284..1333, 1712..1828, 2140..2263). A periodic hole
    /// at a fixed stride is not a network losing packets at random. It is a RECEIVER whose buffer
    /// is being overrun by the same amount every time.
    /// </para>
    /// <para>
    /// <b>The mechanism.</b> An ack opens the whole <see cref="MaxOutstanding"/> window at once,
    /// and <c>SoeServer.FlushAsync</c> then drains it in a tight loop — with round 21's
    /// synchronous send, three hundred datagrams hit the client's socket in tens of microseconds.
    /// ~428 × ~512 B ≈ 219 KB is about what a client socket buffer holds; everything past it is
    /// dropped by the kernel before the game ever reads it. The server then repairs the hole on a
    /// 250 ms + RTT timer, refills the window, and overruns it again. Thirty seconds of that is
    /// the whole bug, and it only appeared on a BUSY machine (six agents building) because a
    /// client that is scheduled promptly drains fast enough to keep up.
    /// </para>
    /// <para>
    /// <b>The fix is to stop blasting, not to send less.</b> A flush releases at most
    /// <see cref="MaxBytesPerFlush"/>; the rest waits for the next flush, and a flush happens on
    /// every inbound datagram (every ack) plus every 250 ms sweep. That is the same ack-clocking
    /// the window already relied on, at a granularity the receiver can absorb. <b>The floor</b>,
    /// with a client that acks nothing at all, is 48 KB × 4 sweeps = 192 KB/s, so the 1.32 MB
    /// burst completes in under 7 s with zero help from the client; in practice acks arrive
    /// constantly and it is far faster.
    /// </para>
    /// <para>
    /// Byte-neutral: same datagrams, same sequence numbers, same order, same contents. Only the
    /// instant each one leaves changes.
    /// </para>
    /// </summary>
    /// <summary>
    /// ⚠️ <b>OFF-SWITCH (law 10) — DO NOT RESEND WHILE THE ACK FRONT IS STILL MOVING.</b> True
    /// makes the wall-clock resend sweep skip a session whose cumulative ack has advanced since
    /// the previous sweep. False restores the unconditional age-based sweep.
    ///
    /// <para>
    /// <b>This is a correctness argument, not a heuristic.</b> The ack this stream receives is
    /// CUMULATIVE: sequence N acknowledges everything up to and including N. So an advancing ack
    /// front is positive proof that there is no un-repaired hole below it — if the head of the
    /// window had been lost, the front could not have moved past it. Everything the timer would
    /// resend in that state is a datagram the peer has either already got or is about to get; the
    /// only thing the resend achieves is more traffic on a link that is already behind.
    /// </para>
    /// <para>
    /// <b>What it cost to not know this.</b> N=150 on the loopback rig, with the world stream at
    /// full tilt: <b>370,674 timer retransmits, 37.4% of every datagram sent</b>, of which
    /// <b>277,618 were the FIRST try</b> — mean age 3,063 ms, max 8,625 ms. The adaptive timeout
    /// was working exactly as designed; the acks really were three seconds late, because 150
    /// simultaneous 1.32 MB world streams is more than the receiver could drain, not because
    /// anything was lost. Every one of those retransmits made the queue the acks were stuck behind
    /// longer. Round 18 fixed the flat-250-ms version of this feedback loop; this is the same
    /// disease one level up, and the RTT estimate cannot cure it because the delay is real.
    /// </para>
    /// <para>
    /// <b>The tail loss this file exists for is unaffected.</b> A loss at the END of a burst is
    /// precisely the case where the ack front STOPS — that is what makes it undetectable by gap
    /// report — so the timer fires on the very next sweep, 250 ms later. The three lossy
    /// self-test scenarios (mid-stream, tail, stubborn) all still pass, which is the proof.
    /// </para>
    /// </summary>
    internal const bool SuppressResendWhileAckAdvancing = true;

    /// <summary><see cref="_previousAck"/> as it stood at the previous sweep. -1 means no sweep has
    /// run yet, which must not count as "advanced".</summary>
    private int _ackAtLastSweep = -1;

    /// <summary>
    /// ROUND 29 (r29-scale) OFF-SWITCH. Encrypt each application packet straight into the
    /// fragment datagrams instead of into a full ciphertext copy that is then copied twice more.
    /// See <see cref="SendEncryptedInPlace"/> for why the output is byte-identical (RC4 is a
    /// stream cipher, and the keystream is fed the same bytes in the same order).
    ///
    /// <para>
    /// Set <c>false</c> to return to the round-28 three-copy path exactly. Both paths are
    /// exercised by <c>--selftest-soe</c>; the dumps are byte-frozen across the switch.
    /// </para>
    /// </summary>
    internal const bool Rc4InPlace = true;

    /// <summary><see cref="Rc4InPlace"/> for THIS stream. Only <see cref="Rc4InPlaceSelfCheck"/>
    /// ever writes it — it builds one stream each way and compares every datagram byte for
    /// byte.</summary>
    internal bool UseRc4InPlace { get; set; } = Rc4InPlace;

    /// <summary>
    /// ROUND 29 (r29-scale) OFF-SWITCH. Rate-limits the two transport lines that fire per
    /// DATAGRAM rather than per event.
    ///
    /// <para>
    /// <c>[soe] timer retransmit seq=…</c> was an UNGUARDED <c>Console.WriteLine</c> — it printed
    /// at <c>quiet</c> as loudly as at <c>debug</c>. The baseline N=150 join storm wrote 531,361
    /// of them: a 39.6 MB log file, half a million synchronous writes, every one of them made
    /// while holding <c>SoeServer._gate</c>, which is the whole server. That is the same cost
    /// <c>Soe/Log.cs</c> was written to remove, hiding behind a line nobody had gated.
    /// </para>
    /// <para>
    /// With this ON the line still prints in full at <c>debug</c>, and at <c>normal</c>/<c>quiet</c>
    /// it prints the first <see cref="RetransmitLogFirst"/> per session and then one line every
    /// <see cref="RetransmitLogEvery"/>, carrying the running total — so a grep for
    /// "timer retransmit" still finds the condition and the log still says how bad it got. Set
    /// <c>false</c> for the round-28 firehose.
    /// </para>
    /// </summary>
    /// <summary>
    /// ROUND 29 (r29-scale) OFF-SWITCH. Caps how many sequences ONE timer sweep may retransmit for
    /// ONE session at <see cref="ResendHeadBudget"/>, taken from the FRONT of the window.
    ///
    /// <para>
    /// <b>The measurement.</b> In the N=150 deathball run the server made 895,628 timer
    /// retransmits against 3,015,583 datagrams released, and the surviving log lines say what they
    /// were: <c>try 1</c> at <c>age 312-453 ms</c>, in clumps of 60-180 identical ages. That is not
    /// loss. That is one late ack — the whole 300-datagram window going out again because the
    /// cumulative ack failed to move inside a single 250 ms sweep, which at 150 sessions on one box
    /// it routinely does.
    /// </para>
    /// <para>
    /// <b>Why the head is enough, and it is the same argument
    /// <see cref="SuppressResendWhileAckAdvancing"/> already rests on.</b> The ack is CUMULATIVE, so
    /// the receiver can never acknowledge past the lowest hole. If sequence <c>previousAck+1</c> is
    /// genuinely missing, nothing above it can be acked whatever we send, and repairing the front is
    /// the only thing that can move the front. If it is NOT missing — the ack was merely late —
    /// then every datagram above it is a duplicate, and the old walk sent up to three hundred of
    /// them. Either way the front is where the bandwidth belongs.
    /// </para>
    /// <para>
    /// The client's own OutOfOrder gap report is UNCHANGED and unbounded: a real multi-hole loss is
    /// repaired by that fast path in one round trip, as it always was
    /// (<see cref="OnOutOfOrder"/>). This budget applies only to the wall-clock backstop, and an
    /// unrepaired hole simply comes back to it on the next sweep 250 ms later. The three lossy
    /// self-test scenarios (mid-stream, tail, stubborn) are the proof that recovery still
    /// completes.
    /// </para>
    /// </summary>
    internal const bool TimerResendHeadOnly = true;

    /// <summary>Sequences one sweep may retransmit for one session. 24 × 4 sweeps a second is
    /// ~96 datagrams/s of repair per session with nothing else helping — and the gap report is
    /// always also helping.</summary>
    internal const int ResendHeadBudget = 24;

    internal const bool QuietTransportLogs = true;

    internal const int RetransmitLogFirst = 20;

    internal const int RetransmitLogEvery = 5_000;

    private long _retransmitsLogged;

    private long _retransmitsTotal;

    /// <summary>Every timer retransmit this process has made, across all sessions. The per-line
    /// count stopped being a proxy for it the moment the line was rate-limited, and a load run
    /// needs the real number — see <c>SoeServer</c>'s 10-second totals line.</summary>
    public static long TimerRetransmitsAllSessions { get; private set; }

    /// <summary>Datagrams released onto the wire by every session, first tries and resends alike.
    /// The denominator the retransmit count is a percentage of.</summary>
    public static long DatagramsReleasedAllSessions { get; internal set; }

    /// <summary>One line naming the round-29 transport switches, for the boot log.</summary>
    public static string ScaleCensus() =>
        $"[SCALE] transport: Rc4InPlace={(Rc4InPlace ? "ON" : "OFF")} "
            + $"QuietTransportLogs={(QuietTransportLogs ? $"ON (first {RetransmitLogFirst}, then 1/{RetransmitLogEvery})" : "OFF")} "
            + $"PacedRelease={(PacedRelease ? "ON" : "OFF")} "
            + $"TimerResendHeadOnly={(TimerResendHeadOnly ? $"ON ({ResendHeadBudget}/sweep)" : "OFF")} "
            + $"SuppressResendWhileAckAdvancing={(SuppressResendWhileAckAdvancing ? "ON" : "OFF")}";

    internal const bool PacedRelease = true;

    /// <summary>
    /// <see cref="PacedRelease"/> as a runtime value. The self-test reads THIS rather than the
    /// const: a <c>const</c> read in an <c>if</c> is folded away by the Release compiler, which
    /// then warns CS0162 about the branch it just deleted, and this project builds warning-clean.
    /// </summary>
    public static bool IsPacedRelease { get; } = PacedRelease;

    /// <summary>
    /// The per-flush release budget in bytes. 48 KB is a quarter of the ~219 KB the click-test
    /// forensic showed the client's buffer swallowing before it overran, which leaves room for the
    /// client to be late as well as slow.
    ///
    /// <para>
    /// Measured in BYTES rather than datagrams on purpose: the thing being protected is a socket
    /// buffer, which is sized in bytes, and this stream carries both ~512-byte fragments and
    /// ~50-byte movement forwards. A datagram count that is right for one is wrong for the other.
    /// </para>
    /// </summary>
    private const int MaxBytesPerFlush = 48 * 1024;

    /// <summary>Bytes released so far in the flush that is currently running. Reset by
    /// <see cref="BeginFlush"/>.</summary>
    private int _bytesThisFlush;

    /// <summary>Total application-layer datagrams this stream has released, retransmissions
    /// included. The denominator of the burst-throughput line.</summary>
    public long DatagramsReleased { get; private set; }

    /// <summary>Total bytes the client has ACKNOWLEDGED. The numerator that matters: bytes sent
    /// prove nothing when the receiver is dropping them.</summary>
    public long BytesAcked { get; private set; }

    /// <summary>A human label for log lines — "login 127.0.0.1:54321". Set by the owning server so
    /// a resend line names WHICH session it belongs to; a login session whose client has already
    /// moved to the zone port keeps retransmitting until the reaper takes it, and those lines used
    /// to be indistinguishable from a zone session in trouble.</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>How often a session with a backlog prints its throughput line.</summary>
    private const int ThroughputReportIntervalMs = 1000;

    private long _throughputReportedAt;

    private long _throughputBytesAtReport;

    /// <summary>Datagrams still cached un-acked. The backlog.</summary>
    public int Pending => _sendCache.Count;

    // Unwrapped counters for opt-in swap timing; no transport state is modified by the probe.
    internal int DiagnosticLastQueued => _sequence;
    internal int DiagnosticLastReleased => _released;
    internal int DiagnosticLastAck => _previousAck;

    /// <summary>
    /// Starts a flush's release budget. Called by the server before it drains this stream; a
    /// caller that forgets simply gets the old unpaced behaviour for that flush, which is why the
    /// budget lives here and not in the caller.
    /// </summary>
    public void BeginFlush() => _bytesThisFlush = 0;

    /// <summary>
    /// One line of delivery health for a session that has a backlog, at most once a second —
    /// <b>ask (3) of the G9 forensic</b>. Returns false when there is nothing to say, so a healthy
    /// idle session (and every solo dump run) prints nothing at all.
    ///
    /// <para>
    /// Reports bytes ACKED per second, not bytes sent: the whole point of the G9 investigation was
    /// that the server was sending plenty and the client was receiving 73 datagrams a second.
    /// </para>
    /// </summary>
    public bool TryFormatThroughput(long now, out string line)
    {
        line = string.Empty;

        if (_sendCache.Count == 0)
        {
            // No backlog: nothing in flight to be healthy or unhealthy about. Re-arm so the first
            // second of the NEXT burst is measured from its own start.
            _throughputReportedAt = now;
            _throughputBytesAtReport = BytesAcked;
            return false;
        }

        if (_throughputReportedAt == 0)
        {
            _throughputReportedAt = now;
            _throughputBytesAtReport = BytesAcked;
            return false;
        }

        long elapsed = now - _throughputReportedAt;

        if (elapsed < ThroughputReportIntervalMs)
        {
            return false;
        }

        long delta = BytesAcked - _throughputBytesAtReport;
        double rate = delta * 1000.0 / elapsed;

        line = $"[soe] {Label} burst: {BytesAcked / 1024.0:0} KB acked, "
            + $"{rate / 1024.0:0.0} KB/s over the last {elapsed}ms, {_sendCache.Count} datagram(s) "
            + $"still unacked, released through {_released}, acked through {_previousAck}";

        _throughputReportedAt = now;
        _throughputBytesAtReport = BytesAcked;
        return true;
    }

    private const int MaxOutstanding = 300;

    /// <summary>
    /// The FIXED part of how long a datagram may sit un-acked before the timer resends it. The
    /// reference's <c>_resendTimeout</c> in <c>soeserver.ts</c>, same value. The full timeout is
    /// this PLUS <see cref="_avgRttMs"/> — see <see cref="ResendTimeoutFor"/>, and see
    /// <see cref="SampleRtt"/> for why a fixed 250 ms on its own is a self-amplifying disaster.
    /// </summary>
    private const int ResendTimeoutMs = 250;

    /// <summary>
    /// How many timer retransmissions of one sequence, WITH NO ACK PROGRESS ANYWHERE ON THE
    /// SESSION, count as "this is not going well" — the reference's <c>_maxResentTries = 24</c>.
    ///
    /// <para>
    /// ⚠️ This is a DIAGNOSTIC threshold and a pacing threshold. It is NOT an abandonment
    /// threshold, and it used to be, which was a correctness bug of the worst kind: a silent,
    /// permanent stall. The load test at N=20 (out/bot-multiclient-20260816) has the server
    /// printing "sequence 1 unacknowledged after 24 retransmissions ... nothing further will be
    /// sent for it" for clients that were alive, acking, and went on to reach ClientIsReady. They
    /// survived only because nothing was actually lost — the retransmits were all redundant. Had
    /// any one of those datagrams genuinely been dropped, the cumulative ack could never have
    /// advanced past it, the send window would have pinned shut, and that session would have hung
    /// on the loading screen forever with the server deliberately refusing to fix it.
    /// </para>
    /// <para>
    /// 24 × 250 ms is ~6 seconds. The same run's burst took 90. A wall-clock budget for "the client
    /// is gone" that is fifteen times shorter than a known-good burst is not a judgement about the
    /// client at all, it is a judgement about the server's own throughput. Liveness is decided in
    /// exactly one place now — <c>SoeServer.IdleTimeoutMs</c>, 120 s without a single inbound
    /// datagram — and that decision retires the whole session rather than quietly poisoning one
    /// sequence inside a session that stays open.
    /// </para>
    /// <para>
    /// The reference agrees, and more completely than the old comment here suggested. Its
    /// <c>getResends</c> reads
    /// <c>if (dataCache.resendCounter >= this._maxResentTries) { continue; }</c> — a <c>continue</c>,
    /// not a delete and not a disconnect. The cache entry stays, <c>unAckData</c> keeps the
    /// sequence, and the accelerated out-of-order path immediately below it has no try limit at all,
    /// so the sequence remains recoverable. Nothing in the reference ever destroys a sequence for
    /// having been resent too often.
    /// </para>
    /// </summary>
    private const int MaxResendTries = 24;

    /// <summary>
    /// Once a sequence has passed <see cref="MaxResendTries"/> with no ack progress, its retry
    /// interval widens to this. Retransmission never stops — see <see cref="MaxResendTries"/> — but
    /// there is no reason to keep hammering at 4 Hz once it is clear nothing is coming back. A
    /// genuinely dead peer therefore costs ~1/8th of the datagrams for the up-to-120 s it takes the
    /// reaper to notice, while a merely slow one is still retried forever and still recovers.
    /// </summary>
    private const int StalledProbeIntervalMs = 2_000;

    /// <summary>
    /// Ceiling on <see cref="_avgRttMs"/>. Without it a session that has already stalled would feed
    /// its own multi-second ack delays back into the timeout and stop retransmitting on any useful
    /// timescale at all — the estimator has to be allowed to adapt, not to abdicate.
    /// </summary>
    private const int MaxRttEstimateMs = 5_000;

    /// <summary>How many ack round-trips the estimate averages over. The reference's
    /// <c>SOEClient.avgPingLen = 6</c>.</summary>
    private const int RttSampleWindow = 6;

    /// <summary>
    /// Post-encryption datagrams awaiting acknowledgement, keyed by sequence. RC4 is one
    /// continuous keystream, so a lost datagram must be resent as the EXACT bytes already
    /// encrypted — re-encrypting would use keystream that has long since moved on.
    ///
    /// <para>
    /// ⚠️ This was a 1,024-slot RING indexed by <c>sequence % 1024</c> until 2026-08-15, and that
    /// is what stalled the merged server at the pre-menu loading icon (a retained server log, 18:19
    /// run). The DynamicAppearance table is ~1.18 MB — about 2,349 fragments — and the whole
    /// burst is queued before the client acks any of it. Sequence 232's slot was therefore
    /// overwritten by 1,256 and again by 2,280, so when the client reported its hole the log read
    /// <c>resend 232..539: 0 requeued, 308 not in cache</c> on every single OutOfOrder: the gap
    /// could never be refilled and the client waited forever.
    /// </para>
    /// <para>
    /// A ring is the wrong shape for this no matter how big it is — any fixed capacity is a bet
    /// that no burst outruns it, and this server's bulk tables are exactly the thing that does.
    /// The rule that is actually correct is the one the reference server uses: a packet leaves the
    /// cache when it is ACKED and at no other time (<c>soeoutputstream.ts</c> keeps
    /// <c>private _cache: dataCacheMap = {}</c>, an unbounded map keyed by sequence, and calls
    /// <c>removeFromCache</c> only from <c>ack()</c>). Same shape here.
    /// </para>
    /// </summary>
    private readonly Dictionary<int, byte[]> _sendCache = [];

    /// <summary>
    /// Retransmissions waiting to go out. Kept separate from the windowed release of fresh data
    /// and drained FIRST: a resend is by definition already inside the window (it was released
    /// once), and it is the one datagram unblocking the receiver's cumulative ack, so throttling
    /// it behind new data would be exactly backwards. The reference does the same — resends are
    /// collected in <c>sendingProcess</c> before any window check runs.
    /// </summary>
    private readonly Queue<byte[]> _retransmits = new();

    private readonly Rc4 _rc4;

    /// <summary>
    /// Settable mid-session — see the note on <see cref="ReliableInputStream.UseEncryption"/>.
    /// The zone link sends its SessionReply and gateway LoginReply decision in the clear and
    /// turns RC4 on from the LoginReply onward, exactly as gatewayApi.c:249 does.
    /// </summary>
    public bool UseEncryption { get; set; }

    private int _sequence = -1;
    private int _previousAck = -1;

    /// <summary>
    /// Highest sequence actually handed to the socket. Everything between this and
    /// <see cref="_sequence"/> is built and cached but deliberately NOT yet sent — see
    /// <see cref="MaxOutstanding"/>.
    /// </summary>
    private int _released = -1;

    /// <summary>
    /// Highest sequence already requeued since <see cref="_previousAck"/> last advanced. See
    /// <see cref="OnOutOfOrder"/> — this is what stops one hole from being retransmitted once per
    /// OutOfOrder report.
    /// </summary>
    private int _resentThrough = -1;

    /// <summary>
    /// When each still-un-acked sequence was last put on the wire, in
    /// <see cref="Environment.TickCount64"/> milliseconds. This is what makes retransmission
    /// possible AT ALL for a loss at the end of a burst — see <see cref="CollectTimedOutResends"/>.
    /// </summary>
    private readonly Dictionary<int, long> _sentAt = [];

    /// <summary>
    /// How many times each sequence has been retransmitted by the timer SINCE THE LAST ACK
    /// PROGRESS. Cleared wholesale by <see cref="OnAck"/> whenever <see cref="_previousAck"/>
    /// advances, which is the point: an advancing cumulative ack is proof the client is alive and
    /// draining, and a count that survived that would be measuring the server's throughput rather
    /// than the client's health. What it feeds is a diagnostic and a backoff, never a drop — see
    /// <see cref="MaxResendTries"/>.
    /// </summary>
    private readonly Dictionary<int, int> _resendTries = [];

    /// <summary>
    /// The last <see cref="RttSampleWindow"/> ack round-trip samples and their integer mean, as a
    /// ring. The mean is <see cref="_avgRttMs"/> and it is added to every resend timeout.
    /// </summary>
    private readonly int[] _rttSamples = new int[RttSampleWindow];
    private int _rttSampleCount;
    private int _rttCursor;

    /// <summary>
    /// Smoothed round-trip estimate in milliseconds, the reference's <c>SOEClient.avgPing</c>. Zero
    /// until the first ack, which makes a fresh session behave exactly as this class always did.
    /// </summary>
    private int _avgRttMs;

    /// <summary>
    /// A LOWER BOUND on the oldest entry in <see cref="_sentAt"/>, so a sweep that has nothing to
    /// do can say so in one subtraction instead of walking the backlog. Zero means "unknown, scan".
    ///
    /// <para>
    /// The invariant is one-directional on purpose: this is never allowed to be NEWER than the
    /// true oldest send, but it is freely allowed to be older. Everything that could raise the
    /// true minimum — an ack evicting the front of the cache, a retransmission restamping an entry
    /// — therefore needs no bookkeeping here at all; the bound simply becomes conservative and the
    /// next sweep does a real scan and re-tightens it. A newly released datagram is stamped with
    /// <see cref="Environment.TickCount64"/>, which is never below an existing bound, so
    /// <see cref="TryDequeue"/> needs no bookkeeping either.
    /// </para>
    /// <para>
    /// At 50 sessions × 4 sweeps a second this is the difference between 200 walks of a
    /// multi-thousand-entry backlog per second — under the server's single global gate — and 200
    /// integer comparisons.
    /// </para>
    /// </summary>
    private long _oldestSentAt;

    private static readonly OneTimeNotice ZeroPrependNotice =
        new("outbound ciphertext began with 0x00; prepended a padding byte");

    private static readonly OneTimeNotice BacklogNotice =
        new("un-acked send backlog passed the diagnostic threshold");

    private static readonly OneTimeNotice StalledNotice =
        new("a datagram passed its retransmission threshold with no ack progress");

    public ReliableOutputStream(bool useEncryption)
    {
        UseEncryption = useEncryption;
        _rc4 = new Rc4(Convert.FromBase64String(Rc4.LoginUdp11KeyBase64));
    }

    /// <summary>
    /// Hands the caller the next datagram to put on the socket, or false when the stream is
    /// finished for now. "Finished for now" includes the flow-control case: there may be plenty
    /// of data built and cached, but releasing it would put more than <see cref="MaxOutstanding"/>
    /// datagrams in flight, so it waits for an ack to open the window.
    ///
    /// <para>
    /// This is ack-clocked. The server drains this after every inbound packet, and every ack the
    /// client sends both advances <see cref="_previousAck"/> and triggers another drain, so the
    /// burst paces itself out at the rate the client can absorb it.
    /// </para>
    /// </summary>
    public bool TryDequeue(out byte[] datagram)
    {
        // ⚠️ THE PER-FLUSH RELEASE BUDGET — see PacedRelease. Checked before retransmissions too:
        // a gap repair of 160 datagrams is exactly as capable of overrunning the client's socket
        // buffer as a fresh burst is, and the G9 forensic shows the repair and the overrun taking
        // turns.
        if (PacedRelease && _bytesThisFlush >= MaxBytesPerFlush)
        {
            datagram = [];
            return false;
        }

        // Retransmissions first — see the field comment.
        if (_retransmits.TryDequeue(out byte[]? resend))
        {
            datagram = resend;
            _bytesThisFlush += resend.Length;
            DatagramsReleased++;
            DatagramsReleasedAllSessions++;
            return true;
        }

        // An ack can never leave the release cursor behind it.
        if (_released < _previousAck)
        {
            _released = _previousAck;
        }

        if (_released - _previousAck >= MaxOutstanding)
        {
            datagram = [];
            return false;
        }

        int next = _released + 1;
        if (next <= _sequence && _sendCache.TryGetValue(next, out byte[]? fresh))
        {
            _released = next;
            _sentAt[next] = Environment.TickCount64;
            datagram = fresh;
            _bytesThisFlush += fresh.Length;
            DatagramsReleased++;
            DatagramsReleasedAllSessions++;
            return true;
        }

        datagram = [];
        return false;
    }

    /// <summary>
    /// Queues retransmissions for everything un-acked that has gone quiet for longer than
    /// <see cref="ResendTimeoutMs"/>. Returns how many were queued; the caller flushes.
    ///
    /// <para>
    /// ⚠️ This is the ONLY mechanism that can repair a loss at the END of a burst, and its absence
    /// is what killed the 19:0x session. That log finishes with <c>11 held, acked through 2367</c>
    /// — sequences 2368..2378 lost — and the client reporting OutOfOrder for 2349..2366, all BELOW
    /// its own ack. The gap-driven resend is structurally incapable of helping there: it repairs
    /// holes underneath a reported sequence, and no report can ever name a sequence above the tail
    /// because the client never received one. So the server sat answering
    /// <c>0 requeued, 0 not in cache</c> until the client gave up, and no ClientIsReady ever
    /// arrived.
    /// </para>
    /// <para>
    /// The reference has always had this and it is the piece that was missing here:
    /// <c>getResends</c> in <c>soeserver.ts</c> walks <c>unAckData</c> and resends anything older
    /// than <c>_resendTimeout + client.avgPing</c>. Retransmission by AGE rather than by gap report
    /// is what makes the tail reachable.
    /// </para>
    /// <para>
    /// ⚠️ Only RELEASED sequences are examined: the walk runs <c>_previousAck + 1 .. _released</c>,
    /// and everything above <see cref="_released"/> is built and cached but deliberately still held
    /// by the <see cref="MaxOutstanding"/> window. That is what keeps the two mechanisms from
    /// fighting. A datagram the window is pacing has not been sent, so it cannot be late, so it
    /// must never be counted as a retransmission — it has no entry in <see cref="_sentAt"/> until
    /// <see cref="TryDequeue"/> puts it on the wire, and this loop skips anything without one.
    /// </para>
    /// </summary>
    public int CollectTimedOutResends()
    {
        if (_sendCache.Count == 0)
        {
            _ackAtLastSweep = _previousAck;
            return 0;
        }

        // ⚠️ See SuppressResendWhileAckAdvancing. Checked BEFORE anything else, and it updates the
        // watermark either way so that one skipped sweep cannot become two.
        if (SuppressResendWhileAckAdvancing)
        {
            bool advancing = _ackAtLastSweep >= 0 && _previousAck > _ackAtLastSweep;
            _ackAtLastSweep = _previousAck;

            if (advancing)
            {
                return 0;
            }
        }

        long now = Environment.TickCount64;

        // The shortest timeout any sequence in this stream can be subject to. Stalled sequences use
        // the longer StalledProbeIntervalMs, so testing against this one can only ever make the
        // early-out below more conservative, never wrong.
        int soonest = ResendTimeoutFor(0);

        // ⚠️ The cheap way out, and the reason this method is affordable at 50 sessions. Nothing in
        // the backlog can be late if the OLDEST send in it is not, so a sweep over a healthy
        // session costs one subtraction. See _oldestSentAt for why the bound is safe to trust.
        if (_oldestSentAt != 0 && now - _oldestSentAt < soonest)
        {
            return 0;
        }

        int queued = 0;

        // Oldest first, so a long backlog recovers from the front — the cumulative ack cannot
        // advance past the lowest hole anyway, making that the datagram worth the bandwidth.
        //
        // ⚠️ Walked as a RANGE, not as a sort of the cache's keys. `_previousAck + 1 .. _released`
        // is already in ascending order by construction — acks evict from the front and TryDequeue
        // releases from the back, one at a time — so `_sendCache.Keys.Order()` was paying for a
        // full LINQ sort and its allocation, per session, four times a second, under the server's
        // one global gate, to rediscover an order the fields already state. Everything above
        // _released is built but unreleased and was skipped by the old walk anyway.
        long oldest = long.MaxValue;
        bool complete = true;

        for (int sequence = _previousAck + 1; sequence <= _released; sequence++)
        {
            if (!_sentAt.TryGetValue(sequence, out long sentAt))
            {
                // Given up on below, or already acked. Not outstanding either way.
                continue;
            }

            // ROUND 29 (r29-scale): the head budget, then the old absolute cap. See
            // TimerResendHeadOnly — the second condition is what the line always did.
            if (queued >= (TimerResendHeadOnly ? ResendHeadBudget : MaxOutstanding))
            {
                // Budget spent. The bound cannot be trusted from a partial walk, so the next sweep
                // is told to scan rather than skip.
                complete = false;
                break;
            }

            int tries = _resendTries.GetValueOrDefault(sequence);

            long age = now - sentAt;
            if (age < ResendTimeoutFor(tries))
            {
                oldest = Math.Min(oldest, sentAt);
                continue;
            }

            tries++;

            // Exactly at the crossing, so this fires once per sequence rather than on every probe
            // afterwards. It reports; it does not decide anything. See MaxResendTries.
            if (tries == MaxResendTries + 1)
            {
                StalledNotice.Fire(
                    $"sequence {sequence} still unacknowledged after {MaxResendTries} "
                        + "retransmissions and no ack progress anywhere on this session. Retrying "
                        + $"every {StalledProbeIntervalMs}ms from here rather than every "
                        + $"{ResendTimeoutFor(0)}ms. It will keep being retried for as long as the "
                        + "session lives — if the client is genuinely gone, the idle reaper is what "
                        + "ends it.");
            }

            _resendTries[sequence] = tries;
            _sentAt[sequence] = now;
            _retransmits.Enqueue(_sendCache[sequence]);
            queued++;
            oldest = Math.Min(oldest, now);

            // Bounded exactly as it was before this became unlimited: at most MaxResendTries lines
            // per sequence at normal level. A stalled session now retries forever, and one line per
            // probe per sequence would be up to 300 synchronous console writes every two seconds,
            // under the server's one global gate — which is the precise cost Soe/Log.cs exists to
            // have removed. The message literal is deliberately identical in both branches; a grep
            // for "timer retransmit" reads the same as it always has.
            // ROUND 29 (r29-scale): the rate limit. `debug` is untouched — it still prints every
            // line the round-28 build printed. See QuietTransportLogs.
            _retransmitsTotal++;
            TimerRetransmitsAllSessions++;
            bool rateAllows = !QuietTransportLogs || Log.IsDebug
                || _retransmitsTotal <= RetransmitLogFirst
                || _retransmitsTotal % RetransmitLogEvery == 0;

            if (rateAllows && (tries <= MaxResendTries || Log.IsDebug))
            {
                _retransmitsLogged++;
                // The label is appended rather than prefixed so that every existing grep for
                // "[soe] timer retransmit seq=" still matches. It answers the question the G9
                // forensic could not: a login session whose client has already moved to the zone
                // port keeps retransmitting until the reaper takes it, and those lines looked
                // exactly like a zone session in trouble.
                Console.WriteLine(
                    $"[soe] timer retransmit seq={sequence} (age {age}ms, try {tries})"
                        + (Label.Length == 0 ? string.Empty : $" [{Label}]")
                        + (QuietTransportLogs && !Log.IsDebug && _retransmitsTotal > RetransmitLogFirst
                            ? $" — {_retransmitsTotal} on this session so far, "
                                + $"1 line in {RetransmitLogEvery} (H1Z1_LOG=debug for all of them)"
                            : string.Empty));
            }
        }

        // A complete walk knows the exact minimum. "Nothing outstanding at all" is recorded as
        // `now`, which is a valid bound — anything released afterwards is stamped later still.
        _oldestSentAt = complete ? (oldest == long.MaxValue ? now : oldest) : 0;

        return queued;
    }

    /// <summary>Encrypts, splits if needed, and queues one application packet.</summary>
    public void Send(ReadOnlySpan<byte> applicationPacket)
    {
        // ROUND 29 (r29-scale). See Rc4InPlace: three full copies of a 6.6 MB packet become one.
        if (UseRc4InPlace && UseEncryption && applicationPacket.Length > 0)
        {
            SendEncryptedInPlace(applicationPacket);
            return;
        }

        byte[] body = Encrypt(applicationPacket);

        if (body.Length <= MaxPayloadLength)
        {
            Enqueue(SoeOpcode.Data, body);
            return;
        }

        // First fragment carries the total reassembled length as u32BE; later ones do not.
        int offset = 0;
        int prefix = sizeof(uint);

        while (offset < body.Length)
        {
            // min(remaining, packetLen - prefix). Using packetLen unconditionally would make
            // the FINAL fragment copy a full 508 bytes past the end of the data.
            int take = Math.Min(body.Length - offset, MaxPayloadLength - prefix);

            byte[] payload = new byte[prefix + take];
            if (prefix != 0)
            {
                BinaryPrimitives.WriteUInt32BigEndian(payload, (uint)body.Length);
            }

            body.AsSpan(offset, take).CopyTo(payload.AsSpan(prefix));
            Enqueue(SoeOpcode.DataFragment, payload);

            offset += take;
            prefix = 0;
        }
    }

    /// <summary>
    /// ROUND 29 (r29-scale) — the same datagrams as <see cref="Encrypt"/> + the split loop above,
    /// built with ONE copy of the plaintext instead of three.
    ///
    /// <para>
    /// The old path allocated (1) a full ciphertext copy of the application packet, (2) a fresh
    /// payload array per fragment plus a copy into it, and (3) a fresh datagram array per fragment
    /// plus a second copy into that. For the 6,625,396-byte appearance table that is ~26 MB of
    /// allocation and ~20 MB of memcpy per join, ×150 joins, all under <c>SoeServer._gate</c>.
    /// This copies each plaintext byte straight into its final datagram and RC4s it there.
    /// </para>
    ///
    /// <para>
    /// <b>Why the first byte is transformed alone.</b> The client strips one byte from a payload
    /// that begins <c>00 00</c>, so a ciphertext starting <c>0x00</c> gets a zero prepended — and
    /// that decision changes the BODY LENGTH, which is written into the first fragment's u32BE
    /// header before any other byte is laid out. RC4 is a stream cipher: ciphertext byte <i>i</i>
    /// depends only on plaintext byte <i>i</i> and keystream position <i>i</i>, so transforming
    /// byte 0 into a one-byte scratch buffer and the rest in place afterwards feeds the keystream
    /// exactly the same bytes in exactly the same order as one <c>Transform</c> over the whole
    /// packet would. Byte-for-byte identical output; proven by <c>--selftest-soe</c>, which
    /// compares this stream against recorded wire bytes, and by the byte-frozen dumps.
    /// </para>
    /// </summary>
    private void SendEncryptedInPlace(ReadOnlySpan<byte> applicationPacket)
    {
        // Keystream position 0 for this packet, computed before anything is laid out.
        Span<byte> firstCipher = stackalloc byte[1];
        firstCipher[0] = applicationPacket[0];
        _rc4.Transform(firstCipher);

        bool prepend = firstCipher[0] == 0x00;
        byte cipher0 = firstCipher[0];
        int bodyLength = applicationPacket.Length + (prepend ? 1 : 0);

        if (prepend)
        {
            ZeroPrependNotice.Fire(
                $"{applicationPacket.Length}-byte ciphertext started 0x00; sending "
                    + $"{bodyLength} bytes so the client's two-byte strip recovers the original.");
        }

        if (bodyLength <= MaxPayloadLength)
        {
            EmitInPlace(SoeOpcode.Data, 0, bodyLength, 0, bodyLength, applicationPacket, prepend, cipher0);
            return;
        }

        int offset = 0;
        int prefix = sizeof(uint);

        while (offset < bodyLength)
        {
            int take = Math.Min(bodyLength - offset, MaxPayloadLength - prefix);

            EmitInPlace(
                SoeOpcode.DataFragment, prefix, bodyLength, offset, take,
                applicationPacket, prepend, cipher0);

            offset += take;
            prefix = 0;
        }
    }

    /// <summary>
    /// Builds ONE datagram covering body bytes <c>[bodyOffset, bodyOffset + take)</c> and queues
    /// it. The body is the conceptual array <c>[optional 0x00] + RC4(applicationPacket)</c>; it is
    /// never materialised. Fragments are visited in ascending body order, which is what keeps the
    /// keystream in step.
    /// </summary>
    private void EmitInPlace(
        SoeOpcode opcode,
        int prefix,
        int bodyLength,
        int bodyOffset,
        int take,
        ReadOnlySpan<byte> applicationPacket,
        bool prepend,
        byte cipher0)
    {
        byte[] datagram = new byte[DataHeaderLength + prefix + take];

        _sequence++;
        BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(0), (ushort)opcode);
        BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(2), (ushort)_sequence);

        if (prefix != 0)
        {
            BinaryPrimitives.WriteUInt32BigEndian(datagram.AsSpan(DataHeaderLength), (uint)bodyLength);
        }

        int dst = DataHeaderLength + prefix;
        int p = bodyOffset;
        int end = bodyOffset + take;

        // The prepended zero, if this fragment is the one that carries it.
        if (prepend && p == 0)
        {
            datagram[dst++] = 0x00;
            p++;
        }

        // Ciphertext byte 0 — already through the keystream, never transformed again.
        int cipherIndex = p - (prepend ? 1 : 0);
        if (cipherIndex == 0 && p < end)
        {
            datagram[dst++] = cipher0;
            p++;
            cipherIndex = 1;
        }

        int remaining = end - p;
        if (remaining > 0)
        {
            applicationPacket.Slice(cipherIndex, remaining).CopyTo(datagram.AsSpan(dst, remaining));
            _rc4.Transform(datagram.AsSpan(dst, remaining));
        }

        Cache(datagram);
    }

    /// <summary>
    /// ROUND 29 (r29-scale) — proves <see cref="Rc4InPlace"/> is byte-neutral, at boot, in ~15 ms.
    ///
    /// <para>
    /// Two fresh streams with the same key, one on each code path, fed the SAME packets, compared
    /// datagram by datagram and byte by byte. The cases are the ones that can differ if the
    /// fragment arithmetic or the keystream order is wrong: the zero-prepend (deterministic — the
    /// first plaintext byte is chosen to XOR the fresh stream's first keystream byte to zero), the
    /// boundaries either side of one payload (507/508/509), and packets big enough to fragment
    /// hundreds of times.
    /// </para>
    /// <para>
    /// This is the claim the dumps cannot make: <c>--dump-*</c> writes application payloads, which
    /// no transport change can touch. Only a comparison of the framed, encrypted datagrams can say
    /// that the wire is unchanged.
    /// </para>
    /// </summary>
    public static string Rc4InPlaceSelfCheck()
    {
        // The fresh stream's first keystream byte, so a plaintext whose ciphertext starts 0x00 can
        // be constructed rather than waited for.
        byte[] probe = new byte[1];
        new Rc4(Convert.FromBase64String(Rc4.LoginUdp11KeyBase64)).Transform(probe);

        var lengths = new List<int>
        {
            1, 2, 3, 16, MaxPayloadLength - 1, MaxPayloadLength, MaxPayloadLength + 1,
            MaxPayloadLength + 4, 1_024, 4_096, 15_275, 262_144,
        };

        var random = new Random(29);
        var packets = new List<byte[]>();

        // Case 1 FIRST, on a fresh stream: ciphertext byte 0 is exactly 0x00, so the client's
        // two-byte strip rule applies and the body grows by one — the one decision this path has
        // to make before it can lay out a single fragment.
        byte[] prepender = new byte[64];
        random.NextBytes(prepender);
        prepender[0] = probe[0];
        packets.Add(prepender);

        foreach (int length in lengths)
        {
            byte[] packet = new byte[length];
            random.NextBytes(packet);
            packets.Add(packet);
        }

        // And a tail of small packets, which sweeps the keystream through every alignment and picks
        // up any further natural zero-prepends.
        for (int i = 0; i < 512; i++)
        {
            byte[] packet = new byte[1 + random.Next(600)];
            random.NextBytes(packet);
            packets.Add(packet);
        }

        var inPlace = new ReliableOutputStream(true) { UseRc4InPlace = true };
        var copying = new ReliableOutputStream(true) { UseRc4InPlace = false };

        foreach (byte[] packet in packets)
        {
            inPlace.Send(packet);
            copying.Send(packet);
        }

        if (inPlace._sequence != copying._sequence)
        {
            return $"[SCALE] ⚠ Rc4InPlace SELF-CHECK FAILED: {inPlace._sequence} datagram(s) in place "
                + $"vs {copying._sequence} copying — the fragment split differs.";
        }

        long bytes = 0;
        for (int sequence = 1; sequence <= copying._sequence; sequence++)
        {
            byte[] a = inPlace._sendCache[sequence];
            byte[] b = copying._sendCache[sequence];
            bytes += b.Length;

            if (!a.AsSpan().SequenceEqual(b))
            {
                return $"[SCALE] ⚠ Rc4InPlace SELF-CHECK FAILED at datagram {sequence}: "
                    + $"{a.Length} B in place vs {b.Length} B copying.";
            }
        }

        return $"[SCALE] Rc4InPlace self-check: {packets.Count} packet(s) -> {copying._sequence} "
            + $"datagram(s), {bytes:N0} B, every byte identical on both paths "
            + $"(in place {(Rc4InPlace ? "ON" : "OFF")})";
    }

    private byte[] Encrypt(ReadOnlySpan<byte> applicationPacket)
    {
        if (!UseEncryption)
        {
            return applicationPacket.ToArray();
        }

        byte[] cipher = applicationPacket.ToArray();
        _rc4.Transform(cipher);

        // The client strips one byte when a payload begins 00 00. If our ciphertext starts
        // with a zero, prepend one so its strip yields exactly what we encrypted. Without
        // this, roughly 1 packet in 256 desyncs the keystream for the rest of the session —
        // H1Z1-C-Server omits it entirely, which is a latent bug there.
        if (cipher.Length > 0 && cipher[0] == 0x00)
        {
            ZeroPrependNotice.Fire(
                $"{cipher.Length}-byte ciphertext started 0x00; sending {cipher.Length + 1} bytes "
                    + "so the client's two-byte strip recovers the original.");

            byte[] padded = new byte[cipher.Length + 1];
            cipher.CopyTo(padded.AsSpan(1));
            return padded;
        }

        return cipher;
    }

    private void Enqueue(SoeOpcode opcode, ReadOnlySpan<byte> payload)
    {
        _sequence++;

        byte[] datagram = new byte[DataHeaderLength + payload.Length];
        var writer = new SoeWriter(datagram);
        writer.WriteUInt16((ushort)opcode);
        writer.WriteUInt16((ushort)_sequence);
        writer.WriteBytes(payload);

        Cache(datagram);
    }

    /// <summary>
    /// Files a fully framed datagram (header already written, <see cref="_sequence"/> already
    /// advanced by the caller) into the send cache. The shared tail of <see cref="Enqueue"/> and
    /// <see cref="EmitInPlace"/> so the backlog accounting cannot drift between the two.
    /// </summary>
    private void Cache(byte[] datagram)
    {
        _sendCache[_sequence] = datagram;

        if (_sendCache.Count == BacklogNoticeThreshold)
        {
            BacklogNotice.Fire(
                $"{_sendCache.Count} datagrams un-acked (sequences {_previousAck + 1}..{_sequence}, "
                    + $"~{_sendCache.Count * MaxDatagramLength / 1024} KB held for resend). Holding "
                    + "them is correct — they cannot be dropped until acked — but a backlog this "
                    + "size means the client has stopped acking, not that a table is large.");
        }

        // NOT queued for sending here. The cache is the only store; TryDequeue releases from it
        // under the MaxOutstanding window. Enqueueing straight to the socket is what produced the
        // 2,481-datagram flood that buried the client.
    }

    /// <summary>
    /// Lifts a 16-bit sequence reported by the client back onto this stream's unbounded counter.
    ///
    /// <para>
    /// ⚠️ This is what keeps a session alive past its 65,536th datagram, which at a real play rate
    /// is 20-40 minutes in. <see cref="_sequence"/> counts without bound and the cache is keyed by
    /// that counter, but the wire field is a <c>ushort</c> — so every ack and every OutOfOrder
    /// comes back truncated. Fed in raw, the first ack after the wrap is 0 while
    /// <see cref="_previousAck"/> is 65,535, so <see cref="OnAck"/>'s "already acked" guard swallows
    /// it and every ack after it. The cache then never evicts again, the un-acked backlog pins at
    /// <see cref="MaxOutstanding"/>, <see cref="TryDequeue"/> stops releasing, and the session dies
    /// in complete silence while the timer resends the same 300 datagrams forever.
    /// </para>
    /// <para>
    /// Same rule as <c>ReliableInputStream.Unwrap</c>, which has always done this for the inbound
    /// direction — this is that pattern mirrored onto the ack path, where it was missing. The
    /// baseline is <see cref="_previousAck"/> because everything the client can legitimately name
    /// sits within the send window of it: at most <see cref="MaxOutstanding"/> above (nothing
    /// beyond that has been released) and duplicates below. Both are far inside the ±32,768 the
    /// nearest-representative rule needs, so the choice is never ambiguous.
    /// </para>
    /// <para>
    /// The self test's <c>RunSequenceWrap</c> is the proof: 70,000+ datagrams with losses placed
    /// deliberately on the boundary. It fails without this, at sequence 65,835.
    /// </para>
    /// </summary>
    private int Unwrap(ushort wireSequence)
    {
        // Before the first ack _previousAck is -1, which is not a point on the wire's number line.
        // Anchoring at 0 there gives back exactly the reported sequence for the low half of the
        // range and a negative — harmlessly ignored as "already acked" — for a nonsensically high
        // one, which is the right answer for an ack that names a datagram never sent.
        int baseline = Math.Max(_previousAck, 0);
        int candidate = (baseline & ~0xFFFF) | wireSequence;

        if (candidate - baseline > 0x8000)
        {
            candidate -= 0x10000;
        }
        else if (baseline - candidate > 0x8000)
        {
            candidate += 0x10000;
        }

        return candidate;
    }

    /// <summary>Acks are cumulative: everything up to and including this can never need
    /// resending, so drop it from the cache. This is the ONLY place anything leaves the cache —
    /// evicting an un-acked datagram is precisely the bug that stalled the 1.18 MB burst.
    ///
    /// <para>Takes the RAW WIRE ushort, deliberately: the truncation is the client's, and the
    /// only safe place to undo it is here, where <see cref="_previousAck"/> says which 65,536-wide
    /// epoch the report belongs to. See <see cref="Unwrap"/>.</para>
    /// </summary>
    public void OnAck(ushort wireSequence)
    {
        int sequence = Unwrap(wireSequence);

        if (sequence <= _previousAck)
        {
            return;
        }

        // Before the eviction below deletes the send timestamp this reads.
        SampleRtt(sequence);

        for (int seq = _previousAck + 1; seq <= sequence; seq++)
        {
            if (_sendCache.Remove(seq, out byte[]? delivered))
            {
                // Counted at eviction, which is the only moment the client has PROVED it holds the
                // datagram. See TryFormatThroughput for why bytes-sent would be the wrong meter.
                BytesAcked += delivered.Length;
            }

            _sentAt.Remove(seq);
        }

        _previousAck = sequence;

        // The client has made progress, so re-arm the resend gate: anything still missing above
        // this point is now allowed to go out again. Without this a resend lost in flight could
        // never be retried and the session would stall in a different place.
        _resentThrough = _previousAck;

        // ⚠️ EVERY sequence's try count, not just the ones this ack evicted. The cumulative ack
        // advancing is the single best evidence there is that the client is alive and draining, and
        // a try count is only meaningful as "how long has this session been getting nowhere". Once
        // it is demonstrably getting somewhere, the count has nothing left to measure. This is what
        // makes it impossible for a busy-but-healthy session to accumulate its way to the stalled
        // branch — see MaxResendTries for the load-test run where it did exactly that.
        _resendTries.Clear();
    }

    /// <summary>
    /// Feeds one ack round-trip into the smoothed estimate that widens every resend timeout.
    ///
    /// <para>
    /// ⚠️ THE REASON THIS EXISTS. The resend timeout used to be a flat 250 ms, and at N=20 that
    /// produced a retransmission storm out of a link that was losing nothing at all: 501,378 of
    /// 551,568 datagrams redundant, 90.9%, with the bot's redundant count matching the server's
    /// timer-retransmit count EXACTLY and zero gap-resends (out/bot-multiclient-20260816). Twenty
    /// clients' bursts were serialised through one gate, so an ack could not physically return
    /// inside 250 ms; the server read that as loss and resent; the resends lengthened the queue the
    /// acks were stuck behind; and the timeout, being a constant, never noticed. A 600 ms-staggered
    /// N=5 run of the same build was 0% redundant, which is the proof the loss was imaginary and
    /// the feedback loop was the whole disease.
    /// </para>
    /// <para>
    /// A timeout derived from what the round trip is ACTUALLY costing right now closes that loop:
    /// when the server is slow, the deadline moves out with it, and the storm cannot start.
    /// </para>
    /// <para>
    /// Semantics mirror the reference. <c>soeserver.ts</c> case "Ack" computes
    /// <c>Date.now() - unAckData.get(seq) - currentEventLoopLag + _resendTimeout * resendCounter</c>
    /// and pushes it through <c>SOEClient.addPing</c>, which keeps the last
    /// <c>avgPingLen = 6</c> positive samples and takes their integer mean; <c>getResends</c> then
    /// tests <c>time + _resendTimeout + avgPing</c>. Two deliberate differences:
    /// </para>
    /// <list type="bullet">
    /// <item>The <c>+ _resendTimeout * resendCounter</c> term is kept, and it is kept for its
    /// INTENT rather than its arithmetic. In the reference it compensates for <c>unAckData</c>
    /// never being restamped on a resend; here <see cref="_sentAt"/> IS restamped, so the raw
    /// elapsed time is already measured from the latest transmission. What the term buys either way
    /// is the same thing, and it is the useful half: a sequence that needed retransmitting is
    /// evidence the current timeout is too tight, so it should raise the estimate, not leave it
    /// alone. Sampling only never-resent sequences (Karn) would be the textbook answer and would be
    /// blind to precisely the condition this is here to damp.</item>
    /// <item>There is no <c>currentEventLoopLag</c> subtraction. It has no counterpart here — that
    /// term is the reference correcting for its own single-threaded scheduler having been busy, and
    /// on this server that delay is real transit cost the sender genuinely has to wait out.</item>
    /// </list>
    /// </summary>
    private void SampleRtt(int ackedSequence)
    {
        // The reference samples only the sequence the ack NAMES, not the whole range it covers, and
        // so does this. Anything below it was covered by an earlier ack or arrived out of order;
        // measuring those would time the client's ack policy rather than the round trip.
        if (!_sentAt.TryGetValue(ackedSequence, out long sentAt))
        {
            return;
        }

        long sample = Environment.TickCount64 - sentAt
            + ((long)ResendTimeoutMs * _resendTries.GetValueOrDefault(ackedSequence));

        // `if (ping > 0)` in the reference's addPing. A zero is the loopback case and carries no
        // information; a negative would mean the clock moved.
        if (sample <= 0)
        {
            return;
        }

        _rttSamples[_rttCursor] = (int)Math.Min(sample, MaxRttEstimateMs);
        _rttCursor = (_rttCursor + 1) % RttSampleWindow;
        _rttSampleCount = Math.Min(_rttSampleCount + 1, RttSampleWindow);

        long total = 0;
        for (int i = 0; i < _rttSampleCount; i++)
        {
            total += _rttSamples[i];
        }

        _avgRttMs = (int)(total / _rttSampleCount);
    }

    /// <summary>
    /// How long a sequence on this stream may sit un-acked before the timer resends it, given how
    /// many times it has already been resent without the session making any ack progress.
    ///
    /// <para>
    /// Below the threshold this is the reference's <c>_resendTimeout + client.avgPing</c>. At and
    /// above it the sequence is not abandoned — see <see cref="MaxResendTries"/> — it is simply
    /// probed at a slower cadence, because whatever is wrong is not going to be fixed by asking
    /// four times a second.
    /// </para>
    /// </summary>
    private int ResendTimeoutFor(int tries) =>
        tries >= MaxResendTries ? StalledProbeIntervalMs : ResendTimeoutMs + _avgRttMs;

    /// <summary>
    /// The client reports OutOfOrder when it receives a sequence past the one it expects — it
    /// has spotted a hole. Requeue the exact cached bytes from the last thing it acked up to
    /// the sequence it just named.
    ///
    /// <para>
    /// ⚠️ Each missing sequence is requeued AT MOST ONCE per ack-epoch, which is not a detail.
    /// The client emits one OutOfOrder for every datagram it receives past the hole, so a 300-wide
    /// gap produces ~300 reports; resending the whole range on each of them — which is what this
    /// did — is ~90,000 datagrams of self-inflicted retransmission for 300 lost ones. That stayed
    /// invisible only because the broken ring cache made every one of those resends a no-op
    /// ("0 requeued"). Repairing the cache without also bounding this would have turned the stall
    /// into a flood, so the two belong in the same change.
    /// </para>
    /// <para>
    /// THE DIVISION OF LABOUR, decided once now that <see cref="CollectTimedOutResends"/> exists.
    /// The reference does not resend from OutOfOrder at all — its handler only records the
    /// sequence (<c>soeserver.ts</c> case "OutOfOrder":
    /// <c>client.outputStream.outOfOrder.add(...)</c>) and leaves every retransmission to the
    /// 250 ms timer. This server keeps the report as a FAST PATH and nothing more: it fills a
    /// known hole immediately instead of waiting out a timeout, which is worth keeping — the
    /// 19:0x log shows it recovering real gaps promptly (<c>24 requeued</c>, <c>34 requeued</c>).
    /// The timer owns CORRECTNESS; this owns latency. Where they disagree the timer wins, because
    /// it is the one that cannot miss.
    /// </para>
    /// <para>
    /// The gap-head "nudge" that used to live here has been RETIRED, and it is worth recording why
    /// rather than just deleting it. It was invented to provide liveness when there was no timer,
    /// and it could only ever resend ONE datagram — <c>_previousAck + 1</c>. In the 19:0x session
    /// the tail 2368..2378 was lost, so the nudge could at best re-send 2368 and never 2369..2378;
    /// it also fired only once per 32 reports, so it looked absent in the log even though lines
    /// 132, 5070, 5135, 5200, 5216 and 5281 are all it working exactly as written. One correct
    /// mechanism beats two partial ones, and the timer covers everything the nudge did.
    /// </para>
    /// </summary>
    public void OnOutOfOrder(ushort wireSequence)
    {
        // Raw wire ushort, same as OnAck — see Unwrap. Without this a post-wrap gap report reads
        // as a sequence from the previous epoch and is discarded as duplicate noise.
        int sequence = Unwrap(wireSequence);

        // Duplicate-receipt noise, not a gap report. A client that has already acked past this
        // sequence is telling us it received something it had seen before — there is no hole here
        // to fill, and the 19:0x log is 1,000+ lines of exactly this (reports for 2349..2366 while
        // acked through 2367). Answering it cost a log line and a pass over the cache every time
        // and could never send anything. Now it costs nothing and, importantly, says nothing:
        // the tail was invisible in that log partly because this noise buried it.
        if (sequence <= _previousAck)
        {
            return;
        }

        // The hole is BELOW the reported sequence: the client is telling us what it just received,
        // so it already has `sequence` itself and resending it would be pure waste. Coverage,
        // though, extends through `sequence` — everything up to and including it is now either
        // resent or known-delivered — which is what keeps the next report from re-sending it.
        int from = Math.Max(_previousAck + 1, _resentThrough + 1);
        int through = sequence - 1;
        int resent = 0;
        int missing = 0;

        for (int seq = from; seq <= through; seq++)
        {
            if (_sendCache.TryGetValue(seq, out byte[]? cached))
            {
                _retransmits.Enqueue(cached);
                resent++;
            }
            else
            {
                missing++;
            }
        }

        if (sequence > _resentThrough)
        {
            _resentThrough = sequence;
        }

        if (resent == 0 && missing == 0)
        {
            // Nothing this report asks for that has not already been sent since the last ack. The
            // timer will retry anything that stays unacknowledged, so there is deliberately no
            // second mechanism here — see the remarks about the retired nudge.
            return;
        }

        Console.WriteLine(
            $"[soe] gap resend {from}..{through}: {resent} requeued, {missing} not in cache "
                + $"({_sendCache.Count} held, acked through {_previousAck})");
    }
}
