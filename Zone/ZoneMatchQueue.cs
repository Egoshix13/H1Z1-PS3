using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// Per-session state for the menu match queue. One instance hangs off
/// <see cref="ZoneSession.Queue"/>.
/// </summary>
internal sealed class MatchQueueState
{
    internal enum QueuePhase
    {
        /// <summary>The player has not pressed PLAY.</summary>
        None,

        /// <summary>PLAY pressed, <c>a7 08</c> heartbeats going out, no match offered yet.</summary>
        Searching,

        /// <summary><c>a7 04</c> sent — the client is showing "Joining match in N seconds" with
        /// Accept/Decline and we are waiting for the second <c>ed</c>.</summary>
        Offered,

        /// <summary>Accepted; the transfer burst has gone out. Terminal.</summary>
        Admitted,
    }

    public QueuePhase Phase { get; set; } = QueuePhase.None;

    /// <summary>u32[0] of the <c>ed</c> request — the destination world/server id. The reference
    /// echoes this back in <c>ee</c>; the capture's value is 2 and the client's own log says
    /// "transferred to server 2".</summary>
    public uint WorldId { get; set; } = 1;

    /// <summary>How many <c>ed</c> PlayerWorldTransferRequests this session has sent. The client
    /// sends TWO per successful join (click, then accept) and up to six when the server is silent.</summary>
    public int RequestCount { get; set; }

    public DateTime SearchStartedAt { get; set; }

    public DateTime LastHeartbeatAt { get; set; }

    public DateTime OfferedAt { get; set; }

    public void Reset()
    {
        Phase = QueuePhase.None;
        WorldId = 1;
        RequestCount = 0;
        SearchStartedAt = default;
        LastHeartbeatAt = default;
        OfferedAt = default;
    }
}

/// <summary>
/// <b>The retail KOTK menu queue — the "Joining match in 10 seconds / Accept / Decline" dialog —
/// in front of our existing in-place world transfer.</b>
///
/// <para>
/// Everything here is the <c>0xa7</c> LoginBase family, decoded from the captured reference server capture
/// (<c>out/wave20260820/menu_lobby_flow.md</c> §3, three byte-identical repeats). Those sub-opcodes
/// are named <b>nowhere</b> — not in <c>registrations.json</c>, not in any <c>ClientProtocol_1087</c>
/// port, not in the Ghidra KB. The capture is the only source, which is why every byte below is
/// pasted from it rather than derived.
/// </para>
///
/// <para><b>The reference sequence, all PROVEN</b> (menu_lobby_flow.md §1, t 23.0 → 28.9):</para>
/// <code>
/// c2s  ed 02 00 00 00 …(22 B)        PlayerWorldTransferRequest   &lt;- the PLAY click
/// s2c  a7 08 …(59 B) × 1 Hz          queue status heartbeat
/// s2c  a7 04 | u32 10 | u8 0 (7 B)   "Joining match in 10 seconds", cancel = 0   ★
/// c2s  ed 02 … (identical 22 B)      PlayerWorldTransferRequest   &lt;- the ACCEPT
/// s2c  a7 0a …(48 B)                 phase marker (meaning UNKNOWN)
/// s2c  ee 02 00 00 00 (5 B)          PlayerWorldTransferReply, ECHOING world id 2
/// s2c  a7 0d …(168 B)                REDIRECT to a second gateway — WE DO NOT SEND THIS
/// s2c  dd 03 "KotK_Loading"          the loading sting
/// </code>
///
/// <para>
/// <b>What we deliberately do NOT adopt: <c>a7 0d</c>.</b> The reference joins a match by tearing
/// down udp/1118 and standing up a whole new SOE + gateway session on udp/1119 with a ticket handed
/// to it in that packet. Ours transfers <b>in place</b> on one connection
/// (<see cref="ZoneWorldTransfer"/>), which reaches the same world and is the shape this server has
/// been click-proven with. The queue sits in FRONT of that; the handoff itself is unchanged.
/// (menu_gap_list.md §0.1 flags the two-gateway split as `ARCH` — a separate decision, not this
/// wave's.)
/// </para>
///
/// <para>
/// <b>The bug this fixes.</b> menu_gap_list.md row 2.6: the client sends <c>ed</c> twice per join
/// and our handler treated the first one as the whole transfer, so the accept dialog never existed
/// and the second <c>ed</c> re-ran the entire transfer burst into a client that was already zoning.
/// Now the first <c>ed</c> opens the queue and the second one is the ACCEPT that admits.
/// </para>
///
/// <para>
/// <b>Oracle for a click-test</b> (menu_gap_list.md §2.3, the client's own <c>9b 05</c> UIEvents —
/// the menu-parity agent is adding the general <c>[UI]</c> logging; this file logs only its own
/// three lines to avoid duplicating it): after <c>a7 04</c> the client must open
/// <c>TransferQueueWindow</c>, and after the accept it must close all six menu windows and open
/// <c>PostTransferCharacterWindow</c>.
/// </para>
/// </summary>
internal static class ZoneMatchQueue
{
    /// <summary>
    /// <b>OFF-SWITCH.</b> False restores the pre-wave behaviour exactly: the first <c>ed</c>
    /// transfers immediately, with no heartbeat, no offer and no accept step. Flip it if the accept
    /// dialog never appears and the player is left stranded in the menu — though
    /// <see cref="AutoAdmitOnOfferTimeout"/> is the belt-and-braces that should make that
    /// impossible.
    /// </summary>
    internal static readonly bool Enabled = true;

