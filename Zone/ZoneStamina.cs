namespace LoginServer.Zone;

/// <summary>
/// <b>STAMINA</b> — the single largest wire-shape gap this server had against the reference implementation's
/// server, and it is one packet with two numbers in it.
///
/// <para>
/// <b>The evidence.</b> In the reference implementation's ADMIN capture's match session
/// (<c>out\ingest-admin-20260822-part1\packets_1119_53544.log</c>, 50 s, 9,852 packets) there are
/// <b>123</b> <c>8e00 ResourceEvent</c> packets. Decoded field-by-field:
/// </para>
/// <list type="bullet">
///   <item><b>99</b> are <c>type 3 UpdateCharacterResource, resourceId 6, resourceType 6</c> —
///     STAMINA — spread over <b>ten different character guids</b>, i.e. he sends it for every
///     player a viewer can see, not only for the viewer.</item>
///   <item>The values are only ever <b>600, 588, 576</b>: a ceiling of 600 and a step of
///     <b>12</b>. No other value appears in the whole session.</item>
///   <item>The LOCAL player (guid <c>0x8f481b32234b0d4c</c>, who walked rather than sprinted)
///     gets stamina at <b>600</b> on a metronome: L… +14898, +17907, +20904, +23901, +26899,
///     +29908, +32907, +41906 — gaps of 2,992-3,009 ms. That is a <b>3-second heartbeat</b>,
///     not the "10 Hz" the first analysis read off the aggregate.</item>
///   <item>The MOVING players get an extra event per 12-point step, at irregular gaps of
///     100 ms-6 s — one packet per change, not a tick.</item>
///   <item>Every one of the 122 82-byte <c>8e00</c> packets ends in <c>01</c>, i.e. the trailing
///     <c>unknownBoolean</c> is TRUE. See <see cref="ZoneCombatWire.ResourceEventTrailingBool"/>.</item>
/// </list>
/// <para>
/// The remaining 8e00 are 8 health (id 1 / type 1, the 1 Hz heal-over-time ticks after the
/// bandage), 1 bleed clear (id 21 / type 21, value 0) and 14 of resource id <b>561 type 1</b> for
/// ONE remote character with values around 98,000 — that last one is unexplained and is left
/// alone; see the report's open questions.
/// </para>
///
/// <para>
/// <b>What this class does NOT do.</b> It does not model exhaustion: nothing in the capture shows
/// a player being slowed or stopped by stamina, and the client's own sprint accelerator runs off
/// its keyboard, not off this bar (see <c>ZoneSpeed.SprintEnabled</c>'s remarks). This is a HUD
/// bar the reference implementation's keeps current and we kept blank. Making it also gate sprinting would be a game
/// rule with no source behind it.
/// </para>
/// </summary>
internal static class ZoneStamina
{
    /// <summary>
    /// <b>ROUND 35 - USER RULING (a), AND IT BEATS THE CAPTURE.</b> <i>"stamina / breathing sound
    /// when running needs to be REMOVED - NOT in the 2017 version of KOTK"</i> (click-test
    /// 19:53-20:02). the captured reference server is an EMULATOR, not retail, and on GAME CONTENT the
    /// user's ruling outranks the reference's bytes (round 35 authority ladder). True (default): this server
    /// never sends a stamina <c>ResourceEvent</c> and never drains the bar, so the resource sits
    /// wherever <c>SendSelfToClient</c> declared it for the whole session. False: round 33's model
    /// below comes back, wire-identical to the reference's.
    ///
    /// <para>
    /// <b>Why turning the packets off is sufficient, proven from the client's own datasheets.</b>
    /// <c>out\data_2017\Resources.txt</c> row <c>Generic^6^6^ResourceTypeStamina</c> has
    /// <c>INITIAL_VALUE 600</c>, <c>MAX_VALUE 600</c>, <c>FLAG_ON_CLIENT 1</c> - and
    /// <b><c>BURN_PER_MSEC 0</c> and <c>REGEN_PER_MS 0</c></b>. No ability in
    /// <c>AbilityEx.txt</c> whose <c>INPUT_ACTION_KEY</c> is a movement action names
    /// <c>RESOURCE_TYPE 6</c> either (the whole input-bound ability census is vehicle turbo,
    /// motor, headlights, horn and the emote wheel). <b>So nothing on this client can move
    /// resource 6 by itself: every point of stamina this player ever lost came from one of our
    /// own <c>8e00</c> packets.</b> Stop sending them and the bar cannot fall, which is the whole
    /// ruling.
    /// </para>
    /// <para>
    /// <b>And what "breathing" is, mechanically.</b> <c>ResourceTiers.txt</c> gives resource 6 six
    /// tiers by absolute value - <c>6^0</c>, <c>6^1</c>, <c>6^36</c>, <c>6^120</c>, <c>6^240</c>,
    /// <c>6^360</c> - whose <c>ACTIVE_ABILITY_SET_ID</c> is <b>12</b> at zero, <b>17</b> from 1 to
    /// 35 and <b>7</b> at everything from 36 up (the ladder is scaled to MAX_VALUE 600, which is
    /// also why the reference wire never carries a stamina value above 600). On top of that
    /// <c>SendSelfToClient</c> ships <c>StatId 54 LowStaminaPercent = 15</c> with
    /// <c>55 LowStaminaSpeedModifier = 0.8</c> and <c>52/53</c> for the critical pair. A player
    /// whose stamina we walk down from 600 crosses 15 % at 90 and then the tier-17 boundary at 36
    /// - the winded audio and the 0.8 speed penalty. Round 33 introduced exactly that walk, so the
    /// user heard it for the first time on the r33/r34 builds. <b>This switch removes the walk,
    /// not the sound file.</b>
    /// </para>
    /// </summary>
    internal const bool NoStamina2017 = true;

