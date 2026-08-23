using LoginServer.Login;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// <b>ROUND 33 (r33-console) — the four small things the reference server says that ours never did.</b>
///
/// <para>
/// Source: the reference implementation's-server ADMIN capture of 2026-08-22, decoded in
/// <c>research/ingest-admin-20260822-part1</c> (menu gateway
/// <c>packets_1118_62892.log</c>, match gateway <c>packets_1119_53544.log</c>, dead re-login
/// <c>packets_1118_53809.log</c>), and the analyst diff
/// <c>out\wave20260822-admin\console-admin-report.md</c> §2, §3.2, §5.4, §5.6, rows D5/D6/D10/D11.
/// Each item below carries its capture line; nothing here is inferred from a packer.
/// </para>
///
/// <list type="number">
/// <item><b>Sun-axis chat</b> (§2, D5). Every one of the reference's gateway login bursts opens with a
///   <c>Chat.ChatText</c> reading <c>Sun axis set to X: 45, Y: 0, Z: 0</c>
///   (<c>1118_62892:24</c>, <c>1119_53544:8</c>, <c>1118_53809:9</c>), and the MATCH gateway's
///   ClientIsReady group carries a second one with the match map's numbers,
///   <c>X: 48, Y: 9, Z: 0</c> (<c>1119_53544:1827</c>). Independently re-confirmed 11 more times
///   by PART 2 of the capture (<c>out\ingest-admin-20260822-part2\ops\cPacketIdChatBase.txt</c>:
///   eleven byte-identical 54-byte copies between 16:56:55 and 17:16:23) — those eleven sessions
///   sent NOTHING else of substance, so this line is the most-observed packet the reference server has.
///   We sent neither.</item>
/// <item><b>Voice</b> (§5.6, D11). c2s <c>82 09 00</c> is answered 41 ms later with
///   <c>82 0b | u64 self | "hello" | "hello"</c> (28 B), and 3.02 s after that comes the ONLY
///   <c>ClientUpdate.TextAlert</c> of the entire capture,
///   <c>Tap Alt + M to toggle voice chat muting.</c> We had no <c>0x82</c> handling at all — this
///   was the one true request/response gap in the console analyst's whole scope.</item>
/// <item><b>ProfileStats 0x94</b> (§5.4, D10). The client asks
///   <c>94 00 00 | u64 characterId</c> up to five times a session and the reference server never answers.
///   Neither do we — but ours logged it UNHANDLED every session, a false alarm in every
///   click-test log. It joins the deliberately-ignored tuple in <c>ZonePacketHandler</c>.</item>
/// <item><b>PlayDialogEffect(self, 0)</b> (§3.2, D6). Nine byte-identical
///   <c>09 1d 00 | u64 self | 00000000</c> packets: one in the menu login burst
///   (<c>1118_62892:14</c>) and eight around container / item use in the match
///   (16:50:30.087 … 16:50:35.0). Only the login copy is implemented here — see
///   <see cref="SelfDialogEffect"/> for why the other eight are a hand-off.</item>
/// </list>
///
/// <para>
/// Every behaviour in this file is behind a <c>const bool</c> whose default is the reference's behaviour.
/// Nothing here changes a packet that already existed; each switch adds or withholds one packet.
/// </para>
/// </summary>
internal static class ZoneConsoleParity
{
    // -----------------------------------------------------------------------------------------
    // Switches
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// MASTER OFF-SWITCH for this file. False = round 32 exactly: no sun-axis chat, no voice
    /// reply, no voice TextAlert, no login PlayDialogEffect. (The 0x94 log-noise fix lives in
    /// <c>ZonePacketHandler</c> and is not gated by this, because silence on the wire is what
    /// both servers already did — only our console log changes.)
    /// </summary>
    internal const bool Enabled = true;

