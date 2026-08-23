using System.Security.Cryptography;
using LoginServer.Soe;
using LoginServer.Login;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// <b>Everything the captured reference server says in the main menu that this one never did.</b>
///
/// <para>
/// Round 21, from the round-20 decode of <c>research/captures/game_clean.pcapng</c>
/// (<c>research/zonedecode_menu\timeline_all.txt</c>, session <c>1118:64205</c> unless a
/// row says otherwise) and the two specs built on it,
/// <c>research/wave20260820\menu_gap_list.md</c> §1 (Wave A) and
/// <c>menu_visual_parity.md</c> §5. Round 20 decoded all of this and wrote ZERO code; this file
/// is the code.
/// </para>
///
/// <para>
/// <b>Every constant blob in here is VERBATIM wire bytes</b>, pasted from the capture as hex and
/// never re-derived through a field model. That is deliberate and it is the lesson of round 20:
/// where a payload is invariant across all four captured menu sessions, re-deriving it through
/// our own understanding of the fields is a way to be wrong in a way the client answers with
/// silence. Where a field genuinely varies per session (the character id in
/// <see cref="SetSwitch"/>) the packet is built, and <see cref="SelfCheck"/> rebuilds the
/// reference's own id back into it and compares against the reference's bytes.
/// </para>
///
/// <para>
/// <b>Timeline evidence, capture-time order, session 1118:64205:</b>
/// </para>
/// <code>
///   t 10.615  c2s  98                       GetContinentBattleInfo
///   t 10.615  c2s  b2                       GetRewardBuffInfo
///   t 12.247  c2s  04                       ClientIsReady
///   t 16.675  s2c  b1  (49 B)               RewardBuffInfo        &lt;- answered in the ready flush
///   t 16.675  s2c  97  (44 B)               ContinentBattleInfo   &lt;- answered in the ready flush
///   t 16.675  s2c  44  (13 B)               POIChangeMessage
///   t 16.675  s2c  05                       ZoneDoneSendingInitialData
///   t 17.078  s2c  04                       ClientIsReady echoed back (NOT implemented, see below)
///   t 17.079  s2c  09 40 00 x172            AddWorldCommand
///   t 17.079  s2c  dd 02  (33 B) x2         Audio.SetSwitch  ShoeType/Stealth
///   t 20.088  c2s  68 06  (26 B)            MatchHistoryRequest
///   t 20.140  s2c  68 07  (194 B)           MatchHistoryReply
///   t 20.344  c2s  27 19 00                 InGamePurchase.AccountInfoRequest
///   t 20.376  c2s  27 14 00                 InGamePurchase.CountryCodesRequest
///   t 20.391  s2c  27 1a 00  (24 B)         InGamePurchase.AccountInfoResponse
///   t 20.415  s2c  27 15 00  (29 B)         InGamePurchase.CountryCodesResponse
///   t 28.783  s2c  ee 02 00 00 00           PlayerWorldTransferReply
///   t 28.830  s2c  dd 03  (18 B)            Audio.PostEvent "KotK_Loading"  &lt;- last on 1118
/// </code>
///
/// <para>
/// <b>GameTimeSync</b> is its own row: 189 sends on this menu session and 124 on the in-world
/// gateway 1119, and <b>every one of the 313 carries the identical 14-byte payload</b>
/// <c>1d 1c89000000000000 00000000 01</c> = time 35,100 s (09:45, morning light), cycle_speed
/// 0.0f (the sky is FROZEN), flag 1. Ours sent <c>43200 / 0.1f / false</c> exactly once. Both the
/// values and the cadence are adopted here — see <see cref="OnSweep"/> for the 4 Hz caveat, and
/// note the reference keeps sending it IN-WORLD too, so this does not stop at the transfer.
/// </para>
///
/// <para>
/// <b>Deliberately NOT implemented</b>, and why: the reference also echoes <c>04</c> ClientIsReady
/// back to the client (t 17.078) and sends <c>05</c> ZoneDoneSendingInitialData TWICE. Both are
/// PROVEN present and both have UNKNOWN effect (menu_gap_list.md rows 1.13/1.14). They sit inside
/// the ClientIsReady reply, which is the one burst whose ORDER this project has paid to get right,
/// so they are left for a wave that can click-test them on their own.
/// </para>
/// </summary>
internal static class ZoneMenuReplies
{
    // -----------------------------------------------------------------------------------------
    // Off-switches (law 10). Each one names, in its doc, exactly what flipping it restores.
    // -----------------------------------------------------------------------------------------

    /// <summary>Master switch for this whole file. False = the server behaves exactly as it did
    /// before round 21's menu wave: no world commands, no answers to MatchHistory /
    /// InGamePurchase / ContinentBattleInfo / RewardBuffInfo, no POI change, no audio, no
    /// GameTimeSync cadence, and the pre-round-21 sky. The StaticView/mannequin half lives in
    /// <see cref="ZoneStaticView"/> and has its own switch.</summary>
    internal const bool Enabled = true;

    /// <summary>The <c>09 40 00</c> AddWorldCommand registrations. False = the client's
    /// <c>/</c> autocomplete stays empty, as before.</summary>
    internal const bool SendWorldCommands = true;

    /// <summary>
    /// <b>ROUND 33 (r33-console, item 1).</b> Build the burst from the 2026-08-22 ADMIN capture's
    /// <b>178</b> names (<see cref="WorldCommands178"/>) instead of the 2026-08-21 <b>172</b>
    /// (<see cref="WorldCommands172"/>). The diff is +6 / −0 —
    /// <c>clothingtest emotelist e emoteplay emote fists</c> — re-derived from
    /// <c>ops\cCommandPacketIdAddWorldCommand.txt</c> in this round, not copied from a report.
    /// Default ON = the reference implementation's current behaviour.
    ///
    /// <para>
    /// This does NOT by itself put six new tiles in the player's <c>/</c> menu:
    /// <c>ZoneAdminCommands.CuratedKotkSet</c> drops every name this server cannot answer, and of
    /// the six only <c>emote</c> and <c>emotelist</c> are in <c>ZoneCommands</c>'s registry. What
    /// it fixes is the ORACLE — the list our parity checks measure themselves against was a day
    /// stale, so "we match the reference's set" was being asserted against the wrong set.
    /// </para>
    /// </summary>
    internal const bool CapturedCommandList178 = true;

