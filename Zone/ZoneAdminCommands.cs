using System.Globalization;
using LoginServer.Login;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// <b>ROUND 25 (r25-console-oracle) — the reference server's console, ported.</b>
///
/// <para>
/// The user played the click-proven TS reference locally on 2026-08-21 with every packet logged
/// (<c>out\refsessions\20260821-193623\packets.log</c>) and reported that "it also had some extra
/// commands in the console". This file is the answer to exactly which, and what they do.
/// </para>
///
/// <para>
/// <b>THE ORACLE, decoded.</b> That session's login burst carries <b>124</b>
/// <c>Command.AddWorldCommand</c> packets (<c>09 40 00 | u32 len | name</c>) — one <c>help</c>
/// first, then every command in the reference's registry except the three the 2017 client refuses
/// (<c>vehicle</c>, <c>respawn</c>) plus its own client-side marker (<c>!!h1custom!!</c>), exactly
/// as <c>ZoneServer2016\zonepackethandlers.ts:701-726</c> writes it. The user then typed one
/// command and the server answered on <c>Chat.ChatText</c>:
/// </para>
/// <code>
///   c2s 19:40:39  09 42 00 | 69 db 1b d5 | 00 00 00 00      = flhash("HELP"), no arguments
///   s2c 19:40:39  "Commands (page 1/3, 126 total — /help &lt;page&gt;"
///                 "/!!h1custom!!  /addBuilding  /addallitems  /addcontaineritem  /additem …"
///                 … 6 lines of 8 names …
/// </code>
/// <para>
/// So the reference's registry is <b>126</b> commands (125 in <c>commands.ts</c> + one registered
/// at runtime by a plugin, <c>testPlugin</c>), it paginates <c>/help</c> 8 names per line and 6
/// lines per page, and the whole reply channel is <c>Chat.ChatText</c> — which this server already
/// reproduces byte-for-byte (<see cref="ZoneAdmin.ChatText"/>).
/// </para>
///
/// <para>
/// <b>What was actually missing.</b> Round 22/23 shipped the reference implementation's 172 names plus this
/// server's own 28. Cross-referenced against the reference's 124: <b>49 of the reference's names
/// were never pushed to this client at all</b> — and a name the client has not been told about is
/// not merely unimplemented, it is <i>un-typeable</i>: the client collapses it to
/// <c>flhash("HELP")</c> with empty arguments and the server never learns what was typed
/// (`findings.md:6681`). Another 64 were pushed but answered "not implemented". This file closes
/// both halves: every one of the reference's 124 names is now registered AND answered, most of
/// them with real behaviour running on this server's own mechanics, the rest with a sentence
/// saying which subsystem it needs and why this build has not got it.
/// </para>
///
/// <para>
/// <b>Scope discipline.</b> Nothing here re-implements a mechanic. Every command is a thin
/// driver over an existing public API — <see cref="ZoneInventory.TryGrant"/>,
/// <see cref="ZoneWorldObjects.ResetLoot"/>, <see cref="ZoneVehicleRegistry.Spawn"/>,
/// <see cref="ZoneCombat.KillFromWorld"/>, <see cref="AccountStore.Save"/> — so a command that
/// works proves the mechanic works, and a command that misbehaves is the mechanic misbehaving.
/// The three packets this file builds that no other file builds (<c>Character.UpdateScale</c>,
/// <c>Character.ReplaceBaseModel</c>, <c>Animation.Play</c>) are all in the client's own
/// registration table — <c>out\registrations.md:805</c>, <c>:829</c>, <c>:1631</c>.
/// </para>
/// </summary>
internal static class ZoneAdminCommands
{
    // -----------------------------------------------------------------------------------------
    // Switches. One const each; flipping the const flips everything.
    // -----------------------------------------------------------------------------------------

    /// <summary><b>Master revert for this whole round.</b> False = round 23 exactly: the reference's
    /// 49 extra names are not registered, not pushed, and typing one is silence again.</summary>
    internal const bool Enabled = true;

    /// <summary>
    /// Push the reference's own 124 <c>AddWorldCommand</c> names on top of the reference implementation's 172.
    /// False keeps the round-23 burst (186 names) and leaves the reference's extras un-typeable.
    /// </summary>
    internal const bool RegisterReferenceNames = true;

    /// <summary>
    /// <c>/reboot</c> actually stopping the process. <b>Default false</b> — an admin typing four
    /// characters into a console must not be able to take the user's server down by accident, and
    /// this project stops servers by PID. With it off, <c>/reboot</c> still broadcasts the whole
    /// countdown so the flow can be tested, and says plainly that the shutdown was refused.
    /// </summary>
    internal const bool AllowRemoteShutdown = false;

    /// <summary>Whether <c>/vanish</c>, <c>/superman</c> and <c>/deepcover</c> may actually hide a
    /// character from other players. Needs the one declared hook in
    /// <see cref="ZoneVisibility.OnPositionUpdate"/>.</summary>
    internal const bool AllowVanish = true;

    /// <summary>
    /// <b>ROUND 27 — the user's own words: "Console page was better before; this has too many
    /// commands and some aren't needed because they are for the Just Survive version of the
    /// game."</b>
    ///
    /// <para>
    /// Round 25 ported the reference server's registry command for command. That registry is
    /// <i>h1emu's</i>, and h1emu serves BOTH H1Z1 rulesets — so it carries base building
    /// (<c>/addBuilding</c>, <c>/deletebase</c>, <c>/listbases</c>), zombies and NPCs
    /// (<c>/spawnnpc</c>, <c>/spamzombies</c>, <c>/respawnnpcs</c>), IEDs, the construction
    /// remover, crafting recipes and a survival weather/time-of-day toolbox. None of that exists
    /// in King of the Kill, so on this server every one of those names answered
    /// "…is not implemented on this server", and 42 of them were padding the <c>/help</c> page
    /// the player reads.
    /// </para>
    /// <para>
    /// <b>False (the default) removes them from the registry, from the AddWorldCommand burst and
    /// from <c>/help</c> — but not from this file.</b> Every body below is still compiled and
    /// still self-tested (<c>--selftest-console</c> drives <see cref="Weather"/> and
    /// <see cref="NotImplemented"/> directly, precisely so "kept in code" is a fact and not a
    /// promise). Flip this to true and round 25 comes back intact, name for name.
    /// </para>
    /// </summary>
    internal const bool RegisterJustSurviveCommands = false;

    /// <summary>
    /// <b>ROUND 27 — the second half of "too many commands".</b> The <c>AddWorldCommand</c> burst
    /// is what fills the client's <c>/</c> autocomplete, and round 25's was 234 names of which
    /// only ~100 did anything: the reference implementation's 172 include ~90 of the reference server's internal test names
    /// (<c>carrytest</c>, <c>dummyfacing</c>, <c>proxfake</c>, <c>navrecord</c>, <c>nina</c>,
    /// <c>z</c>, <c>1</c>, <c>unk03</c> …) which this server has never implemented and which
    /// answer "that command is not implemented on this server".
    ///
    /// <para>
    /// True (the default) makes the burst <b>exactly</b> the curated registry: every name the
    /// client is told about dispatches to a real handler. the reference wire ORDER still leads the burst —
    /// the names of the reference's that this server answers are pushed first, in the reference order — so round 21's
    /// hard-won ordering survives at the head. False restores round 25's "push the reference's 172 whether we
    /// answer them or not".
    /// </para>
    /// </summary>
    internal const bool CuratedKotkSet = true;

    /// <summary>
    /// <b>ROUND 29 — default ON.</b> The six survival weather commands (<c>/weather</c>,
    /// <c>/desiredweather</c>, <c>/weathervalue</c>, <c>/randomweather</c>, <c>/dynamicweather</c>,
    /// <c>/savecurrentweather</c>) stay out of the registry, out of the AddWorldCommand burst and
    /// out of <c>/help</c> — <b>independently of <see cref="RegisterJustSurviveCommands"/></b>.
    ///
    /// <para>
    /// Round 27 already removed them, but only as a side effect of the Just Survive prune: flipping
    /// that one switch for an unrelated bisect handed a KOTK player a live sky editor again. The
    /// user's 2026-08-22 ruling is that King of the Kill has no weather system at all, so the sky is
    /// set once at login (<see cref="ZoneSky"/>) and the console must not be able to rewrite it.
    /// These six are also the ONLY code in the console that can move the frozen weather block.
    /// </para>
    ///
    /// <para>
    /// Same mechanism as round 27's prune and the same promise: nothing is deleted. Every body
    /// (<see cref="Weather"/>, <see cref="WeatherValue"/>, <see cref="RandomWeather"/> …) is still
    /// compiled and still driven directly by <c>--selftest-console</c>, so "kept for bisects" is a
    /// fact. False puts them back under the round-27 rule (registered iff
    /// <see cref="RegisterJustSurviveCommands"/>).
    /// </para>
    /// </summary>
    internal const bool PruneWeatherToys = true;

    private static readonly bool UseCommands = Enabled;
    private static readonly bool UseReferenceNames = Enabled && RegisterReferenceNames;

    /// <summary>Registration gate for the Just Survive bodies. See
    /// <see cref="RegisterJustSurviveCommands"/>.</summary>
    internal static readonly bool UseJustSurvive = Enabled && RegisterJustSurviveCommands;

    /// <summary>Burst gate. See <see cref="CuratedKotkSet"/>.</summary>
    internal static readonly bool UseCuratedSet = Enabled && CuratedKotkSet;
    private static readonly bool UseVanish = Enabled && AllowVanish;
    private static readonly bool UseShutdown = Enabled && AllowRemoteShutdown;

    // -----------------------------------------------------------------------------------------
    // The oracle: the reference's own AddWorldCommand set, in its wire order
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// <b>The 124 names the reference pushed to THIS client on 2026-08-21</b>, in the order the
    /// packets left its socket (its hash-table order — the reference iterates
    /// <c>Object.values(commandHandler.commands)</c>, so the order is V8's insertion order for the
    /// registry, which is <c>commands.ts</c>'s declaration order with <c>help</c> hoisted to the
    /// front and the three skipped names removed).
    ///
    /// <para>
    /// Decoded from <c>out\refsessions\20260821-193623\packets.log</c> by
    /// <c>tools\refserver\decode-ref-session.ps1</c>'s format: every line
    /// <c>op=0940 ref=Command.AddWorldCommand hex=094000&lt;u32 len&gt;&lt;utf8&gt;</c>. 124 packets,
    /// 124 distinct names, asserted in <c>--selftest-console</c>.
    /// </para>
    /// <para>
    /// It is used for two things and nothing else: extending the burst (so the client will forward
    /// these names) and the REFERENCE DIFF the boot self-check prints. the reference implementation's 172 keep the
    /// head of the burst so round 21's wire order survives byte-for-byte.
    /// </para>
    /// </summary>
    internal static readonly string[] ReferenceWorldCommands =
    [
        "help", "getinventory", "savevehicles", "colorkeys", "tpto", "reboot", "disablesave",
        "netstats", "console", "globalrewardtoall", "combatlog", "banid", "testkit",
        "deletedecoys", "group", "titan", "debug", "dev", "testPlugin", "build",
        "rebootcancel", "additem", "expirechallenges", "freezetime", "npcrespawntimer", "rat",
        "weathervalue", "kick", "slay", "giverewardtoall", "vanish", "vehiclerespawntimer",
        "forcerandomairdrop", "weather", "respawnnpcs", "skins", "ban", "listinfo",
        "serverlock", "deletebase", "pop", "whisper", "skinlock", "randomweather", "spawnloot",
        "enablesave", "savecurrentweather", "emotelist", "spawninfo", "skinunlock", "npcs",
        "spamzombies", "globalalert", "dynamicweather", "tp", "kit", "getnetstats", "findlog",
        "time", "changemodel", "spamied", "serverinfo", "savecharacters", "unban",
        "listprocesses", "decoy", "respawnloot", "findloot", "reloadconfig", "poutine", "gm",
        "mute", "addcontaineritem", "heal", "givereward", "unclaimbases", "listmodules",
        "nextsave", "respawnvehicles", "tphere", "parachute", "move", "setmaxpacketloss",
        "skin", "globalunmute", "nv", "globalmute", "unmute", "location", "players",
        "speedtime", "listbases", "clientinfo", "sv", "stats", "emote", "suicide", "deepcover",
        "spawn", "save", "desiredweather", "lootrespawntimer", "ping", "normalsize", "d", "r",
        "despawnobjects", "superman", "saveBuildings", "challenge", "listpermissions",
        "vehicleparts", "listwindows", "hood", "despawn", "spawnnpc", "remover", "addallitems",
        "spawncar", "lighting", "unbanid", "addBuilding", "alert", "me",
    ];

    /// <summary>The names of <see cref="ReferenceWorldCommands"/> that this server does not want on
    /// the wire even now. <c>testPlugin</c> is not in the reference's source at all — it is
    /// registered at runtime by a plugin the user's copy had loaded — so there is nothing to
    /// implement and shipping the name would be a tile that lies.</summary>
    private static readonly string[] ReferenceNamesNotShipped = ["testPlugin"];