    /// <summary>
    /// <b>Item 2.</b> The two <c>Chat.ChatText</c> sun-axis lines: one in the login burst, one in
    /// the match ClientIsReady group. Default ON = the reference's behaviour.
    /// </summary>
    internal const bool SunAxisChat = true;

    /// <summary>
    /// The login line's numbers come from <see cref="ZoneSky"/> rather than from a literal.
    /// <b>This is not a behaviour change today</b> — <c>ZoneSky.Fields</c> ships
    /// <c>sunAxisX/Y/Z = 45 / 0 / 0</c> in both the Capture and the Fixed column, which is
    /// exactly the text on the reference wire, so the packet is byte-identical either way and
    /// <see cref="SelfCheck"/> asserts it. It is ON so that the line can never start lying if a
    /// future round moves the sun: the console prints what we actually sent.
    /// </summary>
    internal const bool SunAxisChatFromOurSky = true;

    /// <summary>
    /// The MATCH line keeps the reference's numbers (<c>X: 48, Y: 9, Z: 0</c>) rather than ours. the reference's match
    /// map has a different sun from the reference's menu map; ours sends one weather block for both, so
    /// deriving this line from <see cref="ZoneSky"/> would print <c>45, 0, 0</c> and lose the
    /// capture parity for a line that is decoration either way (round 29's
    /// <c>fog-semantics-report.md</c> proved <c>sunAxis*</c> is INERT on this client — the sun is
    /// driven by the game clock, not by these floats). Default ON = the reference's bytes. OFF prints our own
    /// sky's numbers in both lines. <b>OPEN QUESTION for the user</b> — see the round-33 report.
    /// </summary>
    internal const bool MatchSunAxisChatCapturedValues = true;

    /// <summary>
    /// <b>Item 3.</b> Answer the client's <c>Voice</c> request. Default ON = the reference's behaviour.
    /// </summary>
    internal const bool VoiceReply = true;

    /// <summary>
    /// The <c>Tap Alt + M …</c> TextAlert that follows the voice reply by ~3 s. Separate from
    /// <see cref="VoiceReply"/> because it is the only TextAlert in 12,000 captured packets and
    /// is therefore the one line most likely to be judged noise by the user.
    /// </summary>
    internal const bool VoiceMuteHintAlert = true;

    /// <summary>
    /// <b>Item 4.</b> The login burst's <c>Command.PlayDialogEffect(self, effectId 0)</c>.
    /// Default ON = the reference's behaviour. The client's reaction to effect id 0 is UNKNOWN (probably
    /// "clear the dialog effect"); it is the cheapest possible thing to withhold if a click-test
    /// blames it.
    /// </summary>
    internal const bool PlayDialogEffectSelf = true;

    // -----------------------------------------------------------------------------------------
    // Derived (non-const so a `false` above cannot make the code after it unreachable)
    // -----------------------------------------------------------------------------------------

    internal static readonly bool UseSunAxisChat = Enabled && SunAxisChat;

    internal static readonly bool UseVoiceReply = Enabled && VoiceReply;

    internal static readonly bool UseVoiceAlert = Enabled && VoiceReply && VoiceMuteHintAlert;

    internal static readonly bool UseLoginDialogEffect = Enabled && PlayDialogEffectSelf;

    // -----------------------------------------------------------------------------------------
    // Measured constants
    // -----------------------------------------------------------------------------------------

    /// <summary>the reference's menu login burst's sun axis: <c>1118_62892:24</c> (and <c>1119_53544:8</c>,
    /// <c>1118_53809:9</c>, and eleven more in part 2).</summary>
    private const int LoginSunAxisX = 45;

    private const int LoginSunAxisY = 0;

    private const int LoginSunAxisZ = 0;

    /// <summary>the reference's MATCH ClientIsReady group's sun axis: <c>1119_53544:1827</c>.</summary>
    private const int MatchSunAxisX = 48;

    private const int MatchSunAxisY = 9;

    private const int MatchSunAxisZ = 0;