    /// <summary>
    /// <b>ROUND 33 (r33-console, item 1) — WHERE the burst sits in the ClientIsReady reply.</b>
    ///
    /// <para>
    /// the reference's placement (<c>packets_1118_62892.log:151-345</c>): c2s <c>0200</c>
    /// ClientFinishedLoading → s2c <c>9501</c> SetCharacterEquipment (683 B) → <c>a103</c> →
    /// <b>178× <c>09 40</c></b> → <c>9501</c> again / <c>87 04</c> / <c>a105</c> / <c>d7</c> →
    /// <c>09 c6 04</c> RunSpeed. The burst is BETWEEN the two <c>95 01</c>s, not at the end of the
    /// reply. Ours (round 21) appended it near the tail, after the <c>04</c> echo.
    /// </para>
    /// <para>
    /// ON moves the AddWorldCommand packets to <see cref="OnClientIsReadyEarly"/>, which
    /// <c>ZoneClientReady.BuildPackets</c> splices in immediately after the first dress — i.e.
    /// between the ready reply's two <c>95 01</c>s, which is the reference order. OFF leaves them where
    /// round 21 put them. <b>Hand-off:</b> the <c>95 01</c> lines themselves belong to
    /// r33-wardrobe's full-rebuild item (round-33 brief, r33-wardrobe §3) — this switch only
    /// chooses which side of their first dress the command burst lands on, and adds no
    /// equipment packet of its own.
    /// </para>
    /// </summary>
    internal const bool BurstBetweenDressPackets = true;

    /// <summary>MatchHistory, InGamePurchase AccountInfo + CountryCodes, ContinentBattleInfo,
    /// RewardBuffInfo. False = those requests are dropped again, which is the state HANDOFF
    /// recorded as the gear-button-freeze suspect list ("asks for and does not get").</summary>
    internal const bool AnswerDroppedRequests = true;

    /// <summary>POIChangeMessage, Audio.SetSwitch and Audio.PostEvent. False = no region name on
    /// screen, default footstep bank, no loading sting.</summary>
    internal const bool SendMenuFurniture = true;

    /// <summary>GameTimeSync values <c>35100 / 0.0f / true</c> everywhere this server sends one.
    /// False = back to <c>ZoneSettings.GameTime</c> / <c>CycleSpeed</c> (43200 / 0.1f / false),
    /// i.e. noon with a ticking sky.</summary>
    internal const bool ReferenceGameTimeSync = true;

    /// <summary>Push GameTimeSync on the SOE resend sweep. False = it is only sent when the
    /// client asks and once at ClientIsReady, as before.</summary>
    internal const bool GameTimeSyncSweep = true;

    /// <summary>The <c>[UI]</c> one-line window log. False = only the older, wordier
    /// <c>[UIEVENT]</c> line in <c>ZonePacketHandler.HandleWallOfData</c>.</summary>
    internal const bool LogUiEvents = true;

    /// <summary>
    /// <b>FROZEN ROW.</b> The sky filename in the weather block: <c>sky_Z_clouds.dds</c> (the reference's,
    /// lower-case and <c>.dds</c>) instead of <c>sky_Z_Clouds.xml</c> (ours).
    /// <c>menu_visual_parity.md</c> §6 calls this the highest-value single visible fix in the
    /// whole table, and <c>ZoneOnLogin.WriteWeather</c> records that the client has NO fallback —
    /// H1Z1.exe contains no sky_*.xml strings at all, so this string alone decides what sky is
    /// drawn.
    ///
    /// <para>
    /// Default ON. It changes the ONE weather block shared by SendZoneDetails (0x16),
    /// UpdateWeatherData (0xcb) and ClientBeginZoning, so all three stay consistent by
    /// construction — which is what the reference's own bytes do (the reference's 152-byte block is
    /// byte-identical inside 0x16 and standalone in 0xcb). <b>Field alignment was verified
    /// against the reference's 153-byte 0xcb before this was flipped:</b> 21 floats, then the string, then 12
    /// floats — exactly our field count on both sides — and the reference's 13th float is 45.0 precisely
    /// where ours writes sunAxisX, which the reference's own ChatBase echo
    /// (<c>"Sun axis set to X: 45, Y: 0, Z: 0"</c>) independently confirms.
    /// </para>
    ///
    /// <para>False = <c>ZoneSettings.CloudFile</c>, the pre-round-21 string.</para>
    /// </summary>
    internal const bool ReferenceSkyFile = true;

    /// <summary>
    /// <b>FROZEN ROW, default OFF.</b> SendZoneDetails <c>name_id</c> 7699 -> 14464 (the reference's proven
    /// value). Off because it is a second variable in the byte-frozen login burst and this wave
    /// is already spending <see cref="ReferenceSkyFile"/> there; law 10 says one variable per run
    /// in that burst. Flip it alone, next click.
    /// </summary>
    internal const bool ReferenceZoneNameId = false;

    /// <summary>
    /// <b>FROZEN ROW, default OFF.</b> InitializationParameters (0x6f) restructured to the reference's 80
    /// bytes: <c>"LIVE"</c> + <c>"SKU_Is_KOTK"</c> + <c>1, 0, 111</c> + a ruleset block naming
    /// <c>"BattleRoyale"</c> + <c>0, 1, 124, 124, 0, 111, 124</c>, against our
    /// <c>"LIVE_KOTK"</c> + empty + rulesetCount 0. Structurally different, third variable in the
    /// frozen burst, so off. See <see cref="InitializationParameters"/> for the verbatim bytes.
    /// </summary>
    internal const bool ReferenceInitParameters = false;

    // -----------------------------------------------------------------------------------------
    // Composite gates.
    //
    // The switches above are `const bool` because law 10 asks for one named constant per
    // behaviour change and because that is what every other file in this server greps as. A
    // `const` condition is folded at compile time, though, so `if (Enabled && Something)` makes
    // the code after it provably unreachable and this zero-warning build stops being
    // zero-warning. These non-const mirrors are what the code actually branches on; flipping a
    // switch above still flips everything, and the warning goes away.
    // -----------------------------------------------------------------------------------------

    internal static readonly bool UseWorldCommands = Enabled && SendWorldCommands;

    /// <summary>ROUND 33 — send the AddWorldCommand burst from
    /// <see cref="OnClientIsReadyEarly"/> (the reference's placement) rather than from
    /// <see cref="OnClientIsReady"/> (round 21's).</summary>
    internal static readonly bool UseEarlyWorldCommandBurst =
        Enabled && SendWorldCommands && BurstBetweenDressPackets;

