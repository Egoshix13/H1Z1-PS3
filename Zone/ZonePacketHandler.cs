using System.Net;
using LoginServer.Data;
using LoginServer.Login;
using LoginServer.Soe;

namespace LoginServer.Zone;

/// <summary>Gateway opcode is the low 5 bits; the top 3 bits are the routing channel.</summary>
internal enum GatewayOpcode : byte
{
    LoginRequest = 0x01,
    LoginReply = 0x02,
    TunnelToExternalConnection = 0x05,
    TunnelFromExternalConnection = 0x06,
    ChannelIsRoutable = 0x07,
}

/// <summary>
/// Stateless dispatch for the zone endpoint. Every piece of per-client state lives on the
/// <see cref="ZoneSession"/> this handler looks up for the inbound SOE session, so two clients
/// connected at once cannot see each other's position, load count, speed-fix flag or — since
/// 2026-08-16 — character id.
///
/// <para>
/// The sessions themselves live in <see cref="PlayerRegistry"/> rather than in a field here. This
/// class held them privately until the same day, which is why nothing else in the server could
/// count players; see that class for the whole argument and for the no-locks invariant.
/// </para>
/// </summary>
internal sealed class ZonePacketHandler
{
    private static readonly OneTimeNotice FirstPacketNotice =
        new("first gateway packet on the zone connection");

    /// <summary>
    /// The zone session for this SOE session, created on first sight and recorded in
    /// <see cref="PlayerRegistry"/>, which is where the session table lives.
    ///
    /// <para>
    /// The identity check is on the SOE session OBJECT, not just the endpoint: a client that
    /// restarts and reuses its source port gets a fresh <see cref="SoeSession"/> from
    /// <see cref="SoeServer"/>, and inheriting the previous run's ClientIsReady count or
    /// <c>SpeedFixSent</c> is exactly the silent second-run failure the reset in the LoginRequest
    /// case was written for. That check is the ONE reason this method is not simply a registry
    /// lookup, and it is why the replacing add lives here rather than being inlined at the call
    /// site.
    /// </para>
    /// </summary>
    private static ZoneSession SessionFor(SoeSession soe)
    {
        if (PlayerRegistry.TryGet(soe.Remote, out ZoneSession? existing)
            && existing is not null
            && ReferenceEquals(existing.Soe, soe))
        {
            return existing;
        }

        // The legacy placeholder, not a minted identity. The client has not named itself yet —
        // that happens one packet later, at the gateway LoginRequest — and minting here would
        // burn a roster ordinal on a character nothing ever plays, shifting every later client's
        // id. See ZoneSession.Character and the LoginRequest case below.
        var created = new ZoneSession(soe, new PlayerCharacter());
        PlayerRegistry.Add(created);

        Console.WriteLine(
            $"[zone] {soe.Remote}    zone session state created "
                + $"(soe sessionId=0x{soe.SessionId:x8}, "
                + $"{PlayerRegistry.Count} zone session(s) live)");

        return created;
    }

    /// <summary>
    /// Drops the zone state for an endpoint whose SOE session has been retired. Wired to
    /// <see cref="SoeServer.SessionRetired"/> in Program.cs.
    ///
    /// <para>
    /// ⚠️ <see cref="SessionFor"/> only ever REPLACES an entry, and only when the same endpoint
    /// comes back with a different <see cref="SoeSession"/>. So an endpoint that never returns —
    /// a client that crashed, was killed, or fell off a NAT — left its <see cref="ZoneSession"/>
    /// here for the life of the process, and one of those carries a
    /// <see cref="ZoneSession.SpawnedEntities"/> id for every world entity ever streamed to that
    /// client. Retiring the SOE session alone is not enough, however much the reference-identity
    /// check above makes it look as though it should be.
    /// </para>
    /// <para>
    /// Silent on purpose: the SOE layer has already logged the line about the session going away,
    /// and this is bookkeeping that follows from it rather than an event of its own.
    /// </para>
    /// </summary>
    /// <para>
    /// It now also takes the departing player out of everybody else's world. That has to happen
    /// HERE rather than anywhere else, because this is the only path that runs for all three ways
    /// a session can end — a clean disconnect, a crash, and the 120 s idle reaper — and a player
    /// who is not despawned leaves a motionless ghost standing on other people's screens forever.
    /// </para>
    public void Forget(IPEndPoint remote)
    {
        ZoneAccounts.OnSessionRetired(remote);   // round-21 accounts hook — flush on retire

        if (PlayerRegistry.TryGet(remote, out ZoneSession? gone) && gone is not null)
        {
            ZoneVisibility.Forget(gone);

            // ROUND 29 scale hook (one call). A retired session must not keep holding one of the
            // eight appearance-table slots, or the join queue stalls behind a client that is gone.
            ZoneJoinAdmission.Forget(gone);
        }

        PlayerRegistry.Remove(remote);
    }

    /// <summary>
    /// Queues zone packets for a client OTHER than the one being handled.
    ///
    /// <para>
    /// The reply path returns a list and the caller sends it; that only ever reaches the client
    /// that spoke. Visibility has to address people who said nothing, so it enqueues into their
    /// output stream directly — the same <c>Output.Send</c> the reply path ends up calling, with
    /// the same tunnel framing, deliberately routed through this one method so the framing cannot
    /// drift between the two.
    /// </para>
    /// <para>
    /// <b>When it actually goes out.</b> Enqueuing does not transmit: a session's queue is drained
    /// by <c>SoeServer.FlushAsync</c>, which runs after that client's own next inbound datagram
    /// AND on every 250 ms sweep. The sweep is what makes this reliable rather than dependent on
    /// the target happening to speak — see <c>SoeServer.SweepResendsAsync</c>. For an in-world
    /// client sending 10-20 position updates a second the practical latency is a few milliseconds.
    /// </para>
    /// <para>
    /// Logging is DEBUG-ONLY here, unlike the reply path's per-packet line. This fires once per
    /// forwarded movement packet per viewer — thousands a second at scale — and
    /// <see cref="LogOutbound"/> is a synchronous console write from inside the receive lock.
    /// </para>
    /// </summary>
    /// <summary>
    /// Sends one packet about a world entity to every OTHER session that has it spawned.
    ///
    /// <para>
    /// The world model has always been shared; what was not shared was anything SAYING so. A door
    /// state or a pickup changed one object and was announced to one client. This is the
    /// minimum that fixes that, and it is deliberately minimum: the loot and door systems are
    /// known-incomplete and expected to be replaced when a fuller reference is available to port
    /// from, so this wave adds the collision plumbing and nothing else.
    /// </para>
    /// <para>
    /// Structurally free when one client is connected — the loop has nobody to visit.
    /// </para>
    /// </summary>
    private static void BroadcastToViewersOf(ZoneSession actor, ulong entityId, byte[] packet)
    {
        foreach (ZoneSession viewer in PlayerRegistry.Sessions)
        {
            if (!ReferenceEquals(viewer, actor) && viewer.SpawnedEntities.Contains(entityId))
            {
                PushTo(viewer, [packet]);
            }
        }
    }

    /// <summary>
    /// Takes a just-claimed loot entity out of every other client's world.
    ///
    /// <para>
    /// It also drops the id from their spawned sets, which is what stops the next streaming pass
    /// putting it straight back — the entity is still in the world model (a relog restores it),
    /// and the streaming pass only skips what a session already has. The claim check in
    /// <c>ZoneWorldStream</c> is what keeps it from being re-sent to anybody new.
    /// </para>
    /// </summary>
    private static void DespawnClaimed(ZoneSession picker, ulong entityId)
    {
        byte[] remove = ZoneInteraction.Remove(entityId);
        int told = 0;

        foreach (ZoneSession viewer in PlayerRegistry.Sessions)
        {
            if (!ReferenceEquals(viewer, picker) && viewer.SpawnedEntities.Remove(entityId))
            {
                PushTo(viewer, [remove]);
                told++;
            }
        }

        if (told > 0)
        {
            Console.WriteLine(
                $"[LOOT] 0x{entityId:x16} claimed by {picker.Remote} — removed from {told} other "
                    + "client(s) who could see it");
        }
    }

    /// <summary>
    /// <b>Flush a session that was pushed to, at the end of the datagram that pushed to it</b> —
    /// wired to <c>SoeServer.RequestFlush</c> in Program.cs, and null in the offline dump paths that
    /// have no server at all.
    ///
    /// <para>
    /// A hook rather than a direct call because this class is static and the transport is an
    /// instance, and because leaving it null is exactly what the <c>--dump-*</c> flags need: they
    /// build packets with no socket in existence.
    /// </para>
    /// </summary>
    internal static Action<SoeSession>? RequestEagerFlush { get; set; }

    /// <summary>
    /// <b>OFF-SWITCH 1 of 3 for this wave.</b> False restores the pre-wave clocking exactly: a
    /// packet pushed to another client waits for that client's next inbound datagram, or for the
    /// 250 ms sweep. Flip it if remote players update in real time but something ELSE about the
    /// transport regresses — redundant datagrams, resend storms, a stall — because this is the only
    /// change in this wave that alters WHEN a datagram leaves.
    ///
    /// <para>
    /// It cannot change WHAT leaves: the bytes, their order and their sequence numbers are decided
    /// by <c>ReliableOutputStream</c> when <c>Send</c> is called, which happens either way. This
    /// switch only decides whether the drain happens now or up to 250 ms later.
    /// </para>
    /// </summary>
    internal const bool EagerFlushForwards = true;

    // =============================================================================================
    //  ROUND 24 (r24-hud-match) — SAMPLED INFO-LEVEL LOGGING FOR THE 1 Hz PUSH FAMILIES.
    //
    //  LOG LINES ONLY. Nothing below changes a byte, an order or a destination.
    //
    //  The click-log analyst's finding: "ZonePacketHandler.PushTo (:221) only calls LogOutbound
    //  `if (Log.IsDebug)`. Every 1 Hz lobby/match tick — GameModeState, CountdownPacket,
    //  StartMatch, PlayersRemaining — goes out UNLOGGED. The s2c census in the triage undercounts
    //  these families by ~2 orders of magnitude and cannot be used to prove what the HUD was
    //  holding." Answering symptom 5 of the 18:05 session cost a frame-by-frame pass over a 265 MB
    //  video because of this, and symptom 5 would have been invisible without the recording.
    //
    //  Logging all of it at info level would flood: 1 Hz x four families x the whole session. So
    //  each (opcode, sub) key is SAMPLED — the first three, then every thirtieth — and every line
    //  carries the running total, so the census is arithmetically complete even though the lines
    //  are not. /matchstatus prints the full table (see PushCensus).
    // =============================================================================================

    /// <summary>
    /// <b>OFF-SWITCH.</b> False restores the round-23 behaviour exactly: <see cref="PushTo"/> logs
    /// only under <c>Log.IsDebug</c>, and the 1 Hz families are invisible in <c>server.log</c>.
    /// </summary>
    internal const bool SampledPushLogging = true;

    /// <summary>
    /// The base opcodes <see cref="SampledPushLogging"/> covers. <c>0xcf</c> is the whole GameMode /
    /// gas family — the Unk16 trio, the <c>0xcf0f00</c> countdown widget, <c>StartMatch</c>,
    /// <c>PlayersRemaining</c>, the safe zone and the ring — i.e. every packet the match tick emits
    /// once a second. Kept to one family on purpose: this is a diagnosis lever, not a wire tap, and
    /// the world-streaming families would swamp it.
    /// </summary>
    private static readonly byte[] SampledOpcodes = [0xcf];

    /// <summary>Log the first N of each key outright, so a first-of-its-kind packet is never
    /// silently sampled away.</summary>
    private const int SampleFirst = 3;

    /// <summary>...then one in every N.</summary>
    private const int SampleEvery = 30;

    /// <summary>How many of each <c>opcode/sub</c> key <see cref="PushTo"/> has pushed. The key is
    /// the packet's identity, not the session's: the question this answers is "did the server ever
    /// put this family on the wire, and how often", which is a server-wide question.</summary>
    private static readonly Dictionary<uint, long> PushCounts = [];

    private static readonly object PushCountLock = new();

    /// <summary>The full s2c census for the sampled families, newest count first — printed by
    /// <c>/matchstatus</c> so a click-tester can read the true totals rather than the samples.
    /// </summary>
    internal static string PushCensus()
    {
        lock (PushCountLock)
        {
            if (PushCounts.Count == 0)
            {
                return "s2c census (sampled families): nothing pushed yet";
            }

            IEnumerable<string> rows = PushCounts
                .OrderByDescending(kv => kv.Value)
                .Select(kv => $"0x{kv.Key:x6}={kv.Value}");

            return "s2c census (sampled families): " + string.Join(", ", rows);
        }
    }

    /// <summary>
    /// Decides whether this packet is one of the sampled ones and, if so, what its running count
    /// is and whether this copy should be printed. Returns <c>(false, 0)</c> for everything else.
    /// </summary>
    private static (bool Print, long Count) SampleOutbound(byte[] zonePacket)
    {
        if (!SampledPushLogging || zonePacket.Length < 3
            || Array.IndexOf(SampledOpcodes, zonePacket[0]) < 0)
        {
            return (false, 0);
        }

        // Keyed on the three identifying bytes IN WIRE ORDER, which is how this project names
        // these packets everywhere else: "GameMode.PlayersRemaining 0xcf0900" is cf | 09 00.
        uint key = ((uint)zonePacket[0] << 16) | ((uint)zonePacket[1] << 8) | zonePacket[2];
        long count;

        lock (PushCountLock)
        {
            PushCounts.TryGetValue(key, out count);
            count++;
            PushCounts[key] = count;
        }

        return (count <= SampleFirst || count % SampleEvery == 0, count);
    }