    /// <summary>
    /// <c>82 0b</c>'s two strings. Both are literally <c>"hello"</c> on the reference wire — a placeholder
    /// channel/user pair, not a name — so they are reproduced verbatim rather than filled with
    /// the player's name, which would change the packet length and is not what he sends.
    /// </summary>
    private const string VoiceString = "hello";

    /// <summary>The client's own wording, from the only TextAlert in the capture
    /// (<c>1119_53544</c> frame 14718, 16:50:14.718).</summary>
    internal const string VoiceMuteHint = "Tap Alt + M to toggle voice chat muting.";

    /// <summary>16:50:14.718 − 16:50:11.698 = 3.020 s.</summary>
    private const int VoiceAlertDelayMs = 3020;

    /// <summary><c>0x82</c> Voice. The sub is a <b>u8</b>: a u16 read of the reference reply's
    /// <c>0b 4c</c> is nonsense, and the request is 3 bytes total
    /// (<c>82 | 09 | 00</c> = opcode, sub, one payload byte).</summary>
    internal const byte VoiceOpcode = 0x82;

    private const byte VoiceRequestSub = 0x09;

    private const byte VoiceReplySub = 0x0b;

    // -----------------------------------------------------------------------------------------
    // 2. The sun-axis chat lines
    // -----------------------------------------------------------------------------------------

    private static string SunAxisText(int x, int y, int z) =>
        $"Sun axis set to X: {x}, Y: {y}, Z: {z}";

    /// <summary>
    /// The login burst's line. Numbers from <see cref="ZoneSky"/> when
    /// <see cref="SunAxisChatFromOurSky"/> is on — which today produces the reference's exact 54 bytes,
    /// because our shipped <c>sunAxisX/Y/Z</c> IS 45/0/0.
    /// </summary>
    internal static string LoginSunAxisText() =>
        SunAxisChatFromOurSky
            ? SunAxisText(
                (int)MathF.Round(ZoneSky.Value("sunAxisX")),
                (int)MathF.Round(ZoneSky.Value("sunAxisY")),
                (int)MathF.Round(ZoneSky.Value("sunAxisZ")))
            : SunAxisText(LoginSunAxisX, LoginSunAxisY, LoginSunAxisZ);

    /// <summary>The match ClientIsReady group's line.</summary>
    internal static string MatchSunAxisText() =>
        MatchSunAxisChatCapturedValues
            ? SunAxisText(MatchSunAxisX, MatchSunAxisY, MatchSunAxisZ)
            : LoginSunAxisText();

    /// <summary>
    /// <b>ONE LINE in <c>ZoneOnLogin.Build</c>.</b> the reference order is
    /// <c>cb00 UpdateWeatherData</c> (<c>:23</c>) → <b>chat</b> (<c>:24</c>) →
    /// <c>6100 ClientGameSettings</c> (<c>:25</c>). Ours emits <c>0x61</c> before <c>0xcb</c>
    /// (a pre-existing ordering difference this round does not touch), so the chat goes
    /// immediately after <c>UpdateWeatherData</c> — adjacent to the weather block, which is the
    /// property that makes the reference's placement meaningful.
    ///
    /// <para>
    /// The <c>Chat.ChatText</c> writer is <c>ZoneAdmin.ChatText</c> — reused, not forked, so the
    /// 14-byte white trailer can only be defined once.
    /// </para>
    /// </summary>
    internal static byte[][] LoginBurst(PlayerCharacter character)
    {
        var packets = new List<byte[]>(2);

        if (UseLoginDialogEffect)
        {
            packets.Add(SelfDialogEffect(character.CharacterId));
        }

        if (UseSunAxisChat)
        {
            packets.Add(ZoneAdmin.ChatText(LoginSunAxisText()));
        }

        return [.. packets];
    }