    /// <summary>The burst tail: every reference name this server does not already push. Empty when
    /// <see cref="RegisterReferenceNames"/> is off.</summary>
    internal static IEnumerable<string> ExtraWorldCommandNames()
    {
        if (!UseReferenceNames)
        {
            yield break;
        }

        foreach (string name in ReferenceWorldCommands)
        {
            if (ReferenceNamesNotShipped.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            // ROUND 27: the reference's registry is h1emu's, and h1emu serves Just Survive too.
            // Those names never reach the wire while RegisterJustSurviveCommands is off.
            // ROUND 29 folded the six weather toys into the same gate under their own switch.
            if (IsPruned(name))
            {
                continue;
            }

            yield return name;
        }
    }

    // -----------------------------------------------------------------------------------------
    // ROUND 27 — the Just Survive removal table
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// <b>Every command name this server no longer puts in front of a King of the Kill player</b>,
    /// with the group it belongs to and the one sentence that says why it is gone.
    ///
    /// <para>
    /// This is the whole of round 27's pruning, in one readable place. Nothing here is deleted
    /// from the codebase — the bodies are all still in this file, still compiled, still driven by
    /// <c>--selftest-console</c> — they are simply not registered, not pushed to the client and
    /// not listed by <c>/help</c> while <see cref="RegisterJustSurviveCommands"/> is false.
    /// </para>
    /// <para>
    /// Four of the rows (<c>recipeTest</c>, <c>recipeTestManual</c>, <c>!!h1custom!!</c>,
    /// <c>testPlugin</c>) were never implemented here at all; they are listed so that the reason
    /// they are absent from the burst is written down rather than inferred.
    /// </para>
    /// </summary>
    internal static readonly (string Name, string Group, string Why)[] JustSurviveNames =
    [
        // ---- Just Survive base building. KOTK has no player foundations at all. ---------------
        ("addBuilding", "base building", "Just Survive base building — KOTK has no foundations"),
        ("saveBuildings", "base building", "Just Survive base building — nothing to save"),
        ("deletebase", "base building", "Just Survive base building — there are no bases"),
        ("listbases", "base building", "Just Survive base building — there are no bases"),
        ("unclaimbases", "base building", "Just Survive base building — there are no bases"),
        ("build", "base building", "the build kit is Just Survive construction"),
        ("vehicleparts", "base building",
            "vehicle part items are the Just Survive repair system; KOTK vehicles are found whole"),

        // ---- zombies, NPCs, decoys, IEDs. None of them spawn in a battle royale. --------------
        ("spawnnpc", "zombies / NPCs",
            "no NPC system — KOTK has no zombies or animals; a practice TARGET is /target (r39)"),
        ("spamzombies", "zombies / NPCs", "no zombies in KOTK"),
        ("spamied", "zombies / NPCs", "no IEDs — the explosive system is Just Survive's"),
        ("despawn", "zombies / NPCs", "despawns NPCs; use /despawnobjects for world objects"),
        ("npcs", "zombies / NPCs", "no NPC census — this world has no NPCs"),
        ("respawnnpcs", "zombies / NPCs", "no NPC system"),
        ("npcrespawntimer", "zombies / NPCs", "no NPC system, so no NPC respawn timer"),
        ("decoy", "zombies / NPCs", "decoy NPCs are a Just Survive replication trick"),
        ("deletedecoys", "zombies / NPCs", "no decoys to delete"),

        // ---- crafting. KOTK loot is found, never crafted. --------------------------------------
        ("recipeTest", "crafting", "crafting recipes are Just Survive's; KOTK loot is found"),
        ("recipeTestManual", "crafting", "crafting recipes are Just Survive's"),

        // ---- the survival weather / time-of-day toolbox ----------------------------------------
        // NOT in the reference implementation's KOTK 172, which has only /gettime, /freezetime, /speedtime and
        // /sfog — those four stay. The sky-field editor below is a survival-server toy and it is
        // also the one thing in the console that can rewrite the byte-frozen login weather block.
        ("weather", "weather toys", "survival weather control; the KOTK sky is set at login"),
        ("desiredweather", "weather toys", "per-field sky editor — a survival-server tool"),
        ("weathervalue", "weather toys", "per-field sky editor — a survival-server tool"),
        ("randomweather", "weather toys", "random sky presets — a survival-server tool"),
        ("dynamicweather", "weather toys", "the reference's dynamic weather loop; not ported"),
        ("savecurrentweather", "weather toys", "dumps the sky editor's overrides as code"),

        // ---- rewards, challenges, groups, airdrops: Mongo-backed reference features ------------
        ("givereward", "rewards / progression",
            "no reward manager — account items here come from the wardrobe"),
        ("giverewardtoall", "rewards / progression", "no reward manager"),
        ("globalrewardtoall", "rewards / progression",
            "no reward manager, and this server is one world"),
        ("challenge", "rewards / progression", "daily challenges are a Mongo-backed feature"),
        ("expirechallenges", "rewards / progression", "no challenge manager"),
        ("group", "rewards / progression",
            "no group manager — the reference disables /group in battle royale anyway"),
        ("forcerandomairdrop", "rewards / progression", "no airdrop manager on this server"),

        // ---- screen effects: need a ScreenEffect table nothing here implements -----------------
        ("nv", "screen effects", "night vision needs the ScreenEffect table and NV goggles"),
        ("colorkeys", "screen effects", "colour-blind screen effects need the ScreenEffect table"),
        ("hood", "screen effects", "the hoodie toggle is an equipment re-send, not a command here"),

        // ---- skins: the wardrobe owns them on this server ---------------------------------------
        ("skin", "skins", "the wardrobe owns skins here — open it from the menu"),
        ("skinlock", "skins", "no skin-lock manager — every skin here is unlocked"),
        ("skinunlock", "skins", "every skin on this server is already unlocked"),
        ("skins", "skins", "the /kit skins loadout does not exist here"),

        // ---- misc --------------------------------------------------------------------------------
        ("remover", "misc", "the remover tool is a Just Survive construction item"),
        ("setmaxpacketloss", "misc", "there is no such knob on this server"),

        // ---- plugins ------------------------------------------------------------------------------
        ("!!h1custom!!", "plugins", "the reference's own client-side plugin marker"),
        ("testPlugin", "plugins",
            "registered at runtime by a plugin on the reference; in no source file"),
    ];

    private static readonly HashSet<string> JustSurviveSet =
        new(JustSurviveNames.Select(row => row.Name), StringComparer.OrdinalIgnoreCase);

    /// <summary>The group label the six weather toys carry in <see cref="JustSurviveNames"/>.</summary>
    internal const string WeatherToyGroup = "weather toys";

    /// <summary>ROUND 29 — the six survival weather commands, taken straight out of the round-27
    /// table so there is exactly one list of them in the tree.</summary>
    internal static readonly string[] WeatherToyNames =
        [.. JustSurviveNames.Where(row => row.Group == WeatherToyGroup).Select(row => row.Name)];

    private static readonly HashSet<string> WeatherToySet =
        new(WeatherToyNames, StringComparer.OrdinalIgnoreCase);

    /// <summary>Is this a name round 27 keeps off a King of the Kill console?</summary>
    internal static bool IsJustSurvive(string name) => JustSurviveSet.Contains(name);

    /// <summary>Is this one of the six survival weather commands? See
    /// <see cref="PruneWeatherToys"/>.</summary>
    internal static bool IsWeatherToy(string name) => WeatherToySet.Contains(name);

    /// <summary>
    /// The ONE predicate the registry, the AddWorldCommand burst and <c>/help</c> ask before they
    /// put a name in front of a player. Round 27's Just Survive prune plus round 29's independent
    /// weather-toy prune.
    /// </summary>
    internal static bool IsPruned(string name) =>
        (!UseJustSurvive && IsJustSurvive(name))
            || (PruneWeatherToys && IsWeatherToy(name));

    // -----------------------------------------------------------------------------------------
    // Per-session state this file owns
    // -----------------------------------------------------------------------------------------

    /// <summary>Characters hidden by <c>/vanish</c>. Read by the one hook in
    /// <see cref="ZoneVisibility.OnPositionUpdate"/>.</summary>
    private static readonly HashSet<ulong> Hidden = [];

    /// <summary>viewer character id -> the character ids they have muted (<c>/mute</c>).</summary>
    private static readonly Dictionary<ulong, HashSet<ulong>> Muted = [];

    /// <summary>Names muted server-wide by <c>/globalmute</c>, and when the mute lifts
    /// (null = forever).</summary>
    private static readonly Dictionary<string, DateTime?> GlobalMutes =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Names/ids banned by <c>/ban</c> and <c>/banid</c>. Enforced in
    /// <see cref="ZoneAdmin.ResolveOnLogin"/>.</summary>
    private static readonly Dictionary<string, (DateTime? Until, string Reason)> Bans =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Who last whispered whom, for <c>/r</c>.</summary>
    private static readonly Dictionary<ulong, string> LastWhisper = [];

    /// <summary>Sessions that turned <c>/debug</c> on.</summary>
    private static readonly HashSet<ulong> DebugSessions = [];

    private static bool _serverLocked;
    private static bool _worldSavesEnabled = true;
    private static DateTime? _rebootAt;
    private static string _rebootMessage = string.Empty;

    /// <summary>In-game clock, seconds. Starts at the value the login burst freezes
    /// (<see cref="ZoneMenuReplies.ReferenceGameTime"/>) so <c>/time</c> reports the truth before
    /// anybody moves it.</summary>
    private static ulong _gameTimeSeconds = ZoneSky.GameTimeSeconds;

    private static float _cycleSpeed = ZoneMenuReplies.ReferenceCycleSpeed;

    /// <summary>Weather-block field overrides applied by <c>/weather</c>, <c>/desiredweather</c>
    /// and <c>/weathervalue</c>. Empty = the frozen login block, byte-for-byte.</summary>
    private static readonly Dictionary<string, float> WeatherOverrides =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True while <c>/vanish</c> hides this character.</summary>
    internal static bool IsHidden(ZoneSession session) =>
        UseVanish && Hidden.Count > 0 && Hidden.Contains(session.Character.CharacterId);

    /// <summary>Whether this session turned <c>/debug</c> on. Read by <c>/combatlog</c>.</summary>
    internal static bool IsDebug(ZoneSession session) =>
        DebugSessions.Contains(session.Character.CharacterId);

    /// <summary>True when <c>/serverlock</c> is on. Enforced at login.</summary>
    internal static bool ServerLocked => UseCommands && _serverLocked;

    /// <summary>The ban reason for a session, or null. Enforced in
    /// <see cref="ZoneAdmin.ResolveOnLogin"/>.</summary>
    internal static string? BanReasonFor(ZoneSession session)
    {
        if (!UseCommands || Bans.Count == 0)
        {
            return null;
        }

        foreach (string key in new[]
                 {
                     session.Character.Name,
                     session.Character.CharacterId.ToString(CultureInfo.InvariantCulture),
                     $"0x{session.Character.CharacterId:x16}",
                 })
        {
            if (string.IsNullOrEmpty(key) || !Bans.TryGetValue(key, out (DateTime? Until, string Reason) ban))
            {
                continue;
            }

            if (ban.Until is { } until && until <= DateTime.UtcNow)
            {
                Bans.Remove(key);
                continue;
            }

            return ban.Until is { } end
                ? $"{ban.Reason} (until {end:u})"
                : ban.Reason;
        }

        return null;
    }

    /// <summary>Reset for the self-test, so a run cannot leak state into the next assertion.</summary>
    internal static void ResetForTest()
    {
        Hidden.Clear();
        Muted.Clear();
        GlobalMutes.Clear();
        Bans.Clear();
        LastWhisper.Clear();
        DebugSessions.Clear();
        WeatherOverrides.Clear();
        _serverLocked = false;
        _worldSavesEnabled = true;
        _rebootAt = null;
        _gameTimeSeconds = ZoneSky.GameTimeSeconds;
        _cycleSpeed = ZoneMenuReplies.ReferenceCycleSpeed;
    }

    // =============================================================================================
    // Packets this file builds. All three are in the client's own registration table.
    // =============================================================================================

    /// <summary>
    /// <c>Character.UpdateScale</c> — <c>0f 05 | u64 characterId | floatvector4 scale</c>.
    /// Registration: <c>out\registrations.md:805</c> (<c>0x0f | 0x0005 |
    /// cCharacterPacketIdUpdateScale</c>); fields from
    /// <c>ClientProtocol_1087\character.ts:113-124</c>.
    ///
    /// <para>
    /// <b>Two header bytes, not three.</b> The Character family carries a <c>u8</c> sub — settled
    /// in <see cref="ZoneInteraction"/> from the client's own dispatcher, and the reason
    /// <c>Character.RemovePlayer</c> silently did nothing for months before round 23.
    /// </para>
    /// </summary>
    internal static byte[] UpdateScale(ulong characterId, float x, float y, float z)
    {
        var w = new PacketWriter(32);
        w.WriteUInt8(0x0f);
        w.WriteUInt8(0x05);
        w.WriteUInt64(characterId);
        w.WriteVector4(x, y, z, 1f);
        return w.ToArray();
    }

    /// <summary>
    /// <c>Character.ReplaceBaseModel</c> — <c>0f 1d | u64 characterId | u32 modelId |
    /// u32 effectId</c>. Registration: <c>out\registrations.md:829</c>; fields from
    /// <c>character.ts:565-578</c>.
    /// </summary>
    internal static byte[] ReplaceBaseModel(ulong characterId, uint modelId)
    {
        var w = new PacketWriter(24);
        w.WriteUInt8(0x0f);
        w.WriteUInt8(0x1d);
        w.WriteUInt64(characterId);
        w.WriteUInt32(modelId);
        w.WriteUInt32(0);   // effectId — the reference sends none for /changemodel
        return w.ToArray();
    }

    /// <summary>
    /// <c>Animation.Play</c> — <c>f8 02 | u64 characterId | u32 animationId</c>. The reference
    /// drives every emote through this one packet (<c>commands.ts</c> <c>/emote</c>); the base is
    /// registered by the client as <c>0xf8 cPacketIdAnimationBase</c>
    /// (<c>out\registrations.md:1631</c>) and the id/field list is
    /// <c>ClientProtocol_1087\base.ts:3570-3579</c>.
    ///
    /// <para>
    /// ⚠️ <b>UNPROVEN on 1087.</b> No capture in this project contains an <c>0xf8</c> in either
    /// direction, and no click has watched this client react to one. The registration row and the
    /// reference packer agree on the shape, which is the same standard of evidence the
    /// <c>0xc5</c> kick packet ships under.
    /// </para>
    /// </summary>
    internal static byte[] AnimationPlay(ulong characterId, uint animationId)
    {
        var w = new PacketWriter(24);
        w.WriteUInt8(0xf8);
        w.WriteUInt8(0x02);
        w.WriteUInt64(characterId);
        w.WriteUInt32(animationId);
        return w.ToArray();
    }

    /// <summary>
    /// <c>GameTimeSync</c> (<c>0x1d</c>) with a chosen clock — <c>u8 | u64 time | f32 cycleSpeed |
    /// u8 flag</c>, the same three fields <see cref="ZoneMenuReplies.GameTimeSync"/> writes.
    ///
    /// <para>
    /// <b>The login burst is untouched.</b> That builder still writes the frozen reference values;
    /// this one exists so <c>/time</c>, <c>/speedtime</c> and <c>/freezetime</c> can send a FRESH
    /// sync afterwards. <c>--selftest-console</c> asserts that with no overrides the two produce
    /// identical bytes, so this copy cannot drift from the one parity depends on.
    /// </para>
    /// </summary>
    internal static byte[] GameTimeSync(ulong seconds, float cycleSpeed)
    {
        var w = new PacketWriter(16);
        w.WriteUInt8(0x1d);
        w.WriteUInt64(seconds);
        w.WriteSingle(cycleSpeed);
        w.WriteBool(ZoneMenuReplies.ReferenceGameTimeFlag);
        return w.ToArray();
    }

    /// <summary>
    /// <c>UpdateWeatherData</c> (<c>0xcb</c>) with this file's overrides applied on top of the
    /// login block.
    ///
    /// <para>
    /// The field list is <see cref="ZoneOnLogin.WriteWeather"/>'s, value for value, and
    /// <c>--selftest-console</c> asserts that with <see cref="WeatherOverrides"/> empty this
    /// method's output is byte-identical to <see cref="ZoneOnLogin.UpdateWeatherData"/>. That
    /// assertion is the whole reason it is safe to have a second copy: the moment somebody edits
    /// the frozen block and not this one, the console self-test fails.
    /// </para>
    /// </summary>
    internal static byte[] WeatherPacket()
    {
        var w = new PacketWriter(160);
        w.WriteUInt8((byte)ZoneOpcode.UpdateWeatherData);

        // ROUND 29: the field list and both rows (capture / fixed KOTK sky) live in ZoneSky, so
        // this copy can no longer drift from the login block by transcription — only by an
        // override the console itself set, which is exactly what it is for.
        ZoneSky.Write(
            w,
            (name, shipped) =>
                WeatherOverrides.TryGetValue(name, out float value) ? value : shipped);

        return w.ToArray();
    }

    /// <summary>Every weather field name <c>/weathervalue</c> and <c>/desiredweather</c> accept —
    /// the reference's own list (<c>commands.ts</c> <c>weathervalue</c>).</summary>
    private static readonly string[] WeatherFields =
    [
        "overcast", "fogDensity", "fogFloor", "fogGradient", "globalPrecipitation", "temperature",
        "skyClarity", "cloudWeight0", "cloudWeight1", "cloudWeight2", "cloudWeight3",
        "transitionTime", "sunAxisX", "sunAxisY", "sunAxisZ", "windDirectionX", "windDirectionY",
        "windDirectionZ", "wind", "rainMinStrength", "rainRampupTimeSeconds", "stratusCloudTiling",
        "stratusCloudScrollU", "stratusCloudScrollV", "stratusCloudHeight", "cumulusCloudTiling",
        "cumulusCloudScrollU", "cumulusCloudScrollV", "cumulusCloudHeight", "cloudAnimationSpeed",
        "cloudSilverLiningThickness", "cloudSilverLiningBrightness", "cloudShadows",
    ];

    // =============================================================================================
    // Helpers
    // =============================================================================================

    /// <summary>Sends a set of packets to everybody except <paramref name="except"/>.</summary>
    private static void Broadcast(List<byte[]> packets, ZoneSession? except = null)
    {
        foreach (ZoneSession other in new List<ZoneSession>(PlayerRegistry.Sessions))
        {
            if (ReferenceEquals(other, except))
            {
                continue;
            }

            ZonePacketHandler.PushTo(other, packets);
        }
    }

    /// <summary>Sends one packet to every session that has <paramref name="subject"/> spawned, and
    /// returns the copy that belongs to the subject's own reply list.</summary>
    private static List<byte[]> ToWatchers(ZoneSession subject, byte[] packet)
    {
        ulong id = subject.Character.CharacterId;

        foreach (ZoneSession other in new List<ZoneSession>(PlayerRegistry.Sessions))
        {
            if (ReferenceEquals(other, subject) || !other.SpawnedPlayers.Contains(id))
            {
                continue;
            }

            ZonePacketHandler.PushTo(other, [packet]);
        }

        return [packet];
    }

    private static float Number(string text, float fallback) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value)
            ? value
            : fallback;