    /// <summary>
    /// Seconds of <c>a7 08</c> heartbeat between the PLAY click and the <c>a7 04</c> offer. The
    /// capture measures <b>3.05 s</b> (first <c>ed</c> at t 23.023, <c>a7 04</c> at t 26.074, with
    /// heartbeats at 23.096 / 24.098 / 25.075), which is the reference's real matchmaking latency
    /// rather than a designed constant — but reproducing it gives the client the same
    /// "searching…" beat retail has, so it is kept.
    /// </summary>
    /// <summary>An <c>ed</c> received while still Searching (before <c>a7 04</c>) is treated as
    /// the client's PLAY retry and ignored; only an <c>ed</c> after the offer admits. Capture order:
    /// PLAY ed -> a7 08 x3 -> a7 04 -> ACCEPT ed -> transfer (capture-parity-report.md, t 13.2-16.9).
    /// OFF = the pre-round-29 "admitting anyway" behaviour (click-proven to strand the client at
    /// the menu position, 2026-08-22 11:32).</summary>
    internal const bool AcceptOnlyAfterOffer = true;

    private const int SearchSeconds = 3;

    /// <summary>
    /// The <c>time</c> field of <c>a7 04</c>. <b>Field-proven by the client's own log line</b> in
    /// the very next datagram: <c>HandlePostQueueNotify: Calling
    /// UI_EVENT(EVENT_SERVER_QUEUE_EXIT), time 10, cancel 0</c>. It is the countdown the
    /// Accept/Decline dialog shows ("Joining match in 10 seconds." —
    /// <c>out/reference_stills/lobby_01_match_ready_accept.png</c>).
    /// </summary>
    private const uint OfferSeconds = 10;

    /// <summary>
    /// The <c>cancel</c> field of <c>a7 04</c>. 0 is the captured value and the one the client
    /// logged. <c>1</c> is the obvious "queue cancelled / dismiss the dialog" value and is
    /// <b>INFERRED, never observed</b> — nothing here sends it.
    /// </summary>
    private const byte OfferNotCancelled = 0;

    /// <summary>
    /// <b>The stranding guard.</b> If the client never sends its second <c>ed</c> within this many
    /// seconds of the offer, admit it anyway.
    ///
    /// <para>
    /// It exists because the whole queue is UNPROVEN <i>as a server-side flow</i>: the bytes are the
    /// reference's, but nothing has yet confirmed that OUR client, on OUR single connection, shows
    /// the Accept dialog and answers it. If it does not, the player would press PLAY and sit in the
    /// menu forever — a strictly worse outcome than the pre-wave instant transfer. This makes the
    /// worst case "PLAY took 15 seconds" instead. Two seconds past the client's own 10-second
    /// dialog timeout.
    /// </para>
    /// </summary>
    private const int AutoAdmitSeconds = 12;