    internal static readonly bool UseDroppedRequestReplies = Enabled && AnswerDroppedRequests;

    internal static readonly bool UseMenuFurniture = Enabled && SendMenuFurniture;

    internal static readonly bool UseReferenceGameTimeSync = Enabled && ReferenceGameTimeSync;

    internal static readonly bool UseGameTimeSyncSweep =
        Enabled && GameTimeSyncSweep && ReferenceGameTimeSync;

    internal static readonly bool UseUiEventLog = Enabled && LogUiEvents;

    internal static readonly bool UseReferenceSky = Enabled && ReferenceSkyFile;

    internal static readonly bool UseReferenceNameId = Enabled && ReferenceZoneNameId;

    internal static readonly bool UseReferenceInitParameters = Enabled && ReferenceInitParameters;

    // -----------------------------------------------------------------------------------------
    // Reference constants
    // -----------------------------------------------------------------------------------------

    /// <summary>the reference's sky, exactly: <c>u32 16</c> + <c>736b795f5a5f636c6f7564732e646473</c>.</summary>
    internal const string ReferenceCloudFile = "sky_Z_clouds.dds";

    /// <summary>The sky filename actually written into the weather block. One property, so
    /// SendZoneDetails and UpdateWeatherData can never disagree.</summary>
    internal static string CloudFile =>
        UseReferenceSky ? ReferenceCloudFile : ZoneSettings.CloudFile;

    /// <summary>the reference's SendZoneDetails <c>name_id</c>. Ours is 7699.</summary>
    internal const uint ReferenceNameId = 14464;

    /// <summary>Seconds into the day. 35,100 = 09:45 — morning light, not our noon.</summary>
    internal const ulong ReferenceGameTime = 35100;

    /// <summary>0.0f: the sky does not move at all on the reference server.</summary>
    internal const float ReferenceCycleSpeed = 0f;

    /// <summary>the reference's third GameTimeSync field is 1; ours was 0.</summary>
    internal const bool ReferenceGameTimeFlag = true;

    // -----------------------------------------------------------------------------------------
    // Verbatim payloads
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// MatchHistoryReply, <c>68 07</c>, 194 B, t 20.140. Answers the client's <c>68 06</c>
    /// (26 B) request. Six history rows and a trailing run of ones; the field split is NOT
    /// modelled because nothing here needs to vary yet — this is a menu panel, and a wrong split
    /// would be a silent parse failure for no gain.
    /// </summary>
    private static readonly byte[] MatchHistoryBytes = Convert.FromHexString(
        "6807010000000000000001000000000000000100000001000000fb3d000001000000050000"
            + "0000dae10a0000000046cd0000010000000200000000dae20a000000004ac400000100000000"
            + "00000000dae30a0000000008ab0000030000000000000000dae40a0000000008ab0000030000"
            + "000000000000dae50a00000000a5850000140000000100000001000000050000000f27000045"
            + "6d0300010000000100000001000000010000000100000001000000010000000100000001"
            + "000000");

    /// <summary>InGamePurchase.AccountInfoResponse, <c>27 1a 00</c>, 24 B, t 20.391. Payload
    /// decodes as <c>u32 1</c>, <c>"en_US"</c>, <c>"USD"</c>, <c>u8 0</c>.</summary>
    private static readonly byte[] AccountInfoBytes = Convert.FromHexString(
        "271a000100000005000000656e5f55530300000055534400");

    /// <summary>InGamePurchase.CountryCodesResponse, <c>27 15 00</c>, 29 B, t 20.415. One entry:
    /// <c>u32 1</c>, <c>u32 1</c>, <c>u32 2</c>, <c>"US"</c>, then eleven zero bytes.</summary>
    private static readonly byte[] CountryCodesBytes = Convert.FromHexString(
        "2715000100000001000000020000005553000000000000000000000000");

    /// <summary>ContinentBattleInfo, <c>97</c>, 44 B, t 16.675. Answers the client's one-byte
    /// <c>98</c> GetContinentBattleInfo. <c>u32 1,1,1,1</c>, <c>u32 0 x5</c>, <c>u32 2</c>
    /// <c>"Z2"</c>, <c>f32 100.0</c>, <c>u8 1</c> — field split INFERRED, bytes PROVEN.</summary>
    private static readonly byte[] ContinentBattleInfoBytes = Convert.FromHexString(
        "970100000001000000010000000100000000000000000000000000000000000000020000005a320000c84201");

    /// <summary>RewardBuffInfo, <c>b1</c>, 49 B, t 16.675. Answers the client's one-byte
    /// <c>b2</c> GetRewardBuffInfo. Twelve floats, 1.0 through 12.0.</summary>
    private static readonly byte[] RewardBuffInfoBytes = Convert.FromHexString(
        "b10000803f0000004000004040000080400000a0400000c0400000e0400000004100001041000020410000"
            + "304100004041");

    /// <summary>POIChangeMessage, <c>44</c>, 13 B, t 16.675. <c>u32 0 | u32 115 | u32 0</c>. Sent
    /// on 1118 AND 1119 with the same bytes.</summary>
    private static readonly byte[] PoiChangeBytes =
        Convert.FromHexString("44000000007300000000000000");

    /// <summary>Audio.PostEvent, <c>dd 03</c>, 18 B, t 28.830 — the LAST packet the reference
    /// sends on the menu gateway, right after PlayerWorldTransferReply. <c>u32 12</c> +
    /// <c>"KotK_Loading"</c>.</summary>
    private static readonly byte[] AudioLoadingBytes = Convert.FromHexString(
        "dd030c0000004b6f744b5f4c6f6164696e67");

    /// <summary>
    /// The reference's own Audio.SetSwitch, kept only so <see cref="SelfCheck"/> can rebuild it
    /// through <see cref="SetSwitch"/> with the reference's character id and prove the builder byte-for-byte.
    /// <c>dd 02 | u64 charId | "ShoeType" | "Stealth"</c>, 33 B, t 17.079.
    /// </summary>
    private static readonly byte[] ReferenceSetSwitchBytes = Convert.FromHexString(
        "dd02367aff0eacc093610800000053686f655479706507000000537465616c7468");

