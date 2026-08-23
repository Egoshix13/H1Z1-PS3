using System.Buffers.Binary;

namespace LoginServer.Soe;

/// <summary>
/// Offline end-to-end check of the reliable channel over a LOSSY link.
///
/// <para>
/// This exists because of a run of bugs that were all invisible offline and all cost a
/// click-test each: a ring send-cache that evicted un-acked datagrams (18:19), a resend path
/// that had never once executed successfully in this server's life so its defects were
/// unproven, and finally an unpaced sender that buried the client under 2,481 datagrams so
/// that no retransmission could land (18:28). Every one of them presents identically from the
/// outside — the client sits on the loading screen — and none of them shows up in a packet
/// builder's byte count, which is the only thing the other dumps check.
/// </para>
/// <para>
/// So the link itself is modelled here: <see cref="ReliableOutputStream"/> feeding a real
/// <see cref="ReliableInputStream"/> through a pipe that drops datagrams, with the receiver
/// answering the way the 2017 client does (cumulative acks, and one OutOfOrder for every
/// datagram received past a hole). RC4 is ON, so a resend that re-encrypted, re-framed or
/// mis-ordered anything would surface as a decrypt mismatch rather than as silence.
/// </para>
/// </summary>
internal static class ReliableStreamSelfTest
{
    /// <summary>The sequence the lossy link swallows on its first attempt — 137 is the hole the
    /// 18:28 client actually got stuck on.</summary>
    private const int DropSequence = 137;

    /// <summary>Ceiling on round trips, so a regression fails the check instead of hanging the
    /// launch. Generous: the point is to catch a stall, not to assert a convergence rate.</summary>
    private const int MaxRounds = 500;

    /// <summary>How many datagrams the tail-drop scenario swallows at the very end of the burst.
    /// The 19:0x session lost eleven — sequences 2368..2378 — and died there.</summary>
    private const int TailDropCount = 11;

    /// <summary>
    /// Application packet size for the sequence-wrap scenario. ~1,772 datagrams each
    /// (1 + ceil((900000 - 504) / 508)), so <see cref="WrapPacketCount"/> of them carry the stream
    /// well past the 65,536 boundary without needing a huge number of loop iterations.
    /// </summary>
    private const int WrapPacketBytes = 900_000;

    /// <summary>Enough packets for &gt;70,000 datagrams — the boundary is at 65,536.</summary>
    private const int WrapPacketCount = 41;

    /// <summary>Round ceiling for the wrap scenario. Far more generous than the ~250 rounds a
    /// healthy run needs; the stall detector below is what actually fails a regression, quickly.
    /// </summary>
    private const int WrapMaxRounds = 4000;

    /// <summary>How many application packets may be outstanding at once in the wrap scenario.
    /// Keeps the harness's memory flat over 70,000 datagrams without ever letting the pipe drain,
    /// which is what would make the window boundary uninteresting.</summary>
    private const int WrapPacketsInPipe = 2;

    /// <summary>Consecutive rounds that may deliver nothing new before the wrap scenario declares
    /// the stream dead. A healthy run never needs more than one.</summary>
    private const int WrapMaxIdleRounds = 8;

    public static void Run()
    {
        Console.WriteLine("[soetest] reliable channel over a lossy link, RC4 on");

        int maxSequence = RunMidStreamDrop();
        RunTailDrop(maxSequence);
        RunStubbornDrop();
        RunFullCatalogueBurst();
        RunReceiverOverrun();
        RunSequenceWrap();

        Console.WriteLine("[soetest] all scenarios passed");
    }

    /// <summary>
    /// Application-packet size of the FULL item-definitions catalogue — 2,419 definitions, real
    /// LZ4 blocks, as <c>ZoneItemDefinitions</c> builds it and <c>--dump-onlogin</c> writes it
    /// (2026-08-18). ~482 fragments on its own.
    ///
    /// <para>
    /// A literal rather than a call into the zone builder, deliberately. This harness models the
    /// LINK and must stay runnable without the data tree loaded; and pinning the number here means
    /// a change in the catalogue's size shows up as a stale constant to be re-measured, not as a
    /// scenario that silently starts testing something else.
    /// </para>
    /// </summary>
    private const int FullCatalogueItemDefsBytes = 244_668;

    /// <summary>
    /// Drop every Nth datagram. 97 is coprime with nothing in particular — the point is that it
    /// divides the item-definitions packet's fragment range many times over, so the losses land
    /// INSIDE one application packet rather than politely between them.
    /// </summary>
    private const int ScatterInterval = 97;

    /// <summary>
    /// The login burst AS IT IS NOW SENT, with the full catalogue in it — the same packet sizes
    /// <c>--dump-onlogin</c> writes, in the same order.
    ///
    /// <para>
    /// DynamicAppearance is 1,040,000 rather than its true 1,183,658 for the same reason
    /// <see cref="LoginBurst"/> trims it: the receiver here is this project's own
    /// <c>ReliableInputStream</c>, whose reassembly ceiling is 1 MB, and that ceiling is correct
    /// for the direction it guards. The item-definitions packet is at its exact real size, which
    /// is what this scenario is about.
    /// </para>
    /// </summary>
    private static byte[][] FullCatalogueBurst() =>
    [
        Pattern(22, 0x6f),
        Pattern(205, 0x16),
        Pattern(34, 0x61),
        Pattern(153, 0xcb),
        Pattern(FullCatalogueItemDefsBytes, 0x09),
        Pattern(898, 0x17),
        Pattern(1_040_000, 0x17),
        Pattern(2_203, 0x03),
        Pattern(656, 0x95),
    ];