    internal static void PushTo(ZoneSession target, List<byte[]> zonePackets)
    {
        // ROUND 25 combat-oracle hook (one call). The PUSH path's half of updateLoadout's
        // invariant — a loadout re-send that reaches a client without the ability manager behind
        // it leaves that client unable to fire. See ZoneAbilities.FollowLoadout.
        zonePackets = ZoneAbilities.FollowLoadout(target, zonePackets);

        foreach (byte[] zonePacket in zonePackets)
        {
            (bool sample, long pushed) = SampleOutbound(zonePacket);

            if (Log.IsDebug)
            {
                LogOutbound(target.Remote, zonePacket);
            }
            else if (sample)
            {
                LogOutbound(target.Remote, zonePacket, pushed);
            }

            // ROUND 34 — the census the sampled line above cannot give. Off unless
            // H1Z1_S2C_TRACE is set; see ZoneS2cTrace.
            ZoneS2cTrace.Outbound(target.Remote, zonePacket);
            ZoneSwapTrace.Outbound(target, zonePacket);

            target.Soe.Output.Send(Tunnel(zonePacket, TunnelChannel));
        }

        // Ask the transport to drain this client before the current datagram's handling ends,
        // instead of leaving it queued until the client speaks. See SoeServer.RequestFlush for the
        // 0-250 ms hold this removes and the reference's queueMicrotask it mirrors.
        //
        // Guarded on the list being non-empty so that a caller that pushed nothing does not mark a
        // session for a flush with nothing to flush.
        if (EagerFlushForwards && zonePackets.Count > 0)
        {
            RequestEagerFlush?.Invoke(target.Soe);
        }
    }

    public List<byte[]> Handle(SoeSession soe, ReadOnlySpan<byte> packet)
    {
        ZoneSession session = SessionFor(soe);
        IPEndPoint remote = session.Remote;
        var replies = new List<byte[]>();
        if (packet.IsEmpty)
        {
            return replies;
        }

        // WAVE 2b. Anything the menu scheduled for "a moment from now" rides out on the next
        // inbound packet — this server has no push channel, so the client's own traffic is the
        // clock. See ZoneMannequin.DrainDeferred for why that is the honest design rather than a
        // Timer whose packets would sit in the queue until the client next spoke anyway.
        foreach (byte[] deferred in
            ZoneMannequin.DrainDeferred(session)
                .Concat(DrainDressHeal(session))

                // ROUND 24 equipment-resend hook (one line). The LANDING re-assert. Unlike the
                // dismount - which is a request, and can have a re-assert appended to its reply -
                // a landing can also arrive from ZoneMatchFlow's drop watchdog on a tick, with no
                // burst to append to. So it arms a deadline and rides out here, on the client's
                // own next packet, exactly as the mannequin and the dress heal do. Off-switch:
                // ZoneCharacterEquipment.ReassertAfterLanding.
                .Concat(ZoneCharacterEquipment.DrainDeferred(session)))
        {
            LogOutbound(remote, deferred);

            // ROUND 35 (r35-parachute), one line: round 34 hooked the trace onto the reply and
            // push paths but not onto this one, so a census taken from it could not say "and
            // nothing else" about anything that rides a deferred drain. See ZoneS2cTrace.
            ZoneS2cTrace.Outbound(remote, deferred);

            replies.Add(Tunnel(deferred, TunnelChannel));
        }

        // WAVE match. This is now ONLY the per-session world-entry burst — the recurring 1 Hz tick
        // moved onto the SOE resend sweep, so a match no longer stops advancing when everybody
        // stops moving (see ZoneMatch.OnSweep). The entry burst stays here because its trigger is
        // "this client reached the world", which is an inbound event, and keeping it on this path
        // is what leaves a solo session's opening sequence unchanged.
        foreach (byte[] tick in ZoneMatch.OnWorldEntry(session))
        {
            LogOutbound(remote, tick);

            // ROUND 35 (r35-parachute), one line — the other path round 34's trace did not see.
            ZoneS2cTrace.Outbound(remote, tick);

            replies.Add(Tunnel(tick, TunnelChannel));
        }

        byte header = packet[0];
        var opcode = (GatewayOpcode)(header & 0x1F);
        int channel = header >> 5;

        // This is the encryption experiment. If the zone link is NOT RC4-encrypted with the
        // login key, this first byte is garbage and the opcode will be nonsense.
        FirstPacketNotice.Fire(
            $"header=0x{header:x2} -> opcode={opcode} channel={channel}, {packet.Length} bytes. "
                + "Expected LoginRequest(0x01) channel=0. Anything else means the zone link is "
                + "NOT encrypted with the login key and SoeServer's predicate needs flipping.");

        Console.WriteLine(
            $"[zone] {remote} -> {opcode} (0x{header:x2}) channel={channel} {packet.Length} bytes");

        switch (opcode)
        {
            case GatewayOpcode.LoginRequest:
            {
                // RC4 starts HERE, not at SessionRequest. The zone announces
                // "ExternalGatewayApi_3", so the handshake and this LoginRequest arrive in the
                // clear — but from the LoginReply onward the link is encrypted with the same key
                // as the login server, which is what the encryption_key in CharacterLoginReply
                // was for. gatewayApi.c:249 does exactly this, immediately before its LoginReply.
                Console.WriteLine($"[zone] {remote}    enabling RC4 from the LoginReply onward");
                session.Soe.EnableEncryption();

                // WHO IS THIS. The one packet in the zone protocol that says so — see
                // AdoptClaimedCharacter. It must run before anything below it, because every
                // packet in the login burst is addressed to this session's character id.
                AdoptClaimedCharacter(session, packet);

                // Per-session state is cleared at the start of the zone session. Each client has
                // had its own ZoneSession since 2026-08-15, so this is no longer the only thing
                // standing between two runs — but it stays, because a gateway LoginRequest can
                // arrive again on a LIVE SOE session and that is a new zone session by every
                // other measure.
                //
                // The reason it exists, kept word for word because the failure mode is the point:
                // "This handler is a PROCESS-WIDE singleton (Program.cs builds exactly one), so
                // per-session movement state has to be cleared explicitly here. Without this a
                // second launch keeps _speedFixSent = true from the first and the character
                // walks at the raw ~0.40 u/s with no clue as to why — the failure is silent and
                // only shows up on the second run of a session, which is the worst kind."
                session.ResetMovementState();

                // ROUND-21 ACCOUNTS HOOK. After the reset (it clears the skin maps),
                // before ZoneOnLogin.Build (it reads them). See ZoneAccounts.RestoreOnLogin.
                ZoneAccounts.RestoreOnLogin(session);

                // ROUND-22 DEV-CONSOLE HOOK. Right after the account record is reachable (it is
                // one of the three admin sources) and before anything can run a command.
                ZoneAdmin.ResolveOnLogin(session);

                Console.WriteLine($"[zone] {remote} <- LoginReply isLoggedIn=1");
                replies.Add([(byte)GatewayOpcode.LoginReply, 1]);

                // Channels must be declared routable BEFORE anything is tunnelled through them.
                // Without this the client raises OnConnectionIsNotRoutable and discards the
                // tunnelled data, which is what parked it at cClientRunStateConnecting: it acked
                // every datagram at the SOE layer and then threw the contents away.
                //
                // All three, in this order, matching gatewayApi.c:257-276. Channel 2 is the one
                // the real zone protocol rides on; 0 and 1 are declared anyway because the
                // reference declares them and the client is free to use them.
                for (int routable = 0; routable <= 2; routable++)
                {
                    Console.WriteLine($"[zone] {remote} <- ChannelIsRoutable channel={routable}");
                    replies.Add([Header(GatewayOpcode.ChannelIsRoutable, routable), 1, 0]);
                }

                // The client asks for none of this — it idles until we push it.
                // WAVE 2b: the session overload, so the wardrobe announce carries THIS client's
                // selections. The session-less one still exists for --dump-onlogin.
                // ROUND 25 combat-oracle hook (one call). updateLoadout's invariant: every
                // Loadout.SetLoadoutSlots addressed to this session's OWN character is followed by
                // Abilities.SetActivatableAbilityManager. See ZoneAbilities.FollowLoadout.
                // ROUND 29 scale hook (one call). The burst below is ~7.0 MB — the reference implementation's
                // captured appearance table — and 150 of them started at the same instant is a
                // 1.05 GB resend cache and an 89.8 %-redundant transport (measured: the join
                // storm rung of out\wave20260822-r29\scale-report.md). ZoneJoinAdmission caps how
                // many are in flight and releases the rest, WHOLE AND IN ORDER, from the sweep.
                // RAW list in — FollowLoadout runs once, on whichever path takes it.
                List<byte[]> loginBurst = ZoneOnLogin.Build(session);

                if (ZoneJoinAdmission.TryAdmit(session, loginBurst))
                {
                    foreach (byte[] zonePacket in
                        ZoneAbilities.FollowLoadout(session, loginBurst))
                    {
                        LogOutbound(remote, zonePacket);
                        ZoneS2cTrace.Outbound(remote, zonePacket);

                        replies.Add(Tunnel(zonePacket, TunnelChannel));
                    }
                }

                break;
            }

            case GatewayOpcode.ChannelIsRoutable:
                // channel | isRoutable | unkBool
                Console.WriteLine($"[zone] {remote} <- ChannelIsRoutable channel={channel} routable=1");
                replies.Add([Header(GatewayOpcode.ChannelIsRoutable, channel), 1, 0]);
                break;

            case GatewayOpcode.TunnelToExternalConnection:
            case GatewayOpcode.TunnelFromExternalConnection:
            {
                // Everything after the single header byte is the tunnelled zone packet.
                ReadOnlySpan<byte> inner = packet[1..];
                ZoneSwapTrace.Inbound(session, inner);

                // ROUND 25 combat-oracle hook (one call) — the same invariant, on the reply path.
                foreach (byte[] zonePacket in
                    ZoneAbilities.FollowLoadout(session, HandleTunnelled(session, channel, inner)))
                {
                    LogOutbound(remote, zonePacket);
                    ZoneS2cTrace.Outbound(remote, zonePacket);
                    ZoneSwapTrace.Outbound(session, zonePacket);

                    replies.Add(Tunnel(zonePacket, TunnelChannel));
                }

                break;
            }

            default:
                Console.WriteLine($"[zone] {remote}    no reply implemented for {opcode}");
                break;
        }

        return replies;
    }

    /// <summary>
    /// Binds a zone session to the character the client claims, out of the gateway
    /// <c>LoginRequest</c>. <b>This is the entire login-to-zone identity linkage.</b>
    ///
    /// <para>
    /// The two endpoints see different remote endpoints — a client's login socket and its zone
    /// socket are different source ports, and on a real network could be different addresses
    /// entirely — so nothing about the transport correlates them. The CLIENT does the
    /// correlating, and it does it with a u64 it was given: the login endpoint advertises a
    /// character id in <c>CharacterSelectInfoReply</c>, the client echoes it in
    /// <c>CharacterLoginRequest</c>, the login endpoint repeats it in <c>CharacterLoginReply</c>
    /// beside the zone address and ticket, and the client then puts that same id in the FIRST
    /// field of this packet. <see cref="CharacterRoster.Resolve"/> is the other half.
    /// </para>
    ///
    /// <para>
    /// <b>LAYOUT, and it is measured rather than assumed.</b> After the single gateway header
    /// byte:
    /// </para>
    /// <code>
    ///   u64            characterId
    ///   u32 len + utf8 ticket           (the CharacterLoginReply server_ticket, echoed)
    ///   u32 len + utf8 clientProtocol
    ///   u32 len + utf8 clientBuild
    /// </code>
    /// <para>
    /// Read straight off <c>z1br.pcapng</c>, which carries a real client's gateway login in the
    /// CLEAR (the zone announces "ExternalGatewayApi_3", so RC4 is not on until our LoginReply —
    /// see the case this is called from). That capture is a 1315 client, and its packet decodes
    /// exactly: <c>01</c>, id <c>0x02da95e463d41361</c>, ticket "yDHykhHcGZ2h67W" (15),
    /// "ClientProtocol_1315" (19), "1.0.326.439939" (14) = 69 bytes. Our 1087 client's is
    /// <b>68 bytes</b> in every archived run, and 1 + 8 + (4+15) + (4+19) + (4+13) is 68 with a
    /// 15-char ticket and a 19-char "ClientProtocol_1087" — the two agree field for field.
    /// </para>
    ///
    /// <para>
    /// A short or malformed packet leaves the session on its placeholder identity and says so
    /// loudly. It must NOT drop the login: the client would sit at a loading screen with no
    /// explanation, which is the worse failure and the harder one to diagnose.
    /// </para>
    /// </summary>
    private static void AdoptClaimedCharacter(ZoneSession session, ReadOnlySpan<byte> packet)
    {
        IPEndPoint remote = session.Remote;

        // 1 header byte + the u64.
        if (packet.Length < 9)
        {
            Console.WriteLine(
                $"[zone] {remote}    ⚠️ gateway LoginRequest is {packet.Length} bytes — too short "
                    + "to carry a characterId. Session keeps the placeholder identity "
                    + $"0x{session.Character.CharacterId:x16}; if two clients are connected they "
                    + "are now the same character.");
            return;
        }

        ulong claimed = BitConverter.ToUInt64(packet[1..9]);

        // Best effort, for the log only. The ticket is the value CharacterLoginReply handed this
        // client, so seeing it come back is the cheap confirmation that the login it went through
        // was ours; the protocol and build strings are the client's own build identity and are
        // the first thing to read when a packet layout stops decoding.
        ReadOnlySpan<byte> tail = packet[9..];
        string detail = TryReadString(ref tail, out string ticket)
            && TryReadString(ref tail, out string clientProtocol)
            && TryReadString(ref tail, out string clientBuild)
                ? $"ticket=\"{ticket}\" protocol=\"{clientProtocol}\" build=\"{clientBuild}\""
                : $"(strings did not decode, {packet.Length} bytes)";

        PlayerCharacter character = CharacterRoster.Resolve(claimed);
        session.Adopt(character);

        Console.WriteLine(
            $"[zone] {remote}    claims characterId=0x{claimed:x16} -> \"{character.Name}\"  "
                + detail);

        // TWO SOCKETS, ONE CHARACTER. This is the first moment the server knows who a socket is,
        // so it is the only place the question can be asked. Harmless until now; with visibility
        // live it would merge two players into one entity on every other client's screen. See
        // ZoneVisibility.RetireDuplicate for the policy (the new session wins) and the argument.
        ZoneVisibility.RetireDuplicate(session);
    }

