using LoginServer.Soe;

namespace LoginServer.Zone;

/// <summary>
/// ROUND 29 (r29-scale) — admission control on the ZONE LOGIN BURST.
///
/// <para>
/// Every zone login pushes <c>ZoneOnLogin.Build</c> into the client's reliable stream, and since
/// round 28 that burst carries the reference implementation's captured 6,625,396-byte DynamicAppearance table
/// (<see cref="ZoneDynamicAppearance.CapturedAppearanceTable"/>) — ~7.0 MB and ~13,700 SOE
/// datagrams per join, measured, not assumed (N=5: 34,859,944 zone bytes / 5 sessions,
/// <c>out\wave20260822-r29\scale\runs\b-n5\stats.txt</c>).
/// </para>
///
/// <para>
/// 150 of those at once is ~1.05 GB and ~2.1 M datagrams. It is not the CPU that breaks — the
/// baseline ladder measured a 138 % peak of ONE core at N=150 — it is that every unacked
/// datagram is held for resend, so 150 concurrent 7 MB streams is ~1 GB of live byte arrays AND
/// a resend timer walking all of it. Baseline, measured this round:
/// </para>
/// <list type="bullet">
/// <item>N=150 spread 250, stagger 200 ms: 150/150 ready, last 53.6 s, 10.6 % redundant,
///   251,318 timer retransmits, RSS peak 913 MB.</item>
/// <item>N=150 stagger 0 (join storm): <b>89.8 % redundant</b>, 531,361 timer retransmits,
///   RSS peak 1,450 MB. Nothing was lost — the acks were simply later than the resend timer,
///   and every resend lengthened the queue the acks were stuck behind.</item>
/// </list>
///
/// <para>
/// The fix is the oldest one in networking: do not start more work than the link can finish.
/// At most <see cref="MaxInFlight"/> clients stream their login burst at a time; the rest are
/// held at the LoginReply — which they have already received, so the client is connected and
/// waiting, not disconnected — and released, whole and in order, by the transport sweep as
/// slots free.
/// </para>
///
/// <para>
/// <b>The byte order of an individual client is unchanged.</b> The burst is stored RAW (exactly
/// what <c>ZoneOnLogin.Build</c> returned) and released as one list through the same
/// <c>ZonePacketHandler.PushTo</c> that every other server-initiated burst uses, so
/// <c>ZoneAbilities.FollowLoadout</c> runs exactly once on it either way. What changes is only
/// the WALL-CLOCK INSTANT at which the first datagram of that burst leaves — the same class of
/// change as round 21's paced release.
/// </para>
///
/// <para>
/// A held client is never held for ever: <see cref="MaxHoldMs"/> is a floor under the worst case,
/// and a slot occupied by a session that has stopped talking is reclaimed by the same idle rule
/// the transport reaper uses.
/// </para>
/// </summary>
internal static class ZoneJoinAdmission
{
    /// <summary>
    /// OFF-SWITCH. <c>false</c> restores round 28 exactly: every login burst is queued into the
    /// client's stream the instant the LoginRequest is handled, which is what the baseline ladder
    /// above measured.
    /// </summary>
    internal const bool JoinAdmissionControl = true;

    /// <summary>
    /// How many appearance-table sends may be in flight at once. Eight × ~7 MB is ~56 MB of live
    /// resend cache, which is the size the N=50 rung ran at (RSS peak 516 MB, 2.0 % redundant,
    /// last ready 21.6 s) — the largest rung that was comfortable in every column.
    /// </summary>
    internal const int MaxInFlight = 8;

    /// <summary>
    /// A join counts as finished when the client's unacked backlog falls to this. Not zero: a
    /// live client always has a few datagrams in flight, and waiting for exactly zero would idle
    /// a slot for a whole round trip. 64 × 512 B ≈ 32 KB, well under one paced flush.
    /// </summary>
    internal const int DrainedPending = 64;

    /// <summary>Reclaim a slot from a session that has said nothing for this long — it is either
    /// gone or about to be reaped, and either way it must not hold the queue.</summary>
    internal const int SlotIdleMs = 20_000;

    /// <summary>Never hold a waiting client longer than this, whatever the queue is doing. A
    /// client that is admitted late still loads; a client held for ever never does.</summary>
    internal const int MaxHoldMs = 90_000;

    /// <summary><see cref="JoinAdmissionControl"/> as a runtime value. A <c>const</c> read in an
    /// <c>if</c> is folded away by the compiler, which then warns CS0162 about the branch it just
    /// deleted — and this project builds warning-clean. Same device as
    /// <c>ReliableOutputStream.IsPacedRelease</c>.</summary>
    private static readonly bool Enabled = JoinAdmissionControl;

    private static readonly object Gate = new();

    private static readonly List<ZoneSession> InFlight = [];

    private static readonly List<Waiting> Queue = [];

    private static long _admittedImmediately;

    private static long _held;

    private static long _released;

    private static long _peakQueue;

    private static long _lastCensusAt;