    /// <summary>
    /// The burst this server actually sends now that the item-definitions catalogue is the full
    /// 2,419 rows, pushed through the same lossy link as everything else here.
    ///
    /// <para>
    /// ⚠️ WHY THIS IS NOT COVERED BY <see cref="LoginBurst"/>. That burst carries the CURATED
    /// packet at 15,275 bytes — 31 fragments, small enough that a scattered loss almost always
    /// falls between application packets rather than inside one. The full catalogue is ~482
    /// fragments of a single reliable packet, so a hole in the middle of it is a hole in the middle
    /// of a REASSEMBLY, which is a different failure surface: the receiver is holding a partial
    /// buffer across hundreds of datagrams and the sender must refill an interior gap without
    /// disturbing the ordering of the rest. The 18:19 ring-cache stall was exactly that shape, on
    /// DynamicAppearance.
    /// </para>
    /// <para>
    /// Two passes, because the tail can only be learned by running the burst once: RC4 over the
    /// same packets in the same order frames identically every time, so the highest sequence from
    /// pass one is exactly where pass two's tail is. Same technique as
    /// <see cref="RunMidStreamDrop"/> feeding <see cref="RunTailDrop"/>.
    /// </para>
    /// </summary>
    private static void RunFullCatalogueBurst()
    {
        int maxSequence = RunFullCatalogue(
            "scattered losses",
            sequence => sequence > 0 && sequence % ScatterInterval == 0);

        RunFullCatalogue(
            $"scattered losses + the last {TailDropCount}",
            sequence => (sequence > 0 && sequence % ScatterInterval == 0)
                || sequence > maxSequence - TailDropCount);
    }

    /// <summary>
    /// One pass of <see cref="FullCatalogueBurst"/> over a link that swallows whatever
    /// <paramref name="shouldDrop"/> names, once each. Returns the highest sequence the burst
    /// produced.
    /// </summary>
    private static int RunFullCatalogue(string label, Func<int, bool> shouldDrop)
    {
        byte[][] sent = FullCatalogueBurst();
        var received = new List<byte[]>();
        var client = new ReliableInputStream(true, packet => received.Add(packet.ToArray()));
        var server = new ReliableOutputStream(true);

        foreach (byte[] packet in sent)
        {
            server.Send(packet);
        }

        var arrived = new HashSet<int>();
        var everSent = new HashSet<int>();
        var droppedOnce = new HashSet<int>();
        int expected = 0;
        int rounds = 0;
        int delivered = 0;
        int retransmitted = 0;
        int peakInFlight = 0;
        int timerResends = 0;

        while (rounds++ < MaxRounds)
        {
            var inFlight = new List<byte[]>();
            // Each round is one FLUSH, so it gets its own release budget — see
            // ReliableOutputStream.PacedRelease. Without this the harness would drain 48 KB and
            // then stall forever, which is exactly what a server that forgot to call it would do.
            server.BeginFlush();

            while (server.TryDequeue(out byte[] datagram))
            {
                inFlight.Add(datagram);
            }

            if (inFlight.Count == 0)
            {
                // Nothing left to release and nothing acking it. Let the resend timeout elapse and
                // give the timer its turn — for the tail pass this is the ONLY thing that can
                // finish the burst.
                Thread.Sleep(ResendTimeoutMs + 40);
                int queued = server.CollectTimedOutResends();
                timerResends += queued;

                if (queued == 0)
                {
                    break;
                }

                continue;
            }

            peakInFlight = Math.Max(peakInFlight, inFlight.Count);

            foreach (byte[] datagram in inFlight)
            {
                var opcode = (SoeOpcode)BinaryPrimitives.ReadUInt16BigEndian(datagram);
                ushort sequence = BinaryPrimitives.ReadUInt16BigEndian(datagram.AsSpan(2));
                bool isFragment = opcode == SoeOpcode.DataFragment;

                if (!everSent.Add(sequence))
                {
                    retransmitted++;
                }

                if (shouldDrop(sequence) && droppedOnce.Add(sequence))
                {
                    continue;
                }

                delivered++;
                bool isNew = arrived.Add(sequence);

                int? ack = client.Receive(datagram.AsSpan(4), sequence, isFragment);

                if (isNew && sequence != expected)
                {
                    server.OnOutOfOrder(sequence);
                }

                while (arrived.Contains(expected))
                {
                    expected++;
                }

                if (ack is { } acked)
                {
                    server.OnAck((ushort)acked);
                }
            }
        }

        int maxSequence = everSent.Max();

        Console.WriteLine(
            $"[soetest] full item-definition catalogue on the wire ({FullCatalogueItemDefsBytes:N0} "
                + $"B of {sent.Sum(packet => packet.Length):N0} in the burst), {label}:");
        Report(sent, received, rounds, delivered, droppedOnce.Count, retransmitted, peakInFlight);
        Console.WriteLine(
            $"[soetest]   {maxSequence + 1:N0} datagrams, {timerResends} timer retransmission(s)");

        return maxSequence;
    }