    /// <summary>
    /// Channel for server-pushed zone packets. The client's gateway login arrived on channel 0.
    ///
    /// TESTED 2026-08-05 — tunnel channel 0, tunnel channel 2, and tunnel opcode 0x05 vs 0x06
    /// all behaved IDENTICALLY: the client acked every datagram, acted on none, and parked at
    /// cClientRunStateConnecting. That was read at the time as "framing is not the blocker".
    ///
    /// The real cause was found later the same day, in the client's own GameMessages.log:
    /// `RECEIVED=OnConnectionIsNotRoutable`. NO channel had been declared routable, so every
    /// variant was equally dead and the identical results said nothing about the channel number.
    /// See the ChannelIsRoutable sends in the LoginRequest case — they are what makes any of
    /// this reachable.
    ///
    /// FRAMING IS CONFIRMED CORRECT against the reference — do not change it. The C server's
    /// GatewayTunnelDataSend (gatewayApi.c:207) uses exactly this: TunnelDataHeaderLen = 1
    /// (gatewayApi.h:1), opcode ToExternalConnection (0x05), channel = 0 hardcoded.
    /// </summary>
    private const int TunnelChannel = 0;

    /// <summary>
    /// Logs an outbound zone packet WITH its leading bytes.
    ///
    /// <para>
    /// The opcode and length alone are not enough. Three packets in this server turned out to
    /// have been addressed to sub-opcodes the client does not have, and every one of them logged
    /// a perfectly healthy-looking `opcode=0x11 48 bytes` on the way out. The bytes are what
    /// distinguishes "sent" from "sent somewhere real", and without them verifying a run means
    /// reasoning about source code instead of reading evidence.
    /// </para>
    /// <para>
    /// Twelve bytes is enough for the base opcode, a u16 sub-opcode and the first field or two,
    /// which is where every defect found so far has been.
    /// </para>
    /// </summary>
    private static void LogOutbound(EndPoint remote, byte[] zonePacket, long pushed = 0)
    {
        int show = Math.Min(zonePacket.Length, 12);
        string hex = Convert.ToHexString(zonePacket, 0, show).ToLowerInvariant();
        string more = zonePacket.Length > show ? $"... (+{zonePacket.Length - show})" : "";

        // ROUND 24: the running total for a SAMPLED line, so "first 3 then every 30th" is still an
        // exact census. Zero means "logged in full under Log.IsDebug" and prints nothing extra, so
        // every pre-existing log line is byte-for-byte what it was.
        string census = pushed > 0 ? $"  [s2c #{pushed}]" : string.Empty;

        Console.WriteLine(
            $"[zone] {remote} <- tunnel ch={TunnelChannel} "
                + $"zone opcode=0x{zonePacket[0]:x2} {zonePacket.Length} bytes  {hex}{more}{census}");
    }

    /// <summary>Gateway header byte: opcode in the low 5 bits, routing channel in the top 3.</summary>
    private static byte Header(GatewayOpcode opcode, int channel) =>
        (byte)((byte)opcode | (channel << 5));

    /// <summary>Wraps a zone packet in a gateway tunnel: one header byte, then the payload.</summary>
    private static byte[] Tunnel(ReadOnlySpan<byte> zonePacket, int channel)
    {
        byte[] framed = new byte[1 + zonePacket.Length];
        // Back to 0x05 to match gatewayApi.c, which packs ToExternalConnection for
        // server-to-client. 0x06 was tested and behaves identically — see TunnelChannel.
        framed[0] = Header(GatewayOpcode.TunnelToExternalConnection, channel);
        zonePacket.CopyTo(framed.AsSpan(1));
        return framed;
    }

    /// <summary>
    /// A zone packet arriving inside a gateway tunnel. Channels 0 and 1 both speak the zone
    /// opcode protocol; channel 2 does NOT — see <see cref="PositionChannel"/>.
    /// </summary>
    /// <summary>
    /// The real dispatch path, reachable without a socket — for <see cref="ZoneWorldSelfTest"/>.
    ///
    /// <para>
    /// It calls <see cref="HandleTunnelled"/> on channel 0, which is exactly what a real tunnelled
    /// zone packet takes. Driving the handlers directly from the self-test would prove the
    /// handlers and not the ROUTING, and this project has lost a round to a packet that reached
    /// the right function through the wrong opcode width.
    /// </para>
    /// </summary>
    internal static List<byte[]> HandleZonePacketForTest(ZoneSession session, byte[] zonePacket) =>
        HandleTunnelled(session, 0, zonePacket);