    /// <summary>the reference's character id in the capture. <see cref="SelfCheck"/> only.</summary>
    private const ulong ReferenceCharacterId = 0x6193c0ac0eff7a36;

    /// <summary>
    /// InitializationParameters (0x6f), the reference's 80 bytes verbatim, behind
    /// <see cref="ReferenceInitParameters"/>. Identical on 1118 and 1119.
    /// </summary>
    private static readonly byte[] InitParametersBytes = Convert.FromHexString(
        "6f040000004c4956450b000000534b555f49735f4b4f544b01000000000000006f0000000c000000426174"
            + "746c65526f79616c6500000000010000007c0000007c000000000000006f0000007c000000");

    /// <summary>
    /// <b>the reference implementation's console-command names, in the reference wire ORDER.</b> Two rows, one switch.
    ///
    /// <para>
    /// <see cref="WorldCommands178"/> is the ROUND-33 oracle: all 178 <c>09 40 00 | u32 len |
    /// utf8 name</c> packets of the 2026-08-22 ADMIN capture's menu session, decoded from
    /// <c>out\ingest-admin-20260822-part1\ops\cCommandPacketIdAddWorldCommand.txt</c>
    /// (<c>packets_1118_62892.log:155</c> <c>help</c> … <c>:345</c> <c>me</c>, 178 packets in
    /// 59 ms). <see cref="WorldCommands172"/> is the 2026-08-21 row it replaces. The diff is
    /// <b>+6, −0</b>: <c>clothingtest</c>, <c>emotelist</c>, <c>e</c>, <c>emoteplay</c>,
    /// <c>emote</c>, <c>fists</c> — he added an emote toolbox and a clothing test between the
    /// two captures. Verified by re-decoding the capture, not copied from prose.
    /// </para>
    /// <para>
    /// <b>the reference order IS NOT A PROPERTY OF the reference server.</b> The same 178 names leave the reference's second
    /// gateway (<c>1119:53544</c>) in a DIFFERENT permutation — session 1 opens
    /// <c>help clothingtest savevehicles weapondef …</c>, session 2 opens
    /// <c>clothingtest savevehicles weapondef help …</c> — so he is iterating a hash table whose
    /// bucket order differs per process. Round 21's "reproduce the reference wire order" assertion was
    /// therefore parity with a coin flip and has been retired (see <c>ZoneAdmin.SelfCheck</c>).
    /// The order here is kept only because it is a real capture and costs nothing.
    /// </para>
    /// <para>
    /// The list is also intelligence about the reference server: <c>startmatch</c>, <c>kotkdrop</c>,
    /// <c>parachute</c>, <c>planerail</c>, <c>spawncar</c>, <c>toxicgas</c>,
    /// <c>updateplayercount</c>, <c>deathscreen</c> — the machinery the capture never exercised
    /// exists over there. <b>These names only populate the client's autocomplete; this server
    /// does not implement them</b>, and <c>ZoneAdminCommands.CuratedKotkSet</c> keeps every one
    /// this server cannot answer OFF the wire, so a new name here is not automatically a new
    /// tile in the player's <c>/</c> menu.
    /// </para>
    /// </summary>
    internal static readonly string[] WorldCommands178 =
    [
        "help", "clothingtest", "savevehicles", "weapondef", "rebootcancel", "shoetype",
        "dev", "debug", "titan", "deletedecoys", "uiindicator", "banid", "sendpacket",
        "colorkeys", "tpto", "reboot", "disablesave", "netstats", "zonetest", "destroycrate",
        "console", "sunaxis", "addallskins", "projectilespawn", "proxtest", "selectslot",
        "saveairdropspawn", "ban", "recipeTest", "deliverytest", "updateplayercount",
        "BR_Manual", "server", "giverewardtoall", "slay", "kick", "rat", "freezetime",
        "additem", "skins", "vanish", "whisper", "deathstate", "serverlock", "!!h1custom!!",
        "delivery", "doorinfo", "spectatorpacket", "planerail", "pop", "interactglow",
        "setcurrency", "z", "savespawn", "crateability", "spawninfo", "emotelist", "slot",
        "spawnloot", "closegame", "dummyfacing", "startmatch", "spawndoor", "animstate",
        "nearents", "gmp", "spamied", "findlog", "getnetstats", "speccat", "kit", "tp", "1",
        "spawndestructible", "listdummycars", "recipeTestManual", "airdrop", "hitmarker",
        "time", "serverinfo", "deathbytes", "unban", "savecharacters", "proxfake", "proxlive",
        "weaponability", "sendself", "poutine", "decoy", "navrecord", "despondummycar",
        "listprocesses", "xppopup", "unk03", "gm", "dismounttest", "mute", "sfog",
        "spawnkotkcrate", "addcontaineritem", "hoodie", "heal", "uievent", "givereward",
        "listmodules", "nextsave", "repdata", "doortweak", "e", "emoteplay", "emote",
        "deathscreen", "gettime", "killfeed", "fists", "staticview", "tphere",
        "reloaddestructibles", "move", "replstate", "globalunmute", "nv", "setlevel",
        "globalmute", "unmute", "chat", "location", "players", "speedtime", "toxicgas",
        "clientinfo", "parachute", "doorscale", "deepcover", "zone", "save", "spawndummycar",
        "addcurrency", "kotkdrop", "ping", "removefakeplayers", "neardrop", "normalsize", "d",
        "r", "despawnobjects", "enableSyncTest", "carrytest", "zonebroadcast",
        "spawnfakeplayer", "solosinfo", "ghosttest", "setmode", "spawnbarrel", "superman",
        "airdropmap", "nina", "respawn", "mountskip", "dto", "listwindows", "crateprojectile",
        "hood", "wipetopten", "lighting", "unbanid", "ragdoll", "endgm", "fakeslot",
        "spawncar", "spawnnpc", "cratestaticview", "alert", "modegas", "addallitems",
        "deathdismountdelay", "seektest", "me",
    ];