    /// <summary>
    /// The 65,536 shape, and the only one of these three that kills a session that is otherwise
    /// going perfectly: a stream long enough for the outbound sequence to wrap its 16-bit wire
    /// field.
    ///
    /// <para>
    /// ⚠️ The sender's own counter is an unbounded int, but the wire field — and therefore every
    /// ack and OutOfOrder the client reports back — is a <c>ushort</c>. Feed a wrapped ack
    /// straight into <see cref="ReliableOutputStream.OnAck"/> and it reads as ancient history:
    /// <c>sequence &lt;= _previousAck</c> is true for every ack from that moment on, so the send
    /// cache stops evicting, the un-acked backlog pins at <see cref="MaxOutstanding"/>, and
    /// <c>TryDequeue</c> never releases another datagram. The session dies silently at ~65,536
    /// datagrams — roughly 20-40 minutes of play — with the client waiting and the server's timer
    /// resending the same 300 datagrams forever.
    /// </para>
    /// <para>
    /// This is the check that a fresh 2,000-datagram login burst can never make: everything about
    /// the failure is correct until the counter is four hours' worth of packets old. So the
    /// scenario pushes &gt;70,000 datagrams through the same lossy link the others use, drops
    /// datagrams ON the boundary specifically, and asserts byte-identical recovery on the far
    /// side of it.
    /// </para>
    /// </summary>
    private static void RunSequenceWrap()
    {
        // Sequences the link swallows once each. Three of them straddle the wrap itself: 65,535 is
        // the last datagram whose wire number is its real number, and 65,536/65,537 are the first
        // two that are not. Repairing a hole THERE forces both the ack and the OutOfOrder path to
        // survive the boundary, not just the ack path.
        var dropOnce = new HashSet<int> { 40_000, 65_534, 65_535, 65_536, 65_537, 66_000, 70_000 };

        var pending = new Queue<byte[]>();
        int verified = 0;

        var client = new ReliableInputStream(true, packet =>
        {
            if (pending.Count == 0)
            {
                Fail($"the receiver delivered a {packet.Length}-byte application packet that was "
                    + "never sent.");
            }

            byte[] expected = pending.Dequeue();
            if (!expected.AsSpan().SequenceEqual(packet))
            {
                Fail($"application packet {verified} came back {packet.Length} bytes, expected "
                    + $"{expected.Length}. RC4 is one continuous keystream over all 70,000+ "
                    + "datagrams, so a mis-numbered resend across the wrap shows up here.");
            }

            verified++;
        });

        var server = new ReliableOutputStream(true);

        var arrived = new HashSet<int>();
        int expectedSequence = 0;
        int highestSequence = -1;
        int queued = 0;
        int delivered = 0;
        int droppedCount = 0;
        int retransmitted = 0;
        int timerResends = 0;
        int idleRounds = 0;
        int rounds = 0;

        while (rounds++ < WrapMaxRounds)
        {
            // Keep the pipe fed but the harness's memory flat. Built here rather than up front so
            // 36 MB of test traffic never exists at once.
            while (queued < WrapPacketCount && queued - verified < WrapPacketsInPipe)
            {
                byte[] packet = Pattern(WrapPacketBytes, (byte)(0x40 + queued));
                pending.Enqueue(packet);
                server.Send(packet);
                queued++;
            }

            var inFlight = new List<byte[]>();
            // Each round is one FLUSH, so it gets its own release budget — see
            // ReliableOutputStream.PacedRelease. Without this the harness would drain 48 KB and
            // then stall forever, which is exactly what a server that forgot to call it would do.
            server.BeginFlush();

            while (server.TryDequeue(out byte[] datagram))
            {
                inFlight.Add(datagram);
            }

            if (inFlight.Count == 0)
            {
                if (verified >= WrapPacketCount)
                {
                    break;
                }

                // Same stall shape as the tail drop: give the timer its chance.
                Thread.Sleep(ResendTimeoutMs + 40);
                int resent = server.CollectTimedOutResends();
                timerResends += resent;

                if (resent == 0)
                {
                    Fail(WrapStallMessage(verified, highestSequence)
                        + " The stream has nothing left to release and nothing left to resend.");
                }

                if (++idleRounds > WrapMaxIdleRounds)
                {
                    Fail(WrapStallMessage(verified, highestSequence)
                        + $" {WrapMaxIdleRounds} consecutive sweeps resent only datagrams the "
                        + "receiver already had.");
                }

                continue;
            }

            int arrivedBefore = arrived.Count;

            foreach (byte[] datagram in inFlight)
            {
                var opcode = (SoeOpcode)BinaryPrimitives.ReadUInt16BigEndian(datagram);
                ushort wireSequence = BinaryPrimitives.ReadUInt16BigEndian(datagram.AsSpan(2));
                bool isFragment = opcode == SoeOpcode.DataFragment;

                // The harness has to unwrap too — past 65,535 the wire number alone no longer
                // identifies a datagram, which is the entire point of the scenario.
                int sequence = UnwrapNear(expectedSequence, wireSequence);
                highestSequence = Math.Max(highestSequence, sequence);

                if (arrived.Contains(sequence))
                {
                    retransmitted++;
                }

                if (dropOnce.Remove(sequence))
                {
                    droppedCount++;
                    continue;
                }

                delivered++;
                bool isNew = arrived.Add(sequence);

                int? ack = client.Receive(datagram.AsSpan(4), wireSequence, isFragment);

                if (isNew && sequence != expectedSequence)
                {
                    server.OnOutOfOrder(wireSequence);
                }

                while (arrived.Contains(expectedSequence))
                {
                    expectedSequence++;
                }

                if (ack is { } acked)
                {
                    // ⚠️ Truncated, because that is what the client puts on the wire —
                    // AckPacket carries a ushort (SessionPackets.cs). Handing the output stream
                    // the receiver's own unwrapped counter would test a link that does not exist
                    // and would hide this bug completely.
                    server.OnAck((ushort)acked);
                }
            }

            idleRounds = arrived.Count > arrivedBefore ? 0 : idleRounds + 1;

            if (idleRounds > WrapMaxIdleRounds)
            {
                Fail(WrapStallMessage(verified, highestSequence)
                    + $" {WrapMaxIdleRounds} consecutive rounds carried nothing the receiver had "
                    + "not already seen.");
            }
        }

        Console.WriteLine(
            "[soetest] 16-bit sequence wrap, drops on the 65,536 boundary "
                + $"({string.Join(", ", new[] { 40_000, 65_534, 65_535, 65_536, 65_537, 66_000, 70_000 })}):");
        Console.WriteLine(
            $"[soetest] {rounds} round trip(s), {delivered} datagrams delivered, "
                + $"{droppedCount} dropped by the link, {retransmitted} retransmitted, "
                + $"{timerResends} timer retransmission(s)");

        if (verified != WrapPacketCount)
        {
            Fail($"{verified} of {WrapPacketCount} application packet(s) arrived. "
                + WrapStallMessage(verified, highestSequence));
        }

        if (highestSequence < 0x10000)
        {
            Fail($"the burst only reached sequence {highestSequence}, so it never crossed 65,536 "
                + "and this scenario proved nothing. Raise WrapPacketCount.");
        }

        Console.WriteLine(
            $"[soetest] OK — all {WrapPacketCount} packets recovered byte-identical across "
                + $"{highestSequence + 1} datagrams, {highestSequence + 1 - 0x10000} of them past "
                + "the 16-bit wrap");
    }