    private static List<byte[]> HandleTunnelled(
        ZoneSession session, int channel, ReadOnlySpan<byte> inner)
    {
        IPEndPoint remote = session.Remote;

        if (inner.IsEmpty)
        {
            Console.WriteLine($"[zone] {remote}    empty tunnel payload on channel {channel}");
            return [];
        }

        // ROUND 34 — the c2s half of the click census. Off unless H1Z1_S2C_TRACE is set. Placed
        // before every early return so a traced window has no holes in it; channel 2 (position) is
        // included deliberately, because "did the client also send something else while I clicked"
        // is exactly the question this trace exists to answer.
        ZoneS2cTrace.Inbound(remote, inner);

        // COMBAT. Completes any reload whose timer has expired. Two integer comparisons for a
        // session with no combat state; see ZoneCombat.PumpTimers for why this is here and not on
        // a thread.
        ZoneCombat.PumpTimers(session);

        // Channel 2 is NOT the zone opcode protocol — it is PlayerUpdatePosition with no opcode
        // byte. It must not reach the switch below, and it must not be dropped either: it is
        // 100% of the client's movement input. See ZonePositionUpdate.
        if (channel == PositionChannel)
        {
            return HandlePositionUpdate(session, inner);
        }

        // ROUND 23 (console-tooling), ONE HOOK: the c2s opcodes round 22's click-test counted as
        // UNHANDLED — 0x02, 0x07, 0x11, 0x34, 0x42, 0x45, 0x48, 0x58, 0x72, 0xa3, 0xaa. Every one
        // is named against the reference packer in ZoneClientTelemetry and either answered
        // (0x42/0x0001) or explicitly recorded, which is what the reference server does with it.
        // Placed BEFORE the switch because none of them has a ZoneOpcode member, and after the
        // channel-2 guard because movement is not this protocol. ZoneClientTelemetry.Enabled=false
        // puts every one of them back on the LogUnhandledOnce path, i.e. round 22 exactly.
        if (ZoneClientTelemetry.Handles(inner[0]))
        {
            Console.WriteLine(
                $"[zone] {remote}    tunnelled ch={channel} opcode=0x{inner[0]:x2} "
                    + $"{inner.Length} bytes  {Hex(inner)}");
            return ZoneClientTelemetry.Handle(session, inner);
        }

        var opcode = (ZoneOpcode)inner[0];
        Console.WriteLine(
            $"[zone] {remote}    tunnelled ch={channel} opcode=0x{inner[0]:x2} {inner.Length} bytes"
                + $"  {Hex(inner)}");

        switch (opcode)
        {
            case ZoneOpcode.CommandBase:
                return HandleCommand(session, inner);

            case ZoneOpcode.ClientIsReady:
                // Counted because the Solo load is TWO-STAGE: one ClientIsReady per load, so the
                // second one is the arrival in Z2. That is the in-world predicate the movement
                // speed send waits on — see HandlePositionUpdate.
                session.ClientIsReadyCount++;
                // The transfer recreates the character, so the speed meter's previous position
                // and the client's sequence clock both belong to a character that no longer
                // exists. Measuring across the seam produces one absurd sample.
                session.SpeedMeter.Reset();
                Console.WriteLine(
                    $"[zone] {remote}    ClientIsReady #{session.ClientIsReadyCount} — releasing the "
                        + "loading screen");
                // WAVE 2b: the session overload also carries the wardrobe announce on the first
                // ready. See ZoneClientReady.Build(ZoneSession).
                return ZoneClientReady.Build(session);

            case ZoneOpcode.CharacterBase:
            {
                // ONE byte of sub-opcode, not the u16 LE its 0x09/0x11 neighbours use — law 9 and
                // docs/ghidra-knowledge/01-protocol-opcode-authority.md:202-218. The client's own
                // requests settle it empirically as well: `0f 45 <u64 guid>` arrives as TEN bytes
                // (out/server.log:1399,13793,13795), which only parses with a 1-byte sub.
                const byte FullCharacterDataRequestSub = 0x45;
                const int RequestLength = 1 + 1 + sizeof(ulong);

                // ⚠️ THE CLIENT'S OWN COMPLAINT THAT A REMOTE PLAYER IS DESYNCHRONISED, and the
                // single most valuable line in a two-client log. 0x57 is
                // cCharacterPacketIdRequestMovementVersion in the client's registration table
                // (out/registrations.json, baseOpcode 15 subOpcode 87); it is sent with ANOTHER
                // player's characterId when that player's forwarded position updates are failing
                // the movementVersion gate, which discards them in silence. 33 of these in the
                // two-client capture is what identified the freeze.
                //
                // ANSWERED since 2026-08-20. Round 6 refused to reply because the 0x0f 0x56
                // (cCharacterPacketIdMovementVersion) layout was unevidenced and guessing it would
                // have been an analogy. The capture evidences it — 11 bytes, `0f 56 | u64
                // characterId LE | u8 version` — so ZoneVisibility.OnRequestMovementVersion now
                // sends it. See ZoneMovement.MovementVersion.
                //
                // ⚠️ THE LOUD LINE BELOW STAYS, and its wording is deliberately unchanged: it is
                // the click-test oracle. If it still appears 33 times, the server and that
                // player's client STILL disagree and the answer below did not settle it. If it
                // appears zero times, the spawn-time announce was enough. If it appears a handful
                // of times and then stops, the answer is what settled it. All three readings are
                // useful, and all three need this string to be greppable.
                const byte RequestMovementVersionSub = 0x57;

                if (inner.Length >= 2 + sizeof(ulong) && inner[1] == RequestMovementVersionSub)
                {
                    ulong about = BitConverter.ToUInt64(inner[2..(2 + sizeof(ulong))]);

                    Console.WriteLine(
                        $"[zone] {remote}    ⚠️ [VIS] RequestMovementVersion for 0x{about:x16} — "
                            + "this client is telling us a remote player's movement packets are "
                            + "failing its movementVersion gate, so they are being discarded. See "
                            + "ZoneSession.MovementVersion; if this line appears at all, the "
                            + "server and that player's client still disagree.");

                    return ZoneVisibility.OnRequestMovementVersion(session, about);
                }

                // COMBAT. `0f 20` WeaponStance — the posture half of the weapon state, and the
                // one combat packet whose layout the capture proves outright (26 of them, all
                // 14 bytes, all identical in shape). This server already WRITES it in the spawn
                // burst (ZoneFullEntity.WeaponStance); this is the read side. See ZoneCombat.
                if (inner.Length >= 2 && inner[1] == ZoneCombat.WeaponStanceSub)
                {
                    return ZoneCombat.OnWeaponStance(session, inner);
                }

                if (inner.Length < 2 || inner[1] != FullCharacterDataRequestSub)
                {
                    LogUnhandledOnce(
                        session, "Character", inner.Length > 1 ? inner[1] : 0, inner);
                    return [];
                }

                if (inner.Length < RequestLength)
                {
                    Console.WriteLine(
                        $"[zone] {remote}    FullCharacterDataRequest too short — "
                            + $"{inner.Length} bytes, need {RequestLength}");
                    return [];
                }

                // The one field: characterId, u64 little-endian like every other guid on this
                // protocol (ClientProtocol_1087/character.ts:1101-1108, `uint64string`).
                ulong requested = BitConverter.ToUInt64(inner[2..RequestLength]);

                // VEHICLES (wave r21): a full-data request for a VEHICLE is the client's
                // lightweight->full rebuild, and that rebuild WIPES every state write delivered
                // before it (ZoneMount law 1). Answering it is what re-feeds the possession
                // burst; it returns empty for anything that is not a tracked vehicle, so the
                // player path below is untouched.
                List<byte[]> vehicleRebuild = ZoneMount.OnVehicleFullDataRequest(session, requested);
                if (vehicleRebuild.Count > 0) { return vehicleRebuild; }

                return ZoneVisibility.OnFullCharacterDataRequest(session, requested);
            }

            // COMBAT. Both of these fell through to `default: return []` before this wave, which
            // is why ZoneCombat.Enabled = false restores the pre-wave server exactly.
            // VEHICLES (wave r21). All three were `default: return []` before this wave, which is
            // why ZoneMount.Enabled = false restores the pre-wave server exactly.
            // ROUND 33 (one line). 0xe1 RequestObject had no case at all and fell to the default,
            // which is why it never even printed an UNHANDLED line. See ZoneRequestObject.
            case ZoneOpcode.RequestObject:
                return ZoneRequestObject.Handle(session, inner);

            case ZoneOpcode.MountBase:
                return ZoneMount.OnMount(session, inner);

            case ZoneOpcode.VehicleBase:
                return ZoneMount.OnVehicle(session, inner);

            case ZoneOpcode.PlayerUpdateManagedPosition:
                return ZoneMount.OnManagedPosition(session, inner);

            // ROUND 34 (r34-vehicle) — the CAR BOOST. The click session carried zero c2s 0xa1 and
            // five c2s 0x9f; the boost worked once and then the client refused it with
            // "InitAndAddClientEffect, failed to add busy effectId=90000" because nobody ever
            // answered its Effect.RemoveEffect. See ZoneVehicleEffects.
            case ZoneOpcode.EffectsBase:
                return ZoneVehicleEffects.OnEffects(session, inner);

            case ZoneOpcode.AbilitiesBase:
                // ROUND 25 combat-oracle hook (one line). InitAbility / UpdateAbility for a
                // NON-vehicle ability is a melee swing (the fists) and now resolves in
                // ZoneAbilities; the vehicle turbo still lands in ZoneMount, which ZoneAbilities
                // delegates to.
                return ZoneAbilities.OnAbilities(session, inner);

            case ZoneOpcode.WeaponBase:
                return ZoneCombat.OnWeapon(session, inner);

            case ZoneOpcode.CollisionBase:
                return ZoneCombat.OnCollision(session, inner);

            case ZoneOpcode.GameTimeSync:
                // The client asks again every so often. Answering with the same frozen noon is
                // what keeps the sky put; see ZoneClientReady.GameTimeSync.
                return [ZoneClientReady.GameTimeSync()];

            case ZoneOpcode.KeepAlive:
                // ROUND 33: empty by default — the reference server never answers one. See
                // ZoneHeartbeat.NoKeepAliveReply.
                return ZoneHeartbeat.KeepAlive(inner);

            case ZoneOpcode.Synchronization:
                return [ZoneHeartbeat.Synchronization(inner)];

            // Container.MoveItem — the inventory drag. See ZoneContainers.
            case ZoneOpcode.ContainerBase:
                // ROUND 24: count it. "Nine window opens, zero drags" is the whole inventory
                // finding of three rounds running, and until now establishing it meant a
                // hand-written census of a 15,000-line log. See ZoneInventoryGate.
                ZoneInventoryGate.InboundMoveItem++;
                return ZoneContainers.Handle(session, inner);

            // ROUND 26. AccessedCharacter.EndCharacterAccess — the inventory window closing.
            // One line, declared: the body is ZoneContainers'.
            case ZoneOpcode.AccessedCharacterBase:
                return ZoneContainers.HandleAccessedCharacter(session, inner);

            // ROUND 22. Loadout.SelectSlot — the hotbar keys. See ZoneInventoryActions.
            case ZoneOpcode.LoadoutBase:
                return HandleLoadout(session, inner);

            case ZoneOpcode.WallOfDataBase:
                return HandleWallOfData(session, inner);

            case ZoneOpcode.ItemsBase:
            {
                // 0xad is a u8-sub-opcode family (law 9; opcode authority
                // docs/ghidra-knowledge/01-protocol-opcode-authority.md). The wardrobe click
                // family is 0xad30-0xad35 — see ZoneWardrobe.HandleClick for the field truth and
                // for why the sub-opcode assignments come from registrations.json rather than
                // from the reference's schema names.
                if (inner.Length < 2)
                {
                    Console.WriteLine($"[zone] {remote}    0xad too short — {inner.Length} bytes");
                    return [];
                }

                ushort sub = inner[1];

                if (sub is >= 0x30 and <= 0x35)
                {
                    return ZoneWardrobe.HandleClick(session, sub, inner[2..]);
                }

                // Items.RequestUseItem — every context-menu click and every proximity-panel click.
                // See ZoneItemUse for the 1087 typed-parameter layout and why the 2016 parser
                // overran it.
                if (sub == ZoneItemUse.RequestUseItemSub)
                {
                    ZoneInventoryGate.InboundRequestUseItem++;   // ROUND 24 — see above
                    return ZoneItemUse.Handle(session, inner);
                }

                LogUnhandledOnce(session, "Items", sub, inner);
                return [];
            }

            case ZoneOpcode.StaticViewBase:
            {
                // THREE-byte opcode: u8 0xea then a u16 LITTLE-ENDIAN sub-id, the general rule
                // for multi-byte zone opcodes. The schema's pack case for StaticViewRequest
                // writes a single u8 0x01 (its id is spelled 0xea01, against 0xea0002 for the
                // reply) — that is a schema inconsistency, and following it costs the whole
                // menu: the string reader lands one byte early, the u32 length comes out
                // enormous, and every request is rejected as truncated.
                //
                // MEASURED, not reasoned: in the 2026-08-05 run the client's "kotkdefault"
                // request carried 16 bytes after the first two, and 4 + len("kotkdefault") is
                // 15. Every one of the eleven viewpoints in that run is off by exactly one the
                // same way.
                const ushort StaticViewRequestSubId = 0x0001;

                if (inner.Length < 3 ||
                    BitConverter.ToUInt16(inner[1..3]) != StaticViewRequestSubId)
                {
                    Console.WriteLine(
                        $"[zone] {remote}    0xea sub-id is not StaticViewRequest — ignored, "
                            + $"{inner.Length} bytes");
                    return [];
                }

                // WAVE 2b. The menu mannequin has to EXIST before the camera cut that frames it,
                // so the ghost's packets go out FIRST and the reply is appended after. See
                // ZoneMannequin.
                ZoneStaticView.Resolved view = ZoneStaticView.Resolve(inner[3..]);

                // ROUND 33 (r33-wardrobe). A SCREEN change — kotkdefault / kotkcharacter /
                // kotkappearance — is where the captured reference server dresses the character: item churn,
                // one 0x9502 per apparel slot, the container, then the full 0x9501 TWICE, then the
                // 0xad23 announce (menu-wardrobe-report.md §2.2, P L402-468). A category STRIP
                // (kotkappearancegear*) gets the camera answer alone, as it does on the reference wire.
                // The rebuild goes AFTER view.Packets because the reference's 0x9501 pair is last in the burst.
                // Off-switch: ZoneWardrobe.StaticViewFullRebuild.
                return
                [
                    .. ZoneMannequin.OnStaticView(session, view),
                    .. view.Packets,
                    .. ZoneWardrobe.OnStaticViewScreenChange(session, view.Viewpoint),
                ];
            }

            case ZoneOpcode.PlayerWorldTransferRequest:
                // WAVE r21-match-flow. The client sends this TWICE per successful join — once on
                // the PLAY click and once on the Accept — and the whole retail menu queue lives
                // between the two. ZoneMatchQueue owns that; it also owns the mannequin despawn,
                // the WorldTransferSent flag and the transfer burst, because all three now happen
                // on the ACCEPT rather than on the click. (menu_gap_list.md rows 2.1-2.8.)
                return ZoneMatchQueue.OnTransferRequest(session, inner);

            default:
            {
                // ROUND 21. MatchHistory, InGamePurchase, ContinentBattleInfo and RewardBuffInfo
                // — the requests this server dropped on the floor and the reference answers.
                // Returns [] for everything it does not name, which is what this arm did before.
                List<byte[]> menu = ZoneMenuReplies.Handle(session, inner);

                // ROUND 22 (click-evidence), LOG ONLY. Everything that reaches here and produces
                // nothing is a c2s opcode this server cannot answer — until now it vanished in
                // silence, so a click-test could not tell "handled and nothing to say" from "we
                // have never implemented this". The four opcodes ZoneMenuReplies owns are excluded
                // because an empty list from them is a legitimate answer: 0x98 and 0xb2 are
                // DEFERRED into the ClientIsReady flush before the client is ready (law 6), and
                // 0x27's unanswered subs are ones the reference deliberately ignores too.
                //
                // ROUND 33 (r33-console, item 4): 0x94 joins them. `94 00 00 | u64 characterId`
                // is ProfileStats.GetPlayerProfileStats (profileStats.ts:18-22); the client sends
                // it 2-3 times per gateway session and the captured reference server NEVER ANSWERS IT — the reference's
                // 2026-08-22 capture has five c2s 0x94 and zero s2c 0x94 (opcode_census.txt
                // `cPacketIdProfileStatsBase … c2sx3 … c2sx2`). Silence is therefore the correct
                // behaviour and always was; the only thing wrong was that ours shouted UNHANDLED
                // about it in every click-test log. Wire-identical before and after.
                if (menu.Count == 0 && inner[0] is not (0x68 or 0x27 or 0x94 or 0x98 or 0xb2))
                {
                    LogUnhandledOnce(session, string.Empty, -1, inner);
                }

                return menu;
            }
        }
    }

    /// <summary>
    /// ROUND 22 — the inbound Loadout family (<c>0x87</c>), which had no case at all until now.
    ///
    /// <para>
    /// <b>u8 sub</b> (law 2, and Ghidra 2026-08-13: the 0x87 dispatcher <c>FUN_1405c9f60</c> reads
    /// <c>(char)*(payload+1)</c>). The subs the CLIENT sends are <c>0x02</c> SelectLoadout,
    /// <c>0x06</c> SelectSlot and <c>0x07</c> CreateCustomLoadout (loadout.ts). Only SelectSlot is
    /// served; the other two are logged with their hex, because a KOTK player has exactly one
    /// loadout and cannot create another.
    /// </para>
    /// </summary>
    private static List<byte[]> HandleLoadout(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        const byte SelectLoadoutSub = 0x02;
        const byte SelectSlotSub = 0x06;
        const byte CreateCustomLoadoutSub = 0x07;

        if (inner.Length < 2)
        {
            Console.WriteLine(
                $"[INV] {session.Remote}    ⚠️ Loadout packet is {inner.Length} bytes — too short "
                    + "to carry a sub-opcode");
            return [];
        }

        byte sub = inner[1];

        if (sub == SelectSlotSub)
        {
            // 8706 | u32 unknownDword1 | u32 slotId | u32 unknownDword2 = 14 B, oracle-verified
            // (tools/tsoracle/inventory/pack.js Loadout.SelectSlot).
            const int SelectSlotBytes = 14;

            if (inner.Length < SelectSlotBytes)
            {
                Console.WriteLine(
                    $"[INV] {session.Remote}    ⚠️ Loadout.SelectSlot is {inner.Length} bytes, the "
                        + $"reference packer emits {SelectSlotBytes} — hex "
                        + $"{Convert.ToHexString(inner).ToLowerInvariant()}");
                return [];
            }

            uint slotId = BitConverter.ToUInt32(inner[6..10]);

            return ZoneInventoryActions.TrySelectSlot(session, slotId, out List<byte[]> drawn)
                ? drawn
                : [];
        }

        Console.WriteLine(
            $"[INV] {session.Remote}    ⚠️ Loadout sub=0x{sub:x2} ("
                + sub switch
                {
                    SelectLoadoutSub => "SelectLoadout — this server has ONE loadout, "
                        + $"{ZoneLoadout.ActiveLoadoutId}",
                    CreateCustomLoadoutSub => "CreateCustomLoadout — not a KOTK feature",
                    0x04 => "SetLoadoutSlots (s2c!)",
                    0x05 => "SetLoadoutSlot (s2c!)",
                    _ => "unknown",
                }
                + $") — no handler, ignored ({inner.Length} bytes) hex "
                + $"{Convert.ToHexString(inner).ToLowerInvariant()}");

        return [];
    }