    /// <summary>See <see cref="AutoAdmitSeconds"/>. Turning this off makes the accept mandatory.</summary>
    internal static readonly bool AutoAdmitOnOfferTimeout = true;

    /// <summary>
    /// Handles <c>ed</c> PlayerWorldTransferRequest. <paramref name="inner"/> is the whole 22-byte
    /// body including the opcode.
    ///
    /// <para>
    /// <b>The body layout</b> (menu_lobby_flow.md §2.1, byte-identical across all 12 occurrences in
    /// the capture): <c>ed | u32 worldId | u32 0 | u32 0 | u32 0 | u8 1 | u32 1</c>. Only
    /// <c>u32[0]</c> is PROVEN as to meaning — the client's own log in the same datagram says
    /// "transferred to server <b>2</b>" and the dword is 2. The rest of the split is INFERRED (all
    /// zeros but two <c>01</c>s, so nothing can confirm it) and nothing here reads it.
    /// </para>
    /// </summary>
    /// <param name="now">
    /// <b>ROUND 23 (r23-match-offer-fix) — the queue's clock is now INJECTED, and this parameter is
    /// the whole of the fix.</b> <c>default</c> means "read the wall clock", which is what the one
    /// production call site (<c>ZonePacketHandler</c>'s <c>0xed</c> case) passes, so nothing on the
    /// wire changes.
    ///
    /// <para>
    /// It used to stamp <c>SearchStartedAt = DateTime.UtcNow</c> unconditionally while
    /// <see cref="OnSweep"/> measured the same deadline against the <c>now</c> it was HANDED. In
    /// production the two are the same clock to within a sweep, so the offer always fired. In
    /// <c>--selftest-match</c> they are not: the self-test drives <c>OnSweep</c> from a synthetic
    /// clock pinned at <c>2026-08-21 00:00:00Z</c>, so <c>now - SearchStartedAt</c> was
    /// <c>synthetic-midnight minus the real time of day</c> — positive only while the real UTC
    /// clock was still on the previous day, and negative from midnight UTC onward. That is why
    /// "a7 04 offered the match" passed all evening and started failing at 00:00Z on a tree whose
    /// queue code had not changed: it is a MIDNIGHT-UTC TIME BOMB in the test harness, not a
    /// regression from any merge (proven by running --selftest-match at the "known good"
    /// 56a3574 after 00:00Z — it fails there too).
    /// </para>
    /// <para>
    /// Mixing an ambient clock with an injected one is also the thing law 8 ("ONE server clock")
    /// exists to stop, so the fix is to remove the mixing rather than to move the test's midnight.
    /// </para>
    /// </param>
    public static List<byte[]> OnTransferRequest(
        ZoneSession session, ReadOnlySpan<byte> inner, DateTime now = default)
    {
        if (now == default)
        {
            now = DateTime.UtcNow;
        }

        MatchQueueState queue = session.Queue;
        queue.RequestCount++;

        // u32[0] = the destination world/server id. Short bodies keep the previous value (1) rather
        // than reading past the end — a malformed request must not decide where the player goes.
        if (inner.Length >= 5)
        {
            queue.WorldId = BitConverter.ToUInt32(inner[1..5]);
        }

        // One process hosts one world. Once that world's roster drops, a menu connection must
        // remain a menu connection until Reset opens the next Lobby. This check sits ahead of the
        // queue off-switch as well as every accept path, so disabling the retail queue decoration
        // can never accidentally restore late admission.
        if (queue.Phase != MatchQueueState.QueuePhase.Admitted
            && !ZoneMatchFlow.CanAdmitFromQueue(session))
        {
            HoldForNextLobby(session, now, "the current match roster is locked");
            return [];
        }

        if (!Enabled)
        {
            Console.WriteLine(
                $"[zone] {session.Remote}    [QUEUE] disabled — ed #{queue.RequestCount} "
                    + $"world={queue.WorldId} transfers immediately (pre-wave behaviour)");

            return Admit(session, "queue disabled", now);
        }

        switch (queue.Phase)
        {
            case MatchQueueState.QueuePhase.None:
                queue.Phase = MatchQueueState.QueuePhase.Searching;
                queue.SearchStartedAt = now;
                queue.LastHeartbeatAt = default;

                Console.WriteLine(
                    $"[zone] {session.Remote}    [QUEUE] ed #{queue.RequestCount} world="
                        + $"{queue.WorldId} — PLAY pressed, queue OPEN. a7 08 heartbeat at 1 Hz, "
                        + $"a7 04 offer in {SearchSeconds}s. The client should already have "
                        + "ServerQueueNotificationWindow open.");

                // Nothing goes out on this datagram — the heartbeat and the offer are wall-clock
                // work and ride the 1 Hz sweep, exactly as the reference's do.
                return [];

            case MatchQueueState.QueuePhase.Searching:
            case MatchQueueState.QueuePhase.Offered:
                if (queue.Phase == MatchQueueState.QueuePhase.Searching && AcceptOnlyAfterOffer)
                {
                    // CLICK-PROVEN 2026-08-22 ~11:32 (Z1 @ 5d4f234): an `ed` that arrives BEFORE the
                    // a7 04 offer is the client's own PLAY retry / a double click, not an accept — the
                    // capture's accept (t 16.9) only ever follows the offer (t ~16.2). Admitting on it
                    // sent the whole transfer burst to a client that was never told it was leaving the
                    // queue: it ignored the new position, stayed at the menu spot (18.7, 506, 280.7)
                    // and fell to y 33 — "I fell into the world instead of the pre-game lobby".
                    Console.WriteLine(
                        $"[zone] {session.Remote}    [QUEUE] ed #{queue.RequestCount} world="
                            + $"{queue.WorldId} — BEFORE the a7 04 offer: a PLAY retry, not an accept "
                            + "— ignored (AcceptOnlyAfterOffer); the offer still fires on the sweep");
                    return [];
                    }

                Console.WriteLine(
                    $"[zone] {session.Remote}    [QUEUE] ed #{queue.RequestCount} world="
                        + $"{queue.WorldId} — ACCEPT"
                        + (queue.Phase == MatchQueueState.QueuePhase.Searching
                            ? " (before the offer went out — admitting anyway)"
                            : string.Empty));

                return Admit(session, "accept", now);

            default:
                // Already admitted. The client sends up to six ed retries when it thinks nothing
                // answered; re-running the transfer burst into a client that is already zoning is
                // exactly the double-burst this wave set out to stop.
                Console.WriteLine(
                    $"[zone] {session.Remote}    [QUEUE] ed #{queue.RequestCount} after admission "
                        + "— ignored (the transfer burst has already gone out)");

                return [];
        }
    }