    /// <summary>The 2026-08-21 row — 172 names, the six emote/clothing/fists names absent.
    /// Reached by setting <see cref="CapturedCommandList178"/> to false.</summary>
    internal static readonly string[] WorldCommands172 =
    [
        "saveairdropspawn", "savevehicles", "netstats", "destroycrate", "weapondef", "help",
        "sendpacket", "colorkeys", "tpto", "reboot", "disablesave", "BR_Manual", "server",
        "giverewardtoall", "slay", "kick", "projectilespawn", "freezetime", "console",
        "sunaxis", "addallskins", "proxtest", "selectslot", "uiindicator", "rat", "zonetest",
        "banid", "titan", "debug", "dev", "shoetype", "rebootcancel", "additem",
        "deletedecoys", "vanish", "updateplayercount", "spawninfo", "crateability",
        "animstate", "slot", "savespawn", "closegame", "deliverytest", "skins", "ban",
        "recipeTest", "deathstate", "serverlock", "!!h1custom!!", "doorinfo",
        "spectatorpacket", "delivery", "pop", "spawnloot", "interactglow", "whisper",
        "startmatch", "dummyfacing", "planerail", "spawndoor", "z", "proxfake",
        "listprocesses", "unban", "savecharacters", "deathbytes", "serverinfo",
        "spawndestructible", "nearents", "gmp", "hitmarker", "recipeTestManual",
        "listdummycars", "proxlive", "1", "tp", "kit", "speccat", "getnetstats", "findlog",
        "time", "airdrop", "spamied", "setcurrency", "hoodie", "dismounttest", "staticview",
        "unk03", "repdata", "uievent", "listmodules", "addcontaineritem", "spawnkotkcrate",
        "sfog", "mute", "gm", "poutine", "xppopup", "weaponability", "sendself", "decoy",
        "navrecord", "despondummycar", "heal", "doortweak", "givereward", "nextsave",
        "toxicgas", "speedtime", "location", "tphere", "reloaddestructibles", "parachute",
        "move", "players", "globalunmute", "replstate", "setlevel", "globalmute", "killfeed",
        "unmute", "chat", "nv", "nina", "spawnbarrel", "superman", "respawn", "airdropmap",
        "despawnobjects", "removefakeplayers", "ping", "kotkdrop", "spawndummycar", "save",
        "zone", "doorscale", "deepcover", "deathscreen", "gettime", "clientinfo",
        "addcurrency", "neardrop", "normalsize", "d", "r", "solosinfo", "ghosttest",
        "mountskip", "carrytest", "dto", "zonebroadcast", "spawnfakeplayer", "enableSyncTest",
        "setmode", "crateprojectile", "listwindows", "hood", "fakeslot", "cratestaticview",
        "lighting", "unbanid", "ragdoll", "alert", "endgm", "wipetopten", "spawncar",
        "addallitems", "spawnnpc", "modegas", "deathdismountdelay", "me", "seektest",
    ];

    /// <summary>The row the burst is built from. Every reader — <c>ZoneAdmin.WorldCommandNames</c>,
    /// <c>SelfCheck</c>, the console self-test — goes through this one field.</summary>
    internal static readonly string[] WorldCommands =
        CapturedCommandList178 ? WorldCommands178 : WorldCommands172;

    // -----------------------------------------------------------------------------------------
    // Builders
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// GameTimeSync (0x1d) with the reference's values. Same 14-byte shape our writer already
    /// produced — <c>u8 opcode | u64 time | f32 cycle_speed | u8 flag</c> — so this is a value
    /// change, not a layout change, and <see cref="SelfCheck"/> compares it against the reference's bytes.
    /// </summary>
    internal static byte[] GameTimeSync()
    {
        // ROUND 29 (r29-sky-effects), ONE HOOK: the hour is ZoneSky's, because the hour is the
        // sun. the reference's 35,100 s is 09:45 and the user's ruling is a permanent ~2 pm sky; the decompiled
        // reader turns 50,400 into 14:00 and the client's own sky_Z.xml keys the sun off that
        // clock, not off the weather block's sunAxis floats. cycle_speed 0 + flag true (both the reference's
        // values, unchanged) are the hard freeze. ZoneSky.Kotk2017SkyClock=false restores 09:45.
        var w = new PacketWriter(16);
        w.WriteUInt8((byte)ZoneOpcode.GameTimeSync);
        w.WriteUInt64(ZoneSky.GameTimeSeconds);
        w.WriteSingle(ReferenceCycleSpeed);
        w.WriteBool(ReferenceGameTimeFlag);
        return w.ToArray();
    }

    /// <summary>InitializationParameters (0x6f), the reference's bytes. Only reached when
    /// <see cref="ReferenceInitParameters"/> is on.</summary>
    internal static byte[] InitializationParameters() => (byte[])InitParametersBytes.Clone();

    /// <summary>
    /// <c>09 40 00 | u32 len | name</c>, one per command. The sub-id is a u16 LITTLE-ENDIAN
    /// <c>0x0040</c> on the 0x09 CommandBase family (law 2), which is why the wire shows
    /// <c>09 40 00</c> and not <c>09 40</c>.
    /// </summary>
    private static byte[] AddWorldCommand(string name)
    {
        byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(name);
        var w = new PacketWriter(utf8.Length + 8);
        w.WriteUInt8((byte)ZoneOpcode.CommandBase);
        w.WriteUInt8(0x40);
        w.WriteUInt8(0x00);
        w.WriteUInt32((uint)utf8.Length);
        foreach (byte b in utf8)
        {
            w.WriteUInt8(b);
        }

        return w.ToArray();
    }

    /// <summary>
    /// Audio.SetSwitch, <c>dd 02 | u64 characterId | "ShoeType" | "Stealth"</c>. The only packet
    /// in this file with a per-session field, so it is the only one built rather than pasted.
    /// The reference sends it TWICE, identically, in the same flush (28 across the capture,
    /// 2 per world entry) — reproduced, because a duplicate is what the reference server does and this is
    /// an audio bank selection, not a state machine.
    /// </summary>
    private static byte[] SetSwitch(ulong characterId)
    {
        var w = new PacketWriter(48);
        w.WriteUInt8(0xDD);
        w.WriteUInt8(0x02);
        w.WriteUInt64(characterId);
        w.WriteString("ShoeType");
        w.WriteString("Stealth");
        return w.ToArray();
    }