    /// <summary>
    /// WallOfData (0x9b) — telemetry, and one packet that matters.
    ///
    /// <para>
    /// Sub 0x05 is <c>WallOfData.UIEvent</c>: three strings, <c>object</c> / <c>function</c> /
    /// <c>argument</c>. <b>It is the only way the server learns the wardrobe has been opened.</b>
    /// The stock appearance UI sends ZERO 0xad packets while browsing — the reference confirmed
    /// that directly (60 UIEvents, 0 inbound Items.* in one browsing session) — so this channel
    /// is the wardrobe's entire upstream until a tile is actually clicked.
    /// </para>
    /// <para>
    /// This server ignored the whole family until 2026-08-15, which is why the wardrobe was
    /// announced once at login and never again. The 18:43 click-test log carries 92 inbound 0x9b
    /// packets on channel 1, <c>CUSTOMIZATION_WINDOW</c> among them, every one dropped.
    /// </para>
    /// <para>
    /// Everything else on 0x9b is genuinely telemetry — <c>ClientSystemInfo</c> (a driver-version
    /// JSON blob), <c>PlayerKeyboard</c>, <c>ClientTransition</c> — and is logged at most once
    /// rather than answered.
    /// </para>
    /// </summary>
    private static List<byte[]> HandleWallOfData(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        const byte UiEventSub = 0x05;

        if (inner.Length < 2 || inner[1] != UiEventSub)
        {
            return [];
        }

        ReadOnlySpan<byte> body = inner[2..];

        if (!TryReadString(ref body, out string uiObject)
            || !TryReadString(ref body, out string uiFunction)
            || !TryReadString(ref body, out string uiArgument))
        {
            Console.WriteLine(
                $"[zone] {session.Remote}    [UIEVENT] truncated, {inner.Length} bytes");
            return [];
        }

        Console.WriteLine(
            $"[zone] {session.Remote}    [UIEVENT] object=\"{uiObject}\" "
                + $"function=\"{uiFunction}\" argument=\"{uiArgument}\"");

        // ROUND 21. The greppable one-line form — the free click-test oracle.
        ZoneMenuReplies.LogUiEvent(uiObject, uiFunction);

        // ROUND 39 — the post-teleport HUD rebuild emits fresh TabNavigationWindow/open and
        // InventoryWindow/open events under the canopy even after access was revoked. Intercept
        // before the ordinary opening freeze and window bundle: these are restore noise, not a
        // player Tab press, and must neither root the parachutist nor grant the panel again.
        if (ZoneDropAccess.SuppressInventoryOpenDuringDrop
            && session.Match.DropActive
            && uiFunction == "open"
            && (uiObject == InventoryWindow || uiObject == TabNavigationWindow))
        {
            return ZoneDropAccess.SuppressDropUiOpen(session, uiObject);
        }

        // ROUND 33 (r33-vehicles) — THE INVENTORY FREEZE, and it is the FIRST thing answered
        // because it is the first thing he answers: 7-42 ms after the UIEvent, before any of the
        // window bundle below. See ZoneMovement.InventoryFreezeSpeed for the ten captured packets
        // and for why this contradicts two files' worth of "the reference sends no
        // ModifyMovementSpeed".
        List<byte[]> freeze = [];

        if (ZoneMovement.InventoryFreezeSpeed
            && (uiObject == InventoryWindow || uiObject == TabNavigationWindow)
            && uiFunction is "open" or "close")
        {
            bool opening = uiFunction == "open";
            freeze.AddRange(
                ZoneMovement.TransitionInventoryFreeze(
                    session, opening, $"{uiObject}/{uiFunction}"));
        }

        // THE INVENTORY WINDOW OPENING, and it is the only signal we get that it did. The 2017
        // client never sends FirstTimeEvent.NotifySystem — the reference's only populate trigger —
        // so the panel, the container store, the loadout grid and the self-access grant all ride
        // this event instead. Order is the reference's own (zonepackethandlers.ts:1518-1544):
        // proximity, then the container STORE, then the loadout packet whose client-side apply
        // rebuilds the grids, then the access grant.
        if (uiObject == InventoryWindow)
        {
            if (uiFunction == "open")
            {
                session.InventoryWindowOpen = true;

                // ROUND 23 — TWO CHANGES, both from the client's own UI decompile
                // (out/inventory_ui_bindings_native_20260815.c):
                //
                //   * `Container.UpdateEquippedContainer` (0xc9 sub 6) is now sent after the
                //     store. Sub 2 is STORE-ONLY — "SendSelf and 0xc902 store only" — and the
                //     exhaustive list of container-grid rebuild triggers is FUN_1405ca4f0
                //     (0x8704), FUN_1405ca780 (0x87 sub 5), FUN_1405cac00 and FUN_1405c9c40
                //     (0xc9 sub 6). Opening the window used to store the container and never ask
                //     the grid to redraw, which is the "CARRYING 12/200 over a blank rectangle"
                //     the 21:16 session photographed.
                //   * the loadout goes out as ZoneLoadout.Burst — profile, then which loadout is
                //     current, then its contents. See ZoneLoadout.SendKotkProfile.
                // ROUND 24 — THE ORDER IS NOW A DECLARED HYPOTHESIS. See
                // ZoneInventory.GateOrderedWindowBundle for the client evidence and for what
                // flipping it restores. Everything in the bundle is the same set of packets;
                // only the sequence changes.
                // ROUND 25 — ONE LINE, DECLARED. The order is no longer a hypothesis: the
                // reference session answers all nine of its InventoryWindow opens with exactly
                // f9 01 -> c9 02 -> 87 04 -> f1 01. See ZoneInventory.WindowBundleOrder.
                List<byte[]> windowBundle = ZoneInventory.WindowOpenBundle(session);

                ZoneInventoryGate.OnWindowOpened(
                    session, windowBundle.Count, windowBundle.Sum(p => p.Length));

                return
                [
                    .. freeze,
                    .. windowBundle,

                    // ROUND 23 character-render hook (one line). SetLoadoutSlots above runs the
                    // client-side self-apply that re-derives every loadout-backed wearable slot
                    // from the client's OWN item definitions - where the KOTK wearables have an
                    // EMPTY MODEL_NAME - and so STRIPS them. Law 3: the visual writer goes LAST.
                    // This burst fired twice in the 21:16 session with no 0x95 after it, and the
                    // player had no body for 17 s. Off-switch:
                    // ZoneCharacterEquipment.ReassertAfterStrip.
                    .. ZoneCharacterEquipment.Reassert(session, "SetLoadoutSlots"),
                ];
            }

            if (uiFunction == "close")
            {
                session.InventoryWindowOpen = false;

                // ROUND 35 (r35-parachute), ONE LINE. The grant that went out with this window's
                // open burst is a UI variable in the client, and until round 35 nothing ever wrote
                // it back to FALSE — so every HUD rebuild after the first Tab press of a session
                // found a live character access and put the Tab panel back, which is the inventory
                // that opened itself under the parachute canopy. Closing the panel gives the
                // access back. Switch ZoneDropAccess.RevokeAccessOnWindowClose.
                if (ZoneDropAccess.RevokeAccessOnWindowClose)
                {
                    return [.. freeze, .. ZoneDropAccess.Revoke(session, "InventoryWindow close")];
                }
            }

            return freeze;
        }

        if (uiObject != CustomizationWindow)
        {
            return freeze;
        }

        if (uiFunction == "open")
        {
            // Re-announce the whole wardrobe, and make sure the ghost the appearance cameras
            // frame exists even if the window was opened without a camera request. Idempotent:
            // the same packets the ClientIsReady path sends, and the mannequin prewarm is a
            // no-op once spawned.
            // ROUND 29 (click 12:55): with the managers gone from the ready reply the login dress
            // finally stayed on — and the purple fallback body moved HERE, because this burst
            // sends the managers (whose recomposite's fallback is the last writer, see close)
            // with NO equipment packet after them and no heal. Same cure as close: at most one
            // SetCharacterEquipment LAST, then the 750 ms heal. Off-switch: DressAfterWardrobeOpen.
            // ROUND 33 (r33-wardrobe) — AND NOW NEITHER OF THEM GOES OUT. the captured reference server
            // sends no equipment on a wardrobe open, no equipment on a close, and nothing at all
            // while a category strip is browsed (menu-wardrobe-report.md §2.5); the outfit only
            // ever reaches the reference wire inside the screen-change rebuild (§2.2), which
            // ZoneWardrobe.OnStaticViewScreenChange now reproduces on the very packet the client
            // sends when it opens or leaves the appearance screen. The delayed heal armed below
            // was the round-29 "random vest": a second full 0x9501 fired by the sweep 750 ms
            // later, landing mid-browse, stripping the whole attachment group for one frame and
            // then overwriting the client's local preview. Off-switch:
            // ZoneWardrobe.NoLocalWardrobePreview.
#pragma warning disable CS0162 // The OFF rows of NoLocalWardrobePreview — deliberate.
            if (DressAfterWardrobeOpen && !ZoneWardrobe.NoLocalWardrobePreview)
            {
                Console.WriteLine(
                    $"[zone] {session.Remote}    [UIEVENT] wardrobe opened — announce, then "
                        + $"re-dressing from the current outfit, then a heal in {DressHealMs} ms");
                session.DressHealDueAt = DateTime.UtcNow.AddMilliseconds(DressHealMs);
            }
            else if (ZoneWardrobe.NoLocalWardrobePreview)
            {
                Console.WriteLine(
                    $"[zone] {session.Remote}    [UIEVENT] wardrobe opened — announce only, no "
                        + "equipment and no heal (NoLocalWardrobePreview); the dress rides the "
                        + "next ea 01 screen change, as the reference's does");
            }

            return
            [
                .. ZoneWardrobe.Announce(session, "CUSTOMIZATION_WINDOW/open"),
                .. ZoneMannequin.Prewarm(session),
                .. ZoneMannequin.Redress(session),
                .. DressAfterWardrobeOpen && !ZoneWardrobe.NoLocalWardrobePreview
                    ? (byte[][])[ZoneCharacterEquipment.BuildAndRecord(session, "wardrobe opened")]
                    : [],

                // ROUND 34 — the PURPLE SUIT. The announce above is the burst that carries
                // 0xad10/0xad22/0xad27/0xad23, and round 33 left it with no equipment behind it.
                // The client answered it 8 ms later by compositing SurvivorMale_Chest_Jacket_Suit
                // + SurvivorMale_Legs_Pants_Slacks out of its own manager state
                // (AttachmentProcessor.log 7321848/7321862, recording t=22.5 s). Per-slot 0x9502,
                // LAST, costs 6-9 ms of churn instead of the 76-534 ms a full dress costs here.
                // Off-switch: ZoneWardrobe.DressAfterManagers.
                .. ZoneWardrobe.DressAfterManagerBurst(session, "wardrobe open managers"),
            ];
#pragma warning restore CS0162
        }

        if (uiFunction == "close")
        {
            // While the window is open the client rebuilds the local character's composite from
            // its OWN skin-item preview data, and that group can resolve to zero attachments —
            // "ProxiedCharacterAttachmentGroup has no entries!" — after which it falls back to
            // the base actor plus default underwear and STAYS there. No server packet in that
            // window carries attachment data, so the recovery has to be sent on close.
            //
            // 2026-08-15 CLICK-TEST: "when I back out of appearance they all go grey". The
            // equipment packet this used to send alone was already CORRECT — log 18:45 line 3098,
            // nine slots, seven tinted, every shader group populated — so the tint was not lost on
            // the way out. Two things are sent with it now, and neither replaces it:
            //
            //   * A MANAGER RESYNC FIRST. 0xad22's worn list is what the client composites the
            //     local character from at close, and ours was stale: the per-click 0xad23 cannot
            //     carry a slot id, so the worn rows the client held were still the nine defaults
            //     from before the first click. See ZoneWardrobe.ResyncManagers.
            //   * A DELAYED RE-SEND AFTER. The client's recomposite runs on its own schedule and
            //     can land after our packet, in which case it is the last writer and its untinted
            //     result is what stays on screen. Reordering inside one burst cannot beat that;
            //     only speaking again later can. The reference reaches for exactly this mechanism
            //     in the same situation (LOGIN_DRESS_HEAL_MS).
            //
            // ORDER IS LAW 2 AND THE ROUND-11 LESSON AT ONCE: managers first, then AT MOST ONE
            // SetCharacterEquipment, LAST. The resync drives the client's recomposite, so sending
            // it after the equipment would hand the fallback body the last word — which is
            // precisely what made the reference's per-click burst stop changing the model.
            Console.WriteLine(
                $"[zone] {session.Remote}    [UIEVENT] wardrobe closed — manager resync, then "
                    + $"re-dressing from the current outfit, then a heal in {DressHealMs} ms");

            // ROUND 33 — same cure as open, same evidence. Leaving the appearance screen IS an
            // `ea 01 kotkdefault`/`kotkcharacter` on the reference wire, and the rebuild that answers it
            // ends in the full 0x9501 twice — so the recovery this close-path dress was written
            // for in round 23 still happens, on the packet the reference server hangs it on, without a
            // second uncorrelated writer racing the client's recomposite.
            // Off-switch: ZoneWardrobe.NoLocalWardrobePreview.
            if (ZoneWardrobe.NoLocalWardrobePreview)
            {
                Console.WriteLine(
                    $"[zone] {session.Remote}    [UIEVENT] wardrobe closed — manager resync only, "
                        + "no equipment and no heal (NoLocalWardrobePreview); the dress rides the "
                        + "ea 01 screen change the client sends on the way out");

                ZoneVisibility.Redress(session, "the wardrobe closed");

                // ROUND 34 — the same last-writer rule as open, and the same proof: the suit came
                // back 6 ms after this resync at 18:55:57 (AttachmentProcessor.log 7328401).
                // Off-switch: ZoneWardrobe.DressAfterManagers.
                return
                [
                    .. ZoneWardrobe.ResyncManagers(session, "CUSTOMIZATION_WINDOW/close"),
                    .. ZoneWardrobe.DressAfterManagerBurst(session, "wardrobe close managers"),
                ];
            }

#pragma warning disable CS0162 // The OFF row of NoLocalWardrobePreview — deliberate.
            session.DressHealDueAt = DateTime.UtcNow.AddMilliseconds(DressHealMs);

            // And tell everybody who can SEE this player, which until now nothing did: the burst in
            // ZoneVisibility.EnsureSpawned dressed them once and no later re-dress ever left the
            // session it was built for. See ZoneVisibility.Redress.
            ZoneVisibility.Redress(session, "the wardrobe closed");

            return
            [
                .. ZoneWardrobe.ResyncManagers(session, "CUSTOMIZATION_WINDOW/close"),

                // ROUND 24 equipment-resend hook (one line). BuildAndRecord, not Build - see the
                // round-24 remarks on ZoneCharacterEquipment.Build(ZoneSession): Build() is pure
                // again, so a path that SENDS the packet directly has to record it.
                ZoneCharacterEquipment.BuildAndRecord(session, "wardrobe closed"),
            ];
#pragma warning restore CS0162
        }

        return [];
    }

    /// <summary>
    /// The UI object name the wardrobe reports under. Verbatim from the client — it is the one
    /// UIEvent object in the whole set that is SHOUTED rather than CamelCased, so it is easy to
    /// mistype from memory.
    /// </summary>
    private const string CustomizationWindow = "CUSTOMIZATION_WINDOW";