    /// <summary>
    /// The 1 Hz queue clock, called from <see cref="ZoneMatch.OnSweep"/>. Sends the heartbeat,
    /// fires the offer, and applies the auto-admit guard.
    /// </summary>
    public static void OnSweep(DateTime now)
    {
        if (!Enabled)
        {
            return;
        }

        foreach (ZoneSession session in (ZoneSession[])[.. PlayerRegistry.Sessions])
        {
            MatchQueueState queue = session.Queue;

            switch (queue.Phase)
            {
                case MatchQueueState.QueuePhase.Searching:
                {
                    if ((now - queue.LastHeartbeatAt).TotalMilliseconds >= 1000)
                    {
                        queue.LastHeartbeatAt = now;
                        ZonePacketHandler.PushTo(session, [QueueHeartbeat()]);
                    }

                    if (!ZoneMatchFlow.CanAdmitFromQueue(session))
                    {
                        // Do not let time spent waiting behind a running match count as the retail
                        // three-second search beat. The next Lobby gets the same heartbeat -> offer
                        // cadence as a player who pressed PLAY after it opened.
                        queue.SearchStartedAt = now;
                        break;
                    }

                    if ((now - queue.SearchStartedAt).TotalSeconds >= SearchSeconds)
                    {
                        queue.Phase = MatchQueueState.QueuePhase.Offered;
                        queue.OfferedAt = now;

                        byte[] offer = QueueNotify(OfferSeconds, OfferNotCancelled);

                        Console.WriteLine(
                            $"[zone] {session.Remote}    [QUEUE] a7 04 {{time={OfferSeconds}, "
                                + $"cancel={OfferNotCancelled}}} ({offer.Length} B "
                                + $"{Convert.ToHexString(offer).ToLowerInvariant()}) — "
                                + "\"Joining match in 10 seconds.\" The client should now open "
                                + "TransferQueueWindow and log EVENT_SERVER_QUEUE_EXIT time 10.");

                        ZonePacketHandler.PushTo(session, [offer]);
                    }

                    break;
                }

                case MatchQueueState.QueuePhase.Offered:
                {
                    // The lobby can reach zero after a7 04 but before the client presses Accept.
                    // That race must not append a player to a roster which BeginDrop already fixed.
                    if (!ZoneMatchFlow.CanAdmitFromQueue(session))
                    {
                        HoldForNextLobby(session, now, "the lobby closed after the offer");
                        break;
                    }

                    if (AutoAdmitOnOfferTimeout
                        && (now - queue.OfferedAt).TotalSeconds >= AutoAdmitSeconds)
                    {
                        Console.WriteLine(
                            $"[zone] {session.Remote}    [QUEUE] ⚠ no accept within "
                                + $"{AutoAdmitSeconds}s — auto-admitting. If this line appears on "
                                + "every join, the client is NOT showing the Accept dialog for our "
                                + "a7 04 and the queue is decoration; the transfer still works.");

                        ZonePacketHandler.PushTo(session, Admit(session, "offer timeout", now));
                    }

                    break;
                }

                default:
                    break;
            }
        }
    }