    /// <summary>How often the census line is printed from the sweep. One line per ten seconds is
    /// free, and it is the only way a quiet load run can show that admission engaged.</summary>
    private const int CensusIntervalMs = 10_000;

    private sealed class Waiting(ZoneSession session, List<byte[]> burst, long queuedAt)
    {
        public ZoneSession Session { get; } = session;

        public List<byte[]> Burst { get; } = burst;

        public long QueuedAt { get; } = queuedAt;
    }

    /// <summary>
    /// Offers a freshly built login burst for immediate send. Returns <c>true</c> when the caller
    /// should send it now (the round-28 path, byte for byte); <c>false</c> when it has been taken
    /// and will be pushed by <see cref="OnSweep"/> as soon as a slot frees.
    /// </summary>
    /// <param name="rawBurst">EXACTLY what <c>ZoneOnLogin.Build</c> returned — no
    /// <c>FollowLoadout</c>, no tunnelling. The release path applies both, once.</param>
    internal static bool TryAdmit(ZoneSession session, List<byte[]> rawBurst)
    {
        if (!Enabled)
        {
            return true;
        }

        lock (Gate)
        {
            // A relogin on a live session (the handler allows one) must not occupy two slots and
            // must not leave a stale burst queued behind it.
            InFlight.RemoveAll(s => ReferenceEquals(s, session));
            Queue.RemoveAll(w => ReferenceEquals(w.Session, session));

            ReclaimLocked(Environment.TickCount64);

            if (InFlight.Count < MaxInFlight)
            {
                InFlight.Add(session);
                _admittedImmediately++;
                return true;
            }

            Queue.Add(new Waiting(session, rawBurst, Environment.TickCount64));
            _held++;
            _peakQueue = Math.Max(_peakQueue, Queue.Count);

            if (Log.IsNormal)
            {
                Console.WriteLine(
                    $"[SCALE] join held: {session.Remote} is #{Queue.Count} in the queue "
                        + $"({InFlight.Count} appearance-table send(s) in flight, cap {MaxInFlight})");
            }

            return false;
        }
    }

    /// <summary>Drops a session out of both structures. Called when a zone session ends so a slot
    /// is never leaked to a client that is gone.</summary>
    internal static void Forget(ZoneSession session)
    {
        if (!Enabled)
        {
            return;
        }

        lock (Gate)
        {
            InFlight.RemoveAll(s => ReferenceEquals(s, session));
            Queue.RemoveAll(w => ReferenceEquals(w.Session, session));
        }
    }

    /// <summary>
    /// The transport's 250 ms wall-clock tick. Runs INSIDE <c>SoeServer._gate</c> and before the
    /// sweep's per-session flush, so anything released here goes out on this same sweep.
    /// </summary>
    internal static void OnSweep()
    {
        if (!Enabled)
        {
            return;
        }

        List<Waiting>? release = null;

        lock (Gate)
        {
            long now = Environment.TickCount64;
            ReclaimLocked(now);

            while (Queue.Count > 0
                && (InFlight.Count < MaxInFlight || now - Queue[0].QueuedAt > MaxHoldMs))
            {
                Waiting next = Queue[0];
                Queue.RemoveAt(0);
                InFlight.Add(next.Session);
                _released++;
                (release ??= []).Add(next);
            }
        }

        // The census, every ten seconds, at EVERY log level. The per-join lines above are
        // Log.IsNormal-guarded and a load run is always quiet, which left no way to tell from a
        // run's log whether admission had engaged at all.
        long tick = Environment.TickCount64;
        if (tick - _lastCensusAt >= CensusIntervalMs)
        {
            _lastCensusAt = tick;
            Console.WriteLine(Census());
        }

        if (release is null)
        {
            return;
        }

        foreach (Waiting w in release)
        {
            if (Log.IsNormal)
            {
                Console.WriteLine(
                    $"[SCALE] join released: {w.Session.Remote} after "
                        + $"{Environment.TickCount64 - w.QueuedAt} ms held");
            }

            // The same push every other server-initiated burst uses: FollowLoadout, tunnel,
            // RequestFlush. Applied exactly once, to the raw list, in the original order.
            ZonePacketHandler.PushTo(w.Session, w.Burst);
        }
    }

    /// <summary>Frees slots whose client has drained its burst, or has stopped talking. Caller
    /// holds <see cref="Gate"/>.</summary>
    private static void ReclaimLocked(long now)
    {
        InFlight.RemoveAll(s =>
            s.Soe.Output.Pending <= DrainedPending || now - s.Soe.LastInboundAt > SlotIdleMs);
    }

    /// <summary>One line for the report and for a click test's log. Safe to call any time.</summary>
    internal static string Census()
    {
        lock (Gate)
        {
            return Enabled
                ? $"[SCALE] join admission ON: cap {MaxInFlight} in flight, drained<={DrainedPending}, "
                    + $"hold<={MaxHoldMs}ms — {_admittedImmediately} straight through, {_held} held, "
                    + $"{_released} released, peak queue {_peakQueue}, {InFlight.Count} in flight now"
                : "[SCALE] join admission OFF (round-28 behaviour: every login burst starts at once)";
        }
    }
}