    /// <summary>
    /// The UI object name the inventory reports under. CamelCased, unlike its shouted neighbour —
    /// matched with <c>==</c>, case-sensitively, exactly as the reference does.
    /// </summary>
    private const string InventoryWindow = "InventoryWindow";

    /// <summary>
    /// The OTHER window the captured reference server roots the player for — the Tab overlay. It reaches
    /// this handler as <c>9b 05 "TabNavigationWindow" "open"|"close"</c>, and three of the ten
    /// captured <c>1120</c>s answer it (<c>packets_1119_53544.log</c> +22692, +30570, +32486).
    /// Nothing else in this server reacts to it; see
    /// <see cref="ZoneMovement.InventoryFreezeSpeed"/>.
    /// </summary>
    private const string TabNavigationWindow = "TabNavigationWindow";

    /// <summary>
    /// How long after the wardrobe closes to re-send the equipment one final time, in
    /// milliseconds. 0 disables the heal, which is the off-switch if it ever causes a flicker.
    ///
    /// <para>
    /// 750 ms is chosen the way the reference chose its own heal delay — comfortably past the
    /// client-side apply it exists to outlast, and comfortably short of the player reaching
    /// anything else. The reference measured its equivalent race at ~400 ms (a third, redundant
    /// dress arriving 0.4 s after a screen switch was the one the user saw take effect) and set
    /// its login heal at 1,750 ms against a ~3 s window. This one only has to beat a recomposite
    /// triggered by the close it is armed from.
    /// </para>
    /// <para>
    /// It is a DEADLINE, not a timer: this server has no push channel, so it rides out on the
    /// next inbound packet past the deadline. The client sends KeepAlive and position updates
    /// continuously, so "next inbound packet" is a few tens of milliseconds. See
    /// <see cref="DrainDressHeal"/>.
    /// </para>
    /// </summary>
    /// <summary>The wardrobe OPEN burst ends with one SetCharacterEquipment and arms the heal,
    /// exactly like close — the manager packets it carries trigger the client's recomposite whose
    /// fallback body (paper bag / purple suit) otherwise stays on screen while the window is open
    /// (click-proven 2026-08-22 12:55). OFF = rounds 21-29.</summary>
    private const bool DressAfterWardrobeOpen = true;

    private const int DressHealMs = 750;

    /// <summary>
    /// Fires the wardrobe-close dress heal once its deadline has passed. Same deferred-work
    /// pattern as the mannequin's settle re-dress, and drained from the same place.
    /// </summary>
    private static List<byte[]> DrainDressHeal(ZoneSession session)
    {
        if (session.DressHealDueAt is not { } due || DateTime.UtcNow < due)
        {
            return [];
        }

        session.DressHealDueAt = null;

        // A heal must never outlive the menu: once the transfer burst has gone out, the character
        // is being rebuilt in another world and this packet would be describing the wrong one.
        if (session.WorldTransferSent)
        {
            return [];
        }

        Console.WriteLine(
            $"[zone] {session.Remote}    [SKIN] dress heal — re-sending the outfit {DressHealMs} ms "
                + "after the wardrobe closed, so the client's own recomposite is not the last word");

        // ROUND 24 equipment-resend hook (one line). BuildAndRecord, not Build.
        return [ZoneCharacterEquipment.BuildAndRecord(session, "wardrobe dress heal")];
    }

    /// <summary>u32 length + raw bytes, advancing the span. Returns false rather than throwing on
    /// a short read: a malformed telemetry packet must not kill the session.</summary>
    private static bool TryReadString(ref ReadOnlySpan<byte> body, out string value)
    {
        value = string.Empty;

        if (body.Length < 4)
        {
            return false;
        }

        uint length = BitConverter.ToUInt32(body[..4]);
        if (length > (uint)(body.Length - 4))
        {
            return false;
        }

        value = System.Text.Encoding.UTF8.GetString(body.Slice(4, (int)length));
        body = body[(4 + (int)length)..];
        return true;
    }

    /// <summary>
    /// The gateway channel that carries movement rather than zone packets. Channels 0 and 1 are
    /// both zone-protocol channels and both must reach the opcode switch — the reference shares
    /// one branch for them, and the C server measured that gating channel 1 out killed the Solo
    /// transfer outright (it carries PlayerWorldTransferRequest).
    /// </summary>
    private const int PositionChannel = 2;

    /// <summary>
    /// How close the player must be for an interaction prompt to be offered, in world units.
    /// The reference gates every InteractionString reply on a radius check; without one the
    /// prompt shows from anywhere on the map, because the CLIENT does not range-check — it asks
    /// about whatever it is looking at and trusts the server's answer.
    /// </summary>
    private const float InteractionDistance = ZoneProximity.InteractReach;

    /// <summary>
    /// ROUND 23 (inventory-slots): the PICKUP reach is a different, tighter number and it lives
    /// in <see cref="ZoneProximity.PickupReach"/> — the reference's
    /// <c>proximityItemsDistance + 0.2</c>. This 4 is only the distance at which a PROMPT is
    /// offered.
    /// </summary>

    private static readonly OneTimeNotice PositionNotice =
        new("first PlayerUpdatePosition decoded from gateway channel 2");

    /// <summary>
    /// Decodes the movement stream, measures the character's real ground speed from it, and is
    /// the trigger point for the one-shot movement speed correction.
    ///
    /// This is also the only place a server packet is sent in reply to channel 2. The reference
    /// never reflects position back to the sender — it broadcasts to OTHER clients — so nothing
    /// here echoes the update. The C server used to, with an all-zero position, because its
    /// decoder read every field into the session and none into the object it echoed.
    /// </summary>
    /// <summary>
    /// CommandBase (0x09) — the client's interaction traffic, which has been arriving and being
    /// dropped since the first entity was spawned.
    ///
    /// <para>
    /// Standing beside a vehicle the client sends <c>InteractionString</c> (0x002d) carrying that
    /// vehicle's guid, and pressing the interact key sends <c>InteractRequest</c> (0x0007). Both
    /// name the target by the exact guid this server assigned it, so no lookup table is needed to
    /// tell what the player is pointing at — the client has already resolved it.
    /// </para>
    /// <para>
    /// Sub-opcode is a u16 LITTLE-endian, consistent with every other multi-byte zone opcode
    /// here. The 19-byte <c>InteractionString</c> in the last capture matched the reference
    /// layout exactly under that reading, which is what confirms it for base 0x09.
    /// </para>
    /// </summary>
    private static List<byte[]> HandleCommand(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        const ushort InteractRequest = 0x0007;
        const ushort InteractionString = 0x002d;

        IPEndPoint remote = session.Remote;

        if (inner.Length < 3)
        {
            Console.WriteLine($"[zone] {remote}    CommandBase too short — {inner.Length} bytes");
            return [];
        }

        ushort sub = BitConverter.ToUInt16(inner[1..3]);

        // ExecuteCommand (the chat / F8-console command packet) carries a command hash + an
        // argument string, NOT the u64 targetId shape the interaction subs below assume — so it
        // gets its OWN parse path. This is the admin/GM command dispatcher; see
        // ZoneCommands and docs/admin-commands-plan-20260816.md.
        if (sub is ZoneCommands.ExecuteCommandSub or ZoneCommands.ZoneExecuteCommandSub)
        {
            return ZoneCommands.ExecuteCommand(session, inner);
        }

        // r22 skins-tint hook: Command.ItemDefinitionRequest (0x0045). With
        // ZoneItemDefinitions.SendUpfrontItemDefinitions off this is the only route a definition
        // takes to the client, so it must be answered rather than logged and dropped.
        if (sub == ZoneItemDefinitions.ItemDefinitionRequestSub)
        {
            return ZoneItemDefinitions.HandleItemDefinitionRequest(session, inner);
        }

        // KOTK crafting. RecipeBase already advertises these rows to the client; 09/001a is the
        // button press carrying recipeId + count and must be routed before the generic telemetry
        // branch can classify it as an unknown command.
        if (sub == ZoneCrafting.RecipeStartSub)
        {
            return ZoneCrafting.Handle(session, inner);
        }

        // ROUND 23 — ONE-LINE HOOK (inventory-slots). Command.PlayerSelect: the PROXIMITY-panel
        // click. Decoded in ZoneInteraction.PlayerSelect; it carries the player's characterId AND
        // the selected entity's guid, so it needs its own parse rather than the single-guid shape
        // the two subs below share.
        if (sub == ZoneInteraction.PlayerSelectSub)
        {
            return ZoneInteraction.PlayerSelect(session, inner);
        }

        // ROUND 23 (console-tooling), ONE HOOK: the 0x09 subs the click-test counted as unhandled —
        // 0x0008 InteractCancel, 0x0016 FreeInteractionNpc (which the reference ECHOES back),
        // 0x004c SetInWater, 0x004d ClearInWater. 0x0015 PlayerSelect is deliberately NOT one of
        // them — it is the loot-interaction packet and it is answered by the inventory-slots hook
        // directly above, which runs first.
        if (ZoneClientTelemetry.TryHandleCommandSub(session, sub, inner, out List<byte[]> telemetry))
        {
            return telemetry;
        }

        if (sub is not (InteractRequest or InteractionString) || inner.Length < 11)
        {
            // ROUND 22: once per (sub, session) with hex, not once per packet. 0x004c/0x004d are
            // client polls that repeated 57 times each in the 2026-08-20 click.
            LogUnhandledOnce(session, "Command", sub, inner);
            return [];
        }

        // Both packets name their target the same way: a u64 guid straight after the opcode.
        ulong targetId = BitConverter.ToUInt64(inner[3..11]);

        // The client polls this whenever the player is near something it thinks is interactable,
        // and it will not bind the interact key until it gets a prompt back. Answering it is
        // what makes InteractRequest possible at all.
        // ROUND 25 — ONE-LINE HOOK (interaction-oracle). The whole of this branch moved into
        // ZoneInteraction.OnInteractionString, unchanged apart from logging: the prompt's decision
        // now lives in the same file as the writer that answers it, and every ask/answer/refusal
        // is named in the log (the 19:24 session could not tell "the client never asked" from "we
        // never answered", and for doors those are very different bugs).
        if (sub == InteractionString)
        {
            return ZoneInteraction.OnInteractionString(session, targetId, InRange(session, targetId));
        }

        // Doors, and the whole of door interaction: ONE DoorState per press, no debounce. See
        // ZoneDoors — the client animates the swing itself from there.
        if (ZoneWorldObjects.TryGet(targetId, out WorldEntity target)
            && target.Kind == WorldEntityKind.Door)
        {
            bool duringReload = ZoneCombat.IsReloading(session);
            byte[]? doorState = ZoneDoors.Toggle(target);

            // ROUND 34 — null means the swing guard swallowed this request because the leaf is
            // still moving (ZoneDoors.ReferenceDoorToggle). Send nothing and, crucially, broadcast
            // nothing: the door's state has not changed, so every viewer already has it right.
            if (doorState is null)
            {
                return [];
            }

            // WorldEntity.IsOpen was already shared; the PACKET was not, so a door one player
            // opened stayed shut on every other screen while the server believed it was open —
            // and the next person to press it would be sent "close" for a door they saw closed.
            // Same packet, same bytes, to everyone who has this door spawned.
            BroadcastToViewersOf(session, targetId, doorState);

            if (duringReload)
            {
                Console.WriteLine(
                    $"[DOOR] {remote} opened/toggled 0x{targetId:x16} DURING RELOAD — accepted, "
                        + $"door IsOpen={target.IsOpen}, reload still running="
                        + ZoneCombat.IsReloading(session));
            }

            return [doorState];
        }

        // Streamed ground loot. GRANT FIRST, remove second — and remove only if the grant
        // succeeded.
        //
        // Until 2026-08-15 this removed the entity and granted nothing, so from the player's side
        // F simply deleted the item ("items spawn on the floor but I cant interact with them —
        // disappear when I press F"). The order matters for the failure case as much as the
        // success one: a full container must leave the item standing where it is, which is what
        // the reference does (lootContainerItem answers a full container with
        // NoSpaceNotification and leaves the ItemObject alone).
        //
        // A granted item stays in the spawned set ON PURPOSE. Removing it there would mark it
        // unsent, and the next streaming pass — the player is standing on it, so within a
        // fraction of a second — would put it straight back. Leaving it marked keeps it gone for
        // the session, and it is still in the world model, so a relog restores it rather than
        // leaving a permanent hole that nothing in the data could explain.
        // Streamed ground loot. One method, three callers — see ZoneLoot.Pickup, which also
        // serves the proximity panel and the context menu. Everything this branch used to do
        // inline (claim, grant, effect, removal, fan-out) moved there unchanged so that F and a
        // panel click cannot drift apart.
        if (target is { Kind: WorldEntityKind.Loot })
        {
            return ZoneLoot.Pickup(session, target, "interact");
        }

        // ROUND 24 — ONE-LINE HOOK (vehicle-entry). This was an unconditional MountRequest. The
        // reference's CommandInteractRequest calls entity.OnPlayerSelect
        // (zonepackethandlers.ts:1736), and Vehicle2016.OnPlayerSelect's FIRST branch DISMOUNTS a
        // seated player — a second exit route that the client's own VehicleCannotExit predicate
        // cannot veto. See ZoneMount.OnVehicleSelect / ZoneMount.VehicleSelectRoute.
        if (target is { Kind: WorldEntityKind.Vehicle })
        {
            return ZoneMount.OnVehicleSelect(session, targetId, "InteractRequest");
        }

        // Loot bags: the visible half of picking one up. The bag is removed from the world and
        // nothing enters an inventory — containers are their own packet family and are not
        // implemented, so this is deliberately a placeholder rather than a half-built system.
        if (ZoneNpcs.IsLoot(targetId))
        {
            Console.WriteLine(
                $"[zone] {remote}    InteractRequest on loot 0x{targetId:x16} — removing");
            return [ZoneInteraction.Remove(targetId)];
        }

        // /spawncar cars and match parachutes are not in the world table and not in the two
        // hardcoded slots — they live only in ZoneVehicleRegistry.
        if (!ZoneVehicles.IsVehicle(targetId) && !ZoneVehicleRegistry.TryGet(targetId, out _))
        {
            Console.WriteLine(
                $"[zone] {remote}    InteractRequest on 0x{targetId:x16} — not a vehicle, ignored");
            return [];
        }

        // ROUND 24 — ONE-LINE HOOK (vehicle-entry), same change as the world-vehicle branch above:
        // seat choice, driver flag, managed object, engine and the fan-out all still live in
        // ZoneMount.MountRequest, but whether this press MEANS "get in" is now decided there too.
        return ZoneMount.OnVehicleSelect(session, targetId, "InteractRequest");
    }

