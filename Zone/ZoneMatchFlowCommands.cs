namespace LoginServer.Zone;

/// <summary>
/// The admin/test commands for the match loop, kept out of <see cref="ZoneCommands"/> so that
/// file's diff this wave is five registration lines.
///
/// <para>
/// <c>/startmatch [s]</c>, <c>/kotkdrop</c>, <c>/endmatch</c>, <c>/matchstatus</c>,
/// <c>/gas start|stop|status</c>. Three of those names are the reference implementation's
/// (<c>startmatch</c>, <c>kotkdrop</c>, <c>toxicgas</c>/<c>modegas</c> — the reference's 172-command
/// <c>AddWorldCommand</c> registry, menu_lobby_flow.md §6), which is why the match drop is
/// <c>/kotkdrop</c> and not <c>/drop</c>: <c>/drop</c> is already the inventory test lever and
/// stealing it would break the doors-loot agent's click-test.
/// </para>
///
/// <para>
/// <b>ROUND 22 — these ARE reachable now.</b> Round 21's caveat here said the console builds its
/// command set from <c>AddWorldCommand</c> and that this server sent zero of them; the menu agent
/// then landed the reference implementation's 172, which carry <c>startmatch</c>, <c>kotkdrop</c>, <c>toxicgas</c>
/// and <c>modegas</c> but NOT <c>endmatch</c>, <c>lobby</c>, <c>gas</c> or <c>matchstatus</c>.
/// <see cref="ZoneAdmin.WorldCommandNames"/> now appends every name in the registry, so all six
/// are typeable. <c>H1Z1_MATCH_AUTOSTART</c> remains the driver for bot runs, which have no
/// console at all.
/// </para>
/// <para>
/// Every one of these now answers the player on the two proven channels via
/// <see cref="ZoneAdmin.Say"/> — a match command whose only output was a server log line was
/// indistinguishable, from the console, from a command that did not arrive.
/// </para>
/// </summary>
internal static class ZoneMatchFlowCommands
{
    /// <summary><c>/startmatch [seconds]</c> — (re)opens the lobby and, with an explicit length,
    /// bypasses the minimum-players hold.</summary>
    public static List<byte[]> StartMatch(ZoneSession session, string[] args)
    {
        int? seconds = args.Length >= 1 && int.TryParse(args[0], out int parsed) && parsed > 0
            ? parsed
            : null;

        ZoneMatchFlow.StartLobby(seconds, $"/startmatch by {session.Remote}", DateTime.UtcNow);

        return ZoneAdmin.Say(
            seconds is null
                ? "lobby countdown started — watch the green widget top-right"
                : $"lobby countdown started: {seconds}s");
    }

    /// <summary>
    /// <c>/lobby [seconds]</c> — put everyone back in the staging lobby, whatever phase the match
    /// was in. Same entry point as <see cref="StartMatch"/>; it exists under its own name because
    /// "start a match" and "abandon this one and go back to the lobby" are different intentions
    /// during a test, and <c>ZoneMatchFlow.StartLobby</c> already does both.
    /// </summary>
    public static List<byte[]> Lobby(ZoneSession session, string[] args)
    {
        int? seconds = args.Length >= 1 && int.TryParse(args[0], out int parsed) && parsed > 0
            ? parsed
            : null;

        MatchPhase before = SharedMatch.Phase;
        ZoneMatchFlow.StartLobby(seconds, $"/lobby by {session.Remote}", DateTime.UtcNow);

        return ZoneAdmin.Say($"back to the lobby (was {before}, now {SharedMatch.Phase})");
    }

    /// <summary><c>/kotkdrop</c> — skips the rest of the countdown and drops everyone now.</summary>
    public static List<byte[]> ForceDrop(ZoneSession session, string[] args)
    {
        if (SharedMatch.Phase is MatchPhase.Dropping or MatchPhase.InProgress)
        {
            Console.WriteLine("[MATCH] /kotkdrop ignored — the match has already dropped");
            return ZoneAdmin.Say("the match has already dropped");
        }

        Console.WriteLine($"[MATCH] /kotkdrop by {session.Remote}");
        ZoneMatchFlow.BeginDrop(DateTime.UtcNow);
        return ZoneAdmin.Say("dropping everyone now");
    }

    /// <summary><c>/endmatch</c> — ends the match now; the winner is whoever is still alive.</summary>
    public static List<byte[]> EndMatch(ZoneSession session, string[] args)
    {
        ZoneSession? winner = null;

        foreach (ZoneSession candidate in PlayerRegistry.Sessions)
        {
            if (candidate.WorldReleased && candidate.Match.InMatch && !candidate.Match.Dead
                && !candidate.Match.Spectating)
            {
                winner = candidate;
                break;
            }
        }

        ZoneMatchFlow.EndMatch(winner, DateTime.UtcNow, $"/endmatch by {session.Remote}");

        return ZoneAdmin.Say(
            winner is null
                ? "match ended — no survivor"
                : $"match ended — {winner.Character.Name} wins");
    }