    /// <summary>
    /// <b>OFF-SWITCH (round 33; now default OFF because <see cref="NoStamina2017"/> is ON).</b>
    /// True: every moving player's stamina drains and recovers in steps of <see cref="Step"/> and
    /// each change is announced with a <c>ResourceEvent</c>, plus a <see cref="HeartbeatMs"/>
    /// re-announce; the packets go to the player AND to every viewer who has them spawned, which
    /// is what the reference implementation's capture shows (99 stamina events over ten character guids). False
    /// (default): this server sends no stamina at all, i.e. every round up to and including 32,
    /// and the 2017 ruling.
    ///
    /// <para>
    /// The two switches are deliberately separate rather than one: <see cref="NoStamina2017"/> is
    /// the RULING (game content) and this one is the capture PARITY (wire shape). Restoring the
    /// reference implementation behaviour for a bisect means flipping both, and reading either one alone tells a
    /// log reader which of the two reasons the packets are missing for.
    /// </para>
    /// </summary>
    internal const bool StaminaResourceEvents = false;

    /// <summary>
    /// <b>OFF-SWITCH - THE SENDSELF ROW, and the one thing here that touches the byte-frozen login
    /// burst.</b> True (default): <c>SendSelfToClient</c> keeps its ninth
    /// <c>characterResources</c> element, the <c>(6, 6)</c> stamina row, at
    /// <see cref="ZoneSendSelf.DeclaredStamina"/> - i.e. the login packet is <b>byte-identical to
    /// every round since 25</b> and the row count still matches the reference implementation's nine. False: the row
    /// is dropped and the client is sent eight resources.
    ///
    /// <para>
    /// <b>Both were tried; TRUE is the safe one, and the reason is in the client's data, not in a
    /// preference.</b> The row is what CREATES the resource in the client's
    /// <c>PlayerResourceDataSource</c>: <c>Resources.txt</c> marks stamina
    /// <c>FLAG_ON_CLIENT 1</c> with a six-row <c>ResourceTiers</c> ladder and the HUD draws the
    /// blue bar from that data source (the 19:53 recording shows it reading a steady <b>100</b>).
    /// Remove the row and the client has no stamina resource at all: the bar has nothing to
    /// render, the tier lookup has no value to place, and <c>--selftest-speed</c>'s "stamina is
    /// retail's 10000" assertion - the round-25 finding that a LOW declared stamina costs the
    /// player <c>LowStaminaSpeedModifier 0.8</c> for the whole session - has nothing to check.
    /// Keeping the row at full costs nothing and cannot play the breathing, because with
    /// <see cref="NoStamina2017"/> on the value is never revised downward; dropping it changes the
    /// login burst's bytes for no gain the evidence can name. So: keep it, pinned at max.
    /// </para>
    /// <para>
    /// It is a switch and not a comment because it is the only lever left if the real client turns
    /// out to dislike the declared value - one flip, no rebuild of anything else. The measured
    /// cost of flipping it is exactly one resource element off <c>SendSelfToClient</c> and a
    /// <c>character_resources_count</c> of 8 - MEASURED at exactly 94 bytes off a 3,353-byte SendSelfToClient; see the round-35 report's dump ledger.
    /// </para>
    /// </summary>
    internal const bool SendSelfKeepsStaminaRow = true;

    /// <summary>How many stamina <c>ResourceEvent</c>s this process has actually put on the wire.
    /// Zero is the ruling; the bot-burst proof and <c>--selftest-inventory</c> read it.</summary>
    internal static int EventsSent { get; private set; }