    /// <summary>The item ids in a KOTK loot category, read from <c>Data\kotk\kotk2017-loot.json</c>
    /// through the definition table so no id is hardcoded here.</summary>
    private static List<uint> CategoryItems(string category)
    {
        var found = new List<uint>();

        foreach (uint id in ZoneItemDefinitions.DefinitionIds())
        {
            if (string.Equals(Data.Kotk2017Loot.Category(id), category, StringComparison.Ordinal))
            {
                found.Add(id);
            }
        }

        return found;
    }

    // =============================================================================================
    // DEFAULT-level commands
    // =============================================================================================

    /// <summary><c>/console</c> (DEFAULT). The reference's body is <c>/* handled clientside */</c>
    /// — the packet only ever arrives because the console is already open, so the honest answer is
    /// to confirm the round trip and say where the opener lives.</summary>
    internal static List<byte[]> Console_(ZoneSession session, string[] args)
    {
        _ = args;
        return ZoneAdmin.Say(
            $"console OK — your typing reached the server ({session.PermissionLevel}). "
                + "The overlay itself is opened client-side by the F8 patch watcher.");
    }

    /// <summary><c>/me</c> (DEFAULT) — the reference prints <c>ZoneClientId</c>. Ours prints the
    /// three ids that identify a session in this server's own logs, which is what you actually
    /// need when reading a click-test log next to a packet dump.</summary>
    internal static List<byte[]> Me(ZoneSession session, string[] args)
    {
        _ = args;
        return ZoneAdmin.Say(
            $"{session.Character.Name} — character 0x{session.Character.CharacterId:x16}, "
                + $"transient {session.TransientId}, soe session {session.Soe.SessionId}, "
                + $"{session.Remote}, {session.PermissionLevel}");
    }

    /// <summary><c>/suicide</c> (DEFAULT) — the reference's forwardable alias for <c>/respawn</c>,
    /// which the 2017 client refuses to register. Kills through the real death path, so the
    /// ragdoll, the kill feed and the REMAIN counter all happen.</summary>
    internal static List<byte[]> Suicide(ZoneSession session, string[] args)
    {
        _ = args;

        if (session.Match.Dead)
        {
            return ZoneAdmin.Say("you are already dead");
        }

        System.Console.WriteLine($"[ADMIN] {session.Remote} /suicide");
        ZoneCombat.KillFromWorld(session, null, "/suicide");
        return ZoneAdmin.Say("goodbye");
    }

    /// <summary><c>/clientinfo</c> (DEFAULT) — the reference prints the spawned-entity count. Ours
    /// prints the same, split by the three sets this server keeps.</summary>
    internal static List<byte[]> ClientInfo(ZoneSession session, string[] args)
    {
        _ = args;
        return ZoneAdmin.Say(
            $"spawned entities {session.SpawnedEntities.Count}, players {session.SpawnedPlayers.Count}, "
                + $"proximate items {session.ProximateItems.Count}, carried {session.Inventory.Count}, "
                + $"loadout {session.Loadout.Count}, worldReleased={session.WorldReleased}");
    }

    /// <summary><c>/serverinfo</c> (DEFAULT) — uptime and what is in the world. The reference's
    /// counters are clients/npcs/items/vehicles/destroyables; this server's equivalents are the
    /// player registry, the world object table and the vehicle registry.</summary>
    internal static List<byte[]> ServerInfo(ZoneSession session, string[] args)
    {
        _ = args;

        TimeSpan up = TimeSpan.FromMilliseconds(ZoneHeartbeat.ServerClockMs);
        var lines = new List<string>
        {
            $"H1Z1.Server (C#) — up {up:d\\.hh\\:mm\\:ss}, match {SharedMatch.Phase}",
            $"players {PlayerRegistry.Count} | loot {ZoneWorldObjects.LootSnapshot().Count} | "
                + $"vehicles {ZoneVehicleRegistry.All().Count} placed + world "
                + $"{ZoneWorldObjects.VehicleSnapshot().Count}",
            $"commands executed {ZoneAdmin.Executed}, refused {ZoneAdmin.Refused}; "
                + $"world saves {(_worldSavesEnabled ? "enabled" : "DISABLED")}; "
                + $"server {(_serverLocked ? "LOCKED" : "open")}",
        };

        if (args.Length > 0 && args[0] == "mem")
        {
            lines.Add(
                $"process memory {Environment.WorkingSet / 1024 / 1024} MB, "
                    + $"GC {GC.GetTotalMemory(false) / 1024 / 1024} MB");
        }

        return ZoneAdmin.Say(lines[0], lines.Skip(1));
    }

    /// <summary><c>/spawninfo</c> (DEFAULT) — where you came into the world. The reference prints
    /// <c>character.spawnLocation</c>; this server's equivalent is the drop rail.</summary>
    internal static List<byte[]> SpawnInfo(ZoneSession session, string[] args)
    {
        _ = args;

        (float x, float y, float z) = ZoneDropPoint.StandAtDropPoint();

        return ZoneAdmin.Say(
            $"drop point ({x:0.#}, {y:0.#}, {z:0.#}); you are at "
                + $"({session.PlayerX:0.#}, {session.PlayerY:0.#}, {session.PlayerZ:0.#}); "
                + $"{session.WorldSamples} world sample(s) since release");
    }

    /// <summary><c>/netstats</c> (DEFAULT). The reference asks its SOE gateway for per-client
    /// statistics; this server's SOE layer keeps no RTT or loss counters, so this reports the
    /// numbers it DOES have rather than inventing the ones it does not.</summary>
    internal static List<byte[]> NetStats(ZoneSession session, string[] args)
    {
        _ = args;
        return NetStatsFor(session, session);
    }

    private static List<byte[]> NetStatsFor(ZoneSession asker, ZoneSession about)
    {
        TimeSpan age = DateTimeOffset.UtcNow - about.Soe.CreatedAt;
        long silent = Environment.TickCount64 - about.Soe.LastInboundAt;

        var lines = new List<string>
        {
            $"session {about.Soe.SessionId} ({about.Soe.ProtocolName}"
                + $"{(about.Soe.UseEncryption ? ", RC4" : string.Empty)}) from {about.Remote}",
            $"connected {age:hh\\:mm\\:ss}, last inbound {silent} ms ago",
            $"position samples {about.PositionSamples} ({about.InWorldPositionSamples} in-world), "
                + $"forwarded updates {about.ForwardedUpdates}",
            $"⚠ this server keeps no RTT or packet-loss counters — the reference reads those from "
                + "its SOE gateway, ours has none to read.",
        };

        _ = asker;
        return ZoneAdmin.Say(lines[0], lines.Skip(1));
    }

    /// <summary><c>/ping</c> (DEFAULT) — the reference prints one line of its net stats. Ours
    /// prints how long ago this client was last heard from, which is the only latency-shaped
    /// number this server actually measures.</summary>
    internal static List<byte[]> Ping(ZoneSession session, string[] args)
    {
        _ = args;
        long silent = Environment.TickCount64 - session.Soe.LastInboundAt;
        return ZoneAdmin.Say(
            $"last datagram from you {silent} ms ago; server clock {ZoneHeartbeat.ServerClockMs} ms");
    }

    /// <summary><c>/stats</c> (DEFAULT). The reference aggregates a Mongo kills collection; solo
    /// mode returns early. This server keeps the same numbers in memory, so they are printed.</summary>
    internal static List<byte[]> Stats(ZoneSession session, string[] args)
    {
        _ = args;

        return ZoneAdmin.Say(
            $"{session.Character.Name}: {ZoneCombat.KillsOf(session)} kill(s) this match, "
                + $"health {session.Match.Health}/{ZoneMatch.FullHealth}"
                + (session.Match.Dead ? " (DEAD)" : string.Empty)
                + $", {PlayerRegistry.Count} connected, {ZoneCombat.AliveCount()} alive");
    }

    /// <summary><c>/combatlog</c> (DEFAULT) — the reference dumps its combat log. This server's
    /// <c>/combat</c> writes the same information to the SERVER log; this puts a summary on the
    /// player's screen, which is where a click-tester is looking.</summary>
    internal static List<byte[]> CombatLog(ZoneSession session, string[] args)
    {
        ZoneCombat.StatusCommand(session, args);
        ZoneCombat.CombatState state = ZoneCombat.StateOf(session);

        var lines = new List<string>
        {
            $"health {session.Match.Health}/{ZoneMatch.FullHealth}"
                + (session.Match.Dead ? " DEAD" : string.Empty)
                + (ZoneAdmin.IsInvulnerable(session) ? " GOD" : string.Empty),
            $"{state.ShotsFired} shot(s), {state.HitsRegistered} hit(s), "
                + $"{state.DamageDealt} damage dealt, {state.Kills} kill(s)",
            $"{state.Weapons.Count} weapon(s) seen, {state.FireHints.Count} live fire hint(s)",
        };

        foreach ((ulong guid, ZoneCombat.WeaponRuntime weapon) in state.Weapons)
        {
            lines.Add(
                $"0x{guid:x16} item {weapon.ItemDefinitionId} "
                    + $"{ZoneCombatWeapons.For(weapon.ItemDefinitionId).Name} {weapon.AmmoCount} rd");
        }

        return ZoneAdmin.Say($"combat log — {state.Kills} kill(s), see chat", lines);
    }

    /// <summary><c>/emote &lt;name&gt;</c> (DEFAULT) — <c>Animation.Play</c> to everybody who can see
    /// you, exactly as the reference does. The name→id map is the reference's own
    /// (<c>ZoneServer2016\data\emotes.ts</c>), all 102 of them; this server has no per-account emote
    /// ownership, so all of them are allowed rather than only the ten defaults.</summary>
    internal static List<byte[]> Emote(ZoneSession session, string[] args)
    {
        if (args.Length == 0)
        {
            return ZoneAdmin.Say("usage: /emote <name>   — /emotelist names them all");
        }

        if (!Emotes.TryGetValue(args[0], out uint animationId))
        {
            return ZoneAdmin.Say($"unknown emote \"{args[0]}\" — try /emotelist");
        }

        System.Console.WriteLine(
            $"[ADMIN] {session.Remote} /emote {args[0]} -> Animation.Play id {animationId}");

        List<byte[]> packets =
            ToWatchers(session, AnimationPlay(session.Character.CharacterId, animationId));
        packets.AddRange(ZoneAdmin.Say($"/emote {args[0]} (animation {animationId})"));
        return packets;
    }

    /// <summary><c>/emotelist</c> (DEFAULT) — the 102 names, 8 to a line.</summary>
    internal static List<byte[]> EmoteList(ZoneSession session, string[] args)
    {
        _ = session;
        _ = args;

        string[] names = [.. Emotes.Keys.Order(StringComparer.Ordinal)];
        var lines = new List<string>();

        for (int i = 0; i < names.Length; i += 8)
        {
            lines.Add(string.Join("  ", names.Skip(i).Take(8)));
        }

        return ZoneAdmin.Say($"{names.Length} emotes — see chat", lines);
    }