    // -----------------------------------------------------------------------------------------
    // Hooks
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// The <c>default:</c> arm of <c>ZonePacketHandler</c>'s zone switch — the requests this
    /// server used to drop on the floor. Every one of these was on HANDOFF's "asks for and does
    /// not get" list and therefore on the gear-button-freeze suspect list; answering them is the
    /// cheapest possible direct test of that hypothesis.
    ///
    /// <para>
    /// Returns an empty list for anything it does not recognise, which is exactly what
    /// <c>default: return []</c> did before, so this cannot change behaviour for an opcode it
    /// does not name.
    /// </para>
    /// </summary>
    internal static List<byte[]> Handle(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        if (!UseDroppedRequestReplies || inner.Length == 0)
        {
            return [];
        }

        switch (inner[0])
        {
            // MatchHistoryBase. The request is `68 06` (26 B) and the reply `68 07` (194 B); the
            // sub is read as a u8 because the reply's 0x07 pairs with the request's 0x06 and a
            // u16 reading would make the reply's sub 0x0107.
            case 0x68 when inner.Length >= 2 && inner[1] == 0x06:
                Console.WriteLine(
                    $"[zone] {session.Remote}    MatchHistoryRequest -> reply "
                        + $"{MatchHistoryBytes.Length} B (reference verbatim)");
                return [(byte[])MatchHistoryBytes.Clone()];

            // InGamePurchase. u16 LE sub (law 2): 0x0019 AccountInfoRequest -> 0x001a response,
            // 0x0014 CountryCodesRequest -> 0x0015 response. 0x000a WalletInfoRequest and 0x000e
            // StationCashProductsRequest are also sent by the client and the reference does NOT
            // answer either — so neither does this.
            case 0x27 when inner.Length >= 3:
            {
                ushort sub = BitConverter.ToUInt16(inner[1..3]);

                switch (sub)
                {
                    case 0x0019:
                        Console.WriteLine(
                            $"[zone] {session.Remote}    InGamePurchase.AccountInfoRequest -> "
                                + $"AccountInfoResponse {AccountInfoBytes.Length} B");
                        return [(byte[])AccountInfoBytes.Clone()];

                    case 0x0014:
                        Console.WriteLine(
                            $"[zone] {session.Remote}    InGamePurchase.CountryCodesRequest -> "
                                + $"CountryCodesResponse {CountryCodesBytes.Length} B");
                        return [(byte[])CountryCodesBytes.Clone()];

                    default:
                        Log.Debug(
                            $"[zone] {session.Remote}    InGamePurchase sub=0x{sub:x4} — the "
                                + "reference does not answer this one either, ignored");
                        return [];
                }
            }

            // ROUND 33 (r33-console, item 3). Voice — `82 09 00` c2s, answered 41 ms later with
            // `82 0b | u64 self | "hello" | "hello"`. This was the ONE unanswered request in the
            // console analyst's whole scope: we had no 0x82 case anywhere, so it fell through to
            // LogUnhandledOnce. It lands here rather than in ZonePacketHandler's switch because
            // this method already IS that switch's default arm, keyed on inner[0].
            // See ZoneConsoleParity (switch VoiceReply).
            case ZoneConsoleParity.VoiceOpcode:
                return ZoneConsoleParity.OnVoice(session, inner);

            // GetContinentBattleInfo / GetRewardBuffInfo are ONE BYTE each. The reference defers
            // both into the ClientIsReady flush (asked at t 10.615, answered at t 16.675), so
            // before the client is ready these are recorded and answered by OnClientIsReady;
            // after it, they are answered on the spot.
            case 0x98:
                return session.ClientIsReadyCount >= 1
                    ? [(byte[])ContinentBattleInfoBytes.Clone()]
                    : Deferred(session, "GetContinentBattleInfo");

            case 0xB2:
                return session.ClientIsReadyCount >= 1
                    ? [(byte[])RewardBuffInfoBytes.Clone()]
                    : Deferred(session, "GetRewardBuffInfo");

            default:
                return [];
        }
    }

    private static List<byte[]> Deferred(ZoneSession session, string what)
    {
        Console.WriteLine(
            $"[zone] {session.Remote}    {what} before ClientIsReady — deferred into the ready "
                + "flush, which is where the reference answers it");
        return [];
    }