    /// <summary><c>ResourceIds.STAMINA</c> / <c>ResourceTypes.STAMINA</c>, both <b>6</b> —
    /// 99/99 captured stamina events carry the pair (6, 6).</summary>
    internal const uint ResourceId = 6;

    internal const uint ResourceType = 6;

    /// <summary>The ceiling, and the value the reference implementation's idle players sit at: <b>600</b>.</summary>
    internal const int Max = 600;

    /// <summary>
    /// The only delta between any two consecutive captured values: <b>12</b> (600 → 588 → 576 →
    /// 600). Nothing in the capture proves the underlying rate, only the granularity — so the
    /// server moves the bar one whole step at a time and never sends an in-between number, which
    /// is the only thing the bytes actually license.
    /// </summary>
    internal const int Step = 12;

    /// <summary>One step of drain per this many ms of sprinting. UNPROVEN — the capture never
    /// caught one player's continuous sprint, so this is a feel number chosen so that a full bar
    /// takes ~25 s of sprinting to empty. It changes nothing on the wire but the cadence.</summary>
    private const long DrainIntervalMs = 500;

    /// <summary>One step of recovery per this many ms of not sprinting. UNPROVEN, same
    /// argument.</summary>
    private const long RecoverIntervalMs = 1_000;

    /// <summary>
    /// The re-announce cadence, PROVEN: the reference implementation's idle local player got a stamina event every
    /// 2,992-3,009 ms with the value unchanged.
    /// </summary>
    private const long HeartbeatMs = 3_000;

    /// <summary>The client's own <c>State_Sprinting</c> bit in the channel-2 stance bitfield —
    /// the same bit <c>ZonePacketHandler.StanceNames</c> prints as <c>SPRINTKEY</c> and the same
    /// predicate the client's sprint accelerator branches on.</summary>
    private const int SprintStanceBit = 0x0004;

    private sealed class State
    {
        public int Value = Max;
        public long NextStepAtMs;
        public long NextHeartbeatAtMs;
        public bool Announced;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ZoneSession, State>
        States = [];

    private static State StateOf(ZoneSession session) =>
        States.GetValue(session, static _ => new State());

    /// <summary>The player's current stamina — for a log line, a self-test or the console.</summary>
    internal static int ValueOf(ZoneSession session) => StateOf(session).Value;

    /// <summary>Forget a session's bar. Called from the match reset so a new match starts full.</summary>
    internal static void Reset(ZoneSession session)
    {
        States.Remove(session);
    }

    /// <summary>
    /// One tick, driven from the channel-2 position decode — the same clock the world stream and
    /// the loot sweep ride, and for the same reason: this server has no timer thread and the
    /// outbound queues are owned by the UDP receive thread.
    /// </summary>
    /// <returns>The packets for the MOVING player themselves; viewers are pushed directly.</returns>
    internal static List<byte[]> OnPositionUpdate(ZoneSession session, int? stance)
    {
#pragma warning disable CS0162 // unreachable in the OFF position of a const switch, by design
        // ROUND 35, first line of the method and deliberately ahead of everything else: with the
        // 2017 ruling on, this method has no state to keep and no packet to build. Nothing below
        // runs, so no session ever grows a State and the bar cannot move by a single point.
        if (NoStamina2017 || !StaminaResourceEvents || !session.WorldReleased)
        {
            return [];
        }
#pragma warning restore CS0162

        State state = StateOf(session);
        long now = ZoneHeartbeat.ServerClockMs;

        if (state.NextStepAtMs == 0)
        {
            state.NextStepAtMs = now + RecoverIntervalMs;
            state.NextHeartbeatAtMs = now + HeartbeatMs;
        }

        bool sprinting = ((stance ?? session.LastStance ?? 0) & SprintStanceBit) != 0;
        bool changed = false;

        if (now >= state.NextStepAtMs)
        {
            int before = state.Value;

            state.Value = sprinting
                ? Math.Max(0, state.Value - Step)
                : Math.Min(Max, state.Value + Step);

            state.NextStepAtMs = now + (sprinting ? DrainIntervalMs : RecoverIntervalMs);
            changed = state.Value != before;
        }

        bool heartbeat = now >= state.NextHeartbeatAtMs;

        if (!changed && !heartbeat && state.Announced)
        {
            return [];
        }

        state.NextHeartbeatAtMs = now + HeartbeatMs;
        state.Announced = true;

        byte[] packet = ZoneCombatWire.ResourceEventUpdate(
            0, session.Character.CharacterId, ResourceId, ResourceType, (uint)state.Value);

        EventsSent++;

        // "For every visible player, not only for the viewer" — ten distinct character guids
        // carry stamina in the reference's 50-second session while only one of them is the recipient.
        foreach (ZoneSession viewer in PlayerRegistry.Sessions)
        {
            if (!ReferenceEquals(viewer, session)
                && viewer.WorldReleased
                && viewer.SpawnedPlayers.Contains(session.Character.CharacterId))
            {
                ZonePacketHandler.PushTo(viewer, [packet]);
            }
        }

        return [packet];
    }