    /// <summary>
    /// Whether the player is close enough to the entity to be offered a prompt.
    ///
    /// <para>
    /// Distance is measured on the XZ plane. Y is up in Forgelight, and including it would make
    /// a vehicle on the floor below feel nearer than one across the road — the same trap that
    /// made falling read as movement in the speed meter.
    /// </para>
    /// <para>
    /// Fails OPEN when no position has been seen yet: on arrival the client asks about nearby
    /// entities before its first movement packet, and refusing every prompt until the player
    /// moves would be a worse bug than a prompt half a second early.
    /// </para>
    /// </summary>
    private static bool InRange(ZoneSession session, ulong targetId)
    {
        if (!session.HasPlayerPosition) return true;

        float x;
        float z;

        if (ZoneWorldObjects.TryGet(targetId, out WorldEntity world))
        {
            (x, z) = (world.X, world.Z);
        }
        else if (ZoneVehicleRegistry.TryGet(targetId, out VehicleInstance runtimeVehicle))
        {
            (x, z) = (runtimeVehicle.X, runtimeVehicle.Z);
        }
        else if (!ZoneVehicles.TryGetPosition(targetId, out x, out _, out z)
            && !ZoneNpcs.TryGetPosition(targetId, out x, out _, out z))
        {
            return false;
        }

        float dx = x - session.PlayerX;
        float dz = z - session.PlayerZ;

        return (dx * dx) + (dz * dz) <= InteractionDistance * InteractionDistance;
    }

    private static List<byte[]> HandlePositionUpdate(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        IPEndPoint remote = session.Remote;
        ZonePositionUpdate.Update? parsed = ZonePositionUpdate.Parse(inner);

        if (parsed is not { } update)
        {
            Console.WriteLine(
                $"[zone] {remote}    position update truncated, {inner.Length} bytes  {Hex(inner)}");
            return [];
        }

        PositionNotice.Fire(
            $"flags=0x{update.Flags:x4} sequence={update.Sequence} {inner.Length} bytes. "
                + "Channel 2 has NO opcode byte — if these fields look like garbage, that is the "
                + "first thing to doubt, not the varint readers.");

        session.PositionSamples++;

        // Kept so interaction can be range-gated. Position is optional per packet — the client
        // omits it when nothing moved — so each axis is carried forward rather than overwritten
        // with a null, otherwise the player teleports to the origin between updates and every
        // prompt in the world goes out of range at once.
        session.PlayerX = update.X ?? session.PlayerX;
        session.PlayerY = update.Y ?? session.PlayerY;
        session.PlayerZ = update.Z ?? session.PlayerZ;
        session.HasPlayerPosition |= update.X is not null;

        // ROUND 39 (r39-npc), one line: the facing, carried forward like the position. See
        // ZoneSession.LastOrientation.
        session.LastOrientation = update.Orientation ?? session.LastOrientation;

        // ROUND 33 (r33-vehicles), one counter. A SEATED player's own client keeps streaming
        // position at 45 Hz — proven, 1,898 packets out of 1,898, in the reference implementation's admin capture
        // — and this counts those so ZoneMount.SeatedRidersOwnPosition can stand its ride-along
        // down once the client has proved it is talking. Reset to 0 whenever they are on foot, so
        // it is always "since this player sat down".
        session.SeatedPositionUpdates =
            session.MountedVehicle != 0 && update.X is not null
                ? session.SeatedPositionUpdates + 1
                : 0;

        // ROUND 24 — ONE-LINE HOOK (vehicle-entry). Throttled to twice a minute per session and
        // silent while its verdict is unchanged; it prints how far the nearest vehicle ENTITY is,
        // so a click test's log states on its own whether the cars on screen were ours or the
        // map's. See ZoneVehicleProbe.WatchNearestVehicle / ZoneVehicleProbe.EntryProbe.
        ZoneVehicleProbe.WatchNearestVehicle(session);

        // stance is optional per packet and is absent from most of them, which is why nearly every
        // [SPEED] line printed an empty one. It is STATE, not an event — it persists until the
        // client sends a new value — so carrying the last seen value forward is the correct
        // reading, and it is what makes a posture correlatable with the speed on the same line.
        //
        // ⚠️ CAVEAT ON THE CARRY-FORWARD. The client's OWN decoder (FUN_140373bb0) zeroes its copy
        // of this field at the top of every decode, so in the canonical decoder an absent 0x1 flag
        // means "reset to 0", not "unchanged". That is the RECEIVE path, so it establishes protocol
        // intent rather than the client's send-side behaviour, and the carry-forward is kept here
        // deliberately: it is what the C server did, and every stance figure in the 61,893-sample
        // corpus was produced this way. Changing the semantics would silently break comparability
        // with that corpus. What it costs is that one-frame transitions smear.
        if (update.Stance is { } stance)
        {
            // Printed on CHANGE, not on the 50-sample [SPEED] cadence. A posture is held for a
            // second or two at ~10-20 Hz, so a 50-sample line misses most transitions outright and
            // lands mid-hold on the rest — which is exactly how a corpus of 2,196 crouch samples
            // came to be read off the C server while the C# saw four stance values in a session.
            //
            // This is the highest-value line on the channel. Stance bit 1 (State_Crouching) is
            // sourced from the client's +0x8cf b3, and bit 12 (State_Prone) from +0x8cf b2 — the
            // exact predicates FUN_140920b50 branches on for CrouchSpeedModifier and
            // ProneSpeedModifier. So a change here is a direct readout of which branch of the
            // client's speed chain is about to execute, which is otherwise unobservable.
            if (session.LastStance != stance)
            {
                Console.WriteLine(
                    $"[zone] {remote}    [STANCE] {stance} (0b{Convert.ToString(stance, 2)}) "
                        + $"{StanceNames(stance)}");
            }

            session.LastStance = stance;
        }

        if (update.X is { } x && update.Y is { } y && update.Z is { } z)
        {
            // The meter returns THIS sample's speed when it is a usable moving one. Bucketing
            // that same value by posture — rather than measuring again — means the per-posture
            // figures and the aggregate median can never disagree about what was measured.
            if (session.SpeedMeter.Sample(update.Sequence, x, z) is { } sampleSpeed)
            {
                session.Postures.Add(session.LastStance, sampleSpeed);
            }

            // One line every 50 samples — a few seconds of walking. Every sample would be a
            // couple of thousand lines a session and would bury everything else.
            if (session.PositionSamples % 50 == 0)
            {
                string measured = session.SpeedMeter.Median() is { } median
                    ? $"{median:0.00} u/s over {session.SpeedMeter.MovingSamples} moving samples"
                    : "not moving";

                // stance is printed in binary AND named. Grouping by exact value shatters a run
                // into a dozen meaningless groups — the bits are what carry the posture. The bits
                // ARE identified now (see StanceNames), so the names go on the line too; the raw
                // value stays because it is what the corpus analysis groups on.
                string stanceBits = session.LastStance is { } current
                    ? $"{current} (0b{Convert.ToString(current, 2)}) {StanceNames(current)}"
                    : "none yet";

                // WAVE r21-speed. The two-second window is the CLICK-TEST ORACLE: unlike the
                // median above it keeps stationary samples and it is a fixed slice of wall clock,
                // so "crouch is slower than run" is a comparison a reader can make between two
                // consecutive lines rather than a feeling. See GroundSpeedWindow.
                string window = session.Speed.Window.MetersPerSecond() is { } recent
                    ? $"{recent:0.00} u/s over the last {session.Speed.Window.SpanMs()} ms"
                    : "window too short";

                Console.WriteLine(
                    $"[zone] {remote}    [SPEED] ground {measured}  "
                        + $"pos=({x:0.00}, {y:0.00}, {z:0.00}) stance={stanceBits} "
                        + $"clientReported={update.HorizontalSpeed:0.00} "
                        + $"| now {window}, "
                        + $"posture {session.Speed.LastPosture?.ToString().ToLowerInvariant() ?? "none"} "
                        // WAVE r23-speed-fix, ONE-LINE HOOK: the server product alone is what let
                        // the 21:16 double sprint hide (x18.20 looked self-consistent while the
                        // player ran at 9.07 u/s). The TOTAL is server x client.
                        + $"x{session.Speed.Applied:0.00} (client x{ZoneSpeed.ClientContribution(session.Speed):0.0000}, total x{session.Speed.Applied * ZoneSpeed.ClientContribution(session.Speed):0.00} = ~{ZoneMovement.MeasuredBaseSpeed * session.Speed.Applied * ZoneSpeed.ClientContribution(session.Speed):0.00} u/s)");

                // The per-posture breakdown. The aggregate median above blends run, walk, crouch
                // and prone into one number, and posture is what a player actually feels — so a
                // "movement feels wrong" report cannot be settled from that line alone. See
                // PostureSpeedCensus for the full argument.
                Console.WriteLine(
                    $"[zone] {remote}    [SPEED] by posture: {session.Postures.Summary()}");

                // WAVE r22-movement-feel, ONE-LINE HOOK: the same census by DIRECTION OF TRAVEL
                // relative to facing. "lateral/forward 1.00" is the user's "we move left and
                // right too fast", stated as a number. See ZoneSpeed.DirectionSpeedCensus.
                Console.WriteLine(
                    $"[zone] {remote}    [SPEED] by direction: {session.Speed.Directions.Summary()}");
            }
        }

        // Additive: the world-streaming pass rides the same position decode, because it is the
        // only clock this server has and because proximity is a function of exactly the value
        // decoded above. It touches none of the movement state — see ZoneWorldStream, which is
        // also where the post-load release gate lives (law 5).
        List<byte[]> replies =
            [
                .. MovementSpeedFix(session),

                // WAVE r21-speed. The per-posture speed sender and the 2-second ground-speed
                // oracle. It runs AFTER the base fix on the same tick so it can adopt the
                // multiplier that packet installs instead of guessing it. See ZoneSpeed.
                .. ZoneSpeed.OnPositionUpdate(session, update),
                .. ZoneWorldStream.OnPositionUpdate(session),

                // Static Z2 fences/windows do not produce a hit report. Once the ordinary world
                // gate has released the client, replace nearby ones with the reference server's
                // compact shootable proxy. It has its own movement threshold and packet budget.
                .. ZoneDestructibles.StreamFor(session),

                // ROUND 33 — STAMINA (one line + this comment). 99 of the reference implementation's 123
                // ResourceEvents in a 50-second match are resource (6,6) for whichever players
                // are moving, plus a 3-second re-announce for the ones that are not; this server
                // sent none at all. It rides the position decode for the same reason the world
                // stream above does — it is the only clock, and the position is the input. See
                // ZoneStamina.
                .. ZoneStamina.OnPositionUpdate(session, update.Stance),

                // ROUND-22 LOOT-SYSTEM HOOK (one line + this comment). The reference runs its
                // loot respawn/despawn sweep off a world tick; this server has no world tick and
                // the world is lock-free only because everything that touches it runs on the one
                // SOE gate — so the sweep rides the same clock the stream above does. It returns
                // Character.RemovePlayer for ground items that expired or were taken while this
                // client was looking at them. See ZoneLootSpawner.
                .. ZoneLootSpawner.OnPositionUpdate(session),
            ];

        // PLAYER visibility, and it runs AFTER the world stream on purpose: a client is told about
        // the ground before it is told about the people standing on it. Structurally free when the
        // registry holds one session — that gate is what keeps a solo click test byte-identical to
        // the server before this existed. See ZoneVisibility.
        //
        // `inner` is the RAW channel-2 payload and is passed through untouched, because the
        // forwarded broadcast is the client's own bytes with an opcode and a transient id in front
        // — see ZoneVisibility.Broadcast.
        replies.AddRange(ZoneVisibility.OnPositionUpdate(session, inner, update.Flags));

        // ROUND-22 DEV-CONSOLE HOOK (one line + this comment). H1Z1_CONSOLE_SMOKE only: replays a
        // list of typed commands through the REAL inbound ExecuteCommand path once this session is
        // in-world, so a bot run can regression-test the console without a game client. Returns an
        // empty list — and costs one field read — when the variable is unset, which is always in
        // production. See ZoneAdmin.SmokeOnPositionUpdate.
        replies.AddRange(ZoneAdmin.SmokeOnPositionUpdate(session));

        return replies;
    }