    /// <summary>
    /// Everything the reference sends in and around the ClientIsReady flush. Appended to
    /// <c>ZoneClientReady.Build</c>, AFTER the existing burst, so nothing already proven moves.
    ///
    /// <para>
    /// FIRST ready only. The reference re-sends all 172 commands on its second gateway because
    /// that is a brand new connection to a brand new process; ours transfers in place, so the
    /// client's command table, POI and audio switch all survive and a second copy would be 2.6 KB
    /// of noise on the link the transfer is already saturating.
    /// </para>
    /// </summary>
    internal static List<byte[]> OnClientIsReady(ZoneSession session)
    {
        if (!Enabled || session.ClientIsReadyCount != 1)
        {
            return [];
        }

        var packets = new List<byte[]>();

        if (UseDroppedRequestReplies)
        {
            // t 16.675, in this order on the reference wire.
            packets.Add((byte[])RewardBuffInfoBytes.Clone());
            packets.Add((byte[])ContinentBattleInfoBytes.Clone());
        }

        if (UseMenuFurniture)
        {
            packets.Add((byte[])PoiChangeBytes.Clone());
        }

        if (UseWorldCommands && !UseEarlyWorldCommandBurst)
        {
            // ROUND-22 DEV-CONSOLE HOOK (one expression + this comment). the reference's names first, in the reference's
            // wire order, then the names THIS server implements — the client only forwards a
            // typed command whose name it has been given, so without the second half half the
            // command registry was un-typeable. Client built-ins (respawn/vehicle) are filtered.
            //
            // ROUND 33: with BurstBetweenDressPackets ON the burst has MOVED to
            // OnClientIsReadyEarly (the reference's placement, between the reply's two 95 01s) and this arm is
            // the OFF row that keeps round 21's tail placement.
            packets.AddRange(WorldCommandBurst());
        }

        if (UseMenuFurniture)
        {
            // Twice, as he does.
            packets.Add(SetSwitch(session.Character.CharacterId));
            packets.Add(SetSwitch(session.Character.CharacterId));
        }

        Console.WriteLine(
            $"[zone] {session.Remote}    [MENU] ready burst: "
                + $"{(UseWorldCommands && !UseEarlyWorldCommandBurst
                    ? ZoneAdmin.WorldCommandNames(WorldCommands).Count : 0)} "
                + "AddWorldCommand, "
                + $"RewardBuffInfo/ContinentBattleInfo/POIChange={UseDroppedRequestReplies}, "
                + $"SetSwitch x2={UseMenuFurniture} ({packets.Count} packets)");

        return packets;
    }

    /// <summary>
    /// The AddWorldCommand packets themselves — one <c>09 40 00 | u32 len | utf8 name</c> per
    /// name, in the order <see cref="ZoneAdmin.WorldCommandNames"/> hands them over.
    /// </summary>
    private static List<byte[]> WorldCommandBurst()
    {
        var packets = new List<byte[]>(200);

        foreach (string name in ZoneAdmin.WorldCommandNames(WorldCommands))
        {
            packets.Add(AddWorldCommand(name));
        }

        return packets;
    }

    /// <summary>
    /// <b>ROUND 33 (r33-console, item 1) — the command burst at the reference's place in the ready reply.</b>
    ///
    /// <para>
    /// Called by <c>ZoneClientReady.BuildPackets</c> straight after the first
    /// <c>SetCharacterEquipment</c>, so the 178→N <c>09 40</c> packets land BETWEEN the reply's
    /// two <c>95 01</c>s exactly as they do on the reference wire
    /// (<c>packets_1118_62892.log:153</c> <c>9501</c> → <c>:155..:345</c> the burst →
    /// <c>9501/87 04/a105/d7</c> → <c>09 c6 04</c> RunSpeed). Empty when
    /// <see cref="BurstBetweenDressPackets"/> is off, in which case
    /// <see cref="OnClientIsReady"/> still sends them at round 21's tail position.
    /// </para>
    /// <para>
    /// FIRST ready only, same rule as <see cref="OnClientIsReady"/>: the reference's second gateway is a new
    /// process and re-sends the whole table, ours transfers in place and the client's command
    /// table survives.
    /// </para>
    /// </summary>
    internal static List<byte[]> OnClientIsReadyEarly(ZoneSession session)
    {
        if (!UseEarlyWorldCommandBurst || session.ClientIsReadyCount != 1)
        {
            return [];
        }

        List<byte[]> packets = WorldCommandBurst();

        Console.WriteLine(
            $"[zone] {session.Remote}    [MENU] {packets.Count} AddWorldCommand sent at the reference's "
                + "placement — after the ready reply's first 95 01, before the second "
                + "(packets_1118_62892.log:153-345). Switch BurstBetweenDressPackets");

        return packets;
    }

    /// <summary>
    /// The loading sting, appended to the world-transfer burst. The reference sends it as the
    /// LAST packet on the menu gateway, right after PlayerWorldTransferReply — so it goes at the
    /// END of ours, which also means it cannot shift a single byte of the transfer burst whose
    /// order this project has already paid for.
    /// </summary>
    internal static List<byte[]> OnWorldTransfer(ZoneSession session)
    {
        if (!UseMenuFurniture)
        {
            return [];
        }

        Console.WriteLine(
            $"[zone] {session.Remote}    [MENU] Audio.PostEvent \"KotK_Loading\" at the transfer");

        return [(byte[])AudioLoadingBytes.Clone()];
    }

    /// <summary>
    /// <b>The GameTimeSync cadence.</b> The reference sends one every ~100 ms (10 Hz) for the
    /// whole session, menu and world alike, 313 of them across the two gateways of session 64205
    /// and all with the same payload.
    ///
    /// <para>
    /// <b>This runs at 4 Hz, not 10.</b> The one wall-clock loop in this process is
    /// <c>SoeServer</c>'s 250 ms resend sweep (<c>Program.cs</c>, <c>OnSweep</c>), and it is the
    /// loop that already holds the lock making all this state single-threaded. A 100 ms
    /// <c>Timer</c> would fire on a threadpool thread outside that lock, which is a real hazard
    /// for a gain that is hard to argue: <c>cycle_speed</c> is 0.0f, so the sky does not move
    /// between sends and the cadence is a heartbeat, not an animation. Raising it to 10 Hz means
    /// giving the transport a faster sweep, which is the scale agent's file, not this one.
    /// </para>
    ///
    /// <para>
    /// It does NOT stop at the world transfer: the reference's in-world gateway 1119 carries 124
    /// GameTimeSync in a ~12.5 s window, the same rate and the same bytes as the menu.
    /// </para>
    /// </summary>
    internal static void OnSweep()
    {
        if (!UseGameTimeSyncSweep)
        {
            return;
        }

        byte[] sync = GameTimeSync();

        // ROUND 28. ZoneCaptureParity also owns the delayed second `05`, and — when
        // GameTimeSyncTenHz is on — it PACES GameTimeSync at the reference's measured 10 Hz by queueing the
        // two or three sends that fall due inside each 250 ms sweep. When it does that it takes
        // over this loop's job entirely, so the 4 Hz push below is skipped rather than doubled.
        // See ZoneCaptureParity.OnSweep and .GameTimeSyncTenHz.
        if (ZoneCaptureParity.OnSweep(sync))
        {
            return;
        }

        foreach (ZoneSession session in (ZoneSession[])[.. PlayerRegistry.Sessions])
        {
            // Law 6: nothing before the client says its pc-data is ready. GameTimeSync is not in
            // the silently-discarded families, but there is no reason to spend a packet on a
            // client that is still parsing 1.18 MB of reference data.
            if (session.ClientIsReadyCount < 1)
            {
                continue;
            }

            ZonePacketHandler.PushTo(session, [(byte[])sync.Clone()]);
        }
    }

    /// <summary>
    /// <b>The free click-test oracle</b> (menu_gap_list.md §2.3). <c>9b 05</c> WallOfData UIEvent
    /// is c2s-only telemetry in which the client narrates its own window state machine, so a
    /// one-line-per-window log turns every click test into a transcript. Expected on a normal
    /// menu load:
    ///
    /// <code>
    ///   [UI] LoadingScreenWindow open
    ///   [UI] MainMenuRefactor open
    ///   [UI] BackgroundWindow open
    ///   [UI] PlayerInfoWindow open
    ///   [UI] ServerQueueNotificationWindow open
    ///   [UI] ButtonLegendWindow open
    ///   [UI] TrialsTopTenWindow open
    /// </code>
    ///
    /// <para>
    /// Called from <c>ZonePacketHandler.HandleWallOfData</c>, which already parses the three
    /// strings and logs the wordy <c>[UIEVENT]</c> form. This adds the greppable one.
    /// </para>
    /// </summary>
    internal static void LogUiEvent(string uiObject, string uiFunction)
    {
        if (!UseUiEventLog)
        {
            return;
        }

        if (uiFunction is not ("open" or "close"))
        {
            return;
        }

        Console.WriteLine($"[UI] {uiObject} {uiFunction}");
    }

    // -----------------------------------------------------------------------------------------
    // Boot self-check
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// Prints, at boot, the fingerprints a click-test log can be checked against — and rebuilds
    /// the two packets in this wave that are BUILT rather than pasted (GameTimeSync and
    /// SetSwitch) against the reference's own bytes, so a layout regression is caught here rather
    /// than by a client that answers a bad packet with silence (law 10).
    /// </summary>
    public static void SelfCheck()
    {
        Console.WriteLine(
            $"[MENU] Wave A: {(UseWorldCommands ? WorldCommands.Length : 0)} "
                + $"AddWorldCommand, dropped-request replies={UseDroppedRequestReplies}, "
                + $"furniture={UseMenuFurniture}, UI log={UseUiEventLog}");

        // GameTimeSync, against the reference's 14 bytes. ROUND 29: with ZoneSky.Kotk2017SkyClock on this is
        // DELIBERATELY not the reference's — the reference's u64 is 35,100 s (09:45) and the user's ruling is a permanent
        // ~2 pm sky, so ours is 50,400 s (14:00). Everything else in the packet is still the reference's
        // (cycle_speed 0, flag 1), and the shape is still 14 bytes. Say so rather than let the
        // diff read as a regression.
        byte[] sync = GameTimeSync();
        byte[] referenceSync = Convert.FromHexString("1d1c890000000000000000000001");

        if (ZoneSky.GameTimeSeconds != ReferenceGameTime)
        {
            Console.WriteLine(
                $"[MENU] GameTimeSync 0x1d: {sync.Length} B, SANCTIONED delta vs the reference's {referenceSync.Length} B "
                    + $"— u64 time {ZoneMenuReplies.ReferenceGameTime} (09:45, the reference's) -> "
                    + $"{ZoneSky.GameTimeSeconds} (14:00, the user's fixed-sky ruling); cycle_speed "
                    + "and the freeze flag are still the reference's. ZoneSky.Kotk2017SkyClock=false restores "
                    + "the reference's bytes exactly.");
        }
        else
        {
            Report("GameTimeSync 0x1d", sync, referenceSync);
        }

        // SetSwitch, rebuilt with the reference's character id.
        Report("Audio.SetSwitch 0xdd02", SetSwitch(ReferenceCharacterId), ReferenceSetSwitchBytes);

        // The command blob, as one fingerprint. A click-test log that shows this md5 proves the
        // binary carries the reference implementation's exact list in the order it was captured in.
        //
        // ROUND 33: two rows, two oracles. Both were produced by concatenating the reference's OWN
        // `09 40 00 | u32 len | name` packets straight out of the decoded capture — the 178 row
        // from `out\ingest-admin-20260822-part1\ops\cCommandPacketIdAddWorldCommand.txt`
        // (session 1118:62892, 178 packets, 2,753 B), the 172 row from the 2026-08-21 capture.
        // The rebuilt blob below is byte-identical to the reference's, which is a stronger statement than a
        // name-set comparison: it also proves our length prefix, encoding and packet framing.
        //
        // the reference's SECOND gateway session sends the same 178 names in a different permutation, so its
        // blob md5 is fda1408f77fad6bb1740a903b8dcc538 — a different number for identical
        // content. That is the evidence that the reference order is hash-table iteration, not a spec, and
        // why round 21's "the reference wire order leads the burst" assertion was retired this round.
        (int oracleBytes, string oracleMd5) = CapturedCommandList178
            ? (2753, "8eafdd4274b627cbc1802e0d2ce89a31")
            : (2670, "bdc9a8c4f4ce8918ba9ff4a7f86ef7fd");

        var blob = new List<byte>();
        foreach (string name in WorldCommands)
        {
            blob.AddRange(AddWorldCommand(name));
        }

        string blobMd5 = Md5(blob.ToArray());

        Console.WriteLine(
            $"[MENU] AddWorldCommand x{WorldCommands.Length}: {blob.Count} B md5={blobMd5} "
                + $"(the reference's {(CapturedCommandList178 ? "2026-08-22 admin" : "2026-08-21")} capture: "
                + $"{oracleBytes} B md5={oracleMd5})"
                + (blob.Count == oracleBytes && blobMd5 == oracleMd5
                    ? " — MATCH"
                    : " — ⚠️ MISMATCH"));

        Console.WriteLine(
            $"[MENU] frozen rows: sky=\"{CloudFile}\" (reference \"{ReferenceCloudFile}\", "
                + $"switch={UseReferenceSky}), name_id switch={UseReferenceNameId}, "
                + $"InitializationParameters switch={UseReferenceInitParameters}");

        Console.WriteLine(
            $"[MENU] GameTimeSync {ZoneSky.GameTimeSeconds}s "
                + $"({ZoneSky.GameTimeSeconds / 3600:00}:{ZoneSky.GameTimeSeconds % 3600 / 60:00}"
                + (ZoneSky.Kotk2017SkyClock ? ", ZoneSky 2 pm" : $", the reference's {ReferenceGameTime}s")
                + $") cycle_speed={ReferenceCycleSpeed:0.0} "
                + $"flag={ReferenceGameTimeFlag}, cadence on the [PARITY] line below "
                + $"(round 33: reference implementation capture = every 5 s, flag 01) switch={UseGameTimeSyncSweep}");

        // The camera half lives in ZoneStaticView, but its fingerprints belong on the same
        // [MENU] line so one grep proves the whole wave.
        ZoneStaticView.ReferenceCameraSelfCheck();

        // ROUND 28: the census/order/cadence deltas this file's wave did not cover.
        ZoneCaptureParity.SelfCheck();
    }

    private static void Report(string what, byte[] built, byte[] reference)
    {
        bool match = built.AsSpan().SequenceEqual(reference);

        Console.WriteLine(
            match
                ? $"[MENU] {what}: {built.Length} B, byte-identical to the reference's own wire "
                    + $"bytes (md5={Md5(built)})"
                : $"[MENU] ⚠️ {what}: {built.Length} B vs reference {reference.Length} B — "
                    + $"ours {Convert.ToHexString(built).ToLowerInvariant()} / the reference's "
                    + $"{Convert.ToHexString(reference).ToLowerInvariant()}");
    }

    internal static string Md5(byte[] bytes) =>
        Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();
}