    /// <summary>
    /// <b>ONE LINE in <c>ZoneClientReady.BuildPackets</c>.</b> the reference's second (match) gateway puts a
    /// second sun-axis line inside the ClientIsReady reply group, right after <c>a1 05</c> and
    /// before <c>68 08</c>/<c>cf 11</c>/<c>cf 0f</c> (<c>1119_53544:1827</c>). the reference's match gateway
    /// is a whole second connection; ours transfers in place, so the equivalent moment is the
    /// SECOND ClientIsReady — the one law 7 calls <c>characterReleased</c>.
    /// </summary>
    internal static List<byte[]> OnClientIsReady(ZoneSession session)
    {
        if (!UseSunAxisChat || session.ClientIsReadyCount != 2)
        {
            return [];
        }

        string text = MatchSunAxisText();

        Console.WriteLine(
            $"[zone] {session.Remote}    [CONSOLE] match sun-axis chat \"{text}\" "
                + "(the reference's 1119_53544:1827, inside the ClientIsReady group). Switch SunAxisChat");

        return [ZoneAdmin.ChatText(text)];
    }

    // -----------------------------------------------------------------------------------------
    // 4. PlayDialogEffect(self, 0)
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// <c>09 1d 00 | u64 characterId | 00000000</c> — 15 bytes, effect id <b>0</b>, aimed at the
    /// player's OWN character. All nine of the reference's are byte-identical.
    ///
    /// <para>
    /// The writer is <c>ZoneCombatThrowables.PlayDialogEffect</c>, reused rather than forked.
    /// </para>
    /// <para>
    /// <b>HAND-OFF (r33-items).</b> Only the LOGIN copy is wired up here. The other eight land
    /// in the match at 16:50:30.087 / .283 / .580 / 32.1 / 32.3 / 34.5 / 34.7 / 35.0
    /// (<c>ops\cCommandPacketIdPlayDialogEffect.txt</c>), each sharing its millisecond with a
    /// <c>d0 03 CharacterState.InteractionStop</c> and the first with a 193-byte <c>c9 06</c>
    /// for the self guid — i.e. they belong to the item-use / container path, which is
    /// <c>ZoneItemUse.cs</c> / <c>ZoneInventory.cs</c> / <c>ZoneLoot.cs</c>, r33-items' files this
    /// round. Splicing a packet between the <c>d0 02</c> and <c>d0 03</c> of an interaction would
    /// also break <c>ZoneInventoryGate.cs:545-546</c>, which asserts that pair is adjacent. This
    /// method is public so that path can add it in one line when it owns the ordering.
    /// </para>
    /// </summary>
    internal static byte[] SelfDialogEffect(ulong characterId) =>
        ZoneCombatThrowables.PlayDialogEffect(characterId, 0);

    // -----------------------------------------------------------------------------------------
    // 3. Voice
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// <c>82 0b | u64 characterId | String8 "hello" | String8 "hello"</c> — 28 bytes, exactly the reference's
    /// reply (<c>1119_53544</c> frame 33708). Sub <c>0x0b</c> is not in the reference's
    /// <c>voice.ts</c> (which stops at <c>0x8209</c>) and <c>registrations.json</c> names no
    /// <c>0x82</c> sub at all, so the field NAMES are read off the shape; the BYTES are the reference's.
    /// </summary>
    internal static byte[] VoiceReplyPacket(ulong characterId)
    {
        var w = new PacketWriter(32);
        w.WriteUInt8(VoiceOpcode);
        w.WriteUInt8(VoiceReplySub);
        w.WriteUInt64(characterId);
        w.WriteString(VoiceString);
        w.WriteString(VoiceString);
        return w.ToArray();
    }