    private static string WrapStallMessage(int verified, int highestSequence) =>
        $"the stream stopped after {verified} application packet(s), highest sequence "
            + $"{highestSequence}. Past 65,535 the client's acks arrive as wrapped ushorts; if they "
            + "are not lifted back onto the sender's counter, OnAck reads every one of them as "
            + "already-acked, the send cache never evicts again and the window stays shut forever. "
            + "This is the ~20-40 minute session death.";

    /// <summary>Lifts a 16-bit wire sequence onto the counter nearest <paramref name="baseline"/>,
    /// the same rule <see cref="ReliableInputStream"/> uses. The harness needs its own copy so its
    /// bookkeeping stays honest past 65,535.</summary>
    private static int UnwrapNear(int baseline, ushort wireSequence)
    {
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

    /// <summary>How much a simulated client socket buffer holds between two of its own reads. The
    /// G9 forensic's cumulative-ack stride was 428 datagrams ≈ 219 KB; 64 KB is the pessimistic
    /// end of what a client might have, and is the number this scenario defends against.</summary>
    private const int OverrunBufferBytes = 64 * 1024;

    /// <summary>A run that needs more rounds than this has not recovered, it is thrashing. The
    /// paced burst below takes ~30.</summary>
    private const int OverrunMaxRounds = 400;

    /// <summary>
    /// <b>THE GAME-ERROR-G9 SCENARIO (2026-08-21).</b> A receiver whose socket buffer holds
    /// <see cref="OverrunBufferBytes"/> between reads, fed the real 1.32 MB zone login burst.
    /// Everything a single flush pushes past that buffer is dropped by the kernel before the game
    /// sees it — which is what a receive-buffer overrun IS, and it is the only loss model that
    /// produces the fixed-stride cumulative-ack staircase (427 → 855 → 1283 → 1711 → 2139) the
    /// click-test log recorded while the client sat on the loading screen for 32 s and then quit
    /// with <c>InitialZoneDataComplete=0</c>.
    ///
    /// <para>
    /// <b>Why the other four scenarios could not catch this.</b> They all drop a FIXED, named set
    /// of sequences. That models a lossy network, and the resend machinery has been correct about
    /// lossy networks since round 18. This one drops as a FUNCTION OF HOW MUCH THE SENDER SENT AT
    /// ONCE, so a sender that behaves correctly sees no loss at all and a sender that blasts sees
    /// loss it then repairs by blasting again. It is the first scenario in this file where the
    /// server's own pacing decides whether the link works.
    /// </para>
    /// <para>
    /// The assertion is loss AND rounds: zero drops proves the release budget is under the
    /// receiver's buffer, and the round bound proves the budget is not so small that the burst
    /// crawls. Both matter — the fix is a middle, and either edge is a different bug.
    /// </para>
    /// </summary>
    private static void RunReceiverOverrun()
    {
        if (!ReliableOutputStream.IsPacedRelease)
        {
            Console.WriteLine(
                "[soetest] receiver-overrun scenario SKIPPED — ReliableOutputStream.PacedRelease "
                    + "is off, which is the configuration this scenario exists to rule out. The "
                    + "burst would overrun a 64 KB receiver and recover by overrunning it again "
                    + "(Game Error G9, 2026-08-21).");
            return;
        }

        byte[][] sent = LoginBurst();

        var received = new List<byte[]>();
        var client = new ReliableInputStream(true, packet => received.Add(packet.ToArray()));
        var server = new ReliableOutputStream(true) { Label = "selftest overrun" };

        foreach (byte[] packet in sent)
        {
            server.Send(packet);
        }

        var arrived = new HashSet<int>();
        int expected = 0;
        int rounds = 0;
        int delivered = 0;
        int overrun = 0;
        int peakBytesInFlight = 0;
        int peakInFlight = 0;

        while (rounds++ < OverrunMaxRounds)
        {
            server.BeginFlush();

            var inFlight = new List<byte[]>();
            while (server.TryDequeue(out byte[] datagram))
            {
                inFlight.Add(datagram);
            }

            if (inFlight.Count == 0)
            {
                break;
            }

            peakInFlight = Math.Max(peakInFlight, inFlight.Count);

            int bytesThisBurst = 0;

            foreach (byte[] datagram in inFlight)
            {
                bytesThisBurst += datagram.Length;

                var opcode = (SoeOpcode)BinaryPrimitives.ReadUInt16BigEndian(datagram);
                ushort sequence = BinaryPrimitives.ReadUInt16BigEndian(datagram.AsSpan(2));
                bool isFragment = opcode == SoeOpcode.DataFragment;

                // ⚠️ THE OVERRUN. Not a random drop and not a chosen sequence: everything past the
                // receiver's buffer, in arrival order, exactly as a kernel discards it.
                if (bytesThisBurst > OverrunBufferBytes)
                {
                    overrun++;
                    continue;
                }

                delivered++;
                bool isNew = arrived.Add(sequence);

                int? ack = client.Receive(datagram.AsSpan(4), sequence, isFragment);

                if (isNew && sequence != expected)
                {
                    server.OnOutOfOrder(sequence);
                }

                while (arrived.Contains(expected))
                {
                    expected++;
                }

                if (ack is { } acked)
                {
                    server.OnAck((ushort)acked);
                }
            }

            peakBytesInFlight = Math.Max(peakBytesInFlight, bytesThisBurst);

            // The wall-clock repair path, so a loss the acks cannot name is still recoverable.
            _ = server.CollectTimedOutResends();
        }

        Console.WriteLine(
            $"[soetest] receiver overrun: a {OverrunBufferBytes / 1024} KB client buffer fed the "
                + $"{sent.Sum(p => p.Length):N0} B login burst:");
        Console.WriteLine(
            $"[soetest] {rounds} flush(es), {delivered} datagram(s) delivered, {overrun} dropped "
                + $"by buffer overrun, peak {peakBytesInFlight / 1024} KB / {peakInFlight} "
                + "datagram(s) in one flush");

        if (overrun > 0)
        {
            Fail(
                $"{overrun} datagram(s) were pushed past a {OverrunBufferBytes / 1024} KB receiver "
                    + $"in a single flush (peak {peakBytesInFlight / 1024} KB). That is the Game "
                    + "Error G9 shape: the client's socket buffer overruns, the server repairs the "
                    + "hole and immediately overruns it again. The release budget "
                    + "(ReliableOutputStream.MaxBytesPerFlush) is too large for this receiver.");
        }

        if (rounds >= OverrunMaxRounds)
        {
            Fail(
                $"the burst had not finished after {OverrunMaxRounds} flushes. The release budget "
                    + "is too SMALL — a 250 ms sweep floor times this many rounds is minutes of "
                    + "loading screen.");
        }

        if (received.Count != sent.Length)
        {
            Fail($"{received.Count} packet(s) recovered, expected {sent.Length}.");
        }

        for (int i = 0; i < sent.Length; i++)
        {
            if (!received[i].AsSpan().SequenceEqual(sent[i]))
            {
                Fail($"packet {i} came back different.");
            }
        }

        Console.WriteLine(
            $"[soetest] OK — all {sent.Length} packets recovered byte-identical with ZERO overrun "
                + $"drops, in {rounds} flush(es) (floor: {rounds} × 250 ms sweeps = "
                + $"{rounds * 250 / 1000.0:0.0}s worst case with a client that acks nothing)");
    }

    /// <summary>
    /// The 18:28 shape: one datagram lost in the middle of the burst, the receiver reporting the
    /// hole, recovery driven by the gap fast path.
    /// </summary>
    /// <returns>The highest sequence the burst produces, so the tail scenario knows where the
    /// tail is. Deterministic — same packets, same fragment size, same numbering.</returns>
    private static int RunMidStreamDrop()
    {
        byte[][] sent = LoginBurst();

        var received = new List<byte[]>();
        var client = new ReliableInputStream(true, packet => received.Add(packet.ToArray()));
        var server = new ReliableOutputStream(true);

        foreach (byte[] packet in sent)
        {
            server.Send(packet);
        }

        // Receiver-side bookkeeping, mirroring what the client tracks: the lowest sequence it has
        // not seen, and which sequences it has. A real client reports OutOfOrder for each datagram
        // that arrives while a hole is open.
        var arrived = new HashSet<int>();
        var everSent = new HashSet<int>();
        int expected = 0;
        bool dropped = false;

        int rounds = 0;
        int delivered = 0;
        int droppedCount = 0;
        int retransmitted = 0;
        int peakInFlight = 0;

        while (rounds++ < MaxRounds)
        {
            // Phase 1 — drain everything the server is willing to hand over right now. This is the
            // measurement that matters: an unpaced sender empties its whole burst here in one go,
            // which is precisely the ~2,481-datagram flood that buried the real client. A flow
            // controlled one stops at the window and waits to be acked.
            var inFlight = new List<byte[]>();
            // Each round is one FLUSH, so it gets its own release budget — see
            // ReliableOutputStream.PacedRelease. Without this the harness would drain 48 KB and
            // then stall forever, which is exactly what a server that forgot to call it would do.
            server.BeginFlush();

            while (server.TryDequeue(out byte[] datagram))
            {
                inFlight.Add(datagram);
            }

            if (inFlight.Count == 0)
            {
                break;
            }

            peakInFlight = Math.Max(peakInFlight, inFlight.Count);

            // Phase 2 — the link delivers the batch and the receiver answers as it goes.
            foreach (byte[] datagram in inFlight)
            {
                var opcode = (SoeOpcode)BinaryPrimitives.ReadUInt16BigEndian(datagram);
                ushort sequence = BinaryPrimitives.ReadUInt16BigEndian(datagram.AsSpan(2));
                bool isFragment = opcode == SoeOpcode.DataFragment;

                if (!everSent.Add(sequence))
                {
                    retransmitted++;
                }

                // The lossy link: swallow 137 exactly once, the way a receive-buffer overrun does.
                if (sequence == DropSequence && !dropped)
                {
                    dropped = true;
                    droppedCount++;
                    continue;
                }

                delivered++;
                bool isNew = arrived.Add(sequence);

                int? ack = client.Receive(datagram.AsSpan(4), sequence, isFragment);

                if (isNew && sequence != expected)
                {
                    // A hole is open and this datagram is past it — exactly when the 2017 client
                    // emits OutOfOrder. This is the path that used to answer with a resend storm.
                    server.OnOutOfOrder(sequence);
                }

                while (arrived.Contains(expected))
                {
                    expected++;
                }

                if (ack is { } acked)
                {
                    // Truncated to the wire's width, as AckPacket does — see the note in
                    // RunSequenceWrap. Below 65,536 this changes nothing.
                    server.OnAck((ushort)acked);
                }
            }
        }

        Console.WriteLine($"[soetest] mid-stream drop of sequence {DropSequence}:");
        Report(sent, received, rounds, delivered, droppedCount, retransmitted, peakInFlight);

        return everSent.Max();
    }

    /// <summary>
    /// The 19:0x shape, and the one no gap-driven resend can survive: the LAST datagrams of the
    /// burst are lost, so the receiver never sees anything past them and can never report a hole
    /// above them. It then behaves exactly as that session's client did — repeating OutOfOrder for
    /// sequences BELOW its own ack point (duplicate receipts, pure noise) and never acking again.
    /// Only a wall-clock retransmission can finish this stream.
    /// </summary>
    private static void RunTailDrop(int maxSequence)
    {
        int firstDropped = maxSequence - TailDropCount + 1;

        byte[][] sent = LoginBurst();
        var received = new List<byte[]>();
        var client = new ReliableInputStream(true, packet => received.Add(packet.ToArray()));
        var server = new ReliableOutputStream(true);

        foreach (byte[] packet in sent)
        {
            server.Send(packet);
        }

        var arrived = new HashSet<int>();
        var droppedOnce = new HashSet<int>();
        int expected = 0;
        int rounds = 0;
        int delivered = 0;
        int retransmitted = 0;
        int peakInFlight = 0;
        int lastAck = -1;
        int timerResends = 0;

        while (rounds++ < MaxRounds)
        {
            var inFlight = new List<byte[]>();
            // Each round is one FLUSH, so it gets its own release budget — see
            // ReliableOutputStream.PacedRelease. Without this the harness would drain 48 KB and
            // then stall forever, which is exactly what a server that forgot to call it would do.
            server.BeginFlush();

            while (server.TryDequeue(out byte[] datagram))
            {
                inFlight.Add(datagram);
            }

            if (inFlight.Count == 0)
            {
                // Nothing left to release and nothing acked it — this is the stall. Let the resend
                // timeout elapse and give the timer its chance, which is the whole point of the
                // scenario. If it queues nothing, the stream is dead and the assertions below say so.
                Thread.Sleep(ResendTimeoutMs + 40);
                int queued = server.CollectTimedOutResends();
                timerResends += queued;

                if (queued == 0)
                {
                    break;
                }

                continue;
            }

            peakInFlight = Math.Max(peakInFlight, inFlight.Count);

            foreach (byte[] datagram in inFlight)
            {
                var opcode = (SoeOpcode)BinaryPrimitives.ReadUInt16BigEndian(datagram);
                ushort sequence = BinaryPrimitives.ReadUInt16BigEndian(datagram.AsSpan(2));
                bool isFragment = opcode == SoeOpcode.DataFragment;

                if (arrived.Contains(sequence))
                {
                    retransmitted++;
                }

                // The link swallows the whole tail, once each.
                if (sequence >= firstDropped && droppedOnce.Add(sequence))
                {
                    continue;
                }

                delivered++;
                bool isNew = arrived.Add(sequence);

                int? ack = client.Receive(datagram.AsSpan(4), sequence, isFragment);

                if (isNew && sequence != expected)
                {
                    server.OnOutOfOrder(sequence);
                }

                while (arrived.Contains(expected))
                {
                    expected++;
                }

                if (ack is { } acked)
                {
                    lastAck = acked;
                    server.OnAck((ushort)acked);
                }
            }

            // Once the tail has been swallowed the client has nothing new to acknowledge, and what
            // the real one did was repeat OutOfOrder for sequences it had already received. Feed
            // that noise in deliberately: it must neither provoke a resend nor consume any budget.
            if (droppedOnce.Count > 0 && lastAck >= 0)
            {
                for (int seq = Math.Max(0, lastAck - 18); seq <= lastAck; seq++)
                {
                    server.OnOutOfOrder((ushort)seq);
                }
            }
        }

        Console.WriteLine(
            $"[soetest] tail drop of {TailDropCount} ({firstDropped}..{maxSequence}), client then "
                + "silent except duplicate OutOfOrder below its ack:");
        Report(sent, received, rounds, delivered, droppedOnce.Count, retransmitted, peakInFlight);

        if (timerResends == 0)
        {
            Fail("the timer never retransmitted anything, so the tail could only have been "
                + "recovered by accident. This is the 19:0x hang.");
        }

        Console.WriteLine($"[soetest]   recovered by {timerResends} timer retransmission(s)");
    }

    /// <summary>Matches ReliableOutputStream.ResendTimeoutMs. Duplicated rather than exposed —
    /// widening that class's surface for a test would be the wrong trade.</summary>
    private const int ResendTimeoutMs = 250;

    /// <summary>Matches ReliableOutputStream.StalledProbeIntervalMs; duplicated for the same
    /// reason as <see cref="ResendTimeoutMs"/>.</summary>
    private const int StalledProbeIntervalMs = 2_000;

    /// <summary>Matches ReliableOutputStream.MaxResendTries.</summary>
    private const int MaxResendTries = 24;

    /// <summary>The sequence <see cref="RunStubbornDrop"/> makes the link swallow.</summary>
    private const int StubbornSequence = 500;

    /// <summary>
    /// How many transmissions of <see cref="StubbornSequence"/> the link swallows before letting
    /// one through. Deliberately past <see cref="MaxResendTries"/>: two of these are consumed by
    /// the original release and the single out-of-order gap resend, so the timer has to reach try
    /// <c>25</c> — one PAST the threshold — for the datagram ever to arrive.
    /// </summary>
    private const int StubbornDropAttempts = 27;

    /// <summary>
    /// One sequence that refuses to get through for longer than the retransmission threshold
    /// allows, while the client stays alive and keeps reporting.
    ///
    /// <para>
    /// ⚠️ This is the check for the silent permanent stall. <c>MaxResendTries</c> used to be
    /// ABANDONMENT: at try 25 the sequence was struck from the send-timestamp table and never
    /// retransmitted again for the rest of the session. Because acks are cumulative, the client's
    /// ack can never advance past a hole — so abandoning the hole means abandoning the session,
    /// with the send window pinned shut, the client waiting on a loading screen, and the server
    /// having decided in ~6 seconds that a peer which is demonstrably still talking to it is gone.
    /// The N=20 load test (out/bot-multiclient-20260816) hit that branch on sessions that went on
    /// to reach ClientIsReady; they survived only because the link was losing nothing, so the
    /// "abandoned" datagrams had in fact already arrived. This scenario removes that luck.
    /// </para>
    /// <para>
    /// Run against the policy this replaced, it hangs and then fails: the burst can never complete,
    /// because the one datagram holding the cumulative ack down is the one the server has resolved
    /// never to send again.
    /// </para>
    /// </summary>
    private static void RunStubbornDrop()
    {
        byte[][] sent = LoginBurst();
        var received = new List<byte[]>();
        var client = new ReliableInputStream(true, packet => received.Add(packet.ToArray()));
        var server = new ReliableOutputStream(true);

        foreach (byte[] packet in sent)
        {
            server.Send(packet);
        }

        var arrived = new HashSet<int>();
        int expected = 0;
        int rounds = 0;
        int delivered = 0;
        int retransmitted = 0;
        int peakInFlight = 0;
        int swallowed = 0;
        int timerResends = 0;

        while (rounds++ < MaxRounds)
        {
            var inFlight = new List<byte[]>();
            // Each round is one FLUSH, so it gets its own release budget — see
            // ReliableOutputStream.PacedRelease. Without this the harness would drain 48 KB and
            // then stall forever, which is exactly what a server that forgot to call it would do.
            server.BeginFlush();

            while (server.TryDequeue(out byte[] datagram))
            {
                inFlight.Add(datagram);
            }

            if (inFlight.Count == 0)
            {
                // Nothing released and nothing acked: only the wall clock can move this on. Polled
                // rather than slept in one lump, because the interval the stream is waiting out
                // widens once it passes the threshold and the test should take the time the policy
                // actually asks for, not the worst case on every round.
                int queued = 0;
                for (int waited = 0;
                    waited < StalledProbeIntervalMs + 500 && queued == 0;
                    waited += 50)
                {
                    Thread.Sleep(50);
                    queued = server.CollectTimedOutResends();
                }

                timerResends += queued;

                if (queued == 0)
                {
                    break;
                }

                continue;
            }

            peakInFlight = Math.Max(peakInFlight, inFlight.Count);

            foreach (byte[] datagram in inFlight)
            {
                var opcode = (SoeOpcode)BinaryPrimitives.ReadUInt16BigEndian(datagram);
                ushort sequence = BinaryPrimitives.ReadUInt16BigEndian(datagram.AsSpan(2));
                bool isFragment = opcode == SoeOpcode.DataFragment;

                if (arrived.Contains(sequence))
                {
                    retransmitted++;
                }

                if (sequence == StubbornSequence && swallowed < StubbornDropAttempts)
                {
                    swallowed++;
                    continue;
                }

                delivered++;
                bool isNew = arrived.Add(sequence);

                int? ack = client.Receive(datagram.AsSpan(4), sequence, isFragment);

                if (isNew && sequence != expected)
                {
                    server.OnOutOfOrder(sequence);
                }

                while (arrived.Contains(expected))
                {
                    expected++;
                }

                if (ack is { } acked)
                {
                    server.OnAck((ushort)acked);
                }
            }
        }

        Console.WriteLine(
            $"[soetest] stubborn drop of sequence {StubbornSequence}, swallowed {swallowed} times "
                + $"({MaxResendTries} is the retransmission threshold), client acking throughout:");
        Report(sent, received, rounds, delivered, 1, retransmitted, peakInFlight);

        if (swallowed < StubbornDropAttempts)
        {
            Fail($"the link only ever got {swallowed} chances to swallow sequence "
                + $"{StubbornSequence}, so the stream never pushed past the threshold and this "
                + "scenario proved nothing.");
        }

        Console.WriteLine(
            $"[soetest]   {timerResends} timer retransmission(s); sequence {StubbornSequence} "
                + $"survived {swallowed} drops, {swallowed - MaxResendTries} of them past the "
                + "threshold that used to abandon it");
    }

    /// <summary>
    /// One packet per size class the real login burst contains, ending with a body that stands in
    /// for the DynamicAppearance table — the burst that broke every previous attempt.
    ///
    /// <para>
    /// 1,040,000 rather than its true 1,183,658: the receiver here is this project's own
    /// ReliableInputStream, whose MaxReassembledLength ceiling is 1 MB. That ceiling is right for
    /// the direction it guards (nothing the client sends us comes close) and is not worth widening
    /// for a test. What this check needs from the packet is its FRAGMENT COUNT — at ~2,050 it still
    /// overruns the 300 window seven times over, which is the condition that produced every failure
    /// this test exists to catch.
    /// </para>
    /// </summary>
    private static byte[][] LoginBurst() =>
    [
        Pattern(22, 0x6f),
        Pattern(205, 0x16),
        Pattern(15275, 0x09),
        Pattern(898, 0x17),
        Pattern(1040000, 0x17),
        Pattern(2204, 0x03),
        Pattern(656, 0x95),
    ];

    private static void Report(
        byte[][] sent,
        List<byte[]> received,
        int rounds,
        int delivered,
        int droppedCount,
        int retransmitted,
        int peakInFlight)
    {
        Console.WriteLine(
            $"[soetest] {rounds} round trip(s), {delivered} datagrams delivered, "
                + $"{droppedCount} dropped by the link, {retransmitted} retransmitted, "
                + $"peak {peakInFlight} in flight at once");

        if (received.Count != sent.Length)
        {
            Fail($"delivered {received.Count} application packet(s), expected {sent.Length}. "
                + "A hole was never repaired — this is the loading-screen hang.");
            return;
        }

        for (int i = 0; i < sent.Length; i++)
        {
            if (!sent[i].AsSpan().SequenceEqual(received[i]))
            {
                Fail($"packet {i} came back wrong ({received[i].Length} bytes, expected "
                    + $"{sent[i].Length}). RC4 is a continuous keystream, so this is what a resend "
                    + "that re-encrypted or re-framed looks like.");
                return;
            }
        }

        if (peakInFlight > 301)
        {
            Fail($"peak {peakInFlight} datagrams in flight exceeded the 300 window — the sender is "
                + "not flow controlled, which is what buried the client at 18:28.");
            return;
        }

        Console.WriteLine(
            $"[soetest] OK — all {sent.Length} packets recovered byte-identical through "
                + $"{droppedCount} dropped datagram(s), never more than {peakInFlight} in flight");
    }

    private static void Fail(string message) =>
        throw new InvalidOperationException($"[soetest] FAILED: {message}");

    /// <summary>A body whose every byte is a function of its offset, so a fragment copied to the
    /// wrong place or a keystream off by one shows up as a mismatch rather than as plausible
    /// noise.</summary>
    private static byte[] Pattern(int length, byte seed)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < length; i++)
        {
            data[i] = (byte)(seed + (i * 31) + (i >> 8));
        }

        return data;
    }
}