    /// <summary>
    /// Boot line. Printed once so a click-test log states the model rather than leaving a reader
    /// to infer it from a stream of 82-byte packets.
    /// </summary>
    internal static void Announce()
    {
#pragma warning disable CS0162 // const off-switch: one arm is dead by design
        if (NoStamina2017)
        {
            Console.WriteLine(
                "[STAMINA] 2017 RULING: NO STAMINA, NO BREATHING - NoStamina2017=True, "
                    + $"StaminaResourceEvents={StaminaResourceEvents}. Zero 8e00 resource "
                    + $"({ResourceId},{ResourceType}) packets will be sent: no drain, no "
                    + "heartbeat, no viewer broadcast. The client cannot move the bar on its own "
                    + "(Resources.txt row 6: MAX_VALUE 600, BURN_PER_MSEC 0, REGEN_PER_MS 0, and "
                    + "no input-bound ability names RESOURCE_TYPE 6), so it stays where SendSelf "
                    + $"put it - {ZoneSendSelf.DeclaredStamina}, row kept "
                    + $"(SendSelfKeepsStaminaRow={SendSelfKeepsStaminaRow}). the reference implementation's model "
                    + $"(max {Max} step {Step}, heartbeat {HeartbeatMs} ms, drain/{DrainIntervalMs} "
                    + "ms) is retained in this file and is one flip away.");
            return;
        }

        Console.WriteLine(
            $"[STAMINA] resource ({ResourceId},{ResourceType}) max {Max} step {Step}, "
                + $"heartbeat {HeartbeatMs} ms (PROVEN: the reference's idle player 2,992-3,009 ms), "
                + $"drain/{DrainIntervalMs} ms recover/{RecoverIntervalMs} ms (UNPROVEN rates), "
                + $"broadcast to viewers - StaminaResourceEvents={StaminaResourceEvents}");
#pragma warning restore CS0162
    }

    /// <summary>
    /// The assertions behind the boot line, for <c>--selftest-inventory</c>,
    /// <c>--selftest-speed</c> and <c>--selftest-world</c>. Returns the number that FAILED.
    ///
    /// <para>
    /// They follow the switches rather than hard-coding the ruling, so a bisect that turns the
    /// reference implementation model back on gets the reference's assertions back instead of a wall of red - the same
    /// discipline round 33 used for <c>ZoneCombatWire.ResourceEventTrailingBool</c>.
    /// </para>
    /// </summary>
    internal static int SelfCheck()
    {
        int failed = 0;

#pragma warning disable CS0162 // const off-switch: one arm is dead by design
        failed += Check(
            NoStamina2017 != StaminaResourceEvents,
            "the ruling switch and the parity switch cannot both be on - NoStamina2017 wins and "
                + "StaminaResourceEvents must be its opposite",
            $"NoStamina2017={NoStamina2017}, StaminaResourceEvents={StaminaResourceEvents}");

        if (NoStamina2017)
        {
            failed += Check(
                EventsSent == 0,
                "ZERO stamina ResourceEvents have left this process (USER RULING a: no stamina, "
                    + "no breathing)",
                $"{EventsSent} sent");

            failed += Check(
                SendSelfKeepsStaminaRow && ZoneSendSelf.DeclaredStamina >= Max,
                $"the declared stamina is pinned at or above the client's own MAX_VALUE {Max}, so "
                    + "the value can never sit under LowStaminaPercent 15 and play the breathing",
                $"row kept={SendSelfKeepsStaminaRow}, declared={ZoneSendSelf.DeclaredStamina}, "
                    + $"client MAX_VALUE={Max}, low-stamina threshold={Max * 15 / 100}");
        }
        else
        {
            failed += Check(
                Max == 600 && Step == 12,
                "stamina ceiling and step are the only values the reference wire ever carries",
                $"max {Max}, step {Step} (the reference's 600 / 588 / 576)");
        }
#pragma warning restore CS0162

        if (failed != 0)
        {
            Console.WriteLine($"[STAMINA] failed {failed} check(s)");
        }

        return failed;
    }

    private static int Check(bool ok, string what, string detail)
    {
        Console.WriteLine($"[STAMINA] {(ok ? "✅" : "⚠️")} {what} - {detail}");
        return ok ? 0 : 1;
    }
}