    /// <summary><c>/matchstatus</c> — one line of phase, countdown, roster and ring.</summary>
    public static List<byte[]> Status(ZoneSession session, string[] args)
    {
        string status = ZoneMatchFlow.Status();
        Console.WriteLine($"[MATCH] status: {status}");

        // Also to the player, on the two channels the capture proves.
        return ZoneAdmin.Say(status);
    }

    /// <summary>
    /// <c>/gas start|stop|status</c> — the ring on its own, so "does gas hurt" is testable without
    /// waiting out a lobby. <c>start</c> anchors the phase clock where the drop normally would;
    /// <c>stop</c> parks it.
    /// </summary>
    public static List<byte[]> Gas(ZoneSession session, string[] args)
    {
        string verb = args.Length >= 1 ? args[0] : "status";
        GasRing ring = SharedMatch.Ring;

        switch (verb)
        {
            case "start":
                SharedMatch.EnsureStarted(DateTime.UtcNow, $"/gas start by {session.Remote}");
                break;

            case "stop":
                ring.Reset();
                Console.WriteLine("[GAS] stopped and reset by /gas stop");
                break;

            default:
                break;
        }

        if (!ring.Started)
        {
            Console.WriteLine("[GAS] gas not started");
            return ZoneAdmin.Say("gas not started");
        }

        // ---- ROUND 28: the ACTIVE TIMELINE, not just the current radius ----------------------
        //
        // Round 27's line said "phase 3 Hold, radius 1040, centre (x, z)". Three of the four
        // questions a click-tester actually has were missing: which WAVE of how many, what happens
        // NEXT and when, and how much toxicity THIS body has built up. All four are cheap and the
        // alternative is reading the per-minute [GAS] line out of the server log.
        DateTime now = DateTime.UtcNow;
        int waves = ZoneMatch.SelfTestPhases.Length;
        int wave = Math.Min(ring.PhaseIndex + 1, waves);
        bool parked = ring.PhaseIndex >= waves;

        (uint label, int seconds) = ZoneMatch.GasCountdown(now, airborne: false);

        string next = parked
            ? "nothing — the last ring is parked"
            : label switch
            {
                ZoneMatch.LabelRevealingSafeZone => $"safe zone REVEALED in {seconds}s",
                ZoneMatch.LabelGasAdvancesIn => $"the gas ADVANCES in {seconds}s",
                _ => $"the gas is SPREADING, {seconds}s of shrink left",
            };

        var lines = new List<string>
        {
            $"gas wave {wave}/{waves} {ring.PhaseState.ToString().ToLowerInvariant()}"
                + (parked ? " (PARKED)" : string.Empty)
                + $", radius {ring.CurrentRadius:0}, centre ({ring.CenterX:0}, {ring.CenterZ:0})"
                + $", safe zone {(ring.SafeZoneShown ? "SHOWN" : "not yet revealed")}"
                // ROUND 28 (r28-gas-map-fix): the ring can HAVE a radius without the client being
                // shown one. Say which, because "radius 4200" with a clean map is otherwise the
                // most confusing pair of facts on this screen.
                + (ring.GasMoving
                    ? ", gas ON THE MAP"
                    : $", gas NOT on the map yet (cf 01 radius 0 until it moves)"),

            $"next: {next}",

            $"your toxicity {session.Match.Toxicity:0}/{ZoneGasRetail.ToxicityMax:0}"
                + $", one second in the gas costs "
                + $"{ZoneMatch.DamagePerTickNow(ring, session.Match.Toxicity)} of {ZoneMatch.FullHealth}",
        };

        // The round-27 line, kept verbatim in intent: the arithmetic answer to "how long have I
        // got standing here", from the same SecondsUntilGasReaches the per-minute log line uses.
        if (session.HasPlayerPosition)
        {
            double distance = ZoneMatch.Distance(
                session.PlayerX, session.PlayerZ, ring.CenterX, ring.CenterZ);

            lines.Add(
                $"you are {distance:0} m from the centre — "
                    + ZoneMatch.GasOutlook(ring, distance, now));
        }

        foreach (string line in lines)
        {
            Console.WriteLine($"[GAS] {line}");
        }

        var packets = new List<byte[]>();

        foreach (string line in lines)
        {
            packets.AddRange(ZoneAdmin.Say(line));
        }

        return packets;
    }
}