    /// <summary>
    /// The client's <c>82 09 00</c>, from <c>ZoneMenuReplies.Handle</c>'s dispatch on
    /// <c>inner[0]</c> — which is where every opcode with no case of its own already lands, so
    /// this costs <c>ZonePacketHandler</c> nothing.
    ///
    /// <para>
    /// It arrives 2.9 s after <c>cf 16 MATCH START</c>: the client asks for voice as the match
    /// opens. The reply is +41 ms on the reference wire; ours is same-flush, which is inside that.
    /// </para>
    /// </summary>
    internal static List<byte[]> OnVoice(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        if (!UseVoiceReply || inner.Length < 2 || inner[0] != VoiceOpcode)
        {
            return [];
        }

        byte sub = inner[1];

        if (sub != VoiceRequestSub)
        {
            Console.WriteLine(
                $"[zone] {session.Remote}    [VOICE] 0x82 sub 0x{sub:x2} "
                    + $"({inner.Length} B) — the capture only ever shows sub 0x09, not answered: "
                    + $"{Convert.ToHexString(inner).ToLowerInvariant()}");
            return [];
        }

        byte[] reply = VoiceReplyPacket(session.Character.CharacterId);

        ArmMuteHint(session);

        Console.WriteLine(
            $"[zone] {session.Remote}    [VOICE] 82 09 -> 82 0b {reply.Length} B "
                + $"(\"{VoiceString}\" x2)"
                + (UseVoiceAlert
                    ? $", TextAlert \"{VoiceMuteHint}\" armed +{VoiceAlertDelayMs} ms"
                    : ", mute hint OFF")
                + ". Switch VoiceReply");

        return [reply];
    }

    // -----------------------------------------------------------------------------------------
    // The delayed TextAlert — same pattern as ZoneCaptureParity's delayed second 05
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// Per-session timing state, kept here so that turning <see cref="Enabled"/> off leaves not
    /// one field of <c>ZoneSession</c> touched.
    /// </summary>
    private static readonly Dictionary<ZoneSession, long> MuteHintDueAt = [];

    private static void ArmMuteHint(ZoneSession session)
    {
        if (!UseVoiceAlert)
        {
            return;
        }

        lock (MuteHintDueAt)
        {
            MuteHintDueAt[session] = ZoneHeartbeat.ServerClockMs + VoiceAlertDelayMs;
        }
    }

    /// <summary>
    /// Called from <c>Program.cs</c>'s <c>OnSweep</c> — the 250 ms transport sweep, which is the
    /// one wall-clock loop in the process and already holds the lock that makes zone state
    /// single-threaded (law 8). A <c>Timer</c> would fire outside it.
    /// </summary>
    internal static void OnSweep()
    {
        if (!UseVoiceAlert)
        {
            return;
        }

        long now = ZoneHeartbeat.ServerClockMs;
        List<ZoneSession> due = [];

        lock (MuteHintDueAt)
        {
            if (MuteHintDueAt.Count == 0)
            {
                return;
            }

            var alive = new HashSet<ZoneSession>(PlayerRegistry.Sessions);

            foreach ((ZoneSession session, long at) in MuteHintDueAt.ToList())
            {
                if (!alive.Contains(session))
                {
                    MuteHintDueAt.Remove(session);
                    continue;
                }

                if (now >= at)
                {
                    MuteHintDueAt.Remove(session);
                    due.Add(session);
                }
            }
        }

        foreach (ZoneSession session in due)
        {
            Console.WriteLine(
                $"[zone] {session.Remote}    [VOICE] TextAlert \"{VoiceMuteHint}\" "
                    + $"(+{VoiceAlertDelayMs} ms, the reference's 1119_53544 f14718 — the only TextAlert in "
                    + "the whole capture)");

            ZonePacketHandler.PushTo(session, [ZoneAdmin.TextAlert(VoiceMuteHint)]);
        }
    }

    // -----------------------------------------------------------------------------------------
    // Boot self-check
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// Rebuilds every packet in this file and compares it against the reference implementation's captured hex,
    /// so a layout regression is caught at boot rather than by a client that answers a bad packet
    /// with silence (law 10). Called once from <c>Program.cs</c> and again from
    /// <c>--selftest-console</c>.
    /// </summary>
    public static void SelfCheck() => Report(Verify());