    /// <summary>
    /// Names the identified bits of the stance bitfield, so a posture transition is readable in the
    /// console without decoding binary by hand.
    ///
    /// Only bits recovered from the CLIENT'S OWN BINARY are named here — the send-side bit packer
    /// FUN_1417069f0 (19 boolean parameters, one per bit, pure `if (p) v |= mask`) cross-referenced
    /// against the "clear all movement states" routine FUN_140531350, which fires a named animation
    /// parameter per bit. Bits whose source byte is located but which nothing in the binary names
    /// are deliberately left out rather than guessed: the receiver (FUN_140518de0) tests only bits
    /// 4, 5, 7, 9 and 10, so an unnamed bit is one the client does not act on anyway.
    ///
    /// Bit 0 is NOT posture. Both the sender and the receiver OR it in from FUN_141708470, a pure
    /// finiteness check over the packet's vectors, so it is a validity flag that happens to be set
    /// on ~98.5% of samples. It is named "valid" for that reason and must never be read as a state.
    /// </summary>
    private static string StanceNames(int stance)
    {
        List<string> names = [];

        if ((stance & 0x00001) != 0) { names.Add("valid"); }
        if ((stance & 0x00002) != 0) { names.Add("CROUCH"); }

        // WAVE r22-movement-feel, ONE-LINE HOOK. Bit 2 is packed from character+0x8d0 bit 7,
        // and "0x8d0 >= 0x80" is verbatim the predicate the client's own sprint accelerator
        // (FUN_1409234f0) tests. Naming it is what turns "the user says they cannot sprint" into
        // a log line that distinguishes "shift never reached the wire" from "shift reached the
        // wire and nothing happened". See ZoneSpeed.SprintEnabled.
        if ((stance & 0x00004) != 0) { names.Add("SPRINTKEY"); }

        if ((stance & 0x00010) != 0) { names.Add("Jumping"); }
        if ((stance & 0x00020) != 0) { names.Add("Falling"); }
        if ((stance & 0x00040) != 0) { names.Add("atRest"); }
        if ((stance & 0x00400) != 0) { names.Add("OnGround"); }
        if ((stance & 0x01000) != 0) { names.Add("PRONE"); }
        if ((stance & 0x04000) != 0) { names.Add("WALK"); }
        if ((stance & 0x80000) != 0) { names.Add("cannotMove"); }

        // The three posture bits are the reason this line exists — call them out so a run can be
        // read at a glance for whether a posture ever reached the wire at all.
        return names.Count == 0 ? "(no named bits)" : string.Join("|", names);
    }

    /// <summary>
    /// Sends <see cref="ZoneMovement.ModifyMovementSpeed"/> EXACTLY ONCE per zone session, off an
    /// in-world position update.
    ///
    /// Both halves of that are load-bearing and were paid for on the C server:
    ///
    /// **Exactly once.** Modifiers ACCUMULATE — measured, two sends of 2.0 compounded to 4x — so
    /// a repeat multiplies rather than replaces. The C server's original call site hung off
    /// ClientFinishedLoading and fired three times in one session; at 14.0 that is 2744x.
    ///
    /// **Off a position update, not off a load event.** The Solo transfer recreates the
    /// character, which discards any modifier sent before it, and load events can fire while the
    /// player is still falling or still on a loading screen. A position update on the second load
    /// proves the character exists, is in Z2, and is being simulated.
    ///
    /// <para>
    /// <b>PARITY RE-CHECKED 2026-08-15 against the live TS build, after a click-test reported
    /// in-world movement "isn't how it used to be on TS".</b> The reference's only 1087 sender is
    /// <c>zonepackethandlers.ts:2075-2088</c>, inside its own PlayerUpdatePosition handler:
    /// </para>
    /// <code>
    ///   if (client.worldTransferSent &amp;&amp; !client.movementSpeedFixSent) {
    ///     client.movementSettleSamples++;
    ///     if (client.movementSettleSamples >= 30) {
    ///       client.movementSpeedFixSent = true;
    ///       if (isKotk1087(server)) sendMovementSpeedModifier(server, client,
    ///         MOVEMENT_BASE_MULT_1087, MOVEMENT_REASON_BASE_FIX);
    ///     }
    ///   }
    /// </code>
    /// <para>
    /// Multiplier (14.0), movementVersion (1), once-per-session and the 30-sample settle are all
    /// identical to this method. ONE difference was found and is fixed here: the reference
    /// anchors its settle counter on <c>worldTransferSent</c> — the moment the transfer burst
    /// goes out — while this counted only from the post-zone ClientIsReady. Run
    /// <c>server_stale_20260815-184544.log</c> shows the client sending SIX channel-2 position
    /// updates between its first one (line 3453) and ClientIsReady #2 (line 3849); the reference
    /// counts those six, this did not, so the C# crawled at base speed for six samples longer
    /// than the TS server does. Small, but it is a real difference in the first seconds of
    /// control, which is exactly the window a player judges "feel" in.
    /// </para>
    /// <para>
    /// The samples still cannot land before the world exists — the transfer burst is what sets
    /// the flag — and 30 of them still put the send well past the loading screen (24 after
    /// ClientIsReady #2, on that run's timing).
    /// </para>
    /// </summary>
    private static List<byte[]> MovementSpeedFix(ZoneSession session)
    {
        // The reference's gate, exactly: worldTransferSent, not the ClientIsReady count. See the
        // parity note above.
        if (session.SpeedFixSent || !session.WorldTransferSent)
        {
            return [];
        }

        // A short settling delay. Position updates already in flight when the transfer burst went
        // out belong to the LoginZone character; waiting a few dozen samples puts the send
        // unambiguously after the Z2 character exists. 30 is the reference's figure
        // (zonepackethandlers.ts:2077), not a local choice.
        session.InWorldPositionSamples++;

        // WAVE r22-movement-feel, ONE-LINE HOOK: when the base fix may go out is now
        // ZoneSpeed.BaseFixDue (release-anchored, with ZoneSpeed.ReleaseAnchoredBaseFix=false
        // restoring this method's own 30-sample settle exactly). The 19:35 click measured 12.22 s
        // of ~0.40 u/s crawl before this line, which is the user's "very slow when we spawn".
        if (!ZoneSpeed.BaseFixDue(session, SpeedFixDelaySamples))
        {
            return [];
        }

        session.SpeedFixSent = true;

        // How long the player spent crawling at base speed before this landed. It is the one
        // number that separates "the multiplier is wrong" from "the multiplier arrived late",
        // and the click-test that prompted the parity re-check could not distinguish them.
        long sinceRelease = ZoneSpeed.MsSinceRelease(session);

        string delay = session.WorldTransferAt is { } start
            ? $"{(DateTime.UtcNow - start).TotalSeconds:0.00}s after the transfer burst, "
                + $"{session.InWorldPositionSamples} position updates"
            : "timing unknown";

        // WAVE r22-movement-feel: the transfer burst includes the whole loading screen, so it
        // cannot tell "the fix was late" from "the load was long". This one can — it is measured
        // from [WORLD] RELEASED, the moment the player gets control.
        delay += sinceRelease >= 0
            ? $"; {sinceRelease} ms after [WORLD] RELEASED"
            : "; RELEASED not seen";

        // ROUND 25 — ZoneSpeed.ClientOwnsSpeed. The base fix is NOT sent: the client's own
        // movement model, fed by SendSelfToClient's retail stat table, already produces retail
        // speed (the 19:59 click test's own clientReported field measured jog 4.24, sprint 5.13
        // and strafe 3.08 u/s once x10.25 is divided out). Everything else in this method still
        // runs — the settle, the movement version, the meter reset — because the version is a
        // wire contract with every viewer and has nothing to do with the multiplier.
        if (ZoneSpeed.ClientOwnsSpeed)
        {
            Console.WriteLine(
                $"[zone] {session.Remote}    [SPEEDFIX] ModifyMovementSpeed NOT sent "
                    + $"({delay}). ZoneSpeed.ClientOwnsSpeed — the capture and the TS-1087 "
                    + "reference both send zero of these, and since round 24 fixed the SendSelf "
                    + "desync the client's own stats give retail speed unaided. Expect jog "
                    + $"~{ZoneMovement.RetailJogSpeed:0.00} u/s with NO server multiplier; the "
                    + "[SPEED] lines below are absolute and directly comparable to retail.");

            session.SpeedMeter.Reset();

            byte before = session.MovementVersion;
            session.MovementVersion = ZoneMovement.SpeedFixMovementVersion;

            if (session.MovementVersion != before)
            {
                ZoneVisibility.OnMovementVersionChanged(session);
            }

            return [];
        }

#pragma warning disable CS0162 // Unreachable while ZoneSpeed.ClientOwnsSpeed is true — deliberate.
        Console.WriteLine(
#pragma warning restore CS0162
            $"[zone] {session.Remote}    [SPEEDFIX] ModifyMovementSpeed x{ZoneMovement.SpeedMultiplier:0.00} "
                + $"sent ONCE ({delay}; base ~{ZoneMovement.MeasuredBaseSpeed:0.00} -> "
                + $"~{ZoneMovement.MeasuredBaseSpeed * ZoneMovement.SpeedMultiplier:0.00} u/s). "
                + "Absolute speeds after this line are NOT base speeds.");

        // The meter's window still holds pre-modifier samples; clearing it makes the next [SPEED]
        // median a clean read of the corrected speed rather than a blend of before and after.
        session.SpeedMeter.Reset();

        // ⚠️ THE PACKET BELOW CHANGES WHAT THIS CLIENT STAMPS ON EVERY POSITION UPDATE IT SENDS
        // FROM NOW ON. ModifyMovementSpeed carries ZoneMovement.SpeedFixMovementVersion, and from
        // the moment it lands this client's 0x79s carry that as their unknown3_int8. Every viewer
        // that was told something else in this player's AddLightweightPc would silently discard
        // all of them — see ZoneSession.MovementVersion.
        //
        // 2026-08-20: with the session SEEDED to the same reference constant this is normally a
        // no-op, which is the point — the reference announces one version for every character and
        // never changes it, so there is no window to resynchronise. The re-assert is kept for the
        // off-switch-down case, and for any future path that does move the version, and it is
        // skipped when nothing actually changed rather than costing every viewer a packet for a
        // value that is the same on both sides.
        byte previous = session.MovementVersion;
        session.MovementVersion = ZoneMovement.SpeedFixMovementVersion;

        if (session.MovementVersion != previous)
        {
            ZoneVisibility.OnMovementVersionChanged(session);
        }

        return [ZoneMovement.ModifyMovementSpeed(ZoneMovement.SpeedMultiplier)];
    }

    // The client is in the playable world once it has asked ClientIsReady twice: the Solo load is
    // two-stage, one ClientIsReady per load, and the second is the arrival in Z2. That predicate
    // used to gate the movement-speed fix and no longer does — the reference anchors on
    // worldTransferSent instead (see MovementSpeedFix). It still gates ENTITY release, where it
    // is the stricter and correct test, and lives at ZoneWorldStream.InWorldClientIsReadyCount.
    // The two gates are deliberately allowed to differ: a speed correction that lands a fraction
    // early is invisible, an entity that lands early is discarded and marked spawned (law 5).

    /// <summary>In-world position updates to let pass before correcting speed. ~30 samples is a
    /// couple of seconds at the client's ~10-20 Hz update rate.</summary>
    private const int SpeedFixDelaySamples = 30;

    /// <summary>
    /// ROUND 22 (click-evidence). THE one place an unanswerable c2s packet is announced.
    ///
    /// <para>
    /// Logs a full <c>[OPCODE] ... UNHANDLED</c> line — family, sub, length, hex — the FIRST time
    /// this session sends a packet of that (family, sub), and then goes quiet. The 2026-08-20
    /// click produced 57 identical <c>Command sub=0x004c</c> lines and 57 more for <c>0x004d</c>
    /// out of a 19,988-line log: a poll the client repeats forever, which drowns the ONE thing the
    /// line is for — naming an opcode nobody has implemented yet.
    /// </para>
    /// <para>
    /// Repeats print again only at powers of ten (10th, 100th, 1000th) so the census survives
    /// without the spam: five lines is the worst case for an opcode sent ten thousand times. The
    /// triage tool (<c>tools\clicktriage\triage.ps1</c>) treats more than eight lines for one
    /// opcode as a regression in exactly this rule.
    /// </para>
    /// <para>
    /// LOG ONLY. It returns nothing and changes no byte on the wire; every call site already
    /// returned an empty reply list.
    /// </para>
    /// </summary>
    private static void LogUnhandledOnce(
        ZoneSession session, string family, int sub, ReadOnlySpan<byte> inner)
    {
        byte op = inner.Length > 0 ? inner[0] : (byte)0;
        string key = sub < 0
            ? $"opcode=0x{op:x2}"
            : $"opcode=0x{op:x2} {family} sub=0x{sub:x4}";

        session.UnhandledC2s.TryGetValue(key, out int seen);
        seen++;
        session.UnhandledC2s[key] = seen;

        // 1, 10, 100, 1000, ... Anything else is a repeat we have already described in full.
        bool milestone = seen == 1;
        for (long p = 10; !milestone && p <= 1_000_000; p *= 10)
        {
            milestone = seen == p;
        }

        if (!milestone)
        {
            return;
        }

        string tail = seen == 1 ? string.Empty : $" (x{seen} now)";
        Console.WriteLine(
            $"[OPCODE] {session.Remote}    UNHANDLED c2s {key} "
                + $"{inner.Length} bytes{tail}  {Hex(inner)}");
    }

    private static string Hex(ReadOnlySpan<byte> data)
    {
        int shown = Math.Min(24, data.Length);
        string hex = Convert.ToHexString(data[..shown]).ToLowerInvariant();
        return data.Length > shown ? $"{hex}... (+{data.Length - shown})" : hex;
    }
}