    /// <summary>
    /// The handoff: phase marker, the reply echoing the requested world id, our in-place transfer
    /// burst, and the loading sting. Order follows the capture, minus <c>a7 0d</c>.
    /// </summary>
    private static List<byte[]> Admit(ZoneSession session, string reason, DateTime now)
    {
        MatchQueueState queue = session.Queue;

        // Defence in depth for every current and future caller. The receive/sweep loop is
        // serialised, but keeping the invariant at the mutation point makes it impossible for a
        // new call site to bypass the roster lock.
        if (!ZoneMatchFlow.TryEnrollFromQueue(session))
        {
            HoldForNextLobby(session, now, $"{reason} reached a locked/full match");
            return [];
        }

        queue.Phase = MatchQueueState.QueuePhase.Admitted;

        // WAVE 2b, and it must come BEFORE the transfer burst: the menu ghost must never follow the
        // character into the world. Setting the flag first also closes every other mannequin path.
        session.WorldTransferSent = true;
        session.WorldTransferAt = now;

        List<byte[]> packets =
        [
            PhaseMarker(),
            .. ZoneMannequin.Despawn(session),
            .. ZoneWorldTransfer.Build(session, queue.WorldId),
            LoadingAudio(),
        ];

        Console.WriteLine(
            $"[zone] {session.Remote}    [QUEUE] ADMIT ({reason}) — world={queue.WorldId}, "
                + $"{packets.Count} packets / {packets.Sum(p => p.Length)} bytes. "
                + "a7 0a phase marker, then the in-place transfer burst (ROUND 33: 0b "
                + "ClientBeginZoning FIRST, no ee — ZoneWorldTransfer.CapturedTransferBurstOrder / "
                + ".NoWorldTransferReply), "
                + "then dd 03 \"KotK_Loading\". We do NOT send a7 0d — the reference's second "
                + "gateway is an architecture we did not adopt.");

        return packets;
    }

    /// <summary>
    /// Keeps a menu client in the Searching phase while a roster is locked (or full). We have no
    /// capture-proven queue-cancel packet, so the safe wire behaviour is the proven a7 08 heartbeat
    /// and no transfer; once a Lobby opens the ordinary three-second offer clock starts afresh.
    /// </summary>
    private static void HoldForNextLobby(ZoneSession session, DateTime now, string reason)
    {
        MatchQueueState queue = session.Queue;
        bool changed = queue.Phase != MatchQueueState.QueuePhase.Searching;

        queue.Phase = MatchQueueState.QueuePhase.Searching;
        queue.SearchStartedAt = now;
        queue.OfferedAt = default;

        if (changed)
        {
            queue.LastHeartbeatAt = default;
        }

        Console.WriteLine(
            $"[zone] {session.Remote}    [QUEUE] WAITING FOR NEXT LOBBY — {reason}; "
                + $"match phase {SharedMatch.Phase}, no world transfer");
    }

    // ---- packet writers ---------------------------------------------------------------------