    /// <summary>The checks, as (ok, description) rows, so the console self-test can count them.
    /// </summary>
    internal static IEnumerable<(bool Ok, string What)> Verify()
    {
        // the reference's login-burst ChatText, 54 B, packets_1118_62892.log:24 (and 10 more copies).
        const string capturedLoginChat =
            "0605002100000053756e20617869732073657420746f20583a2034352c20593a20302c205a3a2030"
                + "00000000ffffff00000000000000";

        byte[] loginChat = ZoneAdmin.ChatText(LoginSunAxisText());

        yield return (
            Hex(loginChat) == capturedLoginChat,
            $"login sun-axis ChatText is the reference's 54 captured bytes ({loginChat.Length} B, "
                + $"\"{LoginSunAxisText()}\")");

        yield return (
            LoginSunAxisText() == "Sun axis set to X: 45, Y: 0, Z: 0",
            "the login line's numbers come out of ZoneSky as 45/0/0 — the same sun the weather "
                + "block on the wire carries, so the console line cannot lie");

        byte[] matchChat = ZoneAdmin.ChatText(MatchSunAxisText());

        yield return (
            MatchSunAxisText() == "Sun axis set to X: 48, Y: 9, Z: 0",
            $"match sun-axis line is the reference's 1119_53544:1827 text (\"{MatchSunAxisText()}\", "
                + $"{matchChat.Length} B)");

        // the reference's voice reply, 28 B, packets_1119_53544 frame 33708.
        byte[] voice = VoiceReplyPacket(0x8f481b32234b0d4cUL);

        yield return (
            Hex(voice) == "820b4c0d4b23321b488f0500000068656c6c6f0500000068656c6c6f",
            $"Voice reply 82 0b reproduces the reference's 28 captured bytes ({voice.Length} B)");

        yield return (voice.Length == 28, $"Voice reply is 28 bytes (got {voice.Length})");

        // the reference's TextAlert, 47 B, packets_1119_53544 frame 14718.
        byte[] alert = ZoneAdmin.TextAlert(VoiceMuteHint);

        yield return (
            Hex(alert) == "1131002800000054617020416c74202b204d20746f20746f67676c6520766f696365"
                + "2063686174206d7574696e672e",
            $"voice TextAlert reproduces the reference's 47 captured bytes ({alert.Length} B)");

        // the reference's PlayDialogEffect, 15 B, packets_1118_62892.log:14 — all nine identical.
        byte[] dialog = SelfDialogEffect(0x8f481b32234b0d4cUL);

        yield return (
            Hex(dialog) == "091d004c0d4b23321b488f00000000",
            $"PlayDialogEffect(self, 0) reproduces the reference's 15 captured bytes ({dialog.Length} B)");
    }

    private static string Hex(byte[] packet) => Convert.ToHexString(packet).ToLowerInvariant();

    private static void Report(IEnumerable<(bool Ok, string What)> checks)
    {
        int ok = 0;
        int bad = 0;

        Console.WriteLine(
            $"[CONSOLE] round-33 console parity: enabled={Enabled}, sunAxisChat={SunAxisChat} "
                + $"(login from our sky={SunAxisChatFromOurSky}, match keeps the reference's 48/9/0="
                + $"{MatchSunAxisChatCapturedValues}), voiceReply={VoiceReply} "
                + $"(+{VoiceAlertDelayMs} ms mute hint={VoiceMuteHintAlert}), "
                + $"loginPlayDialogEffect={PlayDialogEffectSelf}");

        foreach ((bool good, string what) in checks)
        {
            if (good)
            {
                ok++;
                continue;
            }

            bad++;
            Console.WriteLine($"[CONSOLE] ⚠️ {what}");
        }

        Console.WriteLine(
            bad == 0
                ? $"[CONSOLE] {ok}/{ok} packets byte-identical to the 2026-08-22 admin capture"
                : $"[CONSOLE] ⚠️ {bad} of {ok + bad} packet checks FAILED");
    }
}