    /// <summary>The reference's <c>emoteMap</c> (<c>data\emotes.ts</c>), verbatim.</summary>
    private static readonly Dictionary<string, uint> Emotes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["wavehello"] = 2, ["wavebye"] = 3, ["doublebird"] = 4, ["point"] = 5, ["agree"] = 6,
        ["applause"] = 7, ["beckon"] = 8, ["cutthroat"] = 9, ["salute"] = 10, ["dancea"] = 11,
        ["wavehellob"] = 12, ["laugh"] = 13, ["no"] = 14, ["noway"] = 15, ["handsup"] = 16,
        ["sit"] = 17, ["teabag"] = 18, ["birdcannon"] = 20, ["bootyslap"] = 21,
        ["crotchchop"] = 22, ["crybaby"] = 23, ["grind"] = 24, ["pelvicthrust"] = 25,
        ["sarcasmdance"] = 26, ["screwyou2"] = 27, ["shimmydance"] = 28, ["werenotworthy"] = 29,
        ["beg"] = 30, ["fisticuffs"] = 31, ["flex"] = 32, ["hump"] = 33, ["flexpoint"] = 34,
        ["listentothecrowd"] = 35, ["airguitar"] = 36, ["basicsalute"] = 37, ["blowkiss"] = 38,
        ["bow"] = 39, ["buttscratchsniff"] = 40, ["cheer"] = 41, ["cold"] = 42, ["confused"] = 43,
        ["crazy"] = 44, ["cry"] = 45, ["curse"] = 46, ["curtsey"] = 47, ["doh"] = 48,
        ["fingerwaggle"] = 49, ["fistpump"] = 50, ["frustrated"] = 51, ["flustered"] = 52,
        ["getattention"] = 53, ["glare"] = 54, ["handbeckon"] = 55, ["happydance"] = 56,
        ["hot"] = 57, ["isitraining"] = 58, ["jumphooray"] = 59, ["loser"] = 60,
        ["lookaway"] = 61, ["listen"] = 62, ["moon"] = 63, ["neener"] = 64, ["orate"] = 65,
        ["pout"] = 66, ["ponder"] = 67, ["peer"] = 68, ["royalwave"] = 69, ["rudeslap"] = 70,
        ["sad"] = 71, ["scold"] = 72, ["screwyoua"] = 73, ["scream"] = 74, ["shakefist"] = 75,
        ["shakehead"] = 76, ["shame"] = 77, ["shieldeyes"] = 78, ["shiverdownspine"] = 79,
        ["shrugdance"] = 80, ["sigh"] = 81, ["singlefingerwaggle"] = 82, ["sniff"] = 83,
        ["stretch"] = 84, ["square"] = 85, ["sulk"] = 86, ["swearoath"] = 87, ["teabagb"] = 88,
        ["tapfoot"] = 89, ["teabaglight"] = 90, ["threaten"] = 91, ["thanks"] = 92,
        ["thumbsdown"] = 93, ["thumbsup"] = 94, ["victory"] = 95, ["violin"] = 96,
        ["whistle"] = 97, ["wave"] = 98, ["wince"] = 99, ["woohoo"] = 100, ["raisecrown"] = 101,
        ["thriller"] = 102,
    };

    // ---- chat ---------------------------------------------------------------------------------

    /// <summary><c>/whisper &lt;name&gt; &lt;message&gt;</c> (DEFAULT, keepCase) — a private line to
    /// one player, on the same <c>Chat.ChatText</c> channel every other reply uses. Mirrors the
    /// reference including "Don't be ridiculous." for whispering yourself and the two mute
    /// checks.</summary>
    internal static List<byte[]> Whisper(ZoneSession session, string[] args)
    {
        if (args.Length < 2)
        {
            return ZoneAdmin.Say("usage: /whisper <name> <message>");
        }

        return SendWhisper(session, args[0], string.Join(' ', args[1..]), "Whisper");
    }

    /// <summary><c>/r &lt;message&gt;</c> (DEFAULT, keepCase) — reply to the last person who
    /// whispered you.</summary>
    internal static List<byte[]> Reply(ZoneSession session, string[] args)
    {
        if (args.Length == 0)
        {
            return ZoneAdmin.Say("[Reply] The message may not be blank!");
        }

        if (!LastWhisper.TryGetValue(session.Character.CharacterId, out string? target))
        {
            return ZoneAdmin.Say("[Reply] No one has whispered you yet.");
        }

        return SendWhisper(session, target, string.Join(' ', args), "Reply");
    }

    private static List<byte[]> SendWhisper(
        ZoneSession from, string targetName, string message, string label)
    {
        if (IsGloballyMuted(from))
        {
            return ZoneAdmin.Say($"[{label}] Message blocked, you are globally muted!");
        }

        ZoneSession? target = ZoneAdmin.Find(targetName);

        if (target is null)
        {
            return ZoneAdmin.Say($"[{label}] no player matching \"{targetName}\"");
        }

        if (ReferenceEquals(target, from))
        {
            return ZoneAdmin.Say("Don't be ridiculous.");
        }

        if (Muted.TryGetValue(target.Character.CharacterId, out HashSet<ulong>? theirMutes)
            && theirMutes.Contains(from.Character.CharacterId))
        {
            return ZoneAdmin.Say($"[{label}] Message blocked, target player has you muted!");
        }

        LastWhisper[from.Character.CharacterId] = target.Character.Name;
        LastWhisper[target.Character.CharacterId] = from.Character.Name;

        ZonePacketHandler.PushTo(
            target, ZoneAdmin.Say($"[{label} from {from.Character.Name}]: {message}"));

        System.Console.WriteLine(
            $"[ADMIN] {from.Remote} /{label.ToLowerInvariant()} -> {target.Character.Name}");

        return ZoneAdmin.Say($"[{label} to {target.Character.Name}]: {message}");
    }

    /// <summary><c>/mute &lt;name&gt;</c> (DEFAULT) — stop hearing one player's whispers.</summary>
    internal static List<byte[]> Mute(ZoneSession session, string[] args)
    {
        if (args.Length == 0)
        {
            return ZoneAdmin.Say("You must specify a player name to mute!");
        }

        ZoneSession? target = ZoneAdmin.Find(args[0]);

        if (target is null)
        {
            return ZoneAdmin.Say("Player not found.");
        }

        if (ReferenceEquals(target, session))
        {
            return ZoneAdmin.Say("Don't be ridiculous.");
        }

        if (!Muted.TryGetValue(session.Character.CharacterId, out HashSet<ulong>? set))
        {
            set = [];
            Muted[session.Character.CharacterId] = set;
        }

        return set.Add(target.Character.CharacterId)
            ? ZoneAdmin.Say($"You have muted {target.Character.Name}.")
            : ZoneAdmin.Say($"{target.Character.Name} is already muted.");
    }

    /// <summary><c>/unmute &lt;name&gt;</c> (DEFAULT).</summary>
    internal static List<byte[]> Unmute(ZoneSession session, string[] args)
    {
        if (args.Length == 0)
        {
            return ZoneAdmin.Say("You must specify a player name to unmute!");
        }

        ZoneSession? target = ZoneAdmin.Find(args[0]);

        if (target is null)
        {
            return ZoneAdmin.Say("Player not found.");
        }

        return Muted.TryGetValue(session.Character.CharacterId, out HashSet<ulong>? set)
            && set.Remove(target.Character.CharacterId)
                ? ZoneAdmin.Say($"You have unmuted {target.Character.Name}.")
                : ZoneAdmin.Say($"{target.Character.Name} is not muted.");
    }

    /// <summary><c>/globalmute &lt;name&gt; [minutes] [reason]</c> (MODERATOR) — a server-wide mute.
    /// The reference persists it in Mongo; this server keeps it in memory for the process, which is
    /// the same lifetime everything else about a session has here.</summary>
    internal static List<byte[]> GlobalMute(ZoneSession session, string[] args)
    {
        _ = session;

        if (args.Length == 0)
        {
            return ZoneAdmin.Say("usage: /globalmute <name> [minutes] [reason]");
        }

        ZoneSession? target = ZoneAdmin.Find(args[0]);
        string name = target?.Character.Name ?? args[0];

        DateTime? until = args.Length >= 2 && double.TryParse(
                args[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double minutes)
                && minutes > 0
            ? DateTime.UtcNow.AddMinutes(minutes)
            : null;

        GlobalMutes[name] = until;

        if (target is not null)
        {
            ZonePacketHandler.PushTo(target, ZoneAdmin.Say("You have been muted."));
        }

        return ZoneAdmin.Say(
            until is null
                ? $"You have muted {name} permanently"
                : $"You have muted {name} until {until:u}");
    }

    /// <summary><c>/globalunmute &lt;name&gt;</c> (MODERATOR).</summary>
    internal static List<byte[]> GlobalUnmute(ZoneSession session, string[] args)
    {
        _ = session;

        if (args.Length == 0)
        {
            return ZoneAdmin.Say("usage: /globalunmute <name>");
        }

        string name = string.Join(' ', args);

        if (!GlobalMutes.Remove(name))
        {
            ZoneSession? target = ZoneAdmin.Find(args[0]);

            if (target is null || !GlobalMutes.Remove(target.Character.Name))
            {
                return ZoneAdmin.Say($"Cannot find any muted user with name {name}");
            }

            name = target.Character.Name;
        }

        return ZoneAdmin.Say($"Removed mute on user {name}");
    }

    private static bool IsGloballyMuted(ZoneSession session)
    {
        if (!GlobalMutes.TryGetValue(session.Character.Name, out DateTime? until))
        {
            return false;
        }

        if (until is { } end && end <= DateTime.UtcNow)
        {
            GlobalMutes.Remove(session.Character.Name);
            return false;
        }

        return true;
    }

    // =============================================================================================
    // MODERATOR-level commands
    // =============================================================================================

    /// <summary><c>/tphere &lt;name&gt;</c> (MODERATOR) — bring a player to you. Same
    /// <c>ClientUpdate.UpdateLocation</c> the reference sends, with the reference's own 250-unit
    /// loading-screen rule.</summary>
    internal static List<byte[]> TeleportHere(ZoneSession session, string[] args)
    {
        if (args.Length == 0)
        {
            return ZoneAdmin.Say("usage: /tphere <name|index>");
        }

        ZoneSession? target = ZoneAdmin.Find(args[0]);

        if (target is null)
        {
            return ZoneAdmin.Say($"no player matching \"{args[0]}\"");
        }

        if (ReferenceEquals(target, session))
        {
            return ZoneAdmin.Say("you are already here");
        }

        MoveSession(target, session.PlayerX, session.PlayerY, session.PlayerZ);

        return ZoneAdmin.Say($"Teleporting {target.Character.Name} to your location");
    }

    /// <summary><c>/tpto &lt;name&gt;</c> (MODERATOR) — go to a player.</summary>
    internal static List<byte[]> TeleportTo(ZoneSession session, string[] args)
    {
        if (args.Length == 0)
        {
            return ZoneAdmin.Say("usage: /tpto <name|index>");
        }

        ZoneSession? target = ZoneAdmin.Find(args[0]);

        if (target is null)
        {
            return ZoneAdmin.Say($"no player matching \"{args[0]}\"");
        }

        if (ReferenceEquals(target, session))
        {
            return ZoneAdmin.Say("you are already there");
        }

        if (!target.HasPlayerPosition)
        {
            return ZoneAdmin.Say($"{target.Character.Name} has no position yet");
        }

        List<byte[]> packets = MoveSelf(session, target.PlayerX, target.PlayerY, target.PlayerZ);
        packets.AddRange(ZoneAdmin.Say($"Teleporting to {target.Character.Name}'s location"));
        return packets;
    }

    /// <summary><c>/move [up|down|north|south|east|west] [distance] [player]</c> (MODERATOR) — the
    /// reference's relative teleport, default 50 units up. The one command that gets an admin out
    /// of a wall without a coordinate.</summary>
    internal static List<byte[]> Move(ZoneSession session, string[] args)
    {
        string direction = args.Length > 0 ? args[0] : "up";
        float distance = args.Length > 1 ? Number(args[1], 50f) : 50f;

        ZoneSession target = session;

        if (args.Length > 2)
        {
            ZoneSession? named = ZoneAdmin.Find(args[2]);

            if (named is null)
            {
                return ZoneAdmin.Say($"no player matching \"{args[2]}\"");
            }

            target = named;
        }

        (float dx, float dy, float dz) = direction switch
        {
            "up" => (0f, distance, 0f),
            "down" => (0f, -distance, 0f),
            "north" or "forward" => (0f, 0f, -distance),
            "south" or "back" => (0f, 0f, distance),
            "east" or "right" => (distance, 0f, 0f),
            "west" or "left" => (-distance, 0f, 0f),
            _ => (0f, 0f, 0f),
        };

        if (dx == 0f && dy == 0f && dz == 0f)
        {
            return ZoneAdmin.Say(
                $"unknown direction \"{direction}\" — up, down, north, south, east, west");
        }

        float x = target.PlayerX + dx;
        float y = target.PlayerY + dy;
        float z = target.PlayerZ + dz;

        if (ReferenceEquals(target, session))
        {
            List<byte[]> packets = MoveSelf(session, x, y, z);
            packets.AddRange(ZoneAdmin.Say($"moved {distance:0.#} {direction}"));
            return packets;
        }

        MoveSession(target, x, y, z);
        return ZoneAdmin.Say($"moved {target.Character.Name} {distance:0.#} {direction}");
    }

    /// <summary>Repositions a DIFFERENT session, pushing the packet to them directly.</summary>
    private static void MoveSession(ZoneSession target, float x, float y, float z)
    {
        bool loadingScreen = !Within(target, x, y, z, 250f);

        target.PlayerX = x;
        target.PlayerY = y;
        target.PlayerZ = z;
        target.HasPlayerPosition = true;

        ZonePacketHandler.PushTo(
            target,
            [
                ZoneCommands.UpdateLocation(x, y, z, loadingScreen),
                .. ZoneAdmin.Say($"you have been moved to ({x:0.#}, {y:0.#}, {z:0.#})"),
            ]);
    }

    /// <summary>Repositions the CALLER, whose packets go back on the command's own reply list.</summary>
    private static List<byte[]> MoveSelf(ZoneSession session, float x, float y, float z)
    {
        bool loadingScreen = !Within(session, x, y, z, 250f);

        session.PlayerX = x;
        session.PlayerY = y;
        session.PlayerZ = z;
        session.HasPlayerPosition = true;

        return [ZoneCommands.UpdateLocation(x, y, z, loadingScreen)];
    }

    private static bool Within(ZoneSession session, float x, float y, float z, float radius)
    {
        if (!session.HasPlayerPosition)
        {
            return true;
        }

        float dx = x - session.PlayerX;
        float dy = y - session.PlayerY;
        float dz = z - session.PlayerZ;
        return (dx * dx) + (dy * dy) + (dz * dz) <= radius * radius;
    }

    /// <summary><c>/vanish</c> (MODERATOR) — hide from other players. Takes effect on the next
    /// position update, through the one declared hook in
    /// <see cref="ZoneVisibility.OnPositionUpdate"/>.</summary>
    internal static List<byte[]> Vanish(ZoneSession session, string[] args)
    {
        _ = args;

        if (!UseVanish)
        {
            return ZoneAdmin.Say("/vanish is switched off (ZoneAdminCommands.AllowVanish)");
        }

        ulong id = session.Character.CharacterId;
        bool hidden = Hidden.Contains(id) ? !Hidden.Remove(id) : Hidden.Add(id);

        System.Console.WriteLine($"[ADMIN] {session.Remote} /vanish -> {hidden}");

        return ZoneAdmin.Say(
            $"Set vanish state to {hidden}"
                + (hidden ? " — you will disappear from other players as you move" : string.Empty));
    }

    /// <summary><c>/debug</c> (MODERATOR) — toggles this session's verbose flag, which
    /// <c>/combatlog</c> and the loot probes read.</summary>
    internal static List<byte[]> Debug(ZoneSession session, string[] args)
    {
        _ = args;
        ulong id = session.Character.CharacterId;
        bool on = DebugSessions.Contains(id) ? !DebugSessions.Remove(id) : DebugSessions.Add(id);
        return ZoneAdmin.Say($"Set debug mode to {on}");
    }

    /// <summary><c>/d</c> (MODERATOR) — the reference's "drop to character select". Sends the same
    /// <c>CharacterSelectSessionResponse</c> <c>/kick</c> uses, to yourself.</summary>
    internal static List<byte[]> Disconnect(ZoneSession session, string[] args)
    {
        _ = args;
        System.Console.WriteLine($"[ADMIN] {session.Remote} /d — self-disconnect requested");

        return
        [
            ZoneAdmin.TextAlert("Returning to character select…"),
            ZoneAdmin.CharacterSelectSessionResponse(),
        ];
    }

    /// <summary><c>/getnetstats &lt;name&gt;</c> (MODERATOR).</summary>
    internal static List<byte[]> GetNetStats(ZoneSession session, string[] args)
    {
        if (args.Length == 0)
        {
            return ZoneAdmin.Say("usage: /getnetstats <name|index>");
        }

        ZoneSession? target = ZoneAdmin.Find(args[0]);

        return target is null
            ? ZoneAdmin.Say($"no player matching \"{args[0]}\"")
            : NetStatsFor(session, target);
    }

    /// <summary><c>/listinfo &lt;name&gt;</c> (MODERATOR) — everything this server knows about one
    /// session in one place.</summary>
    internal static List<byte[]> ListInfo(ZoneSession session, string[] args)
    {
        _ = session;

        if (args.Length == 0)
        {
            return ZoneAdmin.Say("usage: /listinfo <name|index>");
        }

        ZoneSession? target = ZoneAdmin.Find(args[0]);

        if (target is null)
        {
            return ZoneAdmin.Say($"no player matching \"{args[0]}\"");
        }

        var lines = new List<string>
        {
            $"{target.Character.Name} 0x{target.Character.CharacterId:x16} {target.Remote}",
            $"{target.PermissionLevel}{(target.PermissionLevel >= PermissionLevel.Admin
                ? " — is an admin!" : string.Empty)}"
                + $"{(IsHidden(target) ? " VANISHED" : string.Empty)}"
                + $"{(ZoneAdmin.IsInvulnerable(target) ? " GOD" : string.Empty)}",
            $"health {target.Match.Health}/{ZoneMatch.FullHealth}"
                + $"{(target.Match.Dead ? " DEAD" : string.Empty)}, "
                + $"({target.PlayerX:0.#}, {target.PlayerY:0.#}, {target.PlayerZ:0.#})",
            $"carried {target.Inventory.Count}, loadout {target.Loadout.Count}, "
                + $"spawned {target.SpawnedEntities.Count}, "
                + $"{(target.WorldReleased ? "in-world" : "loading/menu")}",
        };

        return ZoneAdmin.Say($"{target.Character.Name} — see chat", lines);
    }

    /// <summary><c>/listpermissions</c> (MODERATOR). The reference lists a construction
    /// foundation's permissions, which is Just Survive base building; this server has no bases, so
    /// the useful equivalent is who has which permission LEVEL — the thing an admin actually needs
    /// to check before wondering why a command was refused.</summary>
    internal static List<byte[]> ListPermissions(ZoneSession session, string[] args)
    {
        _ = args;

        var lines = new List<string>();

        foreach (ZoneSession other in PlayerRegistry.Sessions)
        {
            (PermissionLevel level, string reason) = ZoneAdmin.Resolve(other);
            lines.Add($"{other.Character.Name}: {level} — {reason}");
        }

        lines.Add(
            "(the reference's /listpermissions lists a base foundation's permissions; this server "
                + "has no base building, so this lists command permission levels instead)");

        _ = session;
        return ZoneAdmin.Say($"{PlayerRegistry.Count} player(s) — see chat", lines);
    }

    /// <summary><c>/getinventory [name]</c> (MODERATOR) — the loadout and the carried items of a
    /// player, the reference's own layout (LOADOUT: then CONTAINERS:).</summary>
    internal static List<byte[]> GetInventory(ZoneSession session, string[] args)
    {
        ZoneSession target = session;

        if (args.Length >= 1)
        {
            ZoneSession? named = ZoneAdmin.Find(args[0]);

            if (named is null)
            {
                return ZoneAdmin.Say($"no player matching \"{args[0]}\"");
            }

            target = named;
        }

        var lines = new List<string> { "LOADOUT:" };
        int counter = 0;

        foreach ((uint slot, InventoryItem item) in target.Loadout)
        {
            counter++;
            lines.Add(
                $"{counter}. slot {slot} item {item.ItemDefinitionId} x{item.Count} "
                    + $"0x{item.Guid:x16}{(item.Projected ? " (projected)" : string.Empty)}");
        }

        (int used, int max) = ZoneInventory.Bulk(target);
        lines.Add(" ");
        lines.Add($"CONTAINERS: [{used}/{max}]");
        counter = 0;

        foreach (InventoryItem item in target.Inventory)
        {
            counter++;
            lines.Add(
                $"{counter}. item {item.ItemDefinitionId} x{item.Count} slot {item.ContainerSlotId} "
                    + $"0x{item.Guid:x16}");
        }

        return ZoneAdmin.Say(
            $"Listing all items of {target.Character.Name} — see chat", lines);
    }

    /// <summary><c>/findloot &lt;itemDefinitionId&gt; [range]</c> (MODERATOR) — the reference scans
    /// its lootable containers; this server scans the world loot table, which is where its loot
    /// actually is. Range defaults to 200.</summary>
    internal static List<byte[]> FindLoot(ZoneSession session, string[] args)
    {
        if (args.Length == 0 || !uint.TryParse(args[0], out uint itemDefinitionId))
        {
            return ZoneAdmin.Say("usage: /findloot <itemDefinitionId> [range]   e.g. /findloot 10 500");
        }

        float range = args.Length >= 2 ? Number(args[1], 200f) : 200f;

        var lines = new List<string>();
        int total = 0;

        foreach (WorldEntity entity in ZoneWorldObjects.Near(session.PlayerX, session.PlayerZ, range))
        {
            if (entity.Kind != WorldEntityKind.Loot || entity.ItemDefinitionId != itemDefinitionId)
            {
                continue;
            }

            total += Math.Max(1, entity.StackCount);

            if (lines.Count < 20)
            {
                float dx = entity.X - session.PlayerX;
                float dz = entity.Z - session.PlayerZ;
                lines.Add(
                    $"COUNT: {entity.StackCount} POSITION: [ {entity.X:0.#} {entity.Y:0.#} "
                        + $"{entity.Z:0.#} ] {MathF.Sqrt((dx * dx) + (dz * dz)):0} m"
                        + (entity.Claimed ? " (taken)" : string.Empty));
            }
        }

        lines.Add($"TOTAL COUNT: {total}");

        return ZoneAdmin.Say(
            $"/findloot {itemDefinitionId} within {range:0} m: {total} — see chat", lines);
    }

    /// <summary><c>/findlog &lt;text&gt;</c> (MODERATOR) — searches the diagnostics the CLIENT
    /// uploads over <c>0x48 ClientLog</c>, which round 23 started storing
    /// (<see cref="ZoneClientTelemetry"/>). The reference searches the same data held in memory;
    /// ours is on disk, so it survives the session that produced it.</summary>
    internal static List<byte[]> FindLog(ZoneSession session, string[] args)
    {
        if (args.Length == 0)
        {
            return ZoneAdmin.Say("[] No argument provided");
        }

        string needle = string.Join(' ', args);
        var lines = new List<string>();

        foreach (string line in ClientLogLines(session, null))
        {
            if (line.Contains(needle, StringComparison.OrdinalIgnoreCase) && lines.Count < 25)
            {
                lines.Add(line);
            }
        }

        return lines.Count == 0
            ? ZoneAdmin.Say($"no uploaded client log line matches \"{needle}\"")
            : ZoneAdmin.Say($"{lines.Count} matching client-log line(s) — see chat", lines);
    }

    /// <summary><c>/listprocesses</c>, <c>/listmodules</c>, <c>/listwindows</c> (MODERATOR) — the
    /// three reference commands that print what the client uploaded about itself. On the reference
    /// they arrive over its <c>H1emu.RequestModules</c> extension, which this client build does not
    /// speak; what it DOES upload, unasked, is <c>ClientProc.log</c> and related files over
    /// <c>0x48</c>, so that is what these print.</summary>
    internal static List<byte[]> ListClientLog(ZoneSession session, string[] args, string file)
    {
        ZoneSession target = session;

        if (args.Length >= 1)
        {
            ZoneSession? named = ZoneAdmin.Find(args[0]);

            if (named is null)
            {
                return ZoneAdmin.Say($"no player matching \"{args[0]}\"");
            }

            target = named;
        }

        var lines = new List<string>();

        foreach (string line in ClientLogLines(target, file))
        {
            if (lines.Count >= 25)
            {
                break;
            }

            lines.Add(line);
        }

        return lines.Count == 0
            ? ZoneAdmin.Say(
                $"{target.Character.Name} has uploaded no {file ?? "client"} log yet "
                    + "(the client sends these over 0x48 ClientLog; see H1Z1_CLIENTLOG_DIR)")
            : ZoneAdmin.Say($"{target.Character.Name} {file} — see chat", lines);
    }

    private static IEnumerable<string> ClientLogLines(ZoneSession session, string? file)
    {
        string directory;

        try
        {
            directory = ZoneClientTelemetry.SessionDirectory(session);
        }
        catch (Exception)
        {
            yield break;
        }

        if (!Directory.Exists(directory))
        {
            yield break;
        }

        foreach (string path in Directory.EnumerateFiles(directory, file ?? "*"))
        {
            string[] read;

            try
            {
                read = File.ReadAllLines(path);
            }
            catch (Exception)
            {
                continue;
            }

            foreach (string line in read)
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    yield return $"{Path.GetFileName(path)}: {line.Trim()}";
                }
            }
        }
    }

    // ---- bans ----------------------------------------------------------------------------------

    /// <summary><c>/ban &lt;name&gt; [minutes] [reason]</c> (MODERATOR) — kicks and blocks. The block
    /// is enforced at login by <see cref="ZoneAdmin.ResolveOnLogin"/> and lasts for the process,
    /// like every other piece of per-run state on this server.</summary>
    internal static List<byte[]> Ban(ZoneSession session, string[] args)
    {
        if (args.Length == 0)
        {
            return ZoneAdmin.Say("usage: /ban <name> [minutes] [reason]");
        }

        ZoneSession? target = ZoneAdmin.Find(args[0]);
        string key = target?.Character.Name ?? args[0];

        if (target is not null && target.PermissionLevel >= PermissionLevel.Admin)
        {
            return ZoneAdmin.Say($"{key} is an admin — refused (reference parity)");
        }

        DateTime? until = args.Length >= 2 && double.TryParse(
                args[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double minutes)
                && minutes > 0
            ? DateTime.UtcNow.AddMinutes(minutes)
            : null;

        string reason = args.Length >= 3 ? string.Join(' ', args[2..]) : "banned by an admin";
        Bans[key] = (until, reason);

        System.Console.WriteLine(
            $"[ADMIN] {session.Remote} /ban {key} until={(until?.ToString("u") ?? "forever")}: {reason}");

        if (target is not null)
        {
            ZoneAdmin.Kick(session, [args[0], reason]);
        }

        return ZoneAdmin.Say(
            $"banned {key} {(until is null ? "permanently" : $"until {until:u}")}: {reason}");
    }

    /// <summary><c>/banid &lt;characterId&gt; [minutes] [reason]</c> (MODERATOR).</summary>
    internal static List<byte[]> BanId(ZoneSession session, string[] args)
    {
        if (args.Length == 0)
        {
            return ZoneAdmin.Say("usage: /banid <characterId> [minutes] [reason]");
        }

        DateTime? until = args.Length >= 2 && double.TryParse(
                args[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double minutes)
                && minutes > 0
            ? DateTime.UtcNow.AddMinutes(minutes)
            : null;

        string reason = args.Length >= 3 ? string.Join(' ', args[2..]) : "banned by an admin";
        Bans[args[0]] = (until, reason);

        System.Console.WriteLine($"[ADMIN] {session.Remote} /banid {args[0]}: {reason}");
        return ZoneAdmin.Say($"banned id {args[0]}: {reason}");
    }

    /// <summary><c>/unban &lt;name&gt;</c> (MODERATOR).</summary>
    internal static List<byte[]> Unban(ZoneSession session, string[] args)
    {
        _ = session;

        if (args.Length == 0)
        {
            return ZoneAdmin.Say("usage: /unban <name>");
        }

        return Bans.Remove(args[0])
            ? ZoneAdmin.Say($"unbanned {args[0]}")
            : ZoneAdmin.Say($"{args[0]} is not banned ({Bans.Count} ban(s) on this server)");
    }

    /// <summary><c>/unbanid &lt;characterId&gt;</c> (MODERATOR). Same table as <c>/unban</c>.</summary>
    internal static List<byte[]> UnbanId(ZoneSession session, string[] args) => Unban(session, args);

    // =============================================================================================
    // ADMIN-level commands
    // =============================================================================================

    /// <summary><c>/pop</c> (ADMIN) — the reference's one-line population count, word for
    /// word.</summary>
    internal static List<byte[]> Pop(ZoneSession session, string[] args)
    {
        _ = session;
        _ = args;
        int pop = PlayerRegistry.Count;
        return ZoneAdmin.Say(
            $"There {(pop > 1 ? "are" : "is")} {pop} player{(pop > 1 ? "s" : string.Empty)} online.");
    }

    /// <summary><c>/alert &lt;message&gt;</c> (ADMIN, keepCase) — a TextAlert to everybody, which is
    /// what <c>sendAlertToAll</c> does. This is the only command in the set that puts words on a
    /// stranger's screen, so it names the sender.</summary>
    internal static List<byte[]> Alert(ZoneSession session, string[] args)
    {
        if (args.Length == 0)
        {
            return ZoneAdmin.Say("usage: /alert <message>");
        }

        string message = $"{session.Character.Name}: {string.Join(' ', args)}";

        System.Console.WriteLine($"[ADMIN] {session.Remote} /alert \"{message}\"");

        // ROUND 27 - /alert is the one command whose POINT is the TextAlert banner: the reference
        // implements it as sendAlertToAll, i.e. ClientUpdate.TextAlert, and that is why the name
        // exists next to plain chat. So it broadcasts exactly ONE packet, on that channel, rather
        // than the two copies ZoneAdmin.Say used to produce for every player on screen. The
        // typist's own confirmation goes through Say and therefore lands on chat, once.
        Broadcast([ZoneAdmin.TextAlert(message)], except: session);

        return ZoneAdmin.Say($"alerted {PlayerRegistry.Count} player(s): {message}");
    }

    /// <summary><c>/globalalert &lt;message&gt;</c> (ADMIN, keepCase). The reference broadcasts
    /// across every world through its login server; this server is one world, so it is
    /// <c>/alert</c> with the fact stated.</summary>
    internal static List<byte[]> GlobalAlert(ZoneSession session, string[] args)
    {
        if (args.Length == 0)
        {
            return ZoneAdmin.Say("[ERROR] Usage: /globalalert {message}");
        }

        List<byte[]> answer = Alert(session, args);
        answer.AddRange(
            ZoneAdmin.Say("(this server is a single world — /globalalert and /alert are the same)"));
        return answer;
    }

    /// <summary><c>/kit [pvp|guns|ammo|meds|armour|throwables]</c> (ADMIN) — a loadout in one line.
    /// The ids are read from <c>Data\kotk\kotk2017-loot.json</c>'s categories, so the kit is
    /// whatever the KOTK 2017 roster says it is and cannot drift from the loot tables.</summary>
    internal static List<byte[]> Kit(ZoneSession session, string[] args)
    {
        string kind = args.Length > 0 ? args[0] : "pvp";

        string[] categories = kind switch
        {
            "pvp" or "all" => ["backpack", "helmet", "armour", "weapon", "ammo", "med"],
            "guns" or "weapons" => ["weapon", "ammo"],
            "ammo" => ["ammo"],
            "meds" or "med" => ["med"],
            "armour" or "armor" => ["helmet", "armour", "backpack"],
            "throwables" or "throwable" => ["throwable"],
            _ => [],
        };

        if (categories.Length == 0)
        {
            return ZoneAdmin.Say(
                "Valid kit names are: pvp, guns, ammo, meds, armour, throwables");
        }

        var packets = new List<byte[]>();
        var granted = new List<string>();

        foreach (string category in categories)
        {
            List<uint> ids = CategoryItems(category);

            // One of each armour/helmet/backpack slot type is silly; take the first. For guns,
            // ammo and meds take the first two so a kit is actually playable.
            int take = category is "weapon" or "ammo" or "med" or "throwable" ? 2 : 1;

            foreach (uint id in ids.Take(take))
            {
                int count = category is "ammo" ? 60 : 1;

                if (ZoneInventory.TryGrant(session, id, count, out List<byte[]> grant))
                {
                    packets.AddRange(grant);
                    granted.Add($"{category} {id} x{count}");
                }
            }
        }

        System.Console.WriteLine(
            $"[ADMIN] {session.Remote} /kit {kind} -> {granted.Count} item(s), "
                + $"{packets.Count} packet(s)");

        packets.AddRange(
            granted.Count == 0
                ? ZoneAdmin.Say($"/kit {kind} granted nothing — the KOTK roster is not loaded")
                : ZoneAdmin.Say($"Equipped {kind} kit — {granted.Count} item(s)", granted));

        return packets;
    }

    /// <summary><c>/testkit</c> (ADMIN) — the reference's own alias for a full kit.</summary>
    internal static List<byte[]> TestKit(ZoneSession session, string[] args)
    {
        _ = args;
        return Kit(session, ["pvp"]);
    }

    /// <summary><c>/addcontaineritem &lt;id&gt; [count]</c> (ADMIN). The reference puts the item in
    /// the container the player currently has OPEN; this server's grant path already prefers the
    /// carried container over the loadout, so it is <c>/give</c> with the intent stated.</summary>
    internal static List<byte[]> AddContainerItem(ZoneSession session, string[] args)
    {
        if (args.Length == 0 || !uint.TryParse(args[0], out uint itemDefinitionId))
        {
            return ZoneAdmin.Say("[ERROR] Usage /addcontaineritem {itemDefinitionId} optional: {count}");
        }

        int count = args.Length >= 2 && int.TryParse(args[1], out int parsed) ? parsed : 1;

        if (ZoneInventory.CarryContainerItem(session) is null)
        {
            return ZoneAdmin.Say(
                "you have no container equipped — /kit armour gives you a backpack first");
        }

        bool granted =
            ZoneInventory.TryGrant(session, itemDefinitionId, count, out List<byte[]> packets);

        packets.AddRange(
            ZoneAdmin.Say(
                granted
                    ? $"put item {itemDefinitionId} x{count} in your container"
                    : $"[ERROR] Cannot find item \"{itemDefinitionId}\""));

        return packets;
    }

    /// <summary><c>/addallitems</c> (DEV) — one of every item in the roster. Capped, because the
    /// 2017 definition table has thousands of rows and the reference's own version is disabled
    /// outside solo mode for exactly that reason.</summary>
    internal static List<byte[]> AddAllItems(ZoneSession session, string[] args)
    {
        int limit = args.Length >= 1 && int.TryParse(args[0], out int parsed)
            ? Math.Clamp(parsed, 1, 200)
            : 40;

        var packets = new List<byte[]>();
        int granted = 0;

        foreach (uint id in ZoneItemDefinitions.DefinitionIds())
        {
            if (granted >= limit)
            {
                break;
            }

            if (!Data.Kotk2017Loot.InRoster(id))
            {
                continue;
            }

            if (ZoneInventory.TryGrant(session, id, 1, out List<byte[]> grant))
            {
                packets.AddRange(grant);
                granted++;
            }
        }

        System.Console.WriteLine($"[ADMIN] {session.Remote} /addallitems -> {granted} item(s)");

        packets.AddRange(
            ZoneAdmin.Say(
                $"Adding 1x of {granted} roster item(s) to inventory (cap {limit} — "
                    + "/addallitems <n> raises it to 200)"));

        return packets;
    }

    /// <summary><c>/spawn &lt;vehicle|car|item&gt; …</c> (ADMIN). The reference's <c>/spawn</c> is an
    /// NPC spawner with a <c>vehicle</c> escape hatch. This server has no NPCs, so the vehicle
    /// branch is kept — it is the half that works here — and <c>/spawn item &lt;id&gt;</c> is added,
    /// dropping a real world item on the ground in front of you through the same
    /// <see cref="ZoneWorldObjects.Drop"/> the loot system uses.</summary>
    internal static List<byte[]> Spawn(ZoneSession session, string[] args)
    {
        if (args.Length == 0)
        {
            return ZoneAdmin.Say(
                "usage: /spawn vehicle <offroader|pickup|policecar|atv|parachute>  "
                    + "|  /spawn item <itemDefinitionId> [count]");
        }

        if (args[0] is "vehicle" or "car")
        {
            return ZoneCommands.SpawnCarCommand(session, args[1..]);
        }

        if (args[0] is "item" or "loot")
        {
            if (args.Length < 2 || !uint.TryParse(args[1], out uint itemDefinitionId))
            {
                return ZoneAdmin.Say("usage: /spawn item <itemDefinitionId> [count]");
            }

            int count = args.Length >= 3 && int.TryParse(args[2], out int parsed) ? parsed : 1;

            // LastOrientation is the exact facing field carried by the client's movement
            // stream. Put the item ahead on that bearing; the old X+2 placement was world-east,
            // irrespective of where the player was looking.
            float heading = session.LastOrientation ?? 0f;
            const float Ahead = 1.5f;

            WorldEntity dropped = ZoneWorldObjects.Drop(
                itemDefinitionId,
                count,
                session.PlayerX + MathF.Sin(heading) * Ahead,
                session.PlayerY,
                session.PlayerZ + MathF.Cos(heading) * Ahead);

            var packets = new List<byte[]>();
            int viewers = 0;

            // Runtime additions cannot wait for the ordinary 10-metre rescan: a stationary
            // command user may never earn one. Send the same d7 -> components -> db spawn set
            // the world streamer and the real player-drop path use, then refresh proximity.
            foreach (ZoneSession viewer in PlayerRegistry.Sessions)
            {
                if (!viewer.WorldReleased
                    || !viewer.HasPlayerPosition
                    || ZoneWorldObjects.IsOutOfRange(dropped, viewer.PlayerX, viewer.PlayerZ)
                    || !viewer.SpawnedEntities.Add(dropped.CharacterId))
                {
                    continue;
                }

                List<byte[]> spawn = RuntimeItemSpawn(viewer, dropped);
                ZoneProximity.Invalidate(viewer);
                spawn.AddRange(ZoneProximity.OnPositionUpdate(viewer));

                if (ReferenceEquals(viewer, session))
                {
                    packets.AddRange(spawn);
                }
                else
                {
                    ZonePacketHandler.PushTo(viewer, spawn);
                }

                viewers++;
            }

            // Also arm the next sweep in case the command raced the world-release gate.
            session.StreamPending = true;

            System.Console.WriteLine(
                $"[ADMIN] {session.Remote} /spawn item {itemDefinitionId} x{count} -> "
                    + $"entity=0x{dropped.CharacterId:x16} item=0x{dropped.ItemGuid:x16} at "
                    + $"({dropped.X:0.#}, {dropped.Y:0.#}, {dropped.Z:0.#}); streamed now to "
                    + $"{viewers} client(s)");

            packets.AddRange(
                ZoneAdmin.Say(
                    $"spawned {itemDefinitionId} x{count} directly in front of you "
                        + $"(entity 0x{dropped.CharacterId:x16})"));

            return packets;
        }

        return ZoneAdmin.Say(
            $"[ERROR] Unknown spawn type \"{args[0]}\". This server has no NPCs (KOTK battle "
                + "royale has none); try /spawn vehicle <name> or /spawn item <id>.");
    }

    /// <summary>The exact spawn set a runtime ground item needs before it can render and bind its
    /// interaction prompt. Kept together so the command cannot pre-mark an entity as spawned and
    /// accidentally omit the components or promotion, which was the live-test failure.</summary>
    private static List<byte[]> RuntimeItemSpawn(ZoneSession session, WorldEntity entity) =>
    [
        ZoneNpcs.BuildLightweight(
            entity.CharacterId,
            entity.TransientId,
            entity.ModelId,
            entity.Name,
            entity.X,
            entity.Y,
            entity.Z,
            entity.Rotation,
            entity.Scale,
            entity.UseCollision,
            entity.Kind),
        .. ZoneSnappyPickup.SpawnPromote(entity),
        .. ZoneReplication.ComponentsFor(session, entity),
    ];

    /// <summary><c>/parachute [name]</c> (ADMIN) — the reference lifts the player 700 units and
    /// deploys a parachute. This server's parachute is a mountable vehicle, so it does both:
    /// raise, then put one under you.</summary>
    internal static List<byte[]> Parachute(ZoneSession session, string[] args)
    {
        ZoneSession target = session;

        if (args.Length >= 1)
        {
            ZoneSession? named = ZoneAdmin.Find(args[0]);

            if (named is null)
            {
                return ZoneAdmin.Say($"no player matching \"{args[0]}\"");
            }

            target = named;
        }

        float y = target.PlayerY + 700f;

        uint vehicleId = ZoneVehicleRegistry.VehicleIdForName("parachute");
        VehicleInstance parachute =
            ZoneVehicleRegistry.Spawn(vehicleId, target.PlayerX, y, target.PlayerZ);
        target.SpawnedEntities.Add(parachute.CharacterId);

        var burst = new List<byte[]>
        {
            ZoneCommands.UpdateLocation(target.PlayerX, y, target.PlayerZ, true),
            ZoneVehicles.Lightweight(parachute),
            ZoneFullEntity.FullVehicle(parachute.TransientId, parachute.CharacterId),
        };

        target.PlayerY = y;
        target.HasPlayerPosition = true;

        System.Console.WriteLine(
            $"[ADMIN] {session.Remote} /parachute {target.Character.Name} -> y {y:0.#}, "
                + $"parachute 0x{parachute.CharacterId:x16}");

        if (!ReferenceEquals(target, session))
        {
            ZonePacketHandler.PushTo(target, burst);
            return ZoneAdmin.Say($"dropped {target.Character.Name} from 700 units");
        }

        burst.AddRange(ZoneAdmin.Say("700 units up, with a parachute — press F to ride it down"));
        return burst;
    }

    // ---- size and model -------------------------------------------------------------------------

    /// <summary><c>/titan</c> (ADMIN) — the reference's 20× scale, verbatim.</summary>
    internal static List<byte[]> Titan(ZoneSession session, string[] args) =>
        Scale(session, args, 20f, 20f, 20f, "TITAN size");

    /// <summary><c>/rat</c> (ADMIN) — 0.2×.</summary>
    internal static List<byte[]> Rat(ZoneSession session, string[] args) =>
        Scale(session, args, 0.2f, 0.2f, 0.2f, "Rat size");

    /// <summary><c>/poutine</c> (ADMIN) — 20 × 5 × 20. The reference's own joke, kept because the
    /// user typed these names on the reference and expects them here.</summary>
    internal static List<byte[]> Poutine(ZoneSession session, string[] args) =>
        Scale(session, args, 20f, 5f, 20f, "The meme become a reality.....");

    /// <summary><c>/normalsize</c> (ADMIN) — back to 1×.</summary>
    internal static List<byte[]> NormalSize(ZoneSession session, string[] args) =>
        Scale(session, args, 1f, 1f, 1f, "Back to normal size");

    private static List<byte[]> Scale(
        ZoneSession session, string[] args, float x, float y, float z, string message)
    {
        _ = args;

        byte[] packet = UpdateScale(session.Character.CharacterId, x, y, z);
        System.Console.WriteLine(
            $"[ADMIN] {session.Remote} Character.UpdateScale ({x}, {y}, {z}) — {message}");

        List<byte[]> packets = ToWatchers(session, packet);
        packets.AddRange(ZoneAdmin.Say(message));
        return packets;
    }

    /// <summary><c>/changemodel &lt;id|name&gt;</c> (ADMIN) — <c>Character.ReplaceBaseModel</c>. The
    /// reference's name map is Just Survive wildlife; the ids are still valid model ids in this
    /// build's model table, so the map is kept and a raw number always works.</summary>
    internal static List<byte[]> ChangeModel(ZoneSession session, string[] args)
    {
        if (args.Length == 0)
        {
            return ZoneAdmin.Say(
                "usage: /changemodel <modelId>   (names: deer, buck, wolf, bear, rabbit, "
                    + "screamer, zombie, raven; 0 = back to normal)");
        }

        uint modelId = args[0] switch
        {
            "deer" => 9002,
            "buck" => 9253,
            "wolf" => 9003,
            "bear" => 9187,
            "rabbit" => 9212,
            "screamer" => 9667,
            "zombie" => 9510,
            "raven" => 9230,
            _ => uint.TryParse(args[0], out uint parsed) ? parsed : 0,
        };

        if (modelId == 0)
        {
            // The reference restores `character.actorModelId`; this server sends the appearance's
            // model inside SendSelf and keeps no per-session copy to restore, so there is nothing
            // honest to send here. Say so rather than guess a number.
            return ZoneAdmin.Say(
                "Specify a valid model ID! (there is no stored original to go back to — relog to "
                    + "reset your model)");
        }

        System.Console.WriteLine(
            $"[ADMIN] {session.Remote} Character.ReplaceBaseModel -> model {modelId}");

        List<byte[]> packets =
            ToWatchers(session, ReplaceBaseModel(session.Character.CharacterId, modelId));
        packets.AddRange(ZoneAdmin.Say($"Model changed to ID {modelId}"));
        return packets;
    }

    // ---- world ------------------------------------------------------------------------------------

    /// <summary><c>/despawnobjects</c> (ADMIN) — clears the entities this client has been sent, so
    /// the world can be re-streamed. The reference also empties the server's tables; that is a
    /// world reset and this server has one already (<c>ZoneIntegration</c>'s hooks), so this is the
    /// per-client half only.</summary>
    internal static List<byte[]> DespawnObjects(ZoneSession session, string[] args)
    {
        _ = args;

        var packets = new List<byte[]>();
        int removed = 0;

        foreach (ulong characterId in new List<ulong>(session.SpawnedEntities))
        {
            if (characterId == session.Character.CharacterId)
            {
                continue;
            }

            packets.Add(ZoneInteraction.Remove(characterId));
            removed++;
        }

        session.SpawnedEntities.Clear();
        session.ProximateItems.Clear();
        session.HasStreamed = false;

        System.Console.WriteLine($"[ADMIN] {session.Remote} /despawnobjects -> {removed}");

        packets.AddRange(
            ZoneAdmin.Say(
                $"{removed} object(s) removed from your view — walk to re-stream them"));

        return packets;
    }

    /// <summary><c>/respawnloot</c> and <c>/spawnloot</c> (ADMIN) — un-claims every boot-built loot
    /// entity and deletes what was dropped at runtime, through
    /// <see cref="ZoneWorldObjects.ResetLoot"/>, the same call the between-match world reset
    /// makes. The despawn packets are this command's own, per the contract on that method.</summary>
    internal static List<byte[]> RespawnLoot(ZoneSession session, string[] args)
    {
        _ = args;

        (int unclaimed, List<ulong> removed) = ZoneWorldObjects.ResetLoot();

        var packets = new List<byte[]>();

        foreach (ulong characterId in removed)
        {
            packets.Add(ZoneInteraction.Remove(characterId));
            session.SpawnedEntities.Remove(characterId);
            session.ProximateItems.Remove(characterId);
        }

        foreach (ZoneSession other in new List<ZoneSession>(PlayerRegistry.Sessions))
        {
            if (ReferenceEquals(other, session))
            {
                continue;
            }

            var theirs = new List<byte[]>();

            foreach (ulong characterId in removed)
            {
                if (other.SpawnedEntities.Remove(characterId))
                {
                    theirs.Add(ZoneInteraction.Remove(characterId));
                }

                other.ProximateItems.Remove(characterId);
            }

            if (theirs.Count > 0)
            {
                ZonePacketHandler.PushTo(other, theirs);
            }
        }

        session.HasStreamed = false;

        System.Console.WriteLine(
            $"[ADMIN] {session.Remote} /respawnloot -> {unclaimed} un-claimed, "
                + $"{removed.Count} runtime drop(s) deleted");

        packets.AddRange(
            ZoneAdmin.Say(
                $"Respawned loot — {unclaimed} pickup(s) put back, {removed.Count} dropped "
                    + "item(s) cleared. Walk away and back to see them."));

        return packets;
    }

    /// <summary><c>/respawnvehicles</c> (ADMIN) — reports the vehicle census. The world's cars are
    /// placed once at boot from the zone file (<see cref="ZoneWorldObjects"/>) and re-placing them
    /// is the vehicle agent's file, not this one; <c>/spawncar</c> is the lever that works
    /// today.</summary>
    internal static List<byte[]> RespawnVehicles(ZoneSession session, string[] args)
    {
        _ = session;
        _ = args;

        return ZoneAdmin.Say(
            $"{ZoneWorldObjects.VehicleSnapshot().Count} vehicle(s) placed from the zone file, "
                + $"{ZoneVehicleRegistry.All().Count} live in the registry. Re-placing them is not "
                + "implemented — use /spawncar <type> to put one at your feet.");
    }

    /// <summary><c>/lootrespawntimer</c>, <c>/npcrespawntimer</c>, <c>/vehiclerespawntimer</c>
    /// (ADMIN) — the reference sets a live timer on its world object manager. This server's loot
    /// refill cadence is environment-driven (<see cref="ZoneLootSpawner"/>), so these report the
    /// current state and name the variable rather than pretending to change it.</summary>
    internal static List<byte[]> RespawnTimer(ZoneSession session, string[] args, string what)
    {
        _ = session;
        _ = args;

        (int passes, int respawned, int despawned, int reclaimed) = ZoneLootSpawner.Counters;

        return ZoneAdmin.Say(
            $"{what} respawn timing is not settable at runtime on this server — it is driven by "
                + $"the loot sweeper (passes {passes}, respawned {respawned}, despawned "
                + $"{despawned}, reclaimed {reclaimed}). Use /respawnloot to put everything back "
                + "now.");
    }

    // ---- time --------------------------------------------------------------------------------------

    /// <summary><c>/time [hour]</c> — with no argument this is round 22's clock report (DEFAULT);
    /// with an hour it is the reference's time setter, which needs ADMIN. Both in one command
    /// because the client only forwards ONE name and the reference's own <c>/time</c> is the
    /// setter.</summary>
    internal static List<byte[]> Time(ZoneSession session, string[] args)
    {
        if (args.Length == 0)
        {
            List<byte[]> report = ZoneAdmin.Time(session, args);
            report.AddRange(
                ZoneAdmin.Say(
                    $"in-game clock {_gameTimeSeconds / 3600}:{_gameTimeSeconds % 3600 / 60:00}, "
                        + $"cycle speed {_cycleSpeed}"
                        + (_cycleSpeed == 0f ? " (frozen)" : string.Empty)
                        + " — /time <hour> sets it (Admin)"));
            return report;
        }

        if (session.PermissionLevel < PermissionLevel.Admin)
        {
            return ZoneAdmin.Deny(session, "time <hour>", PermissionLevel.Admin);
        }

        float hour = Number(args[0], -1f);

        if (hour < 0f || hour >= 24f)
        {
            return ZoneAdmin.Say("You need to specify an hour to set (0..23.99)");
        }

        _gameTimeSeconds = (ulong)(hour * 3600f);

        System.Console.WriteLine(
            $"[ADMIN] {session.Remote} /time {hour} -> GameTimeSync {_gameTimeSeconds}s");

        return
        [
            GameTimeSync(_gameTimeSeconds, _cycleSpeed),
            .. ZoneAdmin.Say(
                $"Will force time to be {(int)hour}:{(int)((hour % 1f) * 60f):00} on next sync..."),
        ];
    }

    /// <summary><c>/speedtime &lt;multiplier&gt;</c> (ADMIN) — the day/night cycle speed, which on
    /// the wire is <c>GameTimeSync</c>'s <c>cycle_speed</c> float.</summary>
    internal static List<byte[]> SpeedTime(ZoneSession session, string[] args)
    {
        if (args.Length == 0)
        {
            return ZoneAdmin.Say($"cycle speed is {_cycleSpeed} — usage: /speedtime <multiplier>");
        }

        _cycleSpeed = Number(args[0], _cycleSpeed);

        System.Console.WriteLine($"[ADMIN] {session.Remote} /speedtime {_cycleSpeed}");

        return
        [
            GameTimeSync(_gameTimeSeconds, _cycleSpeed),
            .. ZoneAdmin.Say($"Will force time to be {_cycleSpeed}x faster on next sync..."),
        ];
    }

    /// <summary><c>/freezetime</c> (ADMIN) — cycle speed 0 is a frozen sky, which is what this
    /// server's login burst already sends (<c>ReferenceCycleSpeed = 0</c>). This toggles between
    /// that and the pre-round-21 0.1.</summary>
    internal static List<byte[]> FreezeTime(ZoneSession session, string[] args)
    {
        _ = args;

        bool frozen = _cycleSpeed != 0f;
        _cycleSpeed = frozen ? 0f : ZoneSettings.CycleSpeed;

        System.Console.WriteLine(
            $"[ADMIN] {session.Remote} /freezetime -> cycleSpeed {_cycleSpeed}");

        return
        [
            GameTimeSync(_gameTimeSeconds, _cycleSpeed),
            .. ZoneAdmin.Say(frozen ? "Game time is now froze" : "Game time is now unfroze"),
        ];
    }

    // ---- weather -----------------------------------------------------------------------------------

    /// <summary><c>/weather [preset]</c> (ADMIN) — clear / rain / fog / storm, built out of the
    /// same fields <c>/desiredweather</c> sets. The packet is <c>UpdateWeatherData</c> (0xcb),
    /// which the client already consumes at login and at every zone transfer, so there is no new
    /// wire risk — only new values in a proven packet.</summary>
    internal static List<byte[]> Weather(ZoneSession session, string[] args)
    {
        string preset = args.Length > 0 ? args[0] : "list";

        switch (preset)
        {
            case "clear":
                WeatherOverrides.Clear();
                break;

            case "rain":
                WeatherOverrides["globalPrecipitation"] = 0.9f;
                WeatherOverrides["overcast"] = 1f;
                WeatherOverrides["rainMinStrength"] = 0.5f;
                WeatherOverrides["skyClarity"] = 0f;
                break;

            case "fog":
                WeatherOverrides["fogDensity"] = 0.00015f;
                WeatherOverrides["fogFloor"] = 60f;
                WeatherOverrides["fogGradient"] = 40f;
                break;

            case "storm":
                WeatherOverrides["globalPrecipitation"] = 0.95f;
                WeatherOverrides["overcast"] = 1f;
                WeatherOverrides["wind"] = 30f;
                WeatherOverrides["rainMinStrength"] = 0.9f;
                break;

            case "night":
                WeatherOverrides["sunAxisX"] = 200f;
                break;

            default:
                return ZoneAdmin.Say(
                    "usage: /weather <clear|rain|fog|storm|night>   "
                        + "(single fields: /weathervalue <name> <value>, /desiredweather <name> <value>)");
        }

        System.Console.WriteLine(
            $"[ADMIN] {session.Remote} /weather {preset} — {WeatherOverrides.Count} field(s) overridden");

        return BroadcastWeather($"weather -> {preset}");
    }

    /// <summary><c>/weathervalue &lt;field&gt; &lt;value&gt;</c> (DEV) and
    /// <c>/desiredweather &lt;field&gt; &lt;value&gt;</c> (ADMIN) — one field of the sky block. The
    /// field names are the reference's own list.</summary>
    internal static List<byte[]> WeatherValue(ZoneSession session, string[] args)
    {
        if (args.Length < 2)
        {
            return ZoneAdmin.Say(
                "usage: /weathervalue <field> <value> — fields: "
                    + string.Join(", ", WeatherFields.Take(12)) + ", …",
                [string.Join(", ", WeatherFields)]);
        }

        string? field = WeatherFields.FirstOrDefault(
            f => string.Equals(f, args[0], StringComparison.OrdinalIgnoreCase));

        if (field is null)
        {
            return ZoneAdmin.Say($"unknown weather field \"{args[0]}\"", [string.Join(", ", WeatherFields)]);
        }

        if (!float.TryParse(args[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float value))
        {
            return ZoneAdmin.Say("args[1] is not a number");
        }

        WeatherOverrides[field] = value;

        System.Console.WriteLine($"[ADMIN] {session.Remote} weather {field} = {value}");

        return BroadcastWeather($"{field} = {value}");
    }

    /// <summary><c>/dynamicweather</c> (ADMIN) — the reference enables a manager that walks the sky
    /// over time. This server has no weather worker, so it says so and names what does work.</summary>
    internal static List<byte[]> DynamicWeather(ZoneSession session, string[] args)
    {
        _ = session;
        _ = args;
        return ZoneAdmin.Say(
            "dynamic weather is not implemented on this server — there is no weather worker. "
                + "/weather <preset> and /weathervalue <field> <value> change the sky immediately.");
    }

    /// <summary><c>/randomweather</c> (ADMIN) — one of the presets, at random. Real, because it is
    /// the same code path <c>/weather</c> uses.</summary>
    internal static List<byte[]> RandomWeather(ZoneSession session, string[] args)
    {
        _ = args;
        string[] presets = ["clear", "rain", "fog", "storm", "night"];
        return Weather(session, [presets[Random.Shared.Next(presets.Length)]]);
    }

    /// <summary><c>/savecurrentweather</c> (ADMIN) — the reference writes the sky to a JSON file.
    /// This prints the overrides in a form that can be pasted into
    /// <see cref="ZoneOnLogin.WriteWeather"/>, which is where this server's sky actually lives.</summary>
    internal static List<byte[]> SaveCurrentWeather(ZoneSession session, string[] args)
    {
        _ = session;
        _ = args;

        if (WeatherOverrides.Count == 0)
        {
            return ZoneAdmin.Say(
                "the sky is the frozen login block — nothing to save. /weather rain, then this.");
        }

        var lines = new List<string>();

        foreach ((string field, float value) in WeatherOverrides)
        {
            lines.Add(
                $"w.WriteSingle({value.ToString(CultureInfo.InvariantCulture)}f);   // {field}");
        }

        return ZoneAdmin.Say(
            $"{WeatherOverrides.Count} override(s) — paste into ZoneOnLogin.WriteWeather", lines);
    }

    private static List<byte[]> BroadcastWeather(string what)
    {
        byte[] packet = WeatherPacket();
        Broadcast([packet]);
        return [packet, .. ZoneAdmin.Say($"{what} ({packet.Length} B UpdateWeatherData sent to all)")];
    }

    // ---- saving ------------------------------------------------------------------------------------

    /// <summary><c>/save</c> and <c>/savecharacters</c> (ADMIN) — flushes every live session's
    /// account record through <see cref="AccountStore.Save"/>, which is this server's whole
    /// persistence layer.</summary>
    internal static List<byte[]> Save(ZoneSession session, string[] args)
    {
        _ = args;

        if (!_worldSavesEnabled)
        {
            return ZoneAdmin.Say("Server saving is disabled.");
        }

        int saved = 0;

        foreach (ZoneSession other in new List<ZoneSession>(PlayerRegistry.Sessions))
        {
            AccountRecord? account = AccountStore.Enabled
                ? AccountStore.AccountOf(other.Character.CharacterId)
                : null;

            if (account is null)
            {
                continue;
            }

            AccountStore.Save(account);
            saved++;
        }

        System.Console.WriteLine($"[ADMIN] {session.Remote} /save -> {saved} account record(s)");

        return ZoneAdmin.Say(
            saved == 0
                ? "World save started. Nothing to save — no account store on this run."
                : $"World saved! {saved} character record(s) written ({AccountStore.Saves} total).");
    }

    /// <summary><c>/savevehicles</c> (ADMIN). The reference's own body is a no-op with the call
    /// commented out; this server does not persist vehicles either, and says so.</summary>
    internal static List<byte[]> SaveVehicles(ZoneSession session, string[] args)
    {
        _ = session;
        _ = args;
        return ZoneAdmin.Say(
            "vehicles are not persisted on this server (the reference's own /savevehicles is a "
                + "no-op too — its saveVehicles call is commented out).");
    }

    /// <summary><c>/nextsave</c> (ADMIN).</summary>
    internal static List<byte[]> NextSave(ZoneSession session, string[] args)
    {
        _ = session;
        _ = args;
        return ZoneAdmin.Say(
            _worldSavesEnabled
                ? "this server saves on every change and on session retire — there is no next-save "
                    + "clock. /save flushes now."
                : "Server saving is disabled.");
    }

    /// <summary><c>/disablesave</c> (ADMIN).</summary>
    internal static List<byte[]> DisableSave(ZoneSession session, string[] args)
    {
        _ = session;
        _ = args;

        if (!_worldSavesEnabled)
        {
            return ZoneAdmin.Say("Server saving is already disabled.");
        }

        _worldSavesEnabled = false;
        Broadcast(ZoneAdmin.Say("World saving has been disabled"));
        return ZoneAdmin.Say("World saving has been disabled");
    }

    /// <summary><c>/enablesave</c> (ADMIN).</summary>
    internal static List<byte[]> EnableSave(ZoneSession session, string[] args)
    {
        _ = session;
        _ = args;

        if (_worldSavesEnabled)
        {
            return ZoneAdmin.Say("Server saving is already enabled.");
        }

        _worldSavesEnabled = true;
        Broadcast(ZoneAdmin.Say("World saving has been enabled"));
        return ZoneAdmin.Say("World saving has been enabled");
    }

    // ---- server control ------------------------------------------------------------------------------

    /// <summary><c>/serverlock</c> (ADMIN) — refuse new non-admin logins. Enforced in
    /// <see cref="ZoneAdmin.ResolveOnLogin"/>.</summary>
    internal static List<byte[]> ServerLock(ZoneSession session, string[] args)
    {
        _ = args;
        _serverLocked = !_serverLocked;
        System.Console.WriteLine($"[ADMIN] {session.Remote} /serverlock -> {_serverLocked}");
        return ZoneAdmin.Say($"Server {(_serverLocked ? "Locked" : "Unlocked")}");
    }

    /// <summary>
    /// <c>/reboot &lt;seconds&gt; &lt;message&gt;</c> (ADMIN, keepCase) — broadcasts the countdown.
    ///
    /// <para>
    /// <b>The shutdown itself is OFF by default</b> (<see cref="AllowRemoteShutdown"/>): four
    /// characters typed into a console must not be able to end the user's play session, and this
    /// project stops servers by PID. With it off the whole announcement flow still runs and the
    /// last line says the shutdown was refused, which is the honest failure mode.
    /// </para>
    /// </summary>
    internal static List<byte[]> Reboot(ZoneSession session, string[] args)
    {
        if (args.Length < 2 || !int.TryParse(args[0], out int seconds))
        {
            return ZoneAdmin.Say("Usage: /reboot <time in seconds> <message>");
        }

        _rebootAt = DateTime.UtcNow.AddSeconds(seconds);
        _rebootMessage = string.Join(' ', args[1..]);

        System.Console.WriteLine(
            $"[ADMIN] {session.Remote} /reboot in {seconds}s: {_rebootMessage} "
                + $"(AllowRemoteShutdown={AllowRemoteShutdown})");

        Broadcast(ZoneAdmin.Say($"SERVER REBOOT in {seconds}s — {_rebootMessage}"));

        return ZoneAdmin.Say(
            $"reboot announced for {_rebootAt:u}: {_rebootMessage}"
                + (UseShutdown
                    ? " — the process WILL exit."
                    : " — the process will NOT exit (ZoneAdminCommands.AllowRemoteShutdown is "
                        + "false; stop the server by PID)."));
    }

    /// <summary><c>/rebootcancel</c> (ADMIN, keepCase).</summary>
    internal static List<byte[]> RebootCancel(ZoneSession session, string[] args)
    {
        _ = session;
        _ = args;

        if (_rebootAt is null)
        {
            return ZoneAdmin.Say("Server is not currently rebooting.");
        }

        _rebootAt = null;
        Broadcast(ZoneAdmin.Say("Server reboot aborted."));
        return ZoneAdmin.Say("Aborted server shutdown.");
    }

    /// <summary><c>/reloadconfig</c> (ADMIN) — the reference re-reads its JSON config. Every knob
    /// on this server is a <c>const bool</c> or an environment variable read at static init, so a
    /// reload is a restart; this says which variables are live.</summary>
    internal static List<byte[]> ReloadConfig(ZoneSession session, string[] args)
    {
        _ = session;
        _ = args;

        return ZoneAdmin.Say(
            "config reload is not implemented — this server's switches are compile-time consts and "
                + "environment variables read at boot",
            [
                "live env: H1Z1_ADMINS, H1Z1_MIN_PLAYERS, H1Z1_SAVE_DIR, H1Z1_TS_DATA, "
                    + "H1Z1_CLIENTLOG_DIR, H1Z1_CLIENT_LOGS, H1Z1_GAS_SPEED",
                "restart the server to pick up a change.",
            ]);
    }

    /// <summary><c>/setmaxpacketloss</c> (ADMIN) — the reference caps a client's tolerated loss on
    /// its SOE gateway. This server's SOE layer has no such knob.</summary>
    internal static List<byte[]> SetMaxPacketLoss(ZoneSession session, string[] args)
    {
        _ = session;
        _ = args;
        return ZoneAdmin.Say(
            "not implemented on this server — the SOE layer here keeps no packet-loss counter to "
                + "cap. See Soe\\ReliableOutputStream.cs for what it does track.");
    }

    /// <summary><c>/lighting &lt;file&gt;</c> (ADMIN) — the reference re-sends SendZoneDetails with a
    /// different lighting file. This server's SendZoneDetails is inside the frozen login burst;
    /// re-sending it mid-session has never been tested against this client and is exactly the kind
    /// of packet that costs a day when it goes wrong.</summary>
    internal static List<byte[]> Lighting(ZoneSession session, string[] args)
    {
        _ = session;
        _ = args;
        return ZoneAdmin.Say(
            $"not implemented — this server's lighting file is {ZoneSettings.LightingFile}, the "
                + "only Lighting_*.txt in all 256 packs, and SendZoneDetails is inside the frozen "
                + "login burst.");
    }

    /// <summary><c>/dev [list]</c> (DEV) — the reference's dev sub-command dispatcher. This
    /// server's equivalents are its offline probes and dumps, which are command-line flags rather
    /// than console commands; naming them is more useful than a stub.</summary>
    internal static List<byte[]> Dev(ZoneSession session, string[] args)
    {
        _ = session;
        _ = args;

        return ZoneAdmin.Say(
            "dev tools on this server are command-line flags, not console commands — see chat",
            [
                "--selftest-console --selftest-soe --selftest-world --selftest-combat "
                    + "--selftest-match --selftest-accounts",
                "--selftest-weapondefs --selftest-inventory --selftest-appearance "
                    + "--selftest-gender --selftest-vehicle --selftest-reach --selftest-speed "
                    + "--selftest-render",
                "--dump-onlogin --dump-staticview --dump-world --dump-match --dump-remoteplayer "
                    + "--dump-inventory",
                "in-console: /combatlog /getinventory /players /listinfo /findloot /where /loot",
            ]);
    }

    /// <summary><c>/deepcover &lt;name&gt;</c> (ADMIN) — the reference renames you and vanishes.
    /// Both halves exist here: <see cref="ZoneAccounts.Rename"/> and <see cref="Vanish"/>.</summary>
    internal static List<byte[]> DeepCover(ZoneSession session, string[] args)
    {
        if (args.Length == 0)
        {
            return ZoneAdmin.Say(
                "Invalid input. Please enter a single word without special characters.");
        }

        List<byte[]> packets = ZoneAccounts.Rename(session, args);
        packets.AddRange(Vanish(session, []));
        return packets;
    }

    // =============================================================================================
    // The "not implemented" table
    // =============================================================================================

    /// <summary>
    /// <b>Every reference command this server answers with a reason instead of behaviour</b> —
    /// name, level, and the one sentence that says which subsystem it needs.
    ///
    /// <para>
    /// This table is not filler. Before it, 49 of these names were not on the wire at all (the
    /// client swallowed them) and 64 more got the generic "that command is not implemented on this
    /// server". Now each says WHY, which is the difference between "this server is broken" and
    /// "that is a Just Survive feature".
    /// </para>
    /// </summary>
    internal static readonly (string Name, PermissionLevel Level, string Why)[] Unimplemented =
    [
        // ---- Just Survive base building. KOTK battle royale has none of it. -------------------
        ("addBuilding", PermissionLevel.Dev,
            "Just Survive base building — this is the KOTK battle-royale ruleset, there are no "
                + "player foundations to add to"),
        ("saveBuildings", PermissionLevel.Dev, "Just Survive base building — nothing to save"),
        ("deletebase", PermissionLevel.Admin, "Just Survive base building — there are no bases"),
        ("listbases", PermissionLevel.Moderator, "Just Survive base building — there are no bases"),
        ("unclaimbases", PermissionLevel.Moderator,
            "Just Survive base building — there are no bases"),
        ("build", PermissionLevel.Admin, "Usage: /kit build — but this server has no build kit"),
        ("vehicleparts", PermissionLevel.Admin,
            "Usage: /kit parts — vehicle part items are a Just Survive repair system"),

        // ---- NPCs, zombies, animals. None of them exist in this world. ------------------------
        ("spawnnpc", PermissionLevel.Admin,
            "no NPC system — KOTK battle royale has no zombies or animals, and nothing in "
                + "ZoneNpcs.cs spawns one on demand; for a practice TARGET use /target (r39-npc)"),
        ("spamzombies", PermissionLevel.Admin, "no zombies in KOTK"),
        ("spamied", PermissionLevel.Admin, "no IEDs — the explosive system is Just Survive's"),
        ("despawn", PermissionLevel.Admin, "no NPC system to despawn from — see /despawnobjects"),
        ("npcs", PermissionLevel.Admin, "no NPC census — this world has no NPCs"),
        ("respawnnpcs", PermissionLevel.Admin, "no NPC system"),
        ("decoy", PermissionLevel.Admin,
            "decoys are a replication trick built on the reference's _decoys table; not ported"),
        ("deletedecoys", PermissionLevel.Admin, "no decoys to delete"),

        // ---- economy / progression the reference keeps in Mongo -------------------------------
        ("givereward", PermissionLevel.Admin,
            "no reward manager — account items on this server come from the wardrobe "
                + "(ZoneAccountItems), not a reward table"),
        ("giverewardtoall", PermissionLevel.Admin, "no reward manager"),
        ("globalrewardtoall", PermissionLevel.Admin,
            "no reward manager, and no cross-world broadcast — this server is one world"),
        ("challenge", PermissionLevel.Default,
            "no challenge manager — daily challenges are a Mongo-backed reference feature"),
        ("expirechallenges", PermissionLevel.Admin, "no challenge manager"),
        ("group", PermissionLevel.Default,
            "no group manager — the reference disables /group in battle royale anyway"),
        ("forcerandomairdrop", PermissionLevel.Admin,
            "no airdrop manager — nothing in this server spawns an airdrop"),

        // ---- client-side effects that need a screen-effect table ------------------------------
        ("nv", PermissionLevel.Default,
            "night vision needs the ScreenEffect table (ScreenEffect.ApplyScreenEffect) and NV "
                + "goggles in loadout slot 29; neither is implemented"),
        ("colorkeys", PermissionLevel.Default,
            "colour-blind screen effects need the same ScreenEffect table"),
        ("hood", PermissionLevel.Default,
            "the hoodie up/down toggle re-sends an equipment slot — that is the skins agent's "
                + "ZoneCharacterEquipment.cs this round, not this file"),

        // ---- skins: owned by the skins agent --------------------------------------------------
        ("skin", PermissionLevel.Default,
            "the wardrobe owns skins on this server — open it from the menu; ZoneWardrobe.cs is "
                + "the skins agent's file"),
        ("skinlock", PermissionLevel.Admin, "no skin-lock manager — every skin here is unlocked"),
        ("skinunlock", PermissionLevel.Admin, "every skin on this server is already unlocked"),
        ("skins", PermissionLevel.Admin, "Usage: /kit skins — but this server has no skins kit"),

        // ---- misc -----------------------------------------------------------------------------
        ("remover", PermissionLevel.Admin,
            "the remover tool is a Just Survive construction item (WEAPON_REMOVER)"),
    ];

    /// <summary>The answer a table row gives. One line, and it names the reason.</summary>
    internal static List<byte[]> NotImplemented(ZoneSession session, string name, string why)
    {
        System.Console.WriteLine($"[ADMIN] {session.Remote} /{name} — not implemented: {why}");
        return ZoneAdmin.Say($"/{name} is not implemented on this server — {why}");
    }

    // =============================================================================================
    // The REFERENCE DIFF, printed at boot
    // =============================================================================================

    /// <summary>
    /// The three numbers that say whether this round did its job: how many of the reference's 124
    /// names this server now ANSWERS, how many it merely pushes, and how many it still swallows.
    /// Recomputed at boot so it cannot go stale in a report.
    /// </summary>
    internal static (int Answered, int Pushed, int Missing, List<string> MissingNames)
        ReferenceDiff(IReadOnlyList<string> burst)
    {
        var pushed = new HashSet<string>(burst, StringComparer.OrdinalIgnoreCase);
        var answered = new HashSet<string>(
            ZoneCommands.RegisteredNames, StringComparer.OrdinalIgnoreCase);

        int answers = 0;
        int onWire = 0;
        var missing = new List<string>();

        foreach (string name in ReferenceWorldCommands)
        {
            bool isPushed = pushed.Contains(name);

            if (answered.Contains(name))
            {
                answers++;
            }

            if (isPushed)
            {
                onWire++;
            }
            else
            {
                missing.Add(name);
            }
        }

        return (answers, onWire, missing.Count, missing);
    }

    /// <summary>Boot lines, one block, so a click-test log can be read for them.</summary>
    internal static void SelfCheck(IReadOnlyList<string> burst)
    {
        (int answered, int pushed, _, List<string> missingNames) = ReferenceDiff(burst);

        List<string> prunedOnPurpose =
            [.. missingNames.Where(name => IsJustSurvive(name) || name == "testPlugin")];
        List<string> unexplained =
            [.. missingNames.Where(name => !IsJustSurvive(name) && name != "testPlugin")];

        System.Console.WriteLine(
            $"[ADMIN] REFERENCE DIFF (oracle: out\\refsessions\\20260821-193623, "
                + $"{ReferenceWorldCommands.Length} AddWorldCommand names, its /help said 126 "
                + $"registered): this server ANSWERS {answered}, PUSHES {pushed}, WITHHOLDS "
                + $"{prunedOnPurpose.Count} on purpose (Just Survive + plugin-only)"
                + (unexplained.Count == 0
                    ? ", and misses none by accident."
                    : $", and MISSES {unexplained.Count} by accident — "
                        + $"{string.Join(", ", unexplained)}"));

        System.Console.WriteLine(
            $"[ADMIN] round 27 — this console is King of the Kill only: "
                + $"{JustSurviveNames.Length} Just Survive name(s) removed from the registry, "
                + "the burst and /help ("
                + string.Join(", ", JustSurviveNames
                    .Select(row => row.Group)
                    .Distinct(StringComparer.Ordinal))
                + $"). Their bodies are still compiled in this file — "
                + $"RegisterJustSurviveCommands=true restores all {Unimplemented.Length} reason "
                + $"replies and the weather toolbox. Switches: enabled={Enabled} "
                + $"curatedSet={CuratedKotkSet} justSurvive={RegisterJustSurviveCommands} "
                + $"referenceNames={RegisterReferenceNames} vanish={AllowVanish} "
                + $"remoteShutdown={AllowRemoteShutdown}");

        // The weather copy in this file must not drift from the frozen login block.
        WeatherOverrides.Clear();
        bool weatherMatches = WeatherPacket().AsSpan()
            .SequenceEqual(ZoneOnLogin.UpdateWeatherData());

        System.Console.WriteLine(
            weatherMatches
                ? "[ADMIN] weather: /weather's builder reproduces ZoneOnLogin.UpdateWeatherData "
                    + "byte-for-byte with no overrides — the login burst is untouched."
                : "[ADMIN] ⚠️ weather: ZoneAdminCommands.WeatherPacket has DRIFTED from "
                    + "ZoneOnLogin.WriteWeather — fix one to match the other.");
    }
}