    /// <summary>The unnamed LoginBase family. One row in <c>registrations.json</c>
    /// (<c>baseOpcode 167, sub 0</c>) and <c>{}</c> in the 1087 port — subs 04/08/0a/0d are named
    /// nowhere. The capture is the only source.</summary>
    private const byte LoginBase = 0xa7;

    /// <summary>
    /// <c>a7 04</c> ServerQueueNotify — <b>the "Joining match in N seconds" dialog. 7 bytes.</b>
    ///
    /// <para>
    /// <c>a7 04 | u32 time | u8 cancel</c>. This is the one packet in the family whose fields are
    /// named and valued by the client itself: 10 ms after receiving it the client wrote
    /// <c>HandlePostQueueNotify: Calling UI_EVENT(EVENT_SERVER_QUEUE_EXIT), time 10, cancel 0</c>
    /// to its own log, and 25 ms after that it opened <c>TransferQueueWindow</c>. PROVEN
    /// field-for-field.
    /// </para>
    /// </summary>
    internal static byte[] QueueNotify(uint seconds, byte cancel)
    {
        var w = new PacketWriter(8);
        w.WriteUInt8(LoginBase);
        w.WriteUInt8(0x04);
        w.WriteUInt32(seconds);
        w.WriteUInt8(cancel);
        return w.ToArray();
    }

    /// <summary>
    /// <c>a7 08</c> queue status heartbeat — <b>59 bytes, 1 Hz.</b>
    ///
    /// <para>
    /// <c>a7 08 | u32 1 | u32 13 ×4 | u8 1 | u32 13 ×9</c>, byte-identical on all three sends in
    /// the capture, exactly 1 Hz, starting at the first <c>ed</c> and stopping the instant
    /// <c>a7 04</c> fires. The <b>cadence and the window are PROVEN</b>; reading the constant 13 as
    /// a queue depth per game mode is <b>INFERRED</b> and nothing here depends on it — the blob is
    /// emitted verbatim, which is the only thing the capture licenses.
    /// </para>
    /// <para>
    /// This is what <c>ServerQueueNotificationWindow</c> is watching.
    /// </para>
    /// </summary>
    internal static byte[] QueueHeartbeat()
    {
        var w = new PacketWriter(64);
        w.WriteUInt8(LoginBase);
        w.WriteUInt8(0x08);

        w.WriteUInt32(1);

        for (int i = 0; i < 4; i++)
        {
            w.WriteUInt32(13);
        }

        w.WriteUInt8(1);

        for (int i = 0; i < 9; i++)
        {
            w.WriteUInt32(13);
        }

        return w.ToArray();
    }

    /// <summary>
    /// <c>a7 0a</c> — <b>48 bytes: 45 zeros and a trailing <c>01</c>. Meaning UNKNOWN.</b>
    ///
    /// <para>
    /// The reference sends it three times per cycle: at the end of the login burst, immediately
    /// before the <c>ee</c>/<c>a7 0d</c> handoff pair, and at the start of the world burst on the
    /// second gateway. Its placement — always at a phase boundary — is the only evidence for what
    /// it is, and "phase marker" is a guess. We send it at the one position we can reproduce
    /// exactly: immediately before the handoff. (menu_gap_list.md row 2.5.)
    /// </para>
    /// </summary>
    internal static byte[] PhaseMarker()
    {
        var w = new PacketWriter(48);
        w.WriteUInt8(LoginBase);
        w.WriteUInt8(0x0a);

        for (int i = 0; i < 45; i++)
        {
            w.WriteUInt8(0);
        }

        w.WriteUInt8(1);
        return w.ToArray();
    }

    /// <summary>
    /// <c>dd 03</c> AudioPostEvent — <c>dd 03 | String8("KotK_Loading")</c>, <b>18 bytes.</b> The
    /// loading sting; the reference plays it on both sides of the handoff (menu_gap_list.md rows
    /// 1.7 / 2.8). PROVEN bytes.
    /// </summary>
    internal static byte[] LoadingAudio()
    {
        var w = new PacketWriter(24);
        w.WriteUInt8(0xdd);
        w.WriteUInt8(0x03);
        w.WriteString("KotK_Loading");
        return w.ToArray();
    }
}
